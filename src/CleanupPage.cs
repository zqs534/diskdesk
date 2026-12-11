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
        private readonly CleanupEngine cleanupEngine;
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
            if (cleanupOperation != null || scanOperation != null || migrationOperation != null || cleanup == null) return;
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
                var plan = await RunInSta(() => cleanupEngine.Prepare(chosen, operation.Token));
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
            Heading("清理预览", "核对文件清单，取消勾选想保留的文件。", Button("返回选择", () => Show("C 盘分析", "可清理项"), available: !cleaning));
            if (cleanupOperation != null || cleanupPlan == null)
            {
                var work = new StackPanel();
                cleanupProgress = Text(cleanupStatus, 14, BlueInk, true);
                AutomationProperties.SetLiveSetting(cleanupProgress, AutomationLiveSetting.Polite);
                work.Children.Add(cleanupProgress);
                if (cleaning || rehearsing)
                {
                    var actions = Actions();
                    actions.Children.Add(Button(cleaning ? "停止后续清理" : "取消预演", () =>
                    {
                        cleanupStatus = cleaning ? "正在停止后续清理…" : "正在取消预演…";
                        if (cleanupProgress != null) cleanupProgress.Text = cleanupStatus;
                        cleanupOperation.Cancel();
                    }));
                    work.Children.Add(actions);
                }
                content.Children.Add(Card(work));
                return;
            }

            var review = new StackPanel();
            review.Children.Add(Text("本次文件清单", 17, Ink, true));
            if (cleanupPlan.Excluded > 0)
                LabelIn(review, "核对时跳过 " + cleanupPlan.Excluded.ToString("N0") + " 项，原因包括文件占用、硬链接或回收站文件夹。", 12, Muted, new Thickness(0, 5, 0, 0));
            foreach (var note in cleanupPlan.Notes) LabelIn(review, note, 12, Muted, new Thickness(0, 5, 0, 0));
            if (cleanupChoices.Count == 0)
            {
                LabelIn(review, "当前所选类别没有可清理的普通文件。", 14, Muted, new Thickness(0, 12, 0, 0));
                content.Children.Add(Card(review));
                return;
            }
            var grid = Table(cleanupChoices, "文件", "Name", "来源", "Group", "文件大小", "Size", "位置", "Location");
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
            var summary = Text("", 16, Ink, true);
            controls.Children.Add(summary);
            LabelIn(controls, "仅预演会重新核对勾选的文件。确认清理会永久删除仍符合条件的勾选文件。", 13, Muted, new Thickness(0, 5, 0, 0));
            var actionsRow = new DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = false };
            var dryRun = Button("仅预演", StartRehearsal, primary: true);
            var confirm = Button("确认清理", StartCleanup);
            confirm.Background = BrushOf("#A52431");
            confirm.BorderBrush = confirm.Background;
            confirm.Foreground = White;
            confirm.Margin = new Thickness(0);
            DockPanel.SetDock(confirm, Dock.Right);
            actionsRow.Children.Add(dryRun);
            actionsRow.Children.Add(confirm);
            controls.Children.Add(actionsRow);
            content.Children.Add(Card(controls, Pale));

            var resultPanel = new StackPanel();
            var resultCard = Card(resultPanel);
            content.Children.Add(resultCard);
            if (rehearsal != null) AddRehearsalDetails(resultPanel, rehearsal);
            else if (rehearsalStatus == null) resultCard.Visibility = Visibility.Collapsed;
            else resultPanel.Children.Add(Text(rehearsalStatus, 13, BlueInk, true));
            content.Children.Add(Card(review));

            int count = cleanupChoices.Count(choice => choice.Picked);
            long bytes = cleanupChoices.Where(choice => choice.Picked).Sum(choice => choice.Bytes);
            Action update = () =>
            {
                summary.Text = "已勾选 " + count.ToString("N0") + " 个文件 · 逻辑大小 " + Units.Size(bytes);
                dryRun.IsEnabled = confirm.IsEnabled = count > 0;
            };
            foreach (var choice in cleanupChoices)
                choice.Changed = entry =>
                {
                    count += entry.Picked ? 1 : -1;
                    bytes += entry.Picked ? entry.Bytes : -entry.Bytes;
                    if (rehearsal != null)
                    {
                        rehearsal = null;
                        rehearsalStatus = "勾选已变化，可重新预演。";
                        resultPanel.Children.Clear();
                        resultPanel.Children.Add(Text(rehearsalStatus, 13, BlueInk, true));
                    }
                    update();
                };
            update();
        }

        private async void StartRehearsal()
        {
            if (cleanupPlan == null || cleanupChoices == null || cleanupOperation != null || scanOperation != null || migrationOperation != null) return;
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
                var result = await RunInSta(() => cleanupEngine.DryRun(plan, approved, operation.Token));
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
            LabelIn(panel, "记录仅在当前会话保留，最多 12 条。", 13, Muted, new Thickness(0, 0, 0, 8));
            if (rehearsalHistory.Count == 0)
            {
                panel.Children.Add(Text("暂无记录。在清理预览中点击「仅预演」后可在这里查看。", 14, Ink));
                return;
            }
            var runs = Table(rehearsalHistory, "完成时间", "CompletedAt", "勾选", "Selected", "通过", "Eligible", "跳过", "Skipped");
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

        private static void AddRehearsalDetails(StackPanel panel, CleanupRehearsal result)
        {
            panel.Children.Add(Text("预演完成 · 勾选 " + result.Selected.ToString("N0") + " 个，通过 " + result.Eligible.ToString("N0")
                + " 个，跳过 " + result.Skipped.ToString("N0") + " 个", 16, BlueInk, true));
            LabelIn(panel, "通过只读核对的文件逻辑大小  " + Value(result.EligibleBytes), 13, Ink, new Thickness(0, 6, 0, 0));
            LabelIn(panel, "本次只读核对未删除文件。实际清理时仍需验证文件占用和删除权限。", 12, Muted, new Thickness(0, 4, 0, 0));
            if (result.Details.Count == 0) return;
            LabelIn(panel, "跳过原因" + (result.Skipped > result.Details.Count ? " · 显示前 " + result.Details.Count + " 条" : ""),
                13, Ink, new Thickness(0, 10, 0, 0), true);
            panel.Children.Add(List(result.Details, 180));
        }

        private async void StartCleanup()
        {
            if (cleanupPlan == null || cleanupChoices == null || cleanupOperation != null || scanOperation != null || migrationOperation != null) return;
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
                cleanupOutcome = await RunInSta(() => cleanupEngine.Execute(plan, operation.Token,
                    (done, total) => ((IProgress<Tuple<int, int>>)progress).Report(Tuple.Create(done, total)), approved));
                cleanupStatus = "";
                cleanup = null;
                if (cleanupOutcome.Deleted > 0)
                    scanStatus = "清理后可重新扫描，更新目录和大文件的大小。";
                try
                {
                    var refreshed = await Task.Run(() => Tuple.Create(Inventory.Volumes(), cleanupEngine.Preview(CancellationToken.None)));
                    volumes = refreshed.Item1;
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
            Heading("清理结果", "核对本次删除和 C 盘可用空间变化。", Button("返回可清理项", () => Show("C 盘分析", "可清理项")));
            if (!String.IsNullOrEmpty(cleanupStatus)) AddNote(cleanupStatus);
            if (cleanupOutcome == null) return;
            var result = cleanupOutcome;
            var metric = new StackPanel();
            metric.Children.Add(Text("C 盘实际可用空间变化", 17, Ink, true));
            string change = "无法测量";
            string exact = null;
            if (result.FreeBefore.HasValue && result.FreeAfter.HasValue)
            {
                var delta = result.FreeAfter.Value - result.FreeBefore.Value;
                var sign = delta < 0 ? "−" : delta > 0 ? "+" : "";
                change = sign + Units.Size(Math.Abs(delta));
                exact = sign + Math.Abs(delta).ToString("N0") + " 字节";
            }
            var number = Text(change, 35, BlueInk, true);
            number.Margin = new Thickness(0, 9, 0, 3);
            number.ToolTip = exact;
            metric.Children.Add(number);
            if (result.FreeBefore.HasValue && result.FreeAfter.HasValue)
            {
                metric.Children.Add(Text("清理前  " + Value(result.FreeBefore.Value) + "\n清理后  " + Value(result.FreeAfter.Value), 13, Muted));
                LabelIn(metric, "取自 C 盘清理前后的实测净变化。同期写盘也会影响这个数字。", 12, Muted, new Thickness(0, 10, 0, 0));
            }
            var counts = new StackPanel();
            counts.Children.Add(Text(result.Cancelled ? "清理已停止" : "本次清理", 17, Ink, true));
            LabelIn(counts, "已删除  " + result.Deleted.ToString("N0") + " 个", 15, Ink, new Thickness(0, 8, 0, 0), true);
            counts.Children.Add(Text("已删除文件的逻辑大小  " + Units.Size(result.DeletedBytes), 13, Muted));
            LabelIn(counts, "已跳过  " + result.Skipped.ToString("N0") + " 个", 14, Ink, new Thickness(0, 8, 0, 0));
            if (result.NotProcessed > 0) counts.Children.Add(Text("停止后未处理  " + result.NotProcessed.ToString("N0") + " 个", 13, Muted));
            Pair(Card(metric), Card(counts));
            if (result.Details.Count != 0)
            {
                var details = new StackPanel();
                details.Children.Add(Text("跳过原因" + (result.Skipped > result.Details.Count ? " · 显示前 " + result.Details.Count + " 条" : ""), 17, Ink, true));
                details.Children.Add(List(result.Details, 280));
                content.Children.Add(Card(details));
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
            private bool picked = true;
            public CleanupChoice(CleanupFile file) { File = file; }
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
