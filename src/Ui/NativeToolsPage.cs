using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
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
        private bool nativeBusy, nativeApplying;
        private string resizeLetter, resizeAmount = "30", resizeStatus;
        private bool resizeExtend;
        private PartitionResizePlan resizePlan;
        private StoreInventory storeInventory;
        private StoreApp storeApp;
        private StoreVolume storeVolume;
        private StoreMovePlan storeMove;
        private string storeStatus;

        private Border ResizeCard()
        {
            var panel = new StackPanel();
            panel.Children.Add(ui.Text("调整单个分区", 17, ui.Ink, true));
            ui.LabelIn(panel, "选择盘符和调整量，先读取 Windows 的容量范围。压缩产生的空间位于该分区右侧。", 13, ui.Muted, new Thickness(0, 5, 0, 8));
            bool idle = NativeIdle && layoutOperation == null;
            var drives = new ComboBox
            {
                Width = 95, ItemsSource = layout.Disks.SelectMany(disk => disk.Partitions).Select(part => part.Letter)
                    .Where(letter => !String.IsNullOrEmpty(letter)).Distinct().OrderBy(letter => letter),
                SelectedItem = resizeLetter, IsEnabled = idle
            };
            var modes = new ComboBox { Width = 100, ItemsSource = new[] { "压缩", "扩展" }, SelectedIndex = resizeExtend ? 1 : 0, IsEnabled = idle };
            var amount = new TextBox { Width = 100, Text = resizeAmount, IsEnabled = idle };
            AutomationProperties.SetName(drives, "要调整的盘符");
            AutomationProperties.SetName(modes, "调整方式");
            AutomationProperties.SetName(amount, "调整量 GiB");
            var fields = new WrapPanel();
            fields.Children.Add(ui.WithLabel("要调整的盘符", drives));
            fields.Children.Add(ui.WithLabel("调整方式", modes));
            fields.Children.Add(ui.WithLabel("调整量 GiB", amount));
            panel.Children.Add(fields);
            var actions = ui.Actions();
            var previewButton = ui.Button("核对调整方案", PreviewResize, primary: true, available: idle && drives.SelectedItem != null);
            actions.Children.Add(previewButton);
            bool admin = DiskLayout.IsElevated();
            if (!admin) actions.Children.Add(ui.Button("以管理员身份启动", StartElevated, available: idle));
            panel.Children.Add(actions);
            if (!admin) ui.LabelIn(panel, "执行分区调整需要以管理员身份启动，在新窗口中重新预览并确认。", 12, ui.Muted, new Thickness(0, 8, 0, 0));
            var status = ui.Text(resizeStatus ?? "", 13, ui.BlueInk);
            status.Margin = new Thickness(0, 7, 0, 0);
            status.Visibility = String.IsNullOrEmpty(resizeStatus) ? Visibility.Collapsed : Visibility.Visible;
            panel.Children.Add(status);
            Button apply = null;
            if (resizePlan != null)
            {
                apply = ui.Button(resizePlan.Extend ? "确认扩展" : "确认压缩", ApplyResize, "DangerAction", available: idle);
                apply.Margin = new Thickness(0, 9, 0, 0);
                apply.HorizontalAlignment = HorizontalAlignment.Left;
                panel.Children.Add(apply);
            }
            Action changed = () =>
            {
                resizeLetter = drives.SelectedItem as string;
                resizeExtend = modes.SelectedIndex == 1;
                resizeAmount = amount.Text;
                resizePlan = null;
                resizeStatus = null;
                status.Visibility = Visibility.Collapsed;
                if (apply != null) apply.Visibility = Visibility.Collapsed;
                previewButton.IsEnabled = idle && resizeLetter != null;
            };
            drives.SelectionChanged += (sender, args) => changed();
            modes.SelectionChanged += (sender, args) => changed();
            amount.TextChanged += (sender, args) => changed();
            return ui.Card(panel);
        }

        private async void PreviewResize()
        {
            if (!NativeIdle || layoutOperation != null || resizeLetter == null) return;
            resizePlan = null;
            long gib;
            if (!Int64.TryParse(resizeAmount, NumberStyles.None, CultureInfo.InvariantCulture, out gib)
                || gib <= 0 || gib > Int64.MaxValue / TransferPlan.GiB)
            {
                resizeStatus = "请输入大于 0 的整 GiB 数。";
                Render();
                return;
            }
            string letter = resizeLetter;
            bool extend = resizeExtend;
            nativeBusy = true;
            resizeStatus = "正在核对 Windows 调整范围、分页文件和 BitLocker 状态…";
            Render();
            string assessment = "";
            try
            {
                var state = await Task.Run(() => DiskLayout.ReadResizeState(letter, CancellationToken.None));
                if (state.Eligible)
                {
                    var encryption = state.Unencrypted == true ? "未加密" : state.Unencrypted == false ? "加密或加解密中" : "状态未知";
                    var paging = state.HasPaging == true ? "存在" : state.HasPaging == false ? "未发现" : "状态未知";
                    var shrink = state.Minimum > 0 && state.Minimum <= state.Bytes ? Units.Size(state.Bytes - state.Minimum.Value) : "Windows 未返回";
                    assessment = "\nBitLocker " + encryption + " · 分页文件 " + paging + " · Windows 压缩上限 " + shrink;
                }
                resizePlan = PartitionResizePlan.Create(state, gib * TransferPlan.GiB, extend);
                resizeStatus = letter + " 当前 " + Value(resizePlan.OriginalBytes) + " → 调整后 " + Value(resizePlan.TargetBytes) + assessment;
            }
            catch (Exception error) { resizeStatus = error.Message + assessment; }
            finally
            {
                nativeBusy = false;
                if (!closed) Render();
            }
        }

        private async void ApplyResize()
        {
            var plan = resizePlan;
            if (!NativeIdle || layoutOperation != null || plan == null) return;
            var verb = plan.Extend ? "扩展" : "压缩";
            if (!ConfirmPartitionCommand("确认" + verb + "分区", "请确认已有备份，操作期间保持供电。", plan.Describe())) return;
            resizePlan = null;
            nativeBusy = nativeApplying = true;
            resizeStatus = "Windows 正在复核并调整 " + plan.Letter + "。";
            Render();
            try
            {
                var actual = await Task.Run(() => DiskLayout.Resize(plan));
                resizeStatus = plan.Letter + " 实际容量 " + Value(actual);
            }
            catch (Exception error) { resizeStatus = "调整结果 · " + error.Message; }
            finally
            {
                nativeBusy = nativeApplying = false;
                if (!closed) LoadLayout(true);
            }
        }

        private Border StoreMigrationCard()
        {
            var panel = new StackPanel();
            panel.Children.Add(ui.Text("商店应用迁移", 17, ui.Ink, true));
            ui.LabelIn(panel, "由 Windows 移动支持迁移的商店应用及其应用数据。目标盘须已在 Windows 登记。", 13, ui.Muted, new Thickness(0, 5, 0, 8));
            var actions = ui.Actions();
            bool idle = NativeIdle;
            actions.Children.Add(ui.Button("读取商店应用", ReadStoreApps, primary: storeInventory == null, available: idle));
            actions.Children.Add(ui.Button("打开 Windows 已安装应用", () => OpenWindowsSettings("ms-settings:appsfeatures"), available: idle));
            panel.Children.Add(actions);
            var status = ui.Text(storeStatus ?? "", 13, ui.BlueInk);
            status.Margin = new Thickness(0, 7, 0, 0);
            status.Visibility = String.IsNullOrEmpty(storeStatus) ? Visibility.Collapsed : Visibility.Visible;
            panel.Children.Add(status);
            if (storeInventory != null)
            {
                var apps = new ComboBox
                {
                    Width = 300, ItemsSource = storeInventory.Apps, DisplayMemberPath = "Name", SelectedItem = storeApp, IsEnabled = idle
                };
                var targets = new ComboBox
                {
                    Width = 225, ItemsSource = storeInventory.Volumes, DisplayMemberPath = "Store", SelectedItem = storeVolume, IsEnabled = idle
                };
                AutomationProperties.SetName(apps, "商店应用");
                AutomationProperties.SetName(targets, "目标应用卷");
                var fields = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
                fields.Children.Add(ui.WithLabel("商店应用", apps));
                fields.Children.Add(ui.WithLabel("目标应用卷", targets));
                panel.Children.Add(fields);
                var buttons = ui.Actions();
                var previewButton = ui.Button("预览应用迁移", PreviewStoreMove, primary: true, available: idle && storeApp != null && storeVolume != null);
                buttons.Children.Add(previewButton);
                Button apply = null;
                if (storeMove != null)
                {
                    apply = ui.Button("确认移动应用", ApplyStoreMove, "DangerAction", available: idle);
                    buttons.Children.Add(apply);
                }
                panel.Children.Add(buttons);
                Action changed = () =>
                {
                    storeApp = apps.SelectedItem as StoreApp;
                    storeVolume = targets.SelectedItem as StoreVolume;
                    storeMove = null;
                    storeStatus = storeApp == null ? null : "当前位置  " + storeApp.Location;
                    status.Text = storeStatus;
                    status.Visibility = storeStatus == null ? Visibility.Collapsed : Visibility.Visible;
                    if (apply != null) apply.Visibility = Visibility.Collapsed;
                    previewButton.IsEnabled = idle && storeApp != null && storeVolume != null;
                };
                apps.SelectionChanged += (sender, args) => changed();
                targets.SelectionChanged += (sender, args) => changed();
            }
            ui.LabelIn(panel, "传统安装程序的迁移或重装位置由软件厂商提供。", 12, ui.Muted, new Thickness(0, 9, 0, 0));
            return ui.Card(panel);
        }

        private async void ReadStoreApps()
        {
            if (!NativeIdle) return;
            storeMove = null;
            storeInventory = null;
            storeApp = null;
            storeVolume = null;
            nativeBusy = true;
            storeStatus = "正在读取当前账号的商店应用和目标卷…";
            Render();
            try
            {
                storeInventory = await Task.Run(() => StoreMigration.Read());
                storeStatus = "商店应用 " + storeInventory.Apps.Length + " 个 · 已登记的应用卷 " + storeInventory.Volumes.Length + " 个";
            }
            catch (Exception error) { storeStatus = error.Message; }
            finally
            {
                nativeBusy = false;
                if (!closed) Render();
            }
        }

        private void PreviewStoreMove()
        {
            if (!NativeIdle) return;
            storeMove = null;
            try
            {
                storeMove = StoreMovePlan.Create(storeApp, storeVolume);
                storeStatus = "应用  " + storeMove.AppName + "\n当前位置  " + storeMove.OriginalLocation + "\n目标应用卷  " + storeMove.TargetStore;
            }
            catch (InvalidOperationException error) { storeStatus = error.Message; }
            Render();
        }

        private async void ApplyStoreMove()
        {
            var plan = storeMove;
            if (!NativeIdle || plan == null) return;
            if (MessageBox.Show(window, "移动 " + plan.AppName + " 及其应用数据到\n" + plan.TargetStore + "？\n\n请先关闭该应用。",
                "确认移动商店应用", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            nativeBusy = nativeApplying = true;
            storeMove = null;
            storeStatus = "Windows 正在复核并移动应用…";
            Render();
            string result;
            try
            {
                var moved = await Task.Run(() => StoreMigration.Move(plan));
                InvalidateDriveScanCache(plan.OriginalLocation);
                InvalidateDriveScanCache(plan.TargetStore);
                InvalidateDriveScanCache(moved);
                result = "Windows 已确认目标位置  " + moved;
            }
            catch (Exception error)
            {
                InvalidateDriveScanCache(plan.OriginalLocation);
                InvalidateDriveScanCache(plan.TargetStore);
                result = "移动结果 · " + error.Message;
            }
            storeStatus = result + "\n请重新读取商店应用以刷新清单。";
            storeApp = null;
            storeVolume = null;
            storeInventory = null;
            nativeBusy = nativeApplying = false;
            if (!closed) Render();
        }

        private bool NativeIdle
        {
            get { return !nativeBusy && !refreshingCleanup && !portableImporting && layoutOperation == null && migrationOperation == null && win32Operation == null && devCacheOperation == null && duplicateOperation == null && artifactOperation == null && cleanupOperation == null && scanOperation == null; }
        }

        private void StartElevated()
        {
            if (!NativeIdle) return;
            RequestElevation(null);
        }

        private bool ConfirmPartitionCommand(string title, string description, string summary)
        {
            if (DiskLayout.IsElevated()) return ui.ConfirmCommand(title, description, summary, "确认执行");
            RequestElevation(summary);
            return false;
        }

        private void RequestElevation(string preview)
        {
            var executable = typeof(Program).Assembly.Location;
            var summary = "以管理员身份启动\n" + executable + "\n启动动作：打开程序。";
            if (preview != null) summary += "\n\n本次预览的分区变更\n" + preview;
            if (!ui.ConfirmCommand("请求管理员权限", "在管理员窗口重新预览并确认后，才会执行分区变更。", summary, "继续请求 UAC"))
                return;
            try
            {
                Process.Start(new ProcessStartInfo(executable)
                {
                    UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory
                });
            }
            catch (Win32Exception error)
            {
                if (error.NativeErrorCode != 1223) MessageBox.Show(window, error.Message, "无法以管理员身份启动");
            }
        }

        private void OpenWindowsSettings(string uri)
        {
            try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); }
            catch (Win32Exception error) { MessageBox.Show(window, error.Message, "无法打开 Windows 设置"); }
        }

    }
}
