using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using ProjectPerseus.models;

namespace ProjectPerseus.util
{
    /// <summary>
    /// Evaluates a compound element filter (models/RuleFilterNode): groups combine their enabled rules and sub-groups
    /// by all (AND) / any (OR) / none (NOT any); an empty group (or one whose rules are all disabled) is neutral and
    /// lets everything through. Values come from a callback (field, parameter) -> text, so the same filter runs on live
    /// elements (graph/ElementFacts) and on a snapshot (the editor's live count). Text comparisons are
    /// case-insensitive; "one of" takes values separated by ';'; numeric operators read the first number in the text
    /// (so "2100 mm" > 2000). A missing value counts as empty. Pure; tested in ProjectPerseusTests/RuleFilterTest.cs.
    /// </summary>
    public static class RuleFilter
    {
        /// <summary>Fields a rule can read, in menu order.</summary>
        public static readonly string[] Fields = { "Category", "Family", "Type", "Name", "Level", "Workset", "Id", "Parameter" };

        /// <summary>Operators: key, label, takes a value.</summary>
        public static readonly (string key, string label, bool value)[] Ops =
        {
            ("equals", "is", true), ("not_equals", "is not", true),
            ("one_of", "is one of", true), ("not_one_of", "is not one of", true),
            ("contains", "contains", true), ("not_contains", "doesn't contain", true),
            ("starts_with", "starts with", true), ("ends_with", "ends with", true),
            ("regex", "matches regex", true), ("not_regex", "doesn't match regex", true),
            ("empty", "is empty", false), ("not_empty", "has a value", false),
            ("gt", ">", true), ("ge", "≥", true), ("lt", "<", true), ("le", "≤", true),
        };

        public static string OpLabel(string op) => Ops.FirstOrDefault(o => o.key == op).label ?? op;
        public static bool OpTakesValue(string op) => Ops.FirstOrDefault(o => o.key == op).value;

        /// <summary>True when the filter has no enabled rule anywhere (lets everything through).</summary>
        public static bool IsEmpty(RuleFilterNode node)
        {
            if (node == null) return true;
            if (!node.IsGroup) return !node.Enabled;
            return node.Children == null || node.Children.All(IsEmpty);
        }

        public static bool Matches(RuleFilterNode node, Func<string, string, string> value)
        {
            if (node == null) return true;
            if (!node.IsGroup) return !node.Enabled || MatchesRule(node, value);
            var active = (node.Children ?? new List<RuleFilterNode>()).Where(c => !IsEmpty(c)).ToList();
            if (active.Count == 0) return true;
            switch (node.Mode)
            {
                case RuleFilterNode.Any: return active.Any(c => Matches(c, value));
                case RuleFilterNode.None: return !active.Any(c => Matches(c, value));
                default: return active.All(c => Matches(c, value));
            }
        }

        private static bool MatchesRule(RuleFilterNode r, Func<string, string, string> value)
        {
            string v = (r.Field == "Parameter" && string.IsNullOrWhiteSpace(r.Parameter)) ? null : value(r.Field, r.Parameter);
            v = v ?? "";
            string want = r.Value ?? "";
            const StringComparison ci = StringComparison.OrdinalIgnoreCase;
            switch (r.Op)
            {
                case "equals": return string.Equals(v.Trim(), want.Trim(), ci);
                case "not_equals": return !string.Equals(v.Trim(), want.Trim(), ci);
                case "one_of": return SplitList(want).Any(w => string.Equals(v.Trim(), w, ci));
                case "not_one_of": return !SplitList(want).Any(w => string.Equals(v.Trim(), w, ci));
                case "contains": return v.IndexOf(want, ci) >= 0;
                case "not_contains": return v.IndexOf(want, ci) < 0;
                case "starts_with": return v.StartsWith(want, ci);
                case "ends_with": return v.EndsWith(want, ci);
                case "regex": { var re = RegexOf(want); return re != null && re.IsMatch(v); }
                case "not_regex": { var re = RegexOf(want); return re == null || !re.IsMatch(v); }
                case "empty": return v.Trim().Length == 0;
                case "not_empty": return v.Trim().Length > 0;
                case "gt": case "ge": case "lt": case "le":
                {
                    if (!TryNumber(v, out double a) || !TryNumber(want, out double b)) return false;
                    return r.Op == "gt" ? a > b : r.Op == "ge" ? a >= b : r.Op == "lt" ? a < b : a <= b;
                }
                default: return true;
            }
        }

        /// <summary>"Doors; Windows" -> trimmed, non-empty parts.</summary>
        public static List<string> SplitList(string s) =>
            (s ?? "").Split(';').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();

        private static readonly Regex Number = new Regex(@"-?\d+(?:[.,]\d+)?", RegexOptions.Compiled);

        /// <summary>The first number in the text ("2100 mm" -> 2100; "1,5" -> 1.5).</summary>
        public static bool TryNumber(string s, out double d)
        {
            d = 0;
            if (string.IsNullOrEmpty(s)) return false;
            var m = Number.Match(s);
            return m.Success && double.TryParse(m.Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out d);
        }

        private static readonly Dictionary<string, Regex> Regexes = new Dictionary<string, Regex>();

        private static Regex RegexOf(string pattern)
        {
            lock (Regexes)
            {
                if (Regexes.TryGetValue(pattern, out var re)) return re;
                try { re = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)); }
                catch (ArgumentException) { re = null; }
                if (Regexes.Count > 500) Regexes.Clear();
                Regexes[pattern] = re;
                return re;
            }
        }

        /// <summary>Problems that make rules misbehave (bad regex, parameter rule without a name, non-numeric value
        /// for a numeric operator); empty list = fine.</summary>
        public static List<string> Validate(RuleFilterNode node)
        {
            var problems = new List<string>();
            void Walk(RuleFilterNode n)
            {
                if (n == null) return;
                if (n.IsGroup) { foreach (var c in n.Children ?? new List<RuleFilterNode>()) Walk(c); return; }
                if (!n.Enabled) return;
                if (n.Field == "Parameter" && string.IsNullOrWhiteSpace(n.Parameter)) problems.Add("A parameter rule has no parameter name.");
                if ((n.Op == "regex" || n.Op == "not_regex") && RegexOf(n.Value ?? "") == null) problems.Add($"Not a valid regex: {n.Value}");
                if ((n.Op == "gt" || n.Op == "ge" || n.Op == "lt" || n.Op == "le") && !TryNumber(n.Value, out _)) problems.Add($"Not a number: '{n.Value}' ({FieldLabel(n)})");
            }
            Walk(node);
            return problems;
        }

        public static string FieldLabel(RuleFilterNode r) => r.Field == "Parameter" ? $"[{r.Parameter}]" : r.Field;

        /// <summary>One-line summary: Category is one of Doors; Windows AND (Family contains "Fire" OR Level is L1).</summary>
        public static string Describe(RuleFilterNode node)
        {
            if (IsEmpty(node)) return "";
            if (!node.IsGroup)
            {
                string s = $"{FieldLabel(node)} {OpLabel(node.Op)}";
                return OpTakesValue(node.Op) ? $"{s} \"{node.Value}\"" : s;
            }
            var parts = node.Children.Where(c => !IsEmpty(c)).Select(c => c.IsGroup && c.Children.Count(x => !IsEmpty(x)) > 1 ? $"({Describe(c)})" : Describe(c)).ToList();
            string joined = string.Join(node.Mode == RuleFilterNode.All ? " AND " : " OR ", parts);
            return node.Mode == RuleFilterNode.None ? $"NOT ({joined})" : joined;
        }
    }
}
