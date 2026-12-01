using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ProjectPerseus.graph;
using ProjectPerseus.models;
using ProjectPerseus.util;

namespace ProjectPerseus.ui
{
    /// <summary>
    /// Modal editor of a compound element filter (models/RuleFilterNode, evaluated by util/RuleFilter): nested groups
    /// matching all / any / none of their rules, rules on Category, Family, Type, Name, Level, Workset, Id or any
    /// parameter with text / list / regex / empty / numeric operators. Values are suggested from a snapshot of the
    /// elements the filter applies to (graph/ElementFacts.Snapshot), which also gives the live "matches N of M" count.
    /// No Revit API calls: everything it needs is in the snapshot. Used by ui/GraphWindow (Show edges of / From / To).
    /// </summary>
    internal class RuleFilterDialog : Window
    {
        private static readonly Brush Ink = Frozen(Color.FromRgb(0x2F, 0x3D, 0x57));
        private static readonly Brush Muted = Frozen(Color.FromRgb(0x6B, 0x72, 0x80));
        private static readonly Brush ErrorBrush = Frozen(Color.FromRgb(0xC0, 0x26, 0x26));
        private static readonly Brush LineBrush = Frozen(Color.FromRgb(0xE2, 0xE6, 0xEE));
        private static readonly Brush GroupFill = Frozen(Color.FromRgb(0xF7, 0xF9, 0xFC));
        private static readonly Brush Accent = Frozen(Color.FromRgb(0x00, 0xA0, 0xE0));

        private static readonly (string key, string label)[] Modes =
        {
            (RuleFilterNode.All, "all of these"), (RuleFilterNode.Any, "any of these"), (RuleFilterNode.None, "none of these"),
        };

        private readonly RuleFilterNode _root;
        private readonly ElementFacts.Snapshot _snap;
        private readonly StackPanel _tree = new StackPanel();
        private readonly TextBlock _summary, _problems, _count;
        private readonly DispatcherTimer _countTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };

        /// <summary>The edited filter after OK.</summary>
        internal RuleFilterNode Result { get; private set; }

        /// <summary>Opens the editor; returns the new filter, or null when cancelled.</summary>
        internal static RuleFilterNode Edit(Window owner, string title, string subject, RuleFilterNode current, ElementFacts.Snapshot snap)
        {
            var d = new RuleFilterDialog(title, subject, current, snap) { Owner = owner };
            return d.ShowDialog() == true ? d.Result : null;
        }

