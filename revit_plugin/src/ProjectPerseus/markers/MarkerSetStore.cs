using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectPerseus.auth;
using ProjectPerseus.logging;
using ProjectPerseus.models;
using ProjectPerseus.web;

namespace ProjectPerseus.markers
{
    /// <summary>
    /// Parameter marker sets, from two places:
    ///   Private sets: the user's own library. Saved at %AppData%\ProjectPerseus\marker_sets.json AND on the server
    ///     (django-perseus marker_sets.py, keyed by the Windows user), so they follow the user to another computer.
    ///     Local edits are pushed a few seconds after the last change; a newer server copy replaces the local one when
    ///     there are no unpushed edits. Offline = local file only, pushed when the server is back.
    ///   Published sets: sets someone published server-wide, to the active model's project or to the active model.
    ///     Read-only here (edit a copy, then publish it again to replace). Enabled / ShowLegend are per user (Prefs).
    /// All state is touched on the Revit main thread; network calls run on the thread pool and marshal back.
    /// </summary>
    internal static class MarkerSetStore
    {
        private static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ProjectPerseus", "marker_sets.json");
        private static readonly TimeSpan PushDelay = TimeSpan.FromSeconds(3);

        internal class SetPrefs
        {
            public bool Enabled { get; set; }
            public bool ShowLegend { get; set; } = true;
        }

        private class FileModel
        {
            public int Version { get; set; } = 2;
            /// <summary>Master switch for all markers (the panel's "Show markers" and the status-bar eye).</summary>
            public bool ShowMarkers { get; set; } = true;
            // Before 2026-11-30 the legend had one switch for all sets; false is carried onto each set once.
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public bool? ShowLegend { get; set; }
            public List<MarkerSet> Sets { get; set; } = new List<MarkerSet>();
            /// <summary>Per published set (MarkerSet.Key): this user's switches.</summary>
            public Dictionary<string, SetPrefs> Prefs { get; set; } = new Dictionary<string, SetPrefs>();
            /// <summary>Local edits not yet on the server.</summary>
            public bool Dirty { get; set; }
            /// <summary>Server updated_at of the library last pushed or pulled.</summary>
            public string SyncedAt { get; set; } = "";
        }

        private static FileModel _data;
        private static Dispatcher _ui;
        private static string _activeSource = "";
        private static readonly Dictionary<string, List<MarkerSet>> _published = new Dictionary<string, List<MarkerSet>>();
        private static readonly HashSet<string> _loading = new HashSet<string>();
        private static Timer _pushTimer;
        private static int _editVersion;
        private static bool _pushing;
        private static DateTime _noPushBefore = DateTime.MinValue; // after a failed push: don't retry on every edit
        private static bool _serverTooOld;                         // the server answered 404: no marker set API there

        private const string TooOldNote =
            "This Perseus server doesn't support shared marker sets yet (it needs a django-perseus update): your sets are saved on this computer only.";

        private static bool Is404(Exception ex) =>
            ex is System.Net.WebException wex && PairingSession.StatusOf(wex) == System.Net.HttpStatusCode.NotFound;

        /// <summary>Raised after any change (sets edited, added, removed, toggled, loaded from the server).</summary>
        internal static event Action Changed;

        /// <summary>Raised when the lists were replaced from the server (the panel re-reads them).</summary>
        internal static event Action Reloaded;

        /// <summary>Last server problem ("" = fine), for the panel's status line.</summary>
        internal static string ServerNote { get; private set; } = "";

        /// <summary>The user's private sets.</summary>
        internal static List<MarkerSet> Sets { get { EnsureLoaded(); return _data.Sets; } }

        /// <summary>Published sets for the active model (server-wide only when no model is active or it isn't loaded yet).</summary>
        internal static List<MarkerSet> Published
        {
            get
            {
                EnsureLoaded();
                if (_published.TryGetValue(_activeSource ?? "", out var list)) return list;
                return _published.TryGetValue("", out var server) ? server : new List<MarkerSet>();
            }
        }

        internal static IEnumerable<MarkerSet> AllSets => Sets.Concat(Published);

        /// <summary>Model GUID of the active document ("" = none).</summary>
        internal static string ActiveSource => _activeSource ?? "";

        internal static bool ShowMarkers
        {
            get { EnsureLoaded(); return _data.ShowMarkers; }
            set
            {
                EnsureLoaded();
                if (_data.ShowMarkers == value) return;
                _data.ShowMarkers = value;
                Save();
                RaiseChanged();
            }
        }

