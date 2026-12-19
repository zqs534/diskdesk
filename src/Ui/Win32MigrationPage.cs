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
        private readonly Func<CancellationToken, IReadOnlyList<InstalledApp>> readWin32Apps;
        private readonly Win32Migration win32Migration;
        private IReadOnlyList<Win32MigrationReceipt> win32Receipts;
        private Guid? selectedReceiptId;
        private Win32BackupCleanupPlan win32CleanupPlan;
        private bool win32Applying;
        private TextBlock win32StatusView;
        private IReadOnlyList<Win32Choice> win32Apps;
        private Win32Choice selectedWin32App;
        private Win32MigrationPlan win32Plan;
        private CancellationTokenSource win32Operation;
        private string win32Source = "", win32Target = "", win32Status;

        private Border Win32MigrationCard()
        {
            var panel = new StackPanel();
            panel.Children.Add(ui.Text("Win32 软件迁移", 17, ui.Ink, true));
            ui.LabelIn(panel, "先预览和校验。实际迁移保留原安装路径及回滚副本。", 13, ui.Muted, new Thickness(0, 5, 0, 0));
            var actions = ui.Actions();
            actions.Children.Add(ui.Button("读取 Win32 软件", LoadWin32Apps, primary: win32Apps == null, available: NativeIdle));
            actions.Children.Add(ui.Button(win32Receipts == null ? "迁移历史" : "刷新迁移历史", LoadWin32Receipts, available: NativeIdle));
            if (win32Operation != null)
            {
                var operation = win32Operation;
                actions.Children.Add(ui.Button(win32Applying ? "请求停止 Win32 操作" : "取消 Win32 检查", () => operation.Cancel()));
            }
            panel.Children.Add(actions);
            var status = ui.Text(win32Status ?? "", 13, ui.BlueInk, true);
            win32StatusView = status;
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            status.Margin = new Thickness(0, 7, 0, 0);
            status.Visibility = String.IsNullOrEmpty(win32Status) ? Visibility.Collapsed : Visibility.Visible;
            panel.Children.Add(status);
            AddRecoveryOptions(panel);
            if (win32Apps == null || win32Apps.Count == 0) return ui.Card(panel);

            var software = new ComboBox
            {
                ItemsSource = win32Apps, SelectedItem = selectedWin32App, IsEnabled = NativeIdle,
                MinHeight = 36, Margin = new Thickness(0, 4, 0, 0)
            };
            ui.LabelIn(panel, "已安装的 Win32 软件", 13, ui.Ink, new Thickness(0, 9, 0, 0), true);
            AutomationProperties.SetName(software, "已安装的 Win32 软件");
            panel.Children.Add(software);
            if (selectedWin32App == null)
            {
                software.SelectionChanged += (sender, args) => SelectWin32App(software.SelectedItem as Win32Choice);
                return ui.Card(panel);
            }

            var app = selectedWin32App.App;
            bool manual = String.IsNullOrWhiteSpace(app.Location);
            ui.LabelIn(panel, manual ? "该安装登记没有提供目录，可手动选择软件专用文件夹。" : "安装登记目录  " + app.Location,
                13, ui.Muted, new Thickness(0, 8, 0, 0));
            TextBox source = manual ? PathField(panel, "Win32 安装目录", win32Source, "请选择软件的专用安装目录", NativeIdle) : null;
            var target = PathField(panel, "Win32 目标父目录", win32Target, "请选择目标父目录", NativeIdle);
            var controls = ui.Actions();
            var previewButton = ui.Button("生成 Win32 预览", PrepareWin32, primary: true, available: CanPrepareWin32());
            controls.Children.Add(previewButton);
            panel.Children.Add(controls);
            var preview = new StackPanel();
            panel.Children.Add(preview);
            if (win32Plan != null)
            {
                ui.LabelIn(preview, "安装目录  " + win32Plan.Source + "\n拟迁移到  " + win32Plan.Destination, 13, ui.Ink, new Thickness(0, 10, 0, 5));
                ui.LabelIn(preview, "预览到 " + win32Plan.FileCount.ToString("N0") + " 个文件和 " + win32Plan.DirectoryCount.ToString("N0")
                    + " 个子目录 · " + Units.Size(win32Plan.Bytes) + " · 目标可用 " + Units.Size(win32Plan.Available), 13, ui.Ink, new Thickness(0, 0, 0, 5), true);
                ui.LabelIn(preview, win32Plan.Block ?? "校验会对比文件的 SHA-256。服务、驱动、许可证和路径依赖需另行验证。",
                    12, ui.Muted, new Thickness(0, 0, 0, 8));
                var validate = ui.Button("校验 Win32 预览", ValidateWin32, available: NativeIdle && win32Plan.Block == null);
                validate.HorizontalAlignment = HorizontalAlignment.Left;
                preview.Children.Add(validate);
                var block = win32Migration.ExecutionBlock(win32Plan);
                if (block != null && win32Plan.Block == null)
                    ui.LabelIn(preview, block, 12, ui.Muted, new Thickness(0, 8, 0, 0));
                if (block == null)
                {
                    var apply = ui.Button("执行 Win32 迁移", StartWin32Migration, "DangerAction", available: NativeIdle);
                    apply.HorizontalAlignment = HorizontalAlignment.Left;
                    apply.Margin = new Thickness(0, 8, 0, 0);
                    preview.Children.Add(apply);
                }
            }
            software.SelectionChanged += (sender, args) => SelectWin32App(software.SelectedItem as Win32Choice);
            Action pathsChanged = () =>
            {
                win32Source = source == null ? "" : source.Text;
                win32Target = target.Text;
                win32Plan = null;
                win32Status = null;
                preview.Visibility = status.Visibility = Visibility.Collapsed;
                previewButton.IsEnabled = CanPrepareWin32();
            };
            if (source != null) source.TextChanged += (sender, args) => pathsChanged();
            target.TextChanged += (sender, args) => pathsChanged();
            return ui.Card(panel);
        }

        private void AddRecoveryOptions(StackPanel panel)
        {
            if (win32Receipts == null) return;
            ui.LabelIn(panel, "迁移历史", 14, ui.Ink, new Thickness(0, 12, 0, 4), true);
            if (win32Receipts.Count == 0)
            {
                panel.Children.Add(ui.Text("暂无 Win32 迁移记录。", 13, ui.Muted));
                return;
            }
            var item = win32Receipts.FirstOrDefault(record => record.Id == selectedReceiptId) ?? win32Receipts[0];
            var history = ui.Table(win32Receipts, "软件名", "Name", "原路径", "Source", "新路径", "Destination",
                "当前状态", "Status", "回滚", "RollbackLabel");
            history.MaxHeight = 212;
            history.IsEnabled = NativeIdle;
            history.SelectedItem = item;
            AutomationProperties.SetName(history, "Win32 迁移历史");
            panel.Children.Add(history);
            var details = ui.Text("", 13, ui.Ink);
            details.Margin = new Thickness(0, 8, 0, 0);
            panel.Children.Add(details);
            var actions = ui.Actions();
            var rollback = ui.Button("回滚 Win32 迁移", () => RollbackWin32(history.SelectedItem as Win32MigrationReceipt),
                "DangerAction", available: NativeIdle && item.CanRollback);
            actions.Children.Add(rollback);
            var cleanup = ui.Button("清理回滚副本", () => PrepareWin32BackupCleanup(history.SelectedItem as Win32MigrationReceipt));
            actions.Children.Add(cleanup);
            panel.Children.Add(actions);
            var preview = new StackPanel();
            panel.Children.Add(preview);
            Action updateSelection = () =>
            {
                var selection = history.SelectedItem as Win32MigrationReceipt;
                rollback.IsEnabled = NativeIdle && selection != null && selection.CanRollback;
                cleanup.IsEnabled = NativeIdle && selection != null && selection.CanClean;
                if (selection == null)
                {
                    details.Text = "";
                    preview.Children.Clear();
                    return;
                }
                selectedReceiptId = selection.Id;
                details.Text = selection.Name + " · " + selection.Status + " · " + selection.RollbackLabel
                    + "\n原路径  " + selection.Source + "\n新路径  " + selection.Destination;
                RenderWin32BackupPreview(preview, selection);
            };
            updateSelection();
            history.SelectionChanged += (sender, args) =>
            {
                win32CleanupPlan = null;
                updateSelection();
            };
        }

        private void RenderWin32BackupPreview(StackPanel panel, Win32MigrationReceipt item)
        {
            panel.Children.Clear();
            if (item.CleanupStarted && item.CanClean)
                ui.LabelIn(panel, "此副本的永久清理已开始。剩余内容可重新预览后继续清理。", 13, ui.Muted, new Thickness(0, 8, 0, 0));
            var plan = win32CleanupPlan;
            if (plan == null || plan.Receipt.Id != item.Id) return;
            ui.LabelIn(panel, "回滚副本清理预览", 15, ui.Ink, new Thickness(0, 12, 0, 4), true);
            panel.Children.Add(ui.Text(plan.Folder, 13, ui.Muted));
            ui.LabelIn(panel, plan.FileCount.ToString("N0") + " 个文件 · 预计可释放 " + Value(plan.AllocatedBytes),
                14, ui.BlueInk, new Thickness(0, 7, 0, 4), true);
            panel.Children.Add(ui.Text("估算按文件分配大小汇总。卷的实际可用空间也会受同期读写影响。", 12, ui.Muted));
            var grid = ui.Table(plan.Entries, "相对路径", "Relative", "类型", "Kind", "分配大小", "Size");
            grid.Margin = new Thickness(0, 8, 0, 0);
            grid.Columns[0].Width = new DataGridLength(3, DataGridLengthUnitType.Star);
            panel.Children.Add(grid);
            var actions = ui.Actions();
            actions.Children.Add(ui.Button("确认永久删除副本", StartWin32BackupCleanup, "DangerAction", available: NativeIdle));
            panel.Children.Add(actions);
        }

        private async void PrepareWin32BackupCleanup(Win32MigrationReceipt receipt)
        {
            if (!NativeIdle || receipt == null) return;
            if (!ui.ConfirmCommand("确认软件可用", "请先在新位置打开软件并核对需要保留的数据。确认后只生成副本清单。",
                "软件\n" + receipt.Name + "\n\n新位置\n" + receipt.Destination, "已验证可用，预览清理", danger: false)) return;
            win32CleanupPlan = null;
            selectedReceiptId = receipt.Id;
            await RunWin32Check("正在读取回滚副本的文件清单和分配大小…", async token =>
            {
                win32CleanupPlan = await Task.Run(() => win32Migration.PreviewBackupCleanup(receipt, readWin32Apps, true, token), token);
                return "回滚副本清理预览已生成。";
            });
        }

        private async void StartWin32BackupCleanup()
        {
            var plan = win32CleanupPlan;
            if (!NativeIdle || plan == null) return;
            if (!ui.ConfirmCommand("永久删除回滚副本", "删除后将失去这份回滚副本。请确认清单里没有仍需要保留的文件。",
                "回滚副本\n" + plan.Folder + "\n\n确认删除 " + plan.FileCount.ToString("N0") + " 个文件及清单中的目录"
                + "\n预计释放 " + Value(plan.AllocatedBytes), "永久删除")) return;
            win32CleanupPlan = null;
            await RunWin32Check("正在重新核对并清理回滚副本…", async token =>
            {
                var result = await Task.Run(() => win32Migration.CleanBackup(plan, readWin32Apps, true, token), token);
                if (result.DeletedFiles > 0 || result.DeletedDirectories > 0 || result.Completed)
                    InvalidateDriveScanCache(plan.Folder);
                var text = result.Completed ? "回滚副本已清理。" : result.Problem + "\n剩余目录  " + result.RemainingFolder;
                text += "\n已删除 " + result.DeletedFiles.ToString("N0") + " 个文件。";
                if (result.FreeSpaceChange.HasValue)
                {
                    long difference = result.FreeSpaceChange.Value;
                    text += " 原卷可用空间实测变化 " + (difference < 0 ? "−" : "+") + Value(Math.Abs(difference)) + "。";
                }
                return text;
            }, applying: true);
        }

        private async void LoadWin32Receipts()
        {
            if (!NativeIdle) return;
            win32CleanupPlan = null;
            win32Receipts = null;
            await RunWin32Check("正在读取 Win32 迁移历史…", async token =>
            {
                win32Receipts = await Task.Run(() => win32Migration.History(readWin32Apps, token), token);
                return "已读取 Win32 迁移历史。";
            });
        }

        private async void StartWin32Migration()
        {
            var plan = win32Plan;
            if (!NativeIdle || plan == null || win32Migration.ExecutionBlock(plan) != null) return;
            if (!ui.ConfirmCommand("确认 Win32 迁移", "请先关闭软件。程序会核对目标副本，再切换原路径。原目录会保留以备回滚。",
                "原安装路径\n" + plan.Source + "\n\n目标目录\n" + plan.Destination + "\n\n原盘回滚副本保留，占用空间暂不会释放。",
                "开始迁移")) return;
            win32Plan = null;
            win32CleanupPlan = null;
            var progress = new Progress<string>(value =>
            {
                if (!win32Applying || win32StatusView == null) return;
                win32StatusView.Text = value;
            });
            await RunWin32Check("正在复核和复制 Win32 软件…", async token =>
            {
                try
                {
                    var receipt = await Task.Run(() => win32Migration.Execute(plan, readWin32Apps, token, ((IProgress<string>)progress).Report), token);
                    selectedReceiptId = receipt.Id;
                    return "Win32 迁移完成。\n目标目录  " + receipt.Destination + "\n回滚副本  " + receipt.Backup;
                }
                finally
                {
                    InvalidateDriveScanCache(plan.Source);
                    InvalidateDriveScanCache(plan.Destination);
                }
            }, applying: true);
        }

        private async void RollbackWin32(Win32MigrationReceipt receipt)
        {
            if (!NativeIdle || receipt == null) return;
            if (!ui.ConfirmCommand("确认 Win32 迁移回滚",
                "请先关闭软件。回滚会恢复原安装目录，但回滚不会合并迁移后在目标目录新增的配置数据；原目录与目标目录均已明确列出，目标目录会保留。",
                "原安装路径（将恢复为独立实体目录）\n" + receipt.Source +
                "\n\n回滚副本（将恢复回原路径）\n" + receipt.Backup +
                "\n\n目标目录（继续保留；迁移后在此目录新增的配置/数据不会自动合并到原路径）\n" + receipt.Destination,
                "恢复原目录")) return;
            win32Plan = null;
            win32CleanupPlan = null;
            await RunWin32Check("正在恢复原安装目录…", async token =>
            {
                try
                {
                    await Task.Run(() => win32Migration.Rollback(receipt, readWin32Apps, token), token);
                    return "Win32 回滚完成。目标目录已保留。";
                }
                finally
                {
                    InvalidateDriveScanCache(receipt.Source);
                    InvalidateDriveScanCache(receipt.Destination);
                }
            }, applying: true);
        }

        private void SelectWin32App(Win32Choice choice)
        {
            selectedWin32App = choice;
            win32Source = "";
            win32Plan = null;
            win32Status = null;
            Render();
        }

        private bool CanPrepareWin32()
        {
            return NativeIdle && selectedWin32App != null && !String.IsNullOrWhiteSpace(win32Target) &&
                !(String.IsNullOrWhiteSpace(selectedWin32App.App.Location) && String.IsNullOrWhiteSpace(win32Source));
        }

        private async void LoadWin32Apps()
        {
            if (!NativeIdle) return;
            win32Apps = null;
            win32Plan = null;
            selectedWin32App = null;
            win32Source = "";
            await RunWin32Check("正在读取 Win32 软件安装登记…", async token =>
            {
                var apps = await Task.Run(() => readWin32Apps(token), token);
                token.ThrowIfCancellationRequested();
                win32Apps = apps.Select(app => new Win32Choice(app)).ToArray();
                return "已读取 " + win32Apps.Count.ToString("N0") + " 项 Win32 软件登记。";
            });
        }

        private async void PrepareWin32()
        {
            if (!CanPrepareWin32()) return;
            var key = selectedWin32App.App.Key;
            var source = win32Source;
            var target = win32Target;
            win32Plan = null;
            await RunWin32Check("正在读取源目录、计算文件指纹并核对目标位置…", async token =>
            {
                var plan = await Task.Run(() => Win32MigrationPlan.Create(readWin32Apps(token), key, source, target, token), token);
                token.ThrowIfCancellationRequested();
                win32Plan = plan;
                return plan.Block == null ? "Win32 迁移预览已生成。" : "Win32 预览发现阻塞。";
            });
        }

        private async void ValidateWin32()
        {
            var plan = win32Plan;
            if (!NativeIdle || plan == null || plan.Block != null) return;
            win32Plan = null;
            await RunWin32Check("正在复核安装登记、文件内容和目标位置…", async token =>
            {
                await Task.Run(() => plan.Verify(readWin32Apps(token), token), token);
                token.ThrowIfCancellationRequested();
                win32Plan = plan;
                return "Win32 只读校验通过。";
            });
        }

        private async Task RunWin32Check(string pending, Func<CancellationToken, Task<string>> action, bool applying = false)
        {
            var operation = new CancellationTokenSource();
            win32Operation = operation;
            win32Applying = applying;
            win32Status = pending;
            Render();
            try { win32Status = await action(operation.Token); }
            catch (OperationCanceledException error) { win32Status = "Win32 操作已取消。 " + error.Message; }
            catch (Exception error) { win32Status = "Win32 操作未完成 · " + error.Message; }
            if (applying)
            {
                win32Receipts = null;
                try { win32Receipts = await Task.Run(() => win32Migration.History(readWin32Apps, CancellationToken.None)); }
                catch (Exception error) { win32Status += "\n迁移历史读取失败 · " + error.Message; }
            }
            win32Applying = false;
            win32Operation = null;
            operation.Dispose();
            if (!closed) Render();
        }

        private sealed class Win32Choice
        {
            public readonly InstalledApp App;
            public Win32Choice(InstalledApp app) { App = app; }
            public override string ToString()
            {
                return String.IsNullOrWhiteSpace(App.Version) ? App.Name : App.Name + " " + App.Version;
            }
        }
    }
}
