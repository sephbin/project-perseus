using System.Collections.Generic;
using System.Linq;
using ProjectPerseus.models;

namespace ProjectPerseus.graph
{
    /// <summary>
    /// Every edge type the Graph panel knows for one model: Revit's own (graph/DerivedEdgeTypes), the authored ones from
    /// the server (graph/EdgeTypesCache) and the model's reference collections presented as edge types (key
    /// "collection:&lt;name&gt;", owner -> member; read only here, edited in the Collections window). Built from the caches,
    /// no Revit API: cheap to rebuild whenever the panel refills.
    /// </summary>
    internal sealed class EdgeTypeCatalog
    {
        internal const string CollectionPrefix = "collection:";
        private static readonly string[] CollectionColors = { "#0B7285", "#C2410C", "#4D7C0F", "#9D174D", "#1D4ED8" };

        private readonly Dictionary<string, GraphEdgeType> _byKey = new Dictionary<string, GraphEdgeType>();
        internal IReadOnlyList<GraphEdgeType> All { get; }
        internal IReadOnlyList<CollectionDto> Collections { get; }
        /// <summary>The server list it was built from (null when none): graph/GraphIndex rebuilds when it changes.</summary>
        internal EdgeTypesDto Source { get; }

        private EdgeTypeCatalog(List<GraphEdgeType> all, List<CollectionDto> collections, EdgeTypesDto source)
        {
            All = all;
            Collections = collections;
            Source = source;
            foreach (var t in all) _byKey[t.Key] = t;
        }

        /// <summary>The catalogue for a model GUID (null GUID = Revit's own types only).</summary>
        internal static EdgeTypeCatalog For(string docGuid)
        {
            var all = DerivedEdgeTypes.All.ToList();
            var authored = docGuid == null ? null : EdgeTypesCache.Get(docGuid);
            foreach (var t in authored?.EdgeTypes ?? new List<GraphEdgeType>())
                if (!all.Any(x => x.Key == t.Key)) all.Add(t);
            var cols = (docGuid == null ? null : collections.CollectionsCache.Get(docGuid))?.Collections ?? new List<CollectionDto>();
            int i = 0;
            foreach (var c in cols)
            {
                all.Add(new GraphEdgeType
                {
                    Key = CollectionPrefix + c.Name,
                    Label = c.Name,
                    InverseLabel = "In " + c.Name,
                    Color = CollectionColors[i++ % CollectionColors.Length],
                    Source = EdgeSource.Collection,
                    // Types have no position: a collection between types is listed only.
                    Drawable = !c.OnType && !c.TargetsTypes,
                    Description = $"Reference collection: {(c.OnType ? "types" : "instances")} holding {(c.TargetsTypes ? "types" : "instances")}" +
                                  (string.IsNullOrWhiteSpace(c.Description) ? "" : $" ({c.Description})") + ". Edit members in the Collections window.",
                });
            }
            return new EdgeTypeCatalog(all, cols, authored);
        }

        internal GraphEdgeType Get(string key) => key != null && _byKey.TryGetValue(key, out var t) ? t : null;

        internal static bool IsCollection(string key) => key != null && key.StartsWith(CollectionPrefix);
    }
}
