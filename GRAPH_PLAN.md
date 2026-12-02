# Graph — relationships between elements

Started 2026-12-01. New feature set, new version line (see "Version" below). Status: **stages 1-3 built (1.4.x,
2026-12-01)**, stage 3b (Perseus Grasshopper components) next.

The Graph feature set is about relationships between elements: the ones Revit already knows (door -> To Room,
furniture -> containing room, hosted family -> host, element -> level / type / group) and ones Revit has no way to
express (a sign that serves a room it isn't in, a sign pack that holds sign types). Users **see** them as arrows in
the model and in a panel, and **create / edit** their own kinds of relationship (edge types).

Reference collections (REFERENCE_COLLECTIONS_PLAN.md part B) are already a graph: an owner with an ordered list of
member edges plus per-instance overrides. Graph absorbs them as one kind of edge type rather than building a second
reference system.

## Requirements (from the user, 2026-12-01)

| # | Requirement | Where |
|---|---|---|
| G1 | A panel, like Parameter Markers / Link Changes, showing which elements are connected | `ui/GraphWindow` |
| G2 | Edges drawn in the model as arrows (door -> To Room, furniture -> containing room, ...) | `graph/GraphScene` on DirectContext3D |
| G3 | Create and edit connections Revit can't express (sign -> room it isn't in or reached through a host door) | authored edges, `graph/EdgeStore` |
| G4 | Users define their own edge types and view / edit those edges in the viewer | edge type config (server layers) + `ui/EdgeTypesWindow` |
| G5 | Collections are part of the Graph family | collections = edge type kind `collection` |

## Concepts

- **Node** = an element: in this model, or in a linked model (link instance uid + element uid, the
  `federator/LinkedElementRef` form). Rooms / spaces are nodes like any other.
- **Edge** = (edge type, from node, to node, optional slot / order). Direction always from -> to; every edge type
  has a forward label and an inverse label ("Serves room" / "Served by signs").
- **Edge type**, three sources:

| Source | Examples | Editable | Where it comes from |
|---|---|---|---|
| Derived (built in) | Host, Level, Type, Group, Room (contains), Space, To Room, From Room | No | Revit API; the code already exists in `ids/RelatedValueResolver.RelatedOf` and moves to `graph/DerivedRelations` |
| Authored | "Serves room" (sign -> room), "Controls" (switch -> light), "Feeds" | Yes | parameter on the from element, or append-only plugin data (per project / edge type) |
| Collection | Signs (sign pack type -> sign types, ordered, overrides) | Yes (Collections window) | existing `collections/` storage, read through an adapter |

Derived edge types can be switched on/off and coloured but not edited. A later option: "Suggest from derived" (see
stage 6) turns derived evidence (sign is near a door whose To Room is X) into proposed authored edges.

## Edge type config (server, layered like collections: model > project > server-wide)

```json
{
  "key": "serves_room",              // stable, never renamed; template object name derives from "name"
  "name": "ServesRoom",              // template object name: {{ ServesRoom.Number }}
  "label": "Serves room",            // forward label in the UI
  "inverse_label": "Served by",      // inverse label; inverse template object = "ServedBy" (optional)
  "from": { "categories": ["OST_Signage"], "family_regex": "", "on": "instance" },   // instance | type
  "to":   { "categories": ["OST_Rooms"], "on": "instance", "links": true },          // links: targets in linked models allowed
  "cardinality": "many_to_one",      // one_to_one | many_to_one | one_to_many | many_to_many
  "required": false,                 // every from element must have one (Audit / violations later)
  "storage": "single",               // single (one reference) | list -- many from the from side = list
  "storage_mode": null,              // parameter | plugin_data; null = the project's default_storage
  "color": "#00A3C4", "line": "solid"   // solid | dashed | dotted
}
```

Project-level graph settings: `{"default_storage": "plugin_data"}` (server-wide default `plugin_data`: relationships
are data objects unless a project or edge type chooses parameters; agreed 2026-12-01).

Server: `GraphEdgeType` rows per layer, `GET/PUT /api/source/<guid>/graph/edge-types/?layer=` (same shape and
PairingSession edit path as id-rules / collections), web editor under the source hub + project page, help guide at
/help/graph/. The collections endpoint stays; the plugin presents each collection as an edge type of kind
`collection` (no data migration).