        private static bool Usable(MarkerSet s) => s.Enabled && s.Categories.Count > 0 && s.Entries.Any(e => e.Enabled);

        internal static bool AnyActive => ShowMarkers && AllSets.Any(Usable);

        /// <summary>Some set is switched on (whatever the master switch says): the status-bar eye is worth showing.</summary>
        internal static bool AnyEnabled => AllSets.Any(Usable);

        /// <summary>
        /// Call once on the Revit main thread (OnStartup): loads the local library. The server is first asked when a model
        /// opens (ModelOpened), like the other per-model caches, so startup never waits on (or prompts for) sign-in.
        /// </summary>
        internal static void Initialize()
        {
            _ui = Dispatcher.CurrentDispatcher;
            EnsureLoaded();
        }

        /// <summary>A display switch outside the store changed (config/OverlayVisibility's main eye): re-evaluate, nothing saved.</summary>
        internal static void NotifyDisplayChanged() => RaiseChanged();

        /// <summary>Call after editing a set in place: saves, pushes later and tells the engine to re-evaluate.</summary>
        internal static void NotifyChanged()
        {
            EnsureLoaded();
            CapturePrefs();
            _data.Dirty = true;
            _editVersion++;
            Save();
            SchedulePush(PushDelay);
            RaiseChanged();
        }

        internal static void Add(MarkerSet set)
        {
            Sets.Add(set);
            NotifyChanged();
        }

        internal static void Remove(MarkerSet set)
        {
            Sets.Remove(set);
            NotifyChanged();
        }

        internal static void Export(string path, IEnumerable<MarkerSet> sets)
        {
            var model = new FileModel { Sets = sets.ToList() };
            File.WriteAllText(path, JsonConvert.SerializeObject(model, Formatting.Indented));
        }

        /// <summary>Adds the sets in a file (as new private sets, so importing twice never overwrites). Returns how many.</summary>
        internal static int Import(string path)
        {
            var model = JsonConvert.DeserializeObject<FileModel>(File.ReadAllText(path));
            var sets = model?.Sets ?? new List<MarkerSet>();
            foreach (var s in sets)
            {
                Normalise(s);
                s.Id = Guid.NewGuid().ToString("N");
                s.PublishedId = "";
                Sets.Add(s);
            }
            if (sets.Count > 0) NotifyChanged();
            return sets.Count;
        }

        /// <summary>A private, editable copy of a published set; publishing the copy again replaces the original.</summary>
        internal static MarkerSet CopyToPrivate(MarkerSet published)
        {
            var copy = JsonConvert.DeserializeObject<MarkerSet>(JsonConvert.SerializeObject(published));
            Normalise(copy);
            copy.PublishedId = published.Id;
            copy.Id = Guid.NewGuid().ToString("N");
            copy.Enabled = true;
            copy.ShowLegend = published.ShowLegend;
            published.Enabled = false; // don't show the original and the copy twice
            Sets.Add(copy);
            NotifyChanged();
            return copy;
        }

        /// <summary>The published copies of a private set (same publish id), for the panel's "published to" note.</summary>
        internal static List<MarkerSet> PublishedCopiesOf(MarkerSet set) =>
            set == null || set.IsPublished ? new List<MarkerSet>() : Published.Where(p => p.Id == set.PublishId).ToList();

        // ── Active model ─────────────────────────────────────────────────────────

        /// <summary>The active document's model GUID changed (MarkerEngine, each evaluation): shows its published sets.</summary>
        internal static void SetActiveSource(string guid)
        {
            guid = guid ?? "";
            if (guid == _activeSource) return;
            _activeSource = guid;
            if (guid.Length > 0 && !_published.ContainsKey(guid)) LoadAsync(guid);
            RaiseReloaded();
        }

        /// <summary>A model opened (SyncOrchestrator): fetch its published sets ahead of activation.</summary>
        internal static void ModelOpened(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return;
            RunOnUi(() => LoadAsync(guid));
        }

        internal static void ModelClosed(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return;
            RunOnUi(() => { if (guid != _activeSource) _published.Remove(guid); });
        }

        /// <summary>Re-reads the active model's published sets and the private library (panel's Refresh).</summary>
        internal static void Refresh() => LoadAsync(_activeSource);

