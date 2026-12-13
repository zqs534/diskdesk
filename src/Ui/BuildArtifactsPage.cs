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
        private string artifactRoot = "";
        private int artifactMinStaleDays = 30;
        private string artifactCategoryFilter = BuildArtifactCleaner.AllCategories;
        private BuildArtifactScanResult artifactScan;
        private BuildArtifactDryRunResult artifactDryRun;
        private BuildArtifactDeleteOutcome artifactOutcome;
        private CancellationTokenSource artifactOperation;
        private bool artifactDeleting;
        private int artifactVisibleCount = 50;
        private string artifactStatus = "";
        private bool artifactStatusDanger;
        private TextBlock artifactProgressView;

        private sealed class StaleFilterChoice
        {
            public readonly string Label;
            public readonly int Days;

            public StaleFilterChoice(string label, int days)
            {
                Label = label;
                Days = days;
            }

            public override string ToString() { return Label; }
        }

        private static readonly StaleFilterChoice[] ArtifactStaleChoices = new[]
        {
            new StaleFilterChoice("全部项目", 0),
            new StaleFilterChoice("超过 7 天未活跃", 7),
            new StaleFilterChoice("超过 30 天未活跃（默认）", 30),
            new StaleFilterChoice("超过 90 天未活跃", 90)
        };

        private void BuildArtifactsView()
        {
            artifactProgressView = null;
            Heading("构建产物",
                "按项目特征文件精确识别开发构建与依赖产物（node_modules、dist、.next、.nuxt、target、bin、obj、build、.gradle、.venv、venv、__pycache__）。严禁触碰 .git 目录与重解析点/联接点，严格遵循 Fail-Closed 迁移保护。");

            var setup = new StackPanel();
            setup.Children.Add(ui.Text("选择开发工作区与陈旧筛选条件（扫描阶段 100% 只读）", 17, ui.Ink, true));
            var field = PathField(setup, "工作区根目录（如代码仓库合集目录）", artifactRoot,
                "请选择要查找开发构建产物的工作区文件夹", editable: NativeIdle);

            var results = new StackPanel();
            Action invalidateScan = () =>
            {
                if (artifactScan == null && artifactDryRun == null && artifactOutcome == null) return;
                artifactScan = null;
                artifactDryRun = null;
                artifactOutcome = null;
                artifactVisibleCount = 50;
                artifactCategoryFilter = BuildArtifactCleaner.AllCategories;
                results.Children.Clear();
                artifactStatusDanger = false;
                artifactStatus = "扫描目录已更改，请重新扫描。";
                artifactProgressView.Foreground = ui.BlueInk;
                artifactProgressView.Text = artifactStatus;
                artifactProgressView.Visibility = Visibility.Visible;
            };

            var staleCombo = new ComboBox
            {
                ItemsSource = ArtifactStaleChoices,
                SelectedItem = ArtifactStaleChoices.FirstOrDefault(c => c.Days == artifactMinStaleDays) ?? ArtifactStaleChoices[2],
                IsEnabled = NativeIdle,
                MinHeight = 36,
                MinWidth = 210
            };
            AutomationProperties.SetName(staleCombo, "项目陈旧天数筛选");
            staleCombo.SelectionChanged += (sender, args) =>
            {
                var chosen = staleCombo.SelectedItem as StaleFilterChoice;
                if (chosen == null || chosen.Days == artifactMinStaleDays) return;
                artifactMinStaleDays = chosen.Days;
                artifactVisibleCount = 50;
                artifactCategoryFilter = BuildArtifactCleaner.AllCategories;
                ClearHiddenArtifactSelections();
                artifactDryRun = null;
                Render();
            };
            var staleWrap = ui.WithLabel("陈旧项目筛选（依据项目根目录、特征文件、.git 及产物时间）", staleCombo);
            staleWrap.Margin = new Thickness(0, 10, 0, 0);
            setup.Children.Add(staleWrap);

            var startBtn = ui.Button("扫描构建产物", StartArtifactScan, primary: true,
                available: NativeIdle && !String.IsNullOrWhiteSpace(artifactRoot));
            field.TextChanged += (sender, args) =>
            {
                artifactRoot = field.Text.Trim();
                invalidateScan();
                startBtn.IsEnabled = NativeIdle && !String.IsNullOrWhiteSpace(artifactRoot);
            };

            var quickRow = ui.Actions();
            quickRow.Children.Add(startBtn);
            if (artifactOperation != null)
            {
                var activeOp = artifactOperation;
                quickRow.Children.Add(ui.Button(artifactDeleting ? "请求停止清理" : "取消扫描", () =>
                {
                    if (artifactOperation != activeOp) return;
                    try { activeOp.Cancel(); }
                    catch (ObjectDisposedException) { }
                }));
            }
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            AddPresetFolderButton(quickRow, "填入“source”", profile, "source", field);
            AddPresetFolderButton(quickRow, "填入“文档”", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), null, field);
            AddPresetFolderButton(quickRow, "填入“桌面”", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), null, field);
            setup.Children.Add(quickRow);

            var status = ui.Text(artifactStatus ?? "", 13, artifactStatusDanger ? ui.Brush("Danger") : ui.BlueInk, true);
            artifactProgressView = status;
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            status.Margin = new Thickness(0, 9, 0, 0);
            status.Visibility = String.IsNullOrEmpty(artifactStatus) ? Visibility.Collapsed : Visibility.Visible;
            setup.Children.Add(status);
            content.Children.Add(ui.Card(setup));

            content.Children.Add(results);
            if (artifactOutcome != null) results.Children.Add(BuildArtifactOutcomeCard(artifactOutcome));
            var preview = artifactDryRun == null ? null : BuildArtifactDryRunCard(artifactDryRun);
            if (preview != null) results.Children.Add(preview);
            if (artifactScan != null) results.Children.Add(BuildArtifactResultsCard(artifactScan, preview));
        }

        private List<BuildArtifactEntry> StaleFilteredArtifacts()
        {
            if (artifactScan == null) return new List<BuildArtifactEntry>();
            var refUtc = artifactScan.CompletedAtUtc == default(DateTime) ? DateTime.UtcNow : artifactScan.CompletedAtUtc;
            return artifactScan.Items
                .Where(item => BuildArtifactCleaner.MatchesStaleDays(item, artifactMinStaleDays, refUtc))
                .ToList();
        }

        private List<BuildArtifactEntry> VisibleFilteredArtifacts()
        {
            var staleMatches = StaleFilteredArtifacts();
            if (String.Equals(artifactCategoryFilter, BuildArtifactCleaner.AllCategories, StringComparison.Ordinal))
                return staleMatches;
            return staleMatches
                .Where(item => String.Equals(item.Category, artifactCategoryFilter, StringComparison.Ordinal))
                .ToList();
        }

        private void ClearHiddenArtifactSelections()
        {
            if (artifactScan == null) return;
            var allowed = new HashSet<BuildArtifactEntry>(VisibleFilteredArtifacts());
            foreach (var item in artifactScan.Items)
            {
                if (!allowed.Contains(item)) item.Selected = false;
            }
        }

        private void InvalidateArtifactPreview(Border preview)
        {
            if (artifactDryRun == null) return;
            artifactDryRun = null;
            if (preview != null) preview.Visibility = Visibility.Collapsed;
            artifactStatusDanger = false;
            artifactStatus = "勾选已更改，请重新预演以核对当前选择的构建产物。";
            artifactProgressView.Foreground = ui.BlueInk;
            artifactProgressView.Text = artifactStatus;
            artifactProgressView.Visibility = Visibility.Visible;
        }

        private Border BuildArtifactResultsCard(BuildArtifactScanResult scan, Border preview)
        {
            var panel = new StackPanel();
            panel.Children.Add(ui.Text("可清理开发构建产物（按占用体积降序）", 17, ui.Ink, true));
            ui.LabelIn(panel, "工作区 " + scan.Root + "  ·  共检出 " + scan.Items.Count.ToString("N0") +
                " 项产物（合计 " + Units.Size(scan.TotalBytes) + "）  ·  已扫描目录 " + scan.ScannedDirectories.ToString("N0") + " 个",
                13, ui.Ink, new Thickness(0, 5, 0, 0));
            ui.LabelIn(panel, "已安全跳过重解析点/云占位 " + scan.SkippedLinksOrCloud.ToString("N0") +
                " 处 · 跳过 .git/受保护目录 " + scan.SkippedProtected.ToString("N0") +
                " 处 · 无法读取 " + scan.SkippedErrors.ToString("N0") + " 处。",
                12, ui.Muted, new Thickness(0, 4, 0, 0));

            if (scan.Items.Count == 0)
            {
                ui.LabelIn(panel, "当前工作区内未检出带合法项目特征文件的构建或依赖产物。", 14, ui.Muted, new Thickness(0, 12, 0, 0));
                return ui.Card(panel);
            }

            var staleList = StaleFilteredArtifacts();
            if (staleList.Count == 0)
            {
                ui.LabelIn(panel, "按当前陈旧天数条件筛选后没有命中项目；可切换上方“项目陈旧天数筛选”查看全部项目。",
                    14, ui.Muted, new Thickness(0, 12, 0, 0));
                return ui.Card(panel);
            }

            var pillsRow = new WrapPanel { Margin = new Thickness(0, 10, 0, 2) };
            var allSelected = String.Equals(artifactCategoryFilter, BuildArtifactCleaner.AllCategories, StringComparison.Ordinal);
            var allPillBtn = ui.Button("全部 (" + staleList.Count + " · " + Units.Size(staleList.Sum(x => x.Bytes)) + ")", () =>
            {
                if (allSelected) return;
                artifactCategoryFilter = BuildArtifactCleaner.AllCategories;
                artifactVisibleCount = 50;
                ClearHiddenArtifactSelections();
                artifactDryRun = null;
                Render();
            }, primary: allSelected, available: NativeIdle);
            allPillBtn.Margin = new Thickness(0, 0, 6, 6);
            allPillBtn.Padding = new Thickness(11, 5, 11, 5);
            allPillBtn.MinHeight = 30;
            pillsRow.Children.Add(allPillBtn);

            var categoryGroups = staleList
                .GroupBy(item => item.Category)
                .OrderByDescending(group => group.Sum(item => item.Bytes))
                .ToList();
            foreach (var group in categoryGroups)
            {
                var catName = group.Key;
                bool active = String.Equals(artifactCategoryFilter, catName, StringComparison.Ordinal);
                var btn = ui.Button(catName + " (" + group.Count() + " · " + Units.Size(group.Sum(x => x.Bytes)) + ")", () =>
                {
                    if (active) return;
                    artifactCategoryFilter = catName;
                    artifactVisibleCount = 50;
                    ClearHiddenArtifactSelections();
                    artifactDryRun = null;
                    Render();
                }, primary: active, available: NativeIdle);
                btn.Margin = new Thickness(0, 0, 6, 6);
                btn.Padding = new Thickness(11, 5, 11, 5);
                btn.MinHeight = 30;
                pillsRow.Children.Add(btn);
            }
            panel.Children.Add(pillsRow);

            var filtered = VisibleFilteredArtifacts();
            int shownCount = Math.Min(artifactVisibleCount, filtered.Count);
            var visibleSlice = filtered.Take(shownCount).ToList();

            var selectedSummary = ui.Text("", 13, ui.BlueInk, true);
            selectedSummary.Margin = new Thickness(0, 6, 0, 0);
            panel.Children.Add(selectedSummary);

            var dryRunBtn = ui.Button("仅预演 (DryRun)", RunArtifactDryRun, available: false);
            var deleteBtn = ui.Button("确认删除所选产物", ExecuteArtifactCleanup, "DangerAction", available: false);
            var toolbar = ui.Actions();
            toolbar.Children.Add(ui.Button("全选可见项 (" + shownCount + ")", () =>
            {
                var visibleSet = new HashSet<BuildArtifactEntry>(visibleSlice);
                foreach (var item in scan.Items)
                    item.Selected = visibleSet.Contains(item);
                InvalidateArtifactPreview(preview);
                artifactOutcome = null;
                Render();
            }, available: NativeIdle && shownCount > 0));
            toolbar.Children.Add(ui.Button("清空勾选", () =>
            {
                foreach (var item in scan.Items)
                    item.Selected = false;
                InvalidateArtifactPreview(preview);
                Render();
            }, available: NativeIdle));
            toolbar.Children.Add(dryRunBtn);
            toolbar.Children.Add(deleteBtn);
            panel.Children.Add(toolbar);

            Action refreshSummary = () =>
            {
                if (artifactDryRun != null && !artifactDryRun.MatchesSelection(scan))
                    InvalidateArtifactPreview(preview);
                var selectedItems = scan.Items.Where(item => item.Selected).ToList();
                long selectedBytes = selectedItems.Sum(item => item.Bytes);
                selectedSummary.Text = "当前筛选命中 " + filtered.Count + " 项（已展示前 " + shownCount + " 项） · 已勾选 " +
                    selectedItems.Count + " 项 · 预计释放 " + Units.Size(selectedBytes);
                bool ready = NativeIdle && selectedItems.Count > 0;
                dryRunBtn.IsEnabled = ready;
                deleteBtn.IsEnabled = ready;
            };

            var refUtc = scan.CompletedAtUtc == default(DateTime) ? DateTime.UtcNow : scan.CompletedAtUtc;
            for (int i = 0; i < visibleSlice.Count; i++)
            {
                panel.Children.Add(BuildArtifactRow(visibleSlice[i], refUtc, refreshSummary));
            }
            if (filtered.Count > shownCount)
            {
                int remaining = filtered.Count - shownCount;
                int batch = Math.Min(50, remaining);
                ui.LabelIn(panel, "当前已展示占用最大的前 " + shownCount + " 项（共 " + filtered.Count + " 项，剩余 " + remaining + " 项未展开；“全选可见项”仅勾选上方已展示条目）。",
                    12, ui.Muted, new Thickness(0, 10, 0, 4));
                var moreActions = ui.Actions();
                moreActions.Children.Add(ui.Button("显示更多 +" + batch + " 项", () =>
                {
                    artifactVisibleCount += 50;
                    Render();
                }, available: NativeIdle));
                panel.Children.Add(moreActions);
            }

            refreshSummary();
            return ui.Card(panel);
        }

        private Border BuildArtifactRow(BuildArtifactEntry entry, DateTime refUtc, Action onSelectionChanged)
        {
            var box = new Border
            {
                Background = ui.Brush("NavigationSurface"),
                BorderBrush = ui.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 8, 0, 0)
            };
            var row = new DockPanel();
            var right = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            right.Children.Add(ui.Text(entry.Size + " · " + entry.FileCount.ToString("N0") + " 文件", 13, ui.BlueInk, true));
            var openBtn = ui.Button("打开项目", () => OpenFolderPath(entry.ProjectDir));
            openBtn.Padding = new Thickness(9, 3, 9, 3);
            openBtn.MinHeight = 26;
            openBtn.Margin = new Thickness(10, 0, 0, 0);
            right.Children.Add(openBtn);
            DockPanel.SetDock(right, Dock.Right);
            row.Children.Add(right);

            var item = entry;
            var check = new CheckBox
            {
                IsChecked = item.Selected,
                IsEnabled = NativeIdle,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            AutomationProperties.SetName(check, item.Path);
            DockPanel.SetDock(check, Dock.Left);
            check.Checked += (sender, args) =>
            {
                item.Selected = true;
                onSelectionChanged();
            };
            check.Unchecked += (sender, args) =>
            {
                item.Selected = false;
                onSelectionChanged();
            };
            row.Children.Add(check);

            var info = new StackPanel();
            var topLine = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            var pill = ui.Pill(item.Category, "BadgeInfo");
            pill.Margin = new Thickness(0, 0, 8, 0);
            pill.VerticalAlignment = VerticalAlignment.Center;
            topLine.Children.Add(pill);
            var title = ui.Text(item.Title, 13, ui.Ink, true);
            title.VerticalAlignment = VerticalAlignment.Center;
            topLine.Children.Add(title);
            info.Children.Add(topLine);

            int staleDays = BuildArtifactCleaner.StaleDays(item, refUtc);
            ui.LabelIn(info, "特征：" + item.MarkerFile + "  ·  最近活跃：" + item.LastActiveText +
                "（约 " + staleDays + " 天前）", 12, ui.Muted, new Thickness(0, 4, 0, 0));
            ui.LabelIn(info, item.Path, 11, ui.Muted, new Thickness(0, 2, 0, 0));
            row.Children.Add(info);

            box.Child = row;
            return box;
        }

        private Border BuildArtifactDryRunCard(BuildArtifactDryRunResult dry)
        {
            var body = new StackPanel();
            body.Children.Add(ui.Pill("只读演练结果", "BadgeInfo"));
            ui.LabelIn(body, "复核选中 " + dry.Selected + " 项产物 · 迁移保护与特征校验通过 " + dry.Eligible +
                " 项（预计可释放 " + Units.Size(dry.EligibleBytes) + "）· 跳过 " + dry.Skipped + " 项（未删任何文件）",
                14, ui.Ink, new Thickness(0, 8, 0, 0), true);
            if (dry.Details.Count > 0)
            {
                ui.LabelIn(body, "以下产物未通过复核，实际执行时会跳过：", 12, ui.Muted, new Thickness(0, 6, 0, 4));
                body.Children.Add(ui.List(dry.Details, 140));
            }
            return ui.Card(body);
        }

        private Border BuildArtifactOutcomeCard(BuildArtifactDeleteOutcome outcome)
        {
            var body = new StackPanel();
            body.Children.Add(ui.Pill(outcome.Cancelled ? "产物清理已停止" : "构建产物清理完成",
                outcome.Cancelled ? "BadgeWarning" : "BadgeSuccess"));
            ui.LabelIn(body, "已清理产物目录 " + outcome.DeletedItems + " 项（删除 " + outcome.DeletedFiles.ToString("N0") +
                " 个文件 / " + outcome.DeletedDirectories.ToString("N0") + " 个子目录，释放逻辑空间 " +
                Units.Size(outcome.DeletedBytes) + "）· 跳过产物项 " + outcome.SkippedItems +
                " 项 / 跳过受保护或被占用文件 " + outcome.SkippedFiles + " 个" +
                (outcome.NotProcessed > 0 ? " · 未处理 " + outcome.NotProcessed + " 项" : ""),
                14, ui.Ink, new Thickness(0, 8, 0, 0), true);
            if (outcome.FreeBefore.HasValue && outcome.FreeAfter.HasValue)
            {
                long delta = outcome.FreeAfter.Value - outcome.FreeBefore.Value;
                ui.LabelIn(body, "所在卷可用空间实测变化：" + (delta >= 0 ? "+" : "−") + Units.Size(Math.Abs(delta)),
                    12, ui.Muted, new Thickness(0, 4, 0, 0));
            }
            if (outcome.Details.Count > 0)
            {
                ui.LabelIn(body, "跳过或保留明细：", 12, ui.Muted, new Thickness(0, 6, 0, 4));
                body.Children.Add(ui.List(outcome.Details, 140));
            }
            return ui.Card(body);
        }

        private async void StartArtifactScan()
        {
            if (!NativeIdle || String.IsNullOrWhiteSpace(artifactRoot)) return;
            var target = artifactRoot;
            var operation = new CancellationTokenSource();
            artifactOperation = operation;
            artifactScan = null;
            artifactDryRun = null;
            artifactOutcome = null;
            artifactVisibleCount = 50;
            artifactCategoryFilter = BuildArtifactCleaner.AllCategories;
            artifactStatusDanger = false;
            artifactStatus = "正在核验目录安全性并扫描构建产物…";
            Render();

            var progress = new Progress<string>(line =>
            {
                if (artifactOperation != operation || operation.IsCancellationRequested) return;
                artifactStatusDanger = false;
                artifactStatus = line;
                if (page == "构建产物" && artifactProgressView != null)
                {
                    artifactProgressView.Foreground = ui.BlueInk;
                    artifactProgressView.Text = line;
                    artifactProgressView.Visibility = Visibility.Visible;
                }
            });

            try
            {
                var scanned = await Task.Run(() =>
                    BuildArtifactCleaner.Scan(target, operation.Token, ((IProgress<string>)progress).Report, protection: migrationProtection),
                    operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                if (artifactOperation != operation) return;
                artifactScan = scanned;
                artifactStatusDanger = false;
                artifactStatus = "扫描完成 · 共检出 " + scanned.Items.Count + " 项构建产物（合计 " + Units.Size(scanned.TotalBytes) + "）。";
            }
            catch (OperationCanceledException)
            {
                if (artifactOperation == operation)
                {
                    artifactStatusDanger = false;
                    artifactStatus = "构建产物扫描已取消。";
                }
            }
            catch (Exception error)
            {
                if (artifactOperation == operation)
                {
                    artifactStatusDanger = true;
                    artifactStatus = "无法开始扫描构建产物：" + error.Message;
                }
            }
            finally
            {
                if (artifactOperation == operation) artifactOperation = null;
                operation.Dispose();
                if (!closed && page == "构建产物") Render();
            }
        }

        private async void RunArtifactDryRun()
        {
            if (!NativeIdle || artifactScan == null) return;
            BuildArtifactPlan plan;
            try
            {
                var selected = artifactScan.Items.Where(item => item.Selected).ToList();
                plan = BuildArtifactCleaner.Prepare(artifactScan, selected);
            }
            catch (Exception error)
            {
                artifactStatusDanger = true;
                artifactStatus = "无法生成只读演练计划：" + error.Message;
                Render();
                return;
            }

            var operation = new CancellationTokenSource();
            artifactOperation = operation;
            artifactDryRun = null;
            artifactStatusDanger = false;
            artifactStatus = "正在只读复核迁移保护、项目特征与目录身份…";
            Render();
            try
            {
                var result = await Task.Run(() => BuildArtifactCleaner.DryRun(plan, operation.Token), operation.Token);
                if (artifactOperation != operation) return;
                artifactDryRun = result;
                artifactStatusDanger = false;
                artifactStatus = "只读演练完成（未删除任何文件）：通过 " + result.Eligible + " 项，跳过 " + result.Skipped + " 项。";
            }
            catch (OperationCanceledException)
            {
                if (artifactOperation == operation)
                {
                    artifactStatusDanger = false;
                    artifactStatus = "只读演练已取消。";
                }
            }
            catch (Exception error)
            {
                if (artifactOperation == operation)
                {
                    artifactStatusDanger = true;
                    artifactStatus = "只读演练失败：" + error.Message;
                }
            }
            finally
            {
                if (artifactOperation == operation) artifactOperation = null;
                operation.Dispose();
                if (!closed && page == "构建产物") Render();
            }
        }

        private async void ExecuteArtifactCleanup()
        {
            if (!NativeIdle || artifactScan == null) return;
            BuildArtifactPlan plan;
            try
            {
                var selected = artifactScan.Items.Where(item => item.Selected).ToList();
                plan = BuildArtifactCleaner.Prepare(artifactScan, selected);
            }
            catch (Exception error)
            {
                artifactStatusDanger = true;
                artifactStatus = "构建产物清理前置拦截：" + error.Message;
                Render();
                return;
            }

            var summary = "工作区目录：" + artifactScan.Root +
                "\n即将清理：" + plan.Items.Count + " 项开发构建/依赖产物" +
                "\n预计释放：" + Units.Size(plan.Bytes) +
                "\n\n安全约束：项目源码文件与 .git 目录不会被触碰；内部重解析点/联接点（如 npm/pnpm link）与多硬链接文件将自动跳过；删除前将再次核对迁移保护记录。";
            if (!ui.ConfirmCommand("确认删除所选构建产物", "将永久移除所选产物目录（不经过回收站），后续可通过包管理器或重新编译恢复。", summary, "确认安全删除"))
                return;

            var operation = new CancellationTokenSource();
            artifactOperation = operation;
            artifactDeleting = true;
            artifactDryRun = null;
            artifactOutcome = null;
            artifactStatusDanger = false;
            artifactStatus = "正在执行无穿透句柄级构建产物清理…";
            Render();

            var progress = new Progress<string>(line =>
            {
                if (artifactOperation != operation || operation.IsCancellationRequested) return;
                artifactStatusDanger = false;
                artifactStatus = line;
                if (page == "构建产物" && artifactProgressView != null)
                {
                    artifactProgressView.Foreground = ui.BlueInk;
                    artifactProgressView.Text = line;
                    artifactProgressView.Visibility = Visibility.Visible;
                }
            });

            try
            {
                var outcome = await Task.Run(() => BuildArtifactCleaner.Execute(plan, operation.Token, ((IProgress<string>)progress).Report));
                if (artifactOperation != operation) return;
                artifactOutcome = outcome;
                RemoveDeletedArtifactsFromScan(outcome);
                artifactStatusDanger = false;
                artifactStatus = outcome.Cancelled
                    ? "已停止清理：已删除 " + outcome.DeletedItems + " 项产物（" + outcome.DeletedFiles + " 个文件），未处理 " + outcome.NotProcessed + " 项。"
                    : "构建产物清理完成：已清理 " + outcome.DeletedItems + " 项（" + outcome.DeletedFiles + " 个文件），释放 " + Units.Size(outcome.DeletedBytes) + "。";
            }
            catch (OperationCanceledException)
            {
                if (artifactOperation == operation)
                {
                    artifactStatusDanger = false;
                    artifactStatus = "构建产物清理已取消。";
                }
            }
            catch (Exception error)
            {
                if (artifactOperation == operation)
                {
                    artifactStatusDanger = true;
                    artifactStatus = "构建产物清理已阻断或未完成：" + error.Message;
                }
            }
            finally
            {
                artifactDeleting = false;
                if (artifactOperation == operation) artifactOperation = null;
                operation.Dispose();
                if (!closed && page == "构建产物") Render();
            }
        }

        private void RemoveDeletedArtifactsFromScan(BuildArtifactDeleteOutcome outcome)
        {
            if (artifactScan == null) return;
            var removed = new HashSet<string>(outcome != null ? (IEnumerable<string>)outcome.DeletedItemPaths : new string[0],
                StringComparer.OrdinalIgnoreCase);
            artifactScan.Items.RemoveAll(item => removed.Contains(item.Path) || !System.IO.Directory.Exists(item.Path));
        }
    }
}
