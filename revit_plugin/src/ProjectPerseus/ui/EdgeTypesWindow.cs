using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectPerseus.auth;
using ProjectPerseus.graph;
using ProjectPerseus.logging;
using ProjectPerseus.models;
using ProjectPerseus.util;
using ProjectPerseus.web;

namespace ProjectPerseus.ui
{
    /// <summary>
    /// In-Revit editor of the Graph relationship types held by django-perseus (same data as the web pages
    /// /source/&lt;guid&gt;/graph/edge-types/, /project/&lt;id&gt;/graph/edge-types/, /graph/edge-types/; logic in
    /// perseus/graph_edge_types.py). One level at a time: This model / Project / Server-wide (GET / PUT
    /// /api/source/&lt;guid&gt;/graph/edge-types/?layer=...; saves via auth/PairingSession; server-wide needs staff).
    /// Left: this level's types (new / remove) and the inherited ones (override here / turn off here). Right: the selected
    /// type: labels, key (fixed once saved), template names, From / To rule filters (ui/RuleFilterDialog with value
    /// suggestions from a model sample), cardinality, required, colour, line, storage. HTTP on background tasks; no Revit
    /// API calls inside (the model sample is taken by commands/EditEdgeTypesCommand before it opens).
    /// </summary>
    internal class EdgeTypesWindow : Window
    {
        private static readonly Brush Ink = Frozen(0x2F, 0x3D, 0x57);
        private static readonly Brush Muted = Frozen(0x6B, 0x72, 0x80);
        private static readonly Brush ErrorBrush = Frozen(0xB9, 0x1C, 0x1C);
        private static readonly Brush OkBrush = Frozen(0x15, 0x80, 0x3D);
        private static readonly Brush LineBrush = Frozen(0xE2, 0xE6, 0xEE);

        private static readonly Regex KeyRe = new Regex(@"^[a-z][a-z0-9_]{0,39}$");
        private static readonly Regex NameRe = new Regex(@"^[A-Za-z][A-Za-z0-9_]{0,39}$");
        private static readonly HashSet<string> BuiltInKeys = new HashSet<string>(DerivedEdgeTypes.All.Select(t => t.Key));
        private static readonly HashSet<string> Reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "element", "type", "level", "host", "room", "space", "toroom", "fromroom", "group", "project", "value", "row", "forloop", "loop" };
        private static readonly string[] Palette = { "#00A3C4", "#E2007A", "#2EAD4B", "#E08200", "#7C4DFF", "#0B7285", "#C2410C", "#4D7C0F" };
        private static readonly (string key, string label)[] Layers = { ("source", "This model"), ("project", "Project"), ("server", "Server-wide") };
        private static readonly (string key, string label)[] Cardinalities =
            { ("many_to_one", "Many to one (each 'from': one 'to')"), ("one_to_one", "One to one"), ("one_to_many", "One to many"), ("many_to_many", "Many to many") };

        private readonly string _baseUrl, _sourceGuid;
        private readonly ElementFacts.Snapshot _sample;
        private string _layer = "source";
        private List<GraphEdgeType> _own = new List<GraphEdgeType>();
        private List<GraphEdgeType> _inherited = new List<GraphEdgeType>();
        private readonly HashSet<string> _savedKeys = new HashSet<string>();
        private string _inheritedStorage = GraphEdgeType.PluginData;
        private GraphEdgeType _current;
        private bool _dirty, _loading, _busy;

        private readonly ComboBox _layerBox, _storeBox, _cardBox, _lineBox, _typeStoreBox;
        private readonly ListBox _ownList;
        private readonly StackPanel _inheritedPanel;
        private readonly TextBlock _status, _fromSum, _toSum, _storeHint, _keyHint;
        private readonly TextBox _label, _invLabel, _key, _name, _invName, _desc, _color, _param;
        private readonly CheckBox _enabled, _required;
        private readonly Border _swatch;
        private readonly FrameworkElement _form;
        private readonly Button _save, _remove;

        /// <summary>True when a level was saved (the caller reloads graph/EdgeTypesCache).</summary>
        internal bool Saved { get; private set; }

