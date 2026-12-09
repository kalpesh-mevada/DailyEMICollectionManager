using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace DailyEMICollectionManager;

public partial class MainWindow
{
    private DockPanel Paginate(DataGrid grid, CollectionView results, FrameworkElement? search = null)
    {
        int[] sizes = [25, 50, 100];
        int page = 0;
        var size = new ComboBox { ItemsSource = sizes, SelectedIndex = 0, MinWidth = 65,
            VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(size, T("Rows per page"));
        var status = RawText("", 14, Muted);
        status.VerticalAlignment = VerticalAlignment.Center;
        status.Margin = new Thickness(0, 0, 12, 0);
        var label = Text("Rows per page", 14, Ink);
        label.VerticalAlignment = VerticalAlignment.Center;
        label.Margin = new Thickness(6, 0, 6, 0);
        var previous = Button("Previous page", () => page--);
        var next = Button("Next page", () => page++);
        var footer = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        footer.Children.Add(status);
        footer.Children.Add(previous);
        footer.Children.Add(next);
        footer.Children.Add(label);
        footer.Children.Add(size);

        var host = new DockPanel();
        if (search is not null)
        {
            DockPanel.SetDock(search, Dock.Top);
            host.Children.Add(search);
        }
        DockPanel.SetDock(footer, Dock.Bottom);
        host.Children.Add(footer);
        host.Children.Add(grid);

        // The full filtered view owns sorting. The grid displays one slice of that view.
        grid.Sorting += (_, args) =>
        {
            args.Handled = true;
            string key = args.Column.SortMemberPath;
            if (string.IsNullOrEmpty(key)) return;
            var sorts = results.SortDescriptions;
            var current = sorts.FirstOrDefault(sort => sort.PropertyName == key);
            var direction = current.PropertyName is not null && current.Direction == ListSortDirection.Ascending
                ? ListSortDirection.Descending : ListSortDirection.Ascending;
            using (results.DeferRefresh())
            {
                if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                    sorts.Clear();
                int index = sorts.IndexOf(current);
                if (index >= 0)
                    sorts[index] = new SortDescription(key, direction);
                else
                    sorts.Add(new SortDescription(key, direction));
            }
        };
        previous.Click += (_, _) => ShowPage();
        next.Click += (_, _) => ShowPage();
        size.SelectionChanged += (_, _) => ResetPage();
        ((ICollectionView)results).CollectionChanged += (_, _) => ResetPage();
        ShowPage();
        return host;

        void ResetPage()
        {
            page = 0;
            ShowPage();
        }

        void ShowPage()
        {
            int count = results.Count;
            int pageSize = (int)size.SelectedItem;
            int pageCount = Math.Max(1, (count + pageSize - 1) / pageSize);
            page = Math.Clamp(page, 0, pageCount - 1);
            int offset = page * pageSize;
            grid.ItemsSource = Enumerable.Range(offset, Math.Min(pageSize, count - offset)).Select(results.GetItemAt).ToList();
            foreach (var column in grid.Columns)
            {
                var sort = results.SortDescriptions.FirstOrDefault(order => order.PropertyName == column.SortMemberPath);
                column.SortDirection = sort.PropertyName is null ? null : sort.Direction;
            }
            if (grid.Items.Count > 0) grid.ScrollIntoView(grid.Items[0]);
            previous.IsEnabled = page > 0;
            next.IsEnabled = page + 1 < pageCount;
            status.Text = Format("Page {0} of {1} · {2} rows", page + 1, pageCount, count);
            footer.Visibility = count > sizes[0] ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
