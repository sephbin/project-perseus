using System;
using System.Collections.Generic;
using System.Linq;
using ProjectPerseus.models;

namespace ProjectPerseus.graph
{
    /// <summary>
    /// The built-in (derived) edge types: relationships Revit already knows. Pure catalogue; the Revit side is
    /// graph/DerivedRelations. Kind = the relation name graph/DerivedRelations and Auto Parameters tokens use
    /// ({Room.Number} = kind "Room"). Keys are stable (saved visibility, later the server's edge type config).
    /// </summary>
    public static class DerivedEdgeTypes
    {
        public const string Host = "host", Level = "level", Type = "type", Group = "group",
                            Room = "room", Space = "space", ToRoom = "to_room", FromRoom = "from_room";

        private static readonly (string key, string kind, string label, string inverse, string color, bool draw, string tip)[] Defs =
        {
            (Room,     "Room",     "In room",    "Room contains",  "#00A3C4", true,  "Element -> the room it is in (a family's own room, else the room at its location point)."),
            (ToRoom,   "ToRoom",   "To room",    "Entered by",     "#2EAD4B", true,  "Door / window -> the room on its To side."),
            (FromRoom, "FromRoom", "From room",  "Exited by",      "#E08200", true,  "Door / window -> the room on its From side."),
            (Space,    "Space",    "In space",   "Space contains", "#7C4DFF", true,  "Element -> the MEP space it is in."),
            (Host,     "Host",     "Hosted by",  "Hosts",          "#E2007A", true,  "Hosted family -> its host (wall, floor, ceiling, face)."),
            (Group,    "Group",    "In group",   "Group members",  "#6B7280", true,  "Element -> the model / detail group it belongs to."),
            (Level,    "Level",    "On level",   "Level of",       "#374151", false, "Element -> its level (listed only: a level is everywhere in a plan)."),
            (Type,     "Type",     "Of type",    "Type of",        "#9CA3AF", false, "Element -> its type (listed only: types have no position)."),
        };

        /// <summary>All derived edge types, in panel order.</summary>
        public static IReadOnlyList<GraphEdgeType> All { get; } = Defs.Select(d => new GraphEdgeType
        {
            Key = d.key, Label = d.label, InverseLabel = d.inverse, Color = d.color, Drawable = d.draw,
            Source = EdgeSource.Derived, Description = d.tip,
        }).ToList();

        /// <summary>Relation kind ("Room", "ToRoom"...) of a derived edge type key; null when unknown.</summary>
        public static string KindOf(string key) => Defs.FirstOrDefault(d => d.key == key).kind;

        /// <summary>Derived edge type key of a relation kind; null when unknown.</summary>
        public static string KeyOf(string kind) =>
            Defs.FirstOrDefault(d => string.Equals(d.kind, kind, StringComparison.Ordinal)).key;

        public static GraphEdgeType Get(string key) => All.FirstOrDefault(t => t.Key == key);

        /// <summary>Shown by default: everything except Level and Type, which would connect every element.</summary>
        public static bool OnByDefault(string key) => key != Level && key != Type;

        /// <summary>
        /// Edge types that are not followed when expanding a second hop: a level or a type connects hundreds of
        /// elements, so going through them would flood the graph.
        /// </summary>
        public static bool IsHub(string key) => key == Level || key == Type;
    }
}
