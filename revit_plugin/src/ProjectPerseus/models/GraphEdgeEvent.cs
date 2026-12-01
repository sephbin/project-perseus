using System;
using Newtonsoft.Json;

namespace ProjectPerseus.models
{
    /// <summary>
    /// One change to an authored relationship kept as plugin data (graph/EdgeLog, GRAPH_PLAN.md "plugin_data store"):
    /// add or remove an edge of a type between two elements, by UniqueId. Records are append-only; the current edges
    /// are the fold of all of them (graph/EdgeFold). Short JSON names: a model may hold thousands.
    /// </summary>
    public class GraphEdgeEvent
    {
        public const string Add = "add", Remove = "remove";

        [JsonProperty("id")] public string Id { get; set; }
        /// <summary>Edge type key.</summary>
        [JsonProperty("t")] public string Type { get; set; }
        /// <summary>add | remove.</summary>
        [JsonProperty("op")] public string Op { get; set; } = Add;
        /// <summary>From element UniqueId.</summary>
        [JsonProperty("f")] public string From { get; set; }
        /// <summary>To element UniqueId; a remove with no To removes every edge of the type from From.</summary>
        [JsonProperty("to", NullValueHandling = NullValueHandling.Ignore)] public string To { get; set; }
        /// <summary>The to element's name when written (repair / display when it is gone).</summary>
        [JsonProperty("n", NullValueHandling = NullValueHandling.Ignore)] public string ToName { get; set; }
        [JsonProperty("by", NullValueHandling = NullValueHandling.Ignore)] public string Author { get; set; }
        [JsonProperty("at")] public DateTime Utc { get; set; }
    }
}
