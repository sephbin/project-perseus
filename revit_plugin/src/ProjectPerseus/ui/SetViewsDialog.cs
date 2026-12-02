using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ProjectPerseus.markers;
using ProjectPerseus.models;

namespace ProjectPerseus.ui
{
    /// <summary>
    /// Which views a Relationship Viewer set is drawn in (models/RelationshipSet Views + ViewRegex), like the views part
    /// of ui/MarkerSetsWindow: tick views (search), add the active view, and / or a view name pattern; nothing = every
    /// view. The view list (markers/MarkerEngine.ModelViews) and the active view are read before it opens: no Revit API
    /// inside.
    /// </summary>
    internal class SetViewsDialog : Window
    {
        private static readonly Brush Muted = Frozen(0x6B, 0x72, 0x80);
        private static readonly Brush ErrorBrush = Frozen(0xB9, 0x1C, 0x1C);

        private readonly List<MarkerEngine.ViewItem> _views;
        private readonly List<MarkerSet.ViewRef> _picked;
        private readonly TextBox _search, _regex;
        private readonly ListBox _list;
        private readonly TextBlock _summary;

        internal List<MarkerSet.ViewRef> Views => _picked;
        internal string ViewRegex => _regex.Text.Trim();

        /// <summary>True when OK was pressed (Views / ViewRegex hold the result).</summary>
        internal static bool Edit(Window owner, string setName, List<MarkerEngine.ViewItem> views, MarkerEngine.ViewItem active,
                                  RelationshipSet set, out List<MarkerSet.ViewRef> picked, out string regex)
        {
            var d = new SetViewsDialog(setName, views, active, set) { Owner = owner };
            bool ok = d.ShowDialog() == true;
            picked = d.Views;
            regex = d.ViewRegex;
            return ok;
        }

        private SetViewsDialog(string setName, List<MarkerEngine.ViewItem> views, MarkerEngine.ViewItem active, RelationshipSet set)
        {
            _views = views ?? new List<MarkerEngine.ViewItem>();
            _picked = (set.Views ?? new List<MarkerSet.ViewRef>()).Select(v => new MarkerSet.ViewRef { UniqueId = v.UniqueId, Name = v.Name }).ToList();
            Title = "Perseus — Views of " + setName;
            Width = 520;
            Height = 560;
            MinWidth = 420;
            MinHeight = 400;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 12;
            Background = Brushes.White;

            var root = new DockPanel { Margin = new Thickness(12) };
            root.Children.Add(Docked(new TextBlock
            {
                Text = "Draw this set's relationships in the views ticked here and / or views whose name matches the pattern. Nothing ticked and no pattern = every view.",
                TextWrapping = TextWrapping.Wrap, Foreground = Muted, Margin = new Thickness(0, 0, 0, 8),
            }, Dock.Top));

            var bottom = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            var ok = new Button { Content = "OK", MinWidth = 80, Padding = new Thickness(8, 3, 8, 3), IsDefault = true, Margin = new Thickness(6, 0, 0, 0) };
            ok.Click += (s, e) => DialogResult = true;
            var cancel = new Button { Content = "Cancel", MinWidth = 80, Padding = new Thickness(8, 3, 8, 3), IsCancel = true };
            bottom.Children.Add(Docked(ok, Dock.Right));
            bottom.Children.Add(Docked(cancel, Dock.Right));
            _summary = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            bottom.Children.Add(_summary);
            root.Children.Add(Docked(bottom, Dock.Bottom));

            var regexPanel = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
            regexPanel.Children.Add(new TextBlock { Text = "View name pattern (optional, regular expression, not case-sensitive)", Foreground = Muted, FontSize = 11 });
            _regex = new TextBox { Text = set.ViewRegex ?? "", FontFamily = new FontFamily("Consolas"), Padding = new Thickness(3) };
            _regex.TextChanged += (s, e) => UpdateSummary();
            regexPanel.Children.Add(_regex);
            regexPanel.Children.Add(new TextBlock
            {
                Text = "e.g.  ^WF   (names starting \"WF\")      Wayfinding|Signage   (containing either)      3D   (3D views by name)",
                Foreground = Muted, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0),
            });
            root.Children.Add(Docked(regexPanel, Dock.Bottom));

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            var addActive = new Button { Content = "Tick the active view", Padding = new Thickness(8, 2, 8, 2), IsEnabled = active != null,
                                         ToolTip = active == null ? "The active view can't show relationships" : active.Name };
            addActive.Click += (s, e) =>
            {
                if (active == null) return;
                if (_picked.All(v => v.UniqueId != active.UniqueId)) _picked.Add(new MarkerSet.ViewRef { UniqueId = active.UniqueId, Name = active.Name });
                Fill();
            };
            var untick = new Button { Content = "Untick all", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(6, 0, 0, 0) };
            untick.Click += (s, e) => { _picked.Clear(); Fill(); };
            buttons.Children.Add(addActive);
            buttons.Children.Add(untick);
            root.Children.Add(Docked(buttons, Dock.Bottom));

