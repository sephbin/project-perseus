using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using Newtonsoft.Json;
using ProjectPerseus.federator;
using ProjectPerseus.logging;
using ProjectPerseus.models;

namespace ProjectPerseus.graph
{
    /// <summary>
    /// Authored relationships stored as plugin data (GRAPH_PLAN.md "plugin_data store", the default): add / remove
    /// records (models/GraphEdgeEvent) in the host model, one DataStorage per edit, append-only like mapping/LinkSyncLog,
    /// so connecting a sign to a room checks out neither (each record is owned by its author until they sync).
    /// graph/EdgeFold turns the records into the current edges.
    /// </summary>
    internal static class EdgeLog
    {
        private static readonly Guid SchemaGuid = new Guid("8C1D4E7A-2F63-4B9E-A5D0-6E3B7C91F2D4");
        private const string FJson = "EventsJson";
        private static readonly JsonSerializerSettings Json = new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore };

        private static Schema Schema(bool create) => create
            ? PluginDataStorage.EnsureSchema(SchemaGuid, "PerseusGraphEdgeEvents", "Project Perseus Graph: authored relationships between elements (add / remove records).",
                b => b.AddSimpleField(FJson, typeof(string)))
            : Autodesk.Revit.DB.ExtensibleStorage.Schema.Lookup(SchemaGuid);

        /// <summary>Writes the records as one DataStorage, inside the caller's open transaction.</summary>
        internal static void Append(Document doc, IList<GraphEdgeEvent> events)
        {
            if (events == null || events.Count == 0) return;
            string user = doc.Application.Username;
            foreach (var e in events)
            {
                if (string.IsNullOrEmpty(e.Id)) e.Id = Guid.NewGuid().ToString("N");
                if (e.Utc == default(DateTime)) e.Utc = DateTime.UtcNow;
                if (string.IsNullOrEmpty(e.Author)) e.Author = user;
            }
            var ds = DataStorage.Create(doc);
            var entity = new Entity(Schema(true));
            entity.Set(FJson, JsonConvert.SerializeObject(events, Json));
            ds.SetEntity(entity);
        }

        /// <summary>Every record in the model (unreadable records skipped and logged).</summary>
        internal static List<GraphEdgeEvent> All(Document doc)
        {
            var list = new List<GraphEdgeEvent>();
            var schema = Schema(false);
            if (schema == null) return list;
            foreach (var kv in PluginDataStorage.All(doc, schema))
            {
                try
                {
                    var batch = JsonConvert.DeserializeObject<List<GraphEdgeEvent>>(kv.Value.Get<string>(FJson));
                    if (batch != null) list.AddRange(batch);
                }
                catch (Exception ex) { Log.Info($"[Graph] unreadable relationship record {kv.Key.Id}: {ex.Message}"); }
            }
            return list;
        }
    }
}
