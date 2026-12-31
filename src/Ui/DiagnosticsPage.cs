using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DiskDesk
{
    internal sealed partial class Workspace
    {
        private readonly Func<string, CancellationToken, Action<string>, SpaceDiagnosticsReport> inspectSpace;
        private SpaceDiagnosticsReport diagnosticsReport;
        private CancellationTokenSource diagnosticsOperation;
        private string diagnosticsStatus = "";
        private string diagnosticsNotice = "";
        private TextBlock diagnosticsStatusLabel;

        private bool IsDiagnosticsTab { get { return tab == "空间大户" || tab == "包管理器缓存"; } }

        private void DiagnosticsTab(StackPanel panel)
        {
            diagnosticsStatusLabel = null;
            var intro = new StackPanel();
            var header = new DockPanel();
            var controls = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(controls, Dock.Right);
            if (diagnosticsOperation != null)
            {
                var operation = diagnosticsOperation;
                controls.Children.Add(ui.Button("取消诊断", () => operation.Cancel()));
            }
            else
            {
                controls.Children.Add(ui.Button(diagnosticsReport == null ? "开始只读诊断" : "重新诊断",
                    StartDiagnostics, primary: true, available: ScanVolume != null && !cleaning && !nativeApplying && !win32Applying));
            }
            header.Children.Add(controls);
            var titleBlock = new StackPanel();
            titleBlock.Children.Add(ui.Text("常见空间大户只读诊断", 16, ui.Ink, true));
            ui.LabelIn(titleBlock, "仅统计 " + ScanDriveName + "中已存在的系统大文件、虚拟磁盘、开发缓存与聊天数据，不执行任何删除、移动或修改操作。",
                13, ui.Muted, new Thickness(0, 4, 12, 0));
            header.Children.Add(titleBlock);
            intro.Children.Add(header);

            if (diagnosticsOperation != null)
            {
                diagnosticsStatusLabel = ui.Text(diagnosticsStatus, 13, ui.BlueInk);
                diagnosticsStatusLabel.Margin = new Thickness(0, 10, 0, 0);
                AutomationProperties.SetLiveSetting(diagnosticsStatusLabel, AutomationLiveSetting.Polite);
                intro.Children.Add(diagnosticsStatusLabel);
            }
            else if (!String.IsNullOrEmpty(diagnosticsStatus))
            {
                ui.LabelIn(intro, diagnosticsStatus, 13, ui.BlueInk, new Thickness(0, 10, 0, 0));
            }
            panel.Children.Add(ui.Card(intro, ui.Pale, notice: true));

            if (!String.IsNullOrEmpty(diagnosticsNotice))
            {
                var feedback = ui.Text(diagnosticsNotice, 13, ui.BlueInk);
                AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
                panel.Children.Add(ui.Card(feedback, notice: true));
            }

            if (diagnosticsReport == null)
            {
                if (diagnosticsOperation == null)
                    panel.Children.Add(ui.Text("点击「开始只读诊断」检测当前卷中常见的空间占用大户及安全处理建议。", 14, ui.Muted));
                return;
            }

            if (tab == "包管理器缓存")
            {
                PackageCacheTab(panel);
                return;
            }

            if (diagnosticsReport.Items.Count == 0)
            {
                panel.Children.Add(ui.Text("在 " + ScanDriveName + "未检测到常见的系统大文件、WSL2/Docker 虚拟磁盘、开发缓存或聊天数据目录。", 14, ui.Muted));
            }
            else
            {
                ui.LabelIn(panel, "已识别 " + diagnosticsReport.Items.Count.ToString("N0") + " 项 · 合计约 "
                    + Units.TotalSize(diagnosticsReport.TotalBytes) + " · 检测于 " + diagnosticsReport.CompletedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                    13, ui.Ink, new Thickness(0, 2, 0, 2), true);
            }
            ui.LabelIn(panel, "按文件逻辑大小统计，合计时排除重复的子路径。已跳过 " + diagnosticsReport.SkippedLinks.ToString("N0")
                + " 处符号链接或云盘占位符、" + diagnosticsReport.SkippedErrors.ToString("N0") + " 处无法读取的位置。",
                12, ui.Muted, new Thickness(0, 0, 0, 12));

            var disks = diagnosticsReport.Items.Where(i => i.Category == SpaceHogCategory.VirtualDisk).ToList();
            if (disks.Count != 0)
            {
                var diskSummary = new StackPanel();
                diskSummary.Children.Add(ui.Text("WSL2 / Docker  ·  " + disks.Count + " 个虚拟磁盘", 15, ui.Ink, true));
                decimal allocation = disks.Sum(d => (decimal)d.AllocatedBytes.GetValueOrDefault());
                string total = disks.Any(d => !d.AllocatedBytes.HasValue) ? "未知" : Units.TotalSize(allocation);
                ui.LabelIn(diskSummary, "宿主机已分配 " + total + "。只统计常见位置中可核实的单流文件，"
                    + "不代表可释放容量。程序不会挂载、关停或压缩。", 13, ui.Muted, new Thickness(0, 5, 0, 0));
                panel.Children.Add(ui.Card(diskSummary, ui.Pale, notice: true));
            }

            const int maxDiskCards = 12;
            int diskCount = 0;
            foreach (var item in diagnosticsReport.Items)
            {
                if (item.Category == SpaceHogCategory.VirtualDisk && ++diskCount > maxDiskCards) continue;
                panel.Children.Add(SpaceHogCard(item));
            }
            if (diskCount > maxDiskCards)
                panel.Children.Add(ui.Text("虚拟磁盘共 " + diskCount + " 个，仅展示最大的 " + maxDiskCards + " 个，全部计入合计。", 13, ui.Muted));
            KnownUserFoldersSection(panel);
        }

        private void KnownUserFoldersSection(StackPanel panel)
        {
            ui.LabelIn(panel, "系统盘已知用户文件夹（只读诊断与原生迁移引导）", 16, ui.Ink, new Thickness(0, 16, 0, 4), true);
            ui.LabelIn(panel, "仅检测下载、文档、图片、视频是否仍位于系统盘并统计逻辑大小，严格跳过重解析点与云盘占位符，绝不修改外壳注册表。",
                12, ui.Muted, new Thickness(0, 0, 0, 6));
            ui.LabelIn(panel, "安全迁移方式：在资源管理器中右键文件夹 → 属性 → 位置 → 移动，选择其他磁盘的新目录并由系统完成转移。",
                12, ui.BlueInk, new Thickness(0, 0, 0, 10));

            if (diagnosticsReport.UserFolders.Count == 0)
            {
                panel.Children.Add(ui.Text("当前诊断卷不是系统盘，或未检测到用户个人文件夹路径。", 13, ui.Muted));
                return;
            }

            foreach (var folder in diagnosticsReport.UserFolders)
                panel.Children.Add(KnownUserFolderCard(folder));
        }

        private Border KnownUserFolderCard(KnownUserFolderItem folder)
        {
            var body = new StackPanel();
            var top = new DockPanel();
            if (folder.OnSystemDrive && !folder.SkippedAsLink)
            {
                var size = ui.Text(folder.Size, 15, ui.BlueInk, true);
                size.VerticalAlignment = VerticalAlignment.Center;
                size.Margin = new Thickness(12, 0, 0, 0);
                size.ToolTip = folder.ExactSize + " · " + folder.FileCount.ToString("N0") + " 个文件";
                DockPanel.SetDock(size, Dock.Right);
                top.Children.Add(size);
            }

            var titleRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            string badgeText = !folder.OnSystemDrive ? "已位于其他盘" : folder.SkippedAsLink ? "已跳过链接/云盘" : "仍在系统盘";
            string badgeTheme = !folder.OnSystemDrive ? "BadgeSuccess" : folder.SkippedAsLink ? "BadgeNeutral" : "BadgeWarning";
            var pill = ui.Pill(badgeText, badgeTheme);
            pill.Margin = new Thickness(0, 0, 9, 0);
            pill.VerticalAlignment = VerticalAlignment.Center;
            titleRow.Children.Add(pill);
            var title = ui.Text(folder.Name, 14, ui.Ink, true);
            title.VerticalAlignment = VerticalAlignment.Center;
            titleRow.Children.Add(title);
            top.Children.Add(titleRow);
            body.Children.Add(top);

            string detail = "当前路径  " + folder.Path;
            if (folder.OnSystemDrive && !folder.SkippedAsLink)
                detail += "  ·  " + folder.FileCount.ToString("N0") + " 个文件";
            ui.LabelIn(body, detail, 12, ui.Muted, new Thickness(0, 5, 0, 0));
            if (folder.SkippedLinks + folder.SkippedErrors > 0)
            {
                ui.LabelIn(body, "统计时已跳过 " + folder.SkippedLinks.ToString("N0") + " 处链接或云占位、"
                    + folder.SkippedErrors.ToString("N0") + " 处无法读取位置。", 12, ui.Muted, new Thickness(0, 3, 0, 0));
            }
            ui.LabelIn(body, folder.Advice, 12, ui.Ink, new Thickness(0, 6, 0, 0));

            var actions = ui.Actions();
            var targetPath = folder.Path;
            actions.Children.Add(ui.Button("打开文件夹", () => OpenKnownUserFolder(targetPath)));
            body.Children.Add(actions);
            return ui.Card(body);
        }

        private void OpenKnownUserFolder(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                MessageBox.Show(window, "目录不存在或已移动：" + path, "无法打开文件夹");
                return;
            }
            OpenFolderPath(path);
        }

        private Border SpaceHogCard(SpaceHogItem item)
        {
            var body = new StackPanel();
            var top = new DockPanel();
            var size = ui.Text(item.Size, 16, ui.BlueInk, true);
            size.VerticalAlignment = VerticalAlignment.Center;
            size.Margin = new Thickness(12, 0, 0, 0);
            size.ToolTip = item.IsDirectory
                ? item.ExactSize + " · " + item.FileCount.ToString("N0") + " 个文件"
                : item.ExactSize;
            DockPanel.SetDock(size, Dock.Right);
            top.Children.Add(size);

            var titleRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            var pill = ui.Pill(item.CategoryLabel, item.BadgeTheme);
            pill.Margin = new Thickness(0, 0, 9, 0);
            pill.VerticalAlignment = VerticalAlignment.Center;
            titleRow.Children.Add(pill);
            var title = ui.Text(item.Name, 15, ui.Ink, true);
            title.VerticalAlignment = VerticalAlignment.Center;
            titleRow.Children.Add(title);
            top.Children.Add(titleRow);
            body.Children.Add(top);

            var pathText = "路径  " + item.Path + (item.IsDirectory ? "  ·  " + item.FileCount.ToString("N0") + " 个文件" : "");
            ui.LabelIn(body, pathText, 12, ui.Muted, new Thickness(0, 6, 0, 0));
            if (item.Category == SpaceHogCategory.VirtualDisk)
            {
                var allocation = ui.Text(item.AllocationLabel, 14, ui.BlueInk, true);
                allocation.Margin = new Thickness(0, 6, 0, 0);
                if (item.AllocatedBytes.HasValue) allocation.ToolTip = item.AllocatedBytes.Value.ToString("N0") + " 字节";
                body.Children.Add(allocation);
                if (String.IsNullOrEmpty(item.SuggestedCommand))
                    body.Children.Add(ui.Text("路径含特殊字符，已停用命令复制。", 12, ui.Muted));
            }
            if (item.SkippedLinks + item.SkippedErrors > 0)
            {
                ui.LabelIn(body, "统计时已跳过 " + item.SkippedLinks.ToString("N0") + " 处链接或云占位、"
                    + item.SkippedErrors.ToString("N0") + " 处无法读取位置。", 12, ui.Muted, new Thickness(0, 3, 0, 0));
            }

            ui.LabelIn(body, "安全处理建议：" + item.Advice, 13, ui.Ink, new Thickness(0, 8, 0, 0));

            if (item.Cache == null && !String.IsNullOrWhiteSpace(item.SuggestedCommand))
            {
                var cmdBox = new Border
                {
                    Background = ui.Brush("NavigationSurface"),
                    BorderBrush = ui.Line,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 6, 10, 6),
                    Margin = new Thickness(0, 8, 0, 0),
                    Child = new TextBlock
                    {
                        Text = "建议命令：" + item.SuggestedCommand,
                        FontFamily = new FontFamily("Consolas, Segoe UI"),
                        FontSize = 12,
                        Foreground = ui.Ink,
                        TextWrapping = TextWrapping.Wrap
                    }
                };
                body.Children.Add(cmdBox);
            }

            var actions = ui.Actions();
            var target = item;
            actions.Children.Add(ui.Button("打开所在文件夹", () => OpenDiagnosticLocation(target)));
            if (item.Cache == null && !String.IsNullOrWhiteSpace(item.SuggestedCommand))
                actions.Children.Add(ui.Button(item.Category == SpaceHogCategory.VirtualDisk ? "复制压缩命令" : "复制建议命令", () =>
                {
                    if (target.Category == SpaceHogCategory.VirtualDisk && !target.DiskStillMatches())
                    {
                        diagnosticsNotice = "虚拟磁盘已变化或无法复核，请重新诊断。未复制命令。";
                        Render();
                        return;
                    }
                    CopyDiagnosticCommand(target.SuggestedCommand);
                }));
            if (item.Cache != null)
                actions.Children.Add(ui.Button("前往缓存核对", () => Show(AnalysisPage, "包管理器缓存")));
            if (!String.IsNullOrWhiteSpace(item.EnvToolId))
                actions.Children.Add(ui.Button("前往环境变量迁移", () => JumpToDevCacheMigration(target.EnvToolId), available: NativeIdle));
            body.Children.Add(actions);

            return ui.Card(body);
        }

        private void StartDiagnosticsIfNeeded()
        {
            if (page == AnalysisPage && IsDiagnosticsTab && diagnosticsReport == null)
                StartDiagnostics();
        }

        private async void StartDiagnostics()
        {
            if (diagnosticsOperation != null || ScanVolume == null || cleaning || nativeApplying || win32Applying || devCacheApplying || duplicateDeleting || artifactDeleting) return;
            var targetDrive = scanDrive;
            var operation = new CancellationTokenSource();
            diagnosticsOperation = operation;
            diagnosticsNotice = "";
            if (diagnosticsReport != null)
                foreach (var item in diagnosticsReport.Items) { item.ReviewSelected = false; item.Review = null; }
            diagnosticsStatus = "正在只读检测常见空间大户…";
            Render();
            var progress = new Progress<string>(item =>
            {
                if (diagnosticsOperation != operation || operation.IsCancellationRequested) return;
                diagnosticsStatus = "正在只读检测  " + item + "…";
                if (diagnosticsStatusLabel != null) diagnosticsStatusLabel.Text = diagnosticsStatus;
            });
            try
            {
                var report = await Task.Run(() => inspectSpace(targetDrive, operation.Token, ((IProgress<string>)progress).Report));
                operation.Token.ThrowIfCancellationRequested();
                if (diagnosticsOperation != operation) return;
                diagnosticsReport = report;
                diagnosticsStatus = "";
            }
            catch (OperationCanceledException)
            {
                if (diagnosticsOperation == operation)
                    diagnosticsStatus = "只读诊断已取消。";
            }
            catch (Exception error)
            {
                if (diagnosticsOperation == operation)
                    diagnosticsStatus = "只读诊断未完成：" + error.Message;
            }
            finally
            {
                bool current = diagnosticsOperation == operation;
                if (current) diagnosticsOperation = null;
                operation.Dispose();
                if (current && !closed && page == AnalysisPage && IsDiagnosticsTab) Render();
            }
        }

        private void OpenDiagnosticLocation(SpaceHogItem item)
        {
            if (item == null || String.IsNullOrWhiteSpace(item.Path)) return;
            try
            {
                if (item.Category == SpaceHogCategory.VirtualDisk && !item.DiskStillMatches())
                    throw new IOException("虚拟磁盘已变化或无法复核，请重新诊断。");
                if (item.Cache != null && !FileIdentity.IsPlainDirectory(item.Path)) throw new IOException("缓存目录无法核实。");
                if (item.IsDirectory)
                {
                    OpenFolderPath(item.Path);
                }
                else
                {
                    var folder = Path.GetDirectoryName(item.Path);
                    if (File.Exists(item.Path))
                        OpenExplorer(item.Path, true);
                    else if (!String.IsNullOrEmpty(folder))
                        OpenExplorer(folder);
                }
            }
            catch (Exception error)
            {
                MessageBox.Show(window, error.Message, "无法打开文件夹");
            }
        }

        private void CopyDiagnosticCommand(string command)
        {
            if (String.IsNullOrWhiteSpace(command)) return;
            try
            {
                Clipboard.SetText(command);
                diagnosticsNotice = "已复制建议命令到剪贴板：" + command;
            }
            catch (ExternalException)
            {
                diagnosticsNotice = "剪贴板正被其他程序占用，请稍后重试复制：" + command;
            }
            if (!closed && page == AnalysisPage && IsDiagnosticsTab) Render();
        }
    }
}
