using System;
using System.Collections.Generic;
using System.Linq;
using ProjectPerseus.models;

namespace ProjectPerseus.graph
{
    /// <summary>
    /// The current authored edges kept as plugin data: every add / remove record (graph/EdgeLog) replayed oldest first
    /// (time, then id, so every user gets the same answer). An add of a type whose 'from' end holds one edge
    /// (many_to_one / one_to_one) replaces that element's earlier edge of the type; a remove without a 'to' clears every
    /// edge of the type from the element. Pure; tested in ProjectPerseusTests/GraphTest.cs.
    /// </summary>
    public static class EdgeFold
    {
        /// <summary>One current edge: type, from / to UniqueIds, the to element's name when written, who / when.</summary>
        public sealed class Edge
        {
            public string Type, From, To, ToName, Author;
            public DateTime Utc;
            public string Key => $"{Type}|{From}|{To}";
        }

        /// <summary>Cardinalities whose 'from' end holds at most one edge.</summary>
        public static bool SingleFrom(string cardinality) => cardinality == "many_to_one" || cardinality == "one_to_one";

        /// <summary>Cardinalities whose 'to' end receives at most one edge.</summary>
        public static bool SingleTo(string cardinality) => cardinality == "one_to_many" || cardinality == "one_to_one";

        /// <param name="singleFrom">Edge type key -> true when its 'from' end holds one edge (unknown types: false).</param>
        public static List<Edge> Fold(IEnumerable<GraphEdgeEvent> events, Func<string, bool> singleFrom)
        {
            var current = new Dictionary<string, Edge>();                       // key -> edge
            var byFrom = new Dictionary<string, HashSet<string>>();             // type|from -> keys
            foreach (var e in (events ?? Enumerable.Empty<GraphEdgeEvent>())
                         .Where(e => e != null && !string.IsNullOrEmpty(e.Type) && !string.IsNullOrEmpty(e.From))
                         .OrderBy(e => e.Utc).ThenBy(e => e.Id ?? "", StringComparer.Ordinal))
            {
                string group = e.Type + "|" + e.From;
                if (!byFrom.TryGetValue(group, out var keys)) byFrom[group] = keys = new HashSet<string>();
                if (e.Op == GraphEdgeEvent.Remove)
                {
                    foreach (var k in keys.Where(k => string.IsNullOrEmpty(e.To) || current[k].To == e.To).ToList())
                    {
                        current.Remove(k);
                        keys.Remove(k);
                    }
                    continue;
                }
                if (string.IsNullOrEmpty(e.To)) continue;
                if (singleFrom != null && singleFrom(e.Type))
                {
                    foreach (var k in keys) current.Remove(k);
                    keys.Clear();
                }
                var edge = new Edge { Type = e.Type, From = e.From, To = e.To, ToName = e.ToName, Author = e.Author, Utc = e.Utc };
                current[edge.Key] = edge;
                keys.Add(edge.Key);
            }
            return current.Values.ToList();
        }

        /// <summary>
        /// Records that rebuild <paramref name="edges"/> from nothing (compaction of one author's records). Each keeps its
        /// time so later records by others still win.
        /// </summary>
        public static List<GraphEdgeEvent> Snapshot(IEnumerable<Edge> edges) =>
            (edges ?? Enumerable.Empty<Edge>()).Select(x => new GraphEdgeEvent
            {
                Id = Guid.NewGuid().ToString("N"), Type = x.Type, Op = GraphEdgeEvent.Add, From = x.From, To = x.To,
                ToName = x.ToName, Author = x.Author, Utc = x.Utc,
            }).ToList();
    }
}
