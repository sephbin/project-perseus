using System;
using System.Collections.Generic;
using System.Linq;

namespace ProjectPerseus.graph
{
    /// <summary>
    /// A Graph panel element filter (which elements show their edges, and the From / To ends of the listed edges):
    /// categories left unticked are out, and an optional name text. Text terms are separated by commas: plain terms =
    /// the name contains any of them, "!term" = the name must not contain it (case-insensitive), e.g.
    /// "office, meeting, !store". Category or name may match: a term also matches the category text, so "door" works
    /// without touching the tick list. Empty filter = everything. Pure.
    /// </summary>
    public class NodeFilter
    {
        private readonly HashSet<string> _hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private List<string> _any = new List<string>(), _none = new List<string>();
        private string _text = "";

        /// <summary>Categories left unticked (not shown).</summary>
        public ICollection<string> HiddenCategories => _hidden;

        public string Text
        {
            get => _text;
            set
            {
                _text = value ?? "";
                var terms = _text.Split(',').Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
                _none = terms.Where(t => t.StartsWith("!")).Select(t => t.Substring(1).Trim()).Where(t => t.Length > 0).ToList();
                _any = terms.Where(t => !t.StartsWith("!")).ToList();
            }
        }

        /// <summary>True when the filter lets everything through.</summary>
        public bool IsEmpty => _hidden.Count == 0 && _any.Count == 0 && _none.Count == 0;

        public void SetHidden(IEnumerable<string> categories)
        {
            _hidden.Clear();
            if (categories != null) foreach (var c in categories) if (c != null) _hidden.Add(c);
        }

        public bool Matches(string category, string name)
        {
            category = category ?? "";
            name = name ?? "";
            if (_hidden.Contains(category)) return false;
            bool Has(string term) =>
                name.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0 || category.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0;
            if (_none.Any(Has)) return false;
            return _any.Count == 0 || _any.Any(Has);
        }
    }
}
