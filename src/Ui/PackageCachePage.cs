using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace DiskDesk
{
    internal sealed partial class Workspace
    {
        private void PackageCacheTab(StackPanel panel)
        {
            var caches = diagnosticsReport.Items.Where(i => i.Cache != null).ToList();
            panel.Children.Add(ui.Text("开发包管理器缓存  ·  需人工核对", 16, ui.Ink, true));
            ui.LabelIn(panel, "仅检查 pip、uv、npm、pnpm、Yarn、NuGet、Cargo、Maven 和 Gradle 的常见固定路径。"
                + "自定义路径不自动纳入。容量为逻辑大小，共享硬链接可能重复。", 13, ui.Muted, new Thickness(0, 6, 0, 8));
            if (caches.Count == 0)
            {
                panel.Children.Add(ui.Text("本卷未发现白名单内的非空缓存。请核对所选卷或检查包管理器的自定义配置。", 13, ui.Muted));
                return;
            }
            var actions = ui.Actions();
            bool idle = diagnosticsOperation == null;
            var preview = ui.Button("安全预览所选缓存", () => PreviewPackages(), primary: true);
            var status = ui.Text("", 13, ui.BlueInk, true);
            Action refresh = () =>
            {
                var selected = caches.Where(i => i.ReviewSelected).ToList();
                preview.IsEnabled = idle && selected.Count > 0 && NativeIdle;
                decimal sum = selected.Sum(i => (decimal)i.Bytes);
                status.Text = "已选 " + selected.Count + " / " + caches.Count + " 个目录  ·  "
                    + (sum <= Int64.MaxValue ? Units.Size((long)sum) : "超出统计范围") + "  ·  仅预览，不执行清理";
            };
            actions.Children.Add(preview);
            actions.Children.Add(ui.Button("取消全选", () =>
            {
                foreach (var item in caches) { item.ReviewSelected = false; item.Review = null; }
                Render();
            }, available: idle));
            panel.Children.Add(status);
            panel.Children.Add(actions);
            ui.LabelIn(panel, "命令由当前终端的配置决定。先退出相关构建并确认路径、备份和离线依赖，再决定是否手动执行。"
                + "预览仅复核可读取的文件，无法预测命令实际删除的内容。", 12, ui.Muted, new Thickness(0, 6, 0, 10));
            foreach (var item in caches)
            {
                var target = item;
                var card = new StackPanel();
                var check = new CheckBox
                {
                    Content = item.Name + "  ·  " + item.Size + "  ·  " + item.FileCount.ToString("N0") + " 个文件",
                    IsChecked = item.ReviewSelected, IsEnabled = idle, ToolTip = item.Path,
                    FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = ui.Ink
                };
                var details = new StackPanel();
                check.Checked += (s, e) => { target.ReviewSelected = true; refresh(); };
                check.Unchecked += (s, e) =>
                {
                    target.ReviewSelected = false;
                    target.Review = null;
                    details.Children.Clear();
                    refresh();
                };
                card.Children.Add(check);
                ui.LabelIn(card, item.Path, 12, ui.Muted, new Thickness(0, 5, 0, 4));
                card.Children.Add(ui.Text(item.Cache.Advice, 13, ui.Ink));
                var result = item.Review;
                if (result != null && item.ReviewSelected)
                {
                    ui.LabelIn(details, "已核实 " + result.Files.ToString("N0") + " 个文件  ·  " + Units.Size(result.Bytes)
                        + "  ·  跳过 " + result.Skipped.ToString("N0") + " 项", 13, ui.BlueInk, new Thickness(0, 8, 0, 4), true);
                    if (!result.Consistent)
                        details.Children.Add(ui.Text("存在保护项、链接、共享文件或统计变化，已停用命令复制。请核对后重新诊断。", 13, ui.Muted));
                    else if (item.Cache.Command != null)
                    {
                        details.Children.Add(ui.Text(item.Cache.Command, 13, ui.Ink, true));
                        var buttons = ui.Actions();
                        buttons.Children.Add(ui.Button("复制清理命令", () =>
                        {
                            if (target.ReviewSelected && target.Review == result && diagnosticsReport != null &&
                                diagnosticsReport.Items.Contains(target) && FileIdentity.IsPlainDirectory(target.Cache.Path))
                                CopyDiagnosticCommand(target.Cache.Command);
                            else
                            {
                                diagnosticsNotice = "缓存目录已变化，请重新诊断。";
                                Render();
                            }
                        }, available: idle));
                        details.Children.Add(buttons);
                    }
                }
                card.Children.Add(details);
                panel.Children.Add(ui.Card(card, ui.Pale, notice: true));
            }
            refresh();
        }

        private async void PreviewPackages()
        {
            if (!NativeIdle || diagnosticsOperation != null || diagnosticsReport == null) return;
            var report = diagnosticsReport;
            var selection = report.Items.Where(i => i.Cache != null && i.ReviewSelected).ToList();
            if (selection.Count == 0) return;
            var op = new CancellationTokenSource();
            diagnosticsOperation = op;
            diagnosticsNotice = "";
            diagnosticsStatus = "正在核对缓存目录、文件句柄与迁移保护记录…";
            foreach (var item in selection) item.Review = null;
            Render();
            try
            {
                var results = await Task.Run(() =>
                {
                    var protection = DirectoryProtection.ReadVerified(migrationProtection);
                    return selection.Select(i => SpaceDiagnostics.PreviewPackage(i, protection, op.Token)).ToList();
                }, op.Token);
                op.Token.ThrowIfCancellationRequested();
                if (report != diagnosticsReport || diagnosticsOperation != op) return;
                for (int i = 0; i < selection.Count; i++) selection[i].Review = results[i];
                diagnosticsStatus = "安全预览完成，未执行命令，未删除文件。";
            }
            catch (OperationCanceledException)
            {
                if (diagnosticsOperation == op) diagnosticsStatus = "已取消安全预览。";
            }
            catch (Exception ex)
            {
                if (diagnosticsOperation == op) diagnosticsStatus = "无法完成安全预览。" + ex.Message;
            }
            finally
            {
                bool current = diagnosticsOperation == op;
                if (current) diagnosticsOperation = null;
                op.Dispose();
                if (current && !closed) Render();
            }
        }
    }
}
