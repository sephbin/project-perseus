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
using UIApplication = Autodesk.Revit.UI.UIApplication;
using ARDB = Autodesk.Revit.DB;

namespace ProjectPerseus.ui
{
    /// <summary>
    /// Modeless "Graph" panel (GRAPH_PLAN.md stage 1; ribbon panel Graph > Relationships). Shows the relationships
    /// around the Revit selection: Revit's own (graph/DerivedEdgeTypes: in room, to / from room, hosted by, in space,
    /// in group, on level, of type), 1 or 2 hops, grouped Outgoing / Incoming / Second hop, and draws them in the model
    /// as arrows in each relationship's colour (graph/GraphScene). The relationship list doubles as the legend: tick
    /// to show. Rows selected here are drawn bold; double-click zooms to both ends; right-click selects either end
    /// (the panel then follows that selection, so you can walk the graph). Pin keeps the current elements.
    /// WPF runs on Revit's main thread; button handlers run outside an API context, so model work goes through
    /// queue/OwnershipUiEvent. Revit events arrive via graph/GraphController.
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
        private static bool _showInModel = true;
        private static double? _left, _top, _width, _height;

        private ARDB.Document _doc;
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
        private readonly ComboBox _hopBox;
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
            Width = _width ?? 760;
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
            var refresh = IconButton("", "Refresh", "Read the relationships again", (s, e) => OwnershipUiEvent.Run(Collect));
            DockPanel.SetDock(refresh, Dock.Right);
            top.Children.Add(refresh);
            _show = new CheckBox { Content = "Show in model", IsChecked = _showInModel, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0),
                                   ToolTip = "Draw the listed relationships as arrows in the model views (on screen only)" };
            _show.Click += (s, e) => { _showInModel = _show.IsChecked == true; OwnershipUiEvent.Run(Draw); };
            DockPanel.SetDock(_show, Dock.Right);
            top.Children.Add(_show);
            _hopBox = new ComboBox { Width = 80, VerticalAlignment = VerticalAlignment.Center, ToolTip = "1 hop: the selected elements' own relationships. 2 hops: also those of the elements they relate to (not through levels or types)." };
            _hopBox.Items.Add("1 hop");
            _hopBox.Items.Add("2 hops");
            _hopBox.SelectedIndex = _hops == 2 ? 1 : 0;
            _hopBox.SelectionChanged += (s, e) => { _hops = _hopBox.SelectedIndex == 1 ? 2 : 1; OwnershipUiEvent.Run(Collect); };
            DockPanel.SetDock(_hopBox, Dock.Right);
            top.Children.Add(_hopBox);
            _pin = new CheckBox { Content = "Pin", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0),
                                  ToolTip = "Keep showing these elements when the Revit selection changes" };
            _pin.Click += (s, e) => TogglePin();
            DockPanel.SetDock(_pin, Dock.Right);
            top.Children.Add(_pin);
            _header = new TextBlock { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            top.Children.Add(_header);
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);

            // ── bottom: status ──
            _status = new TextBlock { Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
            DockPanel.SetDock(_status, Dock.Bottom);
            root.Children.Add(_status);

            var body = new Grid();
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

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
            var hint = new TextBlock { Text = "Revit's own relationships. Your own kinds of relationship come next.", Foreground = Muted, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
            DockPanel.SetDock(hint, Dock.Bottom);
            left.Children.Add(hint);
            _typeList = new StackPanel();
            left.Children.Add(new ScrollViewer { Content = _typeList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, BorderBrush = LineBrush });
            Grid.SetColumn(left, 0);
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
            _grid.SelectionChanged += (s, e) => { if (!_filling) OwnershipUiEvent.Run(Draw); };
            _grid.MouseDoubleClick += (s, e) => { if (Selected().Count > 0) ZoomToSelected(); };
            _grid.ContextMenu = RowMenu();
            right.Children.Add(_grid);
            Grid.SetColumn(right, 2);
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
            Closed += (s, e) =>
            {
                Instance = null;
                _collectTimer.Stop();
                _left = Left; _top = Top; _width = Width; _height = Height;
                OwnershipUiEvent.Run(a =>
                {
                    GraphScene.Clear();
                    try { a.ActiveUIDocument?.RefreshActiveView(); } catch { /* no view */ }
                });
            };
            FillTypes();
        }

        // ── Revit events (API context, via graph/GraphController) ──────────────

        internal void OnRevitSelection(ARDB.Document doc, ICollection<ARDB.ElementId> ids)
        {
            if (_pinned != null) return;
            Schedule(220);
        }

        internal void OnViewActivated(ARDB.Document doc)
        {
            if (_doc != null && doc != null && doc.Equals(_doc)) return;   // same model: the arrows follow by themselves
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
            var seeds = _pinned != null
                ? _pinned.Select(RevitExtensions.CreateId).ToList()
                : uidoc.Selection.GetElementIds().ToList();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try { _result = GraphCollector.Collect(doc, seeds, _hops); }
            catch (Exception ex)
            {
                Log.Warn($"[Graph] collect failed: {ex.Message}");
                _result = null;
            }
            if (clock.ElapsedMilliseconds > 500) Log.Info($"[Graph] collected {_result?.Edges.Count ?? 0} edge(s) around {seeds.Count} element(s) in {clock.ElapsedMilliseconds} ms");
            _header.Text = HeaderText(doc, seeds);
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
                        if (Hidden.Contains(e.TypeKey)) continue;
                        var type = DerivedEdgeTypes.Get(e.TypeKey);
                        bool fromSeed = _result.Seeds.Contains(e.FromId), toSeed = _result.Seeds.Contains(e.ToId);
                        _rows.Add(new EdgeRow
                        {
                            Edge = e,
                            Group = fromSeed ? "Outgoing" : toSeed ? "Incoming" : "Second hop",
                            GroupOrder = fromSeed ? 0 : toSeed ? 1 : 2,
                            From = e.FromName,
                            To = e.ToName,
                            Relationship = type?.Label ?? e.TypeKey,
                            Chip = ChipBrush(type?.Color),
                            Tip = $"{e.FromCategory} {e.FromId}  →  {type?.Label ?? e.TypeKey}  →  {e.ToCategory} {e.ToId}" +
                                  (type != null && !type.Drawable ? "\n(listed only: not drawn in the model)" : ""),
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
            var counts = (_result?.Edges ?? new List<GraphEdge>()).GroupBy(e => e.TypeKey).ToDictionary(g => g.Key, g => g.Count());
            foreach (var t in DerivedEdgeTypes.All)
            {
                counts.TryGetValue(t.Key, out int n);
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2), ToolTip = t.Description + (t.Drawable ? "" : " Not drawn in the model.") };
                var box = new CheckBox { IsChecked = !Hidden.Contains(t.Key), VerticalAlignment = VerticalAlignment.Center, Tag = t.Key };
                box.Click += (s, e) =>
                {
                    var key = (string)((CheckBox)s).Tag;
                    if (((CheckBox)s).IsChecked == true) Hidden.Remove(key); else Hidden.Add(key);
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
            Hidden.Clear();
            if (!on) foreach (var t in DerivedEdgeTypes.All) Hidden.Add(t.Key);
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

        private void UpdateStatus()
        {
            if (_result == null) { _status.Text = ""; return; }
            int listed = _rows.Count, total = _result.Edges.Count;
            int drawable = _rows.Count(r => DerivedEdgeTypes.Get(r.Edge.TypeKey)?.Drawable == true);
            string text = $"{listed} relationship(s) listed";
            if (total > listed) text += $", {total - listed} hidden";
            if (_showInModel) text += $"; {drawable} drawn in the model";
            text += ". Double-click a row to zoom to both ends; right-click to select an end.";
            _status.Text = text;
            _status.Foreground = Muted;
            if (_result.Truncated)
            {
                _status.Text += $" Not everything is listed: at most {GraphCollector.MaxIncomingPerNode} incoming per element and {GraphCollector.MaxEdges} in all.";
                _status.Foreground = WarnBrush;
            }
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
                    GraphScene.Show(_doc, _result, _result.Edges.Where(e => !Hidden.Contains(e.TypeKey)), DerivedEdgeTypes.Get, emphasised);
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
            menu.Opened += (s, e) => { foreach (var m in menu.Items.OfType<MenuItem>()) m.IsEnabled = Selected().Count > 0; };
            return menu;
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
