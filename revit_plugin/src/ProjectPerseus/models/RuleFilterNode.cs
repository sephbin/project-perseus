using System.Collections.Generic;
using System.Linq;

namespace ProjectPerseus.models
{
    /// <summary>
    /// A compound element filter (util/RuleFilter evaluates it): a group of rules and sub-groups combined by Mode
    /// ("all" = AND, "any" = OR, "none" = NOT any), or a single rule (Field + Parameter + Op + Value). One class for
    /// both so the tree serialises simply (saved presets later). An empty group lets everything through.
    /// </summary>
    public class RuleFilterNode
    {
        public const string Group = "group", Rule = "rule";
        public const string All = "all", Any = "any", None = "none";

        public string Kind { get; set; } = Group;

        // ── group ──
        public string Mode { get; set; } = All;
        public List<RuleFilterNode> Children { get; set; } = new List<RuleFilterNode>();

        // ── rule ──
        public bool Enabled { get; set; } = true;
        /// <summary>util/RuleFilter.Fields: Category, Family, Type, Name, Level, Workset, Id, Parameter.</summary>
        public string Field { get; set; } = "Category";
        /// <summary>Parameter name when Field = "Parameter".</summary>
        public string Parameter { get; set; }
        /// <summary>util/RuleFilter.Ops key: equals, not_equals, one_of, not_one_of, contains, ...</summary>
        public string Op { get; set; } = "equals";
        public string Value { get; set; } = "";

        public bool IsGroup => Kind == Group;

        public static RuleFilterNode NewGroup(string mode = All) => new RuleFilterNode { Kind = Group, Mode = mode };

        public static RuleFilterNode NewRule(string field = "Category", string op = "equals", string value = "", string parameter = null) =>
            new RuleFilterNode { Kind = Rule, Field = field, Op = op, Value = value ?? "", Parameter = parameter };

        public RuleFilterNode Clone() => new RuleFilterNode
        {
            Kind = Kind, Mode = Mode, Enabled = Enabled, Field = Field, Parameter = Parameter, Op = Op, Value = Value,
            Children = Children?.Select(c => c.Clone()).ToList() ?? new List<RuleFilterNode>(),
        };
    }
}