        internal EdgeTypesWindow(string baseUrl, string sourceGuid, string modelTitle, ElementFacts.Snapshot sample)
        {
            _baseUrl = baseUrl.TrimEnd('/');
            _sourceGuid = sourceGuid;
            _sample = sample ?? new ElementFacts.Snapshot();
            Title = "Perseus — Relationship Types — " + modelTitle;
            Width = 1000;
            Height = 700;
            MinWidth = 820;
            MinHeight = 520;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 12;
            Foreground = Ink;
            Background = Brushes.White;

            var root = new DockPanel { Margin = new Thickness(12) };

            // ── top: level + default storage ──
            var top = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
            top.Children.Add(new TextBlock { Text = "Level", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            _layerBox = new ComboBox { Width = 130, ToolTip = "This model's own types, its project's (every model in the project) or the server-wide office standard (staff only)" };
            foreach (var l in Layers) _layerBox.Items.Add(l.label);
            _layerBox.SelectedIndex = 0;
            _layerBox.SelectionChanged += (s, e) => ChangeLayer();
            top.Children.Add(_layerBox);
            top.Children.Add(new TextBlock { Text = "Default storage at this level", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24, 0, 8, 0) });
            _storeBox = new ComboBox { Width = 290 };
            _storeBox.SelectionChanged += (s, e) => { if (!_loading) { _dirty = true; StoreHint(); FillTypeStore(); } };
            top.Children.Add(_storeBox);
            _storeHint = new TextBlock { Foreground = Muted, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), Width = 940 };
            top.Children.Add(_storeHint);
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);

