using Microsoft.Win32;
using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace DiskDesk
{
    internal sealed partial class Workspace
    {
        private bool exportRedactPaths = true;
        private string exportNotice = "";
        private string lastExportedReportPath;

        private Border DiagnosticExportCard(bool compact = false)
        {
            var panel = new StackPanel();
            var titleRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            var pill = ui.Pill("100% 本地只读", "BadgeInfo");
            pill.Margin = new Thickness(0, 0, 9, 0);
            titleRow.Children.Add(pill);
            titleRow.Children.Add(ui.Text("导出只读诊断报告", compact ? 15 : 17, ui.Ink, true));
            panel.Children.Add(titleRow);

            const string fullDescription = "汇总当前已采集的卷容量、分区布局、目录 Top 列表、大文件 Top 20、空间大户与已知用户文件夹、清理预览/演练、多期容量趋势及最近两次快照对比，支持导出 Markdown (.md) 或单文件网页 (.html)。尚未扫描的区块如实标注，绝不触发额外写操作。";
            var summaryText = ui.Text(compact ? "支持导出 .md / 单文件 .html（未采集项如实标注，不写入本机）" : fullDescription,
                compact ? 12 : 13, ui.Muted);
            summaryText.Margin = new Thickness(0, compact ? 8 : 6, 0, compact ? 6 : 8);
            if (compact)
            {
                summaryText.ToolTip = fullDescription;
            }
            panel.Children.Add(summaryText);

            var redactBox = new CheckBox
            {
                Content = "路径脱敏（将路径中的用户名替换为 <USER>）",
                IsChecked = exportRedactPaths,
                IsEnabled = NativeIdle,
                ToolTip = "默认开启，分享排查报告时隐藏当前用户名",
                Margin = new Thickness(0, 2, 0, 0)
            };
            AutomationProperties.SetName(redactBox, "路径脱敏");
            redactBox.Checked += (sender, args) => { exportRedactPaths = true; };
            redactBox.Unchecked += (sender, args) => { exportRedactPaths = false; };
            panel.Children.Add(redactBox);

            var actions = ui.Actions();
            if (compact) actions.Margin = new Thickness(0, 10, 0, 0);
            var exportBtn = ui.Button("导出诊断报告", ExportDiagnosticReport, available: NativeIdle);
            bool hasExported = !String.IsNullOrWhiteSpace(lastExportedReportPath) && File.Exists(lastExportedReportPath);
            if (!hasExported) exportBtn.Margin = new Thickness(0);
            actions.Children.Add(exportBtn);
            if (hasExported)
            {
                var exportedPath = lastExportedReportPath;
                var openBtn = ui.Button("打开所在文件夹", () => OpenExportedReportLocation(exportedPath));
                openBtn.Margin = new Thickness(0);
                actions.Children.Add(openBtn);
            }
            panel.Children.Add(actions);

            if (!String.IsNullOrEmpty(exportNotice))
                ui.LabelIn(panel, exportNotice, compact ? 12 : 13, ui.BlueInk, new Thickness(0, 8, 0, 0), true);

            var card = ui.Card(panel);
            if (compact) card.Padding = new Thickness(16);
            return card;
        }

        private bool loadingReport;

        private async void ExportDiagnosticReport()
        {
            if (!NativeIdle || loadingReport) return;
            var dialog = new SaveFileDialog
            {
                Title = "导出只读磁盘诊断报告",
                Filter = "Markdown 报告 (*.md)|*.md|独立网页报告 (*.html)|*.html",
                DefaultExt = ".md",
                AddExtension = true,
                FileName = "DiskDesk-诊断报告-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")
            };
            if (dialog.ShowDialog(window) != true || String.IsNullOrWhiteSpace(dialog.FileName)) return;

            try
            {
                loadingReport = true;
                var drive = scanDrive;
                var options = new DiagnosticExportOptions { RedactUserPaths = exportRedactPaths };
                var series = await System.Threading.Tasks.Task.Run(() =>
                    SnapshotHistory.Read(store, drive, System.Threading.CancellationToken.None));
                if (closed) return;
                if (drive != scanDrive) throw new IOException("所选卷已更改，请重新导出。");
                var data = BuildDiagnosticReportData(series);
                DiagnosticReportExporter.ExportToFile(dialog.FileName, data, options);
                lastExportedReportPath = dialog.FileName;
                exportNotice = "已导出只读诊断报告：" + dialog.FileName + (exportRedactPaths ? "（已对路径用户名脱敏）" : "（未脱敏原始路径）");
            }
            catch (Exception error)
            {
                exportNotice = "导出诊断报告失败：" + error.Message;
            }
            finally { loadingReport = false; }
            Render();
        }

        private DiagnosticReportData BuildDiagnosticReportData(SnapshotHistory loadedHistory = null)
        {
            var data = new DiagnosticReportData
            {
                GeneratedAt = DateTime.Now,
                TargetDrive = scanDrive,
                Volumes = volumes,
                Layout = layout,
                DiskHealth = healthReport,
                Scan = lastDriveScan,
                SpaceDiagnostics = diagnosticsReport,
                CleanupPreview = cleanup,
                LatestRehearsal = rehearsal ?? rehearsalHistory.OrderByDescending(r => r.CompletedAt).FirstOrDefault()
            };

            var series = loadedHistory ?? SnapshotHistory.Read(store, scanDrive, System.Threading.CancellationToken.None);
            data.History = series;
            data.SnapshotLoadWarning = series.Warning;
            if (series.Previous != null && series.Latest != null)
            {
                data.SnapshotBefore = series.Previous;
                data.SnapshotAfter = series.Latest;
                data.SnapshotDiff = SnapshotStore.CompareDetailed(series.Previous, series.Latest);
            }
            return data;
        }

        private void OpenExportedReportLocation(string path)
        {
            try
            {
                if (File.Exists(path)) OpenExplorer(path, true);
                else
                {
                    var dir = Path.GetDirectoryName(path);
                    if (!String.IsNullOrEmpty(dir)) OpenExplorer(dir);
                }
            }
            catch (Exception error)
            {
                MessageBox.Show(window, error.Message, "无法打开报告所在文件夹");
            }
        }
    }
}
