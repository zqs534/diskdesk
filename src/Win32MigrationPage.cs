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
        private IReadOnlyList<Win32Choice> win32Apps;
        private Win32Choice selectedWin32App;
        private Win32MigrationPlan win32Plan;
        private CancellationTokenSource win32Operation;
        private string win32Source = "", win32Target = "", win32Status;

        private Border Win32MigrationCard()
        {
            var panel = new StackPanel();
            panel.Children.Add(ui.Text("Win32 软件迁移预览", 17, ui.Ink, true));
            ui.LabelIn(panel, "核对安装目录、目标容量和文件内容。这个入口只进行预览与校验。", 13, ui.Muted, new Thickness(0, 5, 0, 0));
            var actions = ui.Actions();
            actions.Children.Add(ui.Button("读取 Win32 软件", LoadWin32Apps, primary: win32Apps == null, available: NativeIdle));
            if (win32Operation != null)
            {
                var operation = win32Operation;
                actions.Children.Add(ui.Button("取消 Win32 检查", () => operation.Cancel()));
            }
            panel.Children.Add(actions);
            var status = ui.Text(win32Status ?? "", 13, ui.BlueInk, true);
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            status.Margin = new Thickness(0, 7, 0, 0);
            status.Visibility = String.IsNullOrEmpty(win32Status) ? Visibility.Collapsed : Visibility.Visible;
            panel.Children.Add(status);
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

        private async Task RunWin32Check(string pending, Func<CancellationToken, Task<string>> action)
        {
            var operation = new CancellationTokenSource();
            win32Operation = operation;
            win32Status = pending;
            Render();
            try { win32Status = await action(operation.Token); }
            catch (OperationCanceledException) { win32Status = "Win32 检查已取消。"; }
            catch (Exception error) { win32Status = "Win32 检查未通过 · " + error.Message; }
            finally
            {
                win32Operation = null;
                operation.Dispose();
                if (!closed && page == "软件迁移") Render();
            }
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