## Storing authored edges: two stores, chosen per project / edge type (agreed 2026-12-01)

Both systems are built behind one interface (`graph/IEdgeStore`: Read(type) / Add / Remove / Repoint), and
`graph/GraphIndex`, the panel, templates and Grasshopper only talk to that interface — so every feature works the
same whichever store an edge type uses.

**Choosing:** the project layer sets `default_storage` (`plugin_data` | `parameter`; server-wide default
**`plugin_data`** — relationships are data objects by default); an edge type may override it with its own `storage_mode`. Changing the store of an edge type that
already has edges = migration **only on request** (copy every edge to the new store, then clear the old, one undo
step; same rule as naming-convention changes), offered by the Edge Types window and Audit.

| | `parameter` (on the from element) | `plugin_data` (append-only events) — **default** |
|---|---|---|
| Checkouts | Editing an edge checks out the from element | None: each event is a new element owned by its author |
| Schedules / tags | Yes (the text `id|name`) | No |
| Grasshopper | Perseus components (+ the plain parameter) | Perseus components |
| Templates / Audit / viewer | Yes (via GraphIndex) | Yes (via GraphIndex) |
| Copy / paste element | Edge copies with the element (re-checked: copy of a single-edge sign keeps the room) | Edge stays on the original |
| To Django | In the normal element payload | Edges section added to the sync payload (stage 3) |
| Good for | Signs, deliverable data people schedule | Coordination links between heavily shared elements (rooms, grids, others' elements) |

### `parameter` store (`graph/ParameterEdgeStore`)

One locked Perseus parameter per edge type on its from elements, named through the naming convention (key
`graph.<key>`, e.g. `COX_ServesRoom`), UserModifiable = false (collections pattern), created on first use:

- `single`: reference text `12345|Plant Room 3` (`collections/ReferenceCodec`: ElementId + name, neither trusted
  alone).
- `list`: JSON `[{"id":12345,"name":"Plant Room 3"}, ...]`.
- Linked target (stage 4): `link:<link instance uid>/<element uid>|<name>` (UniqueId: ElementIds aren't stable
  across link reloads).
- From element owned by someone else = read only with their name.

### `plugin_data` store (`graph/PluginDataEdgeStore` + `graph/EdgeLog`)

Federator / Link Sync pattern (`federator/PluginDataStorage`): schema `PerseusGraphEdgeEvents`, one DataStorage per
write batch (one transaction), never edited, payload = gzip JSON list of

```json
{ "type": "serves_room", "op": "add" | "remove", "from": "<uid>", "to": "<uid or link:...>", "toName": "Plant Room 3",
  "slot": null, "author": "abutler", "utc": "2026-12-01T10:00:00Z", "eventId": "<guid>" }
```

- Current edges = pure fold (`graph/EdgeFold`, unit-tested): newest event per (type, from, to) wins; for a `single`
  type an `add` replaces the from element's earlier edge.
- Endpoints are UniqueIds; name kept for repair (same ok / stale / broken statuses as the parameter store).
- Compaction: a user may compact **their own** events into one snapshot batch (Audit offers it past ~5000 events);
  others' events are never touched.
- Deleted from element / target -> edge shows as broken; Audit offers to prune (writes `remove` events).

Shared by both: `collections/ReferenceResolver` for resolution and repair; edges stored on the from side only,
inverse lookups ("which signs serve this room?") from GraphIndex.

Rejected: edges on the server only (breaks offline work and "Revit owns the state").

## Perseus Grasshopper components (`revit_plugin/src/PerseusGH`, Rhino.Inside.Revit)

The first compiled Perseus components (today `grasshopper/` only holds `.gh` definitions). Built as **one general
Perseus component library**, not a graph-only add-on: Graph is its first tab, and Collections, Auto Parameters,
Markers etc. can follow on the same foundation.

**Part of Perseus, visible only inside Rhino.Inside.Revit with Perseus loaded** (agreed 2026-12-01), the way
RiR's own Revit components only exist when Rhino runs inside Revit:

- **Project:** `revit_plugin/src/PerseusGH/PerseusGH.csproj` -> `PerseusGH.gha`, C#, in the Perseus solution, built with
  the plugin for each Revit year (2024 / 2025 / 2026), references RhinoInside.Revit.GH + Grasshopper + RhinoCommon
  (reference only, never shipped).
- **Shipped in the Perseus package**, next to ProjectPerseus.dll in each year's add-in folder — not in Grasshopper's
  normal Libraries folder, so standalone Rhino / Grasshopper never sees it. Same version number as the plugin; the
  Perseus installer / uninstaller own it (no separate install, no Food4Rhino / Yak package).
- **How Grasshopper finds it** (verify in a stage 3b spike, pick the first that works):
  1. Perseus registers its folder with Grasshopper when RiR starts Grasshopper inside Revit (Perseus sees RiR's
     assemblies load in the Revit AppDomain, then adds its add-in folder to Grasshopper's assembly search folders
     before the component server loads);
  2. else the installer writes a `.ghlink` pointing at the Perseus add-in folder into RiR's Revit-only libraries
     folder (`Libraries-Inside-Revit-<year>`), never into the plain `Libraries` folder.
- **Guard either way:** a `GH_AssemblyPriority` in the .gha returns `GH_LoadingInstruction.Abort` unless it is running
  inside Revit with RhinoInside.Revit **and** ProjectPerseus loaded (and the `graph` feature switch on, or at least
  one Perseus sub-API available) — no "Perseus" tab, no load errors, nothing, otherwise.
- Component category "Perseus" (tab next to RiR's "Revit"), sub-category per feature ("Graph", later "Collections",
  ...). Icons via the `revit_plugin/tools` icon pipeline (24 px).

**Boundary — the .gha holds no Perseus logic.** It calls a public, versioned facade in ProjectPerseus.dll
(`ProjectPerseus.api.PerseusApi`, sub-APIs like `PerseusApi.Graph`), loaded in the same Revit process:
- storage modes, naming conventions, edge type config, resolution and checkout rules stay in one place;
- facade = plain types only (ElementId / UniqueId / strings / small DTOs), no Perseus internals leak, so internal
  refactors don't break the .gha; `PerseusApi.Version` checked by the components (too old -> warning);
- The .gha and ProjectPerseus.dll always ship together, so versions match; `PerseusApi.Version` is a safety check.
- A feature switched off mid-session -> component shows a runtime warning, no output.

**Graph components** (stage 3b, together with authored edges — not deferred to the end):

| Component | In | Out |
|---|---|---|
| Edge Types | document | key, name, labels, store, cardinality, from / to filters |
| Element Edges | element(s), edge type (optional), direction out / in / both | edge, edge type, other element, status |
| Query Edges | document, edge type | from elements, to elements (parallel lists), status |
| Connect | from element(s), to element, edge type, (slot) | edges created, refused + reason |
| Disconnect | from element(s), to element (optional = all), edge type | removed, refused + reason |
| Repoint | edge, new to element | result |
| Edge Type (create / edit) | key, name, labels, from / to categories, cardinality, store, layer | saved type (PairingSession, edit rights as on the web) |

- Writes are RiR transactional components (one transaction per solve, named "Perseus: Edit relationships (Grasshopper)"),
  through the same IEdgeStore as the panel: both stores, cardinality enforced (`single` replaces), checkouts respected
  (others' elements refused with the owner's name, never forced).
- Elements in / out are RiR element goos; linked targets (stage 4) as RiR linked element references where supported,
  else link instance + element pair.
- Help guide page: components, examples (connect each sign to the nearest room), both storage formats.

## Templates (Auto Parameters) — stage 3

Custom relationships are template objects in Auto Parameters value rules, for **both** stores (read via GraphIndex,
not the parameter):

- Forward: the edge type's `name` -> `{{ ServesRoom.Number }}`, chains `{{ ServesRoom.Level.Name }}` (MaxDepth 3 as
  today); a `list` / many edge -> loop `{% for r in ServesRoom %}{{ r.Number }}{% endfor %}`, `ServesRoom[0]`.