        private RuleFilterDialog(string title, string subject, RuleFilterNode current, ElementFacts.Snapshot snap)
        {
            _root = current?.Clone() ?? RuleFilterNode.NewGroup();
            if (!_root.IsGroup) { var g = RuleFilterNode.NewGroup(); g.Children.Add(_root); _root = g; }
            _snap = snap ?? new ElementFacts.Snapshot();
            Title = "Perseus — " + title;
            Width = 900;
            Height = 560;
            MinWidth = 700;
            MinHeight = 360;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 12;
            Foreground = Ink;
            Background = Brushes.White;

            var root = new DockPanel { Margin = new Thickness(12) };
            var intro = new TextBlock { Text = subject, TextWrapping = TextWrapping.Wrap, Foreground = Muted, Margin = new Thickness(0, 0, 0, 8) };
            DockPanel.SetDock(intro, Dock.Top);
            root.Children.Add(intro);

            var bottom = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            var ok = Button("OK", "Use this filter", (s, e) => { Result = _root; DialogResult = true; });
            ok.IsDefault = true;
            ok.FontWeight = FontWeights.SemiBold;
            var cancel = Button("Cancel", "Keep the filter as it was", (s, e) => { DialogResult = false; });
            cancel.IsCancel = true;
            var clear = Button("Clear all", "Remove every rule (everything passes)", (s, e) => { _root.Children.Clear(); _root.Mode = RuleFilterNode.All; Rebuild(); });
            DockPanel.SetDock(ok, Dock.Right);
            DockPanel.SetDock(cancel, Dock.Right);
            DockPanel.SetDock(clear, Dock.Left);
            ok.Margin = new Thickness(6, 0, 0, 0);
            bottom.Children.Add(ok);
            bottom.Children.Add(cancel);
            bottom.Children.Add(clear);
            var info = new StackPanel { Margin = new Thickness(12, 0, 12, 0) };
            _summary = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
            _count = new TextBlock { Foreground = Muted };
            _problems = new TextBlock { Foreground = ErrorBrush, TextWrapping = TextWrapping.Wrap };
            info.Children.Add(_summary);
            info.Children.Add(_count);
            info.Children.Add(_problems);
            bottom.Children.Add(info);
            DockPanel.SetDock(bottom, Dock.Bottom);
            root.Children.Add(bottom);

            root.Children.Add(new ScrollViewer { Content = _tree, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
            Content = root;

            _countTimer.Tick += (s, e) => { _countTimer.Stop(); UpdateInfo(); };
            Rebuild();
        }

        // ── tree ─────────────────────────────────────────────────────────────

        private void Rebuild()
        {
            _tree.Children.Clear();
            _tree.Children.Add(GroupView(_root, null));
            Changed();
        }

        private void Changed()
        {
            _countTimer.Stop();
            _countTimer.Start();
            _summary.Text = RuleFilter.IsEmpty(_root) ? "No rules: everything passes." : RuleFilter.Describe(_root);
        }

        private void UpdateInfo()
        {
            var problems = RuleFilter.Validate(_root);
            _problems.Text = string.Join("  ", problems);
            if (_snap.Rows.Count == 0) { _count.Text = ""; return; }
            int n = _snap.Rows.Count(r => RuleFilter.Matches(_root, _snap.Accessor(r)));
            string of = _snap.Total > _snap.Rows.Count ? $"{_snap.Rows.Count} sampled of {_snap.Total}" : $"{_snap.Rows.Count}";
            _count.Text = $"Matches {n} of {of} element(s).";
        }

        private UIElement GroupView(RuleFilterNode group, RuleFilterNode parent)
        {
            var box = new Border
            {
                BorderBrush = parent == null ? LineBrush : Accent, BorderThickness = parent == null ? new Thickness(1) : new Thickness(3, 1, 1, 1),
                Background = parent == null ? Brushes.White : GroupFill, Padding = new Thickness(8), Margin = new Thickness(0, 4, 0, 4), CornerRadius = new CornerRadius(3),
            };
            var stack = new StackPanel();
            box.Child = stack;

            var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            header.Children.Add(new TextBlock { Text = parent == null ? "Pass elements matching" : "Group: matching", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            var mode = new ComboBox { Width = 120 };
            foreach (var m in Modes) mode.Items.Add(m.label);
            mode.SelectedIndex = Math.Max(0, Array.FindIndex(Modes, m => m.key == group.Mode));
            mode.SelectionChanged += (s, e) => { group.Mode = Modes[Math.Max(0, mode.SelectedIndex)].key; Changed(); };
            header.Children.Add(mode);
            var addRule = Button("+ Rule", "Add a rule to this group", (s, e) => { group.Children.Add(NewRuleFor(group)); Rebuild(); });
            addRule.Margin = new Thickness(10, 0, 0, 0);
            header.Children.Add(addRule);
            var addGroup = Button("+ Group", "Add a sub-group (e.g. 'any of' inside 'all of')", (s, e) =>
            {
                var g = RuleFilterNode.NewGroup(group.Mode == RuleFilterNode.Any ? RuleFilterNode.All : RuleFilterNode.Any);
                g.Children.Add(NewRuleFor(g));
                group.Children.Add(g);
                Rebuild();
            });
            addGroup.Margin = new Thickness(6, 0, 0, 0);
            header.Children.Add(addGroup);
            if (parent != null)
            {
                var remove = Button("Remove group", "Remove this group and its rules", (s, e) => { parent.Children.Remove(group); Rebuild(); });
                remove.Margin = new Thickness(6, 0, 0, 0);
                header.Children.Add(remove);
            }
            stack.Children.Add(header);

            if (group.Children.Count == 0)
                stack.Children.Add(new TextBlock { Text = parent == null ? "No rules yet: everything passes. Add a rule or a group." : "Empty group (ignored).", Foreground = Muted, Margin = new Thickness(4, 2, 0, 2) });
            foreach (var child in group.Children.ToList())
                stack.Children.Add(child.IsGroup ? GroupView(child, group) : RuleView(child, group));
            return box;
        }

        private RuleFilterNode NewRuleFor(RuleFilterNode group)
        {
            // Start where people usually start: a category; "one of" when the group is AND (Doors; Windows).
            return RuleFilterNode.NewRule("Category", "one_of", "");
        }

        private UIElement RuleView(RuleFilterNode rule, RuleFilterNode group)
        {
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            foreach (var w in new[] { 24.0, 110, 170, 150 })
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });

            var on = new CheckBox { IsChecked = rule.Enabled, VerticalAlignment = VerticalAlignment.Center, ToolTip = "Rule on / off" };
            Grid.SetColumn(on, 0);
            row.Children.Add(on);

            var field = new ComboBox { Margin = new Thickness(0, 0, 4, 0) };
            foreach (var f in RuleFilter.Fields) field.Items.Add(f);
            field.SelectedItem = RuleFilter.Fields.Contains(rule.Field) ? rule.Field : "Category";
            Grid.SetColumn(field, 1);
            row.Children.Add(field);

            var param = new ComboBox { IsEditable = true, Margin = new Thickness(0, 0, 4, 0), ToolTip = "Parameter name (the element's, else its type's)", Text = rule.Parameter ?? "" };
            foreach (var n in _snap.ParameterNames) param.Items.Add(n);
            param.Text = rule.Parameter ?? "";
            Grid.SetColumn(param, 2);
            row.Children.Add(param);

            var op = new ComboBox { Margin = new Thickness(0, 0, 4, 0) };
            foreach (var o in RuleFilter.Ops) op.Items.Add(o.label);
            op.SelectedIndex = Math.Max(0, Array.FindIndex(RuleFilter.Ops, o => o.key == rule.Op));
            Grid.SetColumn(op, 3);
            row.Children.Add(op);

            var value = new TextBox { Text = rule.Value ?? "", VerticalContentAlignment = VerticalAlignment.Center };
            Grid.SetColumn(value, 4);
            row.Children.Add(value);

            var pick = new Button { Content = "▾", ToolTip = "Values found in these elements", Margin = new Thickness(2, 0, 0, 0) };
            Grid.SetColumn(pick, 5);
            row.Children.Add(pick);

            var remove = new Button { Content = "✕", ToolTip = "Remove this rule", Margin = new Thickness(4, 0, 0, 0), Foreground = Muted };
            remove.Click += (s, e) => { group.Children.Remove(rule); Rebuild(); };
            Grid.SetColumn(remove, 6);
            row.Children.Add(remove);

            void Sync()
            {
                bool isParam = rule.Field == "Parameter";
                param.Visibility = isParam ? Visibility.Visible : Visibility.Hidden;
                bool takes = RuleFilter.OpTakesValue(rule.Op);
                value.IsEnabled = takes;
                pick.IsEnabled = takes;
                value.ToolTip = rule.Op == "one_of" || rule.Op == "not_one_of" ? "Values separated by ;  (pick from ▾ to add / remove)"
                              : rule.Op == "regex" || rule.Op == "not_regex" ? "Regular expression (case-insensitive)"
                              : rule.Op.Length == 2 ? "A number (the first number in the value is compared)" : "Text (case-insensitive)";
                row.Opacity = rule.Enabled ? 1 : 0.5;
            }
            on.Click += (s, e) => { rule.Enabled = on.IsChecked == true; Sync(); Changed(); };
            field.SelectionChanged += (s, e) => { rule.Field = (string)field.SelectedItem; Sync(); Changed(); };
            param.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler((s, e) => { rule.Parameter = param.Text; Changed(); }));
            param.SelectionChanged += (s, e) => { if (param.SelectedItem is string p) { rule.Parameter = p; Changed(); } };
            op.SelectionChanged += (s, e) => { rule.Op = RuleFilter.Ops[Math.Max(0, op.SelectedIndex)].key; Sync(); Changed(); };
            value.TextChanged += (s, e) => { rule.Value = value.Text; Changed(); };
            pick.Click += (s, e) => ShowValues(pick, rule, value);
            Sync();
            return row;
        }

        // Suggestions from the snapshot: one click sets the value, or toggles it in a "one of" list.
        private void ShowValues(Button anchor, RuleFilterNode rule, TextBox value)
        {
            var values = _snap.Values(rule.Field, rule.Parameter);
            var menu = new ContextMenu { PlacementTarget = anchor, MaxHeight = 420 };
            bool list = rule.Op == "one_of" || rule.Op == "not_one_of";
            var current = new HashSet<string>(RuleFilter.SplitList(value.Text), StringComparer.OrdinalIgnoreCase);
            if (values.Count == 0)
                menu.Items.Add(new MenuItem { Header = rule.Field == "Parameter" && string.IsNullOrWhiteSpace(rule.Parameter) ? "Choose a parameter first" : "No values in these elements", IsEnabled = false });
            foreach (var v in values)
            {
                var item = new MenuItem { Header = v, IsCheckable = list, IsChecked = list && current.Contains(v), StaysOpenOnClick = list };
                item.Click += (s, e) =>
                {
                    if (!list) { value.Text = v; return; }
                    var parts = RuleFilter.SplitList(value.Text);
                    if (item.IsChecked) { if (!parts.Contains(v, StringComparer.OrdinalIgnoreCase)) parts.Add(v); }
                    else parts.RemoveAll(x => string.Equals(x, v, StringComparison.OrdinalIgnoreCase));
                    value.Text = string.Join("; ", parts);
                };
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        }

        private static Button Button(string text, string tip, RoutedEventHandler click)
        {
            var b = new Button { Content = text, ToolTip = tip, Padding = new Thickness(10, 3, 10, 3), MinWidth = 60 };
            b.Click += click;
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
