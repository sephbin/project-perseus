using System.Collections.Generic;

namespace ProjectPerseus.graph
{
    /// <summary>
    /// Sideways lanes for arrows that join the same two elements (a door's "In room" and "To room" both pointing at
    /// one room): edges between the same pair, either direction, get lanes centred on 0 in steps of 1
    /// (2 edges: -0.5, +0.5; 3 edges: -1, 0, +1), so the renderer fans them out instead of drawing them on top of
    /// each other. A lane is measured to the left of the pair's canonical direction (lower id -> higher id), so two
    /// opposite edges still separate. Pure.
    /// </summary>
    public static class EdgeLanes
    {
        /// <param name="pairs">(from, to) per edge, in edge order.</param>
        /// <returns>Lane per edge, same order, already signed for that edge's own direction.</returns>
        public static double[] Assign(IList<(long from, long to)> pairs)
        {
            var lanes = new double[pairs.Count];
            var groups = new Dictionary<(long, long), List<int>>();
            for (int i = 0; i < pairs.Count; i++)
            {
                var (a, b) = pairs[i];
                var key = a <= b ? (a, b) : (b, a);
                if (!groups.TryGetValue(key, out var list)) groups[key] = list = new List<int>();
                list.Add(i);
            }
            foreach (var kv in groups)
            {
                int n = kv.Value.Count;
                for (int k = 0; k < n; k++)
                {
                    int i = kv.Value[k];
                    double lane = k - (n - 1) / 2.0;
                    // Left of the canonical direction; an edge running the other way sees left/right swapped.
                    lanes[i] = pairs[i].from <= pairs[i].to ? lane : -lane;
                }
            }
            return lanes;
        }
    }
}