- Inverse (when the type has an inverse name): `{% for s in ServedBy %}{{ s.Message }}{% endfor %}` on the room.
- Legacy `{Token}` patterns: `{ServesRoom.Number}` for single edges (RelatedValueResolver kinds gain the edge type
  names).
- Edge status visible: `{{ ServesRoom.stale }}`; broken / missing edge = empty object (value cleared, as an unresolved
  token today).
- Dependencies (`IdAssigner` DepsOf / DependentsOf): an element depends on its edges and the elements at their other
  end, so connecting / disconnecting / repointing, or renaming the room, re-renders the sign; a plugin-data edge write
  (no change to the sign itself) triggers the refresh through GraphIndex change notifications.
- Template editor token menu (ui/AutoParametersWindow + web) lists the edge types.
- Name clashes: an edge type name can't equal a built-in object (Element, Type, Level, Host, Room, ...) or a
  collection name; the edge type editor refuses it.

## Graph index (`graph/GraphIndex`)

- Authored + collection edges: read at idle in 40 ms slices (`ids/IdIndexMaintainer` pattern), only from elements in
  each edge type's from categories; kept current from DocumentChanged ids; respects `revit/DocumentSettle`.
- Forward and inverse maps per edge type; cardinality / required / stale / broken status per edge.
- Derived edges are **not** indexed for the whole model: computed on demand for the elements being shown (view /
  selection), cached per view + document epoch. Room containment of furniture over a whole model is too slow to keep.
