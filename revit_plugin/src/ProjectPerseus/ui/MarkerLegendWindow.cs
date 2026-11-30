using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace ProjectPerseus.ui
{
    /// <summary>
    /// The parameter marker legend card over the top-left of the Revit view. A window of its own (not part of the
    /// click-through ViolationOverlay) so its rows take clicks: click = select the elements the row stands for,
    /// Ctrl = add them to the selection, Shift = keep only selected ones that are also in the row, Alt = remove them.
    /// A set's header row stands for all its entries. While the pointer is over a row a chip shows what a click will do
    /// with the keys held now (polled: the window never takes focus, so it gets no key events).
    /// Non-activating, owned by Revit; created and driven by ViolationOverlay on the overlay thread.
    /// Sizing: the window covers the view area (Place) and is transparent; the card lays itself out at the top-left.
    /// Alpha-0 pixels of a layered window don't take the mouse, so only the card does. (Sizing the window to a measured
    /// card gave a thin empty bar: the card measured before the window was ever laid out.)
    /// </summary>
    internal sealed class MarkerLegendWindow : Window
    {
        private static readonly Brush Ink = Frozen(Color.FromRgb(0x2F, 0x3D, 0x57));
        private static readonly Brush Muted = Frozen(Color.FromRgb(0x6B, 0x72, 0x80));
        private static readonly Brush SelectedInk = Frozen(Color.FromRgb(0x00, 0x7A, 0xB0));
        private static readonly Brush HoverFill = Frozen(Color.FromArgb(0x22, 0x00, 0xA0, 0xE0));
        private static readonly Brush ChipFill = Frozen(Color.FromRgb(0x2F, 0x3D, 0x57));
        private static readonly Brush HitFill = Frozen(Color.FromArgb(0x01, 0xFF, 0xFF, 0xFF)); // takes clicks, invisible

        private const string RowTip =
            "Click: select these elements\n" +
            "Ctrl+click: add them to the selection\n" +
            "Shift+click: keep only the selected ones that are also here\n" +
            "Alt+click: remove them from the selection";

        private readonly Border _card;
        private readonly StackPanel _stack;
        private readonly DispatcherTimer _keyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
        private Row _hover;
        private bool _wanted;

        private sealed class Row
        {
            internal OverlayLegendRow Data;
            internal Border Box;
            internal Border Chip;
            internal TextBlock ChipText;
        }

        internal MarkerLegendWindow(IntPtr revitHwnd)
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = false;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.Manual;
            Focusable = false;
            Width = 300;
            Height = 200;
            FontFamily = new FontFamily("Segoe UI");
            if (revitHwnd != IntPtr.Zero) new WindowInteropHelper(this).Owner = revitHwnd;

            _stack = new StackPanel { Orientation = Orientation.Vertical };
            _card = new Border
            {
                Background = Frozen(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)),
                BorderBrush = Frozen(Color.FromArgb(0x40, 0, 0, 0)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 5, 8, 6),
                Child = _stack,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
            };
            Content = _card;

            _keyTimer.Tick += (s, e) =>
            {
                try
                {
                    // Off the card = over the transparent part, where Revit gets the mouse (no MouseLeave guaranteed).
                    if (!_card.IsMouseOver) SetHover(null);
                    else UpdateChip();
                }
                catch (Exception ex) { logging.Log.Info($"[MarkerLegend] chip update failed: {ex.Message}"); }
            };
            MouseLeave += (s, e) => SetHover(null);
            _card.MouseLeave += (s, e) => SetHover(null);

            SourceInitialized += (s, e) =>
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
                SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
            };
        }

        internal bool HasRows => _stack.Children.Count > 0;

        internal void SetRows(List<OverlayLegendRow> rows)
        {
            SetHover(null);
            _stack.Children.Clear();
            if (rows != null)
            {
                bool first = true;
                foreach (var row in rows)
                {
                    _stack.Children.Add(BuildRow(row, first));
                    first = false;
                }
            }
            if (!HasRows && IsVisible) Hide();
        }

        /// <summary>Top-left corner and the room it may use (the view), WPF units (screen). show=false hides it.</summary>
        internal void Place(double left, double top, double maxWidth, double maxHeight, bool show)
        {
            _wanted = show && HasRows;
            if (!_wanted)
            {
                if (IsVisible) Hide();
                return;
            }
            if (Math.Abs(Left - left) > 0.5) Left = left;
            if (Math.Abs(Top - top) > 0.5) Top = top;
            double w = Math.Max(120, Math.Floor(maxWidth)), h = Math.Max(60, Math.Floor(maxHeight));
            if (Math.Abs(Width - w) > 0.5) Width = w;
            if (Math.Abs(Height - h) > 0.5) Height = h;
            if (!IsVisible) Show();
        }

        private UIElement BuildRow(OverlayLegendRow data, bool first)
        {
            var line = new DockPanel { LastChildFill = true };
            var chipText = new TextBlock { FontSize = 10, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold };
            var chip = new Border
            {
                Background = ChipFill, CornerRadius = new CornerRadius(7), Padding = new Thickness(6, 0, 6, 1),
                Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = chipText, Visibility = Visibility.Collapsed, IsHitTestVisible = false,
            };
            DockPanel.SetDock(chip, Dock.Right);
            line.Children.Add(chip);

            bool showSel = data.Selected >= 0;
            var count = new TextBlock
            {
                Text = showSel ? $"{data.Selected:N0}/{data.Count:N0}" : data.Count.ToString("N0"),
                FontSize = 11,
                Foreground = showSel && data.Selected > 0 ? SelectedInk : Muted,
                FontWeight = showSel && data.Selected > 0 ? FontWeights.SemiBold : FontWeights.Normal,
                Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            };
            DockPanel.SetDock(count, Dock.Right);
            line.Children.Add(count);

            if (data.IsHeader)
            {
                line.Children.Add(new TextBlock
                {
                    Text = data.Label, FontWeight = FontWeights.SemiBold, FontSize = 11.5, Foreground = Ink,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            else
            {
                var label = new StackPanel { Orientation = Orientation.Horizontal };
                label.Children.Add(ViolationOverlay.LegendSwatch(data.Display, data.Icon, Color.FromRgb(data.R, data.G, data.B)));
                label.Children.Add(new TextBlock
                {
                    Text = data.Label, FontSize = 11, Foreground = Ink,
                    Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                });
                line.Children.Add(label);
            }

            var box = new Border
            {
                Child = line,
                Background = HitFill,
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 1, 4, 1),
                Margin = new Thickness(0, data.IsHeader && !first ? 5 : 0, 0, data.IsHeader ? 1 : 0),
                Cursor = Cursors.Hand,
                ToolTip = (data.IsHeader ? "Whole set — " : "") + RowTip,
            };
            ToolTipService.SetInitialShowDelay(box, 700);
            var row = new Row { Data = data, Box = box, Chip = chip, ChipText = chipText };
            box.MouseEnter += (s, e) => SetHover(row);
            box.MouseLeftButtonDown += (s, e) =>
            {
                // Alt pressed and released with no other key opens Revit's ribbon key tips; a dummy key in between
                // cancels that (the window never has focus, so Revit sees the Alt).
                if (IsKeyDown(VK_MENU)) SendDummyKey();
                e.Handled = true;
            };
            box.MouseLeftButtonUp += (s, e) =>
            {
                e.Handled = true;
                if (string.IsNullOrEmpty(data.SetKey)) return;
                ViolationOverlayController.RaiseLegendClicked(data.SetKey, data.IsHeader ? -1 : data.Entry, CurrentMode());
            };
            return box;
        }

        private void SetHover(Row row)
        {
            if (_hover != null && _hover != row)
            {
                _hover.Box.Background = HitFill;
                _hover.Chip.Visibility = Visibility.Collapsed;
            }
            _hover = row;
            if (row == null) { _keyTimer.Stop(); return; }
            row.Box.Background = HoverFill;
            UpdateChip();
            if (!_keyTimer.IsEnabled) _keyTimer.Start();
        }

        private void UpdateChip()
        {
            if (_hover == null) return;
            string text;
            switch (CurrentMode())
            {
                case LegendSelectMode.Add:       text = "＋ add"; break;
                case LegendSelectMode.Intersect: text = "∩ intersect"; break;
                case LegendSelectMode.Subtract:  text = "− subtract"; break;
                default:                         text = "select"; break;
            }
            if (_hover.ChipText.Text != text) _hover.ChipText.Text = text;
            _hover.Chip.Visibility = Visibility.Visible;
        }

        private static LegendSelectMode CurrentMode()
        {
            if (IsKeyDown(VK_MENU)) return LegendSelectMode.Subtract;
            if (IsKeyDown(VK_SHIFT)) return LegendSelectMode.Intersect;
            if (IsKeyDown(VK_CONTROL)) return LegendSelectMode.Add;
            return LegendSelectMode.Replace;
        }

        private static bool IsKeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

        private static void SendDummyKey()
        {
            try
            {
                keybd_event(VK_DUMMY, 0, 0, UIntPtr.Zero);
                keybd_event(VK_DUMMY, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            }
            catch { /* cosmetic */ }
        }

        private static SolidColorBrush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12;
        private const byte VK_DUMMY = 0xFF;
        private const uint KEYEVENTF_KEYUP = 0x0002;

        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    }
}
