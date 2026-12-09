using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;

namespace DailyEMICollectionManager;

public partial class MainWindow
{
    private static readonly string[] CollectionRanges = ["Today", "Tomorrow", "Yesterday", "Last 7 days", "This month", "Last month", "Custom range"];
    private int collectionRange;
    private DateOnly? collectionFrom;
    private DateOnly? collectionTo;
    private int collectionFilter;
    private DateOnly? reportFrom;
    private DateOnly? reportThrough;
    private int reportFilter;

    private void ShowCollection(DockPanel panel)
    {
        var (from, date) = DatePeriod(CollectionRanges[collectionRange], collectionFrom, collectionTo)!.Value;
        var accounts = Store.CollectionAccounts(from, date);
        var pending = from != date ? "Selected Period Pending" : date == Today ? "Today’s Pending" : "Selected Day Pending";
        Summary(panel,
            (pending, currency.Format(accounts.Sum(a => a.Today))),
            ("Previous Overdue", currency.Format(accounts.Sum(a => a.Overdue))),
            ("Total to Collect", currency.Format(accounts.Sum(a => a.AmountDue))),
            ("Total Outstanding", currency.Format(accounts.Sum(a => a.Outstanding))));

        var controls = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(controls, Dock.Top);
        panel.Children.Add(controls);
        var choice = FilterInput(controls, "Collected date", new ComboBox
        {
            ItemsSource = CollectionRanges.Select(T).ToArray(), SelectedIndex = collectionRange, MinWidth = 145
        });
        choice.SelectionChanged += (_, _) => { collectionRange = choice.SelectedIndex; Safe(RenderWorkspace); };
        if (CollectionRanges[collectionRange] == "Custom range")
        {
            var first = FilterInput(controls, "From", BusinessDatePicker(from, allowFuture: true));
            var last = FilterInput(controls, "To", BusinessDatePicker(date, allowFuture: true));
            var apply = Button("Apply Filters", () =>
            {
                var start = PickerDate(first);
                var end = PickerDate(last);
                if (start > end) throw new InvalidOperationException("The start date must be on or before the end date.");
                collectionFrom = start;
                collectionTo = end;
                RenderWorkspace();
            }, true);
            apply.VerticalAlignment = VerticalAlignment.Bottom;
            controls.Children.Add(apply);
        }
        var filters = new[] { "Pending", "Overdue", "Collected", "All accounts" };
        var filter = FilterInput(controls, "Show", new ComboBox { ItemsSource = filters.Select(T).ToArray(), SelectedIndex = collectionFilter });
        var search = FilterInput(controls, "Search by customer name, mobile number, or account number",
            new TextBox { Text = collectionSearch, MaxLength = 150, MinWidth = 360 });
        if (collectionRange != 0)
        {
            var back = Button("Back to today", () => { collectionRange = 0; RenderWorkspace(); });
            back.VerticalAlignment = VerticalAlignment.Bottom;
            controls.Children.Add(back);
        }
        var empty = Text("No matching accounts. Try another name or number.", 15, Muted);
        DockPanel.SetDock(empty, Dock.Top);
        panel.Children.Add(empty);
        if (accounts.Count == 0 && date == Today)
        {
            bool hasCustomers = CustomerChoices().Count != 0;
            Toolbar(panel, hasCustomers ? Button("Set Up EMI Account", AddAccount, true) : Button("Add customer", AddCustomer, true));
        }

        var grid = new DataGrid { AutoGenerateColumns = false, RowHeight = 43, EnableRowVirtualization = true,
            ColumnWidth = new DataGridLength(1, DataGridLengthUnitType.Star), MinColumnWidth = 76 };
        ConfigureGrid(grid);
        AddColumn("Customer", nameof(CollectionAccount.Customer), 108);
        AddColumn("Mobile number", nameof(CollectionAccount.Mobile), 98);
        AddColumn("Account number", nameof(CollectionAccount.Reference), 96);
        var money = new ValueConverter(value => value is long amount ? currency.Format(amount) : "");
        AddColumn(pending, nameof(CollectionAccount.Today), 91, money);
        AddColumn("Previous Overdue", nameof(CollectionAccount.Overdue), 90, money);
        AddColumn("Total to Collect", nameof(CollectionAccount.AmountDue), 94, money);
        AddColumn("Outstanding", nameof(CollectionAccount.Outstanding), 90, money);
        AddColumn("Collected", nameof(CollectionAccount.Collected), 85, money);
        if (date < Today)
            AddColumn("Later payment", nameof(CollectionAccount.LaterPaid), 152,
                new ValueConverter(value => value is string days
                    ? Format("Paid on {0}", string.Join(", ", days.Split(',').Order().Select(day =>
                        DisplayDate(DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture))))) : ""));
        var pay = new FrameworkElementFactory(typeof(Button));
        pay.SetValue(ContentControl.ContentProperty, T("Collect Payment"));
        pay.SetResourceReference(FrameworkElement.StyleProperty, "AccentButtonStyle");
        pay.SetValue(FrameworkElement.MarginProperty, new Thickness(3));
        pay.SetValue(FrameworkElement.MinHeightProperty, 28d);
        pay.SetValue(Control.PaddingProperty, new Thickness(8, 1, 8, 1));
        pay.SetBinding(IsEnabledProperty, new Binding(nameof(CollectionAccount.CanPay)));
        pay.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((sender, _) =>
        {
            if (((Button)sender).DataContext is CollectionAccount account)
                Safe(() => PaymentForm(Store.CollectionAccounts(Today).Single(a => a.Id == account.Id)));
        }));
        grid.Columns.Add(new DataGridTemplateColumn { Header = T("Payment"), MinWidth = 125, Width = DataGridLength.Auto,
            CellTemplate = new DataTemplate { VisualTree = pay } });
        grid.Columns[^1].DisplayIndex = 3;
        Toolbar(panel, Button("Custom fields", () =>
        {
            if (grid.SelectedItem is not CollectionAccount selected)
                throw new InvalidOperationException("Select a row first.");
            EditModuleFields("Daily Collection", $"{DataStore.RecordKey(selected.Id)}:{DataStore.Iso(date)}");
        }));
        var results = new ListCollectionView(accounts);
        panel.Children.Add(Paginate(grid, results));
        search.TextChanged += (_, _) => Filter();
        filter.SelectionChanged += (_, _) => Filter();
        Filter();

        void AddColumn(string heading, string property, double width, IValueConverter? converter = null) =>
            grid.Columns.Add(new DataGridTextColumn { Header = T(heading), MinWidth = width,
                Binding = new Binding(property) { Converter = converter } });

        void Filter()
        {
            collectionSearch = search.Text;
            collectionFilter = filter.SelectedIndex;
            var query = collectionSearch.Trim();
            results.Filter = row => row is CollectionAccount a && (query.Length == 0 || a.Matches(query)) && (collectionFilter switch
            {
                0 => a.AmountDue > 0,
                1 => a.Overdue > 0,
                2 => a.Collected > 0,
                _ => true
            });
            empty.Text = T(query.Length > 0 ? "No matching accounts. Try another name or number." :
                "No accounts match this filter. Choose All accounts to find an account for an advance payment.");
            empty.Visibility = results.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ShowOverdue(DockPanel panel)
    {
        var dashboard = Store.Dashboard(Today);
        Summary(panel, ("Today’s Collected", currency.Format(dashboard.Collected)), ("Today’s Pending", currency.Format(dashboard.Pending)),
            ("Previous Overdue", currency.Format(dashboard.Overdue)), ("Overdue Customers", dashboard.Customers.Count.ToString()),
            ("Total Outstanding", currency.Format(dashboard.Outstanding)));
        DataGrid? grid = null;
        Toolbar(panel, Button("View overdue accounts", () =>
        {
            long id = SelectedId(grid!);
            var form = Form(Format("Overdue accounts · {0}", Selected(grid!, "Customer")), 690);
            form.Body.Children.Add(Table(Store.OverdueDetails(id, Today), ["Account", "Due date", "Overdue amount"], [2], 410).View);
            form.Window.ShowDialog();
        }, true), Button("Custom fields", () => EditModuleFields("Overdue", DataStore.RecordKey(SelectedId(grid!)))));
        grid = PlaceGrid(panel, dashboard.Customers.Select(c => new object?[] { c.Id, c.Customer, c.Mobile, c.Amount,
            DataStore.Iso(c.Oldest), c.Days }).ToList(), ["ID", "Customer", "Mobile number", "Overdue amount",
            "Oldest unpaid due date", "Days overdue"], [3], "No overdue instalments.", search: true);
    }

    private void ShowReports(DockPanel panel)
    {
        Store.RequireAdmin();
        var from = reportFrom ?? new DateOnly(Today.Year, Today.Month, 1);
        var through = reportThrough ?? Today;
        var controls = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(controls, Dock.Top);
        panel.Children.Add(controls);
        var first = FilterInput(controls, "Payments from", BusinessDatePicker(from));
        var last = FilterInput(controls, "Balances through", BusinessDatePicker(through));
        var statuses = new[] { "All", "Open", "Closed", "Overdue" };
        var status = FilterInput(controls, "Account status", new ComboBox { ItemsSource = statuses.Select(T).ToArray(),
            SelectedIndex = reportFilter, MinWidth = 130 });
        var apply = Button("Apply Filters", () =>
        {
            var start = PickerDate(first);
            var end = PickerDate(last);
            if (start > end) throw new InvalidOperationException("The start date must be on or before the end date.");
            reportFrom = start;
            reportThrough = end;
            reportFilter = status.SelectedIndex;
            RenderWorkspace();
        }, true);
        apply.VerticalAlignment = VerticalAlignment.Bottom;
        controls.Children.Add(apply);
        var report = Store.CustomerReport(from, through, statuses[reportFilter]);
        Toolbar(panel, Button("Export to Excel", () => ExportReport(report)),
            Button("Print Report", () => PrintReport(report, from, through)),
            Button("Custom fields", () => EditModuleFields("All Customer Report",
                $"{DataStore.Iso(from)}:{DataStore.Iso(through)}:{statuses[reportFilter]}")));
        var tabs = new TabControl();
        foreach (var part in report)
            tabs.Items.Add(new TabItem { Header = T(part.Name), Content = Table(part.Rows, part.Headers, part.MoneyColumns, search: true).View });
        panel.Children.Add(tabs);
    }

    private void Summary(DockPanel panel, params (string Label, string Value)[] metrics)
    {
        var summary = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        foreach (var metric in metrics) summary.Children.Add(Metric(metric.Label, metric.Value));
        DockPanel.SetDock(summary, Dock.Top);
        panel.Children.Add(summary);
    }

    private TInput FilterInput<TInput>(Panel group, string label, TInput input) where TInput : FrameworkElement
    {
        var stack = new StackPanel { Margin = new Thickness(0, 0, 11, 0) };
        group.Children.Add(stack);
        return Field(stack, label, input);
    }

    private CultureInfo DisplayCulture => CultureInfo.GetCultureInfo(language == "gu" ? "gu-IN" : "en-IN");
    private DatePicker BusinessDatePicker(DateOnly date, bool allowFuture = false) => new()
    {
        SelectedDate = date.ToDateTime(TimeOnly.MinValue),
        DisplayDateEnd = allowFuture ? null : Today.ToDateTime(TimeOnly.MinValue), MinWidth = 150, IsTodayHighlighted = true,
        Language = DatePickerLanguage, SelectedDateFormat = DatePickerFormat.Short
    };
    private static DateOnly PickerDate(DatePicker picker) => picker.SelectedDate is DateTime value
        ? DateOnly.FromDateTime(value) : throw new InvalidOperationException("Choose a valid date.");

    private sealed class ValueConverter(Func<object, string> display) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => display(value);
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
