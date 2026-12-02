using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using ProjectPerseus.federator;
using ProjectPerseus.models;

namespace ProjectPerseus.graph
{
    /// <summary>
    /// Draws the Graph panel's edges in the model as arrows on the "graph" layer of federator/ChangeHighlightServer
    /// (DirectContext3D, GRAPH_PLAN.md "Drawing edges"): one arrow per edge whose type is shown and drawable and whose
    /// two ends have anchors, in its type's colour; edges joining the same two elements fan out (graph/EdgeLanes).
    /// Emphasised edges (rows selected in the panel) are bold; when some are emphasised the others fade.
    /// </summary>
    internal static class GraphScene
    {
        internal const string Layer = ChangeHighlightController.GraphLayer;

        /// <returns>How many arrows are drawn.</returns>
        internal static int Show(Document doc, GraphCollector.Result result, IEnumerable<GraphEdge> edges,
                                 Func<string, GraphEdgeType> typeOf, ICollection<string> emphasised)
        {
            if (doc == null || result == null || edges == null) { Clear(); return 0; }
            return ChangeHighlightController.ShowLinks(Layer, doc, Links(result, edges, typeOf, emphasised));
        }

        /// <summary>The arrows for some edges of a collection (also graph/RelationshipSetEngine's layer).</summary>
        internal static List<ChangeHighlightServer.Link> Links(GraphCollector.Result result, IEnumerable<GraphEdge> edges,
                                                               Func<string, GraphEdgeType> typeOf, ICollection<string> emphasised)
        {
            if (result == null || edges == null) return new List<ChangeHighlightServer.Link>();
            var drawable = new List<(GraphEdge edge, GraphCollector.Node a, GraphCollector.Node b, GraphEdgeType type)>();
            foreach (var e in edges)
            {
                var type = typeOf(e.TypeKey);
                if (type == null || !type.Drawable) continue;
                if (!result.Nodes.TryGetValue(e.FromId, out var a) || !result.Nodes.TryGetValue(e.ToId, out var b)) continue;
                if (a.Min == null || (b.Min == null && e.ToPoint == null)) continue;
                drawable.Add((e, a, b, type));
            }
            var lanes = EdgeLanes.Assign(drawable.Select(d => (d.edge.FromId, d.edge.ToId)).ToList());
            bool focus = emphasised != null && emphasised.Count > 0;
            var links = new List<ChangeHighlightServer.Link>(drawable.Count);
            for (int i = 0; i < drawable.Count; i++)
            {
                var (e, a, b, type) = drawable[i];
                Rgb(type.Color, out byte r, out byte g, out byte bl);
                double[] toMin = b.Min, toMax = b.Max;
                if (e.ToPoint != null)
                {
                    const double h = 0.15;
                    toMin = new[] { e.ToPoint[0] - h, e.ToPoint[1] - h, e.ToPoint[2] - h };
                    toMax = new[] { e.ToPoint[0] + h, e.ToPoint[1] + h, e.ToPoint[2] + h };
                }
                bool emph = focus && emphasised.Contains(e.Key);
                links.Add(new ChangeHighlightServer.Link
                {
                    FromMin = a.Min, FromMax = a.Max, ToMin = toMin, ToMax = toMax,
                    R = r, G = g, B = bl,
                    Emphasis = emph,
                    Faded = focus && !emph,
                    Dashed = type.IsDashed,
                    Lane = lanes[i],
                    Key = e.Key,
                });
            }
            return links;
        }

        internal static void Clear() => ChangeHighlightController.ShowLinks(Layer, null, null);

        /// <summary>"#RRGGBB" -> bytes; grey when it doesn't parse.</summary>
        internal static void Rgb(string hex, out byte r, out byte g, out byte b)
        {
            r = g = b = 128;
            if (string.IsNullOrEmpty(hex)) return;
            string h = hex.TrimStart('#');
            if (h.Length != 6 || !int.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int v)) return;
            r = (byte)(v >> 16); g = (byte)(v >> 8); b = (byte)v;
        }
    }
}
