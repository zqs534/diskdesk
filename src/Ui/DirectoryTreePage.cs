using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace DiskDesk
{
    internal sealed partial class Workspace
    {
        private DirectoryNode treeNode;
        private bool treeRelativeToVolume;

        private void DirectoryTreeTab(StackPanel panel)
        {
            var root = (lastDriveScan != null && lastDriveScan.Tree != null)
                ? lastDriveScan.Tree
                : (current != null ? current.Tree : null);
            if (root == null)
            {
                panel.Children.Add(ui.Text(ScanIsSystem
                    ? "请先执行一次「快速扫描」或「深度扫描」，完成后可在此逐层下钻查看目录占用。"
                    : "请先执行一次「深度扫描」，完成后可在此逐层下钻查看目录占用。", 14, ui.Muted));
                return;
            }
            if (treeNode == null) treeNode = root;

            var trail = new List<DirectoryNode>();
            for (var cursor = treeNode; cursor != null; cursor = cursor.Parent)
                trail.Add(cursor);
            trail.Reverse();

            var navBar = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            var navActions = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            navActions.Margin = new Thickness(0, 0, 0, 6);
            var upButton = ui.Button("返回上级", () => DrillIntoTree(treeNode.Parent), available: treeNode.Parent != null);
            var openCurrent = ui.Button("打开当前目录", () => LocateMapEntry(treeNode.Path, false));
            openCurrent.Margin = new Thickness(0);
            navActions.Children.Add(upButton);
            navActions.Children.Add(openCurrent);
            navBar.Children.Add(navActions);

            var breadcrumbs = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            for (int i = 0; i < trail.Count; i++)
            {
                if (i > 0)
                {
                    var sep = ui.Text(" › ", 13, ui.Muted);
                    sep.VerticalAlignment = VerticalAlignment.Center;
                    breadcrumbs.Children.Add(sep);
                }
                var segment = trail[i];
                if (i == trail.Count - 1)
                {
                    var currentCrumb = ui.Text(segment.Name, 14, ui.Ink, true);
                    currentCrumb.VerticalAlignment = VerticalAlignment.Center;
                    currentCrumb.MaxWidth = 320;
                    currentCrumb.TextWrapping = TextWrapping.NoWrap;
                    currentCrumb.TextTrimming = TextTrimming.CharacterEllipsis;
                    currentCrumb.ToolTip = segment.Path;
                    breadcrumbs.Children.Add(currentCrumb);
                }
                else
                {
                    var target = segment;
                    var crumbBtn = ui.Button(segment.Name, () => DrillIntoTree(target));
                    crumbBtn.Padding = new Thickness(9, 4, 9, 4);
                    crumbBtn.MinHeight = 28;
                    crumbBtn.Margin = new Thickness(0, 2, 0, 2);
                    crumbBtn.MaxWidth = 260;
                    crumbBtn.ToolTip = segment.Path;
                    breadcrumbs.Children.Add(crumbBtn);
                }
            }
            navBar.Children.Add(breadcrumbs);
            panel.Children.Add(navBar);

            if (tab == "空间地图")
            {
                SpaceMapTab(panel);
                return;
            }

            var volume = ScanVolume;
            long volumeUsed = (volume != null && volume.Total > volume.Free) ? (volume.Total - volume.Free) : 0;
            bool canUseVolumeBasis = volumeUsed > 0;
            bool useVolumeBasis = treeRelativeToVolume && canUseVolumeBasis;
            long basisBytes = useVolumeBasis ? volumeUsed : treeNode.TotalBytes;

            var summaryCard = new StackPanel();
            var summaryRow = new StackPanel();
            var basisRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            basisRow.Margin = new Thickness(0, 0, 0, 6);
            basisRow.Children.Add(ui.Button("相对当前目录", () =>
            {
                if (!treeRelativeToVolume) return;
                treeRelativeToVolume = false;
                Render();
            }, primary: !useVolumeBasis));
            var volBtn = ui.Button("相对当前卷已用", () =>
            {
                if (treeRelativeToVolume) return;
                treeRelativeToVolume = true;
                Render();
            }, primary: useVolumeBasis, available: canUseVolumeBasis);
            volBtn.Margin = new Thickness(0);
            basisRow.Children.Add(volBtn);
            summaryRow.Children.Add(basisRow);

            var info = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            var title = ui.Text(treeNode.Path, 14, ui.Ink, true);
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            title.TextWrapping = TextWrapping.NoWrap;
            title.ToolTip = treeNode.Path;
            info.Children.Add(title);
            var statsLine = ui.Text("递归总计 " + treeNode.Size + "（" + treeNode.ExactSize + "） · "
                + treeNode.TotalFileCount.ToString("N0") + " 个文件 · "
                + treeNode.SubdirectoryCount.ToString("N0") + " 个子目录", 12, ui.Muted);
            statsLine.Margin = new Thickness(0, 4, 0, 0);
            info.Children.Add(statsLine);
            summaryRow.Children.Add(info);
            summaryCard.Children.Add(summaryRow);
            panel.Children.Add(ui.Card(summaryCard, ui.Pale, notice: true));

            if (treeNode.SelfFileCount > 0)
            {
                double selfPct = basisBytes > 0 ? treeNode.SelfBytes * 100.0 / basisBytes : 0;
                panel.Children.Add(TreeEntryRow(
                    "当前目录直接文件",
                    treeNode.Path,
                    treeNode.SelfBytes,
                    treeNode.SelfFileCount,
                    0,
                    selfPct,
                    useVolumeBasis,
                    false,
                    null,
                    treeNode.Path));
            }

            if (treeNode.Children.Count == 0)
            {
                var emptyText = treeNode.SelfFileCount > 0
                    ? "该目录下没有更多子目录。当前目录直接文件共 " + treeNode.SelfFileCount.ToString("N0") + " 个（" + Units.Size(treeNode.SelfBytes) + "）。"
                    : "该目录下没有可读取的子目录或文件。";
                panel.Children.Add(ui.Text(emptyText, 13, ui.Muted));
                return;
            }

            AddTreeSearch(panel, basisBytes, useVolumeBasis);
        }

        private Border TreeEntryRow(string name, string path, long bytes, long files, int subdirs, double percentage,
            bool volumeBasis, bool canDrill, Action onDrill, string explorerPath)
        {
            var clamped = Math.Max(0, Math.Min(100, percentage));
            var center = new StackPanel();
            var header = new DockPanel();
            var rightStats = ui.Text(Units.Size(bytes) + "  (" + clamped.ToString("0.0") + "%)", 13, ui.BlueInk, true);
            rightStats.ToolTip = bytes.ToString("N0") + " 字节 · " + (volumeBasis ? "占当前卷已用空间比例" : "占当前目录空间比例");
            rightStats.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(rightStats, Dock.Right);
            header.Children.Add(rightStats);

            var nameText = ui.Text(name, 14, ui.Ink, true);
            nameText.TextWrapping = TextWrapping.NoWrap;
            nameText.TextTrimming = TextTrimming.CharacterEllipsis;
            nameText.ToolTip = path;
            header.Children.Add(nameText);
            center.Children.Add(header);

            var sub = files.ToString("N0") + " 个文件" + (subdirs > 0 ? " · " + subdirs.ToString("N0") + " 个子目录" : "");
            var subText = ui.Text(sub, 12, ui.Muted);
            subText.Margin = new Thickness(0, 2, 0, 5);
            center.Children.Add(subText);

            center.Children.Add(new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = clamped,
                Height = 7,
                Background = ui.Brush("BarTrack"),
                Foreground = ui.Blue,
                BorderThickness = new Thickness(0),
                IsHitTestVisible = false
            });

            var actions = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            if (onDrill != null)
            {
                var drillBtn = ui.Button("进入下级目录", onDrill, primary: canDrill, available: canDrill);
                drillBtn.Padding = new Thickness(11, 6, 11, 6);
                drillBtn.MinHeight = 32;
                actions.Children.Add(drillBtn);
            }
            var openBtn = ui.Button("打开资源管理器", () => LocateMapEntry(explorerPath, false));
            openBtn.Padding = new Thickness(11, 6, 11, 6);
            openBtn.MinHeight = 32;
            openBtn.Margin = new Thickness(0);
            actions.Children.Add(openBtn);

            var row = new StackPanel();
            row.Children.Add(center);
            actions.Margin = new Thickness(0, 6, 0, 0);
            row.Children.Add(actions);
            return new Border { Style = ui.Style("DetailRow"), Child = row };
        }

        private void DrillIntoTree(DirectoryNode target)
        {
            if (target == null) return;
            treeNode = target;
            ResetTreeQuery();
            viewport.ScrollToTop();
            Render();
        }
    }
}