        // ── Server: load ─────────────────────────────────────────────────────────

        private static string BaseUrl()
        {
            string url = null;
            try { url = config.Config.Instance.BaseUrl; } catch { /* no settings yet */ }
            return string.IsNullOrWhiteSpace(url) ? null : url.TrimEnd('/');
        }

        // guid null / "" = server-wide published sets only (no model).
        private static void LoadAsync(string guid)
        {
            string key = guid ?? "";
            string baseUrl = BaseUrl();
            if (baseUrl == null || _ui == null || !_loading.Add(key)) return;
            string url = key.Length > 0 ? $"{baseUrl}/api/source/{key}/marker-sets/" : $"{baseUrl}/api/marker-sets/";
            Task.Run(() =>
            {
                JObject dto = null;
                string error = null;
                bool notFound = false;
                try { dto = JObject.Parse(WebHelper.Get(url, AuthService.GetAuthTokenSafely(), null, AuthService.GetAuthSchemeSafely())); }
                catch (Exception ex) { error = ex.Message; notFound = Is404(ex); }
                RunOnUi(() =>
                {
                    _loading.Remove(key);
                    if (dto == null)
                    {
                        Log.Info($"[MarkerSetStore] marker sets not loaded from the server ({error}); using the local library.");
                        _serverTooOld = notFound;
                        ServerNote = notFound ? TooOldNote : "Couldn't reach the server: showing the sets saved on this computer.";
                        RaiseReloaded();
                        return;
                    }
                    ServerNote = "";
                    _serverTooOld = false;
                    Apply(key, dto);
                });
            });
        }

        private static void Apply(string key, JObject dto)
        {
            EnsureLoaded();
            var list = new List<MarkerSet>();
            foreach (var row in dto["published"] as JArray ?? new JArray())
            {
                try
                {
                    var set = row["set"]?.ToObject<MarkerSet>();
                    if (set == null) continue;
                    Normalise(set);
                    set.Id = row.Value<string>("set_id") ?? set.Id;
                    set.Published = new MarkerSet.PublishedInfo
                    {
                        Scope = row.Value<string>("scope") ?? "",
                        ScopeName = row.Value<string>("scope_name") ?? "",
                        Where = row.Value<string>("where") ?? "",
                        PublishedBy = row.Value<string>("published_by") ?? "",
                        UpdatedAt = row.Value<string>("updated_at") ?? "",
                    };
                    list.Add(set);
                }
                catch (Exception ex) { Log.Info($"[MarkerSetStore] published set skipped: {ex.Message}"); }
            }
            _published[key] = list;

            var lib = dto["private"] as JObject;
            if (lib != null)
            {
                string updated = lib.Value<string>("updated_at") ?? "";
                if (!_data.Dirty && updated.Length > 0 && updated != _data.SyncedAt)
                {
                    try
                    {
                        var sets = lib["sets"]?.ToObject<List<MarkerSet>>() ?? new List<MarkerSet>();
                        foreach (var s in sets) Normalise(s);
                        var prefs = lib["prefs"]?.ToObject<Dictionary<string, SetPrefs>>() ?? new Dictionary<string, SetPrefs>();
                        _data.Sets = sets;
                        _data.Prefs = prefs;
                        _data.SyncedAt = updated;
                        Save();
                        Log.Info($"[MarkerSetStore] private marker sets updated from the server ({sets.Count} set(s)).");
                    }
                    catch (Exception ex) { Log.Warn($"[MarkerSetStore] private library from the server unreadable: {ex.Message}"); }
                }
                else if (_data.Dirty) SchedulePush(TimeSpan.Zero);
            }
            else if (_data.Sets.Count > 0 && dto.Value<string>("windows_user")?.Length > 0)
            {
                // First time on this server: upload the local library.
                _data.Dirty = true;
                SchedulePush(TimeSpan.Zero);
            }

            ApplyPrefs();
            Log.Info($"[MarkerSetStore] {(key.Length > 0 ? "model " + key : "server")}: {list.Count} published marker set(s).");
            RaiseReloaded();
        }

        // Published sets take this user's switches (off until they switch one on).
        private static void ApplyPrefs()
        {
            foreach (var set in _published.Values.SelectMany(l => l))
            {
                if (_data.Prefs.TryGetValue(set.Key, out var p)) { set.Enabled = p.Enabled; set.ShowLegend = p.ShowLegend; }
                else { set.Enabled = false; set.ShowLegend = true; }
            }
        }

