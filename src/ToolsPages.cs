using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using Forms = System.Windows.Forms;

namespace DiskDesk
{
    internal sealed partial class Workspace
    {
        private string migrationSource = "";
        private string migrationParent = "";
        private string migrationStatus = "";
        private string migratedFolder;
        private CopyPlan migrationPlan;
        private CancellationTokenSource migrationOperation;
        private bool copying;
        private bool closeAfterCopy;
        private TextBlock migrationProgress;
        private CancellationTokenSource layoutOperation;
        private LayoutView layout;
        private string layoutStatus = "";
        private string transferInput;

        private void Migration()
        {
            migrationProgress = null;
            Heading("软件迁移", "预检 Win32 软件、复制绿色软件，或移动受支持的商店应用。");
            content.Children.Add(Win32MigrationCard());
            var settings = new StackPanel();
            settings.Children.Add(Text("绿色软件复制", 17, Ink, true));
            var source = PathField(settings, "绿色软件目录", migrationSource, "请选择绿色软件目录");
            var parent = PathField(settings, "目标父目录", migrationParent, "请选择目标父目录");
            LabelIn(settings, "将在目标父目录下创建同名文件夹。源目录和现有快捷方式会保留。", 12, Muted, new Thickness(0, 9, 0, 0));
            var buttons = Actions();
            var check = Button("检查迁移方案", () => PrepareCopy(), primary: migrationPlan == null,
                available: ReadyToPrepare());
            buttons.Children.Add(check);
            if (migrationOperation != null)
                buttons.Children.Add(Button(copying ? "取消复制" : "取消检查", () => migrationOperation.Cancel()));
            settings.Children.Add(buttons);
            content.Children.Add(Card(settings));
            if (scanOperation != null)
                LabelIn(content, "C 盘扫描完成或取消后，即可检查迁移方案。", 13, Muted, new Thickness(0, 0, 0, 10));

            var message = Text(migrationStatus, 13, BlueInk);
            AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
            migrationProgress = message;
            var messageCard = Card(message, Pale, 11);
            messageCard.Visibility = String.IsNullOrEmpty(migrationStatus) ? Visibility.Collapsed : Visibility.Visible;
            content.Children.Add(messageCard);
            var preview = migrationPlan == null ? null : MigrationPreview(migrationPlan);
            if (preview != null) content.Children.Add(preview);
            if (migratedFolder != null)
            {
                var done = new StackPanel();
                done.Children.Add(Text("复制和校验完成", 17, Ink, true));
                LabelIn(done, migratedFolder, 13, Muted, new Thickness(0, 7, 0, 11));
                done.Children.Add(Button("打开目标文件夹", () => OpenFolderPath(migratedFolder)));
                content.Children.Add(Card(done));
            }

            content.Children.Add(StoreMigrationCard());
            source.TextChanged += (sender, args) =>
            {
                migrationSource = source.Text;
                PathsChanged(preview, messageCard, message, check);
            };
            parent.TextChanged += (sender, args) =>
            {
                migrationParent = parent.Text;
                PathsChanged(preview, messageCard, message, check);
            };
        }

        private bool ReadyToPrepare()
        {
            return NativeIdle &&
                !String.IsNullOrWhiteSpace(migrationSource) && !String.IsNullOrWhiteSpace(migrationParent);
        }

        private void PathsChanged(Border preview, Border status, TextBlock message, Button check)
        {
            if (migrationPlan != null)
            {
                migrationPlan = null;
                migrationStatus = "路径已更改，请重新检查迁移方案。";
                if (preview != null) preview.Visibility = Visibility.Collapsed;
                message.Text = migrationStatus;
                status.Visibility = Visibility.Visible;
            }
            check.IsEnabled = ReadyToPrepare();
        }

