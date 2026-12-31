using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;

namespace DiskDesk
{
    internal sealed partial class Workspace
    {
        private CleanupEngine cleanupEngine;
        private CleanupPlan cleanupPlan;
        private List<CleanupChoice> cleanupChoices;
        private readonly List<CleanupRehearsal> rehearsalHistory = new List<CleanupRehearsal>();
        private CleanupRehearsal rehearsal;
        private string rehearsalStatus;
        private CleanupOutcome cleanupOutcome;
        private CancellationTokenSource cleanupOperation;
        private string cleanupStatus = "";
        private bool cleaning;
        private bool rehearsing;
        private bool closeAfterCleanup;
        private TextBlock cleanupProgress;

        private async void PrepareCleanup()
        {
            if (!NativeIdle || cleanup == null) return;
            var engine = cleanupEngine;
            var chosen = cleanup.Items.Where(item => item.Picked && item.Count > 0).Select(item => item.Id).ToArray();
            if (chosen.Length == 0) return;
            var operation = new CancellationTokenSource();
            cleanupOperation = operation;
            cleanupPlan = null;
            cleanupChoices = null;
            rehearsal = null;
            rehearsalStatus = null;
            cleanupStatus = "正在核对所选项目的文件清单…";
            Show("清理预览");
            try
            {
                var plan = await RunInSta(() => engine.Prepare(chosen, operation.Token, tempCleanupDays));
                operation.Token.ThrowIfCancellationRequested();
                cleanupPlan = plan;
                cleanupChoices = plan.Files.Select(file => new CleanupChoice(file)).ToList();
                cleanupStatus = "";
            }
            catch (OperationCanceledException) { cleanupStatus = "已取消清理预览。"; }
            catch (Exception error) { cleanupStatus = "无法生成清理预览：" + error.Message; }
            finally
            {
                cleanupOperation = null;
                operation.Dispose();
                if (!closed) Render();
            }
        }

