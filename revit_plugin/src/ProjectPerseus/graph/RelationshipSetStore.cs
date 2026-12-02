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

namespace ProjectPerseus.graph
{
    /// <summary>
    /// Relationship Viewer sets (models/RelationshipSet), kept exactly like parameter marker sets (markers/MarkerSetStore,
    /// whose logic this follows):
    ///   Private sets: the user's library at %AppData%\ProjectPerseus\relationship_sets.json AND on the server
    ///     (django-perseus marker_sets.py, kind 'graph', keyed by the Windows user): pushed a few seconds after edits; a
    ///     newer server copy replaces the local one when nothing is unpushed. Offline = local file only.
    ///   Published sets: published server-wide, to the active model's project or to the active model; read-only here
    ///     (edit a copy, then publish it again to replace). Enabled is per user (Prefs).
    /// State is touched on the Revit main thread; network calls run on the thread pool and marshal back.
    /// </summary>
    internal static class RelationshipSetStore
    {
        private static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ProjectPerseus", "relationship_sets.json");
        private static readonly TimeSpan PushDelay = TimeSpan.FromSeconds(3);
        private const string Api = "graph-sets";

        private class FileModel
        {
            public int Version { get; set; } = 1;
            /// <summary>The relationships eye in the status bar (config/OverlayVisibility.RelationshipsVisible).</summary>
            public bool ShowRelationships { get; set; } = true;
            public List<RelationshipSet> Sets { get; set; } = new List<RelationshipSet>();
            /// <summary>Per published set (RelationshipSet.Key): this user's switch.</summary>
            public Dictionary<string, bool> Prefs { get; set; } = new Dictionary<string, bool>();
            public bool Dirty { get; set; }
            public string SyncedAt { get; set; } = "";
        }

        private static FileModel _data;
        private static Dispatcher _ui;
        private static string _activeSource = "";
        private static readonly Dictionary<string, List<RelationshipSet>> _published = new Dictionary<string, List<RelationshipSet>>();
        private static readonly HashSet<string> _loading = new HashSet<string>();
        private static Timer _pushTimer;
        private static int _editVersion;
        private static bool _pushing, _serverTooOld;
        private static DateTime _noPushBefore = DateTime.MinValue;

        private const string TooOldNote =
            "This Perseus server doesn't support shared relationship sets yet (it needs a django-perseus update): your sets are saved on this computer only.";

        private static bool Is404(Exception ex) =>
            ex is System.Net.WebException wex && PairingSession.StatusOf(wex) == System.Net.HttpStatusCode.NotFound;

        /// <summary>Raised after any change (edited, added, removed, switched, loaded).</summary>
        internal static event Action Changed;
        /// <summary>Raised when the lists were replaced from the server (the panel re-reads them).</summary>
        internal static event Action Reloaded;

        /// <summary>Last server problem ("" = fine).</summary>
        internal static string ServerNote { get; private set; } = "";

        internal static List<RelationshipSet> Sets { get { EnsureLoaded(); return _data.Sets; } }

        /// <summary>Published sets for the active model (server-wide only when no model is active or loaded yet).</summary>
        internal static List<RelationshipSet> Published
        {
            get
            {
                EnsureLoaded();
                if (_published.TryGetValue(_activeSource ?? "", out var list)) return list;
                return _published.TryGetValue("", out var server) ? server : new List<RelationshipSet>();
            }
        }

        internal static IEnumerable<RelationshipSet> AllSets => Sets.Concat(Published);
        internal static string ActiveSource => _activeSource ?? "";
        internal static bool AnyEnabled => AllSets.Any(s => s.Enabled);

        /// <summary>Relationship arrows shown (the relationships eye); kept in the local file only (a per-computer view setting).</summary>
        internal static bool ShowRelationships
        {
            get { EnsureLoaded(); return _data.ShowRelationships; }
            set
            {
                EnsureLoaded();
                if (_data.ShowRelationships == value) return;
                _data.ShowRelationships = value;
                Save();
                RaiseChanged();
            }
        }

        /// <summary>Once on the Revit main thread (OnStartup): loads the local library; the server is asked when a model opens.</summary>
        internal static void Initialize()
        {
            _ui = Dispatcher.CurrentDispatcher;
            EnsureLoaded();
        }

        /// <summary>After editing a set in place (or switching one): saves, pushes later, tells the engine.</summary>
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

        internal static void Add(RelationshipSet set) { Sets.Add(set); NotifyChanged(); }
        internal static void Remove(RelationshipSet set) { Sets.Remove(set); NotifyChanged(); }

