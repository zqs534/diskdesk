using System;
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
        private readonly IDiskHealthProvider diskHealthProvider;
        private DiskHealthReport healthReport;
        private CancellationTokenSource healthOperation;
        private string healthStatus = "";

        private void DiskHealth()
        {
            var actions = new WrapPanel();
            actions.Children.Add(ui.Button(healthOperation == null ? "重新检测" : "正在检测…", LoadDiskHealth,
                primary: true, available: healthOperation == null));
            if (healthOperation != null)
            {
                var currentOp = healthOperation;
                actions.Children.Add(ui.Button("取消检测", () =>
                {
                    if (healthOperation != currentOp) return;
                    try { currentOp.Cancel(); }
                    catch (ObjectDisposedException) { }
                }));
            }
            Heading("磁盘健康（SMART）",
                "通过 Windows 存储接口和 WMI 只读检测。支持的 NVMe 磁盘还会读取 SMART 健康日志。未提供的指标显示为未知。",
                actions);

            if (!String.IsNullOrEmpty(healthStatus)) AddNote(healthStatus);
            if (healthReport == null) return;
            if (!String.IsNullOrEmpty(healthReport.Notice)) AddNote(healthReport.Notice);

            int healthyCount = healthReport.Disks.Count(d => d.Level == DiskHealthLevel.Healthy);
            int warningCount = healthReport.Disks.Count(d => d.Level == DiskHealthLevel.Warning);
            int criticalCount = healthReport.Disks.Count(d => d.Level == DiskHealthLevel.Critical);
            int unknownCount = healthReport.Disks.Count(d => d.Level == DiskHealthLevel.Unknown);

            var summary = new StackPanel();
            summary.Children.Add(ui.Text("本机物理磁盘健康概览（共 " + healthReport.Disks.Count + " 块）", 17, ui.Ink, true));
            ui.LabelIn(summary, "健康 " + healthyCount + " 块 · 警告 " + warningCount + " 块 · 异常 " + criticalCount +
                " 块 · 未知 " + unknownCount + " 块 · 检测于 " + healthReport.CheckedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                13, ui.BlueInk, new Thickness(0, 6, 0, 0), true);
            ui.LabelIn(summary, "说明：状态“未知”表示未能拿到有效 SMART/可靠性指标，系统不会将未读取到指标的磁盘误报为“健康”。",
                12, ui.Muted, new Thickness(0, 4, 0, 0));
            content.Children.Add(ui.Card(summary));

            foreach (var disk in healthReport.Disks)
                content.Children.Add(DiskHealthCard(disk));
        }

        private Border DiskHealthCard(DiskHealthInfo disk)
        {
            var body = new StackPanel();
            var top = new DockPanel();
            var size = ui.Text(disk.Size, 15, ui.BlueInk, true);
            size.VerticalAlignment = VerticalAlignment.Center;
            size.Margin = new Thickness(12, 0, 0, 0);
            DockPanel.SetDock(size, Dock.Right);
            top.Children.Add(size);

            var titleRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            var pill = ui.Pill(disk.StatusLabel, disk.BadgeTheme);
            pill.Margin = new Thickness(0, 0, 9, 0);
            pill.VerticalAlignment = VerticalAlignment.Center;
            titleRow.Children.Add(pill);

            var prefix = String.IsNullOrWhiteSpace(disk.DeviceId) ? "" : "磁盘 " + disk.DeviceId + " · ";
            var title = ui.Text(prefix + disk.FriendlyName, 15, ui.Ink, true);
            title.VerticalAlignment = VerticalAlignment.Center;
            titleRow.Children.Add(title);
            top.Children.Add(titleRow);
            body.Children.Add(top);

            var windowsStatus = disk.PhysicalHealthStatus == 0 ? "正常" : disk.PhysicalHealthStatus == 1 ? "警告" :
                disk.PhysicalHealthStatus == 2 ? "异常" : "未知";
            var healthSignal = disk.NvmeWarning.HasValue
                ? "NVMe 关键警告：" + (disk.NvmeWarning.Value == 0 ? "无" : "0x" + disk.NvmeWarning.Value.ToString("X2"))
                : "SMART 故障预测：" + disk.PredictFailureDisplay;
            ui.LabelIn(body, "Windows 存储状态：" + windowsStatus + "  ·  接口：" + disk.BusType + "  ·  介质：" + disk.MediaType + "  ·  " + healthSignal,
                12, ui.Muted, new Thickness(0, 6, 0, 8));

            var metrics = new Grid();
            metrics.ColumnDefinitions.Add(new ColumnDefinition());
            metrics.ColumnDefinitions.Add(new ColumnDefinition());
            metrics.ColumnDefinitions.Add(new ColumnDefinition());
            metrics.ColumnDefinitions.Add(new ColumnDefinition());
            metrics.ColumnDefinitions.Add(new ColumnDefinition());
            AddHealthMetric(metrics, 0, "当前温度", disk.TemperatureDisplay);
            AddHealthMetric(metrics, 1, "通电时长", disk.PowerOnDisplay);
            AddHealthMetric(metrics, 2, disk.NvmeWarning.HasValue ? "寿命已用（估计）" : "磨损度", disk.WearDisplay);
            AddHealthMetric(metrics, 3, "读写错误", disk.ErrorsDisplay);
            AddHealthMetric(metrics, 4, "介质错误", disk.MediaErrorsDisplay);
            body.Children.Add(metrics);

            if (!String.IsNullOrEmpty(disk.DataSourceNote))
                ui.LabelIn(body, "数据源说明：" + disk.DataSourceNote, 12, ui.Brush("BadgeWarningText"), new Thickness(0, 8, 0, 0), true);

            if (disk.RiskReasons.Count > 0)
            {
                var warnBox = new Border
                {
                    Background = ui.Brush("NavigationSurface"),
                    BorderBrush = ui.Line,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = new Thickness(0, 10, 0, 0)
                };
                var stack = new StackPanel();
                stack.Children.Add(ui.Text("检出风险信号：", 12, ui.Ink, true));
                foreach (var reason in disk.RiskReasons)
                    ui.LabelIn(stack, "• " + reason, 12, ui.Ink, new Thickness(0, 3, 0, 0));
                warnBox.Child = stack;
                body.Children.Add(warnBox);
            }

            if (!String.IsNullOrEmpty(disk.DegradedReason))
                ui.LabelIn(body, "降级说明：" + disk.DegradedReason, 12, ui.Muted, new Thickness(0, 8, 0, 0));

            ui.LabelIn(body, "处理建议：" + disk.Advice, 13, ui.Ink, new Thickness(0, 8, 0, 0));
            return ui.Card(body);
        }

        private void AddHealthMetric(Grid grid, int col, string label, string value)
        {
            var box = new Border
            {
                Background = ui.Brush("NavigationSurface"),
                BorderBrush = ui.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 6, 9, 6),
                Margin = new Thickness(col == 0 ? 0 : 6, 0, 0, 0)
            };
            var stack = new StackPanel();
            stack.Children.Add(ui.Text(label, 11, ui.Muted));
            ui.LabelIn(stack, value, 13, ui.Ink, new Thickness(0, 3, 0, 0), true);
            box.Child = stack;
            Grid.SetColumn(box, col);
            grid.Children.Add(box);
        }

        private async void LoadDiskHealth()
        {
            if (healthOperation != null) return;
            var operation = new CancellationTokenSource();
            healthOperation = operation;
            healthStatus = "正在通过 Windows 存储与 WMI 接口只读读取磁盘健康信息…";
            Render();
            try
            {
                var report = await Task.Run(() => DiskHealthMonitor.Inspect(operation.Token, diskHealthProvider), operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                if (healthOperation != operation) return;
                healthReport = report;
                healthStatus = "";
            }
            catch (OperationCanceledException)
            {
                if (healthOperation == operation) healthStatus = "磁盘健康检测已取消。";
            }
            catch (Exception error)
            {
                if (healthOperation == operation) healthStatus = "磁盘健康检测失败：" + error.Message;
            }
            finally
            {
                if (healthOperation == operation) healthOperation = null;
                operation.Dispose();
                if (!closed && page == "磁盘健康") Render();
            }
        }
    }
}
