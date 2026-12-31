using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DiskDesk
{
    internal sealed class CapacityChart : FrameworkElement
    {
        private readonly IList<CapacitySample> samples;
        private readonly UiComponents ui;
        private readonly List<Point> points = new List<Point>();

        internal CapacityChart(IList<CapacitySample> samples, UiComponents ui)
        {
            this.samples = samples;
            this.ui = ui;
            Height = 190;
            ClipToBounds = true;
            UseLayoutRounding = true;
            AutomationProperties.SetName(this, "卷已用容量趋势，按采集时间排列");
            MouseMove += (s, e) => ToolTip = HintAt(e.GetPosition(this).X);
        }

        internal string HintAt(double x)
        {
            if (points.Count == 0) return null;
            int best = 0;
            for (int i = 1; i < points.Count; i++)
                if (Math.Abs(points[i].X - x) < Math.Abs(points[best].X - x)) best = i;
            var sample = samples[best];
            return sample.Label + "  ·  已用 " + Units.Size(sample.Used) + "  ·  剩余 " + Units.Size(sample.Free);
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            points.Clear();
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            if (samples.Count < 2 || ActualWidth < 140) return;
            double left = 90, right = ActualWidth - 12, top = 16, bottom = ActualHeight - 30;
            long peak = samples.Max(s => s.Used), low = samples.Min(s => s.Used);
            long padding = Math.Max(1, (peak - low) / 8);
            long yMin = Math.Max(0, low - padding), yMax = peak + Math.Min(Int64.MaxValue - peak, padding);
            long start = samples[0].At.Ticks;
            long span = Math.Max(1L, samples.Last().At.Ticks - start);
            var axis = new Pen(ui.Line, 1);
            for (int i = 0; i <= 2; i++)
            {
                double y = top + (bottom - top) * i / 2;
                long value = i == 0 ? yMax : i == 2 ? yMin : yMin + (yMax - yMin) / 2;
                dc.DrawLine(axis, new Point(left, y), new Point(right, y));
                Text(dc, Units.Size(value), 0, y - 9, left - 5, TextAlignment.Right);
            }
            var line = new Pen(ui.Blue, 2.5);
            foreach (var s in samples)
            {
                var p = new Point(left + (right - left) * (s.At.Ticks - start) / span,
                    top + (bottom - top) * (yMax - s.Used) / (yMax - yMin));
                if (points.Count > 0) dc.DrawLine(line, points.Last(), p);
                points.Add(p);
            }
            foreach (var p in points) dc.DrawEllipse(ui.White, line, p, 3.5, 3.5);
            double half = (right - left) / 2;
            Text(dc, samples[0].Label, left, bottom + 7, half, TextAlignment.Left);
            Text(dc, samples.Last().Label, left + half, bottom + 7, half, TextAlignment.Right);
        }

        private void Text(DrawingContext dc, string value, double x, double y, double width, TextAlignment alignment)
        {
            var text = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 12, ui.Muted, VisualTreeHelper.GetDpi(this).PixelsPerDip)
            { MaxTextWidth = width, MaxLineCount = 1, TextAlignment = alignment, Trimming = TextTrimming.CharacterEllipsis };
            dc.DrawText(text, new Point(x, y));
        }
    }

    internal sealed partial class Workspace
    {
        private SnapshotHistory history;
        private CancellationTokenSource historyOperation;

        private async void RefreshHistory()
        {
            if (historyOperation != null) historyOperation.Cancel();
            var op = new CancellationTokenSource();
            historyOperation = op;
            string drive = scanDrive;
            history = null;
            try
            {
                var next = await Task.Run(() => SnapshotHistory.Read(store, drive, op.Token), op.Token);
                if (closed || historyOperation != op || drive != scanDrive || op.IsCancellationRequested) return;
                history = next;
                if (activeSnapshot == null || activeSnapshotPath == null)
                {
                    activeSnapshot = history.Latest;
                    activeSnapshotPath = history.LatestPath;
                }
                if (baselinePath == null || baselinePath == activeSnapshotPath)
                    baselinePath = history.LatestPath == activeSnapshotPath ? history.PreviousPath : history.LatestPath;
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (historyOperation == op) snapshotStatus = "无法读取快照趋势。" + error.Message;
            }
            finally
            {
                bool current = historyOperation == op;
                if (current) historyOperation = null;
                op.Dispose();
                if (current && !closed && page == "环境快照") Render();
            }
        }

        private void RenderHistory()
        {
            if (historyOperation != null) { AddNote("正在按采集时间整理本地快照…"); return; }
            if (history == null || history.Drive != scanDrive) return;
            if (history.Warning != null) AddNote(history.Warning);
            if (history.Latest == null) return;
            var panel = new StackPanel();
            panel.Children.Add(ui.Text(ScanDriveName + "已用容量趋势  ·  最近 " + SnapshotHistory.Limit + " 份有效快照", 16, ui.Ink, true));
            var points = history.Samples;
            if (points.Count >= 2)
            {
                var last = points.Last();
                ui.LabelIn(panel, points.Count + " 个采样点  ·  最新已用 " + Units.Size(last.Used)
                    + " / " + Units.Size(last.Total) + "  ·  净变化 " + Units.SignedSize(last.Used - points.First().Used),
                    13, ui.BlueInk, new Thickness(0, 6, 0, 6), true);
                panel.Children.Add(new CapacityChart(points, ui));
            }
            else panel.Children.Add(ui.Text("此卷至少需要两个有效容量采样点才能绘图。", 13, ui.Muted));
            ui.LabelIn(panel, history.Scope, 12, ui.Muted, new Thickness(0, 8, 0, 10));
            var groups = new Grid();
            groups.ColumnDefinitions.Add(new ColumnDefinition());
            groups.ColumnDefinitions.Add(new ColumnDefinition());
            var plus = TrendCard(SnapshotHistory.GrowthTitle, history.Growth);
            var minus = TrendCard(SnapshotHistory.ReleasedTitle, history.Released);
            plus.Margin = new Thickness(0, 0, 6, 0);
            minus.Margin = new Thickness(6, 0, 0, 0);
            Grid.SetColumn(minus, 1);
            groups.Children.Add(plus);
            groups.Children.Add(minus);
            panel.Children.Add(groups);
            content.Children.Add(ui.Card(panel));
        }

        private Border TrendCard(string title, List<DirectoryDelta> rows)
        {
            var body = new StackPanel();
            body.Children.Add(ui.Text(title, 14, ui.Ink, true));
            if (rows.Count == 0) body.Children.Add(ui.Text("暂无符合条件的变化", 12, ui.Muted));
            foreach (var row in rows)
            {
                var line = new DockPanel { Margin = new Thickness(0, 7, 0, 0), ToolTip = row.Path + Environment.NewLine + row.ExactDelta };
                var change = ui.Text(row.SignedDelta, 12, ui.BlueInk, true);
                DockPanel.SetDock(change, Dock.Right);
                line.Children.Add(change);
                var path = ui.Text(row.Path, 12, ui.Ink);
                path.TextTrimming = TextTrimming.CharacterEllipsis;
                path.TextWrapping = TextWrapping.NoWrap;
                path.Margin = new Thickness(0, 0, 6, 0);
                line.Children.Add(path);
                body.Children.Add(line);
            }
            return ui.Card(body, ui.Pale, notice: true);
        }
    }
}