        /// <summary>A private, editable copy of a published set; publishing the copy again replaces the original.</summary>
        internal static RelationshipSet CopyToPrivate(RelationshipSet published)
        {
            var copy = published.Clone();
            Normalise(copy);
            copy.PublishedId = published.Id;
            copy.Id = Guid.NewGuid().ToString("N");
            copy.Enabled = published.Enabled;
            published.Enabled = false; // don't draw the original and the copy twice
            Sets.Add(copy);
            NotifyChanged();
            return copy;
        }

        internal static List<RelationshipSet> PublishedCopiesOf(RelationshipSet set) =>
            set == null || set.IsPublished ? new List<RelationshipSet>() : Published.Where(p => p.Id == set.PublishId).ToList();

        // ── Active model ─────────────────────────────────────────────────────

        internal static void SetActiveSource(string guid)
        {
            guid = guid ?? "";
            if (guid == _activeSource) return;
            _activeSource = guid;
            if (guid.Length > 0 && !_published.ContainsKey(guid)) LoadAsync(guid);
            RaiseReloaded();
        }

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

        internal static void Refresh() => LoadAsync(_activeSource);

        // ── Server: load ─────────────────────────────────────────────────────

        private static string BaseUrl()
        {
            string url = null;
            try { url = config.Config.Instance.BaseUrl; } catch { /* no settings yet */ }
            return string.IsNullOrWhiteSpace(url) ? null : url.TrimEnd('/');
        }

        private static void LoadAsync(string guid)
        {
            string key = guid ?? "";
            string baseUrl = BaseUrl();
            if (baseUrl == null || _ui == null || !_loading.Add(key)) return;
            string url = key.Length > 0 ? $"{baseUrl}/api/source/{key}/{Api}/" : $"{baseUrl}/api/{Api}/";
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
                        Log.Info($"[RelationshipSetStore] sets not loaded from the server ({error}); using the local library.");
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
            var list = new List<RelationshipSet>();
            foreach (var row in dto["published"] as JArray ?? new JArray())
            {
                try
                {
                    var set = row["set"]?.ToObject<RelationshipSet>();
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
                catch (Exception ex) { Log.Info($"[RelationshipSetStore] published set skipped: {ex.Message}"); }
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
                        var sets = lib["sets"]?.ToObject<List<RelationshipSet>>() ?? new List<RelationshipSet>();
                        foreach (var s in sets) Normalise(s);
                        _data.Sets = sets;
                        _data.Prefs = lib["prefs"]?.ToObject<Dictionary<string, bool>>() ?? new Dictionary<string, bool>();
                        _data.SyncedAt = updated;
                        Save();
                        Log.Info($"[RelationshipSetStore] private sets updated from the server ({sets.Count}).");
                    }
                    catch (Exception ex) { Log.Warn($"[RelationshipSetStore] private library from the server unreadable: {ex.Message}"); }
                }
                else if (_data.Dirty) SchedulePush(TimeSpan.Zero);
            }
            else if (_data.Sets.Count > 0 && dto.Value<string>("windows_user")?.Length > 0)
            {
                _data.Dirty = true;          // first time on this server: upload the local library
                SchedulePush(TimeSpan.Zero);
            }
            ApplyPrefs();
            Log.Info($"[RelationshipSetStore] {(key.Length > 0 ? "model " + key : "server")}: {list.Count} published relationship set(s).");
            RaiseReloaded();
        }

        private static void ApplyPrefs()
        {
            foreach (var set in _published.Values.SelectMany(l => l))
                set.Enabled = _data.Prefs.TryGetValue(set.Key, out bool on) && on;
        }

        private static void CapturePrefs()
        {
            foreach (var set in _published.Values.SelectMany(l => l))
            {
                if (set.Enabled) _data.Prefs[set.Key] = true;
                else _data.Prefs.Remove(set.Key);
            }
        }

        // ── Server: push the private library ─────────────────────────────────

        private static void SchedulePush(TimeSpan delay)
        {
            if (_ui == null) return;
            if (_pushTimer == null) _pushTimer = new Timer(_ => RunOnUi(Push), null, Timeout.Infinite, Timeout.Infinite);
            _pushTimer.Change(delay, Timeout.InfiniteTimeSpan);
        }

