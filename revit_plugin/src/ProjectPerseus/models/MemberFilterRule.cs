using Newtonsoft.Json;

namespace ProjectPerseus.models
{
    /// <summary>
    /// One condition on the Collections panel's allowed-members list (collections/MemberFilter): Field (name / family /
    /// either) Op (contains, not_contains, starts, not_starts, ends, equals, not_equals, regex, not_regex) Value.
    /// A rule with an empty value, or switched off, filters nothing.
    /// </summary>
    public class MemberFilterRule
    {
        [JsonProperty("field")] public string Field { get; set; } = "either";
        [JsonProperty("op")] public string Op { get; set; } = "contains";
        [JsonProperty("value")] public string Value { get; set; } = "";
        [JsonProperty("enabled")] public bool Enabled { get; set; } = true;

        public MemberFilterRule Copy() => new MemberFilterRule { Field = Field, Op = Op, Value = Value, Enabled = Enabled };
    }
}