            // ── bottom: status + save ──
            var bottom = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            var close = MakeButton("Close", "Close the editor", (s, e) => Close());
            _save = MakeButton("Save", "Save this level on the server (asks you to authorise in the browser the first time)", (s, e) => Save());
            _save.FontWeight = FontWeights.SemiBold;
            DockPanel.SetDock(close, Dock.Right);
            DockPanel.SetDock(_save, Dock.Right);
            close.Margin = new Thickness(6, 0, 0, 0);
            bottom.Children.Add(close);
            bottom.Children.Add(_save);
            _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center };
            bottom.Children.Add(_status);
            DockPanel.SetDock(bottom, Dock.Bottom);
            root.Children.Add(bottom);

            var body = new Grid();
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(280) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // ── left: own + inherited ──
            var left = new DockPanel();
            left.Children.Add(Docked(new TextBlock { Text = "Relationship types at this level", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) }, Dock.Top));
            var listButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            listButtons.Children.Add(MakeButton("+ New", "Add a relationship type at this level", (s, e) => AddNew()));
            _remove = MakeButton("Remove", "Remove the selected type from this level", (s, e) => RemoveCurrent());
            _remove.Margin = new Thickness(6, 0, 0, 0);
            listButtons.Children.Add(_remove);
            var inheritedBox = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
            inheritedBox.Children.Add(new TextBlock { Text = "Inherited", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
            _inheritedPanel = new StackPanel();
            inheritedBox.Children.Add(new ScrollViewer { Content = _inheritedPanel, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            left.Children.Add(Docked(inheritedBox, Dock.Bottom));
            left.Children.Add(Docked(listButtons, Dock.Bottom));
            _ownList = new ListBox { BorderBrush = LineBrush };
            _ownList.SelectionChanged += (s, e) => { if (!_loading) ShowCurrent(_ownList.SelectedItem as ListBoxItem); };
            left.Children.Add(_ownList);
            Grid.SetColumn(left, 0);
            body.Children.Add(left);

            // ── right: the selected type ──
            var form = new StackPanel();
            _enabled = new CheckBox { Content = "Enabled", Margin = new Thickness(0, 0, 0, 8), ToolTip = "Off = this type is switched off at this level (and below)" };
            _enabled.Click += (s, e) => Edited(t => t.Enabled = _enabled.IsChecked == true);
            form.Children.Add(_enabled);
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            int row = 0;
            void Pair(UIElement a, UIElement b)
            {
                g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetRow(a, row); Grid.SetColumn(a, 0); g.Children.Add(a);
                if (b != null) { Grid.SetRow(b, row); Grid.SetColumn(b, 2); g.Children.Add(b); }
                row++;
            }
            _label = Box(t => t.Label = _label.Text);
            _invLabel = Box(t => t.InverseLabel = _invLabel.Text);
            Pair(Field("Label (from the 'from' end)", _label, "e.g. Serves room"), Field("Inverse label (from the 'to' end)", _invLabel, "e.g. Served by"));
            _name = Box(t =>
            {
                t.Name = _name.Text.Trim();
                if (!_savedKeys.Contains(t.Key) && (string.IsNullOrEmpty(t.Key) || _autoKey)) { t.Key = Slug(t.Name); _autoKey = true; SetText(_key, t.Key); }
            });
            _invName = Box(t => t.InverseName = _invName.Text.Trim());
            Pair(Field("Template name", _name, "Auto Parameters templates: {{ ServesRoom.Number }}"), Field("Inverse template name (optional)", _invName, "On the 'to' element: {% for s in ServedBy %}"));
            _key = Box(t => { t.Key = _key.Text.Trim().ToLowerInvariant(); _autoKey = false; });
            _keyHint = new TextBlock { Foreground = Muted, FontSize = 11, TextWrapping = TextWrapping.Wrap };
            var keyPanel = new StackPanel();
            keyPanel.Children.Add(new TextBlock { Text = "Key", Foreground = Muted, FontSize = 11 });
            keyPanel.Children.Add(_key);
            keyPanel.Children.Add(_keyHint);
            keyPanel.Margin = new Thickness(0, 0, 0, 8);
            _desc = Box(t => t.Description = _desc.Text);
            Pair(keyPanel, Field("Description", _desc, "Shown as the tooltip in the Relationship Viewer"));
            form.Children.Add(g);

            form.Children.Add(Section("Which elements it connects"));
            _fromSum = FilterRow(form, "From", "The element that holds the relationship", true);
            _toSum = FilterRow(form, "To", "The element it points at", false);
            var cardRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            cardRow.Children.Add(new TextBlock { Text = "Cardinality", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            _cardBox = new ComboBox { Width = 250 };
            foreach (var c in Cardinalities) _cardBox.Items.Add(c.label);
            _cardBox.SelectionChanged += (s, e) => Edited(t => t.Cardinality = Cardinalities[Math.Max(0, _cardBox.SelectedIndex)].key);
            cardRow.Children.Add(_cardBox);
            _required = new CheckBox { Content = "Every 'from' element should have one", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0), ToolTip = "Audit lists the 'from' elements missing it" };
            _required.Click += (s, e) => Edited(t => t.Required = _required.IsChecked == true);
            cardRow.Children.Add(_required);
            form.Children.Add(cardRow);

            form.Children.Add(Section("Display and storage"));
            var colorRow = new WrapPanel();
            colorRow.Children.Add(new TextBlock { Text = "Colour", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            _swatch = new Border { Width = 26, Height = 18, CornerRadius = new CornerRadius(3), BorderBrush = LineBrush, BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 6, 0) };
            colorRow.Children.Add(_swatch);
            _color = Box(t => { t.Color = _color.Text.Trim(); UpdateSwatch(); });
            _color.Width = 80;
            colorRow.Children.Add(_color);
            foreach (var hex in Palette)
            {
                var b = new Button { Width = 18, Height = 18, Margin = new Thickness(4, 0, 0, 0), Background = Brush(hex), BorderBrush = LineBrush, ToolTip = hex, Tag = hex };
                b.Click += (s, e) => SetText(_color, (string)((Button)s).Tag, fire: true);
                colorRow.Children.Add(b);
            }
            colorRow.Children.Add(new TextBlock { Text = "Line", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 8, 0) });
            _lineBox = new ComboBox { Width = 90 };
            foreach (var l in new[] { "solid", "dashed", "dotted" }) _lineBox.Items.Add(l);
            _lineBox.SelectionChanged += (s, e) => Edited(t => t.Line = (string)_lineBox.SelectedItem);
            colorRow.Children.Add(_lineBox);
            form.Children.Add(colorRow);
            var storeRow = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            storeRow.Children.Add(new TextBlock { Text = "Storage", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            _typeStoreBox = new ComboBox { Width = 220 };
            _typeStoreBox.SelectionChanged += (s, e) =>
            {
                if (_loading || _typeStoreBox.SelectedIndex < 0) return;
                Edited(t => t.StorageMode = _typeStoreBox.SelectedIndex == 0 ? null : _typeStoreBox.SelectedIndex == 1 ? GraphEdgeType.PluginData : GraphEdgeType.Parameter);
                UpdateParamBox();
            };
            storeRow.Children.Add(_typeStoreBox);
            storeRow.Children.Add(new TextBlock { Text = "Parameter name", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 8, 0) });
            _param = Box(t => t.ParameterBase = _param.Text.Trim());
            _param.Width = 200;
            _param.ToolTip = "Locked parameter on the 'from' elements (the naming convention's prefix is added). Blank = the template name.";
            storeRow.Children.Add(_param);
            form.Children.Add(storeRow);

            _form = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 8, 0) };
            Grid.SetColumn(_form, 2);
            body.Children.Add(_form);
            root.Children.Add(body);
            Content = root;

            Closing += (s, e) => { if (_dirty && !ConfirmDiscard()) e.Cancel = true; };
            Loaded += (s, e) => Load();
            ShowCurrent(null);
        }

        private bool _autoKey;

        // ── load / save ─────────────────────────────────────────────────────

        private string Url() => $"{_baseUrl}/api/source/{_sourceGuid}/graph/edge-types/?layer={_layer}";

        private void ChangeLayer()
        {
            string next = Layers[Math.Max(0, _layerBox.SelectedIndex)].key;
            if (next == _layer) return;
            if (_dirty && !ConfirmDiscard()) { _loading = true; _layerBox.SelectedIndex = Array.FindIndex(Layers, l => l.key == _layer); _loading = false; return; }
            _layer = next;
            Load();
        }

        private void Load()
        {
            SetBusy(true, "Loading…");
            string url = Url();
            Task.Run(() =>
            {
                try
                {
                    string json = WebHelper.Get(url, AuthService.GetAuthTokenSafely(), null, AuthService.GetAuthSchemeSafely());
                    var payload = JObject.Parse(json);
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { Apply(payload); SetBusy(false, LayerNote()); }
                        catch (Exception ex) { Log.Exception(ex); SetBusy(false, $"Could not show the relationship types: {ex.Message}", true); }
                    }));
                }
                catch (Exception ex)
                {
                    string msg = PairingSession.Describe(ex);
                    Log.Warn($"[EdgeTypesWindow] load failed: {msg}");
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        _own = new List<GraphEdgeType>(); _inherited = new List<GraphEdgeType>();
                        FillLists(null);
                        SetBusy(false, msg.Contains("404") || msg.Contains("Not Found")
                            ? "This model isn't registered on the server yet, or the server is too old for relationship types."
                            : $"Could not load: {msg}", true);
                    }));
                }
            });
        }

        private string LayerNote() =>
            _layer == "server" ? "Server-wide: every project and model gets these. Saving needs staff access."
            : _layer == "project" ? "Project: every model in this project gets these, on top of the server-wide ones."
            : "This model only. A type with the same key as an inherited one replaces it here.";

        private void Apply(JObject payload)
        {
            _loading = true;
            try
            {
                _own = payload["edge_types"]?.ToObject<List<GraphEdgeType>>() ?? new List<GraphEdgeType>();
                _inherited = payload["inherited"]?.ToObject<List<GraphEdgeType>>() ?? new List<GraphEdgeType>();
                _inheritedStorage = (string)payload["inherited_storage"] ?? GraphEdgeType.PluginData;
                _savedKeys.Clear();
                foreach (var t in _own) _savedKeys.Add(t.Key);
                string store = (string)payload["default_storage"];
                _storeBox.Items.Clear();
                _storeBox.Items.Add($"Inherit ({StoreName(_inheritedStorage)})");
                _storeBox.Items.Add("Plugin data (no checkouts; not in schedules)");
                _storeBox.Items.Add("Parameter on the 'from' element (schedules; checks it out)");
                _storeBox.SelectedIndex = store == GraphEdgeType.PluginData ? 1 : store == GraphEdgeType.Parameter ? 2 : 0;
                _dirty = false;
            }
            finally { _loading = false; }
            StoreHint();
            FillLists(_own.FirstOrDefault());
        }

        private string LayerStorage() => _storeBox.SelectedIndex == 1 ? GraphEdgeType.PluginData : _storeBox.SelectedIndex == 2 ? GraphEdgeType.Parameter : _inheritedStorage;

        private static string StoreName(string s) => s == GraphEdgeType.Parameter ? "parameter" : "plugin data";

        private void StoreHint()
        {
            _storeHint.Text = LayerStorage() == GraphEdgeType.Parameter
                ? "Relationships are written to a locked parameter on their 'from' element: visible in schedules and Grasshopper, but editing one checks that element out."
                : "Relationships are small plugin-data records in the model: nothing is checked out, but they aren't visible in schedules (the Perseus Grasshopper components read them).";
        }

        private void Save()
        {
            string problem = LocalProblem();
            if (problem != null) { SetStatus(problem, true); return; }
            var body = new JObject
            {
                ["edge_types"] = JArray.FromObject(_own.Select(Clean)),
                ["default_storage"] = _storeBox.SelectedIndex == 1 ? GraphEdgeType.PluginData : _storeBox.SelectedIndex == 2 ? GraphEdgeType.Parameter : null,
            };
            string url = Url();
            SetBusy(true, "Saving…");
            Task.Run(() =>
            {
                try
                {
                    string response = PairingSession.Put(_baseUrl, _sourceGuid, url, body.ToString(Formatting.None), (text, err) =>
                        Dispatcher.BeginInvoke(new Action(() => SetStatus(text, err))));
                    if (response == null) { Dispatcher.BeginInvoke(new Action(() => SetBusy(false, null))); return; }
                    var payload = JObject.Parse(response);
                    EdgeTypesCache.LoadNow(_sourceGuid, _baseUrl);
                    Log.Info($"[EdgeTypesWindow] {_layer} relationship types saved for {_sourceGuid}");
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        Saved = true;
                        Apply(payload);
                        SetBusy(false, null);
                        SetStatus("Saved.", false, ok: true);
                    }));
                }
                catch (Exception ex)
                {
                    string msg = PairingSession.Describe(ex);
                    Log.Warn($"[EdgeTypesWindow] save failed: {msg}");
                    Dispatcher.BeginInvoke(new Action(() => { SetBusy(false, null); SetStatus("Not saved:\n" + msg, true); }));
                }
            });
        }

        // Only what the server stores (served-only fields left out).
        private static GraphEdgeType Clean(GraphEdgeType t)
        {
            var c = t.Clone();
            c.Storage = null; c.ParameterName = null; c.Layer = null;
            return c;
        }

        /// <summary>The checks the server makes that can be told here; null = fine.</summary>
        private string LocalProblem()
        {
            var keys = new HashSet<string>();
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in _own)
            {
                string label = string.IsNullOrWhiteSpace(t.Label) ? (t.Name ?? "?") : t.Label;
                if (!KeyRe.IsMatch(t.Key ?? "")) return $"'{label}': the key must start with a letter and use a-z, 0-9 and _.";
                if (BuiltInKeys.Contains(t.Key)) return $"'{label}': '{t.Key}' is one of Revit's own relationships; choose another key.";
                if (!keys.Add(t.Key)) return $"Two relationship types have the key '{t.Key}'.";
                if (string.IsNullOrWhiteSpace(t.Name)) return $"'{label}' needs a template name.";
                foreach (var n in new[] { t.Name, t.InverseName }.Where(n => !string.IsNullOrWhiteSpace(n)))
                {
                    if (!NameRe.IsMatch(n)) return $"'{label}': '{n}' must start with a letter and use letters, digits and _.";
                    if (Reserved.Contains(n)) return $"'{label}': '{n}' is a built-in template object (Room, Host, Level...).";
                    if (t.Enabled && names.TryGetValue(n, out var other) && other != t.Key) return $"'{n}' is used by two relationship types.";
                    names[n] = t.Key;
                }
                if (!Regex.IsMatch(t.Color ?? "", "^#[0-9A-Fa-f]{6}$")) return $"'{label}': the colour must be #RRGGBB.";
                var problems = RuleFilter.Validate(t.FromFilter).Concat(RuleFilter.Validate(t.ToFilter)).ToList();
                if (problems.Count > 0) return $"'{label}': {problems[0]}";
            }
            return null;
        }

        // ── lists ────────────────────────────────────────────────────────────

        private void FillLists(GraphEdgeType select)
        {
            _loading = true;
            try
            {
                _ownList.Items.Clear();
                ListBoxItem pick = null;
                foreach (var t in _own)
                {
                    var item = new ListBoxItem { Tag = t, Content = ItemContent(t, t.Enabled ? null : "off") };
                    _ownList.Items.Add(item);
                    if (t == select) pick = item;
                }
                _ownList.SelectedItem = pick;
                _inheritedPanel.Children.Clear();
                var ownKeys = new HashSet<string>(_own.Select(t => t.Key));
                if (_inherited.Count == 0)
                    _inheritedPanel.Children.Add(new TextBlock { Text = _layer == "server" ? "Server-wide is the top level." : "Nothing inherited.", Foreground = Muted, FontSize = 11 });
                foreach (var t in _inherited)
                {
                    var rowPanel = new DockPanel { Margin = new Thickness(0, 2, 0, 2), ToolTip = GraphWindow.TypeSummary(t) };
                    var buttons = new StackPanel { Orientation = Orientation.Horizontal };
                    if (ownKeys.Contains(t.Key)) buttons.Children.Add(new TextBlock { Text = "overridden", Foreground = Muted, FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
                    else
                    {
                        var ov = Small("Override", "Copy it to this level to change it here", () => { var c = Clean(t); _own.Add(c); _dirty = true; FillLists(c); });
                        var off = Small("Turn off", "Switch it off at this level", () => { var c = Clean(t); c.Enabled = false; _own.Add(c); _dirty = true; FillLists(c); });
                        buttons.Children.Add(ov);
                        buttons.Children.Add(off);
                    }
                    DockPanel.SetDock(buttons, Dock.Right);
                    rowPanel.Children.Add(buttons);
                    rowPanel.Children.Add(ItemContent(t, (t.Enabled ? "" : "off, ") + t.Layer));
                    _inheritedPanel.Children.Add(rowPanel);
                }
            }
            finally { _loading = false; }
            ShowCurrent(_ownList.SelectedItem as ListBoxItem);
        }

        private UIElement ItemContent(GraphEdgeType t, string tag)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal };
            p.Children.Add(new Border { Width = 16, Height = 4, CornerRadius = new CornerRadius(2), Background = Brush(t.Color), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            p.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(t.Label) ? (string.IsNullOrWhiteSpace(t.Name) ? "New relationship type" : t.Name) : t.Label, VerticalAlignment = VerticalAlignment.Center });
            if (!string.IsNullOrEmpty(tag)) p.Children.Add(new TextBlock { Text = "  " + tag, Foreground = Muted, FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
            return p;
        }

        private void AddNew()
        {
            var used = new HashSet<string>(_own.Concat(_inherited).Select(x => x.Color), StringComparer.OrdinalIgnoreCase);
            var t = new GraphEdgeType { Color = Palette.FirstOrDefault(c => !used.Contains(c)) ?? Palette[_own.Count % Palette.Length], Source = EdgeSource.Authored };
            _own.Add(t);
            _dirty = true;
            _autoKey = true;
            FillLists(t);
            _label.Focus();
        }

        private void RemoveCurrent()
        {
            if (_current == null) return;
            if (_savedKeys.Contains(_current.Key) && MessageBox.Show(this,
                    $"Remove '{_current.Label}' from this level?\n\nRelationships of this type already in models stay there but are no longer shown or used, " +
                    "unless the type is inherited from another level.", "Perseus — Relationship Types", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;
            _own.Remove(_current);
            _dirty = true;
            FillLists(_own.FirstOrDefault());
        }

        // ── form ─────────────────────────────────────────────────────────────

        private void ShowCurrent(ListBoxItem item)
        {
            _current = item?.Tag as GraphEdgeType;
            _form.IsEnabled = _current != null;
            _remove.IsEnabled = _current != null;
            _loading = true;
            try
            {
                var t = _current ?? new GraphEdgeType();
                _enabled.IsChecked = t.Enabled;
                SetText(_label, t.Label); SetText(_invLabel, t.InverseLabel); SetText(_name, t.Name); SetText(_invName, t.InverseName);
                SetText(_key, t.Key); SetText(_desc, t.Description); SetText(_color, t.Color); SetText(_param, t.ParameterBase);
                bool fixedKey = _current != null && _savedKeys.Contains(t.Key);
                _key.IsReadOnly = fixedKey;
                _key.Foreground = fixedKey ? Muted : Ink;
                _keyHint.Text = fixedKey ? "Fixed once saved: stored relationships refer to it." : "Stable id, filled in from the template name. Never rename it later.";
                _autoKey = !fixedKey && (string.IsNullOrEmpty(t.Key) || t.Key == Slug(t.Name));
                _cardBox.SelectedIndex = Math.Max(0, Array.FindIndex(Cardinalities, c => c.key == t.Cardinality));
                _required.IsChecked = t.Required;
                _lineBox.SelectedItem = new[] { "solid", "dashed", "dotted" }.Contains(t.Line) ? t.Line : "solid";
                FillTypeStore();
                UpdateFilterSums();
                UpdateSwatch();
                UpdateParamBox();
            }
            finally { _loading = false; }
        }

        private void FillTypeStore()
        {
            bool was = _loading;
            _loading = true;
            try
            {
                _typeStoreBox.Items.Clear();
                _typeStoreBox.Items.Add($"Level default ({StoreName(LayerStorage())})");
                _typeStoreBox.Items.Add("Plugin data");
                _typeStoreBox.Items.Add("Parameter");
                var mode = _current?.StorageMode;
                _typeStoreBox.SelectedIndex = mode == GraphEdgeType.PluginData ? 1 : mode == GraphEdgeType.Parameter ? 2 : 0;
            }
            finally { _loading = was; }
            UpdateParamBox();
        }

        private void UpdateParamBox()
        {
            string effective = _current?.StorageMode ?? LayerStorage();
            _param.IsEnabled = effective == GraphEdgeType.Parameter;
        }

        private void UpdateSwatch() => _swatch.Background = Brush(_color.Text);

        private void UpdateFilterSums()
        {
            string Sum(RuleFilterNode f) => RuleFilter.IsEmpty(f) ? "Any element" : RuleFilter.Describe(f);
            _fromSum.Text = Sum(_current?.FromFilter);
            _toSum.Text = Sum(_current?.ToFilter);
        }

        private TextBlock FilterRow(StackPanel parent, string label, string tip, bool from)
        {
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 4) };
            row.Children.Add(Docked(new TextBlock { Text = label, Width = 50, VerticalAlignment = VerticalAlignment.Center, ToolTip = tip }, Dock.Left));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(MakeButton("Edit…", "Build the filter: groups of rules matching all / any / none, on category, family, type, name, level, workset or any parameter", (s, e) => EditFilter(from)));
            var clear = MakeButton("Clear", "Any element", (s, e) => Edited(t => { if (from) t.FromFilter = RuleFilterNode.NewGroup(); else t.ToFilter = RuleFilterNode.NewGroup(); UpdateFilterSums(); }));
            clear.Margin = new Thickness(6, 0, 0, 0);
            buttons.Children.Add(clear);
            row.Children.Add(Docked(buttons, Dock.Right));
            var sum = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 8, 0) };
            row.Children.Add(new Border { BorderBrush = LineBrush, BorderThickness = new Thickness(1), Padding = new Thickness(6, 3, 6, 3), Child = sum, Margin = new Thickness(0, 0, 6, 0) });
            parent.Children.Add(row);
            return sum;
        }

        private void EditFilter(bool from)
        {
            if (_current == null) return;
            var edited = RuleFilterDialog.Edit(this, (from ? "From" : "To") + " filter",
                from ? "Which elements can hold this relationship (the 'from' end). Values are suggested from a sample of this model."
                     : "Which elements it can point at (the 'to' end). Values are suggested from a sample of this model.",
                from ? _current.FromFilter : _current.ToFilter, _sample);
            if (edited == null) return;
            Edited(t => { if (from) t.FromFilter = edited; else t.ToFilter = edited; });
            UpdateFilterSums();
        }

        private void Edited(Action<GraphEdgeType> change)
        {
            if (_loading || _current == null) return;
            change(_current);
            _dirty = true;
            // Keep the list label / chip in step.
            if (_ownList.SelectedItem is ListBoxItem item) item.Content = ItemContent(_current, _current.Enabled ? null : "off");
        }

        private TextBox Box(Action<GraphEdgeType> onChange)
        {
            var b = new TextBox { Margin = new Thickness(0, 2, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
            b.TextChanged += (s, e) => Edited(onChange);
            return b;
        }

        private void SetText(TextBox box, string text, bool fire = false)
        {
            bool was = _loading;
            if (!fire) _loading = true;
            try { box.Text = text ?? ""; }
            finally { _loading = was; }
        }

        private static string Slug(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            string s = Regex.Replace(name.Trim(), "([a-z0-9])([A-Z])", "$1_$2").ToLowerInvariant();
            s = Regex.Replace(s, "[^a-z0-9]+", "_").Trim('_');
            if (s.Length > 0 && char.IsDigit(s[0])) s = "r_" + s;
            return s.Length > 40 ? s.Substring(0, 40) : s;
        }

        // ── small helpers ────────────────────────────────────────────────────

        private bool ConfirmDiscard() =>
            MessageBox.Show(this, "Discard the changes not saved at this level?", "Perseus — Relationship Types",
                            MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;

        private void SetBusy(bool busy, string text, bool error = false)
        {
            _busy = busy;
            _save.IsEnabled = !busy;
            _layerBox.IsEnabled = !busy;
            if (text != null) SetStatus(text, error);
        }

        private void SetStatus(string text, bool error, bool ok = false)
        {
            _status.Text = text ?? "";
            _status.Foreground = error ? ErrorBrush : ok ? OkBrush : Muted;
        }

        private static UIElement Field(string label, TextBox box, string hint)
        {
            var p = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            p.Children.Add(new TextBlock { Text = label, Foreground = Muted, FontSize = 11 });
            p.Children.Add(box);
            if (!string.IsNullOrEmpty(hint)) p.Children.Add(new TextBlock { Text = hint, Foreground = Muted, FontSize = 11, TextWrapping = TextWrapping.Wrap });
            return p;
        }

        private static TextBlock Section(string text) =>
            new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 6) };

        private static T Docked<T>(T e, Dock d) where T : UIElement
        {
            DockPanel.SetDock(e, d);
            return e;
        }

        private static Button MakeButton(string text, string tip, RoutedEventHandler click)
        {
            var b = new Button { Content = text, ToolTip = tip, Padding = new Thickness(10, 3, 10, 3), MinWidth = 60 };
            b.Click += click;
            return b;
        }

        private static Button Small(string text, string tip, Action act)
        {
            var b = new Button { Content = text, ToolTip = tip, Padding = new Thickness(6, 1, 6, 1), Margin = new Thickness(4, 0, 0, 0), FontSize = 11 };
            b.Click += (s, e) => act();
            return b;
        }

        private static Brush Brush(string hex)
        {
            GraphScene.Rgb(hex, out byte r, out byte g, out byte b);
            return Frozen(r, g, b);
        }

        private static Brush Frozen(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }
}