            _search = new TextBox { Margin = new Thickness(0, 0, 0, 4), ToolTip = "Search views by name" };
            _search.TextChanged += (s, e) => Fill();
            root.Children.Add(Docked(_search, Dock.Top));
            _list = new ListBox();
            root.Children.Add(_list);
            Content = root;
            Fill();
        }

        private void Fill()
        {
            string q = _search.Text.Trim();
            _list.Items.Clear();
            var chosen = new HashSet<string>(_picked.Select(v => v.UniqueId));
            foreach (var missing in _picked.Where(x => _views.All(v => v.UniqueId != x.UniqueId)).ToList())
            {
                var gone = missing;
                var c = new CheckBox { Content = gone.Name + " (not in this model)", IsChecked = true, Foreground = Muted };
                c.Click += (s, e) => { if (c.IsChecked != true) { _picked.Remove(gone); Fill(); } };
                _list.Items.Add(c);
            }
            foreach (var v in _views.Where(v => q.Length == 0 || v.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 || chosen.Contains(v.UniqueId))
                                    .OrderByDescending(v => chosen.Contains(v.UniqueId)).ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
            {
                var view = v;
                var check = new CheckBox
                {
                    IsChecked = chosen.Contains(view.UniqueId),
                    Content = new TextBlock
                    {
                        Inlines =
                        {
                            new System.Windows.Documents.Run(view.Name),
                            new System.Windows.Documents.Run("  " + view.Kind) { Foreground = Muted, FontSize = 10.5 },
                        },
                    },
                };
                check.Click += (s, e) =>
                {
                    _picked.RemoveAll(x => x.UniqueId == view.UniqueId);
                    if (check.IsChecked == true) _picked.Add(new MarkerSet.ViewRef { UniqueId = view.UniqueId, Name = view.Name });
                    UpdateSummary();
                };
                _list.Items.Add(check);
            }
            UpdateSummary();
        }

        private void UpdateSummary()
        {
            var probe = new RelationshipSet { Views = _picked, ViewRegex = _regex.Text };
            _summary.Foreground = Muted;
            if (probe.AllViews) { _summary.Text = "Drawn in every view."; return; }
            int matching = 0;
            string error = null;
            foreach (var v in _views)
            {
                bool byName = !string.IsNullOrWhiteSpace(probe.ViewRegex) && _picked.All(x => x.UniqueId != v.UniqueId) && probe.ShowsIn(null, v.Name, out error);
                if (error != null) break;
                if (byName) matching++;
            }
            if (error != null) { _summary.Text = error; _summary.Foreground = ErrorBrush; return; }
            var parts = new List<string>();
            if (_picked.Count > 0) parts.Add($"{_picked.Count} ticked view(s)");
            if (!string.IsNullOrWhiteSpace(probe.ViewRegex)) parts.Add($"{matching} more matching the pattern");
            _summary.Text = "Drawn in " + string.Join(" + ", parts) + ".";
        }

        private static T Docked<T>(T e, Dock d) where T : UIElement
        {
            DockPanel.SetDock(e, d);
            return e;
        }

        private static Brush Frozen(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }
}
