using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace DiskDesk
{
    internal sealed partial class Workspace
    {
        private string duplicateRoot = "";
        private long duplicateMinBytes = DuplicateFinder.DefaultMinBytes;
        private DuplicateScanResult duplicateScan;
        private DuplicateDryRunResult duplicateDryRun;
        private DuplicateDeleteOutcome duplicateOutcome;
        private CancellationTokenSource duplicateOperation;
        private bool duplicateDeleting;
        private int duplicateVisibleGroups = 50;
        private string duplicateStatus = "";
        private bool duplicateStatusDanger;
        private TextBlock duplicateProgressView;

        private sealed class ThresholdChoice
        {
            public readonly string Label;
            public readonly long Bytes;
            public ThresholdChoice(string label, long bytes)
            {
                Label = label;
                Bytes = bytes;
            }
            public override string ToString() { return Label; }
        }

        private static readonly ThresholdChoice[] DuplicateThresholds = new[]
        {
            new ThresholdChoice("≥ 1 MiB（默认）", 1L * 1024 * 1024),
            new ThresholdChoice("≥ 10 MiB", 10L * 1024 * 1024),
            new ThresholdChoice("≥ 50 MiB", 50L * 1024 * 1024),
            new ThresholdChoice("≥ 100 MiB", 100L * 1024 * 1024)
        };

        private void DuplicateFinderView()
        {
            duplicateProgressView = null;
            Heading("重复文件",
                "面向个人文件夹的三阶段查重（精确大小 → FileIdInfo 排除硬链接 → 首尾采样与全量 SHA-256），禁止扫描盘符根目录、Windows、Program Files、ProgramData 及 AppData。");

            var setup = new StackPanel();
            setup.Children.Add(ui.Text("选择扫描范围与阈值（100% 只读查重）", 17, ui.Ink, true));
            var field = PathField(setup, "个人数据目录（如下载、文档、照片或项目资料）", duplicateRoot,
                "请选择要查找重复文件的个人文件夹", editable: NativeIdle);

            var results = new StackPanel();
            Action invalidate = () =>
            {
                if (duplicateScan == null && duplicateDryRun == null && duplicateOutcome == null) return;
                duplicateScan = null;
                duplicateDryRun = null;
                duplicateOutcome = null;
                duplicateVisibleGroups = 50;
                results.Children.Clear();
                duplicateStatusDanger = false;
                duplicateStatus = "查重范围已更改，请重新扫描。";
                duplicateProgressView.Foreground = ui.BlueInk;
                duplicateProgressView.Text = duplicateStatus;
                duplicateProgressView.Visibility = Visibility.Visible;
            };
            var threshold = new ComboBox
            {
                ItemsSource = DuplicateThresholds,
                SelectedItem = DuplicateThresholds.FirstOrDefault(t => t.Bytes == duplicateMinBytes) ?? DuplicateThresholds[0],
                IsEnabled = NativeIdle,
                MinHeight = 36,
                MinWidth = 170
            };
            AutomationProperties.SetName(threshold, "最小文件阈值");
            threshold.SelectionChanged += (sender, args) =>
            {
                var chosen = threshold.SelectedItem as ThresholdChoice;
                if (chosen == null || chosen.Bytes == duplicateMinBytes) return;
                duplicateMinBytes = chosen.Bytes;
                invalidate();
            };
            var thresholdWrap = ui.WithLabel("最小文件阈值", threshold);
            thresholdWrap.Margin = new Thickness(0, 10, 0, 0);
            setup.Children.Add(thresholdWrap);

            var startBtn = ui.Button("开始查重", StartDuplicateScan, primary: true,
                available: NativeIdle && !String.IsNullOrWhiteSpace(duplicateRoot));
            field.TextChanged += (sender, args) =>
            {
                duplicateRoot = field.Text.Trim();
                invalidate();
                startBtn.IsEnabled = NativeIdle && !String.IsNullOrWhiteSpace(duplicateRoot);
            };

            var quickRow = ui.Actions();
            quickRow.Children.Add(startBtn);
            if (duplicateOperation != null)
            {
                var activeOp = duplicateOperation;
                quickRow.Children.Add(ui.Button(duplicateDeleting ? "请求停止删除" : "取消查重", () =>
                {
                    if (duplicateOperation != activeOp) return;
                    try { activeOp.Cancel(); }
                    catch (ObjectDisposedException) { }
                }));
            }
            AddPresetFolderButton(quickRow, "填入“下载”", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", field);
            AddPresetFolderButton(quickRow, "填入“文档”", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), null, field);
            AddPresetFolderButton(quickRow, "填入“图片”", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), null, field);
            setup.Children.Add(quickRow);

            var status = ui.Text(duplicateStatus ?? "", 13, duplicateStatusDanger ? ui.Brush("Danger") : ui.BlueInk, true);
            duplicateProgressView = status;
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            status.Margin = new Thickness(0, 9, 0, 0);
            status.Visibility = String.IsNullOrEmpty(duplicateStatus) ? Visibility.Collapsed : Visibility.Visible;
            setup.Children.Add(status);
            content.Children.Add(ui.Card(setup));

            content.Children.Add(results);
            if (duplicateOutcome != null) results.Children.Add(DuplicateOutcomeCard(duplicateOutcome));
            var preview = duplicateDryRun == null ? null : DuplicateDryRunCard(duplicateDryRun);
            if (preview != null) results.Children.Add(preview);
            if (duplicateScan != null) results.Children.Add(DuplicateResultsCard(duplicateScan, preview));
        }

        private void AddPresetFolderButton(WrapPanel row, string label, string basePath, string subFolder, TextBox field)
        {
            if (String.IsNullOrWhiteSpace(basePath)) return;
            var candidate = String.IsNullOrEmpty(subFolder) ? basePath : System.IO.Path.Combine(basePath, subFolder);
            if (!System.IO.Directory.Exists(candidate)) return;
            row.Children.Add(ui.Button(label, () => { field.Text = candidate; }, available: NativeIdle));
        }

        private void InvalidateDuplicatePreview(Border preview)
        {
            if (duplicateDryRun == null) return;
            duplicateDryRun = null;
            if (preview != null) preview.Visibility = Visibility.Collapsed;
            duplicateStatusDanger = false;
            duplicateStatus = "勾选已更改，请重新预演以核对当前选择。";
            duplicateProgressView.Foreground = ui.BlueInk;
            duplicateProgressView.Text = duplicateStatus;
            duplicateProgressView.Visibility = Visibility.Visible;
        }

        private Border DuplicateResultsCard(DuplicateScanResult scan, Border preview)
        {
            var panel = new StackPanel();
            panel.Children.Add(ui.Text("查重结果（按可释放空间降序）", 17, ui.Ink, true));
            ui.LabelIn(panel, "目录 " + scan.Root + "  ·  阈值 ≥ " + Units.Size(scan.MinBytes) +
                "  ·  扫描文件 " + scan.ScannedFiles.ToString("N0") + " 个  ·  检出 " + scan.Groups.Count +
                " 组重复（最多可释放 " + Units.TotalSize(scan.MaxReclaimableBytes) + "）",
                13, ui.Ink, new Thickness(0, 5, 0, 0));
            ui.LabelIn(panel, "已折叠同一物理文件的硬链接 " + scan.SkippedHardLinks.ToString("N0") +
                " 处 · 跳过重解析/云占位 " + scan.SkippedLinksOrCloud.ToString("N0") +
                " 处 · 跳过受保护子目录 " + scan.SkippedProtected.ToString("N0") +
                " 处 · 无法读取 " + scan.SkippedErrors.ToString("N0") + " 处。",
                12, ui.Muted, new Thickness(0, 4, 0, 0));

            if (scan.Groups.Count == 0)
            {
                ui.LabelIn(panel, "当前范围内未检出内容完全一致的重复文件。", 14, ui.Muted, new Thickness(0, 12, 0, 0));
                return ui.Card(panel);
            }

            var selectedSummary = ui.Text("", 13, ui.BlueInk, true);
            selectedSummary.Margin = new Thickness(0, 10, 0, 0);
            panel.Children.Add(selectedSummary);

            var guardWarning = ui.Text("警告：存在重复组未保留任何未勾选副本。每组至少必须保留 1 份副本，请取消至少 1 份勾选后才可执行演练或删除。",
                13, ui.Brush("Danger"), true);
            guardWarning.Margin = new Thickness(0, 5, 0, 0);
            panel.Children.Add(guardWarning);

            int shownCount = Math.Min(duplicateVisibleGroups, scan.Groups.Count);
            var dryRunBtn = ui.Button("仅预演 (DryRun)", RunDuplicateDryRun, available: false);
            var deleteBtn = ui.Button("确认删除所选副本", ExecuteDuplicateCleanup, "DangerAction", available: false);
            var toolbar = ui.Actions();
            toolbar.Children.Add(ui.Button("智能预选（留最早）", () =>
            {
                DuplicateFinder.ApplySmartSelection(scan, true, shownCount);
                InvalidateDuplicatePreview(preview);
                duplicateOutcome = null;
                Render();
            }, available: NativeIdle));
            toolbar.Children.Add(ui.Button("智能预选（留最短路径）", () =>
            {
                DuplicateFinder.ApplySmartSelection(scan, false, shownCount);
                InvalidateDuplicatePreview(preview);
                duplicateOutcome = null;
                Render();
            }, available: NativeIdle));
            toolbar.Children.Add(ui.Button("清空勾选", () =>
            {
                DuplicateFinder.ClearSelection(scan);
                InvalidateDuplicatePreview(preview);
                Render();
            }, available: NativeIdle));
            toolbar.Children.Add(dryRunBtn);
            toolbar.Children.Add(deleteBtn);
            panel.Children.Add(toolbar);

            Action refreshSelectionSummary = () =>
            {
                bool hasValidDryRun = duplicateDryRun != null && duplicateDryRun.MatchesSelection(scan);
                if (!hasValidDryRun && duplicateDryRun != null)
                    InvalidateDuplicatePreview(preview);
                int selectedCount = scan.SelectedCount;
                int selectedGroups = scan.Groups.Count(g => g.SelectedCount > 0);
                decimal selectedBytes = scan.SelectedBytes;
                bool hasEmptyKeepGroup = scan.Groups.Any(g => g.Entries.Count > 0 && g.KeptCount == 0);
                bool canExecute = hasValidDryRun && duplicateDryRun != null &&
                    duplicateDryRun.ExecutionPlan != null && duplicateDryRun.Eligible > 0;
                if (hasValidDryRun && duplicateDryRun != null)
                {
                    selectedSummary.Text = "当前已勾选 " + selectedGroups + " 组共 " + selectedCount +
                        " 个副本 · 预演锁定待删 " + duplicateDryRun.Eligible + " 个（预计释放 " +
                        Units.Size(duplicateDryRun.EligibleBytes) +
                        (duplicateDryRun.Skipped > 0 ? "，跳过 " + duplicateDryRun.Skipped + " 个" : "") + "）";
                }
                else
                {
                    selectedSummary.Text = "当前已勾选 " + selectedGroups + " 组共 " + selectedCount + " 个待删副本 · 预计释放 " + Units.TotalSize(selectedBytes) +
                        "（请先点击「仅预演」锁定通过校验的文件集合）";
                }
                guardWarning.Visibility = hasEmptyKeepGroup ? Visibility.Visible : Visibility.Collapsed;
                bool ready = NativeIdle && selectedCount > 0 && !hasEmptyKeepGroup;
                dryRunBtn.IsEnabled = ready;
                deleteBtn.IsEnabled = ready && canExecute;
            };

            for (int i = 0; i < shownCount; i++)
            {
                panel.Children.Add(DuplicateGroupBox(scan.Groups[i], i + 1, refreshSelectionSummary));
            }
            if (scan.Groups.Count > shownCount)
            {
                int remaining = scan.Groups.Count - shownCount;
                int batch = Math.Min(50, remaining);
                ui.LabelIn(panel, "当前已展示可释放空间最大的前 " + shownCount + " 组（共有 " + scan.Groups.Count + " 组，剩余 " + remaining + " 组未展开）。",
                    12, ui.Muted, new Thickness(0, 10, 0, 4));
                var moreActions = ui.Actions();
                moreActions.Children.Add(ui.Button("显示更多 +" + batch + " 组", () =>
                {
                    duplicateVisibleGroups += 50;
                    Render();
                }, available: NativeIdle));
                panel.Children.Add(moreActions);
            }

            refreshSelectionSummary();
            return ui.Card(panel);
        }

        private Border DuplicateGroupBox(DuplicateGroup group, int index, Action onSelectionChanged)
        {
            var box = new Border
            {
                Background = ui.Brush("NavigationSurface"),
                BorderBrush = ui.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 10, 0, 0)
            };
            var stack = new StackPanel();
            var header = new DockPanel();
            var statusLabel = ui.Text("", 12, ui.BlueInk, true);
            statusLabel.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(statusLabel, Dock.Right);
            header.Children.Add(statusLabel);

            header.Children.Add(ui.Text("第 " + index + " 组 · " + group.Count + " 份（单文件 " + group.FileSize +
                " · 最多可释放 " + group.ReclaimableSize + "） · SHA-256 " + group.ShortHash, 13, ui.Ink, true));
            stack.Children.Add(header);

            Action updateGroupHeader = () =>
            {
                statusLabel.Text = group.KeptCount == 0
                    ? "至少保留 1 份！"
                    : "勾选删 " + group.SelectedCount + " / 保留 " + group.KeptCount + " 份";
                statusLabel.Foreground = group.KeptCount == 0 ? ui.Brush("Danger") : ui.BlueInk;
            };
            updateGroupHeader();

            foreach (var entry in group.Entries)
            {
                var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
                var item = entry;
                var locate = ui.Button("定位", () => LocateDuplicatePath(item.Path));
                locate.Padding = new Thickness(9, 3, 9, 3);
                locate.MinHeight = 26;
                locate.Margin = new Thickness(8, 0, 0, 0);
                DockPanel.SetDock(locate, Dock.Right);
                row.Children.Add(locate);

                var check = new CheckBox
                {
                    IsChecked = item.Selected,
                    IsEnabled = item.CanDelete && NativeIdle,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 9, 0)
                };
                AutomationProperties.SetName(check, item.Path);
                DockPanel.SetDock(check, Dock.Left);
                check.Checked += (sender, args) =>
                {
                    item.Selected = true;
                    updateGroupHeader();
                    onSelectionChanged();
                };
                check.Unchecked += (sender, args) =>
                {
                    item.Selected = false;
                    updateGroupHeader();
                    onSelectionChanged();
                };
                row.Children.Add(check);

                var info = new StackPanel();
                var meta = item.Name + "  ·  " + item.Size + "  ·  修改于 " + item.ModifiedText +
                    (String.IsNullOrEmpty(item.Note) ? "" : "  ·  " + item.Note);
                info.Children.Add(ui.Text(meta, 12, ui.Ink, true));
                info.Children.Add(ui.Text(item.Path, 11, ui.Muted));
                row.Children.Add(info);
                stack.Children.Add(row);
            }

            box.Child = stack;
            return box;
        }

        private Border DuplicateDryRunCard(DuplicateDryRunResult dry)
        {
            var body = new StackPanel();
            body.Children.Add(ui.Pill("只读演练结果", "BadgeInfo"));
            ui.LabelIn(body, "复核选中 " + dry.Selected + " 个文件 · 句柄与 SHA-256 校验通过 " + dry.Eligible +
                " 个（预计可释放 " + Units.Size(dry.EligibleBytes) + "）· 跳过 " + dry.Skipped + " 个（未删任何文件）",
                14, ui.Ink, new Thickness(0, 8, 0, 0), true);
            if (dry.Details.Count > 0)
            {
                ui.LabelIn(body, "以下文件未通过校验或已被修改，实际执行时会跳过：", 12, ui.Muted, new Thickness(0, 6, 0, 4));
                body.Children.Add(ui.List(dry.Details, 140));
            }
            return ui.Card(body);
        }

        private Border DuplicateOutcomeCard(DuplicateDeleteOutcome outcome)
        {
            var body = new StackPanel();
            bool stopped = outcome.Cancelled || outcome.Failure != null;
            body.Children.Add(ui.Pill(stopped ? "去重已停止" : "安全去重完成", stopped ? "BadgeWarning" : "BadgeSuccess"));
            ui.LabelIn(body, "实际删除 " + outcome.Deleted + " 个重复副本，释放逻辑空间 " + Units.Size(outcome.DeletedBytes) +
                " · 跳过 " + outcome.Skipped + " 个" + (outcome.NotProcessed > 0 ? " · 未处理 " + outcome.NotProcessed + " 个" : ""),
                14, ui.Ink, new Thickness(0, 8, 0, 0), true);
            if (!String.IsNullOrEmpty(outcome.AuditWarning))
                ui.LabelIn(body, outcome.AuditWarning, 12, ui.Brush("BadgeWarningText"), new Thickness(0, 6, 0, 0), true);
            if (outcome.FreeBefore.HasValue && outcome.FreeAfter.HasValue)
            {
                long delta = outcome.FreeAfter.Value - outcome.FreeBefore.Value;
                ui.LabelIn(body, "所在卷可用空间实测变化：" + (delta >= 0 ? "+" : "−") + Units.Size(Units.UnsignedMagnitude(delta)),
                    12, ui.Muted, new Thickness(0, 4, 0, 0));
            }
            if (outcome.Details.Count > 0)
            {
                ui.LabelIn(body, "跳过原因明细：", 12, ui.Muted, new Thickness(0, 6, 0, 4));
                body.Children.Add(ui.List(outcome.Details, 140));
            }
            return ui.Card(body);
        }

        private async void StartDuplicateScan()
        {
            if (!NativeIdle || String.IsNullOrWhiteSpace(duplicateRoot)) return;
            var target = duplicateRoot;
            var threshold = duplicateMinBytes;
            var operation = new CancellationTokenSource();
            duplicateOperation = operation;
            duplicateScan = null;
            duplicateDryRun = null;
            duplicateOutcome = null;
            duplicateVisibleGroups = 50;
            duplicateStatusDanger = false;
            duplicateStatus = "正在核验目录安全性并开始三阶段查重…";
            Render();

            var progress = new Progress<string>(line =>
            {
                if (duplicateOperation != operation || operation.IsCancellationRequested) return;
                duplicateStatusDanger = false;
                duplicateStatus = line;
                if (page == "重复文件" && duplicateProgressView != null)
                {
                    duplicateProgressView.Foreground = ui.BlueInk;
                    duplicateProgressView.Text = line;
                    duplicateProgressView.Visibility = Visibility.Visible;
                }
            });

            try
            {
                var scanned = await Task.Run(() => DuplicateFinder.Scan(target, threshold, operation.Token, ((IProgress<string>)progress).Report, protection: migrationProtection), operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                if (duplicateOperation != operation) return;
                duplicateScan = scanned;
                duplicateStatusDanger = false;
                duplicateStatus = "查重完成 · 扫描 " + scanned.ScannedFiles.ToString("N0") + " 个文件，发现 " +
                    scanned.Groups.Count + " 组重复（最多可释放 " + Units.TotalSize(scanned.MaxReclaimableBytes) + "）。";
            }
            catch (OperationCanceledException)
            {
                if (duplicateOperation == operation)
                {
                    duplicateStatusDanger = false;
                    duplicateStatus = "重复文件扫描已取消。";
                }
            }
            catch (Exception error)
            {
                if (duplicateOperation == operation)
                {
                    duplicateStatusDanger = true;
                    duplicateStatus = "无法开始查重：" + error.Message;
                }
            }
            finally
            {
                if (duplicateOperation == operation) duplicateOperation = null;
                operation.Dispose();
                if (!closed) Render();
            }
        }

        private async void RunDuplicateDryRun()
        {
            if (!NativeIdle || duplicateScan == null) return;
            duplicateDryRun = null;
            DuplicatePlan plan;
            try
            {
                var selected = duplicateScan.Groups.SelectMany(g => g.Entries.Where(e => e.Selected)).ToList();
                plan = DuplicateFinder.Prepare(duplicateScan, selected);
            }
            catch (Exception error)
            {
                duplicateStatusDanger = true;
                duplicateStatus = "无法生成只读演练计划：" + error.Message;
                Render();
                return;
            }

            var operation = new CancellationTokenSource();
            duplicateOperation = operation;
            duplicateStatusDanger = false;
            duplicateStatus = "正在逐文件句柄校验与 SHA-256 只读演练…";
            Render();
            try
            {
                var result = await Task.Run(() => DuplicateFinder.DryRun(plan, operation.Token), operation.Token);
                if (duplicateOperation != operation) return;
                duplicateDryRun = result;
                duplicateStatusDanger = false;
                duplicateStatus = "只读演练完成（未删除文件）：通过 " + result.Eligible + " 个，跳过 " + result.Skipped + " 个。";
            }
            catch (OperationCanceledException)
            {
                if (duplicateOperation == operation)
                {
                    duplicateStatusDanger = false;
                    duplicateStatus = "只读演练已取消。";
                }
            }
            catch (Exception error)
            {
                if (duplicateOperation == operation)
                {
                    duplicateStatusDanger = true;
                    duplicateStatus = "只读演练失败：" + error.Message;
                }
            }
            finally
            {
                if (duplicateOperation == operation) duplicateOperation = null;
                operation.Dispose();
                if (!closed) Render();
            }
        }

        private async void ExecuteDuplicateCleanup()
        {
            if (!NativeIdle || duplicateScan == null) return;
            var dryRun = duplicateDryRun;
            bool validDryRun = dryRun != null && dryRun.MatchesSelection(duplicateScan) &&
                dryRun.ExecutionPlan != null && dryRun.Eligible > 0;
            if (!validDryRun)
            {
                duplicateDryRun = null;
                duplicateStatusDanger = true;
                duplicateStatus = "请先点击「仅预演 (DryRun)」锁定通过校验的文件集合后再执行删除。";
                Render();
                return;
            }

            var plan = dryRun.ExecutionPlan;
            int affectedGroups = plan.Files.Select(f => f.GroupHash).Distinct(StringComparer.Ordinal).Count();
            var summary = "扫描目录：" + duplicateScan.Root +
                "\n即将删除：" + affectedGroups + " 组共 " + plan.Files.Count + " 个预演通过的副本" +
                (dryRun.Skipped > 0 ? "（预演跳过的 " + dryRun.Skipped + " 个文件已排除）" : "") +
                "\n预计释放：" + Units.Size(plan.Bytes) +
                "\n\n每组须先锁定并核验至少一份未勾选副本，否则跳过整组。删除前会复核所选文件的身份和 SHA-256，内容或路径变化将自动跳过。";
            if (!ui.ConfirmCommand("确认永久删除所选重复副本", "文件将直接从磁盘移除（不经过回收站），请确认每组保留的文件符合预期。", summary, "确认安全删除"))
                return;

            var operation = new CancellationTokenSource();
            duplicateOperation = operation;
            duplicateDeleting = true;
            duplicateDryRun = null;
            duplicateOutcome = null;
            duplicateStatusDanger = false;
            duplicateStatus = "正在执行句柄级验证与安全去重删除…";
            Render();

            var progress = new Progress<string>(line =>
            {
                if (duplicateOperation != operation || operation.IsCancellationRequested) return;
                duplicateStatusDanger = false;
                duplicateStatus = line;
                if (page == "重复文件" && duplicateProgressView != null)
                {
                    duplicateProgressView.Foreground = ui.BlueInk;
                    duplicateProgressView.Text = line;
                    duplicateProgressView.Visibility = Visibility.Visible;
                }
            });

            try
            {
                var outcome = await Task.Run(() => DuplicateFinder.Execute(plan, operation.Token, ((IProgress<string>)progress).Report, auditLog));
                if (duplicateOperation != operation) return;
                duplicateOutcome = outcome;
                if (outcome != null && outcome.Deleted > 0)
                    InvalidateDriveScanCache(plan.Scan.DriveRoot);
                RemoveDeletedEntriesFromScan(plan, outcome);
                duplicateStatusDanger = outcome.Failure != null;
                duplicateStatus = outcome.Failure != null ? "去重已中断，已删除 " + outcome.Deleted + " 个文件。" + outcome.Failure : outcome.Cancelled
                    ? "已停止删除：已删除 " + outcome.Deleted + " 个，未处理 " + outcome.NotProcessed + " 个。"
                    : "安全去重完成：已删除 " + outcome.Deleted + " 个副本，释放 " + Units.Size(outcome.DeletedBytes) + "。";
            }
            catch (OperationCanceledException)
            {
                if (duplicateOperation == operation)
                {
                    duplicateStatusDanger = false;
                    duplicateStatus = "安全去重已取消。";
                }
            }
            catch (Exception error)
            {
                if (duplicateOperation == operation)
                {
                    duplicateStatusDanger = true;
                    duplicateStatus = "去重未完成：" + error.Message;
                }
            }
            finally
            {
                duplicateDeleting = false;
                if (duplicateOperation == operation) duplicateOperation = null;
                operation.Dispose();
                if (!closed) Render();
            }
        }

        private void RemoveDeletedEntriesFromScan(DuplicatePlan plan, DuplicateDeleteOutcome outcome)
        {
            if (duplicateScan == null) return;
            foreach (var group in duplicateScan.Groups.ToList())
            {
                group.Entries.RemoveAll(entry => !System.IO.File.Exists(entry.Path));
                if (group.Entries.Count < 2)
                    duplicateScan.Groups.Remove(group);
            }
        }

        private void LocateDuplicatePath(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) return;
            try
            {
                if (System.IO.File.Exists(path)) OpenExplorer(path, true);
                else
                {
                    var dir = System.IO.Path.GetDirectoryName(path);
                    if (!String.IsNullOrEmpty(dir)) OpenExplorer(dir);
                }
            }
            catch (Exception error)
            {
                MessageBox.Show(window, error.Message, "无法定位文件");
            }
        }
    }
}