        private static void CapturePrefs()
        {
            foreach (var set in _published.Values.SelectMany(l => l))
            {
                bool isDefault = !set.Enabled && set.ShowLegend;
                if (isDefault) _data.Prefs.Remove(set.Key);
                else _data.Prefs[set.Key] = new SetPrefs { Enabled = set.Enabled, ShowLegend = set.ShowLegend };
            }
        }

        // ── Server: push the private library ─────────────────────────────────────

        private static void SchedulePush(TimeSpan delay)
        {
            if (_ui == null) return;
            if (_pushTimer == null)
                _pushTimer = new Timer(_ => RunOnUi(Push), null, Timeout.Infinite, Timeout.Infinite);
            _pushTimer.Change(delay, Timeout.InfiniteTimeSpan);
        }

        private static void Push()
        {
            if (!_data.Dirty) return;
            string baseUrl = BaseUrl();
            if (baseUrl == null) return;
            if (_serverTooOld) return; // retried after the next successful load
            if (_pushing) { SchedulePush(PushDelay); return; }
            if (DateTime.UtcNow < _noPushBefore) { SchedulePush(_noPushBefore - DateTime.UtcNow); return; }
            _pushing = true;
            int version = _editVersion;
            string body = JsonConvert.SerializeObject(new { sets = _data.Sets, prefs = _data.Prefs });
            Task.Run(() =>
            {
                string updated = null, error = null;
                bool notFound = false;
                try
                {
                    var resp = JObject.Parse(WebHelper.Put($"{baseUrl}/api/marker-sets/private/", AuthService.GetAuthTokenSafely(),
                                                          body, AuthService.GetAuthSchemeSafely(), 15000));
                    updated = resp.Value<string>("updated_at") ?? "";
                }
                catch (Exception ex) { error = PairingSession.Describe(ex); notFound = Is404(ex); }
                RunOnUi(() =>
                {
                    _pushing = false;
                    if (error != null)
                    {
                        if (notFound)
                        {
                            _serverTooOld = true;
                            ServerNote = TooOldNote;
                            Log.Info("[MarkerSetStore] the server has no marker set API (404); private sets stay on this computer.");
                            return;
                        }
                        Log.Info($"[MarkerSetStore] private marker sets not saved to the server ({error}); retrying in 2 minutes.");
                        ServerNote = "Saved on this computer; the server copy will update when it can be reached.";
                        _noPushBefore = DateTime.UtcNow.AddMinutes(2);
                        SchedulePush(TimeSpan.FromMinutes(2));
                        return;
                    }
                    _noPushBefore = DateTime.MinValue;
                    ServerNote = "";
                    _data.SyncedAt = updated;
                    if (version == _editVersion) _data.Dirty = false;
                    else SchedulePush(PushDelay);
                    Save();
                });
            });
        }

        // ── Publishing (background threads: PairingSession may wait for the browser) ──

        /// <summary>Publishes a set to a scope (server / project / source). Returns null, or why it failed.</summary>
        internal static string Publish(MarkerSet set, string scope, string sourceGuid, Action<string, bool> status)
        {
            string baseUrl = BaseUrl();
            if (baseUrl == null) return "No Perseus server is set (Settings).";
            var copy = JObject.FromObject(set);
            copy["Id"] = set.PublishId;
            copy.Remove("PublishedId");
            string body = new JObject { ["scope"] = scope, ["set"] = copy }.ToString(Formatting.None);
            string endpoint = string.IsNullOrEmpty(sourceGuid)
                ? $"{baseUrl}/api/marker-sets/publish/" : $"{baseUrl}/api/source/{sourceGuid}/marker-sets/publish/";
            try
            {
                if (PairingSession.Post(baseUrl, sourceGuid, endpoint, body, status) == null) return "Not authorised.";
            }
            catch (Exception ex) { return PairingSession.Describe(ex); }
            RunOnUi(() =>
            {
                if (string.IsNullOrWhiteSpace(set.PublishedId)) { set.PublishedId = set.Id; NotifyChanged(); }
                _published.Remove(sourceGuid ?? "");
                LoadAsync(sourceGuid);
            });
            return null;
        }

