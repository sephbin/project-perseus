using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using ProjectPerseus.models;

namespace ProjectPerseus.collections
{
    /// <summary>
    /// Pure: does an allowed member (name + family) pass the user's filter rules (models/MemberFilterSettings)?
    /// Case-insensitive. Field "either" = name OR family for the positive ops, NEITHER for the "not" ops (so
    /// "either not contains Old" hides a member when its name or its family mentions Old). Rules with an empty value
    /// or an invalid regex are skipped. Tested in ReferenceCodecTest.cs.
    /// </summary>
    public static class MemberFilter
    {
        public const string FieldName = "name", FieldFamily = "family", FieldEither = "either";

        /// <summary>Op key -> label, in menu order.</summary>
        public static readonly IReadOnlyList<KeyValuePair<string, string>> Ops = new[]
        {
            new KeyValuePair<string, string>("contains", "contains"),
            new KeyValuePair<string, string>("not_contains", "doesn't contain"),
            new KeyValuePair<string, string>("starts", "starts with"),
            new KeyValuePair<string, string>("not_starts", "doesn't start with"),
            new KeyValuePair<string, string>("ends", "ends with"),
            new KeyValuePair<string, string>("equals", "is"),
            new KeyValuePair<string, string>("not_equals", "is not"),
            new KeyValuePair<string, string>("regex", "matches regex"),
            new KeyValuePair<string, string>("not_regex", "doesn't match regex"),
        };

        public static readonly IReadOnlyList<KeyValuePair<string, string>> Fields = new[]
        {
            new KeyValuePair<string, string>(FieldEither, "Name or family"),
            new KeyValuePair<string, string>(FieldName, "Name"),
            new KeyValuePair<string, string>(FieldFamily, "Family"),
        };

        public static bool IsNegated(string op) => op != null && op.StartsWith("not_", StringComparison.Ordinal);

        /// <summary>True when every enabled rule passes.</summary>
        public static bool Passes(MemberFilterSettings s, string name, string family)
        {
            if (s?.Rules == null) return true;
            foreach (var r in s.Rules)
                if (!Passes(r, name, family)) return false;
            return true;
        }

        public static bool Passes(MemberFilterRule r, string name, string family)
        {
            if (r == null || !r.Enabled || string.IsNullOrEmpty(r.Value) || !IsValid(r)) return true;
            string op = r.Op ?? "contains";
            bool neg = IsNegated(op);
            string pos = neg ? op.Substring(4) : op;
            name = name ?? "";
            family = family ?? "";
            bool hit;
            switch (r.Field)
            {
                case FieldName: hit = Test(pos, name, r.Value); break;
                case FieldFamily: hit = Test(pos, family, r.Value); break;
                default: hit = Test(pos, name, r.Value) || Test(pos, family, r.Value); break;
            }
            return neg ? !hit : hit;
        }

        /// <summary>False only for a regex rule whose pattern doesn't compile.</summary>
        public static bool IsValid(MemberFilterRule r)
        {
            if (r == null || string.IsNullOrEmpty(r.Value)) return true;
            if (r.Op != "regex" && r.Op != "not_regex") return true;
            try { Regex.Match("", r.Value, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)); return true; }
            catch (ArgumentException) { return false; }
        }

        private static bool Test(string op, string text, string value)
        {
            switch (op)
            {
                case "starts": return text.StartsWith(value, StringComparison.OrdinalIgnoreCase);
                case "ends": return text.EndsWith(value, StringComparison.OrdinalIgnoreCase);
                case "equals": return string.Equals(text.Trim(), value.Trim(), StringComparison.OrdinalIgnoreCase);
                case "regex":
                    try { return Regex.IsMatch(text, value, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)); }
                    catch (RegexMatchTimeoutException) { return false; }
                default: return text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }
    }
}
