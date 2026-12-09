using DailyEMICollectionManager;
using System.Data;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

internal static class Program
{
    private const string Username = "journey-admin";
    private const string Password = "Test fixture 2026";
    private const string Business = "Sample EMI Business";
    private const string Customer = "Asha Test";
    private const string Account = "AC-001";
    private const string Mobile = "+91 90000 12345";
    private static App app = null!;
    private static Exception? modalError;

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            var data = args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), $"emi-journey-{Guid.NewGuid():N}");
            app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.InitializeComponent();
            if (args.Length > 0 && args[0] == "preview")
            {
                app.ShutdownMode = ShutdownMode.OnMainWindowClose;
                return app.Run(new MainWindow(data));
            }
            if (args.Length == 0 || args[0] == "first") FirstPayment(data);
            if (args.Length == 0 || args[0] == "return") Reopen(data);
            if (args.Length == 0 || args[0] == "login") LoginFlow();
            if (args.Length == 0 || args[0] == "pages") Pagination();
            Console.WriteLine("WPF journey passed.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            if (app is not null && !app.Dispatcher.HasShutdownStarted) app.Shutdown();
        }
    }

    private static void Pagination()
    {
        var data = Path.Combine(Path.GetTempPath(), $"emi-pages-{Guid.NewGuid():N}");
        var admin = new Credentials(Username, Password);
        var today = DataStore.BusinessDate;
        using (var store = new DataStore(data))
        {
            store.Initialize(admin, Business);
            store.Login(admin);
            for (int number = 1; number <= 52; number++)
            {
                store.AddCustomer($"Customer {number:00}", $"90000{number:00000}", "Ahmedabad");
                store.OpenFinance(number, $"AC-{number:00}", number == 1 ? 500_000 : 50_000, 10_000, today.AddDays(-2), today.AddDays(-2));
                store.PostPayment(number, 100, "Cash", today);
            }
        }

        var window = Open(data);
        try
        {
            Set(window, "Username", Username);
            Field<PasswordBox>(window, "Password").Password = Password;
            Click(window, "Sign in");
            CheckPageCount(window, 52);
            SortBy(window, "Account number");
            SortBy(window, "Account number");
            Assert(((CollectionAccount)Grid(window).Items[0]).Reference == "AC-52", "Daily Collection sorting should include all pages.");
            Click(window, "Next page");
            Set(window, "Search by customer name, mobile number, or account number", "AC-52");
            Assert(Grid(window).Items.Count == 1 && ((CollectionAccount)Grid(window).Items[0]).Reference == "AC-52",
                "Daily Collection search should look across pages.");

            Click(window, "Customers");
            CheckPageCount(window, 52);
            Click(window, "Next page");
            Assert((string)((DataRowView)Grid(window).Items[0])["Customer"] == "Customer 26", "The second page skipped the wrong rows.");
            Click(window, "Next page");
            Assert(Grid(window).Items.Count == 2 && !HasButton(window, "Next page").IsEnabled, "The final page should hold two rows.");
            Click(window, "Previous page");
            Assert(Grid(window).Items.Count == 25 && HasButton(window, "Next page").IsEnabled, "Previous page should restore the full middle page.");

            SortBy(window, "ID");
            Assert((string)((DataRowView)Grid(window).Items[0])["ID"] == "1", "Numeric sorting should start on the first page.");
            SortBy(window, "ID");
            Assert((string)((DataRowView)Grid(window).Items[0])["ID"] == "52", "Descending sorting should include all pages.");
            Click(window, "Next page");
            Assert((string)((DataRowView)Grid(window).Items[0])["ID"] == "27", "Pagination should preserve sorting.");

            Set(window, "Search this list", "9000000001");
            Assert(Grid(window).Items.Count == 1 && (string)((DataRowView)Grid(window).Items[0])["Customer"] == "Customer 01",
                "Customer search should find matches across all pages.");
            Set(window, "Search this list", "");
            HasText(window, "Page 1 of 3 · 52 rows");
            Field<ComboBox>(window, "Rows per page").SelectedItem = 50;
            Assert(Grid(window).Items.Count == 50, "Changing the page size should show 50 rows.");
            Field<ComboBox>(window, "Rows per page").SelectedItem = 100;
            Assert(Grid(window).Items.Count == 52 && !HasButton(window, "Next page").IsEnabled, "The 100-row option should fit the whole list.");

            foreach (var module in new[] { "Overdue", "Finance accounts", "Payment history" })
            {
                Click(window, module);
                CheckPageCount(window, 52);
            }
            Click(window, "Finance accounts");
            Grid(window).SelectedIndex = 0;
            InNextDialog("EMI schedule · AC-01", dialog =>
            {
                HasText(dialog, "Page 1 of 2 · 50 rows");
                Click(dialog, "Next page");
                HasText(dialog, "Page 2 of 2 · 50 rows");
                dialog.Close();
            });
            Click(window, "EMI schedule");
            CheckModal();
            foreach (var module in new[] { "All Customer Report", "Administration" })
            {
                Click(window, module);
                Assert(Grid(window).Items.Count == 25 && HasButton(window, "Next page").IsEnabled, $"{module} should have a paginated list.");
            }
        }
        finally { window.Close(); }
        Console.WriteLine("Pagination passed across daily collections, customers, overdue accounts, finance accounts, payments, reports and administration.");

        static void CheckPageCount(Window window, int count)
        {
            Assert(Grid(window).Items.Count == 25 && !HasButton(window, "Previous page").IsEnabled &&
                HasButton(window, "Next page") is { IsEnabled: true, IsVisible: true },
                "Expected a first page of 25 rows.");
            HasText(window, $"Page 1 of 3 · {count} rows");
        }

        static void SortBy(Window window, string heading)
        {
            var header = Elements<DataGridColumnHeader>(Grid(window)).Single(item => Equals(item.Content, heading));
            // Invoke the header's click behavior without moving the user's mouse.
            typeof(DataGridColumnHeader).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(header, null);
        }
    }

    private static void LoginFlow()
    {
        var data = Path.Combine(Path.GetTempPath(), $"emi-login-{Guid.NewGuid():N}");
        var admin = new Credentials(Username, Password);
        var collector = new Credentials("journey-collector", "Collector fixture 1");
        var updated = collector with { Password = "Collector fixture 2" };
        var disabled = new Credentials("journey-disabled", "Disabled fixture 1");
        using (var store = new DataStore(data))
        {
            Assert(!store.Open(), "Expected a fresh login fixture.");
            store.Initialize(admin, Business);
            Assert(store.Login(admin)?.IsAdmin == true, "The administrator login failed.");
            store.CreateUser(collector, "Collector");
            store.CreateUser(disabled, "Collector");
            var disabledId = (long)store.Read("SELECT id FROM users WHERE username=?", disabled.Name).Single()[0]!;
            store.ManageUser(disabledId, "Collector", active: false, newPassword: "");

            foreach (var invalid in new[] { admin with { Password = "wrong password" }, admin with { Name = "unknown-user" },
                         new Credentials("", ""), admin with { Password = "" }, disabled })
                Assert(store.Login(invalid) is null && store.CurrentUser is null, "Invalid credentials created a session.");

            Assert(store.Login(collector)?.Role == "Collector", "Collector login failed.");
            bool rejected = false;
            try { store.ChangePassword("wrong password", updated.Password); }
            catch (InvalidOperationException) { rejected = true; }
            Assert(rejected && store.Login(collector) is not null, "Changing a password without the current password should fail.");
            store.ChangePassword(collector.Password, updated.Password);
            Assert(store.Login(collector) is null && store.Login(updated)?.Role == "Collector", "The password change did not replace the old password.");
            store.Logout();
            Assert(store.CurrentUser is null, "Signing out left an authenticated session.");
        }
        Console.WriteLine("Authentication rejected wrong, blank, unknown, and disabled credentials. Password change and sign-out passed.");

        var window = Open(data);
        try
        {
            SignIn(window, admin);
            HasButton(window, "Administration");
            HasButton(window, "All Customer Report");
            Click(window, "Backup & Restore");
            HasButton(window, "Restore from Google Drive");
            HasButton(window, "Restore Backup");
            CheckFieldActionsHidden(window);
            if (Elements<Button>(window).Any(button => Equals(button.Content, "Upload backup in browser")))
            {
                HasText(window, "Browser upload");
                HasButton(window, "Open local backups");
                Assert(!Elements<TextBlock>(window).Any(block => block.Text == "Last successful online backup"),
                    "Browser mode should let Drive confirm its own uploads.");
            }
            Click(window, "Profile Settings");
            HasButton(window, "Save preferences");
            HasButton(window, "Change password");
            CheckFieldActionsHidden(window);
            Click(window, "Administration");
            HasButton(window, "Custom field settings");
            Click(window, "Sign out");
            Assert(Field<TextBox>(window, "Username").Text.Length == 0 && Field<PasswordBox>(window, "Password").Password.Length == 0,
                "Signing out left the previous credentials on the form.");
            SignIn(window, updated);
            Assert(!Elements<Button>(window).Any(button => button.Content is "Administration" or "All Customer Report"),
                "A collector could see administrator navigation.");
            HasButton(window, "Finance accounts");
            Click(window, "Profile Settings");
            HasButton(window, "Save preferences");
            CheckFieldActionsHidden(window);
        }
        finally { window.Close(); }

        window = Open(data);
        try
        {
            HasText(window, "Sign in");
            SignIn(window, updated);
            HasButton(window, "Sign out");
        }
        finally { window.Close(); }
        Console.WriteLine("WPF administrator and collector sign-in, role-specific navigation, sign-out, and sign-in after reopening passed.");

        static void SignIn(Window login, Credentials credentials)
        {
            Set(login, "Username", credentials.Name);
            Field<PasswordBox>(login, "Password").Password = credentials.Password;
            Click(login, "Sign in");
            HasText(login, "Daily Collection");
        }

        static void CheckFieldActionsHidden(Window window)
        {
            Refresh(window);
            Assert(!Elements<Button>(window).Any(button =>
                button.Content is "Configure fields" or "Custom fields" or "Custom field settings" or "Add custom field"),
                "Backup & Restore and Profile Settings should open without custom-field controls.");
        }
    }

    private static void FirstPayment(string data)
    {
        var window = Open(data);
        try
        {
            HasButton(window, "Restore from Backup");
            var language = Field<ComboBox>(window, "Language");
            language.SelectedIndex = 1;
            HasButton(window, "મારો વ્યવસાય સેટ કરો");
            Field<ComboBox>(window, "ભાષા").SelectedIndex = 0;
            Click(window, "Set Up My Business");
            Set(window, "Business name", Business);
            Click(window, "Continue");
            Set(window, "Administrator username", Username);
            Field<PasswordBox>(window, "Password (10–256 characters)").Password = Password;
            Field<PasswordBox>(window, "Confirm password").Password = Password;
            Assert(!Elements<TextBox>(window).Any(box => box.Text == Customer), "Setup must not ask for a customer.");
            Click(window, "Finish Setup");
            HasText(window, "Customers");
            InNextDialog("Add customer", dialog =>
            {
                Set(dialog, "Customer name", Customer);
                Set(dialog, "Mobile number", Mobile);
                Set(dialog, "Address", "Ahmedabad");
                Click(dialog, "Save customer");
            });
            Click(window, "Add customer");
            CheckModal();
            Click(window, "Daily Collection");
            HasText(window, "Daily Collection");
            HasText(window, Business);

            InNextDialog("Set Up EMI Account", dialog =>
            {
                var number = Field<TextBox>(dialog, "Account number");
                Assert(number.IsReadOnly && number.Text == "Assigned automatically when you save",
                    "New EMI accounts should allocate an account number automatically.");
                Set(dialog, "Amount given (₹)", "300");
                var emi = Field<TextBox>(dialog, "Daily EMI (₹)");
                Assert(!emi.IsReadOnly && emi.Text == "3.00", "Daily EMI should be editable with the suggested amount.");
                Set(dialog, "Daily EMI (₹)", "100");
                Click(dialog, "Save EMI Account");
            });
            Click(window, "Set Up EMI Account");
            CheckModal();
            HasText(window, "Today’s Pending");
            var period = Field<ComboBox>(window, "Collected date");
            Assert(Equals(period.SelectedItem, "Today"), "Daily Collection must default to Today.");
            period.SelectedItem = "Tomorrow";
            Assert((long)((CollectionAccount)Grid(window).Items[0]).Today == 10000,
                "Tomorrow did not show the scheduled instalment.");
            Field<ComboBox>(window, "Collected date").SelectedItem = "Custom range";
            Field<DatePicker>(window, "To").SelectedDate = DataStore.BusinessDate.AddDays(1).ToDateTime(TimeOnly.MinValue);
            Click(window, "Apply Filters");
            Assert(((CollectionAccount)Grid(window).Items[0]).Today == 20000, "The custom range did not include both days.");
            Click(window, "Back to today");
            HasText(window, "Previous Overdue");
            HasText(window, "Total Outstanding");

            var search = Field<TextBox>(window, "Search by customer name, mobile number, or account number");
            foreach (var query in new[] { "Asha", "9000012345", "૯૦૦૦૦૧૨૩૪૫", "ac-001" })
            {
                search.Text = query;
                Assert(Grid(window).Items.Count == 1, $"Search did not find the account for {query}.");
            }
            search.Text = "unmatched";
            Assert(Grid(window).Items.Count == 0, "An unmatched search returned rows.");
            search.Text = Account;
            Refresh(window);

            InNextDialog("Custom field settings", dialog =>
            {
                Assert(Equals(Field<ComboBox>(dialog, "Form").SelectedItem, "Daily Collection"),
                    "Configuring fields did not select the current module.");
                InNextDialog("Add custom field", editor =>
                {
                    Set(editor, "Field name", "Visit note");
                    Click(editor, "Save field");
                });
                Click(dialog, "Add custom field");
                dialog.Close();
            });
            Click(window, "Configure fields");
            CheckModal();
            Grid(window).SelectedIndex = 0;
            InNextDialog("Custom fields · Daily Collection", dialog =>
            {
                Set(dialog, "Visit note", "Visit confirmed");
                Click(dialog, "Save");
            });
            Click(window, "Custom fields");
            CheckModal();

            InNextDialog("Record Payment", dialog =>
            {
                var amount = Field<TextBox>(dialog, "Amount received (₹)");
                Assert(amount.Text == "100.00", "Expected the current due amount to be prefilled.");
                amount.Text = "40.00";
                InNextDialog("Payment Saved", receipt =>
                {
                    HasText(receipt, "Updated Outstanding");
                    HasText(receipt, "₹260.00");
                    Assert(Elements<TextBlock>(receipt).Any(block => block.Text.Contains("Payment receipt #000001")),
                        "The saved payment did not show a receipt.");
                    Click(receipt, "Done");
                });
                Click(dialog, "Save Payment");
            });
            Click(window, "Collect Payment");
            CheckModal();
            var row = (CollectionAccount)Grid(window).Items[0];
            Assert(row.Today == 6000 && row.Outstanding == 26000, "The collection list did not update after the partial payment.");
            Click(window, "Finance accounts");
            Grid(window).SelectedIndex = 0;
            InNextDialog("Change Daily EMI", dialog =>
            {
                Set(dialog, "Daily EMI (₹)", "50");
                Click(dialog, "Save Daily EMI");
            });
            Click(window, "Change Daily EMI");
            CheckModal();
            Click(window, "Daily Collection");
            row = (CollectionAccount)Grid(window).Items[0];
            Assert(row.Today == 6000 && row.Outstanding == 26000, "Changing EMI altered today's payment or the account balance.");

            Click(window, "Administration");
            InNextDialog("Business settings", dialog =>
            {
                var currencies = Field<ComboBox>(dialog, "Business currency");
                Assert(Equals(currencies.SelectedItem, "INR · Indian rupee"), "The default business currency was not INR.");
                currencies.SelectedItem = "USD · US dollar";
                Click(dialog, "Save settings");
            });
            Click(window, "Business settings");
            CheckModal();
            Click(window, "Daily Collection");
            HasText(window, "$260.00");
            InNextDialog("Record Payment", dialog =>
            {
                Assert(Field<TextBox>(dialog, "Amount received ($)").Text == "60.00", "The payment form did not use the updated currency.");
                dialog.Close();
            });
            Click(window, "Collect Payment");
            CheckModal();
            Click(window, "Overdue");
            HasText(window, "$260.00");
            Click(window, "All Customer Report");
            Assert(Grid(window).Items.OfType<DataRowView>().Any(reportRow => Equals(reportRow["Outstanding"], "$260.00")),
                "The customer report did not use the updated currency.");
            Click(window, "Payment history");
            Grid(window).SelectedIndex = 0;
            InNextDialog("Receipt #000001", dialog =>
            {
                HasText(dialog, "$40.00");
                HasText(dialog, "Original receipt issued in INR");
                Assert(Elements<TextBlock>(dialog).Any(block => block.Text.Contains("₹40.00")), "The original receipt was changed.");
                Click(dialog, "Done");
            });
            Click(window, "View receipt");
            CheckModal();

            Click(window, "Profile Settings");
            Field<ComboBox>(window, "Language").SelectedIndex = 1;
            Field<ComboBox>(window, "Appearance").SelectedIndex = 1;
            Click(window, "Save preferences");
            HasText(window, "પ્રોફાઇલ સેટિંગ્સ");
            Assert(DarkBrush(window.Background), "Dark mode did not change the window background.");
            Click(window, "દૈનિક વસૂલાત");
            Assert(DarkBrush(Grid(window).RowBackground), "Dark mode did not change the collection table.");
            HasText(window, "દૈનિક વસૂલાત");
        }
        finally { window.Close(); }
        Console.WriteLine("First launch, preferences, currency switching across views, payment and receipt passed.");
    }

    private static void Reopen(string data)
    {
        var window = Open(data);
        try
        {
            HasText(window, "લૉગ ઇન કરો");
            Assert(DarkBrush(window.Background), "Dark mode was not restored on reopen.");
            Assert(!Elements<Button>(window).Any(button => Equals(button.Content, "મારો વ્યવસાય સેટ કરો")),
                "An existing business displayed the setup screen.");
            Set(window, "યુઝરનેમ", Username);
            Field<PasswordBox>(window, "પાસવર્ડ").Password = Password;
            Click(window, "લૉગ ઇન કરો");
            HasText(window, "દૈનિક વસૂલાત");
            HasText(window, Business);
            HasText(window, "$260.00");
            var row = (CollectionAccount)Grid(window).Items[0];
            Assert(row.Customer == Customer && row.Mobile == Mobile && row.Reference == Account && row.Outstanding == 26000,
                "The existing account or partial payment balance was lost.");
            Click(window, "ચુકવણીનો ઇતિહાસ");
            Assert(Grid(window).Items.Count == 1, "The existing payment did not appear after signing back in.");
            Click(window, "સંચાલન");
            HasButton(window, "હમણાં બેકઅપ લો");
            HasButton(window, "બેકઅપ પાછો મેળવો");
            Click(window, "પ્રોફાઇલ સેટિંગ્સ");
            Assert(Field<ComboBox>(window, "દેખાવ").SelectedIndex == 1, "The saved appearance was not selected.");
            Field<ComboBox>(window, "દેખાવ").SelectedIndex = 0;
            Click(window, "પસંદગીઓ સાચવો");
            Assert(!DarkBrush(window.Background), "Light mode did not restore the light background.");
            Field<ComboBox>(window, "દેખાવ").SelectedIndex = 1;
            Click(window, "પસંદગીઓ સાચવો");
        }
        finally { window.Close(); }
        using var store = new DataStore(data);
        Assert(store.Open() && store.SignInPreferences == new ViewPreferences("gu", true),
            "The language and appearance preferences did not survive reopening.");
        Assert(store.Login(new Credentials(Username, Password))?.IsAdmin == true, "The existing login was lost.");
        Assert(store.ProfilePreferences == new ViewPreferences("gu", true), "The profile preferences did not survive reopening.");
        Assert(store.Currency.Code == "USD", "The business currency did not survive reopening.");
        Assert(store.Schedule(1).Count == 5 && store.CollectionReport().Sum(row => (long)row[3]!) == 4000,
            "The EMI schedule or recorded payment changed.");
        Console.WriteLine("Existing login, language, customer, account, payment history and balances passed.");
    }

    private static MainWindow Open(string data)
    {
        var window = new MainWindow(data);
        window.Show();
        Refresh(window);
        return window;
    }

    private static void InNextDialog(string title, Action<Window> check)
    {
        app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            var dialog = app.Windows.OfType<Window>().SingleOrDefault(w => w.Title == title);
            try
            {
                if (dialog is null) throw new InvalidOperationException($"Expected dialog {title}.");
                Refresh(dialog);
                check(dialog);
            }
            catch (Exception error)
            {
                modalError = error;
                dialog?.Close();
            }
        });
    }

    private static void CheckModal()
    {
        if (modalError is not null) throw new Exception("A WPF dialog check failed.", modalError);
    }

    private static void Refresh(Window window)
    {
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
        window.UpdateLayout();
    }

    private static DataGrid Grid(Window window)
    {
        Refresh(window);
        return Elements<DataGrid>(window).Single();
    }
    private static bool DarkBrush(Brush brush) => brush is SolidColorBrush solid &&
        solid.Color.R < 100 && solid.Color.G < 100 && solid.Color.B < 100;
    private static T Field<T>(Window window, string name) where T : Control
    {
        Refresh(window);
        return Elements<T>(window).Single(input => AutomationProperties.GetName(input) == name);
    }
    private static void Set(Window window, string name, string value) => Field<TextBox>(window, name).Text = value;
    private static Button HasButton(Window window, string caption)
    {
        Refresh(window);
        return Elements<Button>(window).Single(button => Equals(button.Content, caption));
    }

    private static void Click(Window window, string caption) =>
        HasButton(window, caption).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void HasText(Window window, string content)
    {
        Refresh(window);
        Assert(Elements<TextBlock>(window).Any(block => block.Text == content), $"Expected text {content}.");
    }

    private static IEnumerable<T> Elements<T>(DependencyObject root)
    {
        if (root is T element) yield return element;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Elements<T>(VisualTreeHelper.GetChild(root, index)))
                yield return child;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