        private TextBox PathField(StackPanel panel, string label, string value, string prompt, bool editable = true)
        {
            LabelIn(panel, label, 13, Ink, new Thickness(0, 11, 0, 4), true);
            var field = new TextBox
            {
                Text = value, Padding = new Thickness(9, 6, 9, 6), MinHeight = 38,
                BorderBrush = Line, VerticalContentAlignment = VerticalAlignment.Center, IsReadOnly = !editable || migrationOperation != null
            };
            AutomationProperties.SetName(field, label);
            var row = new DockPanel();
            var browse = Button("浏览", () =>
            {
                using (var picker = new Forms.FolderBrowserDialog
                {
                    Description = prompt, ShowNewFolderButton = false,
                    SelectedPath = field.Text.Trim()
                })
                {
                    var handle = new WindowInteropHelper(window).Handle;
                    if (picker.ShowDialog(new NativeOwner(handle)) == Forms.DialogResult.OK) field.Text = picker.SelectedPath;
                }
            }, available: editable && migrationOperation == null);
            AutomationProperties.SetName(browse, "浏览" + label);
            browse.Margin = new Thickness(9, 0, 0, 0);
            DockPanel.SetDock(browse, Dock.Right);
            row.Children.Add(browse);
            row.Children.Add(field);
            panel.Children.Add(row);
            return field;
        }

        private Border MigrationPreview(CopyPlan plan)
        {
            var body = new StackPanel();
            body.Children.Add(Text("迁移预览", 17, Ink, true));
            LabelIn(body, "复制到  " + plan.Destination, 14, Ink, new Thickness(0, 8, 0, 3));
            LabelIn(body, plan.FileCount.ToString("N0") + " 个文件 · " + Units.Size(plan.Bytes) + "  ·  目标可用 " + Units.Size(plan.Available),
                13, Muted, new Thickness(0, 4, 0, 6));
            body.Children.Add(Text(plan.Block ?? "复制后会逐个校验文件内容，校验通过后才生成目标文件夹。", 13, Muted));
            var actions = Actions();
            actions.Children.Add(Button("复制并校验", BeginCopy, primary: true, available: plan.Block == null && NativeIdle));
            body.Children.Add(actions);
            return Card(body);
        }

        private async void PrepareCopy()
        {
            if (!ReadyToPrepare()) return;
            var operation = new CancellationTokenSource();
            var source = migrationSource;
            var parent = migrationParent;
            migrationOperation = operation;
            migrationPlan = null;
            migratedFolder = null;
            migrationStatus = "正在检查文件、目标路径和剩余空间…";
            Render();
            try
            {
                var prepared = await Task.Run(() => PortableCopy.Prepare(source, parent, operation.Token));
                operation.Token.ThrowIfCancellationRequested();
                migrationPlan = prepared;
                migrationStatus = "";
            }
            catch (OperationCanceledException) { migrationStatus = "已取消检查。"; }
            catch (Exception error) { migrationStatus = "无法生成迁移方案：" + error.Message; }
            finally
            {
                migrationOperation = null;
                operation.Dispose();
                if (!closed) Render();
            }
        }

        private async void BeginCopy()
        {
            var plan = migrationPlan;
            if (plan == null || plan.Block != null || !NativeIdle) return;
            var operation = new CancellationTokenSource();
            migrationOperation = operation;
            copying = true;
            migrationStatus = "正在复核源目录与目标位置…";
            Render();
            var progress = new Progress<string>(line =>
            {
                if (migrationOperation != operation || operation.IsCancellationRequested) return;
                migrationStatus = line;
                if (page == "软件迁移" && migrationProgress != null) migrationProgress.Text = line;
            });
            bool failed = false;
            try
            {
                await Task.Run(() => PortableCopy.Execute(plan, operation.Token, ((IProgress<string>)progress).Report));
                migratedFolder = plan.Destination;
                migrationStatus = "";
                migrationPlan = null;
            }
            catch (OperationCanceledException) { migrationStatus = "复制已取消，源目录可继续使用。"; }
            catch (Exception error)
            {
                failed = true;
                migrationPlan = null;
                migrationStatus = "复制未完成：" + error.Message;
            }
            finally
            {
                copying = false;
                migrationOperation = null;
                operation.Dispose();
                if (!closed)
                {
                    if (closeAfterCopy)
                    {
                        if (failed) MessageBox.Show(window, migrationStatus, "软件迁移");
                        window.Close();
                    }
                    else Render();
                }
            }
        }

