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
        private bool artifactGroupView = true;
        private bool artifactKeepRustRelease = true;
        private BuildArtifactScanResult artifactScan;
        private BuildArtifactPlan artifactPlan;
        private BuildArtifactDryRunResult artifactDryRun;
        private BuildArtifactDeleteOutcome artifactOutcome;
        private CancellationTokenSource artifactOperation;
        private bool artifactDryRunning;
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
                "按项目特征文件精确识别开发构建与依赖产物（node_modules、dist、.next、.nuxt、target、bin、obj、build、.gradle、.venv、venv、__pycache__）。永久跳过 .git、.env 与 .ssh，禁止穿透联接点，严格遵循 Fail-Closed 迁移保护。");

            var setup = new StackPanel();
            setup.Children.Add(ui.Text("选择开发工作区与安全清理选项（扫描阶段 100% 只读）", 17, ui.Ink, true));
            var field = PathField(setup, "工作区根目录（如代码仓库合集目录）", artifactRoot,
                "请选择要查找开发构建产物的工作区文件夹", editable: NativeIdle);

            var results = new StackPanel();
            Action invalidateScan = () =>
            {
                if (artifactScan == null && artifactPlan == null && artifactDryRun == null && artifactOutcome == null) return;
                artifactScan = null;
                artifactPlan = null;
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
                MinWidth = 220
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
                artifactPlan = null;
                artifactDryRun = null;
                Render();
            };
            var staleWrap = ui.WithLabel("陈旧项目筛选（依据真实源码扩展名与 .git 活跃度）", staleCombo);
            staleWrap.Margin = new Thickness(0, 10, 0, 0);
            setup.Children.Add(staleWrap);

            var keepReleaseBox = new CheckBox
            {
                Content = "保留 Rust target\\release 与交叉编译 release 产物（仅清理 debug、incremental 等调试构建目录并按此扣减预估体积）",
                IsChecked = artifactKeepRustRelease,
                IsEnabled = NativeIdle,
                Margin = new Thickness(0, 10, 0, 0)
            };
            AutomationProperties.SetName(keepReleaseBox, "保留 Rust target/release 产物");
            keepReleaseBox.Checked += (sender, args) => OnKeepRustReleaseToggled(true);
            keepReleaseBox.Unchecked += (sender, args) => OnKeepRustReleaseToggled(false);
            setup.Children.Add(keepReleaseBox);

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
                quickRow.Children.Add(ui.Button(artifactDeleting ? "请求停止清理" : (artifactDryRunning ? "取消预演" : "取消扫描"), () =>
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
            var preview = artifactDryRun == null ? null : BuildArtifactDryRunCard(artifactDryRun, artifactPlan);
            if (preview != null) results.Children.Add(preview);
            if (artifactScan != null) results.Children.Add(BuildArtifactResultsCard(artifactScan, preview));
        }

        private void OnKeepRustReleaseToggled(bool nextValue)
        {
            if (artifactKeepRustRelease == nextValue) return;
            artifactKeepRustRelease = nextValue;
            if (artifactScan != null)
            {
                artifactScan.ApplyKeepRustRelease(nextValue);
                ClearHiddenArtifactSelections();
            }
            if (artifactPlan != null || artifactDryRun != null)
            {
                artifactPlan = null;
                artifactDryRun = null;
                artifactStatusDanger = false;
                artifactStatus = "Rust release 保留设置已更改，请重新预演以核对预计释放空间并锁定文件清单。";
            }
            Render();
        }

        private List<BuildArtifactEntry> StaleFilteredArtifacts()
        {
            if (artifactScan == null) return new List<BuildArtifactEntry>();
            var refUtc = artifactScan.CompletedAtUtc == default(DateTime) ? DateTime.UtcNow : artifactScan.CompletedAtUtc;
            return artifactScan.Items
                .Where(item => BuildArtifactCleaner.MatchesStaleDays(item, artifactMinStaleDays, refUtc))
                .ToList();
        }

        private List<BuildArtifactEntry> FilteredFlatArtifacts()
        {
            var staleMatches = StaleFilteredArtifacts();
            if (String.Equals(artifactCategoryFilter, BuildArtifactCleaner.AllCategories, StringComparison.Ordinal))
                return staleMatches;
            return staleMatches
                .Where(item => String.Equals(item.Category, artifactCategoryFilter, StringComparison.Ordinal))
                .ToList();
        }

        private List<BuildArtifactProjectGroup> FilteredProjectGroups()
        {
            return BuildArtifactCleaner.GroupByProject(FilteredFlatArtifacts());
        }

        private HashSet<BuildArtifactEntry> CurrentVisibleArtifactSet()
        {
            if (artifactScan == null) return new HashSet<BuildArtifactEntry>();
            if (artifactGroupView)
            {
                var groups = FilteredProjectGroups();
                return new HashSet<BuildArtifactEntry>(groups.Take(artifactVisibleCount).SelectMany(g => g.Artifacts));
            }
            return new HashSet<BuildArtifactEntry>(FilteredFlatArtifacts().Take(artifactVisibleCount));
        }

        private void ClearHiddenArtifactSelections()
        {
            if (artifactScan == null) return;
            var allowed = CurrentVisibleArtifactSet();
            foreach (var item in artifactScan.Items)
            {
                if (!allowed.Contains(item)) item.Selected = false;
            }
        }

        private void InvalidateArtifactPreview(Border preview)
        {
            if (artifactPlan == null && artifactDryRun == null) return;
            artifactPlan = null;
            artifactDryRun = null;
            if (preview != null) preview.Visibility = Visibility.Collapsed;
            artifactStatusDanger = false;
            artifactStatus = "勾选已更改，请重新预演以核对并锁定当前选择的文件清单。";
            artifactProgressView.Foreground = ui.BlueInk;
            artifactProgressView.Text = artifactStatus;
            artifactProgressView.Visibility = Visibility.Visible;
        }

        private Border BuildArtifactResultsCard(BuildArtifactScanResult scan, Border preview)
        {
            var panel = new StackPanel();
            panel.Children.Add(ui.Text("可清理开发构建产物（按占用体积降序）", 17, ui.Ink, true));
            ui.LabelIn(panel, "工作区 " + scan.Root + "  ·  共检出 " + scan.Projects.Count + " 个项目 / " +
                scan.Items.Count.ToString("N0") + " 项产物（可清理合计 " + Units.Size(scan.TotalBytes) + "）  ·  扫描目录 " +
                scan.ScannedDirectories.ToString("N0") + " 个",
                13, ui.Ink, new Thickness(0, 5, 0, 0));
            ui.LabelIn(panel, "已安全跳过重解析点/云占位 " + scan.SkippedLinksOrCloud.ToString("N0") +
                " 处 · 跳过 .git/.env/.ssh 及受保护目录 " + scan.SkippedProtected.ToString("N0") +
                " 处 · 无法读取 " + scan.SkippedErrors.ToString("N0") + " 处。",
                12, ui.Muted, new Thickness(0, 4, 0, 0));

            if (scan.Items.Count == 0)
            {
                ClearHiddenArtifactSelections();
                ui.LabelIn(panel, "当前工作区内未检出带合法项目特征文件及锚点校验的构建或依赖产物。", 14, ui.Muted, new Thickness(0, 12, 0, 0));
                return ui.Card(panel);
            }

            var staleList = StaleFilteredArtifacts();
            if (staleList.Count == 0)
            {
                ClearHiddenArtifactSelections();
                ui.LabelIn(panel, "按当前陈旧天数条件筛选后没有命中项目；可切换上方“陈旧项目筛选”查看全部项目。",
                    14, ui.Muted, new Thickness(0, 12, 0, 0));
                return ui.Card(panel);
            }

            var viewSwitchRow = new WrapPanel { Margin = new Thickness(0, 10, 0, 2) };
            var groupedBtn = ui.Button("项目聚合视图", () =>
            {
                if (artifactGroupView) return;
                artifactGroupView = true;
                artifactVisibleCount = 50;
                ClearHiddenArtifactSelections();
                artifactPlan = null;
                artifactDryRun = null;
                Render();
            }, primary: artifactGroupView, available: NativeIdle);
            groupedBtn.Padding = new Thickness(12, 5, 12, 5);
            groupedBtn.MinHeight = 32;
            groupedBtn.Margin = new Thickness(0, 0, 8, 6);
            var flatBtn = ui.Button("按体积列表", () =>
            {
                if (!artifactGroupView) return;
                artifactGroupView = false;
                artifactVisibleCount = 50;
                ClearHiddenArtifactSelections();
                artifactPlan = null;
                artifactDryRun = null;
                Render();
            }, primary: !artifactGroupView, available: NativeIdle);
            flatBtn.Padding = new Thickness(12, 5, 12, 5);
            flatBtn.MinHeight = 32;
            flatBtn.Margin = new Thickness(0, 0, 8, 6);
            viewSwitchRow.Children.Add(groupedBtn);
            viewSwitchRow.Children.Add(flatBtn);
            panel.Children.Add(viewSwitchRow);

            var pillsRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 2) };
            var allSelected = String.Equals(artifactCategoryFilter, BuildArtifactCleaner.AllCategories, StringComparison.Ordinal);
            var allPillBtn = ui.Button("全部 (" + staleList.Count + " · " + Units.Size(staleList.Sum(x => x.Bytes)) + ")", () =>
            {
                if (allSelected) return;
                artifactCategoryFilter = BuildArtifactCleaner.AllCategories;
                artifactVisibleCount = 50;
                ClearHiddenArtifactSelections();
                artifactPlan = null;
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
                    artifactPlan = null;
                    artifactDryRun = null;
                    Render();
                }, primary: active, available: NativeIdle);
                btn.Margin = new Thickness(0, 0, 6, 6);
                btn.Padding = new Thickness(11, 5, 11, 5);
                btn.MinHeight = 30;
                pillsRow.Children.Add(btn);
            }
            panel.Children.Add(pillsRow);

            var filteredFlat = FilteredFlatArtifacts();
            var filteredGroups = FilteredProjectGroups();
            int totalUnits = artifactGroupView ? filteredGroups.Count : filteredFlat.Count;
            int shownCount = Math.Min(artifactVisibleCount, totalUnits);
            var visibleArtifacts = artifactGroupView
                ? filteredGroups.Take(shownCount).SelectMany(g => g.Artifacts).ToList()
                : filteredFlat.Take(shownCount).ToList();

            var selectedSummary = ui.Text("", 13, ui.BlueInk, true);
            selectedSummary.Margin = new Thickness(0, 6, 0, 0);
            panel.Children.Add(selectedSummary);

            var dryRunBtn = ui.Button("仅预演 (DryRun)", RunArtifactDryRun, available: false);
            var deleteBtn = ui.Button("确认删除所选产物", ExecuteArtifactCleanup, "DangerAction", available: false);
            var toolbar = ui.Actions();
            var visibleSelectableCount = visibleArtifacts.Count(BuildArtifactCleaner.IsAutoSelectable);
            toolbar.Children.Add(ui.Button("全选可见项 (" + visibleSelectableCount + ")", () =>
            {
                BuildArtifactCleaner.ApplyDefaultSelection(scan.Items, visibleArtifacts);
                InvalidateArtifactPreview(preview);
                artifactOutcome = null;
                Render();
            }, available: NativeIdle && visibleSelectableCount > 0));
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
                bool hasValidPlan = artifactPlan != null && artifactDryRun != null &&
                    artifactDryRun.MatchesSelection(scan) && artifactPlan.KeepRustRelease == artifactKeepRustRelease;
                if (!hasValidPlan && (artifactPlan != null || artifactDryRun != null))
                    InvalidateArtifactPreview(preview);
                var selectedItems = scan.Items.Where(item => item.Selected).ToList();
                long selectedBytes = selectedItems.Sum(item => item.EffectiveBytes(artifactKeepRustRelease));
                selectedSummary.Text = (artifactGroupView
                    ? "项目视图命中 " + filteredGroups.Count + " 个项目（已展示前 " + shownCount + " 个项目 / " + visibleArtifacts.Count + " 项产物）"
                    : "列表视图命中 " + filteredFlat.Count + " 项（已展示前 " + shownCount + " 项）") +
                    " · 已勾选 " + selectedItems.Count + " 项 · 预计释放 " + Units.Size(selectedBytes) +
                    (selectedItems.Count > 0 && !hasValidPlan ? " · 请先点击「仅预演」锁定文件清单" : "");
                dryRunBtn.IsEnabled = NativeIdle && selectedItems.Count > 0;
                deleteBtn.IsEnabled = NativeIdle && hasValidPlan;
            };

            var refUtc = scan.CompletedAtUtc == default(DateTime) ? DateTime.UtcNow : scan.CompletedAtUtc;
            if (artifactGroupView)
            {
                var groupSlice = filteredGroups.Take(shownCount).ToList();
                for (int i = 0; i < groupSlice.Count; i++)
                {
                    panel.Children.Add(BuildArtifactProjectCard(groupSlice[i], refUtc, preview, refreshSummary));
                }
            }
            else
            {
                for (int i = 0; i < visibleArtifacts.Count; i++)
                {
                    panel.Children.Add(BuildArtifactRow(visibleArtifacts[i], refUtc, refreshSummary));
                }
            }

            if (totalUnits > shownCount)
            {
                int remaining = totalUnits - shownCount;
                int batch = Math.Min(50, remaining);
                ui.LabelIn(panel, "当前已展示前 " + shownCount + " " + (artifactGroupView ? "个项目" : "项") +
                    "（共 " + totalUnits + "，剩余 " + remaining + " 未展开；“全选可见项”仅勾选上方已展示条目）。",
                    12, ui.Muted, new Thickness(0, 10, 0, 4));
                var moreActions = ui.Actions();
                moreActions.Children.Add(ui.Button("显示更多 +" + batch + (artifactGroupView ? " 个项目" : " 项"), () =>
                {
                    artifactVisibleCount += 50;
                    Render();
                }, available: NativeIdle));
                panel.Children.Add(moreActions);
            }

            refreshSummary();
            return ui.Card(panel);
        }

        private Border BuildArtifactProjectCard(BuildArtifactProjectGroup group, DateTime refUtc, Border preview, Action onSelectionChanged)
        {
            var box = new Border
            {
                Background = ui.Brush("NavigationSurface"),
                BorderBrush = ui.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(13, 10, 13, 10),
                Margin = new Thickness(0, 10, 0, 0)
            };
            var stack = new StackPanel();

            var header = new DockPanel();
            var right = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            right.Children.Add(ui.Text(group.TotalSize + " · " + group.Artifacts.Count + " 项产物", 13, ui.BlueInk, true));
            var autoSelectableInGroup = group.Artifacts.Where(BuildArtifactCleaner.IsAutoSelectable).ToList();
            bool anyPicked = group.Artifacts.Any(a => a.Selected);
            bool allAutoPicked = autoSelectableInGroup.Count > 0 && autoSelectableInGroup.All(a => a.Selected);
            bool unselectMode = allAutoPicked || (autoSelectableInGroup.Count == 0 && anyPicked);
            var groupSelectBtn = ui.Button(unselectMode ? "取消本项目" : "全选本项目", () =>
            {
                if (unselectMode)
                {
                    foreach (var a in group.Artifacts) a.Selected = false;
                }
                else
                {
                    foreach (var a in autoSelectableInGroup) a.Selected = true;
                }
                InvalidateArtifactPreview(preview);
                artifactOutcome = null;
                Render();
            }, available: NativeIdle && (unselectMode || autoSelectableInGroup.Count > 0));
            groupSelectBtn.Padding = new Thickness(9, 3, 9, 3);
            groupSelectBtn.MinHeight = 26;
            groupSelectBtn.Margin = new Thickness(8, 0, 0, 0);
            right.Children.Add(groupSelectBtn);

            var openBtn = ui.Button("打开项目", () => OpenFolderPath(group.ProjectRoot));
            openBtn.Padding = new Thickness(9, 3, 9, 3);
            openBtn.MinHeight = 26;
            openBtn.Margin = new Thickness(6, 0, 0, 0);
            right.Children.Add(openBtn);

            DockPanel.SetDock(right, Dock.Right);
            header.Children.Add(right);

            var titleStack = new StackPanel();
            titleStack.Children.Add(ui.Text(group.ProjectName, 14, ui.Ink, true));
            int staleDays = BuildArtifactCleaner.StaleDays(group.Artifacts[0], refUtc);
            ui.LabelIn(titleStack, "最近源码/Git 活跃：" + group.LastActiveText + "（约 " + staleDays + " 天前） · " + group.ProjectRoot,
                11, ui.Muted, new Thickness(0, 2, 0, 0));
            header.Children.Add(titleStack);
            stack.Children.Add(header);

            foreach (var entry in group.Artifacts)
            {
                stack.Children.Add(BuildArtifactRow(entry, refUtc, onSelectionChanged, insideProjectCard: true));
            }

            box.Child = stack;
            return box;
        }

        private Border BuildArtifactRow(BuildArtifactEntry entry, DateTime refUtc, Action onSelectionChanged, bool insideProjectCard = false)
        {
            var box = new Border
            {
                Background = insideProjectCard ? ui.White : ui.Brush("NavigationSurface"),
                BorderBrush = ui.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(11, 8, 11, 8),
                Margin = new Thickness(0, insideProjectCard ? 6 : 8, 0, 0)
            };
            var row = new DockPanel();
            var right = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            right.Children.Add(ui.Text(entry.Size + " · " + entry.FileCount.ToString("N0") + " 文件", 13, ui.BlueInk, true));
            if (!insideProjectCard)
            {
                var openBtn = ui.Button("打开项目", () => OpenFolderPath(entry.ProjectRoot ?? entry.ProjectDir));
                openBtn.Padding = new Thickness(9, 3, 9, 3);
                openBtn.MinHeight = 26;
                openBtn.Margin = new Thickness(10, 0, 0, 0);
                right.Children.Add(openBtn);
            }
            DockPanel.SetDock(right, Dock.Right);
            row.Children.Add(right);

            var item = entry;
            if (!item.CanDelete) item.Selected = false;
            var check = new CheckBox
            {
                IsChecked = item.Selected,
                IsEnabled = NativeIdle && item.CanDelete,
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
            var titleText = insideProjectCard ? (item.RelativeArtifactPath ?? item.Name) : item.Title;
            var title = ui.Text(titleText, 13, ui.Ink, true);
            title.VerticalAlignment = VerticalAlignment.Center;
            topLine.Children.Add(title);
            if (!item.CanDelete)
            {
                var blockedPill = ui.Pill("受版本控制 · 不可删除", "BadgeDanger");
                blockedPill.Margin = new Thickness(8, 0, 0, 0);
                blockedPill.VerticalAlignment = VerticalAlignment.Center;
                topLine.Children.Add(blockedPill);
            }
            else if (item.RequiresManualReview)
            {
                var reviewPill = ui.Pill(item.ManualReviewNotice ?? "通用构建目录，请预演核对文件清单确认不含手写文件", "BadgeWarning");
                reviewPill.Margin = new Thickness(8, 0, 0, 0);
                reviewPill.VerticalAlignment = VerticalAlignment.Center;
                topLine.Children.Add(reviewPill);
            }
            if (artifactKeepRustRelease && item.HasRustRelease)
            {
                var relPill = ui.Pill("保留 release (" + item.RustReleaseSize + ")", "BadgeSuccess");
                relPill.Margin = new Thickness(8, 0, 0, 0);
                relPill.VerticalAlignment = VerticalAlignment.Center;
                topLine.Children.Add(relPill);
            }
            info.Children.Add(topLine);

            int staleDays = BuildArtifactCleaner.StaleDays(item, refUtc);
            ui.LabelIn(info, "特征：" + item.MarkerFile +
                (insideProjectCard ? "" : "  ·  最近活跃：" + item.LastActiveText + "（约 " + staleDays + " 天前）"),
                12, ui.Muted, new Thickness(0, 4, 0, 0));
            if (!item.CanDelete)
                ui.LabelIn(info, item.BlockReason, 12, ui.Brush("BadgeDangerText"), new Thickness(0, 2, 0, 0), true);
            ui.LabelIn(info, item.Path, 11, ui.Muted, new Thickness(0, 2, 0, 0));
            row.Children.Add(info);

            box.Child = row;
            return box;
        }

        private Border BuildArtifactDryRunCard(BuildArtifactDryRunResult dry, BuildArtifactPlan plan)
        {
            var body = new StackPanel();
            body.Children.Add(ui.Pill("只读演练结果", "BadgeInfo"));
            ui.LabelIn(body, "复核选中 " + dry.Selected + " 项产物 · 迁移保护与特征校验通过 " + dry.Eligible +
                " 项（预计可释放 " + Units.Size(dry.EligibleBytes) + "）· 跳过 " + dry.Skipped + " 项（未删任何文件）",
                14, ui.Ink, new Thickness(0, 8, 0, 0), true);
            if (dry.Details.Count > 0)
            {
                ui.LabelIn(body, "说明或跳过明细：", 12, ui.Muted, new Thickness(0, 6, 0, 4));
                body.Children.Add(ui.List(dry.Details, 120));
            }
            if (plan != null && plan.LockedFileCount > 0)
            {
                int extraCount;
                var previewLines = plan.LockedFilePreviewLines(50, out extraCount);
                ui.LabelIn(body, "待删锁定文件清单预览（按体积降序，共锁定 " + plan.LockedFileCount.ToString("N0") + " 个文件）：",
                    12, ui.Ink, new Thickness(0, 8, 0, 4), true);
                body.Children.Add(ui.List(previewLines, 180));
                if (extraCount > 0)
                {
                    ui.LabelIn(body, "另有 " + extraCount.ToString("N0") + " 个已锁定文件（执行时均按句柄身份复核后删除）。",
                        12, ui.Muted, new Thickness(0, 4, 0, 0));
                }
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
                (outcome.PreservedRustReleaseCount > 0 ? " · 已保留 Rust release " + outcome.PreservedRustReleaseCount + " 处" : "") +
                (outcome.NotProcessed > 0 ? " · 未处理 " + outcome.NotProcessed + " 项" : ""),
                14, ui.Ink, new Thickness(0, 8, 0, 0), true);
            if (!String.IsNullOrEmpty(outcome.AuditWarning))
                ui.LabelIn(body, outcome.AuditWarning, 12, ui.Brush("BadgeWarningText"), new Thickness(0, 6, 0, 0), true);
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
            bool keepRelease = artifactKeepRustRelease;
            var operation = new CancellationTokenSource();
            artifactOperation = operation;
            artifactScan = null;
            artifactPlan = null;
            artifactDryRun = null;
            artifactOutcome = null;
            artifactVisibleCount = 50;
            artifactCategoryFilter = BuildArtifactCleaner.AllCategories;
            artifactStatusDanger = false;
            artifactStatus = "正在核验目录安全性并向上溯源扫描构建产物…";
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
                    BuildArtifactCleaner.Scan(target, operation.Token, ((IProgress<string>)progress).Report,
                        protection: migrationProtection, keepRustRelease: keepRelease),
                    operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                if (artifactOperation != operation) return;
                artifactScan = scanned;
                artifactStatusDanger = false;
                artifactStatus = "扫描完成 · 共检出 " + scanned.Projects.Count + " 个项目 / " + scanned.Items.Count +
                    " 项构建产物（可清理合计 " + Units.Size(scanned.TotalBytes) + "）。";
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
            ClearHiddenArtifactSelections();
            var scanSnapshot = artifactScan;
            bool keepRelease = artifactKeepRustRelease;
            var selected = scanSnapshot.Items.Where(item => item.Selected).ToList();
            if (selected.Count == 0)
            {
                artifactStatusDanger = true;
                artifactStatus = "请至少勾选 1 个需要预演的构建产物目录。";
                Render();
                return;
            }

            var operation = new CancellationTokenSource();
            artifactOperation = operation;
            artifactDryRunning = true;
            artifactPlan = null;
            artifactDryRun = null;
            artifactStatusDanger = false;
            artifactStatus = "正在后台锁定待删文件清单并只读复核迁移保护、Git 索引与目录身份…";
            Render();
            try
            {
                BuildArtifactPlan preparedPlan = null;
                BuildArtifactDryRunResult result = null;
                await Task.Run(() =>
                {
                    preparedPlan = BuildArtifactCleaner.Prepare(scanSnapshot, selected, keepRelease, operation.Token);
                    result = BuildArtifactCleaner.DryRun(preparedPlan, operation.Token);
                }, operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                if (artifactOperation != operation) return;
                artifactPlan = preparedPlan;
                artifactDryRun = result;
                artifactStatusDanger = false;
                artifactStatus = "只读演练完成（未删除任何文件）：已锁定 " + preparedPlan.LockedFileCount.ToString("N0") +
                    " 个文件（预计释放 " + Units.Size(result.EligibleBytes) + "），通过 " + result.Eligible + " 项，跳过 " + result.Skipped + " 项。";
            }
            catch (OperationCanceledException)
            {
                if (artifactOperation == operation)
                {
                    artifactPlan = null;
                    artifactDryRun = null;
                    artifactStatusDanger = false;
                    artifactStatus = "只读演练已取消。";
                }
            }
            catch (Exception error)
            {
                if (artifactOperation == operation)
                {
                    artifactPlan = null;
                    artifactDryRun = null;
                    artifactStatusDanger = true;
                    artifactStatus = "只读演练失败：" + error.Message;
                }
            }
            finally
            {
                artifactDryRunning = false;
                if (artifactOperation == operation) artifactOperation = null;
                operation.Dispose();
                if (!closed && page == "构建产物") Render();
            }
        }

        private async void ExecuteArtifactCleanup()
        {
            if (!NativeIdle || artifactScan == null) return;
            ClearHiddenArtifactSelections();
            var plan = artifactPlan;
            bool planValid = plan != null && artifactDryRun != null &&
                artifactDryRun.MatchesSelection(artifactScan) && plan.KeepRustRelease == artifactKeepRustRelease;
            if (!planValid)
            {
                artifactPlan = null;
                artifactDryRun = null;
                artifactStatusDanger = true;
                artifactStatus = "请先点击「仅预演」锁定当前文件清单后再执行删除。";
                Render();
                return;
            }

            var summary = "工作区目录：" + artifactScan.Root +
                "\n即将清理：" + plan.Items.Count + " 项开发构建/依赖产物" +
                "\n已锁定文件：" + plan.LockedFileCount.ToString("N0") + " 个文件（总体积 " + Units.Size(plan.Bytes) + "）" +
                (plan.KeepRustRelease ? "\nRust 保护：已开启保留 target\\release 与交叉编译 release 产物" : "") +
                "\n\n安全约束：本次将严格仅删除已预演锁定的 " + plan.LockedFileCount.ToString("N0") + " 个文件，绝不删除预演后新建的文件；项目源码、.git、.env 与 .ssh 目录及文件、内部重解析点/联接点（如 npm/pnpm link）与多硬链接文件均会自动跳过。";
            if (!ui.ConfirmCommand("确认删除所选构建产物", "将永久移除预演已锁定的构建产物文件（不经过回收站），后续可通过包管理器或重新编译恢复。", summary, "确认安全删除"))
                return;

            artifactPlan = null;
            artifactDryRun = null;
            var operation = new CancellationTokenSource();
            artifactOperation = operation;
            artifactDeleting = true;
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
                var outcome = await Task.Run(() =>
                    BuildArtifactCleaner.Execute(plan, operation.Token, ((IProgress<string>)progress).Report, auditLog));
                if (artifactOperation != operation) return;
                artifactOutcome = outcome;
                RemoveDeletedArtifactsFromScan(outcome);
                artifactStatusDanger = false;
                artifactStatus = outcome.Cancelled
                    ? "已停止清理：已删除 " + outcome.DeletedItems + " 项产物（" + outcome.DeletedFiles + " 个文件），未处理 " + outcome.NotProcessed + " 项。"
                    : "构建产物清理完成：已清理 " + outcome.DeletedItems + " 项（" + outcome.DeletedFiles + " 个文件），释放 " + Units.Size(outcome.DeletedBytes) + "。";
                if (page == "清理审计") LoadCleanupAudit(render: false);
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
            var preserved = new HashSet<string>(outcome != null ? (IEnumerable<string>)outcome.PreservedItemPaths : new string[0],
                StringComparer.OrdinalIgnoreCase);
            artifactScan.Items.RemoveAll(item => removed.Contains(item.Path) || !System.IO.Directory.Exists(item.Path));
            foreach (var item in artifactScan.Items)
            {
                BuildArtifactRemainingSnapshot rem;
                if (outcome != null && outcome.RemainingItems.TryGetValue(item.Path, out rem))
                {
                    item.TotalBytesRaw = rem.TotalBytesRaw;
                    item.TotalFileCountRaw = rem.TotalFileCountRaw;
                    item.Bytes = rem.TotalBytesRaw;
                    item.FileCount = rem.TotalFileCountRaw;
                    item.DirectoryCount = rem.DirectoryCount;
                    item.RustReleaseExists = rem.HasRustRelease;
                    item.RustReleaseBytes = rem.RustReleaseBytes;
                    item.RustReleaseFileCount = rem.RustReleaseFileCount;
                    item.ApplyKeepRustRelease(artifactKeepRustRelease);
                    item.Selected = false;
                }
                else if (preserved.Contains(item.Path))
                {
                    item.TotalBytesRaw = item.RustReleaseBytes;
                    item.TotalFileCountRaw = item.RustReleaseFileCount;
                    item.Bytes = item.RustReleaseBytes;
                    item.FileCount = item.RustReleaseFileCount;
                    item.ApplyKeepRustRelease(artifactKeepRustRelease);
                    item.Selected = false;
                }
            }
            artifactScan.ApplyKeepRustRelease(artifactKeepRustRelease);
            ClearHiddenArtifactSelections();
        }
    }
}