- Feeds templates (see Templates): `IObjectSource.Related / RelatedMany` and `IdAssigner` dependencies; raises a
  change notification per edited edge so dependents refresh even when only plugin data changed.

## Drawing edges in the model (`graph/GraphScene`)

DirectContext3D, not the WPF overlay: reuse `federator/ChangeHighlightServer` with a `graph` layer
(`SetLayer` / `ShowLayer`, as Link Sync does) and `federator/OverlayShapes` (rect-to-rect arrow clipping, strokes,
dashes, discs). This is also the first step of CLAUDE.md §6.4 P8 (shared scene renderer).

- Arrow from the edge of the from element's box to the edge of the to element's box, edge-type colour + line style;
  a small arrowhead at the to end, a glyph disc at the midpoint (DC3D has no text; the panel and legend name it).
- Room / space end = room location point (plans) / room box (3D, sections). Linked ends via the link transform.
- Parallel edges between the same pair fan out sideways; one end off-view = stub arrow pointing towards it.
- Selected edges / nodes drawn bold; others faded when "focus on selection" is on.
- Level of detail like ChangeHighlightServer: dots when zoomed out / crowded; cap per view (e.g. 3000 edges).
- Clickable midpoint discs via `ui/BadgeHitOverlay` ("g:" keys): click selects the edge row, right-click = edge menu.

## Panel (`ui/GraphWindow.cs`, modeless WPF; ribbon panel "Graph")

- **Edge types** (left / top): list with show check box, colour chip, count in view; derived / authored /
  collection grouped. Doubles as the legend.
- **Scope**: Selection (default: edges of the selected elements, 1 hop; 2 hops option) | Active view (all visible
  edges, capped; built in stage 1) | Whole model (list only, not drawn).
- **Filters** (built in stage 1): Show edges of (which elements display their edges) + From + To (edge ends): category
  rule filters (util/RuleFilter). Stage 2/3: edge types' from / to filters use the same RuleFilterNode; later, saved
  filter presets (the tree is JSON-friendly).
- **Edge list**: From | Edge type | To | Status (ok / stale / broken / cardinality) | Source, grouped like the
  federator grid, filters (type, status, category). Double-click = select + zoom both ends.
- **Element card** (follows Revit selection): outgoing and incoming edges per type, with Add / Remove / Re-point.
- **Create**:
  - "Connect…": pick edge type, then pick the to element (PickObject with an ISelectionFilter from the type's `to`
    filter, links allowed when the type allows) — applied to every selected from element (10 signs -> 1 room).
  - "Connect selected": selection holds from elements + exactly one valid target -> one click.
  - Remove, Re-point, Fix stale (ReferenceResolver), Clear all of a type on the selection.
  - All writes in one transaction ("Perseus: Edit relationships") via `queue/OwnershipUiEvent`; parameters created
    on first use (`ids/SharedParameterManager.EnsureParameters`).
- **Edge types…** button -> `ui/EdgeTypesWindow` (code-only WPF, `ui/AutoParametersWindow` pattern: layer picker,
  list + detail form, PairingSession save).
- Collections: the Collections window stays as the specialised editor for ordered members + overrides; Graph
  shows collection edges and opens the Collections window for edits. The Collections ribbon button moves into the
  Graph panel.

