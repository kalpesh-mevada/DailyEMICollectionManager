using Microsoft.Win32;
using System.Data;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

namespace DailyEMICollectionManager;

public partial class MainWindow : Window
{
    private static readonly Brush OnSidebar = Brushes.White;
    private static readonly Brush SidebarMuted = Brush("#BCE0D7");
    private Brush Ink => palette.Ink;
    private Brush Muted => palette.Muted;
    private Brush Green => palette.Accent;
    private static DateOnly Today => DataStore.BusinessDate;
    private readonly string dataPath;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(30) };
    private DataStore? store;
    private DataStore Store => store ?? throw new InvalidOperationException("The data folder is unavailable.");
    private string section = "Daily Collection";
    private string language = "en";
    private BusinessCurrency currency = BusinessCurrency.Default;
    private string? signInLanguage;
    private string collectionSearch = "";
    private DateOnly displayedDate;

    public MainWindow() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DailyEMICollectionManager", "Data"))
    {
    }

    internal MainWindow(string dataPath)
    {
        this.dataPath = dataPath;
        InitializeComponent();
        FontSize = 14;
        ApplyPreferences(ViewPreferences.Default);
        Loaded += (_, _) => Start();
        Closed += (_, _) => { timer.Stop(); StopCloud(); store?.Dispose(); };
        Activated += (_, _) => RefreshDate();
        timer.Tick += (_, _) => { RefreshDate(); CloudTick(); };
        timer.Start();
    }

    private void RefreshDate()
    {
        if (store?.CurrentUser is not null && displayedDate != Today)
            Safe(RenderWorkspace);
    }

    private void Start()
    {
        try
        {
            store ??= new DataStore(dataPath);
            StartCloud();
            if (store.Open())
            {
                ApplyPreferences(store.SignInPreferences);
                ShowLogin();
            }
            else ShowSetup();
        }
        catch (Exception error) { ShowStartupError(error); }
    }

    private void ShowStartupError(Exception error)
    {
        var panel = Landing("We couldn’t open your records", "Try again or restore a backup of your business.");
        panel.Children.Add(RawText(UserMessage(error), 14, Ink));
        var actions = Actions(panel);
        actions.Children.Add(Button("Retry", Start, true));
        if (store is not null) actions.Children.Add(Button("Restore Backup", RestoreBackup));
        AddLanguage(panel, code => { ApplyLanguage(code); ShowStartupError(error); });
    }

    private void ShowLogin()
    {
        var panel = Landing("Sign in", "Enter your existing username and password.");
        var name = Field(panel, "Username", new TextBox());
        var password = Field(panel, "Password", new PasswordBox());
        var actions = Actions(panel);
        var signIn = Button("Sign in", () =>
        {
            if (Store.Login(new Credentials(name.Text, password.Password)) is null)
            {
                password.Clear();
                password.Focus();
                throw new InvalidOperationException("Check your username and password, then try again.");
            }
            if (Store.CurrentUser is { IsAdmin: true }) Store.EnsureBusinessId();
            var preferences = Store.ProfilePreferences;
            if (signInLanguage is not null) preferences = preferences with { Language = signInLanguage };
            Store.SavePreferences(preferences);
            ApplyPreferences(preferences);
            signInLanguage = null;
            section = "Daily Collection";
            collectionSearch = "";
            collectionRange = 0;
            paymentRange = 0;
            collectionFilter = 0;
            paymentRange = 0;
            paymentSearch = "";
            paymentShow = 0;
            paymentFrom = null;
            paymentTo = null;
            RenderWorkspace();
        }, true);
        signIn.IsDefault = true;
        actions.Children.Add(signIn);
        AddLanguage(panel, code => { signInLanguage = code; ApplyLanguage(code); ShowLogin(); });
        name.Focus();
    }

    private void ShowSetup()
    {
        var panel = Landing("Welcome", "Choose how you’d like to get started.");
        var actions = Actions(panel);
        actions.Children.Add(Button("Set Up My Business", () => Onboard(new SetupDetails(), 1), true));
        actions.Children.Add(Button("Restore from Backup", RestoreBackup));
        actions.Children.Add(Button("Restore from Google Drive", () => RunAsync(() => RestoreFromDriveAsync(false))));
        AddLanguage(panel, code => { ApplyLanguage(code); ShowSetup(); });
    }

    private sealed class SetupDetails
    {
        public string Business { get; set; } = "";
        public string Username { get; set; } = "";
        public string Password { get; set; } = "";
    }

    private void Onboard(SetupDetails details, int step)
    {
        var heading = step switch { 1 => "Name your business", 2 => "Create your administrator account", _ => "Add your first customer" };
        var panel = Landing(heading, Format("Step {0} of 3", step));
        Action next;
        if (step == 1)
        {
            var business = Field(panel, "Business name", new TextBox { Text = details.Business, MaxLength = 150 });
            next = () => { details.Business = DataStore.Required(business.Text, "Business name"); Onboard(details, 2); };
            business.Focus();
        }
        else if (step == 2)
        {
            var name = Field(panel, "Administrator username", new TextBox { Text = details.Username, MaxLength = 100 });
            var password = Field(panel, "Password (10–256 characters)", new PasswordBox { MaxLength = 256 });
            var confirm = Field(panel, "Confirm password", new PasswordBox { MaxLength = 256 });
            next = () =>
            {
                details.Username = DataStore.Required(name.Text, "Username");
                ConfirmPassword(password.Password, confirm.Password);
                DataStore.ValidatePassword(password.Password);
                details.Password = password.Password;
                Onboard(details, 3);
            };
            name.Focus();
        }
        else
        {
            var name = Field(panel, "Customer name", new TextBox { MaxLength = 150 });
            var mobile = Field(panel, "Mobile number", new TextBox { MaxLength = 40 });
            var address = Field(panel, "Address", new TextBox { MaxLength = 300 });
            var notes = Field(panel, "Notes (optional)", new TextBox { MaxLength = 500 });
            next = () =>
            {
                var admin = new Credentials(details.Username, details.Password);
                Store.Initialize(admin, details.Business, new FirstCustomer(name.Text, mobile.Text, address.Text, notes.Text), language);
                details.Password = "";
                Store.Login(admin);
                Store.SavePreferences(new ViewPreferences(language, false));
                section = "Daily Collection";
                RenderWorkspace();
            };
            name.Focus();
        }
        var actions = Actions(panel);
        var advance = Button(step == 3 ? "Finish Setup" : "Continue", next, true);
        advance.IsDefault = true;
        actions.Children.Add(advance);
        actions.Children.Add(Button("Back", () =>
        {
            details.Password = "";
            if (step == 1) ShowSetup();
            else Onboard(details, step - 1);
        }));
    }

    private StackPanel Landing(string heading, string description)
    {
        Root.Children.Clear();
        Root.ColumnDefinitions.Clear();
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        var title = new StackPanel { Margin = new Thickness(42), VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(Text("Daily EMI\nCollection Manager", 34, OnSidebar, 0, true));
        var banner = new Border { Background = palette.Sidebar, Child = title };
        Root.Children.Add(banner);
        var panel = new StackPanel { MaxWidth = 420, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(Text(heading, 30, Ink, 0, true));
        panel.Children.Add(Text(description, 15, Muted, 10));
        var scroll = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(16), VerticalContentAlignment = VerticalAlignment.Center };
        Grid.SetColumn(scroll, 1);
        Root.Children.Add(scroll);
        return panel;
    }

    private void RenderWorkspace()
    {
        var user = Store.RequireUser();
        currency = Store.Currency;
        displayedDate = Today;
        Root.Children.Clear();
        Root.ColumnDefinitions.Clear();
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(218) });
        Root.ColumnDefinitions.Add(new ColumnDefinition());
        var shell = new DockPanel { Background = palette.Sidebar };
        Root.Children.Add(shell);
        var navigation = new StackPanel { Margin = new Thickness(14) };
        var business = (string?)Store.Read("SELECT value FROM settings WHERE key='Business name'").Single()[0];
        var brand = RawText(business ?? "Daily EMI Collection Manager", 21, OnSidebar, 0, true);
        brand.Margin = new Thickness(8, 12, 8, 23);
        navigation.Children.Add(brand);
        var sections = new List<string> { "Daily Collection", "Overdue", "Customers", "Finance accounts", "Payment history" };
        if (user.IsAdmin) sections.AddRange(["All Customer Report", "Administration", BackupSection]);
        sections.Add("Profile Settings");
        foreach (var item in sections)
        {
            var link = Button(item, () => Navigate(item));
            link.Style = (Style)FindResource("SidebarButton");
            link.Margin = new Thickness(0, 0, 0, 4);
            link.HorizontalContentAlignment = HorizontalAlignment.Left;
            link.Background = item == section ? palette.NavigationSelection : palette.Sidebar;
            link.Foreground = item == section ? Ink : OnSidebar;
            navigation.Children.Add(link);
        }
        var identity = new StackPanel { Margin = new Thickness(22, 0, 14, 20) };
        identity.Children.Add(RawText(user.Name, 15, OnSidebar, 0, true));
        identity.Children.Add(Text(user.Role, 12, SidebarMuted, 2));
        AddLanguage(identity, code => SaveProfilePreferences(Store.ProfilePreferences with { Language = code }), OnSidebar, "Quick language");
        var logout = Button("Sign out", () => { Store.Logout(); ShowLogin(); });
        logout.Margin = new Thickness(0, 10, 0, 0);
        logout.HorizontalAlignment = HorizontalAlignment.Left;
        identity.Children.Add(logout);
        DockPanel.SetDock(identity, Dock.Bottom);
        shell.Children.Add(identity);
        shell.Children.Add(navigation);

        var content = new DockPanel { Margin = new Thickness(28, 24, 28, 24) };
        Grid.SetColumn(content, 1);
        Root.Children.Add(content);
        var heading = new DockPanel { Margin = new Thickness(0, 0, 0, 15) };
        if (user.IsAdmin && section != "Administration")
        {
            var scope = section switch { "Customers" => "Customer", "Finance accounts" => "Finance account", _ => section };
            var configure = Button("Configure fields", () => ManageFields(scope, this));
            configure.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(configure, Dock.Right);
            heading.Children.Add(configure);
        }
        var title = new StackPanel();
        title.Children.Add(RawText(DisplayDate(Today), 13, Green, 0, true));
        title.Children.Add(Text(section, 32, Ink, 5, true));
        heading.Children.Add(title);
        DockPanel.SetDock(heading, Dock.Top);
        content.Children.Add(heading);
        BuildBackupBanner(content, user);
        switch (section)
        {
            case "Daily Collection": ShowCollection(content); break;
            case "Overdue": ShowOverdue(content); break;
            case "Customers": ShowCustomers(content); break;
            case "Finance accounts": ShowAccounts(content); break;
            case "Payment history": ShowPayments(content); break;
            case "All Customer Report": ShowReports(content); break;
            case "Administration": ShowAdministration(content); break;
            case BackupSection: ShowBackupRestore(content); break;
            case "Profile Settings": ShowProfileSettings(content); break;
        }
    }

    private void Navigate(string target)
    {
        section = target;
        RenderWorkspace();
    }

    private void ShowSchedule(string account)
    {
        long id = (long)Store.Read("SELECT id FROM accounts WHERE reference=?", account).Single()[0]!;
        var form = Form(Format("EMI schedule · {0}", account), 610);
        form.Body.Children.Add(Table(Store.Schedule(id), ["Due date", "Scheduled", "Paid", "Outstanding"], [1, 2, 3], 430));
        form.Window.ShowDialog();
    }

    private void PaymentForm(CollectionAccount account)
    {
        if (!account.CanPay) throw new InvalidOperationException("This account is fully paid.");
        var form = Form("Record Payment");
        form.Body.Children.Add(RawText($"{account.Customer} · {account.Reference}", 16, Ink, 10, true));
        form.Body.Children.Add(RawText(Format("Amount due {0} · Outstanding {1}", currency.Format(account.AmountDue),
            currency.Format(account.Outstanding)), 14, Muted, 6));
        var amount = Field(form.Body, CurrencyLabel("Amount received"), new TextBox
        {
            Text = account.AmountDue > 0 ? currency.FormatInput(account.AmountDue) : ""
        });
        var methods = new[] { "Cash", "UPI", "Bank transfer", "Other" };
        var method = Field(form.Body, "Payment method", new ComboBox { ItemsSource = methods.Select(T).ToArray(), SelectedIndex = 0 });
        var reference = Field(form.Body, "Payment reference (optional)", new TextBox { MaxLength = 120 });
        var fields = FieldEditors(form.Body, "Payment history", null);
        form.Window.Loaded += (_, _) => { amount.Focus(); amount.SelectAll(); };
        Guid submission = Guid.NewGuid();
        long payment = 0;
        if (Submit(form, "Save Payment", () =>
            payment = Store.PostPayment(account.Id, currency.ParseInput(amount.Text), methods[method.SelectedIndex], Today, reference.Text, submission, fields())))
            Receipt(payment, Store.Outstanding(account.Id));
    }

    private static readonly string[] PaymentRanges =
        ["Today", "Tomorrow", "Yesterday", "Last 7 days", "This month", "Last month", "All dates", "Custom range"];
    private int paymentRange;
    private string paymentSearch = "";
    private int paymentShow;
    private DateOnly? paymentFrom;
    private DateOnly? paymentTo;

    // Collected-date period for Payment history. Null means every date.
    private static (DateOnly From, DateOnly To)? DatePeriod(string preset, DateOnly? from, DateOnly? to)
    {
        var today = Today;
        var month = new DateOnly(today.Year, today.Month, 1);
        return preset switch
        {
            "Tomorrow" => (today.AddDays(1), today.AddDays(1)),
            "Yesterday" => (today.AddDays(-1), today.AddDays(-1)),
            "Last 7 days" => (today.AddDays(-6), today),
            "This month" => (month, today),
            "Last month" => (month.AddMonths(-1), month.AddDays(-1)),
            "All dates" => null,
            "Custom range" => (from ?? today, to ?? today),
            _ => (today, today),
        };
    }

    private void ShowPayments(DockPanel panel)
    {
        var period = DatePeriod(PaymentRanges[paymentRange], paymentFrom, paymentTo);
        const string query = """
            SELECT p.id,p.paid_on,a.reference,c.name,p.amount,p.method,p.payment_reference,u.username,
                CASE WHEN r.payment_id IS NULL THEN 'Posted' ELSE 'Reversed' END,r.reversed_on,r.reason
            FROM payments p JOIN accounts a ON a.id=p.account_id JOIN customers c ON c.id=a.customer_id
            JOIN users u ON u.id=p.user_id
            LEFT JOIN reversals r ON r.payment_id=p.id
            """;
        var rows = period is { } range
            ? Store.Read(query + " WHERE p.paid_on BETWEEN ?1 AND ?2 ORDER BY p.id DESC", DataStore.Iso(range.From), DataStore.Iso(range.To))
            : Store.Read(query + " ORDER BY p.id DESC");
        var posted = rows.Where(row => Equals(row[8], "Posted")).ToList();
        Summary(panel, ("Payments received", posted.Count.ToString(CultureInfo.CurrentCulture)),
            ("Amount collected", currency.Format(posted.Sum(row => (long)row[4]!))));

        var controls = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(controls, Dock.Top);
        panel.Children.Add(controls);
        var choice = FilterInput(controls, "Collected date", new ComboBox
        {
            ItemsSource = PaymentRanges.Select(T).ToArray(), SelectedIndex = paymentRange, MinWidth = 160
        });
        choice.SelectionChanged += (_, _) => { paymentRange = choice.SelectedIndex; Safe(RenderWorkspace); };
        if (paymentRange == PaymentRanges.Length - 1)
        {
            var from = FilterInput(controls, "From", BusinessDatePicker(paymentFrom ?? Today, allowFuture: true));
            var to = FilterInput(controls, "To", BusinessDatePicker(paymentTo ?? Today, allowFuture: true));
            var apply = Button("Apply Filters", () =>
            {
                var start = PickerDate(from);
                var end = PickerDate(to);
                if (start > end) throw new InvalidOperationException("The start date must be on or before the end date.");
                paymentFrom = start;
                paymentTo = end;
                RenderWorkspace();
            }, true);
            apply.VerticalAlignment = VerticalAlignment.Bottom;
            controls.Children.Add(apply);
        }
        else if (period is { } shown)
        {
            var label = RawText(shown.From == shown.To ? DisplayDate(shown.From) :
                Format("{0} to {1}", DisplayDate(shown.From), DisplayDate(shown.To)), 14, Muted);
            label.VerticalAlignment = VerticalAlignment.Bottom;
            label.Margin = new Thickness(4, 0, 0, 8);
            controls.Children.Add(label);
        }

        DataGrid? list = null;
        var receipt = Button("View receipt", () => Receipt(SelectedId(list!)), true);
        var fields = Button("Custom fields", () => EditModuleFields("Payment history", DataStore.RecordKey(SelectedId(list!))));
        if (Store.RequireUser().IsAdmin)
            Toolbar(panel, receipt, fields, Button("Reverse payment", () => ReversePayment(SelectedId(list!))));
        else Toolbar(panel, receipt, fields);
        var shows = new[] { "All payments", "Posted", "Reversed" };
        var show = FilterInput(controls, "Show", new ComboBox { ItemsSource = shows.Select(T).ToArray(), SelectedIndex = paymentShow, MinWidth = 150 });
        var search = FilterInput(controls, "Search by customer, account, amount, method, collector, or reference",
            new TextBox { Text = paymentSearch, MaxLength = 150, MinWidth = 360 });
        var host = new DockPanel();
        panel.Children.Add(host);
        void Fill()
        {
            host.Children.Clear();
            var words = paymentSearch.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var matches = rows.Where(row =>
            {
                if (paymentShow == 1 && !Equals(row[8], "Posted")) return false;
                if (paymentShow == 2 && !Equals(row[8], "Reversed")) return false;
                var amount = currency.Format((long)row[4]!);
                var text = string.Join(' ', row.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture))) + " " + amount + " " + amount.Replace(",", "");
                return words.All(word => text.Contains(word, StringComparison.CurrentCultureIgnoreCase));
            }).ToList();
            list = PlaceGrid(host, matches,
                ["ID", "Date", "Account", "Customer", "Amount", "Method", "Payment reference", "Collector", "Status", "Reversed on", "Reason"], [4],
                rows.Count > 0 ? "No payments match your search." : period is null ? "No payments recorded." : "No payments in this period. Choose All dates to see every payment.", search: false);
        }
        show.SelectionChanged += (_, _) => { paymentShow = Math.Max(0, show.SelectedIndex); Fill(); };
        search.TextChanged += (_, _) => { paymentSearch = search.Text; Fill(); };
        Fill();
    }

    private void ReversePayment(long id)
    {
        var form = Form(Format("Reverse payment #{0:D6}", id));
        var reason = Field(form.Body, "Reason", new TextBox());
        Submit(form, "Reverse payment", () => Store.Reverse(id, reason.Text, Today));
    }

    private void Receipt(long id, long? balance = null)
    {
        var row = Store.Read("""
            SELECT re.content,r.reversed_on,r.reason,re.currency_code,p.amount FROM receipts re
            JOIN payments p ON p.id=re.payment_id
            LEFT JOIN reversals r ON r.payment_id=re.payment_id WHERE re.payment_id=?
            """, id).Single();
        string details = (string)row[0]!;
        if (row[1] is not null) details += "\n\n" + Format("Reversed on {0}\nReason: {1}", row[1], row[2]);
        var form = Form(balance is null ? Format("Receipt #{0:D6}", id) : "Payment Saved");
        if (balance is long outstanding)
            form.Body.Children.Add(Metric("Updated Outstanding", currency.Format(outstanding)));
        if (!Equals(row[3], currency.Code))
        {
            form.Body.Children.Add(Metric("Amount in current business currency", currency.Format((long)row[4]!)));
            form.Body.Children.Add(RawText(Format("Original receipt issued in {0}", row[3]), 14, Muted, 10));
        }
        form.Body.Children.Add(RawText(details, 16, Ink, 10));
        var actions = Actions(form.Body);
        actions.Children.Add(Button("Save receipt", () =>
        {
            var save = new SaveFileDialog { Filter = T("Text receipt (*.txt)|*.txt"), FileName = $"receipt-{id:D6}.txt" };
            if (save.ShowDialog(form.Window) == true) File.WriteAllText(save.FileName, details);
        }, owner: form.Window));
        var done = Button("Done", form.Window.Close, true, form.Window);
        done.IsDefault = true;
        actions.Children.Add(done);
        form.Window.ShowDialog();
    }

    private void ShowAdministration(DockPanel panel)
    {
        Store.RequireAdmin();
        Toolbar(panel, Button("Backup Now", Backup, true), Button("Restore Backup", RestoreBackup),
            Button("Change password", ChangePassword), Button("Add user", AddUser));
        Toolbar(panel, Button("Business settings", Settings), Button("Custom field settings", ManageFields),
            Button("Custom fields", () => EditModuleFields("Administration", "business")), Button("User accounts", ShowUsers));
        var fields = Store.Read("""
            SELECT f.label,f.scope,f.kind,p.label FROM field_definitions f
            LEFT JOIN field_definitions p ON p.id=f.parent_id ORDER BY f.display_order,f.id
            """);
        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = T("Audit history"), Content = WithSearch(Table(
            Store.Read("SELECT occurred_at,actor,action,detail FROM audit ORDER BY id DESC"),
            ["Time", "User", "Action", "Details"], [])) });
        tabs.Items.Add(new TabItem { Header = T("Custom fields"), Content = WithSearch(Table(fields, ["Field", "Form", "Type", "Depends on"], [])) });
        panel.Children.Add(tabs);
    }

    private void Backup()
    {
        var dialog = new SaveFileDialog
        {
            Title = T("Choose where to save your backup"), Filter = T("Business backup (*.sqlite)|*.sqlite"),
            DefaultExt = ".sqlite", AddExtension = true,
            FileName = $"daily-emi-{DateTime.Now:yyyyMMdd-HHmmss}.sqlite", OverwritePrompt = false
        };
        if (dialog.ShowDialog(this) != true) return;
        if (File.Exists(dialog.FileName)) throw new InvalidOperationException("A file already uses this name. Choose a new name for your backup.");
        Store.Backup(dialog.FileName);
        MessageBox.Show(this, Format("Backup saved and checked.\n{0}", dialog.FileName), T("Backup Now"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void RestoreBackup()
    {
        var picker = new OpenFileDialog { Title = T("Choose a business backup"),
            Filter = T("Business backups (*.sqlite;*.db;*.demibak)|*.sqlite;*.db;*.demibak|All files|*.*") };
        if (picker.ShowDialog(this) != true) return;
        bool encrypted = picker.FileName.EndsWith(BackupService.Extension, StringComparison.OrdinalIgnoreCase);
        var form = Form("Restore Backup");
        form.Body.Children.Add(RawText(picker.FileName, 14, Muted, 5));
        form.Body.Children.Add(Text("You’ll use the records and passwords from this backup. Any records already on this PC will be kept separately.",
            14, Ink, 12));
        TextBox? name = null, key = null;
        PasswordBox? password = null;
        if (encrypted) key = Field(form.Body, "Recovery key (needed on a new PC)", new TextBox { MaxLength = 80, FontFamily = new FontFamily("Consolas") });
        if (Store.CurrentUser is null)
        {
            name = Field(form.Body, "Administrator username from the backup", new TextBox());
            password = Field(form.Body, "Administrator password from the backup", new PasswordBox());
        }
        if (Submit(form, "Restore and Sign In", () =>
            {
                var credentials = name is null ? null : new Credentials(name.Text, password!.Password);
                if (!encrypted) { Store.Restore(picker.FileName, credentials); return; }
                using var prepared = Cloud.PrepareRestoreFromFile(picker.FileName, key!.Text);
                Store.Restore(prepared.DatabasePath, credentials);
                Cloud.CompleteRestore(prepared, null, "File");
            }, refresh: false))
        {
            signInLanguage = null;
            ApplyPreferences(Store.SignInPreferences);
            ShowLogin();
        }
    }

    private void ChangePassword()
    {
        var form = Form("Change password");
        var current = Field(form.Body, "Current password", new PasswordBox());
        var replacement = Field(form.Body, "New password (10–256 characters)", new PasswordBox());
        var confirm = Field(form.Body, "Confirm new password", new PasswordBox());
        Submit(form, "Change password", () =>
        {
            ConfirmPassword(replacement.Password, confirm.Password);
            Store.ChangePassword(current.Password, replacement.Password);
        });
    }

    private static void ConfirmPassword(string password, string confirm)
    {
        if (password != confirm) throw new InvalidOperationException("The passwords do not match.");
    }

    private void AddUser()
    {
        var form = Form("Add user");
        var name = Field(form.Body, "Username", new TextBox());
        var roles = new[] { "Collector", "Administrator" };
        var role = Field(form.Body, "Role", new ComboBox { ItemsSource = roles.Select(T).ToArray(), SelectedIndex = 0 });
        var password = Field(form.Body, "Password (10–256 characters)", new PasswordBox());
        var confirm = Field(form.Body, "Confirm password", new PasswordBox());
        Submit(form, "Create user", () =>
        {
            ConfirmPassword(password.Password, confirm.Password);
            Store.CreateUser(new Credentials(name.Text, password.Password), roles[role.SelectedIndex]);
        });
    }

    private void ShowUsers()
    {
        Store.RequireAdmin();
        var form = Form("User accounts");
        var grid = Table(Store.Read("""
            SELECT id,username,role,CASE WHEN active=1 THEN 'Active' ELSE 'Inactive' END FROM users ORDER BY username
            """), ["ID", "Username", "Role", "Status"], [], 360);
        Actions(form.Body).Children.Add(Button("Edit user", () =>
        {
            long id = SelectedId(grid);
            var user = Store.Read("SELECT username,role,active FROM users WHERE id=?", id).Single();
            var edit = Form("Edit user", owner: form.Window);
            var roles = new[] { "Collector", "Administrator" };
            var role = Field(edit.Body, "Role", new ComboBox { ItemsSource = roles.Select(T).ToArray(), SelectedIndex = Array.IndexOf(roles, user[1]) });
            var active = Check(edit.Body, "Active", Equals(user[2], 1L));
            var password = Field(edit.Body, "Reset password (optional)", new PasswordBox());
            if (Submit(edit, "Save", () => Store.ManageUser(id, roles[role.SelectedIndex], active.IsChecked == true, password.Password), false))
                form.Window.DialogResult = true;
        }, owner: form.Window));
        form.Body.Children.Add(grid);
        if (form.Window.ShowDialog() == true) ShowUsers();
    }

    private void Settings()
    {
        var form = Form("Business settings");
        var business = Field(form.Body, "Business name for receipts", new TextBox
        {
            Text = (string)Store.Read("SELECT value FROM settings WHERE key='Business name'").Single()[0]!
        });
        var currencies = BusinessCurrency.Options;
        var selection = Field(form.Body, "Business currency", new ComboBox
        {
            ItemsSource = currencies.Select(option => $"{option.Code} · {T(option.Name)}").ToArray(),
            SelectedIndex = Array.IndexOf(currencies.ToArray(), currency)
        });
        form.Body.Children.Add(Text("The selected currency applies to everyone. Existing amounts keep their numeric values.", 14, Muted, 10));
        Submit(form, "Save settings", () =>
        {
            if (selection.SelectedIndex < 0) throw new InvalidOperationException("Choose a supported currency.");
            Store.SetBusinessSettings(business.Text, currencies[selection.SelectedIndex].Code);
        });
    }

    private static List<Choice> ToChoices(List<object?[]> rows) => rows.Select(r => new Choice((long)r[0]!, (string)r[1]!)).ToList();
    private sealed record Choice(long? Id, string Label);
    private static ComboBox Choices(List<Choice> options) => new()
    {
        ItemsSource = options, DisplayMemberPath = nameof(Choice.Label), SelectedValuePath = nameof(Choice.Id), SelectedIndex = 0
    };
    private static long? ChoiceId(ComboBox box) => (box.SelectedItem as Choice)?.Id;
    private static long Chosen(ComboBox box) => ChoiceId(box) ?? throw new InvalidOperationException("Choose an item from the list.");

    private string CurrencyLabel(string label) => $"{T(label)} ({currency.Symbol})";

    private static string NumericInput(string value) => DataStore.NormalizeDigits(value);

    private static string Selected(DataGrid grid, string column)
    {
        if (grid.SelectedItem is not DataRowView row) throw new InvalidOperationException("Select a row first.");
        return (string)row[column];
    }

    private static long SelectedId(DataGrid grid) => long.Parse(Selected(grid, "ID"), CultureInfo.InvariantCulture);

    /// <summary>Puts a search box above a table. It keeps rows where every word appears in some column; sorting still works.</summary>
    private DockPanel WithSearch(DataGrid grid)
    {
        var box = new TextBox { MaxLength = 150, MinHeight = 32, MinWidth = 300, MaxWidth = 420, Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Left, ToolTip = T("Search this list") };
        AutomationProperties.SetName(box, T("Search this list"));
        var host = new DockPanel();
        DockPanel.SetDock(box, Dock.Top);
        host.Children.Add(box);
        host.Children.Add(grid);
        static string Literal(string word) =>
            word.Replace("'", "''").Replace("[", "[[]").Replace("*", "[*]").Replace("%", "[%]");
        box.TextChanged += (_, _) =>
        {
            if (grid.ItemsSource is not DataView view) return;
            var columns = view.Table!.Columns.Cast<DataColumn>().Where(column => column.DataType == typeof(string)).Select(column => column.ColumnName).ToList();
            var words = box.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            view.RowFilter = string.Join(" AND ", words.Select(word =>
                "(" + string.Join(" OR ", columns.Select(column => $"[{column}] LIKE '%{Literal(word)}%'")) + ")"));
        };
        return host;
    }

    private DataGrid PlaceGrid(DockPanel panel, List<object?[]> rows, string[] headings, int[] currency, string empty, bool search = true)
    {
        if (rows.Count == 0)
        {
            var message = Text(empty, 15, Muted);
            message.Margin = new Thickness(0, 4, 0, 10);
            DockPanel.SetDock(message, Dock.Top);
            panel.Children.Add(message);
        }
        var grid = Table(rows, headings, currency);
        panel.Children.Add(search && rows.Count > 0 ? WithSearch(grid) : grid);
        return grid;
    }

    private DataGrid Table(List<object?[]> rows, string[] headings, int[] currency, double maxHeight = double.PositiveInfinity)
    {
        var data = new DataTable { Locale = CultureInfo.InvariantCulture };
        foreach (var heading in headings) data.Columns.Add(heading, typeof(string));
        // Amounts and IDs show as text, so each gets a hidden numeric twin that the column sorts by.
        var numeric = Enumerable.Range(0, headings.Length).Where(i => currency.Contains(i) || headings[i] == "ID").ToArray();
        foreach (var i in numeric) data.Columns.Add("~" + headings[i], typeof(long));
        foreach (var row in rows)
        {
            var added = data.Rows.Add(row.Select((value, index) => value is long number && currency.Contains(index)
                ? this.currency.Format(number) : DisplayValue(headings[index], value)).Cast<object>().ToArray());
            foreach (var i in numeric)
                if (long.TryParse(Convert.ToString(row[i], CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                    added["~" + headings[i]] = number;
        }
        var grid = new DataGrid { ItemsSource = data.DefaultView, MaxHeight = maxHeight, EnableRowVirtualization = true,
            AutoGenerateColumns = false, ColumnWidth = new DataGridLength(1, DataGridLengthUnitType.Star), MinColumnWidth = 80 };
        ConfigureGrid(grid);
        for (int i = 0; i < headings.Length; i++)
        {
            string heading = headings[i];
            grid.Columns.Add(new DataGridTextColumn { Header = T(heading), Binding = new Binding($"[{heading}]"),
                SortMemberPath = numeric.Contains(i) ? "~" + heading : heading });
        }
        return grid;
    }

    private string DisplayValue(string column, object? value)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        if (column is "Date" or "Due date" or "Disbursement date" or "First due" or "EMI effective from" or "Oldest unpaid due date" or "Reversed on"
            && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return DisplayDate(date);
        if (column == "Time" && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
            return LocalTime(timestamp);
        return column is "Status" or "Method" or "Role" or "Type" or "Action" or "Form" or "Required"
            || text == "Grand totals" ? T(text) : text;
    }

    private static void Toolbar(DockPanel panel, params Button[] buttons)
    {
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        foreach (var button in buttons) bar.Children.Add(button);
        DockPanel.SetDock(bar, Dock.Top);
        panel.Children.Add(bar);
    }

    private Border Metric(string label, string value)
    {
        var body = new StackPanel();
        body.Children.Add(Text(label, 13, Muted, 0, true));
        body.Children.Add(RawText(value, 25, Ink, 4, true));
        return new Border { Background = palette.Surface, BorderBrush = palette.Divider, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), MinWidth = 166, Padding = new Thickness(15, 11, 15, 11),
            Margin = new Thickness(0, 0, 10, 5), Child = body };
    }

    private sealed record Modal(Window Window, StackPanel Body);

    private Modal Form(string title, double width = 470, Window? owner = null)
    {
        var panel = new StackPanel { Margin = new Thickness(23) };
        panel.Children.Add(Text(title, 23, Ink, 0, true));
        var window = new Window { Owner = owner ?? this, Title = T(title), Width = width, SizeToContent = SizeToContent.Height,
            FontFamily = FontFamily, FontSize = FontSize, Language = Language, Background = palette.Background, Foreground = Ink,
            MaxHeight = Math.Max(400, SystemParameters.WorkArea.Height - 70), WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
        return new Modal(window, panel);
    }

    private bool Submit(Modal form, string caption, Action save, bool refresh = true)
    {
        var actions = Actions(form.Body);
        Button? submit = null;
        submit = Button(caption, () =>
        {
            if (!submit!.IsEnabled) return;
            submit.IsEnabled = false;
            try { save(); form.Window.DialogResult = true; }
            finally { submit.IsEnabled = true; }
        }, true, form.Window);
        submit.IsDefault = true;
        actions.Children.Add(submit);
        actions.Children.Add(new Button { Content = T("Cancel"), IsCancel = true, MinHeight = 36,
            Padding = new Thickness(13, 7, 13, 7) });
        if (form.Window.ShowDialog() != true) return false;
        if (refresh) RenderWorkspace();
        return true;
    }

    private static WrapPanel Actions(Panel panel)
    {
        var actions = new WrapPanel { Margin = new Thickness(0, 18, 0, 0) };
        panel.Children.Add(actions);
        return actions;
    }

    private TInput Field<TInput>(Panel panel, string label, TInput input) where TInput : FrameworkElement
    {
        panel.Children.Add(Text(label, 14, Ink, 12, true));
        AutomationProperties.SetName(input, T(label));
        input.Margin = new Thickness(0, 4, 0, 0);
        if (input is Control control)
        {
            control.MinHeight = 32;
            if (control is TextBox or PasswordBox) control.Padding = new Thickness(8, 5, 8, 5);
        }
        panel.Children.Add(input);
        return input;
    }

    private Button Button(string title, Action action, bool primary = false, Window? owner = null)
    {
        var button = new Button { Content = T(title), Padding = new Thickness(13, 7, 13, 7), MinHeight = 36,
            Margin = new Thickness(0, 0, 8, 0) };
        if (primary) button.SetResourceReference(StyleProperty, "AccentButtonStyle");
        button.Click += (_, _) => Safe(action, owner);
        return button;
    }

    private void Safe(Action action, Window? owner = null)
    {
        try { action(); }
        catch (Exception error)
        {
            MessageBox.Show(owner ?? this, UserMessage(error), T("Please check and try again"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ApplyLanguage(string code)
    {
        language = code;
        Language = XmlLanguage.GetLanguage(code == "gu" ? "gu-IN" : "en-IN");
        FontFamily = new FontFamily(code == "gu" ? "Nirmala UI, Shruti, Segoe UI" : "Segoe UI");
        Title = T("Daily EMI Collection Manager");
    }

    private ComboBox LanguageOptions() => new()
    {
        ItemsSource = new[] { "English", "ગુજરાતી" }, SelectedIndex = language == "gu" ? 1 : 0
    };

    private void AddLanguage(Panel panel, Action<string> change, Brush? color = null, string label = "Language")
    {
        var selector = LanguageOptions();
        selector.Width = 137;
        selector.MinHeight = 32;
        selector.HorizontalAlignment = HorizontalAlignment.Left;
        selector.Margin = new Thickness(0, 5, 0, 0);
        panel.Children.Add(Text(label, 13, color ?? Muted, 10, true));
        AutomationProperties.SetName(selector, T(label));
        panel.Children.Add(selector);
        selector.SelectionChanged += (_, _) => Safe(() =>
        {
            if (selector.SelectedIndex >= 0) change(selector.SelectedIndex == 1 ? "gu" : "en");
        });
    }

    private string UserMessage(Exception error)
    {
        if (error is FieldInputException field) return Format(field.Message, field.Label);
        if (error is SqliteException sqlite)
        {
            if (sqlite.Message.Contains("accounts.reference", StringComparison.Ordinal))
                return T("This account number is already in use. Enter a different account number.");
            if (sqlite.Message.Contains("users.username", StringComparison.Ordinal))
                return T("This username is already in use. Enter a different username.");
            if (sqlite.Message.Contains("field_definitions.label", StringComparison.Ordinal))
                return T("This custom field name is already in use. Enter a different name.");
            if (sqlite.Message.Contains("field_option_label", StringComparison.Ordinal))
                return T("This choice already exists. Enter a different label.");
            return T((sqlite.Result & 255) switch
            {
                5 or 6 => "Close other copies of the application and try again.",
                8 or 14 => "Choose a location you can write to. For business records, check your Windows access and try again.",
                13 => "The drive is full. Free some space and try again.",
                11 or 26 => "The file can’t be read. Choose a working backup or try again.",
                _ => "The records couldn’t be saved or opened. Check the drive and try again."
            });
        }
        if (error is BackupDecryptionException) return T(error.Message);
        if (error is CloudException cloudError)
            return T(cloudError.Kind switch
            {
                CloudFailure.Offline => "Google Drive can’t be reached. Check the internet connection and try again.",
                CloudFailure.Auth => "Google sign-in was not completed or has expired. Connect Google Drive again.",
                CloudFailure.Quota => "Your Google Drive is full. Free some space and try again.",
                _ => "Google Drive could not complete the request. Try again later."
            });
        if (error is UnauthorizedAccessException)
            return T("Windows blocked access. Choose a different folder or ask the person who installed the app to give your Windows account access.");
        if (error is IOException)
        {
            if ((error.HResult & 0xFFFF) is 32 or 33) return T("Close other copies of the application and try again.");
            if ((error.HResult & 0xFFFF) is 39 or 112) return T("The drive is full. Free some space and try again.");
            if (error.Message.StartsWith("Database schema version ", StringComparison.Ordinal))
                return T("This backup needs a newer version of the application. Update the app and try again.");
            var message = error.Message switch
            {
                "The database location record is damaged." => "The location of your records could not be read. Try restoring a backup.",
                "The active database is missing. Its location record or SQLite companion files still exist." =>
                    "Your business records file is missing. Try restoring a backup.",
                "The file is not a Daily EMI Collection Manager database." => "Choose a backup created by Daily EMI Collection Manager.",
                "SQLite found database integrity errors." => "The records file is damaged. Choose another backup.",
                "The database does not contain an administrator account." => "This file has no administrator account. Choose another backup.",
                _ => null
            };
            if (message is not null) return language == "gu" ? T(error.Message) : message;
            return T("Check that the drive is connected and that you can open the file, then try again.");
        }
        if (error is InvalidOperationException && UiText.Known(error.Message)) return T(error.Message);
        return T("Something went wrong. Try again. If the problem continues, close and reopen the application.");
    }

    private string T(string text) => UiText.For(language, text);
    private string Format(string text, params object?[] args) => string.Format(CultureInfo.CurrentCulture, T(text), args);
    private TextBlock Text(string value, double size, Brush color, double top = 0, bool bold = false) =>
        RawText(T(value), size, color, top, bold);

    private static TextBlock RawText(string value, double size, Brush color, double top = 0, bool bold = false) =>
        new() { Text = value, FontSize = size, Foreground = color, Margin = new Thickness(0, top, 0, 0),
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, TextWrapping = TextWrapping.Wrap };

    private static Brush Brush(string color) => (Brush)new BrushConverter().ConvertFromString(color)!;
}
