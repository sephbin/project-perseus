using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ProjectPerseus.graph;
using ProjectPerseus.logging;
using ProjectPerseus.models;
using ProjectPerseus.queue;
using ProjectPerseus.revit;
using ProjectPerseus.util;
using UIApplication = Autodesk.Revit.UI.UIApplication;
using ARDB = Autodesk.Revit.DB;

namespace ProjectPerseus.ui
{
    /// <summary>
    /// Modeless "Graph" panel (GRAPH_PLAN.md stage 1; ribbon panel Graph > Relationship Viewer). Shows Revit's own
    /// relationships (graph/DerivedEdgeTypes: in room, to / from room, hosted by, in space, in group, on level, of type),
    /// the model's reference collections, and lists the relationship types set up on the server (graph/EdgeTypeCatalog)
    /// around the Revit selection (1 or 2 hops) or for every element of the active view, filtered three ways
    /// (compound rule filters, models/RuleFilterNode edited in ui/RuleFilterDialog: which elements show their edges, and
    /// the From / To ends of each edge; all / any / none groups of rules on category, family, type, level, workset,
    /// parameters...), grouped Outgoing / Incoming / Second hop, and draws them in the model
    /// as arrows in each relationship's colour (graph/GraphScene). The relationship list doubles as the legend: tick
    /// to show. Rows selected here are drawn bold; double-click zooms to both ends; right-click selects either end
    /// (the panel then follows that selection, so you can walk the graph). Pin keeps the current elements.
    /// WPF runs on Revit's main thread; button handlers run outside an API context, so model work goes through
    /// queue/OwnershipUiEvent. Revit events arrive via graph/GraphController.
    /// Your own relationships (stage 3): Connect (pick a relationship type, then its target in Revit: every selected
    /// element that may hold it is connected), Re-point, Remove, and Move to the type's store when some sit in the other
    /// one; all through graph/EdgeEditor (filters, cardinality, checkouts; one undo step).
    /// Sets (left column): the filters + hidden relationship types saved as models/RelationshipSet in the user's library
    /// or published to the model / project / server (graph/RelationshipSetStore, like marker sets). Selecting a set loads
    /// it (Active view scope); Save writes the panel's filters back; the tick draws the set in its views
    /// (graph/RelationshipSetEngine, also with the panel closed); Views… picks the views (ui/SetViewsDialog).
    /// </summary>
    internal class GraphWindow : Window
    {
        internal static GraphWindow Instance { get; private set; }

        private static readonly Brush Ink = Frozen(Color.FromRgb(0x2F, 0x3D, 0x57));
        private static readonly Brush Muted = Frozen(Color.FromRgb(0x6B, 0x72, 0x80));
        private static readonly Brush WarnBrush = Frozen(Color.FromRgb(0xB4, 0x5F, 0x06));
        private static readonly Brush LineBrush = Frozen(Color.FromRgb(0xE2, 0xE6, 0xEE));

        // Session state (kept while Revit runs, like the other panels' view settings).
        private static readonly HashSet<string> Hidden = new HashSet<string>(
            DerivedEdgeTypes.All.Where(t => !DerivedEdgeTypes.OnByDefault(t.Key)).Select(t => t.Key));
        private static int _hops = 1;
        private static bool _viewScope;
        private static bool _showInModel = true;
        private static RuleFilterNode ShowFilter = RuleFilterNode.NewGroup();
        private static RuleFilterNode FromFilter = RuleFilterNode.NewGroup();
        private static RuleFilterNode ToFilter = RuleFilterNode.NewGroup();
        // Ends passing From / To (element ids), worked out in an API context; null = filter empty (all pass).
        private HashSet<long> _fromOk, _toOk;
        private static double? _left, _top, _width, _height;

        private ARDB.Document _doc;
        private GraphIndex _lastIndex;
        private string _lastPanelNote;
        private string _docGuid;
        private EdgeTypeCatalog _catalog = EdgeTypeCatalog.For(null);
        private GraphCollector.Result _result;
        private List<long> _pinned;            // seeds while pinned; null = follow the selection
        private readonly List<EdgeRow> _rows = new List<EdgeRow>();
        private readonly ICollectionView _view;
        private bool _filling;

        private readonly StackPanel _typeList;
        private readonly DataGrid _grid;
        private readonly TextBlock _header, _status;
        private readonly TextBox _search;
        private readonly CheckBox _pin, _show;
        private readonly ComboBox _hopBox, _scopeBox;
        private readonly TextBlock _showSum, _fromSum, _toSum;
        private readonly Button _connect, _repoint, _remove, _move;

        // ── sets ──
        private RelationshipSet _set;          // the set loaded in the panel (null = none)
        private bool _setModified, _fillingSets, _setBusy;
        private readonly ListBox _setList;
        private readonly TextBlock _setNote;
        private readonly Button _saveSet, _setMore;
        private readonly TextBlock _editStatus;
        private readonly DispatcherTimer _collectTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };

        /// <summary>One listed edge.</summary>
        private class EdgeRow
        {
            public GraphEdge Edge { get; set; }
            public string Group { get; set; }
            public int GroupOrder { get; set; }
            public string From { get; set; }
            public string To { get; set; }
            public string Relationship { get; set; }
            public Brush Chip { get; set; }
            public string Tip { get; set; }
        }

        // ── open / close ─────────────────────────────────────────────────────

        /// <summary>Opens the panel or brings it to the front. API context (a command).</summary>
        internal static void Open(UIApplication app)
        {
            if (Instance != null)
            {
                if (Instance.WindowState == WindowState.Minimized) Instance.WindowState = WindowState.Normal;
                Instance.Activate();
                return;
            }
            var w = new GraphWindow();
            new WindowInteropHelper(w).Owner = app.MainWindowHandle;
            w.Show();
            w.Collect(app);
        }