        private void Confirm()
        {
            cleanupProgress = null;
            Heading("清理预览", "核对 " + ScanDriveName + "文件清单，取消勾选想保留的文件。", ui.Button("返回选择", () => Show(AnalysisPage, "可清理项"), available: !cleaning));
            if (cleanupOperation != null || cleanupPlan == null)
            {
                var work = new StackPanel();
                cleanupProgress = ui.Text(cleanupStatus, 14, ui.BlueInk, true);
                AutomationProperties.SetLiveSetting(cleanupProgress, AutomationLiveSetting.Polite);
                work.Children.Add(cleanupProgress);
                if (cleaning || rehearsing)
                {
                    var actions = ui.Actions();
                    actions.Children.Add(ui.Button(cleaning ? "停止后续清理" : "取消预演", () =>
                    {
                        cleanupStatus = cleaning ? "正在停止后续清理…" : "正在取消预演…";
                        if (cleanupProgress != null) cleanupProgress.Text = cleanupStatus;
                        cleanupOperation.Cancel();
                    }));
                    work.Children.Add(actions);
                }
                content.Children.Add(ui.Card(work));
                return;
            }

            var review = new StackPanel();
            review.Children.Add(ui.Text("本次文件清单", 17, ui.Ink, true));
            var groupSummary = String.Join(" · ", cleanupChoices
                .GroupBy(choice => choice.Group)
                .Select(group => group.Key + " " + group.Count().ToString("N0") + " 项（" + Units.Size(group.Sum(item => item.Bytes)) + "）"));
            if (!String.IsNullOrEmpty(groupSummary))
                ui.LabelIn(review, "包含来源：" + groupSummary, 12, ui.Muted, new Thickness(0, 4, 0, 0));
            if (cleanupPlan.Excluded > 0)
                ui.LabelIn(review, "核对时跳过 " + cleanupPlan.Excluded.ToString("N0") + " 项，原因包括文件占用、硬链接或回收站文件夹。", 12, ui.Muted, new Thickness(0, 5, 0, 0));
            foreach (var note in cleanupPlan.Notes) ui.LabelIn(review, note, 12, ui.Muted, new Thickness(0, 5, 0, 0));
            if (cleanupChoices.Count == 0)
            {
                ui.LabelIn(review, "当前所选类别没有可清理的普通文件。", 14, ui.Muted, new Thickness(0, 12, 0, 0));
                content.Children.Add(ui.Card(review));
                return;
            }
            var grid = ui.Table(cleanupChoices, "文件", "Name", "来源", "Group", "文件大小", "Size", "位置", "Location");
            grid.Margin = new Thickness(0, 10, 0, 0);
            var checkbox = new FrameworkElementFactory(typeof(CheckBox));
            checkbox.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            checkbox.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            checkbox.SetBinding(ToggleButton.IsCheckedProperty, new Binding("Picked") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
            checkbox.SetBinding(AutomationProperties.NameProperty, new Binding("Name"));
            grid.Columns.Insert(0, new DataGridTemplateColumn
            {
                Header = "删除", Width = new DataGridLength(58),
                CellTemplate = new DataTemplate { VisualTree = checkbox }
            });
            review.Children.Add(grid);

            var controls = new StackPanel();
            var summary = ui.Text("", 16, ui.Ink, true);
            controls.Children.Add(summary);
            ui.LabelIn(controls, "仅预演会重新核对勾选的项目。确认清理会永久删除仍符合条件的勾选项。", 13, ui.Muted, new Thickness(0, 5, 0, 0));
            if (cleanupChoices.Any(choice => choice.File.RequiresManualReview))
                ui.LabelIn(controls, "包含需人工核对项（如更新安装包），列表默认不勾选，请确认后再手动勾选。", 12, ui.Brush("BadgeWarningText"), new Thickness(0, 5, 0, 0), true);
            var actionsRow = new DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = false };
            var dryRun = ui.Button("仅预演", StartRehearsal, primary: true);
            var confirm = ui.Button("确认清理", StartCleanup, "DangerAction");
            confirm.Margin = new Thickness(0);
            DockPanel.SetDock(confirm, Dock.Right);
            actionsRow.Children.Add(dryRun);
            actionsRow.Children.Add(confirm);
            controls.Children.Add(actionsRow);
            content.Children.Add(ui.Card(controls, ui.Pale));

            var resultPanel = new StackPanel();
            var resultCard = ui.Card(resultPanel);
            content.Children.Add(resultCard);
            if (rehearsal != null) AddRehearsalDetails(resultPanel, rehearsal);
            else if (rehearsalStatus == null) resultCard.Visibility = Visibility.Collapsed;
            else resultPanel.Children.Add(ui.Text(rehearsalStatus, 13, ui.BlueInk, true));
            content.Children.Add(ui.Card(review));

            int count = cleanupChoices.Count(choice => choice.Picked);
            int dirCount = cleanupChoices.Count(choice => choice.Picked && choice.File.IsDirectory);
            long bytes = cleanupChoices.Where(choice => choice.Picked).Sum(choice => choice.Bytes);
            Action update = () =>
            {
                summary.Text = "已勾选 " + count.ToString("N0") + " 项" + (dirCount > 0 ? "（含 " + dirCount.ToString("N0") + " 个空目录）" : "") + " · 逻辑大小 " + Units.Size(bytes);
                dryRun.IsEnabled = confirm.IsEnabled = count > 0;
            };
            foreach (var choice in cleanupChoices)
                choice.Changed = entry =>
                {
                    count += entry.Picked ? 1 : -1;
                    if (entry.File.IsDirectory) dirCount += entry.Picked ? 1 : -1;
                    bytes += entry.Picked ? entry.Bytes : -entry.Bytes;
                    if (rehearsal != null)
                    {
                        rehearsal = null;
                        rehearsalStatus = "勾选已变化，可重新预演。";
                        resultPanel.Children.Clear();
                        resultPanel.Children.Add(ui.Text(rehearsalStatus, 13, ui.BlueInk, true));
                    }
                    update();
                };
            update();
        }

