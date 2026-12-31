using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace DiskDesk
{
    internal sealed partial class Workspace
    {
        private const int TreePageSize = 32;
        private string treeTerm = "";
        private int treeFilter, treeSort;
        private bool treeRecursive = true;
        private TextBox treeSearchBox;
        private CancellationTokenSource treeQuery;

        private void CancelTreeQuery()
        {
            var previous = treeQuery;
            treeQuery = null;
            if (previous != null) previous.Cancel();
        }

        private void ResetTreeQuery()
        {
            CancelTreeQuery();
            treeTerm = "";
            treeFilter = 0;
        }

        private void HandleTreeKeys(object sender, KeyEventArgs e)
        {
            var combo = e.OriginalSource as ComboBox;
            if (combo != null && combo.IsDropDownOpen) return;
            if (TreeShortcut(e.Key, Keyboard.Modifiers)) e.Handled = true;
        }

        private bool TreeShortcut(Key key, ModifierKeys modifiers)
        {
            if (page != AnalysisPage || (tab != "目录占用" && tab != "空间地图")) return false;
            if (key == Key.F && modifiers == ModifierKeys.Control)
            {
                if (treeNode == null || treeNode.Children.Count == 0) return false;
                if (tab == "空间地图") Show(AnalysisPage, "目录占用");
                if (treeSearchBox == null) return false;
                treeSearchBox.BringIntoView();
                treeSearchBox.Focus();
                treeSearchBox.SelectAll();
                return true;
            }
            if (key != Key.Escape || modifiers != ModifierKeys.None) return false;
            if (treeSearchBox != null && treeSearchBox.Text.Length != 0)
            {
                treeSearchBox.Clear();
                return true;
            }
            if (treeSearchBox != null && treeFilter != 0)
            {
                treeFilter = 0;
                Render();
                return true;
            }
            if (treeNode == null || treeNode.Parent == null) return false;
            DrillIntoTree(treeNode.Parent);
            return true;
        }

        private void AddTreeSearch(StackPanel panel, long basis, bool volume)
        {
            var toolbar = new WrapPanel { Margin = new Thickness(0, 8, 0, 4) };
            var search = treeSearchBox = new TextBox { Text = treeTerm, Width = 218, Height = 36,
                ToolTip = "输入名称或含反斜杠的路径片段。Ctrl+F 聚焦，Esc 清空或返回上级。" };
            var order = new ComboBox { ItemsSource = new[] { "体积从大到小", "体积从小到大", "按名称", "按文件数" },
                SelectedIndex = treeSort, Width = 146, Height = 36 };
            var minimum = new ComboBox { ItemsSource = new[] { "全部目录", "非空目录", "≥ 100 MiB", "≥ 1 GiB" },
                SelectedIndex = treeFilter, Width = 127, Height = 36 };
            AutomationProperties.SetName(search, "搜索目录");
            AutomationProperties.SetName(order, "目录排序");
            AutomationProperties.SetName(minimum, "筛选体积");
            toolbar.Children.Add(ui.WithLabel("搜索目录  Ctrl+F", search));
            toolbar.Children.Add(ui.WithLabel("排序", order));
            toolbar.Children.Add(ui.WithLabel("体积", minimum));
            var recurse = new CheckBox { Content = "搜索所有下级目录", IsChecked = treeRecursive,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 7, 8, 7) };
            toolbar.Children.Add(recurse);
            panel.Children.Add(toolbar);
            var host = new StackPanel();
            panel.Children.Add(host);
            Action<bool> update = debounce =>
            {
                if (search != treeSearchBox || minimum.SelectedIndex < 0 || order.SelectedIndex < 0) return;
                treeTerm = search.Text;
                treeFilter = minimum.SelectedIndex;
                treeSort = order.SelectedIndex;
                treeRecursive = recurse.IsChecked == true;
                QueryTree(host, basis, volume, debounce);
            };
            search.TextChanged += (s, e) => update(true);
            minimum.SelectionChanged += (s, e) => update(false);
            order.SelectionChanged += (s, e) => update(false);
            recurse.Checked += (s, e) => update(false);
            recurse.Unchecked += (s, e) => update(false);
            update(false);
        }

        private async void QueryTree(StackPanel host, long basis, bool volume, bool debounce)
        {
            CancelTreeQuery();
            var root = treeNode;
            var term = treeTerm;
            var order = (DirectoryOrder)treeSort;
            bool recurse = treeRecursive;
            long minimum = new long[] { 0, 1, 100L << 20, 1L << 30 }[treeFilter];
            if (String.IsNullOrWhiteSpace(term) && minimum == 0 && order == DirectoryOrder.Largest)
            {
                RenderTreeRows(host, root.Children, basis, volume, 0);
                return;
            }
            var op = new CancellationTokenSource();
            treeQuery = op;
            host.Children.Clear();
            host.Children.Add(ui.Text("正在筛选目录…", 13, ui.Muted));
            try
            {
                if (debounce) await Task.Delay(160, op.Token);
                var rows = await Task.Run(() => DirectoryQuery.Run(root, term, minimum, order, recurse, op.Token), op.Token);
                if (!closed && treeQuery == op && treeNode == root) RenderTreeRows(host, rows, basis, volume, 0);
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (treeQuery == op)
                {
                    host.Children.Clear();
                    host.Children.Add(ui.Text("无法筛选目录。" + error.Message, 13, ui.Muted));
                }
            }
            finally
            {
                if (treeQuery == op) treeQuery = null;
                op.Dispose();
            }
        }

        private void RenderTreeRows(StackPanel host, IReadOnlyList<DirectoryNode> rows, long basis, bool volume, int start)
        {
            host.Children.Clear();
            if (rows.Count == 0)
            {
                host.Children.Add(ui.Text("未找到匹配目录。请修改搜索词或体积条件，按 Esc 可清除筛选。", 13, ui.Muted));
                return;
            }
            int end = start + Math.Min(TreePageSize, rows.Count - start);
            var bar = new WrapPanel { Margin = new Thickness(0, 4, 0, 4) };
            var range = ui.Text((start + 1).ToString("N0") + "–" + end.ToString("N0") + " / " + rows.Count.ToString("N0") + " 个目录", 13, ui.Muted);
            range.Margin = new Thickness(0, 0, 12, 0);
            range.VerticalAlignment = VerticalAlignment.Center;
            bar.Children.Add(range);
            if (rows.Count > TreePageSize)
            {
                Action<int> go = at =>
                {
                    RenderTreeRows(host, rows, basis, volume, at);
                    ((FrameworkElement)host.Children[0]).BringIntoView();
                };
                bar.Children.Add(ui.Button("上一页", () => go(start - TreePageSize), available: start > 0));
                bar.Children.Add(ui.Button("下一页", () => go(end), available: end < rows.Count));
                int pages = (rows.Count - 1) / TreePageSize + 1;
                var index = new TextBox { Width = 75, Height = 35, Text = (start / TreePageSize + 1).ToString(), ToolTip = "输入页码并按 Enter 跳转" };
                AutomationProperties.SetName(index, "跳转页码");
                index.KeyDown += (s, e) =>
                {
                    if (e.Key != Key.Enter) return;
                    int value;
                    if (Int32.TryParse(index.Text, out value) && value >= 1 && value <= pages) go((value - 1) * TreePageSize);
                    else index.SelectAll();
                    e.Handled = true;
                };
                bar.Children.Add(index);
                var total = ui.Text(" / " + pages + " 页", 13, ui.Muted);
                total.VerticalAlignment = VerticalAlignment.Center;
                bar.Children.Add(total);
            }
            host.Children.Add(bar);
            for (int i = start; i < end; i++)
            {
                var child = rows[i];
                bool deep = child.Parent != treeNode;
                host.Children.Add(TreeEntryRow(deep ? child.Path : child.Name, child.Path, child.TotalBytes,
                    child.TotalFileCount, child.SubdirectoryCount, basis > 0 ? child.TotalBytes * 100.0 / basis : 0,
                    volume, true, () => DrillIntoTree(child), child.Path));
            }
        }
    }
}
