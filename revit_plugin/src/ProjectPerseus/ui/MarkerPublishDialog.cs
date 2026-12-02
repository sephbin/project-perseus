using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ProjectPerseus.ui
{
    /// <summary>
    /// Asks where to publish a parameter marker set (or a Relationship Viewer set, graph/RelationshipSetStore): this
    /// model, every model in its project, or every model on the server. Scopes the set is already published to say "update".
    /// </summary>
    internal class MarkerPublishDialog : Window
    {
        private string _scope;

        /// <summary>The chosen scope ("source" / "project" / "server"), or null when cancelled.</summary>
        internal static string Ask(Window owner, string setName, bool hasModel, List<string> publishedScopes, string noun = "marker set")
        {
            var dlg = new MarkerPublishDialog(setName, hasModel, publishedScopes ?? new List<string>(), noun) { Owner = owner };
            return dlg.ShowDialog() == true ? dlg._scope : null;
        }

        private MarkerPublishDialog(string setName, bool hasModel, List<string> published, string noun)
        {
            Title = "Publish " + noun;
            SizeToContent = SizeToContent.WidthAndHeight;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 12;
            Background = Brushes.White;

            var muted = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80));
            var root = new StackPanel { Margin = new Thickness(16), Width = 380 };
            root.Children.Add(new TextBlock
            {
                Text = $"Publish \"{setName}\" for:", FontWeight = FontWeights.SemiBold, FontSize = 13,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
            });

            var options = new List<(RadioButton Radio, string Scope)>();
            void Option(string scope, string title, string detail, bool enabled)
            {
                bool update = published.Contains(scope);
                var text = new StackPanel();
                text.Children.Add(new TextBlock { Text = title + (update ? "  (update the published copy)" : ""), FontWeight = FontWeights.SemiBold });
                text.Children.Add(new TextBlock { Text = detail, Foreground = muted, FontSize = 11, TextWrapping = TextWrapping.Wrap });
                var radio = new RadioButton { Content = text, IsEnabled = enabled, Margin = new Thickness(0, 0, 0, 8), GroupName = "scope" };
                options.Add((radio, scope));
                root.Children.Add(radio);
            }
            Option("source", "This model", "Everyone who opens this model sees it in their Published list.", hasModel);
            Option("project", "This model's project", "Every model in the project (the server says if the model has no project).", hasModel);
            Option("server", "Every model on this server", "Office-wide. Needs staff access or the 'Edit Source' group.", true);
            var first = options.Find(o => o.Radio.IsEnabled && published.Contains(o.Scope)).Radio
                        ?? options.Find(o => o.Radio.IsEnabled).Radio;
            if (first != null) first.IsChecked = true;

            root.Children.Add(new TextBlock
            {
                Text = "Other users switch published sets on themselves. Your browser may open once to confirm who you are.",
                Foreground = muted, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 12),
            });

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var ok = new Button { Content = "Publish", MinWidth = 80, Padding = new Thickness(8, 3, 8, 3), IsDefault = true, Margin = new Thickness(0, 0, 6, 0) };
            var cancel = new Button { Content = "Cancel", MinWidth = 80, Padding = new Thickness(8, 3, 8, 3), IsCancel = true };
            ok.Click += (s, e) =>
            {
                var pick = options.Find(o => o.Radio.IsChecked == true);
                if (pick.Radio == null) return;
                _scope = pick.Scope;
                DialogResult = true;
            };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            root.Children.Add(buttons);
            Content = root;
        }
    }
}