        private void CancelCopyBeforeClosing(object sender, CancelEventArgs args)
        {
            if (!copying || migrationOperation == null) return;
            args.Cancel = true;
            closeAfterCopy = true;
            migrationStatus = "正在取消复制并整理临时目录…";
            if (migrationProgress != null) migrationProgress.Text = migrationStatus;
            migrationOperation.Cancel();
        }

        private void OpenFolderPath(string path)
        {
            try { Process.Start("explorer.exe", "\"" + path + "\""); }
            catch (Exception error) { MessageBox.Show(window, error.Message, "无法打开文件夹"); }
        }

        private sealed class NativeOwner : Forms.IWin32Window
        {
            public IntPtr Handle { get; private set; }
            public NativeOwner(IntPtr handle) { Handle = handle; }
        }

        private void Partitions()
        {
            var actions = new WrapPanel();
            actions.Children.Add(Button("刷新磁盘布局", LoadLayout, available: layoutOperation == null && !nativeBusy));
            actions.Children.Add(Button("打开磁盘管理", OpenDiskManagement, primary: true, available: !nativeApplying));
            Heading("磁盘分区", "按磁盘查看布局，预览新建分区、调整容量或更改盘符。", actions);
            if (layout == null)
            {
                if (!String.IsNullOrEmpty(layoutStatus)) AddNote(layoutStatus);
                return;
            }
            if (!String.IsNullOrEmpty(layoutStatus)) AddNote(layoutStatus);
            var availableLetters = PartitionCommands.AvailableLetters(layout.Disks);
            content.Children.Add(ResizeCard());
            content.Children.Add(NewPartitionCard(availableLetters));
            content.Children.Add(ChangeLetterCard(availableLetters));
            var advice = new StackPanel();
            var state = layout.CDrive.State;
            string label = state == ExtensionState.Supported ? "Windows 查询支持扩展" : state == ExtensionState.Blocked ? "当前无法直接扩展" : "需要在磁盘管理中确认";
            advice.Children.Add(Text("C 盘扩展条件", 17, Ink, true));
            var badge = Pill(label, state == ExtensionState.Supported ? "#E8F5EE" : "#FFF2DF", state == ExtensionState.Supported ? "#17674D" : "#774509");
            badge.Margin = new Thickness(0, 8, 0, 6);
            advice.Children.Add(badge);
            advice.Children.Add(Text(layout.CDrive.Detail, 13, Ink));
            foreach (var note in layout.Notes) LabelIn(advice, note, 12, Muted, new Thickness(0, 5, 0, 0));
            content.Children.Add(Card(advice));
            foreach (var disk in layout.Disks) content.Children.Add(DiskCard(disk));
            if (layout.Disks.SelectMany(disk => disk.Partitions).Any(part => part.Letter == "F:"))
                content.Children.Add(TransferPreview());
            if (layout.Disks.Count == 0) AddNote("Windows 未返回物理磁盘。");
            LabelIn(content, "读取于 " + layout.ReadAt.ToString("yyyy-MM-dd HH:mm:ss") + " · 未分配区域按分区边界估算，图中略去很小的对齐间隙。",
                12, Muted, new Thickness(0, 0, 0, 0));
        }

        private Border DiskCard(LayoutDisk disk)
        {
            var panel = new StackPanel();
            panel.Children.Add(Text("磁盘 " + disk.Number + "  ·  " + SnapshotStore.Known(disk.Name), 17, Ink, true));
            LabelIn(panel, disk.StyleName + "  ·  " + Units.Size(disk.Bytes) +
                (disk.Offline ? "  ·  脱机" : "") + (disk.ReadOnly ? "  ·  只读" : ""), 13, Muted, new Thickness(0, 4, 0, 10));
            var segments = DiskLayout.Segments(disk);
            if (segments.Count == 0)
            {
                panel.Children.Add(Text("当前没有可显示的分区。", 13, Muted));
                return Card(panel);
            }
            panel.Children.Add(PartitionBar(disk.Bytes, segments));
            panel.Children.Add(Table(segments.Select(segment => new
            {
                Title = segment.IsGap ? "未分配（估算）" : "分区 " + segment.Partition.Number,
                Letter = segment.IsGap || String.IsNullOrEmpty(segment.Partition.Letter) ? "—" : segment.Partition.Letter,
                Type = segment.IsGap ? "未分配" : segment.Partition.Type,
                DisplaySize = Units.Size(segment.Bytes),
                Start = segment.Offset
            }).ToList(), "区域", "Title", "盘符", "Letter", "类型", "Type", "容量", "DisplaySize", "起始字节", "Start"));
            return Card(panel);
        }

