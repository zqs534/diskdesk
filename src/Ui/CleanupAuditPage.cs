using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace DiskDesk
{
    internal sealed partial class Workspace
    {
        private IReadOnlyList<CleanupAuditEntry> auditEntries;
        private string selectedAuditEntryId;
        private string auditWarning;
        private string auditStatus = "";

        private void CleanupAuditView()
        {
            if (auditEntries == null) LoadCleanupAudit(render: false);

            var headerActions = new WrapPanel();
            headerActions.Children.Add(ui.Button("刷新记录", () => LoadCleanupAudit(render: true), available: NativeIdle));
            headerActions.Children.Add(ui.Button("清空审计日志", ClearCleanupAudit,
                available: NativeIdle && auditEntries != null && auditEntries.Count > 0));
            Heading("清理审计",
                "记录常规清理、重复文件去重与构建产物清理的本地原子审计摘要（最多保留最近 200 条，保存在 " + auditLog.FilePath + "）。",
                headerActions);

            if (!String.IsNullOrEmpty(auditStatus)) AddNote(auditStatus);
            if (!String.IsNullOrEmpty(auditWarning))
            {
                var warnPanel = new StackPanel();
                warnPanel.Children.Add(ui.Pill("审计日志非阻断警告", "BadgeWarning"));
                ui.LabelIn(warnPanel, auditWarning, 13, ui.Brush("BadgeWarningText"), new Thickness(0, 6, 0, 0), true);
                content.Children.Add(ui.Card(warnPanel));
            }

            if (auditEntries == null || auditEntries.Count == 0)
            {
                var empty = new StackPanel();
                empty.Children.Add(ui.Text("暂无清理审计记录", 16, ui.Ink, true));
                ui.LabelIn(empty, "当您执行「可清理项」「重复文件」或「构建产物」的实际删除操作后，系统会自动在此留下带时间与结果明细的只读记录。",
                    13, ui.Muted, new Thickness(0, 8, 0, 0));
                content.Children.Add(ui.Card(empty));
                return;
            }

            var listCard = new StackPanel();
            listCard.Children.Add(ui.Text("最近审计记录（共 " + auditEntries.Count + " 条，按时间倒序）", 17, ui.Ink, true));
            var grid = ui.Table(auditEntries,
                "执行时间", "LocalTimeText",
                "模块", "Module",
                "状态", "StatusText",
                "数量统计", "SummaryCounts",
                "已删逻辑大小", "DeletedSizeText",
                "空间净变化", "FreeSpaceDeltaText",
                "目标范围", "Target");
            grid.Margin = new Thickness(0, 10, 0, 0);
            grid.Columns[0].Width = new DataGridLength(1.4, DataGridLengthUnitType.Star);
            grid.Columns[6].Width = new DataGridLength(2.2, DataGridLengthUnitType.Star);

            var current = auditEntries.FirstOrDefault(item => item.Id == selectedAuditEntryId) ?? auditEntries[0];
            grid.SelectedItem = current;
            listCard.Children.Add(grid);

            var detailPanel = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
            listCard.Children.Add(detailPanel);

            Action renderSelected = () =>
            {
                detailPanel.Children.Clear();
                var entry = grid.SelectedItem as CleanupAuditEntry;
                if (entry == null) return;
                selectedAuditEntryId = entry.Id;
                detailPanel.Children.Add(ui.Text(entry.Module + " · " + entry.LocalTimeText + " · " + entry.StatusText, 14, ui.BlueInk, true));
                var unprocessed = "未处理文件 " + entry.NotProcessedCount +
                    (entry.NotProcessedDirectoryCount > 0 ? "  ·  未处理目录 " + entry.NotProcessedDirectoryCount : "");
                ui.LabelIn(detailPanel, "目标范围：" + entry.Target + "  ·  " + entry.SummaryCounts +
                    "  ·  " + unprocessed +
                    "  ·  已删逻辑大小 " + entry.DeletedSizeText +
                    "  ·  可用空间净变化 " + entry.FreeSpaceDeltaText,
                    12, ui.Ink, new Thickness(0, 4, 0, 0));
                if (entry.Details != null && entry.Details.Count > 0)
                {
                    ui.LabelIn(detailPanel, "记录明细（删除 / 跳过 / 保留 / 失败原因）：", 12, ui.Muted, new Thickness(0, 8, 0, 4));
                    detailPanel.Children.Add(ui.List(entry.Details, 160));
                }
                else
                {
                    ui.LabelIn(detailPanel, "本次操作无跳过或异常明细。", 12, ui.Muted, new Thickness(0, 6, 0, 0));
                }
            };

            grid.SelectionChanged += (sender, args) => renderSelected();
            renderSelected();
            content.Children.Add(ui.Card(listCard));
        }

        private void LoadCleanupAudit(bool render)
        {
            string warn;
            auditEntries = auditLog.TryRead(out warn);
            auditWarning = warn;
            if (render)
            {
                auditStatus = "已刷新审计日志（共 " + auditEntries.Count + " 条）。";
                Render();
            }
        }

        private void ClearCleanupAudit()
        {
            if (!NativeIdle || auditEntries == null || auditEntries.Count == 0) return;
            if (!ui.ConfirmCommand("确认清空清理审计日志", "将清空本地保存的清理审计历史（不会影响磁盘上任何已保留或已清理的目录文件）。",
                "日志文件：" + auditLog.FilePath, "确认清空", danger: false))
                return;
            var warn = auditLog.TryClear();
            auditWarning = warn;
            if (warn == null)
            {
                auditEntries = new CleanupAuditEntry[0];
                selectedAuditEntryId = null;
                auditStatus = "已清空本地清理审计日志。";
            }
            Render();
        }
    }
}