        private async void StartRehearsal()
        {
            if (cleanupPlan == null || cleanupChoices == null || !NativeIdle) return;
            var engine = cleanupEngine;
            var approved = cleanupChoices.Where(choice => choice.Picked).Select(choice => choice.File).ToArray();
            if (approved.Length == 0) return;
            var plan = cleanupPlan;
            var operation = new CancellationTokenSource();
            cleanupOperation = operation;
            rehearsing = true;
            rehearsal = null;
            rehearsalStatus = null;
            cleanupStatus = "正在只读核对勾选的文件…";
            Render();
            try
            {
                var result = await RunInSta(() => engine.DryRun(plan, approved, operation.Token));
                operation.Token.ThrowIfCancellationRequested();
                rehearsal = result;
                rehearsalHistory.Insert(0, result);
                if (rehearsalHistory.Count > 12) rehearsalHistory.RemoveAt(12);
            }
            catch (OperationCanceledException) { rehearsalStatus = "预演已取消。"; }
            catch (Exception error) { rehearsalStatus = "预演未完成 · " + error.Message; }
            finally
            {
                cleanupStatus = "";
                cleanupOperation = null;
                rehearsing = false;
                operation.Dispose();
                if (!closed) Render();
            }
        }

        private void RehearsalTab(StackPanel panel)
        {
            ui.LabelIn(panel, "记录仅在当前会话保留，最多 12 条。", 13, ui.Muted, new Thickness(0, 0, 0, 8));
            if (rehearsalHistory.Count == 0)
            {
                panel.Children.Add(ui.Text("暂无记录。在清理预览中点击「仅预演」后可在这里查看。", 14, ui.Ink));
                return;
            }
            var runs = ui.Table(rehearsalHistory, "完成时间", "CompletedAt", "卷", "Drive", "勾选", "Selected", "通过", "Eligible", "跳过", "Skipped");
            ((DataGridTextColumn)runs.Columns[0]).Binding.StringFormat = "yyyy-MM-dd HH:mm:ss";
            runs.Columns[0].Width = new DataGridLength(2, DataGridLengthUnitType.Star);
            var details = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
            runs.SelectionChanged += (sender, args) =>
            {
                details.Children.Clear();
                var selected = runs.SelectedItem as CleanupRehearsal;
                if (selected != null) AddRehearsalDetails(details, selected);
            };
            panel.Children.Add(runs);
            panel.Children.Add(details);
            runs.SelectedIndex = 0;
        }

        private void AddRehearsalDetails(StackPanel panel, CleanupRehearsal result)
        {
            panel.Children.Add(ui.Text("预演完成 · 勾选 " + result.Selected.ToString("N0") + " 个，通过 " + result.Eligible.ToString("N0")
                + " 个，跳过 " + result.Skipped.ToString("N0") + " 个", 16, ui.BlueInk, true));
            ui.LabelIn(panel, "通过只读核对的文件逻辑大小  " + Value(result.EligibleBytes), 13, ui.Ink, new Thickness(0, 6, 0, 0));
            ui.LabelIn(panel, "本次只读核对未删除文件。实际清理时仍需验证文件占用和删除权限。", 12, ui.Muted, new Thickness(0, 4, 0, 0));
            if (result.Details.Count == 0) return;
            ui.LabelIn(panel, "跳过原因" + (result.Skipped > result.Details.Count ? " · 显示前 " + result.Details.Count + " 条" : ""),
                13, ui.Ink, new Thickness(0, 10, 0, 0), true);
            panel.Children.Add(ui.List(result.Details, 180));
        }