        private static Grid PartitionBar(long diskBytes, System.Collections.Generic.IEnumerable<LayoutSegment> segments)
        {
            var bar = new Grid { Height = 36, Margin = new Thickness(0, 0, 0, 10) };
            foreach (var segment in segments)
            {
                var index = bar.ColumnDefinitions.Count;
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(1, segment.Bytes), GridUnitType.Star), MinWidth = 6 });
                var inside = Text(segment.Label, 12, segment.Label == "C:" ? White : Ink, true);
                inside.TextWrapping = TextWrapping.NoWrap;
                inside.TextTrimming = TextTrimming.CharacterEllipsis;
                inside.HorizontalAlignment = HorizontalAlignment.Center;
                inside.VerticalAlignment = VerticalAlignment.Center;
                var tile = new Border
                {
                    Background = segment.Label == "C:" ? Blue : segment.IsGap ? BrushOf("#FFE7B8")
                        : segment.Label == "F:" ? BrushOf("#D4E2FE") : Pale,
                    BorderBrush = White, BorderThickness = new Thickness(0, 0, 1, 0),
                    Child = segment.Bytes > diskBytes / (segment.Label.Length <= 2 ? 38 : 12) ? inside : null,
                    ToolTip = segment.Label + "  ·  " + Units.Size(segment.Bytes)
                };
                Grid.SetColumn(tile, index);
                bar.Children.Add(tile);
            }
            return bar;
        }

        private Border TransferPreview()
        {
            var card = new StackPanel();
            card.Children.Add(Text("F 盘划给 C 盘预览", 17, Ink, true));
            var row = Actions();
            var label = Text("从 F 盘划出", 13, Ink, true);
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Margin = new Thickness(0, 0, 8, 0);
            row.Children.Add(label);
            if (transferInput == null) transferInput = TransferPlan.SuggestedGiB(layout).ToString(CultureInfo.InvariantCulture);
            var input = new TextBox
            {
                Text = transferInput, Width = 80, Height = 38, MaxLength = 8, Padding = new Thickness(8, 6, 8, 6),
                VerticalContentAlignment = VerticalAlignment.Center, BorderBrush = Line
            };
            AutomationProperties.SetName(input, "划出容量 GiB");
            row.Children.Add(input);
            var unit = Text("GiB", 13, Ink);
            unit.VerticalAlignment = VerticalAlignment.Center;
            unit.Margin = new Thickness(8, 0, 13, 0);
            row.Children.Add(unit);
            var results = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
            Action update = () => UpdateTransferPreview(input.Text, results);
            row.Children.Add(Button("更新预览", update, primary: true));
            card.Children.Add(row);
            card.Children.Add(results);
            input.TextChanged += (sender, args) =>
            {
                transferInput = input.Text;
                results.Children.Clear();
                results.Children.Add(Text("点击「更新预览」查看此容量对应的布局。", 13, Muted));
            };
            input.KeyDown += (sender, args) =>
            {
                if (args.Key == Key.Enter) { update(); args.Handled = true; }
            };
            update();
            return Card(card);
        }

        private void UpdateTransferPreview(string value, StackPanel panel)
        {
            panel.Children.Clear();
            int gib;
            if (!Int32.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out gib) || gib <= 0)
            {
                panel.Children.Add(Text("请输入大于 0 的整 GiB 数。", 13, Muted));
                return;
            }
            var preview = TransferPlan.Create(layout, gib * TransferPlan.GiB);
            if (preview.Error != null)
            {
                panel.Children.Add(Text(preview.Error, 13, Muted));
                return;
            }
            LabelIn(panel, "C 盘容量  " + Units.Size(preview.OriginalTargetCap) + " → " + Units.Size(preview.TargetCap)
                + "（+" + Units.Size(preview.Amount) + "）", 16, BlueInk, new Thickness(0, 0, 0, 4), true);
            LabelIn(panel, "F 盘容量  " + Units.Size(preview.OriginalDonorCap) + " → " + Units.Size(preview.DonorCap)
                + " · 预计剩余  " + Units.Size(preview.DonorFree), 13, Ink, new Thickness(0, 0, 0, 3));
            LabelIn(panel, "C 盘预计剩余  " + Units.Size(preview.OriginalTargetFree) + " → " + Units.Size(preview.TargetFree)
                + " · 以当前卷使用量估算", 13, Muted, new Thickness(0, 0, 0, 5));

            PreviewBar(panel, "当前布局", preview, preview.Current);
            PreviewBar(panel, "只压缩 F 盘的布局（示意）", preview, preview.ShrinkOnly);
            LabelIn(panel, "橙色空间在 F 盘右侧。只压缩 F 盘，C 盘增加 0 GiB。", 12, Muted, new Thickness(0, 0, 0, 5));
            PreviewBar(panel, "目标布局（移动或重建 F 盘后）", preview, preview.Target);
            if (preview.ShrinkLimit.HasValue)
            {
                var limit = "Windows 查询到 F 盘当前最多可压缩 " + Units.Size(preview.ShrinkLimit.Value) + "。";
                if (preview.Amount > preview.ShrinkLimit.Value) limit += "当前预览的容量超过此上限。";
                LabelIn(panel, limit, 13, Muted, new Thickness(0, 0, 0, 4));
            }
            else LabelIn(panel, "当前权限下未能读取 Windows 的 F 盘压缩上限，目标容量尚未获系统确认。", 13, Muted, new Thickness(0, 0, 0, 4));
            if (preview.HasPageFile == true)
            {
                LabelIn(panel, "F 盘上有正在使用的 Windows 分页文件，实际调整前需要处理。", 13, BrushOf("#774509"), new Thickness(0, 0, 0, 4), true);
                if (preview.PageFileBytes > 0 && preview.TargetFreeDeltaWithPageFile.HasValue)
                {
                    var delta = preview.TargetFreeDeltaWithPageFile.Value;
                    var effect = delta < 0 ? "减少 " + Units.Size(-delta) : delta == 0 ? "基本相同" : "增加 " + Units.Size(delta);
                    LabelIn(panel, "若把同样大小的分页文件（" + Units.Size(preview.PageFileBytes.Value)
                        + "）移到 C 盘，C 盘预计可用空间比现在" + effect + "。", 12, Muted, new Thickness(0, 0, 0, 4));
                }
            }
            else if (preview.HasPageFile == null)
                LabelIn(panel, "未能读取 F 盘的分页文件使用状态。", 13, Muted, new Thickness(0, 0, 0, 4));
            panel.Children.Add(Text("此处只计算布局。实际调整前需确认 F 盘备份、加密状态和可调整范围。", 12, Muted));
        }

        private static void PreviewBar(StackPanel panel, string label, TransferPlan preview, System.Collections.Generic.IEnumerable<LayoutSegment> segments)
        {
            LabelIn(panel, label, 13, Ink, new Thickness(0, 6, 0, 4), true);
            panel.Children.Add(PartitionBar(preview.Disk.Bytes, segments));
        }

        private async void LoadLayout()
        {
            if (layoutOperation != null) return;
            resizePlan = null;
            createPlan = null;
            letterPlan = null;
            var operation = new CancellationTokenSource();
            layoutOperation = operation;
            layoutStatus = "正在读取 Windows 分区布局…";
            if (page == "磁盘分区") Render();
            try
            {
                layout = await Task.Run(() => DiskLayout.Read(operation.Token));
                layoutStatus = "";
            }
            catch (OperationCanceledException) { layoutStatus = "已取消读取布局。"; }
            catch (Exception error) { layoutStatus = "Windows 分区查询未完成：" + error.Message; }
            finally
            {
                layoutOperation = null;
                operation.Dispose();
                if (!closed && page == "磁盘分区") Render();
            }
        }

        private void OpenDiskManagement()
        {
            var file = Path.Combine(Environment.SystemDirectory, "diskmgmt.msc");
            try { Process.Start(new ProcessStartInfo(file) { UseShellExecute = true }); }
            catch (Exception error) { MessageBox.Show(window, error.Message, "无法打开 Windows 磁盘管理"); }
        }
    }
}