## Stages

1. **Read-only viewer, derived edges.** `graph/DerivedRelations` (moved out of RelatedValueResolver, which then calls
   it), `graph/GraphModel` (pure node / edge / type records), `ui/GraphWindow` with Selection scope + element card,
   arrows on the `graph` DC3D layer. Ribbon panel "Graph". Version bump.
2. **Edge type config.** Server model + endpoint + web editor + help; plugin `graph/EdgeTypesCache` (loaded on
   DocumentOpened), `ui/EdgeTypesWindow`. Collections appear as edge types (read only in Graph).
3. **Authored edges.** `graph/IEdgeStore` + ParameterEdgeStore + PluginDataEdgeStore (EdgeLog, EdgeFold),
   `graph/GraphIndex`, Connect / Remove / Re-point in the panel, Active-view scope, statuses, store migration on
   request, plugin-data edges in the sync payload. **Templates**: edge types as template objects + inverse,
   IdAssigner dependencies, token menu.
3b. **Perseus Grasshopper components.** `ProjectPerseus.api.PerseusApi` facade, `revit_plugin/src/PerseusGH` project
   (load guard, Revit-only registration spike, shipped in the Perseus package), Graph components (read + Connect / Disconnect / Repoint / Edge Type). Stable 1.4 release after 3b.
