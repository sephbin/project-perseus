using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace ProjectPerseus.models
{
    /// <summary>
    /// The user's filters on the allowed-members list of one collection in one project (collections/MemberFilterStore):
    /// every enabled rule must pass; HideUsed hides members already in the selected owner.
    /// </summary>
    public class MemberFilterSettings
    {
        [JsonProperty("rules")] public List<MemberFilterRule> Rules { get; set; } = new List<MemberFilterRule>();
        [JsonProperty("hide_used")] public bool HideUsed { get; set; }

        [JsonIgnore] public int ActiveCount => (Rules?.Count(r => r != null && r.Enabled && !string.IsNullOrEmpty(r.Value)) ?? 0) + (HideUsed ? 1 : 0);

        public MemberFilterSettings Copy() => new MemberFilterSettings
        {
            Rules = (Rules ?? new List<MemberFilterRule>()).Where(r => r != null).Select(r => r.Copy()).ToList(),
            HideUsed = HideUsed,
        };
    }
}