        private async void StartCleanup()
        {
            if (cleanupPlan == null || cleanupChoices == null || !NativeIdle) return;
            var engine = cleanupEngine;
            var approved = cleanupChoices.Where(choice => choice.Picked).Select(choice => choice.File).ToArray();
            if (approved.Length == 0) return;
            var plan = cleanupPlan;
            cleanupPlan = null;
            cleanupChoices = null;
            var operation = new CancellationTokenSource();
            cleanupOperation = operation;
            cleaning = true;
            cleanupStatus = "正在重新核对并清理所选文件…";
            Render();
            var progress = new Progress<Tuple<int, int>>(value =>
            {
                if (cleanupOperation != operation || operation.IsCancellationRequested || cleanupOutcome != null) return;
                cleanupStatus = "已处理 " + value.Item1.ToString("N0") + " / " + value.Item2.ToString("N0") + " 个文件";
                if (cleanupProgress != null) cleanupProgress.Text = cleanupStatus;
            });
            cleanupOutcome = null;
            try
            {
                cleanupOutcome = await RunInSta(() => engine.Execute(plan, operation.Token,
                    (done, total) => ((IProgress<Tuple<int, int>>)progress).Report(Tuple.Create(done, total)), approved));
                cleanupStatus = "";
                cleanup = null;
                if (cleanupOutcome.Deleted > 0 || cleanupOutcome.DeletedDirectories > 0)
                {
                    InvalidateDriveScanCache(scanDrive);
                    scanStatus = "清理后可重新扫描，更新目录和大文件的大小。";
                }
                try
                {
                    var refreshed = await Task.Run(() => Tuple.Create(Inventory.Volumes(), engine.Preview(CancellationToken.None, tempCleanupDays)));
                    volumes = ValidVolumes(refreshed.Item1);
                    cleanup = refreshed.Item2;
                }
                catch (Exception) { cleanupStatus = "清理结果已记录。重新扫描可刷新容量与候选项。"; }
            }
            catch (Exception error) { cleanupStatus = "清理未完成：" + error.Message; }
            finally
            {
                cleanupOperation = null;
                operation.Dispose();
                cleaning = false;
                if (!closed)
                {
                    if (closeAfterCleanup && cleanupOutcome == null)
                    {
                        MessageBox.Show(window, cleanupStatus, "清理结果");
                        window.Close();
                    }
                    else
                    {
                        closeAfterCleanup = false;
                        Show("清理结果");
                    }
                }
            }
        }

