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

        private Border DiagnosticExportCard()
        {
            var panel = new StackPanel();
            var titleRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            var pill = ui.Pill("100% 本地只读", "BadgeInfo");
            pill.Margin = new Thickness(0, 0, 9, 0);
            titleRow.Children.Add(pill);
            titleRow.Children.Add(ui.Text("一键导出脱敏只读诊断报告", 17, ui.Ink, true));
            panel.Children.Add(titleRow);

            ui.LabelIn(panel, "汇总当前已采集的卷容量、分区布局、目录 Top 列表、大文件 Top 20、空间大户与已知用户文件夹、清理预览/演练及最近两次快照对比，支持导出 Markdown (.md) 或单文件网页 (.html)。尚未扫描的区块如实标注，绝不触发额外写操作。",
                13, ui.Muted, new Thickness(0, 6, 0, 8));

            var redactBox = new CheckBox
            {
                Content = "路径脱敏（默认开启，将路径中的本机用户名替换为 <USER>）",
                IsChecked = exportRedactPaths,
                IsEnabled = NativeIdle,
                Margin = new Thickness(0, 2, 0, 0)
            };
            AutomationProperties.SetName(redactBox, "路径脱敏");
            redactBox.Checked += (sender, args) => { exportRedactPaths = true; };
            redactBox.Unchecked += (sender, args) => { exportRedactPaths = false; };
            panel.Children.Add(redactBox);

            var actions = ui.Actions();
            actions.Children.Add(ui.Button("导出诊断报告", ExportDiagnosticReport, available: NativeIdle));
            if (!String.IsNullOrWhiteSpace(lastExportedReportPath) && File.Exists(lastExportedReportPath))
            {
                var exportedPath = lastExportedReportPath;
                actions.Children.Add(ui.Button("打开所在文件夹", () => OpenExportedReportLocation(exportedPath)));
            }
            panel.Children.Add(actions);

            if (!String.IsNullOrEmpty(exportNotice))
                ui.LabelIn(panel, exportNotice, 13, ui.BlueInk, new Thickness(0, 8, 0, 0), true);

            return ui.Card(panel);
        }

        private void ExportDiagnosticReport()
        {
            if (!NativeIdle) return;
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
                var data = BuildDiagnosticReportData();
                var options = new DiagnosticExportOptions { RedactUserPaths = exportRedactPaths };
                DiagnosticReportExporter.ExportToFile(dialog.FileName, data, options);
                lastExportedReportPath = dialog.FileName;
                exportNotice = "已导出只读诊断报告：" + dialog.FileName + (exportRedactPaths ? "（已对路径用户名脱敏）" : "（未脱敏原始路径）");
            }
            catch (Exception error)
            {
                exportNotice = "导出诊断报告失败：" + error.Message;
            }
            Render();
        }

        private DiagnosticReportData BuildDiagnosticReportData()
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

            try
            {
                var files = store.Files();
                if (files.Length >= 2)
                {
                    var afterSnap = store.Load(files[0]);
                    var beforeSnap = store.Load(files[1]);
                    data.SnapshotBefore = beforeSnap;
                    data.SnapshotAfter = afterSnap;
                    data.SnapshotDiff = SnapshotStore.CompareDetailed(beforeSnap, afterSnap);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (System.Runtime.Serialization.SerializationException) { }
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
