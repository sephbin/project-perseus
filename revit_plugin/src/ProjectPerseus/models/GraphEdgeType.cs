namespace ProjectPerseus.models
{
    /// <summary>Where an edge type's edges come from (GRAPH_PLAN.md "Concepts").</summary>
    public enum EdgeSource
    {
        /// <summary>Built in, read from the Revit API (host, level, room...). Read only.</summary>
        Derived,
        /// <summary>User-defined, stored by Perseus (stage 3).</summary>
        Authored,
        /// <summary>A reference collection's members (collections/), edited in the Collections window.</summary>
        Collection,
    }

    /// <summary>
    /// A kind of relationship between elements, e.g. "In room" (furniture -> room) or "Serves room" (sign -> room).
    /// Direction is always from -> to; Label reads from the from side, InverseLabel from the to side.
    /// </summary>
    public class GraphEdgeType
    {
        /// <summary>Stable key, never renamed (derived: "host", "room", "to_room"...).</summary>
        public string Key { get; set; }
        /// <summary>Forward label: "In room".</summary>
        public string Label { get; set; }
        /// <summary>Inverse label: "Room contains".</summary>
        public string InverseLabel { get; set; }
        /// <summary>Colour "#RRGGBB" of its arrows and legend chip.</summary>
        public string Color { get; set; }
        public EdgeSource Source { get; set; }
        /// <summary>False when there is nothing sensible to draw an arrow to (types, levels): listed only.</summary>
        public bool Drawable { get; set; } = true;
        /// <summary>One sentence for the tooltip.</summary>
        public string Description { get; set; }
    }
}
