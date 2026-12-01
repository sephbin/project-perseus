using System.Collections.Generic;
using Newtonsoft.Json;

namespace ProjectPerseus.models
{
    /// <summary>Where an edge type's edges come from (GRAPH_PLAN.md "Concepts").</summary>
    public enum EdgeSource
    {
        /// <summary>Built in, read from the Revit API (host, level, room...). Read only.</summary>
        Derived,
        /// <summary>User-defined on the server (django-perseus graph_edge_types.py), stored in the model by Perseus.</summary>
        Authored,
        /// <summary>A reference collection's members (collections/), edited in the Collections window.</summary>
        Collection,
    }

    /// <summary>
    /// A kind of relationship between elements, e.g. "In room" (furniture -> room) or "Serves room" (sign -> room).
    /// Direction is always from -> to; Label reads from the from side, InverseLabel from the to side. Derived types are
    /// built in (graph/DerivedEdgeTypes); authored ones come from GET /api/source/&lt;guid&gt;/graph/edge-types/ (JSON names
    /// below; graph/EdgeTypesCache); collections are presented as types by graph/EdgeTypeCatalog.
    /// </summary>
    public class GraphEdgeType
    {
        public const string PluginData = "plugin_data", Parameter = "parameter";

        /// <summary>Stable key, never renamed (derived: "host", "room", "to_room"...; collections: "collection:Name").</summary>
        [JsonProperty("key")] public string Key { get; set; } = "";
        /// <summary>Forward label: "In room".</summary>
        [JsonProperty("label")] public string Label { get; set; } = "";
        /// <summary>Inverse label: "Room contains".</summary>
        [JsonProperty("inverse_label")] public string InverseLabel { get; set; } = "";
        /// <summary>Colour "#RRGGBB" of its arrows and legend chip.</summary>
        [JsonProperty("color")] public string Color { get; set; } = "#00A3C4";
        /// <summary>One sentence for the tooltip.</summary>
        [JsonProperty("description")] public string Description { get; set; } = "";

        [JsonIgnore] public EdgeSource Source { get; set; }
        /// <summary>False when there is nothing sensible to draw an arrow to (types, levels): listed only.</summary>
        [JsonIgnore] public bool Drawable { get; set; } = true;

        // ── authored (server) ──
        /// <summary>Template object name ({{ ServesRoom.Number }}).</summary>
        [JsonProperty("name")] public string Name { get; set; } = "";
        /// <summary>Template object on the to element ({% for s in ServedBy %}); "" = none.</summary>
        [JsonProperty("inverse_name")] public string InverseName { get; set; } = "";
        [JsonProperty("enabled")] public bool Enabled { get; set; } = true;
        /// <summary>solid | dashed | dotted.</summary>
        [JsonProperty("line")] public string Line { get; set; } = "solid";
        /// <summary>Which elements can be the 'from' end (util/RuleFilter); empty group = any.</summary>
        [JsonProperty("from_filter")] public RuleFilterNode FromFilter { get; set; } = RuleFilterNode.NewGroup();
        [JsonProperty("to_filter")] public RuleFilterNode ToFilter { get; set; } = RuleFilterNode.NewGroup();
        /// <summary>one_to_one | many_to_one | one_to_many | many_to_many.</summary>
        [JsonProperty("cardinality")] public string Cardinality { get; set; } = "many_to_one";
        [JsonProperty("required")] public bool Required { get; set; }
        /// <summary>As set on the type: null = the layer default, else plugin_data | parameter.</summary>
        [JsonProperty("storage_mode")] public string StorageMode { get; set; }
        /// <summary>Parameter store base name ("" = Name); the naming prefix is added by the server (ParameterName).</summary>
        [JsonProperty("parameter")] public string ParameterBase { get; set; } = "";

        // ── served only (effective payload) ──
        /// <summary>Resolved storage: plugin_data | parameter.</summary>
        [JsonProperty("storage", NullValueHandling = NullValueHandling.Ignore)] public string Storage { get; set; }
        /// <summary>Resolved parameter name (prefix added) when Storage = parameter.</summary>
        [JsonProperty("parameter_name", NullValueHandling = NullValueHandling.Ignore)] public string ParameterName { get; set; }
        /// <summary>Layer it comes from: server | project | source.</summary>
        [JsonProperty("from", NullValueHandling = NullValueHandling.Ignore)] public string Layer { get; set; }

        [JsonIgnore] public bool IsDashed => Line == "dashed" || Line == "dotted";

        public GraphEdgeType Clone()
        {
            var c = (GraphEdgeType)MemberwiseClone();
            c.FromFilter = FromFilter?.Clone() ?? RuleFilterNode.NewGroup();
            c.ToFilter = ToFilter?.Clone() ?? RuleFilterNode.NewGroup();
            return c;
        }
    }

    /// <summary>GET /api/source/&lt;guid&gt;/graph/edge-types/: the model's effective authored edge types.</summary>
    public class EdgeTypesDto
    {
        [JsonProperty("default_storage")] public string DefaultStorage { get; set; } = GraphEdgeType.PluginData;
        [JsonProperty("edge_types")] public List<GraphEdgeType> EdgeTypes { get; set; } = new List<GraphEdgeType>();
        [JsonProperty("updated_at")] public string UpdatedAt { get; set; }
    }
}