        /// <summary>Removes a published set. Returns null, or why it failed.</summary>
        internal static string Unpublish(MarkerSet set, string sourceGuid, Action<string, bool> status)
        {
            string baseUrl = BaseUrl();
            if (baseUrl == null || set?.Published == null) return "Nothing to unpublish.";
            string body = new JObject { ["scope"] = set.Published.Scope, ["set_id"] = set.Id }.ToString(Formatting.None);
            string endpoint = string.IsNullOrEmpty(sourceGuid)
                ? $"{baseUrl}/api/marker-sets/unpublish/" : $"{baseUrl}/api/source/{sourceGuid}/marker-sets/unpublish/";
            try
            {
                if (PairingSession.Post(baseUrl, sourceGuid, endpoint, body, status) == null) return "Not authorised.";
            }
            catch (Exception ex) { return PairingSession.Describe(ex); }
            RunOnUi(() =>
            {
                foreach (var l in _published.Values) l.RemoveAll(s => s.Key == set.Key);
                _data.Prefs.Remove(set.Key);
                RaiseReloaded();
                RaiseChanged();
                LoadAsync(sourceGuid);
            });
            return null;
        }

        // ── Local file ───────────────────────────────────────────────────────────

        private static void EnsureLoaded()
        {
            if (_data != null) return;
            try
            {
                if (File.Exists(FilePath))
                    _data = JsonConvert.DeserializeObject<FileModel>(File.ReadAllText(FilePath));
            }
            catch (Exception ex)
            {
                Log.Warn($"[MarkerSetStore] could not read {FilePath}: {ex.Message}");
                try { File.Copy(FilePath, FilePath + ".bad", true); } catch { /* keep going with an empty library */ }
            }
            if (_data == null) _data = new FileModel { Sets = { Example() } };
            if (_data.Sets == null) _data.Sets = new List<MarkerSet>();
            if (_data.Prefs == null) _data.Prefs = new Dictionary<string, SetPrefs>();
            foreach (var s in _data.Sets) Normalise(s);
            if (_data.ShowLegend == false)
                foreach (var s in _data.Sets) s.ShowLegend = false;
            _data.ShowLegend = null;
        }

        private static void Normalise(MarkerSet s)
        {
            if (string.IsNullOrEmpty(s.Id)) s.Id = Guid.NewGuid().ToString("N");
            if (s.Categories == null) s.Categories = new List<string>();
            if (s.Entries == null) s.Entries = new List<MarkerSet.Entry>();
            if (s.Filter == null) s.Filter = "";
            if (s.Parameters == null) s.Parameters = new List<string>();
            if (s.Views == null) s.Views = new List<MarkerSet.ViewRef>();
            if (s.PublishedId == null) s.PublishedId = "";
        }

        private static void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(_data, Formatting.Indented));
                if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
                else File.Move(tmp, FilePath);
            }
            catch (Exception ex)
            {
                Log.Warn($"[MarkerSetStore] save failed: {ex.Message}");
            }
        }

        private static void RunOnUi(Action action)
        {
            void Safe()
            {
                try { action(); }
                catch (Exception ex) { Log.Warn($"[MarkerSetStore] {ex.Message}"); }
            }
            if (_ui == null || _ui.CheckAccess()) Safe();
            else _ui.BeginInvoke(DispatcherPriority.Background, (Action)Safe);
        }

        private static void RaiseChanged()
        {
            try { Changed?.Invoke(); }
            catch (Exception ex) { Log.Warn($"[MarkerSetStore] change handler failed: {ex.Message}"); }
        }

        private static void RaiseReloaded()
        {
            try { Reloaded?.Invoke(); }
            catch (Exception ex) { Log.Warn($"[MarkerSetStore] reload handler failed: {ex.Message}"); }
            RaiseChanged();
        }

        // First-run example, disabled: shows the shape of a set. The parameter name is a placeholder.
        private static MarkerSet Example() => new MarkerSet
        {
            Name = "Example: door hardware",
            Enabled = false,
            Categories = { "OST_Doors" },
            Parameter = "Door Hardware",
            Entries =
            {
                new MarkerSet.Entry { Label = "Mag lock",  Match = MarkerSet.MatchKind.Contains, Value = "mag",  Color = "#E6007E", Icon = "lock" },
                new MarkerSet.Entry { Label = "Drop bolt", Match = MarkerSet.MatchKind.Contains, Value = "drop", Color = "#00A0E0", Icon = "dropbolt" },
            },
        };
    }
}