        private void CleanupResult()
        {
            Heading("清理结果", "核对本次删除和 " + ScanDriveName + "可用空间变化。", ui.Button("返回可清理项", () => Show(AnalysisPage, "可清理项")));
            if (!String.IsNullOrEmpty(cleanupStatus)) AddNote(cleanupStatus);
            if (cleanupOutcome == null) return;
            var result = cleanupOutcome;
            var metric = new StackPanel();
            metric.Children.Add(ui.Text(ScanDriveName + "实际可用空间变化", 17, ui.Ink, true));
            string change = "无法测量";
            string exact = null;
            if (result.FreeBefore.HasValue && result.FreeAfter.HasValue)
            {
                var delta = result.FreeAfter.Value - result.FreeBefore.Value;
                var sign = delta < 0 ? "−" : delta > 0 ? "+" : "";
                var magnitude = Units.UnsignedMagnitude(delta);
                change = sign + Units.Size(magnitude);
                exact = sign + magnitude.ToString("N0") + " 字节";
            }
            var number = ui.Text(change, 35, ui.BlueInk, true);
            number.Margin = new Thickness(0, 9, 0, 3);
            number.ToolTip = exact;
            metric.Children.Add(number);
            if (result.FreeBefore.HasValue && result.FreeAfter.HasValue)
            {
                metric.Children.Add(ui.Text("清理前  " + Value(result.FreeBefore.Value) + "\n清理后  " + Value(result.FreeAfter.Value), 13, ui.Muted));
                ui.LabelIn(metric, "取自 " + ScanDriveName + "清理前后的实测净变化。同期写盘也会影响这个数字。", 12, ui.Muted, new Thickness(0, 10, 0, 0));
            }
            var counts = new StackPanel();
            string statusHeading = !String.IsNullOrEmpty(result.Failure) ? "清理已中断" : (result.Cancelled ? "清理已停止" : "本次清理");
            counts.Children.Add(ui.Text(statusHeading, 17, ui.Ink, true));
            if (!String.IsNullOrEmpty(result.Failure))
                ui.LabelIn(counts, "中止原因：" + result.Failure, 13, ui.Brush("Danger"), new Thickness(0, 6, 0, 0), true);
            ui.LabelIn(counts, "已删除  " + result.Deleted.ToString("N0") + " 个", 15, ui.Ink, new Thickness(0, 8, 0, 0), true);
            counts.Children.Add(ui.Text("已删除文件的逻辑大小  " + Units.Size(result.DeletedBytes), 13, ui.Muted));
            if (result.DeletedDirectories > 0)
                ui.LabelIn(counts, "同步移除空临时目录  " + result.DeletedDirectories.ToString("N0") + " 个", 13, ui.Muted, new Thickness(0, 4, 0, 0));
            ui.LabelIn(counts, "已跳过  " + result.Skipped.ToString("N0") + " 个", 14, ui.Ink, new Thickness(0, 8, 0, 0));
            if (result.NotProcessed > 0) counts.Children.Add(ui.Text("未处理文件  " + result.NotProcessed.ToString("N0") + " 个", 13, ui.Muted));
            if (result.NotProcessedDirectories > 0) counts.Children.Add(ui.Text("未处理目录  " + result.NotProcessedDirectories.ToString("N0") + " 个", 13, ui.Muted));
            if (!String.IsNullOrEmpty(result.AuditWarning))
                ui.LabelIn(counts, result.AuditWarning, 12, ui.Brush("BadgeWarningText"), new Thickness(0, 8, 0, 0), true);
            Pair(ui.Card(metric), ui.Card(counts));
            if (result.Details.Count != 0)
            {
                var details = new StackPanel();
                details.Children.Add(ui.Text("跳过原因" + (result.Skipped > result.Details.Count ? " · 显示前 " + result.Details.Count + " 条" : ""), 17, ui.Ink, true));
                details.Children.Add(ui.List(result.Details, 280));
                content.Children.Add(ui.Card(details));
            }
        }

        private void CancelCleanupBeforeClosing(object sender, CancelEventArgs args)
        {
            if (!cleaning || cleanupOperation == null) return;
            args.Cancel = true;
            closeAfterCleanup = true;
            cleanupStatus = "正在停止后续清理…";
            if (cleanupProgress != null) cleanupProgress.Text = cleanupStatus;
            cleanupOperation.Cancel();
        }

        private static string Value(long bytes) { return Units.Size(bytes) + "（" + bytes.ToString("N0") + " 字节）"; }

        private static Task<T> RunInSta<T>(Func<T> work)
        {
            var completion = new TaskCompletionSource<T>();
            var thread = new Thread(() =>
            {
                try { completion.SetResult(work()); }
                catch (OperationCanceledException) { completion.SetCanceled(); }
                catch (Exception error) { completion.SetException(error); }
            });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return completion.Task;
        }

        private sealed class CleanupChoice
        {
            public readonly CleanupFile File;
            public Action<CleanupChoice> Changed;
            private bool picked;
            public CleanupChoice(CleanupFile file)
            {
                File = file;
                picked = file != null && !file.RequiresManualReview;
            }
            public string Name { get { return File.Name; } }
            public string Location { get { return File.Location; } }
            public string Group { get { return File.Group; } }
            public string Size { get { return File.Size; } }
            public string ExactSize { get { return File.ExactSize; } }
            public long Bytes { get { return File.Bytes; } }
            public bool Picked
            {
                get { return picked; }
                set
                {
                    if (picked == value) return;
                    picked = value;
                    if (Changed != null) Changed(this);
                }
            }
        }
    }
}
