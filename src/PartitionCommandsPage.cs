using System;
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
        private PartitionGap selectedGap;
        private string createSize = "", newPartitionLetter, originalLetter, replacementLetter;
        private string createStatus, letterStatus;
        private NewDataPartitionPlan createPlan;
        private ChangeDriveLetterPlan letterPlan;

        private Border NewPartitionCard(char[] available)
        {
            var panel = new StackPanel();
            panel.Children.Add(Text("从未分配空间新建分区", 17, Ink, true));
            var gaps = PartitionGap.Options(layout.Disks);
            if (gaps.Count == 0)
            {
                LabelIn(panel, "未找到至少 64 MiB 的可用 GPT 未分配区域。", 13, Muted, new Thickness(0, 5, 0, 0));
                if (createStatus != null) LabelIn(panel, createStatus, 13, BlueInk, new Thickness(0, 7, 0, 0));
                return Card(panel);
            }
            bool idle = NativeIdle && layoutOperation == null;
            if (selectedGap != null)
            {
                var old = selectedGap;
                selectedGap = gaps.FirstOrDefault(gap => gap.DiskNumber == old.DiskNumber && gap.Offset == old.Offset
                    && gap.Capacity == old.Capacity && PartitionResizePlan.Same(gap.DiskId, old.DiskId)
                    && PartitionResizePlan.Same(gap.DevicePath, old.DevicePath));
            }
            var choices = new ComboBox { ItemsSource = gaps, SelectedItem = selectedGap, IsEnabled = idle, MinHeight = 33 };
            AutomationProperties.SetName(choices, "未分配区域");
            LabelIn(panel, "选择未分配区域，设置新建 NTFS 数据分区的容量和盘符。", 13, Muted, new Thickness(0, 5, 0, 4));
            panel.Children.Add(choices);
            var size = new TextBox { Width = 120, MinHeight = 29, Text = createSize, IsEnabled = idle };
            AutomationProperties.SetName(size, "新分区容量 MiB");
            var letter = VolumePick("新分区盘符", available.Select(item => item + ":"), newPartitionLetter, idle);
            var fields = Actions();
            fields.Children.Add(WithLabel("新分区容量 MiB", size));
            fields.Children.Add(WithLabel("新分区盘符", letter));
            panel.Children.Add(fields);
            var buttons = Actions();
            var preview = Button("预览新建分区", PrepareNewPartition, primary: true,
                available: idle && selectedGap != null && letter.SelectedItem != null);
            buttons.Children.Add(preview);
            var apply = AddPartitionConfirmation(buttons, "确认新建 NTFS 分区", CreatePartitionNow, createPlan != null, idle);
            panel.Children.Add(buttons);
            var status = AddPartitionStatus(panel, createStatus);
            Action changed = () =>
            {
                selectedGap = choices.SelectedItem as PartitionGap;
                createSize = size.Text;
                newPartitionLetter = letter.SelectedItem as string;
                createPlan = null;
                createStatus = null;
                status.Visibility = Visibility.Collapsed;
                if (apply != null) apply.Visibility = Visibility.Collapsed;
                preview.IsEnabled = idle && selectedGap != null && newPartitionLetter != null;
            };
            choices.SelectionChanged += (sender, args) => changed();
            letter.SelectionChanged += (sender, args) => changed();
            size.TextChanged += (sender, args) => changed();
            return Card(panel);
        }

        private Border ChangeLetterCard(char[] available)
        {
            var panel = new StackPanel();
            panel.Children.Add(Text("更改数据分区盘符", 17, Ink, true));
            LabelIn(panel, "更改后，引用旧盘符的快捷方式、安装路径和任务可能需要更新。", 13, Muted, new Thickness(0, 5, 0, 0));
            var choices = layout.Disks.Where(disk => disk.Style == 2 && !disk.Offline && !disk.ReadOnly && !disk.Clustered)
                .SelectMany(disk => disk.Partitions).Where(part => part.BasicData && part.Stable && !part.Boot && !part.System
                    && !part.Hidden && !part.Offline && !part.ReadOnly && !String.IsNullOrEmpty(part.Letter))
                .Select(part => part.Letter).Distinct().OrderBy(letter => letter).ToArray();
            bool idle = NativeIdle && layoutOperation == null;
            var source = VolumePick("原盘符", choices, originalLetter, idle);
            var target = VolumePick("目标盘符", available.Select(item => item + ":"), replacementLetter, idle);
            var fields = Actions();
            fields.Children.Add(WithLabel("原盘符", source));
            fields.Children.Add(WithLabel("目标盘符", target));
            panel.Children.Add(fields);
            var buttons = Actions();
            var preview = Button("预览更改盘符", PrepareDriveLetter, primary: true,
                available: idle && source.SelectedItem != null && target.SelectedItem != null);
            buttons.Children.Add(preview);
            var apply = AddPartitionConfirmation(buttons, "确认更改盘符", ChangeDriveLetterNow, letterPlan != null, idle);
            panel.Children.Add(buttons);
            var status = AddPartitionStatus(panel, letterStatus);
            Action changed = () =>
            {
                originalLetter = source.SelectedItem as string;
                replacementLetter = target.SelectedItem as string;
                letterPlan = null;
                letterStatus = null;
                status.Visibility = Visibility.Collapsed;
                if (apply != null) apply.Visibility = Visibility.Collapsed;
                preview.IsEnabled = idle && originalLetter != null && replacementLetter != null;
            };
            source.SelectionChanged += (sender, args) => changed();
            target.SelectionChanged += (sender, args) => changed();
            return Card(panel);
        }

        private static ComboBox VolumePick(string label, System.Collections.Generic.IEnumerable<string> letters, string selected, bool enabled)
        {
            var control = new ComboBox { Width = 120, MinHeight = 29, ItemsSource = letters.ToArray(), SelectedItem = selected, IsEnabled = enabled };
            AutomationProperties.SetName(control, label);
            return control;
        }

        private Button AddPartitionConfirmation(Panel buttons, string label, Action action, bool planned, bool idle)
        {
            if (!planned || !DiskLayout.IsElevated()) return null;
            var apply = Button(label, action, available: idle);
            SetDestructiveAppearance(apply);
            buttons.Children.Add(apply);
            return apply;
        }

        private static TextBlock AddPartitionStatus(Panel panel, string value)
        {
            var text = Text(value ?? "", 13, BlueInk, true);
            text.Margin = new Thickness(0, 7, 0, 0);
            text.Visibility = value == null ? Visibility.Collapsed : Visibility.Visible;
            AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
            panel.Children.Add(text);
            return text;
        }

        private async void PrepareNewPartition()
        {
            if (!NativeIdle || layoutOperation != null || selectedGap == null || newPartitionLetter == null) return;
            createPlan = null;
            long mib;
            if (!Int64.TryParse(createSize, NumberStyles.None, CultureInfo.InvariantCulture, out mib)
                || mib <= 0 || mib > Int64.MaxValue / PartitionGap.MiB)
            {
                createStatus = "请输入有效的整 MiB 容量。";
                Render();
                return;
            }
            var gap = selectedGap;
            char letter = newPartitionLetter[0];
            await RunPartitionCheck("正在复核未分配区域和目标盘符…", message => createStatus = message, async () =>
            {
                var plan = await Task.Run(() =>
                {
                    var disks = DiskLayout.ReadDisks(CancellationToken.None);
                    var available = PartitionCommands.AvailableLetters(disks);
                    var candidate = NewDataPartitionPlan.Create(gap, mib * PartitionGap.MiB, letter, available);
                    candidate.Verify(disks, available);
                    return candidate;
                });
                createPlan = plan;
                return "磁盘 " + gap.DiskNumber + " · 起点 " + Value(gap.Offset) + "\n新建 " + letter + ": · NTFS · " + Value(plan.Bytes);
            });
        }

        private async void PrepareDriveLetter()
        {
            if (!NativeIdle || layoutOperation != null || originalLetter == null || replacementLetter == null) return;
            letterPlan = null;
            var source = originalLetter;
            char target = replacementLetter[0];
            await RunPartitionCheck("正在复核卷状态和目标盘符…", message => letterStatus = message, async () =>
            {
                letterPlan = await Task.Run(() =>
                {
                    var state = DiskLayout.ReadResizeState(source, CancellationToken.None);
                    return ChangeDriveLetterPlan.Create(state, target, PartitionCommands.AvailableLetters(DiskLayout.ReadDisks(CancellationToken.None)));
                });
                return "磁盘 " + letterPlan.DiskNumber + " · " + source + " → " + target + ": · 分区容量 " + Units.Size(letterPlan.Bytes);
            });
        }

        private async void CreatePartitionNow()
        {
            var plan = createPlan;
            if (!NativeIdle || layoutOperation != null || plan == null || !DiskLayout.IsElevated()) return;
            string message = "在磁盘 " + plan.Gap.DiskNumber + " 的指定未分配区域新建 " + plan.Letter + ":？\n"
                + "起点 " + Value(plan.Gap.Offset) + "\n容量 " + Value(plan.Bytes) + "\nWindows 将对新分区使用 NTFS。";
            if (!ConfirmPartitionCommand("确认新建分区", message)) return;
            createPlan = null;
            await RunPartitionCheck("Windows 正在新建并格式化指定分区…", status => createStatus = status, async () =>
            {
                await Task.Run(() => PartitionCommands.Create(plan));
                return "Windows 已确认新建 " + plan.Letter + ": NTFS 数据分区。";
            }, applying: true);
        }

        private async void ChangeDriveLetterNow()
        {
            var plan = letterPlan;
            if (!NativeIdle || layoutOperation != null || plan == null || !DiskLayout.IsElevated()) return;
            if (!ConfirmPartitionCommand("确认更改盘符", "把磁盘 " + plan.DiskNumber + " 的 " + plan.OriginalLetter + " 更改为 " + plan.Letter
                + ":？\n引用旧盘符的程序和快捷方式可能需要更新。")) return;
            letterPlan = null;
            await RunPartitionCheck("Windows 正在更改盘符…", status => letterStatus = status, async () =>
            {
                await Task.Run(() => PartitionCommands.ChangeLetter(plan));
                return "Windows 已确认 " + plan.OriginalLetter + " → " + plan.Letter + ":。";
            }, applying: true);
        }

        private bool ConfirmPartitionCommand(string title, string message)
        {
            return MessageBox.Show(window, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        private async Task RunPartitionCheck(string pending, Action<string> status, Func<Task<string>> work, bool applying = false)
        {
            nativeBusy = true;
            nativeApplying = applying;
            status(pending);
            Render();
            try { status(await work()); }
            catch (Exception error) { status(error.Message + (applying ? " 请核对刷新后的磁盘布局。" : "")); }
            finally
            {
                nativeBusy = nativeApplying = false;
                if (!closed && applying) LoadLayout();
                else if (!closed && page == "磁盘分区") Render();
            }
        }
    }
}