        private GraphWindow()
        {
            Instance = this;
            Title = "Perseus — Graph";
            Width = _width ?? 1020;
            Height = _height ?? 560;
            MinWidth = 560;
            MinHeight = 360;
            if (_left.HasValue && _top.HasValue) { WindowStartupLocation = WindowStartupLocation.Manual; Left = _left.Value; Top = _top.Value; }
            else WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 12;
            Foreground = Ink;
            Background = Brushes.White;

            var root = new DockPanel { Margin = new Thickness(12) };

            // ── top: what is shown + options ──
            var top = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var refresh = IconButton("", "Refresh", "Reload the relationship types and collections from the server, then read the relationships again", (s, e) => Refresh());
            DockPanel.SetDock(refresh, Dock.Right);
            top.Children.Add(refresh);
            _show = new CheckBox { Content = "Show in model", IsChecked = _showInModel, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0),
                                   ToolTip = "Draw the listed relationships as arrows in the model views (on screen only)" };
            _show.Click += (s, e) => { _showInModel = _show.IsChecked == true; OwnershipUiEvent.Run(Draw); };
            DockPanel.SetDock(_show, Dock.Right);
            top.Children.Add(_show);
            _scopeBox = new ComboBox { Width = 110, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0),
                                       ToolTip = "Selection: the selected elements' relationships (both ways). Active view: the relationships of every element in the view that passes 'Show edges of'." };
            _scopeBox.Items.Add("Selection");
            _scopeBox.Items.Add("Active view");
            _scopeBox.SelectedIndex = _viewScope ? 1 : 0;
            _hopBox = new ComboBox { Width = 80, VerticalAlignment = VerticalAlignment.Center, ToolTip = "1 hop: the selected elements' own relationships. 2 hops: also those of the elements they relate to (not through levels or types)." };
            _hopBox.Items.Add("1 hop");
            _hopBox.Items.Add("2 hops");
            _hopBox.SelectedIndex = _hops == 2 ? 1 : 0;
            _hopBox.SelectionChanged += (s, e) => { _hops = _hopBox.SelectedIndex == 1 ? 2 : 1; OwnershipUiEvent.Run(Collect); };
            DockPanel.SetDock(_hopBox, Dock.Right);
            top.Children.Add(_hopBox);
            _scopeBox.SelectionChanged += (s, e) =>
            {
                _viewScope = _scopeBox.SelectedIndex == 1;
                UpdateScopeControls();
                UpdateFilterSummaries();
                OwnershipUiEvent.Run(Collect);
            };
            DockPanel.SetDock(_scopeBox, Dock.Right);
            top.Children.Add(_scopeBox);
            _pin = new CheckBox { Content = "Pin", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0),
                                  ToolTip = "Keep showing these elements when the Revit selection changes" };
            _pin.Click += (s, e) => TogglePin();
            DockPanel.SetDock(_pin, Dock.Right);
            top.Children.Add(_pin);
            _header = new TextBlock { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            top.Children.Add(_header);
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);

            // ── filters: which elements show their edges, and the From / To ends ──
            var filters = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            filters.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            filters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            filters.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _showSum = FilterRow(filters, 0, FilterSlot.Show, "Show edges of", "Only these elements show their relationships (the selection or, in Active view, every element of the view)");
            _fromSum = FilterRow(filters, 1, FilterSlot.From, "From", "Only relationships whose 'from' element passes");
            _toSum = FilterRow(filters, 2, FilterSlot.To, "To", "Only relationships whose 'to' element passes");
            UpdateFilterSummaries();
            DockPanel.SetDock(filters, Dock.Top);
            root.Children.Add(filters);

            // ── bottom: status ──
            _status = new TextBlock { Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
            DockPanel.SetDock(_status, Dock.Bottom);
            root.Children.Add(_status);
            var editBar = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
            _move = MakeButton("Move", "Move these relationships into the store their type uses now", (s, e) => MoveMisplaced());
            _move.Visibility = Visibility.Collapsed;
            DockPanel.SetDock(_move, Dock.Right);
            editBar.Children.Add(_move);
            _editStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            editBar.Children.Add(_editStatus);
            DockPanel.SetDock(editBar, Dock.Bottom);
            root.Children.Add(editBar);

            var body = new Grid();
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // ── sets: saved filters (private library + published), drawn in their views when ticked ──
            var setsPanel = new DockPanel();
            var setsHead = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            _setMore = MakeButton("More ▾", "Save as new, rename, delete, views, publish…", (s, e) => ShowSetMenu());
            _setMore.MinWidth = 0;
            setsHead.Children.Add(Docked(_setMore, Dock.Right));
            _saveSet = MakeButton("Save", "Save the panel's filters and relationship types into the selected set", (s, e) => SaveSet());
            _saveSet.MinWidth = 0;
            _saveSet.Margin = new Thickness(0, 0, 4, 0);
            setsHead.Children.Add(Docked(_saveSet, Dock.Right));
            var newSet = MakeButton("New", "Save the panel's filters and relationship types as a new set", (s, e) => SaveSetAs());
            newSet.MinWidth = 0;
            newSet.Margin = new Thickness(0, 0, 4, 0);
            setsHead.Children.Add(Docked(newSet, Dock.Right));
            setsHead.Children.Add(new TextBlock { Text = "Sets", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            setsPanel.Children.Add(Docked(setsHead, Dock.Top));
            _setNote = new TextBlock { Foreground = Muted, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
            setsPanel.Children.Add(Docked(_setNote, Dock.Bottom));
            _setList = new ListBox { BorderBrush = LineBrush, ToolTip = "Select a set to load its filters. Tick it to draw it in its views (also with this panel closed)." };
            ScrollViewer.SetHorizontalScrollBarVisibility(_setList, ScrollBarVisibility.Disabled);
            _setList.SelectionChanged += (s, e) => { if (!_fillingSets) OnSetPicked(); };
            setsPanel.Children.Add(_setList);
            Grid.SetColumn(setsPanel, 0);
            body.Children.Add(setsPanel);

            // ── left: relationship types (the legend) ──
            var left = new DockPanel();
            var typesLabel = new TextBlock { Text = "Relationships", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
            DockPanel.SetDock(typesLabel, Dock.Top);
            left.Children.Add(typesLabel);
            var allNone = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            allNone.Children.Add(MakeButton("All", "Show every relationship", (s, e) => SetAllTypes(true)));
            var none = MakeButton("None", "Hide every relationship", (s, e) => SetAllTypes(false));
            none.Margin = new Thickness(6, 0, 0, 0);
            allNone.Children.Add(none);
            DockPanel.SetDock(allNone, Dock.Bottom);
            left.Children.Add(allNone);
            var editTypes = MakeButton("Relationship Types…", "Set up your own kinds of relationship (this model, its project or server-wide)",
                (s, e) => OwnershipUiEvent.Run(a => { try { a.PostCommand(Autodesk.Revit.UI.RevitCommandId.LookupCommandId(EditTypesCommandId)); } catch (Exception ex) { Log.Info($"[Graph] open editor: {ex.Message}"); } }));
            editTypes.Margin = new Thickness(0, 8, 0, 0);
            DockPanel.SetDock(editTypes, Dock.Bottom);
            left.Children.Add(editTypes);
            _typeList = new StackPanel();
            left.Children.Add(new ScrollViewer { Content = _typeList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, BorderBrush = LineBrush });
            Grid.SetColumn(left, 2);
            body.Children.Add(left);

            // ── right: search + edge list ──
            var right = new DockPanel();
            _search = new TextBox { Margin = new Thickness(0, 0, 0, 6), ToolTip = "Filter by element, category or relationship" };
            _search.TextChanged += (s, e) => _view?.Refresh();
            var searchRow = new DockPanel();
            var searchLabel = new TextBlock { Text = "Search", Foreground = Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 6) };
            DockPanel.SetDock(searchLabel, Dock.Left);
            searchRow.Children.Add(searchLabel);
            searchRow.Children.Add(_search);
            DockPanel.SetDock(searchRow, Dock.Top);
            right.Children.Add(searchRow);
            var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            _connect = MakeButton("Connect ▾", "Relate the selected elements to an element you pick: choose the relationship type, then pick its target in Revit", (s, e) => ShowConnectMenu());
            _repoint = MakeButton("Re-point…", "Point the selected relationship rows at another element you pick", (s, e) => Repoint());
            _remove = MakeButton("Remove", "Remove the selected relationship rows (your own relationships only)", (s, e) => RemoveSelected());
            _repoint.Margin = _remove.Margin = new Thickness(6, 0, 0, 0);
            tools.Children.Add(_connect);
            tools.Children.Add(_repoint);
            tools.Children.Add(_remove);
            DockPanel.SetDock(tools, Dock.Top);
            right.Children.Add(tools);

            _grid = new DataGrid
            {
                AutoGenerateColumns = false, IsReadOnly = true, HeadersVisibility = DataGridHeadersVisibility.Column,
                SelectionMode = DataGridSelectionMode.Extended, SelectionUnit = DataGridSelectionUnit.FullRow,
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal, HorizontalGridLinesBrush = LineBrush,
                BorderBrush = LineBrush, Background = Brushes.White, RowHeaderWidth = 0, CanUserAddRows = false,
            };
            _grid.Columns.Add(new DataGridTextColumn { Header = "From", Binding = new Binding("From"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
            _grid.Columns.Add(RelationshipColumn());
            _grid.Columns.Add(new DataGridTextColumn { Header = "To", Binding = new Binding("To"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
            var rowStyle = new Style(typeof(DataGridRow));
            rowStyle.Setters.Add(new Setter(ToolTipProperty, new Binding("Tip")));
            _grid.RowStyle = rowStyle;
            _grid.GroupStyle.Add(GroupHeader());
            _grid.SelectionChanged += (s, e) => { if (!_filling) { UpdateEditButtons(); OwnershipUiEvent.Run(Draw); } };
            _grid.MouseDoubleClick += (s, e) => { if (Selected().Count > 0) ZoomToSelected(); };
            _grid.ContextMenu = RowMenu();
            right.Children.Add(_grid);
            Grid.SetColumn(right, 4);
            body.Children.Add(right);
            root.Children.Add(body);
            Content = root;

            _view = CollectionViewSource.GetDefaultView(_rows);
            _view.GroupDescriptions.Add(new PropertyGroupDescription("Group"));
            _view.SortDescriptions.Add(new SortDescription("GroupOrder", ListSortDirection.Ascending));
            _view.SortDescriptions.Add(new SortDescription("Relationship", ListSortDirection.Ascending));
            _view.Filter = o => Matches((EdgeRow)o);
            _grid.ItemsSource = _view;

            _collectTimer.Tick += (s, e) => { _collectTimer.Stop(); OwnershipUiEvent.Run(Collect); };
            RelationshipSetStore.Reloaded += OnSetsReloaded;
            RelationshipSetStore.Changed += OnSetsChanged;
            Closed += (s, e) =>
            {
                Instance = null;
                RelationshipSetStore.Reloaded -= OnSetsReloaded;
                RelationshipSetStore.Changed -= OnSetsChanged;
                _collectTimer.Stop();
                _left = Left; _top = Top; _width = Width; _height = Height;
                OwnershipUiEvent.Run(a =>
                {
                    GraphScene.Clear();
                    try { a.ActiveUIDocument?.RefreshActiveView(); } catch { /* no view */ }
                });
            };
            UpdateScopeControls();
            FillTypes();
            FillSets();
        }

        private enum FilterSlot { Show, From, To }

        private static RuleFilterNode FilterOf(FilterSlot slot) => slot == FilterSlot.Show ? ShowFilter : slot == FilterSlot.From ? FromFilter : ToFilter;

        // One filter row: label, summary of the rules, Edit… (ui/RuleFilterDialog) and Clear.
        private TextBlock FilterRow(Grid grid, int row, FilterSlot slot, string label, string tip)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 4), ToolTip = tip, MinWidth = 90 };
            Grid.SetRow(l, row); Grid.SetColumn(l, 0);
            grid.Children.Add(l);
            var sum = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var border = new Border { BorderBrush = LineBrush, BorderThickness = new Thickness(1), Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(0, 0, 6, 4), Child = sum, Background = Brushes.White, Cursor = Cursors.Hand };
            border.MouseLeftButtonUp += (s, e) => EditFilter(slot, label);
            Grid.SetRow(border, row); Grid.SetColumn(border, 1);
            grid.Children.Add(border);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            buttons.Children.Add(MakeButton("Edit…", "Build the filter: groups of rules matching all / any / none, on category, family, type, name, level, workset or any parameter", (s, e) => EditFilter(slot, label)));
            var clear = MakeButton("Clear", "Remove this filter (everything passes)", (s, e) => ApplyFilter(slot, RuleFilterNode.NewGroup()));
            clear.Margin = new Thickness(6, 0, 0, 0);
            buttons.Children.Add(clear);
            Grid.SetRow(buttons, row); Grid.SetColumn(buttons, 2);
            grid.Children.Add(buttons);
            return sum;
        }

        private void UpdateFilterSummaries()
        {
            void Set(TextBlock t, RuleFilterNode f, string none)
            {
                bool empty = RuleFilter.IsEmpty(f);
                t.Text = empty ? none : RuleFilter.Describe(f);
                t.Foreground = empty ? Muted : Ink;
                t.ToolTip = empty ? "Click to build a filter" : RuleFilter.Describe(f);
            }
            Set(_showSum, ShowFilter, _viewScope ? "Every element of the view" : "Every selected element");
            Set(_fromSum, FromFilter, "Any element");
            Set(_toSum, ToFilter, "Any element");
        }

        // Snapshot of the elements the filter applies to (API context), then the editor (outside it, modal).
        private void EditFilter(FilterSlot slot, string label)
        {
            OwnershipUiEvent.Run(app =>
            {
                ElementFacts.Snapshot snap = null;
                try
                {
                    if (_doc != null && _doc.IsValidObject && _result != null)
                    {
                        var ids = slot == FilterSlot.Show ? _result.Candidates
                                : slot == FilterSlot.From ? _result.Edges.Select(e => e.FromId).ToList()
                                : _result.Edges.Select(e => e.ToId).ToList();
                        snap = ElementFacts.Take(_doc, ids);
                    }
                }
                catch (Exception ex) { Log.Info($"[Graph] filter sample: {ex.Message}"); }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (Instance != this) return;
                    string subject = slot == FilterSlot.Show
                        ? "Which elements show their relationships: " + (_viewScope ? "every element of the active view that passes." : "the selected elements that pass.")
                        : slot == FilterSlot.From ? "Only relationships whose 'from' element passes are listed and drawn."
                        : "Only relationships whose 'to' element passes are listed and drawn.";
                    var edited = RuleFilterDialog.Edit(this, label + " filter", subject + " Values are suggested from these elements.", FilterOf(slot), snap);
                    if (edited != null) ApplyFilter(slot, edited);
                }));
            });
        }

        private void ApplyFilter(FilterSlot slot, RuleFilterNode filter)
        {
            if (slot == FilterSlot.Show) ShowFilter = filter;
            else if (slot == FilterSlot.From) FromFilter = filter;
            else ToFilter = filter;
            MarkSetModified();
            UpdateFilterSummaries();
            if (slot == FilterSlot.Show) { OwnershipUiEvent.Run(Collect); return; }
            OwnershipUiEvent.Run(a =>
            {
                EvaluateEnds();
                FillAll();
                Draw(a);
            });
        }

        // From / To filters over the collected edges' ends, once per element (API context).
        private void EvaluateEnds()
        {
            _fromOk = _toOk = null;
            if (_result == null || _doc == null || !_doc.IsValidObject) return;
            HashSet<long> Eval(RuleFilterNode f, IEnumerable<long> ids)
            {
                if (RuleFilter.IsEmpty(f)) return null;
                var ok = new HashSet<long>();
                foreach (var id in ids.Distinct())
                {
                    var el = _doc.GetElement(RevitExtensions.CreateId(id));
                    if (el != null && RuleFilter.Matches(f, ElementFacts.Of(el))) ok.Add(id);
                }
                return ok;
            }
            try
            {
                _fromOk = Eval(FromFilter, _result.Edges.Select(e => e.FromId));
                _toOk = Eval(ToFilter, _result.Edges.Select(e => e.ToId));
            }
            catch (Exception ex) { Log.Info($"[Graph] end filters: {ex.Message}"); _fromOk = _toOk = null; }
        }

        private bool EndsPass(GraphEdge e) => (_fromOk == null || _fromOk.Contains(e.FromId)) && (_toOk == null || _toOk.Contains(e.ToId));

        private void UpdateScopeControls()
        {
            _hopBox.IsEnabled = !_viewScope;
            _pin.IsEnabled = !_viewScope;
            if (_viewScope && _pin.IsChecked == true) { _pin.IsChecked = false; _pinned = null; }
        }

        /// <summary>The edge's type is ticked and both its ends pass the From / To filters.</summary>
        private bool Shown(GraphEdge e) => !Hidden.Contains(e.TypeKey) && EndsPass(e);

        // ── Revit events (API context, via graph/GraphController) ──────────────

        internal void OnRevitSelection(ARDB.Document doc, ICollection<ARDB.ElementId> ids)
        {
            if (_pinned != null || _viewScope) return;
            Schedule(220);
        }

        internal void OnViewActivated(ARDB.Document doc)
        {
            // Same model: the arrows follow by themselves, unless the panel lists the active view's elements.
            if (!_viewScope && _doc != null && doc != null && doc.Equals(_doc)) return;
            _pinned = null;
            _pin.IsChecked = false;
            Schedule(220);
        }

        internal void OnDocumentChanged(ARDB.Document doc)
        {
            if (_doc == null || doc == null || !doc.Equals(_doc)) return;
            Schedule(700);
        }

        private void Schedule(int ms)
        {
            _collectTimer.Stop();
            _collectTimer.Interval = TimeSpan.FromMilliseconds(ms);
            _collectTimer.Start();
        }

        // ── collect + fill (API context) ─────────────────────────────────────

        private void Collect(UIApplication app)
        {
            if (Instance != this) return;
            var uidoc = app?.ActiveUIDocument;
            var doc = uidoc?.Document;
            if (doc == null || doc.IsFamilyDocument)
            {
                _doc = null; _result = null;
                FillAll();
                _header.Text = "No model open";
                Draw(app);
                return;
            }
            if (!DocumentSettle.IsSettled(doc)) { Schedule(1500); return; }   // saving / syncing: read later
            if (_doc != null && !_doc.Equals(doc)) _pinned = null;
            _doc = doc;
            try { _docGuid = ModelGuidStorage.TryGet(doc); } catch { _docGuid = null; }
            _catalog = EdgeTypeCatalog.For(_docGuid);
            var seeds = _viewScope ? new List<ARDB.ElementId>()
                : _pinned != null ? _pinned.Select(RevitExtensions.CreateId).ToList()
                : uidoc.Selection.GetElementIds().ToList();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                // Hidden relationship types aren't worked out at all (they'd only use up the caps).
                Func<string, bool> wanted = k => !Hidden.Contains(k);
                _result = _viewScope ? GraphCollector.CollectView(doc, uidoc.ActiveView, ShowFilter, _catalog, wanted)
                                     : GraphCollector.Collect(doc, seeds, _hops, ShowFilter, _catalog, wanted);
            }
            catch (Exception ex)
            {
                Log.Warn($"[Graph] collect failed: {ex.Message}");
                _result = null;
            }
            if (clock.ElapsedMilliseconds > 500) Log.Info($"[Graph] collected {_result?.Edges.Count ?? 0} edge(s) around {seeds.Count} element(s) in {clock.ElapsedMilliseconds} ms");
            int authored = _result?.Edges.Count(e => e.Stored != null) ?? 0;
            string panelNote = $"{(_viewScope ? "view" : "selection")}|{string.Join(",", seeds.Take(5).Select(s => s.GetIdValue()))}|{authored}|{_result?.Edges.Count ?? 0}";
            if (panelNote != _lastPanelNote)
            {
                _lastPanelNote = panelNote;
                Log.Info($"[Graph] panel ({(_viewScope ? "active view" : seeds.Count + " selected")}): {_result?.Edges.Count ?? 0} relationship(s), {authored} of your own" +
                         (_set != null ? $"; set loaded: {_set.Name}" : "") +
                         $"; hidden types: {(Hidden.Count == 0 ? "none" : string.Join(", ", Hidden))}");
            }
            try { _lastIndex = GraphIndex.For(doc); } catch { _lastIndex = null; }
            EvaluateEnds();
            _header.Text = _viewScope ? $"Active view: {uidoc.ActiveView?.Name} — {_result?.Seeds.Count ?? 0} element(s)" : HeaderText(doc, seeds);
            FillAll();
            Draw(app);
        }

        private string HeaderText(ARDB.Document doc, List<ARDB.ElementId> seeds)
        {
            string pinned = _pinned != null ? " (pinned)" : "";
            if (seeds.Count == 0) return "Select elements in Revit to see their relationships";
            if (seeds.Count == 1)
            {
                var el = doc.GetElement(seeds[0]);
                if (el != null) return $"{GraphCollector.Describe(el)} — {el.Category?.Name ?? "element"} {el.Id.GetIdValue()}{pinned}";
            }
            return $"{seeds.Count} elements{pinned}";
        }

        private void FillAll()
        {
            FillTypes();
            FillRows();
        }

        private void FillRows()
        {
            _filling = true;
            try
            {
                var keep = new HashSet<string>(Selected().Select(r => r.Edge.Key));
                _rows.Clear();
                if (_result != null)
                {
                    foreach (var e in _result.Edges)
                    {
                        if (!Shown(e)) continue;
                        var type = _catalog.Get(e.TypeKey);
                        bool fromSeed = _result.Seeds.Contains(e.FromId), toSeed = _result.Seeds.Contains(e.ToId);
                        _rows.Add(new EdgeRow
                        {
                            Edge = e,
                            Group = fromSeed ? "Outgoing" : toSeed ? "Incoming" : "Second hop",
                            GroupOrder = fromSeed ? 0 : toSeed ? 1 : 2,
                            From = e.FromName,
                            To = e.ToName,
                            Relationship = (type?.Label ?? e.TypeKey) + StatusSuffix(e.Status),
                            Chip = ChipBrush(type?.Color),
                            Tip = $"{e.FromCategory} {e.FromId}  →  {type?.Label ?? e.TypeKey}  →  {e.ToCategory} {e.ToId}" +
                                  (type != null && !type.Drawable ? "\n(listed only: not drawn in the model)" : "") +
                                  (e.Store == null ? "" : $"\nStored as {(e.Store == GraphEdgeType.Parameter ? "a parameter on the 'from' element" : "plugin data")}") +
                                  StatusTip(e.Status),
                        });
                    }
                }
                _view.Refresh();
                foreach (var r in _rows) if (keep.Contains(r.Edge.Key)) _grid.SelectedItems.Add(r);
            }
            finally { _filling = false; }
            UpdateStatus();
        }

        private void FillTypes()
        {
            _typeList.Children.Clear();
            // Counts after the From / To filters, so the legend says what the list would show.
            var counts = (_result?.Edges ?? new List<GraphEdge>())
                .Where(EndsPass)
                .GroupBy(e => e.TypeKey).ToDictionary(g => g.Key, g => g.Count());
            EdgeSource? group = null;
            foreach (var t in _catalog.All)
            {
                if (group != t.Source)
                {
                    group = t.Source;
                    string title = t.Source == EdgeSource.Derived ? "Revit" : t.Source == EdgeSource.Authored ? "Your relationship types" : "Collections";
                    _typeList.Children.Add(new TextBlock { Text = title, Foreground = Muted, FontSize = 11, Margin = new Thickness(0, _typeList.Children.Count == 0 ? 0 : 8, 0, 2) });
                }
                counts.TryGetValue(t.Key, out int n);
                string tip = string.IsNullOrWhiteSpace(t.Description) ? t.Label : t.Description;
                if (t.Source == EdgeSource.Authored)
                    tip += $"\n{TypeSummary(t)}\nCreating these relationships in Revit comes next: none can exist in the model yet.";
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2), ToolTip = tip + (t.Drawable ? "" : " Not drawn in the model.") };
                var box = new CheckBox { IsChecked = !Hidden.Contains(t.Key), VerticalAlignment = VerticalAlignment.Center, Tag = t.Key };
                box.Click += (s, e) =>
                {
                    var key = (string)((CheckBox)s).Tag;
                    bool shown = ((CheckBox)s).IsChecked == true;
                    if (shown) Hidden.Remove(key); else Hidden.Add(key);
                    MarkSetModified();
                    if (shown) Schedule(150);   // hidden types aren't collected: read the relationships again
                    FillRows();
                    OwnershipUiEvent.Run(Draw);
                };
                DockPanel.SetDock(box, Dock.Left);
                row.Children.Add(box);
                var chip = new Border
                {
                    Width = 18, Height = 4, CornerRadius = new CornerRadius(2), Background = ChipBrush(t.Color), Margin = new Thickness(4, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center, Opacity = t.Drawable ? 1 : 0.45,
                };
                DockPanel.SetDock(chip, Dock.Left);
                row.Children.Add(chip);
                var count = new TextBlock { Text = n > 0 ? n.ToString() : "", Foreground = Muted, VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(count, Dock.Right);
                row.Children.Add(count);
                row.Children.Add(new TextBlock { Text = t.Label, VerticalAlignment = VerticalAlignment.Center, Foreground = n > 0 ? Ink : Muted });
                _typeList.Children.Add(row);
            }
        }

        private void SetAllTypes(bool on)
        {
            MarkSetModified();
            Hidden.Clear();
            if (!on) foreach (var t in _catalog.All) Hidden.Add(t.Key);
            if (on) Schedule(150);
            FillAll();
            OwnershipUiEvent.Run(Draw);
        }

        private bool Matches(EdgeRow r)
        {
            string q = _search?.Text?.Trim();
            if (string.IsNullOrEmpty(q)) return true;
            bool Has(string s) => s != null && s.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
            return Has(r.From) || Has(r.To) || Has(r.Relationship) || Has(r.Edge.FromCategory) || Has(r.Edge.ToCategory);
        }

        private static string StatusSuffix(string status) =>
            status == GraphIndex.Broken ? "  ⚠ missing" : status == GraphIndex.Stale ? "  (renamed)" : status == GraphIndex.TooMany ? "  ⚠ too many" : "";

        private static string StatusTip(string status) =>
            status == GraphIndex.Broken ? "\nThe element it pointed at is gone: Re-point or Remove it."
            : status == GraphIndex.Stale ? "\nThe element it points at was renamed since (the relationship still holds)."
            : status == GraphIndex.TooMany ? "\nMore relationships of this type at one end than its cardinality allows: remove the extra ones." : "";

        private void UpdateEditButtons()
        {
            bool any = _catalog.All.Any(t => t.Source == EdgeSource.Authored);
            _connect.IsEnabled = _doc != null;
            _connect.ToolTip = any ? "Relate the selected elements to an element you pick: choose the relationship type, then pick its target in Revit"
                                   : "No relationship types yet: set them up with Relationship Types…";
            var own = Selected().Where(r => r.Edge.Stored != null).ToList();
            _remove.IsEnabled = own.Count > 0;
            _repoint.IsEnabled = own.Count > 0 && own.Select(r => r.Edge.TypeKey).Distinct().Count() == 1;
            var index = _lastIndex;
            int misplaced = index?.All.Count(e => e.Misplaced) ?? 0;
            _move.Visibility = misplaced > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (misplaced > 0 && string.IsNullOrEmpty(_editStatus.Text))
            {
                _editStatus.Text = $"{misplaced} relationship(s) are stored where their type no longer keeps them (its storage changed). They still count; Move puts them in the right store.";
                _editStatus.Foreground = WarnBrush;
            }
        }

        private void UpdateStatus()
        {
            UpdateEditButtons();
            if (_result == null) { _status.Text = ""; return; }
            int listed = _rows.Count, total = _result.Edges.Count;
            int drawable = _rows.Count(r => _catalog.Get(r.Edge.TypeKey)?.Drawable == true);
            string text = $"{listed} relationship(s) listed";
            if (total > listed) text += $", {total - listed} filtered out";
            if (_result.FilteredOut > 0) text += $"; {_result.FilteredOut} element(s) not showing their edges (Show edges of)";
            if (_showInModel) text += $"; {drawable} drawn in the model";
            text += ". Double-click a row to zoom to both ends; right-click to select an end.";
            _status.Text = text;
            _status.Foreground = Muted;
            if (_result.Truncated)
            {
                _status.Text += _viewScope
                    ? $" Not everything is listed: at most {GraphCollector.MaxViewSeeds} elements and {GraphCollector.MaxEdges} relationships; narrow 'Show edges of'."
                    : $" Not everything is listed: at most {GraphCollector.MaxIncomingPerNode} incoming per element and {GraphCollector.MaxEdges} in all.";
                _status.Foreground = WarnBrush;
            }
        }

        internal const string EditTypesCommandId = "CustomCtrl_%CustomCtrl_%Perseus%Graph%Button_EdgeTypes";

        /// <summary>"Signage → Rooms; many to one; plugin data" for a tooltip.</summary>
        internal static string TypeSummary(GraphEdgeType t)
        {
            string from = RuleFilter.Describe(t.FromFilter), to = RuleFilter.Describe(t.ToFilter);
            return $"{(from.Length == 0 ? "any element" : from)} → {(to.Length == 0 ? "any element" : to)}; {t.Cardinality?.Replace('_', ' ')}; " +
                   $"{(t.Storage == GraphEdgeType.Parameter ? "parameter " + t.ParameterName : "plugin data")}";
        }

        /// <summary>Reloads the server lists (relationship types, collections) on a Task, then re-collects.</summary>
        internal void Refresh()
        {
            string guid = _docGuid, baseUrl = config.Config.Instance.BaseUrl;
            _status.Text = "Reloading…";
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    if (guid != null && !string.IsNullOrEmpty(baseUrl))
                    {
                        EdgeTypesCache.LoadNow(guid, baseUrl);
                        collections.CollectionsCache.LoadNow(guid, baseUrl);
                    }
                }
                catch (Exception ex) { Log.Info($"[Graph] reload: {ex.Message}"); }
                Dispatcher.BeginInvoke(new Action(() => { if (Instance == this) OwnershipUiEvent.Run(Collect); }));
            });
        }

        // ── drawing (API context) ────────────────────────────────────────────

        private void Draw(UIApplication app)
        {
            try
            {
                if (Instance != this) return;
                if (!_showInModel || _doc == null || _result == null || !_doc.IsValidObject) GraphScene.Clear();
                else
                {
                    var emphasised = new HashSet<string>(Selected().Select(r => r.Edge.Key));
                    GraphScene.Show(_doc, _result, _result.Edges.Where(Shown), _catalog.Get, emphasised);
                }
                app?.ActiveUIDocument?.RefreshActiveView();
            }
            catch (Exception ex) { Log.Info($"[Graph] draw: {ex.Message}"); }
        }

        // ── row actions ──────────────────────────────────────────────────────

        private List<EdgeRow> Selected() => _grid?.SelectedItems.OfType<EdgeRow>().ToList() ?? new List<EdgeRow>();

        private void ZoomToSelected()
        {
            var ids = Selected().SelectMany(r => new[] { r.Edge.FromId, r.Edge.ToId }).Distinct().ToList();
            OwnershipUiEvent.Run(a =>
            {
                try
                {
                    var uidoc = a.ActiveUIDocument;
                    if (uidoc == null || _doc == null || !uidoc.Document.Equals(_doc)) return;
                    var existing = ids.Select(RevitExtensions.CreateId).Where(id => _doc.GetElement(id) != null).ToList();
                    if (existing.Count > 0) uidoc.ShowElements(existing);
                }
                catch (Exception ex) { Log.Info($"[Graph] zoom: {ex.Message}"); }
            });
        }

        private void SelectEnds(bool from, bool to)
        {
            var ids = Selected().SelectMany(r => (from ? new[] { r.Edge.FromId } : new long[0]).Concat(to ? new[] { r.Edge.ToId } : new long[0])).Distinct().ToList();
            if (ids.Count == 0) return;
            OwnershipUiEvent.Run(a =>
            {
                try
                {
                    var uidoc = a.ActiveUIDocument;
                    if (uidoc == null || _doc == null || !uidoc.Document.Equals(_doc)) return;
                    uidoc.Selection.SetElementIds(ids.Select(RevitExtensions.CreateId).Where(id => _doc.GetElement(id) != null).ToList());
                }
                catch (Exception ex) { Log.Info($"[Graph] select: {ex.Message}"); }
            });
        }

        private ContextMenu RowMenu()
        {
            var menu = new ContextMenu();
            MenuItem Item(string text, Action act)
            {
                var m = new MenuItem { Header = text };
                m.Click += (s, e) => act();
                menu.Items.Add(m);
                return m;
            }
            Item("Zoom to both ends", ZoomToSelected);
            menu.Items.Add(new Separator());
            Item("Select the 'from' element", () => SelectEnds(true, false));
            Item("Select the 'to' element", () => SelectEnds(false, true));
            Item("Select both", () => SelectEnds(true, true));
            menu.Items.Add(new Separator());
            var flip = Item("Flip To/From room", FlipSelectedDoors);
            var rp = Item("Re-point…", Repoint);
            var rm = Item("Remove", RemoveSelected);
            menu.Opened += (s, e) =>
            {
                foreach (var m in menu.Items.OfType<MenuItem>()) m.IsEnabled = Selected().Count > 0;
                rp.IsEnabled = _repoint.IsEnabled;
                flip.IsEnabled = FlipDoors().Count > 0;
                flip.Header = FlipDoors().Count > 1 ? $"Flip To/From room of {FlipDoors().Count} doors" : "Flip To/From room";
                rm.IsEnabled = _remove.IsEnabled;
            };
            return menu;
        }

        // Doors / windows of the selected To room / From room rows (each once).
        private List<long> FlipDoors() =>
            Selected().Where(r => r.Edge.TypeKey == DerivedEdgeTypes.ToRoom || r.Edge.TypeKey == DerivedEdgeTypes.FromRoom)
                      .Select(r => r.Edge.FromId).Distinct().ToList();

        private void FlipSelectedDoors()
        {
            var doors = FlipDoors();
            if (doors.Count > 0) GraphBadges.Flip(doors);   // the model change re-collects the panel
        }

        // ── editing your own relationships (graph/EdgeEditor; API context inside) ──

        private void ShowConnectMenu()
        {
            var menu = new ContextMenu { PlacementTarget = _connect, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            var types = _catalog.All.Where(t => t.Source == EdgeSource.Authored).ToList();
            if (types.Count == 0)
            {
                var none = new MenuItem { Header = "No relationship types yet: Relationship Types…" };
                none.Click += (s, e) => OwnershipUiEvent.Run(a => { try { a.PostCommand(Autodesk.Revit.UI.RevitCommandId.LookupCommandId(EditTypesCommandId)); } catch { } });
                menu.Items.Add(none);
            }
            foreach (var t in types)
            {
                var item = new MenuItem
                {
                    Header = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Children =
                        {
                            new Border { Width = 16, Height = 4, CornerRadius = new CornerRadius(2), Background = ChipBrush(t.Color), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center },
                            new TextBlock { Text = t.Label },
                        },
                    },
                    ToolTip = TypeSummary(t),
                };
                var type = t;
                item.Click += (s, e) => Connect(type);
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        }

        private void SetEditStatus(string text, bool warn)
        {
            if (!string.IsNullOrEmpty(text)) Log.Info($"[Graph] {(warn ? "edit refused / problem" : "edit")}: {text}");
            _editStatus.Text = text ?? "";
            _editStatus.Foreground = warn ? WarnBrush : Muted;
        }

        // The selected elements that may hold the relationship, then a pick of its target (filtered to the type's 'to' end).
        private void Connect(GraphEdgeType type)
        {
            OwnershipUiEvent.Run(app =>
            {
                try
                {
                    var uidoc = app.ActiveUIDocument;
                    var doc = uidoc?.Document;
                    if (doc == null || doc.IsReadOnly) { SetEditStatus("Open an editable model first.", true); return; }
                    var picked = uidoc.Selection.GetElementIds().Select(id => doc.GetElement(id)).Where(x => x != null).ToList();
                    if (picked.Count == 0 && _result != null) picked = _result.Seeds.Select(id => doc.GetElement(RevitExtensions.CreateId(id))).Where(x => x != null).ToList();
                    var froms = picked.Where(x => EdgeEditor.FromProblem(type, x) == null).ToList();
                    Log.Info($"[Graph] connect '{type.Key}': {picked.Count} element(s) selected ({string.Join(", ", picked.Take(3).Select(GraphCollector.Describe))}" +
                             $"{(picked.Count > 3 ? ", ..." : "")}), {froms.Count} match its From filter ({(RuleFilter.IsEmpty(type.FromFilter) ? "any element" : RuleFilter.Describe(type.FromFilter))}); " +
                             $"To filter: {(RuleFilter.IsEmpty(type.ToFilter) ? "any element" : RuleFilter.Describe(type.ToFilter))}; view '{uidoc.ActiveView?.Name}' ({uidoc.ActiveView?.ViewType})");
                    if (froms.Count == 0)
                    {
                        SetEditStatus(picked.Count == 0 ? $"Select the elements that '{type.Label}' starts from, then Connect."
                                                        : EdgeEditor.FromProblem(type, picked[0]), true);
                        return;
                    }
                    var exclude = new HashSet<long>(froms.Select(x => x.Id.GetIdValue()));
                    ARDB.Reference r;
                    var endFilter = new EndFilter(type, exclude);
                    try
                    {
                        r = uidoc.Selection.PickObject(Autodesk.Revit.UI.Selection.ObjectType.Element, endFilter,
                            $"Pick what {(froms.Count == 1 ? "'" + GraphCollector.Describe(froms[0]) + "'" : froms.Count + " elements")} '{type.Label}' (Esc to cancel)");
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                    {
                        Log.Info($"[Graph] connect pick: {endFilter.Summary()}");
                        SetEditStatus("Connect cancelled." + (endFilter.RefusedCount > 0 ? $" {endFilter.RefusedCount} element(s) under the cursor couldn't be picked, e.g. {endFilter.FirstReason}" : ""), endFilter.RefusedCount > 0);
                        return;
                    }
                    Log.Info($"[Graph] connect pick: {endFilter.Summary()}");
                    var to = doc.GetElement(r);
                    var editor = new EdgeEditor(doc, GraphIndex.For(doc));
                    foreach (var f in froms) editor.Connect(type, f, to);
                    int n = editor.Apply();
                    Report(editor, n == 0 ? null : $"{froms.Count - editor.Refused.Count} element(s) now '{type.Label}' '{GraphCollector.Describe(to)}'.");
                    Collect(app);
                }
                catch (Exception ex) { Log.Warn($"[Graph] connect: {ex.Message}"); SetEditStatus("Couldn't connect: " + ex.Message, true); }
            });
        }

        private void RemoveSelected()
        {
            var stored = Selected().Select(r => r.Edge.Stored as GraphIndex.StoredEdge).Where(s => s != null).ToList();
            if (stored.Count == 0) return;
            OwnershipUiEvent.Run(app =>
            {
                try
                {
                    var doc = app.ActiveUIDocument?.Document;
                    if (doc == null || doc.IsReadOnly || _doc == null || !doc.Equals(_doc)) return;
                    var editor = new EdgeEditor(doc, GraphIndex.For(doc));
                    foreach (var s in stored) editor.Disconnect(s);
                    int n = editor.Apply();
                    Report(editor, n == 0 ? null : $"{stored.Count - editor.Refused.Count} relationship(s) removed.");
                    Collect(app);
                }
                catch (Exception ex) { Log.Warn($"[Graph] remove: {ex.Message}"); SetEditStatus("Couldn't remove: " + ex.Message, true); }
            });
        }

        private void Repoint()
        {
            var stored = Selected().Select(r => r.Edge.Stored as GraphIndex.StoredEdge).Where(s => s != null).ToList();
            if (stored.Count == 0 || stored.Select(s => s.Type.Key).Distinct().Count() != 1) return;
            var type = stored[0].Type;
            OwnershipUiEvent.Run(app =>
            {
                try
                {
                    var uidoc = app.ActiveUIDocument;
                    var doc = uidoc?.Document;
                    if (doc == null || doc.IsReadOnly || _doc == null || !doc.Equals(_doc)) return;
                    var exclude = new HashSet<long>(stored.Select(s => s.FromId));
                    ARDB.Reference r;
                    try
                    {
                        r = uidoc.Selection.PickObject(Autodesk.Revit.UI.Selection.ObjectType.Element, new EndFilter(type, exclude),
                            $"Pick the new element for {stored.Count} '{type.Label}' relationship(s) (Esc to cancel)");
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException) { SetEditStatus("Re-point cancelled.", false); return; }
                    var to = doc.GetElement(r);
                    var editor = new EdgeEditor(doc, GraphIndex.For(doc));
                    foreach (var s in stored)
                    {
                        var from = doc.GetElement(RevitExtensions.CreateId(s.FromId));
                        if (from == null) continue;
                        // Single-target types replace by themselves; others drop the old target first.
                        if (!EdgeFold.SingleFrom(type.Cardinality) || s.Misplaced) editor.Disconnect(s);
                        editor.Connect(type, from, to);
                    }
                    int n = editor.Apply();
                    Report(editor, n == 0 ? null : $"{stored.Count} relationship(s) now point at '{GraphCollector.Describe(to)}'.");
                    Collect(app);
                }
                catch (Exception ex) { Log.Warn($"[Graph] re-point: {ex.Message}"); SetEditStatus("Couldn't re-point: " + ex.Message, true); }
            });
        }

        private void MoveMisplaced()
        {
            OwnershipUiEvent.Run(app =>
            {
                try
                {
                    var doc = app.ActiveUIDocument?.Document;
                    if (doc == null || doc.IsReadOnly) return;
                    var index = GraphIndex.For(doc);
                    var editor = new EdgeEditor(doc, index);
                    int queued = 0;
                    foreach (var t in index.All.Where(e => e.Misplaced).Select(e => e.Type).GroupBy(t => t.Key).Select(g => g.First()).ToList())
                        queued += editor.MoveToConfiguredStore(t);
                    int n = editor.Apply("Perseus: Move relationships to their store");
                    Report(editor, n == 0 ? null : $"{queued} relationship(s) moved to the store their type uses.");
                    Collect(app);
                }
                catch (Exception ex) { Log.Warn($"[Graph] move: {ex.Message}"); SetEditStatus("Couldn't move: " + ex.Message, true); }
            });
        }

        private void Report(EdgeEditor editor, string done)
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(done)) parts.Add(done);
            parts.AddRange(editor.Notes.Take(3));
            if (editor.Refused.Count > 0)
                parts.Add((editor.Refused.Count == 1 ? "Not done: " : $"{editor.Refused.Count} not done, e.g.: ") + editor.Refused[0]);
            SetEditStatus(parts.Count == 0 ? "Nothing changed." : string.Join("  ", parts), editor.Refused.Count > 0);
        }

        /// <summary>Pick filter for a relationship's 'to' end: elements passing the type's To filter, not the from elements.</summary>
        private sealed class EndFilter : Autodesk.Revit.UI.Selection.ISelectionFilter
        {
            private readonly GraphEdgeType _type;
            private readonly HashSet<long> _exclude;
            // Elements hovered and refused (distinct), by category, and the first reason: logged after the pick.
            private readonly HashSet<long> _refused = new HashSet<long>();
            private readonly Dictionary<string, int> _refusedCats = new Dictionary<string, int>();
            private int _allowed;
            internal string FirstReason { get; private set; }
            internal int RefusedCount => _refused.Count;
            public EndFilter(GraphEdgeType type, HashSet<long> exclude) { _type = type; _exclude = exclude; }
            public bool AllowElement(ARDB.Element e)
            {
                try
                {
                    if (e == null) return false;
                    long id = e.Id.GetIdValue();
                    string why = _exclude.Contains(id) ? "it is one of the elements being connected" : EdgeEditor.ToProblem(_type, e);
                    if (why == null) { _allowed++; return true; }
                    if (_refused.Add(id))
                    {
                        string cat = e.Category?.Name ?? "(no category)";
                        _refusedCats.TryGetValue(cat, out int n);
                        _refusedCats[cat] = n + 1;
                        if (FirstReason == null) FirstReason = why;
                    }
                    return false;
                }
                catch (Exception ex) { if (FirstReason == null) FirstReason = ex.Message; return false; }
            }
            internal string Summary() =>
                $"{_allowed} hover(s) accepted, {_refused.Count} element(s) refused" +
                (_refusedCats.Count == 0 ? "" : $" ({string.Join(", ", _refusedCats.OrderByDescending(k => k.Value).Take(6).Select(k => $"{k.Key} {k.Value}"))})") +
                (FirstReason == null ? "" : $"; first reason: {FirstReason}");
            public bool AllowReference(ARDB.Reference reference, ARDB.XYZ position) => false;
        }

        // ── sets (graph/RelationshipSetStore; drawn by graph/RelationshipSetEngine) ─────────

        private void OnSetsReloaded() => Dispatcher.BeginInvoke(new Action(() => { if (Instance == this) FillSets(); }));

        // Enabled switches / edits: only the note and ticks change, the list is kept (no reload while clicking).
        private void OnSetsChanged() => Dispatcher.BeginInvoke(new Action(() => { if (Instance == this) UpdateSetNote(); }));

        private void FillSets()
        {
            _fillingSets = true;
            try
            {
                _setList.Items.Clear();
                ListBoxItem pick = null;
                void Header(string text)
                {
                    _setList.Items.Add(new ListBoxItem
                    {
                        Content = new TextBlock { Text = text, Foreground = Muted, FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, _setList.Items.Count == 0 ? 0 : 6, 0, 0) },
                        Focusable = false, IsHitTestVisible = false,
                    });
                }
                void Row(RelationshipSet set)
                {
                    var check = new CheckBox { IsChecked = set.Enabled, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0),
                                               ToolTip = "Draw this set in " + set.ViewsSummary + " (also with this panel closed)" };
                    var s0 = set;
                    check.Click += (s, e) => { s0.Enabled = check.IsChecked == true; RelationshipSetStore.NotifyChanged(); };
                    var text = new StackPanel();
                    text.Children.Add(new TextBlock { Text = set.Name, TextTrimming = TextTrimming.CharacterEllipsis });
                    text.Children.Add(new TextBlock
                    {
                        Text = (set.AllViews ? "every view" : set.ViewsSummary) + (set.IsPublished ? $" · {set.Published.PublishedBy}" : ""),
                        Foreground = Muted, FontSize = 10.5, TextTrimming = TextTrimming.CharacterEllipsis,
                    });
                    var row = new DockPanel();
                    row.Children.Add(Docked(check, Dock.Left));
                    row.Children.Add(text);
                    var item = new ListBoxItem { Content = row, Tag = set, ToolTip = string.IsNullOrWhiteSpace(set.Description) ? null : set.Description };
                    _setList.Items.Add(item);
                    if (_set != null && set.Key == _set.Key) pick = item;
                }
                Header("MY SETS");
                if (RelationshipSetStore.Sets.Count == 0)
                    _setList.Items.Add(new ListBoxItem { Content = new TextBlock { Text = "None yet: set the filters, then New.", Foreground = Muted, FontSize = 11, TextWrapping = TextWrapping.Wrap }, Focusable = false, IsHitTestVisible = false });
                foreach (var s in RelationshipSetStore.Sets.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)) Row(s);
                foreach (var scope in new[] { ("source", "PUBLISHED · THIS MODEL"), ("project", "PUBLISHED · PROJECT"), ("server", "PUBLISHED · SERVER-WIDE") })
                {
                    var list = RelationshipSetStore.Published.Where(x => x.Published.Scope == scope.Item1).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
                    if (list.Count == 0) continue;
                    Header(scope.Item2);
                    foreach (var s in list) Row(s);
                }
                _setList.SelectedItem = pick;
                if (pick == null && _set != null && !RelationshipSetStore.AllSets.Any(x => x.Key == _set.Key)) { _set = null; _setModified = false; }
            }
            finally { _fillingSets = false; }
            UpdateSetNote();
        }

        private void UpdateSetNote()
        {
            var parts = new List<string>();
            if (_set != null)
                parts.Add($"Loaded: {_set.Name}" + (_setModified ? " (changed: Save to keep)" : "") +
                          (_set.IsPublished ? $"\nPublished ({_set.Published.ScopeName}{(string.IsNullOrEmpty(_set.Published.Where) ? "" : ": " + _set.Published.Where)}) by {_set.Published.PublishedBy}: read only, use More ▾ > Edit a copy." : ""));
            if (!string.IsNullOrEmpty(RelationshipSetEngine.LastSummary)) parts.Add("Drawn here: " + RelationshipSetEngine.LastSummary + ".");
            if (!string.IsNullOrEmpty(RelationshipSetStore.ServerNote)) parts.Add(RelationshipSetStore.ServerNote);
            _setNote.Text = string.Join("\n", parts);
            _saveSet.IsEnabled = !_setBusy && (_set == null || !_set.IsPublished);
            _saveSet.Content = _set == null || _set.IsPublished ? "Save…" : "Save";
            _setMore.IsEnabled = !_setBusy;
        }

        private void MarkSetModified()
        {
            if (_set == null || _setModified) return;
            _setModified = true;
            UpdateSetNote();
        }

        // A set picked in the list: its filters and hidden types go into the panel (Active view scope, like its drawing).
        private void OnSetPicked()
        {
            var set = (_setList.SelectedItem as ListBoxItem)?.Tag as RelationshipSet;
            if (set == null || (_set != null && set.Key == _set.Key)) return;
            if (_set != null && _setModified && !_set.IsPublished)
            {
                var r = MessageBox.Show(this, $"Save the changes to \"{_set.Name}\" first?", "Perseus — Graph", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (r == MessageBoxResult.Cancel) { FillSets(); return; }
                if (r == MessageBoxResult.Yes) WriteIntoSet(_set);
            }
            LoadSet(set);
        }

        private void LoadSet(RelationshipSet set)
        {
            _set = set;
            _setModified = false;
            ShowFilter = set.ShowFilter?.Clone() ?? RuleFilterNode.NewGroup();
            FromFilter = set.FromFilter?.Clone() ?? RuleFilterNode.NewGroup();
            ToFilter = set.ToFilter?.Clone() ?? RuleFilterNode.NewGroup();
            Hidden.Clear();
            foreach (var k in set.HiddenTypes ?? new List<string>()) Hidden.Add(k);
            UpdateFilterSummaries();
            if (!_viewScope) _scopeBox.SelectedIndex = 1;      // sets are about the view; this also re-collects
            else OwnershipUiEvent.Run(Collect);
            UpdateSetNote();
        }

        private void WriteIntoSet(RelationshipSet set)
        {
            set.ShowFilter = ShowFilter.Clone();
            set.FromFilter = FromFilter.Clone();
            set.ToFilter = ToFilter.Clone();
            set.HiddenTypes = Hidden.OrderBy(k => k).ToList();
            RelationshipSetStore.NotifyChanged();
            if (set == _set) _setModified = false;
        }

        private void SaveSet()
        {
            if (_set == null || _set.IsPublished) { SaveSetAs(); return; }
            WriteIntoSet(_set);
            FillSets();
        }

        private string AskName(string title, string initial) =>
            TextPrompt.Ask(new System.Windows.Interop.WindowInteropHelper(this).Handle, title, "Name of the set:", initial)?.Trim();

        private void SaveSetAs()
        {
            string name = AskName("New relationship set", _set != null ? _set.Name + " (copy)" : "Relationship set");
            if (string.IsNullOrEmpty(name)) return;
            var set = new RelationshipSet { Name = name, Enabled = true };
            RelationshipSetStore.Sets.Add(set);
            _set = set;
            WriteIntoSet(set);
            FillSets();
            SetEditStatus($"\"{name}\" saved and drawn in every view; use More ▾ > Views… to choose views.", false);
        }

        private void ShowSetMenu()
        {
            var menu = new ContextMenu { PlacementTarget = _setMore, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            MenuItem Item(string text, Action act, bool enabled = true, string tip = null)
            {
                var m = new MenuItem { Header = text, IsEnabled = enabled, ToolTip = tip };
                m.Click += (s, e) => act();
                menu.Items.Add(m);
                return m;
            }
            bool own = _set != null && !_set.IsPublished;
            bool pub = _set != null && _set.IsPublished;
            Item("Save as new…", SaveSetAs);
            Item("Rename…", RenameSet, own);
            Item("Views…", EditSetViews, own, "Which views the set is drawn in");
            Item("Delete", DeleteSet, own);
            menu.Items.Add(new Separator());
            Item(RelationshipSetStore.PublishedCopiesOf(_set).Count > 0 ? "Update published…" : "Publish…", PublishSet, own,
                 "Share it with everyone opening this model, its project or every model on the server");
            Item("Edit a copy", CopySet, pub, "A private copy you can change; publishing it again replaces the published one");
            Item("Unpublish", UnpublishSet, pub);
            menu.Items.Add(new Separator());
            Item("Reload from the server", RelationshipSetStore.Refresh);
            menu.IsOpen = true;
        }

        private void RenameSet()
        {
            if (_set == null || _set.IsPublished) return;
            string name = AskName("Rename relationship set", _set.Name);
            if (string.IsNullOrEmpty(name) || name == _set.Name) return;
            _set.Name = name;
            RelationshipSetStore.NotifyChanged();
            FillSets();
        }

        private void DeleteSet()
        {
            if (_set == null || _set.IsPublished) return;
            if (MessageBox.Show(this, $"Delete \"{_set.Name}\"?" + (RelationshipSetStore.PublishedCopiesOf(_set).Count > 0 ? "\n\nIts published copies stay until unpublished." : ""),
                                "Perseus — Graph", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            RelationshipSetStore.Remove(_set);
            _set = null;
            _setModified = false;
            FillSets();
        }

        private void CopySet()
        {
            if (_set == null || !_set.IsPublished) return;
            var copy = RelationshipSetStore.CopyToPrivate(_set);
            _set = copy;
            _setModified = false;
            FillSets();
        }

        // Views come from the model (API context), then the dialog opens outside it.
        private void EditSetViews()
        {
            var set = _set;
            if (set == null || set.IsPublished) return;
            OwnershipUiEvent.Run(app =>
            {
                List<markers.MarkerEngine.ViewItem> views;
                markers.MarkerEngine.ViewItem active = null;
                try
                {
                    var doc = app.ActiveUIDocument?.Document;
                    views = markers.MarkerEngine.ModelViews(doc);
                    var av = app.ActiveUIDocument?.ActiveView;
                    if (av != null)
                        active = views.FirstOrDefault(v => v.UniqueId == av.UniqueId)
                                 ?? new markers.MarkerEngine.ViewItem { UniqueId = av.UniqueId, Name = av.Name, Kind = av.ViewType.ToString() };
                }
                catch (Exception ex) { Log.Info($"[Graph] views: {ex.Message}"); views = new List<markers.MarkerEngine.ViewItem>(); }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (Instance != this) return;
                    if (!SetViewsDialog.Edit(this, set.Name, views, active, set, out var picked, out string regex)) return;
                    set.Views = picked;
                    set.ViewRegex = regex;
                    RelationshipSetStore.NotifyChanged();
                    FillSets();
                }));
            });
        }

        private void PublishSet()
        {
            if (_set == null || _set.IsPublished || _setBusy) return;
            if (_setModified) WriteIntoSet(_set);
            string source = RelationshipSetStore.ActiveSource;
            var copies = RelationshipSetStore.PublishedCopiesOf(_set);
            string scope = MarkerPublishDialog.Ask(this, _set.Name, source.Length > 0, copies.Select(c => c.Published.Scope).ToList(), "relationship set");
            if (scope == null) return;
            var set = _set;
            RunSetServerAction($"Publishing \"{set.Name}\"…", status => RelationshipSetStore.Publish(set, scope, source, status), $"Published \"{set.Name}\".");
        }

        private void UnpublishSet()
        {
            if (_set == null || !_set.IsPublished || _setBusy) return;
            if (MessageBox.Show(this, $"Unpublish \"{_set.Name}\"? Other users will no longer see it.", "Perseus — Graph",
                                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            var set = _set;
            string source = RelationshipSetStore.ActiveSource;
            RunSetServerAction($"Unpublishing \"{set.Name}\"…", status => RelationshipSetStore.Unpublish(set, source, status), $"Unpublished \"{set.Name}\".");
        }

        // Publish / unpublish on the thread pool (it may wait for browser authorisation); progress in the edit status line.
        private void RunSetServerAction(string starting, Func<Action<string, bool>, string> action, string done)
        {
            _setBusy = true;
            UpdateSetNote();
            SetEditStatus(starting, false);
            Action<string, bool> status = (text, isError) => Dispatcher.BeginInvoke(new Action(() => SetEditStatus(text, isError)));
            System.Threading.Tasks.Task.Run(() =>
            {
                string error;
                try { error = action(status); }
                catch (Exception ex) { error = ex.Message; }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _setBusy = false;
                    UpdateSetNote();
                    SetEditStatus(error ?? done, error != null);
                    if (error != null) MessageBox.Show(this, error, "Perseus — Graph", MessageBoxButton.OK, MessageBoxImage.Warning);
                }));
            });
        }

        private static T Docked<T>(T e, Dock d) where T : UIElement
        {
            DockPanel.SetDock(e, d);
            return e;
        }

        private void TogglePin()
        {
            if (_pin.IsChecked == true)
                _pinned = _result?.Seeds.ToList() ?? new List<long>();
            else
            {
                _pinned = null;
                OwnershipUiEvent.Run(Collect);
            }
            if (_result != null && _doc != null && _doc.IsValidObject)
                OwnershipUiEvent.Run(a => { if (Instance == this && _doc != null) _header.Text = HeaderText(_doc, _result.Seeds.Select(RevitExtensions.CreateId).ToList()); });
        }

        // ── small WPF helpers ────────────────────────────────────────────────

        private static DataGridTemplateColumn RelationshipColumn()
        {
            var panel = new FrameworkElementFactory(typeof(StackPanel));
            panel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
            var chip = new FrameworkElementFactory(typeof(Border));
            chip.SetValue(WidthProperty, 14.0);
            chip.SetValue(HeightProperty, 4.0);
            chip.SetValue(Border.CornerRadiusProperty, new CornerRadius(2));
            chip.SetValue(MarginProperty, new Thickness(2, 0, 6, 0));
            chip.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            chip.SetBinding(Border.BackgroundProperty, new Binding("Chip"));
            panel.AppendChild(chip);
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new Binding("Relationship"));
            text.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            panel.AppendChild(text);
            return new DataGridTemplateColumn
            {
                Header = "Relationship", Width = new DataGridLength(140), SortMemberPath = "Relationship",
                CellTemplate = new DataTemplate { VisualTree = panel },
            };
        }

        private static GroupStyle GroupHeader()
        {
            var panel = new FrameworkElementFactory(typeof(StackPanel));
            panel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
            panel.SetValue(MarginProperty, new Thickness(2, 8, 0, 2));
            var name = new FrameworkElementFactory(typeof(TextBlock));
            name.SetBinding(TextBlock.TextProperty, new Binding("Name"));
            name.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            panel.AppendChild(name);
            var count = new FrameworkElementFactory(typeof(TextBlock));
            count.SetBinding(TextBlock.TextProperty, new Binding("ItemCount") { StringFormat = "  {0}" });
            count.SetValue(TextBlock.ForegroundProperty, Muted);
            panel.AppendChild(count);
            return new GroupStyle { HeaderTemplate = new DataTemplate { VisualTree = panel } };
        }

        private static readonly Dictionary<string, Brush> Chips = new Dictionary<string, Brush>();

        private static Brush ChipBrush(string hex)
        {
            hex = hex ?? "#808080";
            if (Chips.TryGetValue(hex, out var b)) return b;
            GraphScene.Rgb(hex, out byte r, out byte g, out byte bl);
            return Chips[hex] = Frozen(Color.FromRgb(r, g, bl));
        }

        private static Button MakeButton(string text, string tip, RoutedEventHandler click)
        {
            var b = new Button { Content = text, ToolTip = tip, Padding = new Thickness(10, 3, 10, 3), MinWidth = 60 };
            b.Click += click;
            return b;
        }

        /// <summary>A button with a Segoe MDL2 Assets glyph before the text.</summary>
        private static Button IconButton(string glyph, string text, string tip, RoutedEventHandler click)
        {
            var b = MakeButton(text, tip, click);
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            panel.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            b.Content = panel;
            return b;
        }

        private static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }
}
