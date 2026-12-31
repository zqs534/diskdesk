using System;
using System.Collections.Generic;
using System.IO;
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
        private readonly DevCacheMigration devCacheMigration;
        private DevCacheSpec selectedDevCache = DevCacheMigration.Specs()[0];
        private string devCacheTargetParent = "";
        private DevCacheMigrationPlan devCachePlan;
        private IReadOnlyList<DevCacheMigrationReceipt> devCacheReceipts;
        private string selectedDevCacheReceiptId;
        private CancellationTokenSource devCacheOperation;
        private bool devCacheApplying;
        private string devCacheStatus = "";
        private bool devCacheStatusWarning;
        private TextBlock devCacheStatusView;

        private void JumpToDevCacheMigration(string toolId)
        {
            var spec = DevCacheMigration.FindSpec(toolId);
            if (spec != null)
            {
                selectedDevCache = spec;
                devCachePlan = null;
                devCacheStatusWarning = false;
                devCacheStatus = "已定位到 " + spec.ToolName + "，请选择目标盘/目录后预览迁移方案。";
            }
            Show("软件迁移");
        }

        private Border DevCacheMigrationCard()
        {
            devCacheStatusView = null;
            var panel = new StackPanel();
            panel.Children.Add(ui.Text("开发缓存环境变量迁移", 17, ui.Ink, true));
            ui.LabelIn(panel, "通过设置用户级环境变量重定向 pip、uv、NuGet、Cargo、Gradle 缓存目录，不创建目录硬链接；原缓存目录将保留，验证无误后可自行清理。",
                13, ui.Muted, new Thickness(0, 5, 0, 0));

            var specBox = new ComboBox
            {
                ItemsSource = DevCacheMigration.Specs(),
                SelectedItem = selectedDevCache,
                DisplayMemberPath = "DisplayLabel",
                IsEnabled = NativeIdle,
                MinHeight = 36,
                Margin = new Thickness(0, 4, 0, 0)
            };
            ui.LabelIn(panel, "选择开发缓存", 13, ui.Ink, new Thickness(0, 10, 0, 0), true);
            AutomationProperties.SetName(specBox, "选择开发缓存");
            specBox.SelectionChanged += (sender, args) =>
            {
                var next = specBox.SelectedItem as DevCacheSpec;
                if (next == null || next.ToolId == selectedDevCache.ToolId) return;
                selectedDevCache = next;
                devCachePlan = null;
                devCacheStatusWarning = false;
                devCacheStatus = "";
                Render();
            };
            panel.Children.Add(specBox);

            var currentSpec = selectedDevCache ?? DevCacheMigration.Specs()[0];
            var currentEnv = devCacheMigration.CurrentEnvValue(currentSpec);
            var currentSource = devCacheMigration.ResolveSource(currentSpec);
            bool sourceExists = !String.IsNullOrWhiteSpace(currentSource) && Directory.Exists(currentSource);

            var infoBox = new Border
            {
                Background = ui.Brush("NavigationSurface"),
                BorderBrush = ui.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(11, 8, 11, 8),
                Margin = new Thickness(0, 9, 0, 0)
            };
            var infoStack = new StackPanel();
            infoStack.Children.Add(ui.Text("目标环境变量：" + currentSpec.EnvVar + "  ·  " +
                (currentEnv == null ? "当前未设置（使用默认路径）" : "当前值 " + currentEnv), 12, ui.Ink, true));
            ui.LabelIn(infoStack, "当前缓存目录：" + (currentSource ?? "—") + (sourceExists ? "（存在）" : "（目录不存在）"),
                12, ui.Muted, new Thickness(0, 3, 0, 0));
            ui.LabelIn(infoStack, currentSpec.Description, 12, ui.Muted, new Thickness(0, 3, 0, 0));
            infoBox.Child = infoStack;
            panel.Children.Add(infoBox);

            var targetField = PathField(panel, "目标父目录（将在其中新建 " + currentSpec.DefaultFolderName + "）",
                devCacheTargetParent, "请选择存放迁移后缓存的目标目录", editable: NativeIdle);
            var checkButton = ui.Button("预览迁移方案", PrepareDevCacheMigration,
                primary: devCachePlan == null,
                available: NativeIdle && !String.IsNullOrWhiteSpace(devCacheTargetParent));

            var actions = ui.Actions();
            actions.Children.Add(checkButton);
            actions.Children.Add(ui.Button(devCacheReceipts == null ? "迁移历史与回滚" : "刷新迁移历史",
                LoadDevCacheHistory, available: NativeIdle));
            if (devCacheOperation != null)
            {
                var operation = devCacheOperation;
                actions.Children.Add(ui.Button(devCacheApplying ? "请求停止复制" : "取消检查", () => operation.Cancel()));
            }
            panel.Children.Add(actions);

            Border statusWarningBox = null;
            if (devCacheStatusWarning && !String.IsNullOrEmpty(devCacheStatus))
            {
                statusWarningBox = new Border
                {
                    Style = ui.Style("BadgeWarning"),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(11, 8, 11, 8),
                    Margin = new Thickness(0, 8, 0, 0),
                    Child = ui.Text("⚠ " + devCacheStatus, 13, ui.Brush("BadgeWarningText"), true)
                };
                panel.Children.Add(statusWarningBox);
            }
            var status = ui.Text(devCacheStatusWarning ? "" : (devCacheStatus ?? ""), 13, ui.BlueInk, true);
            devCacheStatusView = status;
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            status.Margin = new Thickness(0, 8, 0, 0);
            status.Visibility = (devCacheStatusWarning || String.IsNullOrEmpty(devCacheStatus)) ? Visibility.Collapsed : Visibility.Visible;
            panel.Children.Add(status);

            var planBox = AddDevCachePlanSection(panel);
            AddDevCacheHistorySection(panel);

            targetField.TextChanged += (sender, args) =>
            {
                var updated = targetField.Text.Trim();
                if (!String.Equals(updated, devCacheTargetParent, StringComparison.Ordinal))
                {
                    devCacheTargetParent = updated;
                    if (devCachePlan != null)
                    {
                        devCachePlan = null;
                        devCacheStatusWarning = false;
                        devCacheStatus = "目标目录已更改，请重新预览迁移方案。";
                        if (planBox != null) planBox.Visibility = Visibility.Collapsed;
                        if (statusWarningBox != null) statusWarningBox.Visibility = Visibility.Collapsed;
                        status.Text = devCacheStatus;
                        status.Visibility = Visibility.Visible;
                    }
                }
                checkButton.IsEnabled = NativeIdle && !String.IsNullOrWhiteSpace(devCacheTargetParent);
            };
            return ui.Card(panel);
        }

        private Border AddDevCachePlanSection(StackPanel panel)
        {
            var plan = devCachePlan;
            if (plan == null) return null;

            var box = new Border
            {
                Background = ui.Brush("NavigationSurface"),
                BorderBrush = ui.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 12, 0, 0)
            };
            var stack = new StackPanel();
            stack.Children.Add(ui.Text("迁移预览：" + plan.Spec.DisplayLabel, 15, ui.Ink, true));
            ui.LabelIn(stack, "源目录：" + plan.Source, 12, ui.Muted, new Thickness(0, 6, 0, 0));
            ui.LabelIn(stack, "目标目录：" + plan.Destination, 12, ui.Ink, new Thickness(0, 3, 0, 0));
            ui.LabelIn(stack, "将设置用户级环境变量：" + plan.Spec.EnvVar + " = " + plan.Destination,
                12, ui.BlueInk, new Thickness(0, 3, 0, 0), true);

            if (plan.Block != null)
            {
                var warnRow = new WrapPanel { Margin = new Thickness(0, 8, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                var pill = ui.Pill("前置校验未通过", "BadgeWarning");
                pill.Margin = new Thickness(0, 0, 8, 0);
                warnRow.Children.Add(pill);
                warnRow.Children.Add(ui.Text(plan.Block, 13, ui.Ink, true));
                stack.Children.Add(warnRow);
            }
            else
            {
                ui.LabelIn(stack, plan.FileCount.ToString("N0") + " 个文件 · 共 " + Units.Size(plan.Bytes) +
                    " · 目标卷剩余 " + Units.Size(plan.Available), 13, ui.Muted, new Thickness(0, 6, 0, 0));
                ui.LabelIn(stack, "执行过程：先复制全部文件并做 SHA-256 校验，通过后再写入用户环境变量并保存回滚回执；原缓存目录保留供验证。迁移完成后，请新开终端或重启 IDE 以使环境变量生效。",
                    12, ui.Muted, new Thickness(0, 6, 0, 0));
                var actions = ui.Actions();
                actions.Children.Add(ui.Button("复制并切换环境变量", ExecuteDevCacheMigration, primary: true, available: NativeIdle));
                stack.Children.Add(actions);
            }

            box.Child = stack;
            panel.Children.Add(box);
            return box;
        }

        private void AddDevCacheHistorySection(StackPanel panel)
        {
            if (devCacheReceipts == null) return;
            ui.LabelIn(panel, "开发缓存迁移历史（用户环境变量）", 15, ui.Ink, new Thickness(0, 14, 0, 4), true);
            if (devCacheReceipts.Count == 0)
            {
                panel.Children.Add(ui.Text("暂无开发缓存环境变量迁移记录。", 13, ui.Muted));
                return;
            }

            var table = ui.Table(devCacheReceipts,
                "缓存项目", "ToolName",
                "环境变量", "EnvVar",
                "目标目录", "Destination",
                "规模", "Size",
                "状态", "StatusLabel",
                "迁移时间", "MigratedLocalTime");
            table.Margin = new Thickness(0, 6, 0, 0);
            table.Columns[2].Width = new DataGridLength(2, DataGridLengthUnitType.Star);

            var current = devCacheReceipts.FirstOrDefault(item => item.Id == selectedDevCacheReceiptId) ?? devCacheReceipts[0];
            table.SelectedItem = current;
            panel.Children.Add(table);

            var rollbackBtn = ui.Button("一键回滚环境变量", () => RollbackDevCache(table.SelectedItem as DevCacheMigrationReceipt),
                "DangerAction", available: false);
            var openSourceBtn = ui.Button("打开原缓存目录", () =>
            {
                var row = table.SelectedItem as DevCacheMigrationReceipt;
                if (row != null) OpenFolderPath(row.Source);
            }, available: false);
            var openDestBtn = ui.Button("打开目标目录", () =>
            {
                var row = table.SelectedItem as DevCacheMigrationReceipt;
                if (row != null) OpenFolderPath(row.Destination);
            }, available: false);
            var detail = ui.Text("", 12, ui.Muted);
            detail.Margin = new Thickness(0, 6, 0, 0);
            panel.Children.Add(detail);

            var actions = ui.Actions();
            actions.Children.Add(rollbackBtn);
            actions.Children.Add(openSourceBtn);
            actions.Children.Add(openDestBtn);
            panel.Children.Add(actions);

            Action updateSelection = () =>
            {
                var selected = table.SelectedItem as DevCacheMigrationReceipt;
                selectedDevCacheReceiptId = selected != null ? selected.Id : null;
                rollbackBtn.IsEnabled = selected != null && selected.CanRollback && NativeIdle;
                openSourceBtn.IsEnabled = selected != null && !selected.Invalid && Directory.Exists(selected.Source);
                openDestBtn.IsEnabled = selected != null && !selected.Invalid && Directory.Exists(selected.Destination);
                detail.Text = selected == null
                    ? ""
                    : selected.Invalid ? "回执校验未通过，请勿根据此记录修改环境变量或清理目录。"
                    : "原环境变量值：" + selected.PreviousDisplay + "  ·  原目录保留在 " + selected.Source +
                      (selected.Superseded ? "（当前环境变量已被后续配置覆盖，该旧回执不可回滚）。" : "（确认工具正常工作后可手动清理，回滚后需新开终端或重启 IDE 生效）。");
            };
            updateSelection();
            table.SelectionChanged += (sender, args) => updateSelection();
        }

        private async void PrepareDevCacheMigration()
        {
            if (!NativeIdle || selectedDevCache == null) return;
            var spec = selectedDevCache;
            var targetParent = devCacheTargetParent;
            var operation = new CancellationTokenSource();
            devCacheOperation = operation;
            devCachePlan = null;
            devCacheStatusWarning = false;
            devCacheStatus = "正在检验目录属性、路径重叠与磁盘可用空间…";
            Render();
            try
            {
                var prepared = await Task.Run(() => devCacheMigration.Prepare(spec.ToolId, targetParent, operation.Token), operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                devCachePlan = prepared;
                devCacheStatus = prepared.Block != null ? "前置校验未通过：" + prepared.Block : "迁移方案已生成，请核对后执行。";
            }
            catch (OperationCanceledException) { devCacheStatus = "已取消检查。"; }
            catch (Exception error) { devCacheStatus = "无法生成迁移方案：" + error.Message; }
            finally
            {
                devCacheOperation = null;
                operation.Dispose();
                if (!closed) Render();
            }
        }

        private async void ExecuteDevCacheMigration()
        {
            var plan = devCachePlan;
            if (!NativeIdle || plan == null || plan.Block != null) return;
            var prompt = "开发缓存：" + plan.Spec.ToolName + "\n环境变量：" + plan.Spec.EnvVar +
                "\n\n原目录（保留）：" + plan.Source + "\n目标目录（新建）：" + plan.Destination +
                "\n规模：" + plan.FileCount.ToString("N0") + " 个文件，共 " + Units.Size(plan.Bytes) +
                "\n\n提示：迁移完成并设置用户环境变量后，需新开终端或重启 IDE 生效。";
            if (!ui.ConfirmCommand("确认迁移开发缓存", "将先复制并逐文件校验，确认无误后再写入用户级环境变量。", prompt, "确认复制并迁移", danger: false))
                return;

            var operation = new CancellationTokenSource();
            devCacheOperation = operation;
            devCacheApplying = true;
            devCacheStatusWarning = false;
            devCacheStatus = "正在复制并校验缓存文件…";
            Render();
            var progress = new Progress<string>(line =>
            {
                if (devCacheOperation != operation || operation.IsCancellationRequested) return;
                devCacheStatus = line;
                if (page == "软件迁移" && devCacheStatusView != null)
                {
                    devCacheStatusView.Text = line;
                    devCacheStatusView.Visibility = Visibility.Visible;
                }
            });
            try
            {
                var receipt = await RunDriveWrite(() => devCacheMigration.Execute(plan, operation.Token,
                    ((IProgress<string>)progress).Report), plan.Source, plan.Destination);
                devCachePlan = null;
                selectedDevCacheReceiptId = receipt.Id;
                devCacheStatus = "迁移完成！已设置用户环境变量 " + receipt.EnvVar + " = " + receipt.Destination +
                    "。原目录仍保留在 " + receipt.Source + "，请新开终端或重启 IDE 后验证工具是否正常工作，确认后再手动清理原目录。";
                RefreshDevCacheAfterChange();
            }
            catch (OperationCanceledException error)
            {
                devCacheStatus = "已取消迁移。";
                if (error.InnerException is OperationCanceledException)
                {
                    devCachePlan = null;
                    devCacheStatus += error.Message;
                }
            }
            catch (Exception error)
            {
                devCachePlan = null;
                devCacheStatus = "迁移未完成：" + error.Message;
            }
            finally
            {
                devCacheApplying = false;
                devCacheOperation = null;
                operation.Dispose();
                if (!closed) Render();
            }
        }

        private void RefreshDevCacheAfterChange()
        {
            try { devCacheReceipts = devCacheMigration.History(); }
            catch (Exception error) { devCacheStatus += " 历史记录刷新失败：" + error.Message; }
        }

        private void LoadDevCacheHistory()
        {
            if (!NativeIdle) return;
            try
            {
                devCacheReceipts = devCacheMigration.History();
                devCacheStatusWarning = false;
                devCacheStatus = "已读取 " + devCacheReceipts.Count + " 条开发缓存迁移记录。";
            }
            catch (Exception error)
            {
                devCacheStatusWarning = false;
                devCacheStatus = "读取开发缓存迁移历史失败：" + error.Message;
            }
            Render();
        }

        private void RollbackDevCache(DevCacheMigrationReceipt receipt)
        {
            if (!NativeIdle || receipt == null || !receipt.CanRollback) return;
            var summary = "环境变量：" + receipt.EnvVar +
                "\n当前设置的目标目录：" + receipt.Destination +
                "\n恢复为原设置：" + receipt.PreviousDisplay +
                "\n\n注：已复制的目录不会被删除，回滚后请新开终端或重启 IDE 生效。";
            if (!ui.ConfirmCommand("确认回滚环境变量", "将恢复该工具的用户级环境变量到迁移前的状态。", summary, "确认回滚", danger: false))
                return;
            try
            {
                var updated = devCacheMigration.Rollback(receipt.Id, receipt);
                selectedDevCacheReceiptId = updated.Id;
                if (updated.RestoredDirectoryMissing && !String.IsNullOrEmpty(updated.RollbackWarning))
                {
                    devCacheStatusWarning = true;
                    devCacheStatus = updated.RollbackWarning + " 请新开终端或重启 IDE 以使恢复生效。";
                }
                else
                {
                    devCacheStatusWarning = false;
                    devCacheStatus = "已回滚 " + updated.EnvVar + " 至 " + updated.PreviousDisplay + "。请新开终端或重启 IDE 以使恢复生效。";
                }
                RefreshDevCacheAfterChange();
            }
            catch (Exception error)
            {
                devCacheStatusWarning = false;
                devCacheStatus = "回滚环境变量失败：" + error.Message;
            }
            finally
            {
                InvalidateDriveScanCache(receipt.Source);
                InvalidateDriveScanCache(receipt.Destination);
            }
            Render();
        }
    }
}
