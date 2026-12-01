namespace ProjectPerseus.models
{
    /// <summary>
    /// One relationship between two elements of the open model: edge type + from element -> to element, with the names
    /// and categories the Graph panel lists. Anchors are what the arrow is drawn between (host coordinates, feet).
    /// </summary>
    public class GraphEdge
    {
        public string TypeKey { get; set; }
        public long FromId { get; set; }
        public long ToId { get; set; }
        public string FromName { get; set; }
        public string ToName { get; set; }
        public string FromCategory { get; set; }
        public string ToCategory { get; set; }

        /// <summary>Optional point the arrow should end at instead of the to element's anchor box (e.g. the nearest
        /// point on a hosting wall), host feet; null = use the to element's anchor.</summary>
        public double[] ToPoint { get; set; }

        /// <summary>Unique per edge: "type|from|to".</summary>
        public string Key => $"{TypeKey}|{FromId}|{ToId}";
    }
}
