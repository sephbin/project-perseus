using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using ProjectPerseus.auth;
using ProjectPerseus.logging;
using ProjectPerseus.models;
using ProjectPerseus.web;

namespace ProjectPerseus.graph
{
    /// <summary>
    /// Per-model cache of GET /api/source/&lt;guid&gt;/graph/edge-types/ (django-perseus perseus/graph_edge_types.py: the
    /// server-wide, project and model edge types merged, disabled ones left out). Loaded on DocumentOpened
    /// (SyncOrchestrator), refreshed by the Graph panel and after the Relationship Types editor saves. No network on the
    /// UI thread except LoadNow from a command or a Task.
    /// </summary>
    internal static class EdgeTypesCache
    {
        private static readonly ConcurrentDictionary<string, EdgeTypesDto> _cache = new ConcurrentDictionary<string, EdgeTypesDto>();

        /// <summary>Raised (any thread) after a model's edge types were (re)loaded.</summary>
        internal static event Action<string> Loaded;

        internal static void LoadAsync(string docGuid, string baseUrl)
        {
            if (string.IsNullOrEmpty(docGuid) || string.IsNullOrEmpty(baseUrl)) return;
            Task.Run(() => LoadNow(docGuid, baseUrl));
        }

        /// <summary>Synchronous fetch; null when the server could not be reached (or predates Graph).</summary>
        internal static EdgeTypesDto LoadNow(string docGuid, string baseUrl)
        {
            if (string.IsNullOrEmpty(docGuid) || string.IsNullOrEmpty(baseUrl)) return null;
            try
            {
                string json = WebHelper.Get($"{baseUrl.TrimEnd('/')}/api/source/{docGuid}/graph/edge-types/",
                    AuthService.GetAuthTokenSafely(), null, AuthService.GetAuthSchemeSafely());
                var dto = JsonConvert.DeserializeObject<EdgeTypesDto>(json) ?? new EdgeTypesDto();
                dto.EdgeTypes = (dto.EdgeTypes ?? new List<GraphEdgeType>())
                    .Where(t => t != null && t.Enabled && !string.IsNullOrWhiteSpace(t.Key)).ToList();
                foreach (var t in dto.EdgeTypes)
                {
                    t.Source = EdgeSource.Authored;
                    t.Drawable = true;
                    if (string.IsNullOrWhiteSpace(t.Label)) t.Label = t.Name;
                }
                _cache[docGuid] = dto;
                Log.Info($"[EdgeTypesCache] {docGuid}: " + (dto.EdgeTypes.Count == 0 ? "no relationship types" :
                    string.Join("; ", dto.EdgeTypes.Select(t => $"{t.Key} '{t.Label}' {t.Cardinality} {t.Storage}"))) +
                    $" (default storage {dto.DefaultStorage})");
                try { Loaded?.Invoke(docGuid); } catch (Exception ex) { Log.Info($"[EdgeTypesCache] listener: {ex.Message}"); }
                return dto;
            }
            catch (Exception ex)
            {
                Log.Info($"[EdgeTypesCache] no relationship types for {docGuid} ({ex.Message}).");
                return null;
            }
        }

        internal static EdgeTypesDto Get(string docGuid) =>
            docGuid != null && _cache.TryGetValue(docGuid, out var dto) ? dto : null;

        internal static void Remove(string docGuid)
        {
            if (!string.IsNullOrEmpty(docGuid)) _cache.TryRemove(docGuid, out _);
        }
    }
}