4. **Links.** Targets in linked models (store, resolve, draw, pick); derived Room-of-point for elements against
   rooms in a linked model (services model -> architect's rooms).
5. **Audit.** Stale / broken / cardinality / missing-required (+ compaction, pruning); optional violation rule
   "required edge missing".
6. **Suggestions.** Propose authored edges from derived evidence (sign within N mm of a door -> door's To/From room;
   nearest room within N mm) for bulk accept (ReplacementWindow-style grouped review).
7. Later: web graph view of the synced edges (Django has them from the payload); clickable midpoint discs;
   2-hop graph view; Perseus GH components for Collections / Auto Parameters / Markers.

### Stage 1 as built (2026-12-01)

- `graph/DerivedEdgeTypes` (pure): room, to_room, from_room, space, host, group, level, type; level and type are listed
  only (not drawn), hidden by default and never expanded through on a second hop (hubs).
- `graph/DerivedRelations`: the relation code moved out of `ids/RelatedValueResolver` (which now calls it — no behaviour
  change for templates), plus Incoming: rooms / spaces (bbox search of model elements, kept when their room / space or a
  door's To / From room is this one), hosts (family instances around it hosted by it), types (instances: family symbols
  via FamilyInstanceFilter, other types by category + type parameter), groups (members). Levels are not searched.
- `graph/GraphCollector`: Selection scope, 1 or 2 hops, caps 2000 edges / 300 incoming per element (status says when
  something was left out). Anchors: rooms / spaces at their location point (their box would swallow everything inside);
  host edges end on the nearest point of the host's location line.
- Drawing: `ChangeHighlightServer.Link` (new primitive: arrow between two boxes in any colour, white halo, start dot,
  lanes, dashed option, emphasis in Revit's selection colour, faded) on layer `graph` via `ChangeHighlightController.ShowLinks`.
  An element at the same spot as its target gets a small ring instead of an arrow.
- `ui/GraphWindow`: follows the Revit selection (Pin), 1 / 2 hops, relationship list = legend with counts, grid grouped
  Outgoing / Incoming / Second hop + search, selected rows bold (others faded) in the model, double-click = zoom to both
  ends, right-click = select an end. Re-collects on selection / model change, debounced, after DocumentSettle.
- Ribbon: new **Graph** panel = Relationship Viewer + Collections (moved from its own panel). Icon `graph`.
- Filters (added 2026-12-01 at the user's request): **Show edges of** (which elements display their edges: the selection,
  or every element of the view), **From** and **To** (the two ends of each edge). Each is a **compound rule filter**
  (user: "serious filters ... compound and/or with category, family etc."): `models/RuleFilterNode` tree, nested groups
  matching all / any / none, rules on Category, Family, Type, Name, Level, Workset, Id or any parameter, operators is /
  is not / is one of / contains / starts / ends / regex / empty / numeric; engine `util/RuleFilter` (pure, tested), editor
  `ui/RuleFilterDialog` (value suggestions + live match count from a `graph/ElementFacts` snapshot). Show edges of
  re-collects; From / To are evaluated once per end element and filter the list, the legend counts and the arrows. New scope **Active view** (outgoing edges of the view's model
  elements, max 3000) so "show the edges of every door in this view" works.
- Feature switch `graph`. Tests: ProjectPerseusTests/GraphTest.cs (lanes, catalogue, filters).
- Not yet: help guide at django-perseus /help/graph/ (django-perseus not on the dev machine this session).

### Stage 2 as built (2026-12-01)

- **Server** (django-perseus, commit 88cdce9): `GraphSettings` (scope server / project / source, `edge_types` JSON,
  `default_storage`), migration 0074; `perseus/graph_edge_types.py` (validation incl. rule filters, merge by key, default
  storage inheritance -> `plugin_data`, resolved `parameter_name` with the naming prefix, `plugin_payload`);
  `views_graph.py`: `GET/PUT api/source/<guid>/graph/edge-types/` (`?layer=`; PerseusSession; server layer = staff),
  web editors `graph/edge-types/` (staff), `project/<id>/graph/edge-types/`, `source/<guid>/graph/edge-types/` with a JS
  rule filter builder; hub entries "Relationship Types"; help guide `/help/graph/` (also covers stage 1); first tests in
  `perseus/tests.py` (9).
- Edge type shape as in "Edge type config" above, plus `inverse_name` (inverse template object), `from_filter` /
  `to_filter` = RuleFilterNode trees (replacing the category-list `from` / `to` sketched earlier), `line`, `enabled`,
  `parameter` (base name). Template names can't be built-in objects or collection names; keys can't be built-in keys.
- **Plugin**: `graph/EdgeTypesCache` (DocumentOpened), `graph/EdgeTypeCatalog` (derived + authored + collections as
  `collection:<name>` types), collection edges in the viewer (owner -> member, incoming = owners holding a member;
  between types = listed only), `ui/EdgeTypesWindow` + `commands/EditEdgeTypesCommand` (ribbon Graph > Relationship
  Types, icon `edge_types`), filter suggestions from `ElementFacts.ModelSample` (per-category sample of the model).
- Authored types show in the Relationship Viewer legend (no edges can exist until stage 3).

### Relationship sets + eye (2026-12-02, user request)

- Saved filters as sets, "like parameter marker sets": `models/RelationshipSet` (Show / From / To filters, hidden types,
  views + view name pattern), `graph/RelationshipSetStore` (private library on this computer + server, published to the
  model / project / server, read only, Edit a copy / Unpublish), server = django-perseus marker set tables with
  `kind = 'graph'` (migration 0075, `api/[source/<guid>/]graph-sets/...`).
- Switched-on sets are drawn in their views by `graph/RelationshipSetEngine` (layer `graphsets`), panel open or not;
  views picked with `ui/SetViewsDialog`. Panel: Sets column (load / save / publish).
- The status-bar eye (`config/OverlayVisibility`) now shows / hides every Perseus overlay: markers, violation
  highlights and symbols, Link Changes / Link Sync highlights, Relationship Viewer arrows and relationship sets.

### Three eyes (2026-12-02, user request)

Status bar: **Perseus overlays** (main eye, every overlay), **Parameter markers** and **Relationships**. The two children
show as off and draw nothing while the main eye is shut (each keeps its own setting); clicking a child then opens the
main eye and that child. Main switch in `%AppData%\ProjectPerseus\overlays.json` (`config/OverlayVisibility`).

### Relationships eye + clickable arrows (2026-12-02, user request)

- A second status-bar badge (relationships eye) shows / hides only the relationship arrows (panel and sets); the main eye
  still hides every Perseus overlay. Kept in relationship_sets.json (ShowRelationships).
- Every arrow has a midpoint disc that is a click target (`graph/GraphBadges`, ui/BadgeHitOverlay): click selects the
  'from' element (Ctrl adds), right-click menu with **Flip To/From room** for door / window room arrows (Revit's flip on
  every chosen door, one undo step; also on the Relationship Viewer's row menu), select / zoom / open the viewer.

### Stage 3 as built (2026-12-01)

- Plugin data: `graph/EdgeLog` (schema `PerseusGraphEdgeEvents`, one DataStorage per edit, `models/GraphEdgeEvent`:
  `{id, t, op, f, to, n, by, at}`, UniqueIds) + `graph/EdgeFold` (pure fold; single-from types replace; remove without
  `to` clears the type; Snapshot for later compaction).
- Parameter store: `graph/ParameterEdgeStore` ("id|name" single, JSON list multi; parameter created on first use on the
  From filter's categories, naming key `graph.<key>`; reads only the bound categories).
- `graph/GraphIndex`: both stores always read (so a storage change never hides anything; misplaced edges listed and
  movable), statuses ok / stale / broken / cardinality, rebuilt lazily after any change, sync or Reload Latest.
- `graph/EdgeEditor`: the single write path (filters, self, cardinality, checkouts for the parameter store, one
  transaction, both ends queued for Auto Parameters). Store moves: Relationship Viewer "Move", and offered by
  Relationship Types after a save that changed a type's storage.
- Relationship Viewer: Connect ▾ / Re-point… / Remove / Move, authored edges listed both ways (missing targets as
  "⚠ missing: name", not drawn), statuses on rows.
- Templates (Jinja value rules): `{{ ServesRoom.Number }}` / chains for a single end, `{% for s in ServedBy %}` for a
  list end; dependencies on the other ends; relationship snippets in the Auto Parameters token menu.
- Not done in stage 3 (moved): single-brace Perseus tokens `{ServesRoom.Number}` (would need the plugin's and the
  server's token validation loosened; Jinja covers it); plugin-data relationships in the sync payload (needs a server
  ingest endpoint; Django gets parameter-store ones through the normal payload); compaction of records (stage 5 Audit);
  refreshing templates on the other ends after OTHER users' plugin-data edits arrive with a sync (their own edits and
  parameter-store edits are covered).

## Version

Graph starts 1.4.0 when stage 1 lands (`bump-version.ps1 -BumpMinor`, as Family mapping did for 1.3; agreed
2026-12-01). Stable release after stage 3b (authored edges + templates + Grasshopper).

## Code placement (CLAUDE.md §6 to be updated as files land)

- `graph/` (namespace `ProjectPerseus.graph`): DerivedRelations, GraphModel, EdgeTypesCache, IEdgeStore,
  ParameterEdgeStore, PluginDataEdgeStore, EdgeLog, EdgeFold, GraphIndex, GraphScene, GraphController (startup-subscribed SelectionChanged / ViewActivated, forwarded to the window).
- `models/EdgeTypeDto.cs`, `ui/GraphWindow.cs`, `ui/EdgeTypesWindow.cs`, `commands/ShowGraphCommand.cs`,
  `commands/EditEdgeTypesCommand.cs`. Feature switch `graph` in `config/FeatureSwitches`.
- `api/PerseusApi.cs` (+ `api/GraphApi.cs`): public facade for Grasshopper (namespace `ProjectPerseus.api`).
- `revit_plugin/src/PerseusGH/` (new .gha project in the solution; shipped in the Perseus package per Revit year).
- Pure parts (GraphModel, EdgeFold, cardinality checks, storage codec extensions, suggestion scoring) unit-tested in
  ProjectPerseusTests.

## Decisions (2026-12-01)

1. Authored edges: **both stores** — `parameter` (on the from element) and `plugin_data` (append-only events);
   project default, per-edge-type override; switching = migration on request.
2. Perseus Grasshopper components, finally: one general library (`PerseusGH.gha`) over a public facade
   (`PerseusApi`); Graph is the first set, with read **and** create / edit (edges and edge types). Ships with
   authored edges (stage 3b), not at the end. Part of the Perseus package; appears only in Grasshopper inside
   Rhino.Inside.Revit with Perseus loaded (load guard + Revit-only registration).
7. Relationships are data objects by default: server-wide `default_storage` = `plugin_data`; projects / edge types
   opt in to parameters.
3. Version: 1.4.0 (`bump-version.ps1 -BumpMinor`) when stage 1 lands.
4. Collections: shown in Graph, edited in the Collections window.
5. Linked-model targets: stage 4, after authored edges work in-model.
6. Custom relationships are Auto Parameters template objects (forward, inverse, loops, chains) for both stores,
   with dependency refresh — part of stage 3.