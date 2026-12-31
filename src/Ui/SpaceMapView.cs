using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DiskDesk
{
    internal sealed class SpaceMapView : FrameworkElement
    {
        private static readonly Brush[] Types = Palette("#2563A9", "#784AA7", "#A44D27", "#147369", "#9B4166", "#466234", "#475976");
        private static readonly Brush[] Sizes = Palette("#4C7096", "#346DAC", "#1A61AD", "#18519A", "#153D77");
        private static readonly Typeface Face = new Typeface("Segoe UI, Microsoft YaHei UI");
        private readonly DrawingVisual drawing = new DrawingVisual();
        private readonly DrawingVisual highlight = new DrawingVisual();
        private readonly DirectoryNode node;
        private readonly Action<DirectoryNode> drill;
        private readonly Action<string, bool> locate;
        private readonly Action<string> describe;
        private MapTile hover;
        internal readonly bool ByType;
        internal List<MapTile> Tiles { get; private set; }

        internal SpaceMapView(DirectoryNode node, bool byType, Action<DirectoryNode> drill,
            Action<string, bool> locate, Action<string> describe)
        {
            this.node = node;
            this.drill = drill;
            this.locate = locate;
            this.describe = describe;
            ByType = byType;
            Height = 360;
            ClipToBounds = true;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            AddVisualChild(drawing);
            AddVisualChild(highlight);
            AutomationProperties.SetName(this, "空间地图 · " + node.Path + " · " + node.Size);
            MouseMove += (s, e) => HoverAt(e.GetPosition(this));
            MouseLeave += (s, e) => HoverAt(new Point(-1, -1));
            MouseLeftButtonUp += (s, e) => Activate(e.GetPosition(this), false);
            MouseRightButtonUp += (s, e) => Activate(e.GetPosition(this), true);
        }

        private static Brush[] Palette(params string[] hex)
        {
            return Array.ConvertAll(hex, value =>
            {
                var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
                brush.Freeze();
                return (Brush)brush;
            });
        }

        internal static Brush Fill(MapTile tile, bool byType)
        {
            if (tile.Category == null) return Brushes.DimGray;
            if (byType) return Types[Math.Max(0, Array.IndexOf(LargeFileClassifier.Categories, tile.Category))];
            return Sizes[tile.Share >= .5 ? 4 : tile.Share >= .25 ? 3 : tile.Share >= .1 ? 2 : tile.Share >= .03 ? 1 : 0];
        }

        protected override int VisualChildrenCount { get { return 2; } }
        protected override Visual GetVisualChild(int index)
        {
            if (index < 0 || index > 1) throw new ArgumentOutOfRangeException("index");
            return index == 0 ? drawing : highlight;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            if (Tiles == null || RenderSize != finalSize) DrawMap(finalSize);
            return finalSize;
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            DrawMap(RenderSize);
        }

        private void DrawMap(Size size)
        {
            HoverAt(new Point(-1, -1));
            Tiles = SpaceMap.Layout(node, size.Width, size.Height);
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            using (var dc = drawing.RenderOpen())
            {
                dc.DrawRectangle(Brushes.Transparent, null, new Rect(size));
                foreach (var tile in Tiles)
                {
                    var box = new Rect(tile.X, tile.Y, tile.Width, tile.Height);
                    if (box.Width > 3 && box.Height > 3) box.Inflate(-1, -1);
                    dc.DrawRoundedRectangle(Fill(tile, ByType), null, box, 3, 3);
                    if (box.Width < 52 || box.Height < 27) continue;
                    bool details = box.Height >= 49;
                    Label(dc, tile.Name, box, details ? 7 : 4, 14, dpi);
                    if (details) Label(dc, Units.Size(tile.Bytes) + " · " + tile.Share.ToString("0.#%"), box, 27, 12, dpi);
                }
            }
        }

        private static void Label(DrawingContext dc, string text, Rect box, double top, double size, double dpi)
        {
            var label = new FormattedText(text ?? "", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                Face, size, Brushes.White, dpi)
            {
                MaxTextWidth = box.Width - 16, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis
            };
            dc.DrawText(label, new Point(box.Left + 8, box.Top + top));
        }

        private MapTile Hit(Point p)
        {
            if (Tiles != null)
                foreach (var t in Tiles)
                    if (p.X >= t.X && p.Y >= t.Y && p.X < t.X + t.Width && p.Y < t.Y + t.Height) return t;
            return null;
        }

        internal void HoverAt(Point point)
        {
            var tile = Hit(point);
            if (hover == tile) return;
            hover = tile;
            Cursor = tile != null && tile.Directory != null ? Cursors.Hand : Cursors.Arrow;
            string hint = tile == null ? null : tile.Hint;
            ToolTip = hint;
            describe(hint);
            using (var dc = highlight.RenderOpen())
                if (tile != null && tile.Width > 6 && tile.Height > 6)
                    dc.DrawRoundedRectangle(null, new Pen(Brushes.White, 2),
                        new Rect(tile.X + 3, tile.Y + 3, tile.Width - 6, tile.Height - 6), 2, 2);
        }

        internal void Activate(Point point, bool right)
        {
            var tile = Hit(point);
            if (tile == null) return;
            if (right) locate(tile.Path, tile.Directory != null);
            else if (tile.Directory != null) drill(tile.Directory);
        }
    }

    internal sealed partial class Workspace
    {
        private bool mapByType;

        private void SpaceMapTab(StackPanel panel)
        {
            if (treeNode.TotalBytes <= 0)
            {
                panel.Children.Add(ui.Text("此目录没有可绘制的非空文件。可返回上级或在「目录占用」查看空目录。", 13, ui.Muted));
                return;
            }
            var actions = new WrapPanel();
            actions.Children.Add(ui.Button("按体积着色", () => { mapByType = false; Render(); }, primary: !mapByType));
            actions.Children.Add(ui.Button("按类型着色", () => { mapByType = true; Render(); }, primary: mapByType));
            actions.Children.Add(ui.Button("查看目录明细", () => Show(AnalysisPage, "目录占用")));
            panel.Children.Add(actions);
            ui.LabelIn(panel, treeNode.Size + " · 面积按逻辑大小计算，" + (mapByType
                ? "目录颜色取占用最大的文件类别。灰色为合并的小目录。"
                : "占比越高，蓝色越深。灰色为合并的小目录。"), 13, ui.Muted, new Thickness(0, 8, 0, 8));
            if (mapByType)
            {
                var legend = new WrapPanel();
                foreach (string category in LargeFileClassifier.Categories)
                    ui.LabelIn(legend, "■ " + category, 12, SpaceMapView.Fill(new MapTile { Category = category }, true),
                        new Thickness(0, 0, 14, 8));
                panel.Children.Add(legend);
            }
            const string help = "悬停查看路径与占比，单击目录进入下级，右键在资源管理器中定位。直接文件按类型汇总。";
            var status = ui.Text(help, 13, ui.Muted);
            status.MinHeight = 44;
            status.Margin = new Thickness(0, 8, 0, 0);
            panel.Children.Add(new SpaceMapView(treeNode, mapByType, DrillIntoTree, LocateMapEntry,
                hint => status.Text = hint ?? help));
            panel.Children.Add(status);
        }

        private void LocateMapEntry(string path, bool select)
        {
            try
            {
                if (!FileIdentity.IsPlainDirectory(path))
                    throw new System.IO.IOException("目录已变化、存在链接或无法核实，请重新扫描。");
                OpenExplorer(path, select);
            }
            catch (Exception error) { MessageBox.Show(window, error.Message, "无法定位目录"); }
        }
    }
}