        private static void Push()
        {
            if (!_data.Dirty || _serverTooOld) return;
            string baseUrl = BaseUrl();
            if (baseUrl == null) return;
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
                    var resp = JObject.Parse(WebHelper.Put($"{baseUrl}/api/{Api}/private/", AuthService.GetAuthTokenSafely(),
                                                          body, AuthService.GetAuthSchemeSafely(), 15000));
                    updated = resp.Value<string>("updated_at") ?? "";
                }
                catch (Exception ex) { error = PairingSession.Describe(ex); notFound = Is404(ex); }
                RunOnUi(() =>
                {
                    _pushing = false;
                    if (error != null)
                    {
                        if (notFound) { _serverTooOld = true; ServerNote = TooOldNote; return; }
                        Log.Info($"[RelationshipSetStore] private sets not saved to the server ({error}); retrying in 2 minutes.");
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

        /// <summary>Publishes a set to a scope (server / project / source). Null, or why it failed.</summary>
        internal static string Publish(RelationshipSet set, string scope, string sourceGuid, Action<string, bool> status)
        {
            string baseUrl = BaseUrl();
            if (baseUrl == null) return "No Perseus server is set (Settings).";
            var copy = JObject.FromObject(set);
            copy["Id"] = set.PublishId;
            copy.Remove("PublishedId");
            string body = new JObject { ["scope"] = scope, ["set"] = copy }.ToString(Formatting.None);
            string endpoint = string.IsNullOrEmpty(sourceGuid) ? $"{baseUrl}/api/{Api}/publish/" : $"{baseUrl}/api/source/{sourceGuid}/{Api}/publish/";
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

        /// <summary>Removes a published set. Null, or why it failed.</summary>
        internal static string Unpublish(RelationshipSet set, string sourceGuid, Action<string, bool> status)
        {
            string baseUrl = BaseUrl();
            if (baseUrl == null || set?.Published == null) return "Nothing to unpublish.";
            string body = new JObject { ["scope"] = set.Published.Scope, ["set_id"] = set.Id }.ToString(Formatting.None);
            string endpoint = string.IsNullOrEmpty(sourceGuid) ? $"{baseUrl}/api/{Api}/unpublish/" : $"{baseUrl}/api/source/{sourceGuid}/{Api}/unpublish/";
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
                LoadAsync(sourceGuid);
            });
            return null;
        }

        // ── Local file ───────────────────────────────────────────────────────

        private static void EnsureLoaded()
        {
            if (_data != null) return;
            try
            {
                if (File.Exists(FilePath)) _data = JsonConvert.DeserializeObject<FileModel>(File.ReadAllText(FilePath));
            }
            catch (Exception ex)
            {
                Log.Warn($"[RelationshipSetStore] could not read {FilePath}: {ex.Message}");
                try { File.Copy(FilePath, FilePath + ".bad", true); } catch { /* keep going with an empty library */ }
            }
            if (_data == null) _data = new FileModel();
            if (_data.Sets == null) _data.Sets = new List<RelationshipSet>();
            if (_data.Prefs == null) _data.Prefs = new Dictionary<string, bool>();
            foreach (var s in _data.Sets) Normalise(s);
        }

        private static void Normalise(RelationshipSet s)
        {
            if (string.IsNullOrEmpty(s.Id)) s.Id = Guid.NewGuid().ToString("N");
            if (string.IsNullOrWhiteSpace(s.Name)) s.Name = "Relationship set";
            if (s.ShowFilter == null) s.ShowFilter = RuleFilterNode.NewGroup();
            if (s.FromFilter == null) s.FromFilter = RuleFilterNode.NewGroup();
            if (s.ToFilter == null) s.ToFilter = RuleFilterNode.NewGroup();
            if (s.HiddenTypes == null) s.HiddenTypes = new List<string>();
            if (s.Views == null) s.Views = new List<MarkerSet.ViewRef>();
            if (s.ViewRegex == null) s.ViewRegex = "";
            if (s.PublishedId == null) s.PublishedId = "";
            if (s.Description == null) s.Description = "";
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
            catch (Exception ex) { Log.Warn($"[RelationshipSetStore] save failed: {ex.Message}"); }
        }

        private static void RunOnUi(Action action)
        {
            void Safe()
            {
                try { action(); }
                catch (Exception ex) { Log.Warn($"[RelationshipSetStore] {ex.Message}"); }
            }
            if (_ui == null || _ui.CheckAccess()) Safe();
            else _ui.BeginInvoke(DispatcherPriority.Background, (Action)Safe);
        }

        private static void RaiseChanged()
        {
            try { Changed?.Invoke(); }
            catch (Exception ex) { Log.Warn($"[RelationshipSetStore] change handler failed: {ex.Message}"); }
        }

        private static void RaiseReloaded()
        {
            try { Reloaded?.Invoke(); }
            catch (Exception ex) { Log.Warn($"[RelationshipSetStore] reload handler failed: {ex.Message}"); }
            RaiseChanged();
        }
    }
}
