using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace DiskDesk
{
    internal sealed class UiComponents
    {
        private static bool appIconLoaded;
        private static ImageSource cachedAppIcon;
        private readonly Window window;
        public readonly Brush Ink, Muted, White, Line, Blue, BlueInk, Pale;

        public static ImageSource LoadAppIcon()
        {
            if (appIconLoaded) return cachedAppIcon;
            appIconLoaded = true;
            try
            {
                using (var stream = typeof(UiComponents).Assembly.GetManifestResourceStream("DiskDesk.Assets.DiskDesk.png"))
                {
                    if (stream == null) return null;
                    var frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    if (frame != null && frame.CanFreeze) frame.Freeze();
                    cachedAppIcon = frame;
                }
            }
            catch (Exception)
            {
                cachedAppIcon = null;
            }
            return cachedAppIcon;
        }

        public UiComponents(Window window)
        {
            this.window = window;
            Ink = Brush("Ink");
            Muted = Brush("Muted");
            White = Brush("White");
            Line = Brush("Line");
            Blue = Brush("Blue");
            BlueInk = Brush("BlueInk");
            Pale = Brush("Pale");
        }

        public Brush Brush(string name) { return (Brush)window.FindResource(name); }
        public Style Style(string name) { return (Style)window.FindResource(name); }

        public Brush HeroBackground()
        {
            return new LinearGradientBrush((Color)window.FindResource("HeroStart"), (Color)window.FindResource("HeroEnd"), 135);
        }

        public Brush UsageBrush(double usedPercent)
        {
            if (usedPercent >= 90.0)
                return new SolidColorBrush((Color)window.FindResource("GaugeDangerStart"));
            if (usedPercent >= 80.0)
                return new SolidColorBrush((Color)window.FindResource("GaugeWarnStart"));
            return Blue;
        }

        private Brush GaugeProgressBrush(double usedPercent)
        {
            if (usedPercent >= 90.0)
                return new LinearGradientBrush((Color)window.FindResource("GaugeDangerStart"), (Color)window.FindResource("GaugeDangerEnd"), 90);
            if (usedPercent >= 80.0)
                return new LinearGradientBrush((Color)window.FindResource("GaugeWarnStart"), (Color)window.FindResource("GaugeWarnEnd"), 90);
            return new LinearGradientBrush(((SolidColorBrush)Brush("GaugeStroke")).Color, (Color)window.FindResource("GaugeStrokeEnd"), 90);
        }

        public bool ConfirmCommand(string title, string description, string summary, string confirmText, bool danger = true)
        {
            var dialog = new Window
            {
                Owner = window, Title = title, Width = 640, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false, FontFamily = window.FontFamily, Background = window.Background, Foreground = Ink
            };
            var dialogIcon = LoadAppIcon();
            if (dialogIcon != null) dialog.Icon = dialogIcon;
            var panel = new StackPanel { Margin = new Thickness(22) };
            panel.Children.Add(Text(description, 14, Ink));
            const string label = "将要执行的命令 / 变更摘要";
            LabelIn(panel, label, 13, Ink, new Thickness(0, 14, 0, 0), true);
            var command = new TextBox { Style = Style("CommandSummary"), Text = summary };
            AutomationProperties.SetName(command, label);
            panel.Children.Add(command);
            var actions = Actions();
            actions.HorizontalAlignment = HorizontalAlignment.Right;
            var cancel = Button("取消", () => dialog.DialogResult = false);
            cancel.IsCancel = true;
            actions.Children.Add(cancel);
            var confirmBtn = Button(confirmText, () => dialog.DialogResult = true, danger ? "DangerAction" : "PrimaryAction");
            confirmBtn.Margin = new Thickness(0);
            actions.Children.Add(confirmBtn);
            panel.Children.Add(actions);
            dialog.Content = panel;
            dialog.Loaded += (sender, args) => cancel.Focus();
            return dialog.ShowDialog() == true;
        }

        public Grid Gauge(double? used)
        {
            const double center = 68;
            const double radius = 58;
            var grid = new Grid { Width = 136, Height = 136, VerticalAlignment = VerticalAlignment.Center };
            grid.Children.Add(new Ellipse { Width = radius * 2, Height = radius * 2, StrokeThickness = 9, Stroke = Brush("GaugeTrack") });
            var stroke = used.HasValue ? GaugeProgressBrush(used.Value) : Brush("GaugeStroke");
            if (used.GetValueOrDefault() >= 99.95)
                grid.Children.Add(new Ellipse { Width = radius * 2, Height = radius * 2, StrokeThickness = 9, Stroke = stroke });
            else if (used.GetValueOrDefault() > 0)
            {
                var angle = used.Value / 100 * 2 * Math.PI;
                var figure = new PathFigure { StartPoint = new Point(center, center - radius) };
                figure.Segments.Add(new ArcSegment(new Point(center + radius * Math.Sin(angle), center - radius * Math.Cos(angle)),
                    new Size(radius, radius), 0, used.Value > 50, SweepDirection.Clockwise, true));
                var geometry = new PathGeometry(); geometry.Figures.Add(figure);
                grid.Children.Add(new System.Windows.Shapes.Path
                {
                    Data = geometry, Stroke = stroke, StrokeThickness = 9,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
                });
            }
            var text = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(Text(used.HasValue ? used.Value.ToString("0") + "%" : "—", 30, Ink, true));
            text.Children.Add(Text("已使用", 12, Brush("GaugeCaption")));
            foreach (TextBlock line in text.Children) line.TextAlignment = TextAlignment.Center;
            grid.Children.Add(text);
            return grid;
        }

        public void BarRow(StackPanel parent, string label, string size, double percentage, bool semanticColor = false)
        {
            var line = new DockPanel { Margin = new Thickness(0, 8, 0, 4) };
            var right = Text(size, 11, Muted);
            DockPanel.SetDock(right, Dock.Right);
            line.Children.Add(right);
            line.Children.Add(Text(label, 12, Ink, true));
            parent.Children.Add(line);
            parent.Children.Add(new ProgressBar
            {
                Minimum = 0, Maximum = 100, Value = Math.Max(0, Math.Min(100, percentage)), Height = 7,
                Background = Brush("BarTrack"), Foreground = semanticColor ? UsageBrush(percentage) : Blue,
                BorderThickness = new Thickness(0), IsHitTestVisible = false
            });
        }

        public Button Button(string label, Action action, string style = "Action", bool primary = false, bool available = true)
        {
            var button = new Button { Content = label, Style = Style(primary ? "PrimaryAction" : style), IsEnabled = available && action != null };
            if (action != null) button.Click += (sender, args) => action();
            return button;
        }

        public Border Card(UIElement child, Brush background = null, bool notice = false)
        {
            var card = new Border { Style = Style(notice ? "NoticeCard" : "CardSurface"), Child = child };
            if (background != null) card.Background = background;
            return card;
        }

        public StackPanel WithLabel(string label, FrameworkElement control)
        {
            var group = new StackPanel { Style = Style("LabeledField") };
            LabelIn(group, label, 12, Muted, new Thickness(0, 0, 0, 5));
            group.Children.Add(control);
            return group;
        }

        public Border DetailRow(UIElement leading, FrameworkElement center, FrameworkElement trailing)
        {
            var line = new DockPanel();
            trailing.VerticalAlignment = VerticalAlignment.Center;
            trailing.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(trailing, Dock.Right);
            line.Children.Add(trailing);
            if (leading != null) { DockPanel.SetDock(leading, Dock.Left); line.Children.Add(leading); }
            line.Children.Add(center);
            return new Border { Style = Style("DetailRow"), Child = line };
        }

        public DataGrid Table(System.Collections.IEnumerable items, params string[] columns)
        {
            var grid = new DataGrid { ItemsSource = items };
            for (int i = 0; i < columns.Length; i += 2)
            {
                bool size = columns[i + 1] == "Size";
                bool count = columns[i + 1] == "Count";
                bool path = columns[i + 1] == "Path" || columns[i + 1] == "Location";
                var binding = new Binding(columns[i + 1]) { Mode = BindingMode.OneWay };
                if (count) binding.StringFormat = "N0";
                var cells = new Style(typeof(TextBlock), DataGridTextColumn.DefaultElementStyle);
                if (size)
                    cells.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding("ExactSize")));
                else if (path)
                    cells.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(columns[i + 1])));
                grid.Columns.Add(new DataGridTextColumn
                {
                    Header = columns[i], Binding = binding, ElementStyle = size || path ? cells : DataGridTextColumn.DefaultElementStyle,
                    SortMemberPath = size ? "Bytes" : columns[i + 1],
                    Width = size || count ? new DataGridLength(100) : new DataGridLength(path ? 2 : 1, DataGridLengthUnitType.Star)
                });
            }
            return grid;
        }

        public ListBox List(IEnumerable<string> lines, double height)
        {
            return new ListBox { Style = Style("DetailsList"), ItemsSource = lines, MaxHeight = height };
        }

        public Border Pill(string label, string theme)
        {
            return new Border { Style = Style(theme), Child = Text(label, 11, Brush(theme + "Text"), true) };
        }

        public WrapPanel Actions() { return new WrapPanel { Style = Style("ActionRow") }; }

        public TextBlock Text(string text, double size, Brush brush, bool bold = false)
        {
            return new TextBlock { Text = text, FontSize = size, Foreground = brush, TextWrapping = TextWrapping.Wrap,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
        }

        public void LabelIn(Panel panel, string text, double size, Brush brush, Thickness margin, bool bold = false)
        {
            var element = Text(text, size, brush, bold);
            element.Margin = margin;
            panel.Children.Add(element);
        }

    }
}
