using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace ProjectPerseus.models
{
    /// <summary>
    /// A saved Relationship Viewer set: the three filters (Show edges of / From / To, rule filters), the relationship types
    /// hidden, and the views it is drawn in. Switched on (Enabled), graph/RelationshipSetEngine draws its relationships in
    /// those views whether or not the panel is open. Kept like marker sets (graph/RelationshipSetStore): a private library
    /// on this computer and the server, and sets published to a model, its project or the whole server (read-only;
    /// Enabled is per user). Server: django-perseus marker_sets.py with kind 'graph'.
    /// </summary>
    public class RelationshipSet
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "New relationship set";
        public string Description { get; set; } = "";

        /// <summary>Drawn in its views (per user for published sets).</summary>
        public bool Enabled { get; set; }

        /// <summary>Which elements show their relationships (every element of the view passing it).</summary>
        public RuleFilterNode ShowFilter { get; set; } = RuleFilterNode.NewGroup();
        /// <summary>Only relationships whose 'from' element passes.</summary>
        public RuleFilterNode FromFilter { get; set; } = RuleFilterNode.NewGroup();
        /// <summary>Only relationships whose 'to' element passes.</summary>
        public RuleFilterNode ToFilter { get; set; } = RuleFilterNode.NewGroup();

        /// <summary>Relationship type keys not shown (derived "level", "type"... or authored keys, "collection:Name").</summary>
        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        public List<string> HiddenTypes { get; set; } = new List<string>();

        /// <summary>Views it is drawn in (picked); with ViewRegex: picked OR name matching. Neither = every view.</summary>
        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        public List<MarkerSet.ViewRef> Views { get; set; } = new List<MarkerSet.ViewRef>();
        public string ViewRegex { get; set; } = "";

        /// <summary>Private sets: the id it is published under (a copy of a published set keeps the original's). Blank = Id.</summary>
        public string PublishedId { get; set; } = "";

        [JsonIgnore] public string PublishId => string.IsNullOrWhiteSpace(PublishedId) ? Id : PublishedId;
        /// <summary>Where a published set came from; null = one of the user's private sets.</summary>
        [JsonIgnore] public MarkerSet.PublishedInfo Published { get; set; }
        [JsonIgnore] public bool IsPublished => Published != null;
        /// <summary>Unique per loaded set (a private set and its published copy share an Id).</summary>
        [JsonIgnore] public string Key => Published == null ? Id : Published.Scope + ":" + Id;

        [JsonIgnore] public bool AllViews => (Views == null || Views.Count == 0) && string.IsNullOrWhiteSpace(ViewRegex);

        /// <summary>Whether the set is drawn in a view. <paramref name="error"/> = the regex is invalid (then false).</summary>
        public bool ShowsIn(string viewUniqueId, string viewName, out string error)
        {
            error = null;
            if (AllViews) return true;
            if (Views != null && Views.Any(v => v.UniqueId == viewUniqueId)) return true;
            if (string.IsNullOrWhiteSpace(ViewRegex)) return false;
            try
            {
                return Regex.IsMatch(viewName ?? "", ViewRegex.Trim(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            }
            catch (Exception ex)
            {
                error = "View name pattern: " + ex.Message;
                return false;
            }
        }

        /// <summary>"Every view" / "3 views + names matching ^WF".</summary>
        [JsonIgnore]
        public string ViewsSummary =>
            AllViews ? "every view"
            : string.Join(" + ", new[]
              {
                  Views != null && Views.Count > 0 ? $"{Views.Count} view{(Views.Count == 1 ? "" : "s")}" : null,
                  string.IsNullOrWhiteSpace(ViewRegex) ? null : $"names matching {ViewRegex.Trim()}",
              }.Where(s => s != null));

        public RelationshipSet Clone() =>
            JsonConvert.DeserializeObject<RelationshipSet>(JsonConvert.SerializeObject(this));
    }
}
