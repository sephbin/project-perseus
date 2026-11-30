using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using ProjectPerseus.logging;
using ProjectPerseus.models;
using ARDB = Autodesk.Revit.DB;

namespace ProjectPerseus.collections
{
    /// <summary>
    /// The user's allowed-members filters (models/MemberFilterSettings) per project + collection, at
    /// %AppData%\ProjectPerseus\collection_filters.json, so every Collections panel opened later (any model of the
    /// project) starts with them. Project = Project Information number, else name (Revit's placeholders ignored),
    /// else the model GUID / title. UI thread only (the panel).
    /// </summary>
    internal static class MemberFilterStore
    {
        private static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ProjectPerseus", "collection_filters.json");

        private static Dictionary<string, MemberFilterSettings> _all;

        /// <summary>The project part of the key. API context.</summary>
        internal static string ProjectKey(ARDB.Document doc, string modelGuid)
        {
            try
            {
                var pi = doc?.ProjectInformation;
                string number = (pi?.Number ?? "").Trim();
                if (number.Length > 0 && !number.Equals("Project Number", StringComparison.OrdinalIgnoreCase)) return "number:" + number.ToLowerInvariant();
                string name = (pi?.Name ?? "").Trim();
                if (name.Length > 0 && !name.Equals("Project Name", StringComparison.OrdinalIgnoreCase)) return "name:" + name.ToLowerInvariant();
            }
            catch (Exception ex) { Log.Info($"[Collections] project info: {ex.Message}"); }
            if (!string.IsNullOrEmpty(modelGuid)) return "model:" + modelGuid.ToLowerInvariant();
            return "title:" + (doc?.Title ?? "").ToLowerInvariant();
        }

        internal static string Key(string projectKey, string collection) => projectKey + "|" + (collection ?? "").Trim().ToLowerInvariant();

        /// <summary>A copy of the saved filters (empty settings when none).</summary>
        internal static MemberFilterSettings Load(string key)
        {
            EnsureLoaded();
            return key != null && _all.TryGetValue(key, out var s) && s != null ? s.Copy() : new MemberFilterSettings();
        }

        internal static void Save(string key, MemberFilterSettings s)
        {
            if (key == null) return;
            EnsureLoaded();
            if (s == null || (s.Rules.Count == 0 && !s.HideUsed)) _all.Remove(key);
            else _all[key] = s.Copy();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(_all, Formatting.Indented));
                if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
                else File.Move(tmp, FilePath);
            }
            catch (Exception ex) { Log.Warn($"[Collections] couldn't save member filters: {ex.Message}"); }
        }

        private static void EnsureLoaded()
        {
            if (_all != null) return;
            _all = new Dictionary<string, MemberFilterSettings>();
            try
            {
                if (File.Exists(FilePath))
                    _all = JsonConvert.DeserializeObject<Dictionary<string, MemberFilterSettings>>(File.ReadAllText(FilePath))
                           ?? new Dictionary<string, MemberFilterSettings>();
            }
            catch (Exception ex) { Log.Warn($"[Collections] couldn't read member filters: {ex.Message}"); }
        }
    }
}
