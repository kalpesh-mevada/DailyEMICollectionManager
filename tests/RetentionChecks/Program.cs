using DailyEMICollectionManager;
using System.IO.Compression;
using System.Xml.Linq;

var original = new Credentials("admin", "old-password-123");
var changed = new Credentials("admin", "new-password-456");
var collector = new Credentials("collector", "staff-password-123");
var first = new DateOnly(2026, 1, 10);
var root = args.Length == 2 ? Path.GetFullPath(args[1]) :
    Path.Combine(Path.GetTempPath(), "daily-emi-check-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
if (args.Length == 2)
{
    switch (args[0])
    {
        case "seed": Seed(root); break;
        case "verify": Verify(root); break;
        case "previous": Previous(root); break;
        case "upgrade": VerifyUpgrade(root); break;
        case "journey-backup":
            using (var store = new DataStore(root))
            {
                Assert(store.Open() && store.Login(new Credentials("journey-admin", "Test fixture 2026"))?.IsAdmin == true,
                    "The journey administrator login was missing.");
                store.Backup(Path.Combine(root, "Backups", "operator-backup.sqlite"));
            }
            break;
        default: throw new ArgumentException("Use seed, verify, previous, upgrade or journey-backup.");
    }
    Console.WriteLine($"{args[0]} passed.");
    return;
}

string working = Path.Combine(root, "business");
string backup = Path.Combine(root, "portable.sqlite");
AccountNumbering(Path.Combine(root, "account-numbering"));
Seed(working);
Verify(working);
Console.WriteLine("Changed password, partial payment, customer, custom field and both due views survived reopening.");

using (var business = new DataStore(working))
{
    business.Open();
    business.Login(changed);
    business.SavePreferences(new ViewPreferences("gu", true));
    business.Login(collector);
    Assert(business.ProfilePreferences == ViewPreferences.Default, "A collector inherited the administrator's preferences.");
    business.SavePreferences(new ViewPreferences("en", false));
    business.Login(changed);
    Assert(business.ProfilePreferences == new ViewPreferences("gu", true), "Another login changed the administrator's preferences.");
    using var wal = new Sqlite(FindDatabase(working));
    wal.Script("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
    business.SetBusinessName("Test collections");
    business.SetBusinessSettings("Test collections", "USD");
    Assert(File.Exists(FindDatabase(working) + "-wal"), "Expected an active WAL.");
    business.Backup(backup);
    business.Login(collector);
    Assert(business.Currency.Code == "USD", "The currency setting should apply to all user roles.");
    Reject(() => business.SetBusinessSettings("Unauthorized", "GBP"));
    Reject(() => business.Backup(Path.Combine(root, "forbidden.sqlite")));
    Reject(() => business.Restore(backup, changed));
}

var fresh = Path.Combine(root, "fresh");
using (var restored = new DataStore(fresh))
{
    Assert(!restored.Open(), "Fresh restore target should not contain a database.");
    Reject(() => restored.Restore(backup, collector));
    restored.Restore(backup, changed);
    Assert(restored.Login(changed)?.IsAdmin == true, "Restored password or role differs.");
    Assert(restored.ProfilePreferences == new ViewPreferences("gu", true), "Restoring the backup lost the profile preferences.");
    Assert(Equals(restored.Read("SELECT value FROM settings WHERE key='Business name'").Single()[0], "Test collections"),
        "Backup missed a committed WAL write.");
    Assert(restored.Read("SELECT content FROM receipts").Single()[0] is string receipt && receipt.Contains("Asha"),
        "Receipt missing from the restored backup.");
    Assert(restored.Currency.Code == "USD" && (string?)restored.Read("SELECT currency_code FROM receipts").Single()[0] == "INR",
        "Restore must retain the selected currency and the original receipt denomination.");
    Assert(restored.Read("SELECT count(*) FROM field_options WHERE parent_option_id IS NOT NULL").Single()[0] is 1L,
        "Picklist dependency was lost.");
}
Verify(fresh);
Console.WriteLine("Verified live WAL backup and restored accounts, reports, users, receipts, settings and picklist dependencies.");

var damaged = Path.Combine(root, "damaged");
Directory.CreateDirectory(damaged);
var damagedDb = Path.Combine(damaged, "collection.sqlite");
File.WriteAllText(damagedDb, "corrupt database");
File.WriteAllText(damagedDb + "-wal", "original companion");
using (var recovery = new DataStore(damaged))
{
    Reject(() => recovery.Open());
    recovery.Restore(backup, changed);
}
Assert(File.ReadAllText(damagedDb) == "corrupt database", "Original database did not survive recovery.");
Assert(File.ReadAllText(damagedDb + "-wal") == "original companion", "Original companion did not survive recovery.");
Verify(damaged);
Console.WriteLine("Recovered a corrupt database while preserving the original database and companion.");

var upgrade = Path.Combine(root, "upgrade");
Seed(upgrade);
Previous(upgrade);
VerifyUpgrade(upgrade);
Console.WriteLine("Verified a schema migration and its pre-upgrade backup.");
var recentUpgrade = Path.Combine(root, "recent-upgrade");
Seed(recentUpgrade);
Previous(recentUpgrade, version: 4);
VerifyUpgrade(recentUpgrade, version: 4);
Console.WriteLine("Upgrading the prior release preserved its custom fields and original receipts.");
Ramesh(Path.Combine(root, "ramesh"));
ScheduleChanges(Path.Combine(root, "schedule-changes"));

using (var business = new DataStore(working))
{
    business.Open();
    business.Login(changed);
    business.Reverse(1, "Cancelled", first.AddDays(2));
    Assert((long)business.AccountBalances().Single()[5]! == 15000, "Reversal did not restore the balance.");
    Assert(business.CollectionReport().Sum(row => (long)row[3]!) == 0, "Reversal did not reconcile the report.");
}
Console.WriteLine($"All retention checks passed. Test data is in {root}");

void Seed(string path)
{
    using var store = new DataStore(path);
    Assert(!store.Open(), "Expected a new data directory.");
    store.Initialize(original);
    Assert(store.Login(original)?.IsAdmin == true, "Initial administrator login failed.");
    store.CreateUser(collector, "Collector");
    store.AddCustomer("Asha", "555-0101", "Test address");
    store.AddAccount(1, "EMI-01", 15000, 3, first);
    Assert(store.PostPayment(1, 2500, "Cash", first) == 1, "Partial payment missing.");
    store.AddField("Area", "Text", null);
    store.SetCustomValue(1, 1, "Market", null);
    store.AddField("District", "Picklist", null);
    store.AddField("Ward", "Picklist", 2);
    store.AddOption(2, "Central", null);
    store.AddOption(3, "West", 1);
    store.SetCustomValue(1, 2, null, 1);
    store.SetCustomValue(1, 3, null, 2);
    store.ChangePassword(original.Password, changed.Password);
    Directory.CreateDirectory(Path.Combine(path, "Backups"));
    store.Backup(Path.Combine(path, "Backups", "operator-backup.sqlite"));
}

void Verify(string path)
{
    using var store = new DataStore(path);
    Assert(store.Open(), "Existing database was not found.");
    Assert(store.Login(original) is null, "Old password was accepted.");
    Assert(store.Login(changed)?.IsAdmin == true, "Changed password was rejected.");
    Assert((long)store.AccountBalances().Single()[5]! == 12500, "Outstanding balance differs.");
    Assert((long)store.CollectionReport().Single()[3]! == 2500, "Collections report differs.");
    Assert(Equals(store.Values("Customer", 1)[1].Text, "Market"),
        "Custom field value differs.");
    Assert(Equals(store.Read("SELECT name FROM customers").Single()[0], "Asha"), "Customer is missing.");
    Assert((long)store.Read("SELECT amount FROM payments").Single()[0]! == 2500, "Payment history differs.");
    Assert(store.Dues(first, true).Count == 0, "Instalment was overdue on its due date.");
    Assert(store.Dues(first.AddDays(1), true).Count == 1, "Newly overdue instalment was not shown.");
    Assert(store.Dues(first.AddDays(1), false).Sum(row => (long)row[3]!) == 7500, "Daily Collection Index differs.");
    Assert(store.Login(collector)?.Role == "Collector", "Collector login failed.");
}

void Previous(string path, int version = 1)
{
    var active = FindDatabase(path);
    var legacy = active + ".legacy";
    using (var db = new Sqlite(legacy, create: true))
    {
        db.Run("ATTACH DATABASE ? AS existing", active);
        db.Transaction(() =>
        {
            db.Script(Schema.Migrations[0]);
            db.Script($"""
                PRAGMA application_id={Schema.ApplicationId};
                INSERT INTO users SELECT id,username,salt,hash,iterations,role FROM existing.users;
                INSERT INTO customers SELECT id,name,phone FROM existing.customers;
                INSERT INTO accounts SELECT id,reference,customer_id,total,first_due,installment_count FROM existing.accounts;
                INSERT INTO installments SELECT * FROM existing.installments;
                INSERT INTO payments SELECT id,account_id,paid_on,amount,method,user_id FROM existing.payments;
                INSERT INTO allocations SELECT * FROM existing.allocations;
                INSERT INTO reversals SELECT * FROM existing.reversals;
                INSERT INTO receipts SELECT payment_id,content FROM existing.receipts;
                INSERT INTO audit SELECT * FROM existing.audit;
                INSERT INTO custom_fields SELECT id,label,CASE WHEN kind='Dependent Picklist' THEN 'Picklist' ELSE kind END,parent_id
                    FROM existing.field_definitions WHERE scope='Customer';
                INSERT INTO picklist_options SELECT id,field_id,label,parent_option_id FROM existing.field_options;
                INSERT INTO customer_values SELECT customer_id,field_id,value,option_id FROM existing.field_values WHERE customer_id IS NOT NULL;
                INSERT OR REPLACE INTO settings SELECT * FROM existing.settings;
                """);
            for (int index = 1; index < version; index++)
                db.Script(Schema.Migrations[index]);
            db.Script($"PRAGMA user_version={version};");
        });
    }
    File.Move(legacy, active, overwrite: true);
}

void Ramesh(string path)
{
    using var store = new DataStore(path);
    store.Initialize(original);
    store.Login(original);
    var dec1 = new DateOnly(DataStore.BusinessDate.Year - 1, 12, 1);
    var dec2 = dec1.AddDays(1);
    var dec3 = dec1.AddDays(2);
    store.DefineField(null, "Customer", "Score", "Percentage", null, true, 1, true);
    Reject(() => store.AddCustomer("Ramesh", "9000012345", "Ahmedabad"));
    store.AddCustomer("Ramesh", "9000012345", "Ahmedabad", "Fixture", new Dictionary<long, FieldValue> { [1] = new("૮૭.૫") });
    store.DefineField(null, "Finance account", "State", "Picklist", null, false, 2, true);
    store.DefineField(null, "Finance account", "City", "Dependent Picklist", 2, false, 1, true);
    store.DefineOption(null, 2, "Gujarat", null, true);
    store.DefineOption(null, 2, "Maharashtra", null, true);
    store.DefineOption(null, 3, "Ahmedabad", 1, true);
    store.OpenFinance(1, "RAM-01", 1_000_000, 100_000, dec1, dec1, new Dictionary<long, FieldValue>
    {
        [2] = new(Option: 1), [3] = new(Option: 3)
    });
    Assert(DataStore.SuggestedEmi(10_000_000) == 100_000 && DataStore.Preview(10_000_000, 100_000, dec1).Count == 100,
        "₹1,00,000 at 1% must generate 100 instalments.");
    Assert(DataStore.Preview(5_000_000, 50_000, dec1).Count == 100, "₹50,000 at 1% must generate 100 instalments.");
    Assert(DataStore.Preview(100_000, 32_000, dec1)[^1].Amount == 4000, "The final instalment must absorb the remainder.");
    Assert(store.Schedule(1).Count == 10, "₹10,000 with ₹1,000 EMI must generate 10 instalments.");
    store.DefineOption(3, 3, "Ahmedabad", 1, false);
    Assert(store.Values("Finance account", 1)[3].Option == 3, "Deactivation must preserve historical values.");
    store.UpdateFields("Finance account", 1, new Dictionary<long, FieldValue> { [2] = new(Option: 2) });
    Assert(!store.Values("Finance account", 1).ContainsKey(3), "Changing the parent must clear the invalid child.");
    Assert(store.Values("Customer", 1)[1].Text == "87.5", "Gujarati numerals were not accepted in the percentage field.");

    var submission = Guid.NewGuid();
    var receipt = store.PostPayment(1, 100_000, "Cash", dec1, "TEST-1", submission);
    Assert(store.PostPayment(1, 100_000, "Cash", dec1, "TEST-1", submission) == receipt, "Retry produced a duplicate receipt.");
    Assert(store.Outstanding(1) == 900_000, "Balance after 1 December should be ₹9,000.");
    Assert(store.CollectionAccounts(dec2).Single().Today == 100_000, "Ramesh should owe ₹1,000 on 2 December.");
    var before = store.CollectionAccounts(dec3).Single();
    Assert(before.Today == 100_000 && before.Overdue == 100_000 && before.AmountDue == 200_000, "3 December pre-payment totals differ.");
    var overdue = store.Dashboard(dec3).Customers.Single();
    Assert(overdue.Customer == "Ramesh" && overdue.Oldest == dec2 && overdue.Amount == 100_000 && overdue.Days == 1,
        "Overdue dashboard differs from the Ramesh example.");
    store.SetBusinessSettings("Daily EMI Collection Manager", "EUR");
    Assert(store.Currency.Format(store.Outstanding(1)) == "€9.000,00", "Currency setting must format the unchanged balance.");
    Assert(store.Currency.ParseInput("1.234,56") == 123456 && store.Currency.FormatInput(123456) == "1234,56",
        "Euro amount input did not follow the display locale.");
    Reject(() => store.Currency.ParseInput("1.23"));
    Assert(BusinessCurrency.Default.ParseInput("૧,૦૦,૦૦૦.૫૦") == 10000050, "Indian grouping or Gujarati digits were lost.");
    long late = store.PostPayment(1, 100_000, "Cash", dec3);
    var receipts = store.Read("SELECT currency_code,content FROM receipts ORDER BY payment_id");
    Assert(Equals(receipts[0][0], "INR") && Equals(receipts[1][0], "EUR")
        && ((string)receipts[1][1]!).Contains("€1.000,00 (EUR)"), "Receipts did not preserve their issue currencies.");
    var after = store.CollectionAccounts(dec3).Single();
    Assert(after.Today == 100_000 && after.Overdue == 0 && after.Outstanding == 800_000 && store.Dashboard(dec3).Customers.Count == 0,
        "The third-day payment did not clear the oldest due instalment.");
    var historical = store.CollectionAccounts(dec2).Single();
    Assert(historical.Today == 100_000 && historical.LaterPaid == DataStore.Iso(dec3),
        "The historical missed payment or later payment date disappeared.");
    var range = store.CollectionAccounts(dec2, dec3).Single();
    Assert(range.Today == 100_000 && range.Overdue == 0 && range.Collected == 100_000,
        "The collection date range did not separate earlier dues and payments within the inclusive range.");
    var forecast = store.CollectionAccounts(dec3.AddDays(1)).Single();
    Assert(forecast.Today == 100_000 && forecast.Overdue == 100_000 && forecast.Collected == 0, "Tomorrow's collection forecast was wrong.");
    var report = store.CustomerReport(dec1, dec3, "All");
    Assert((long)report[0].Rows.Last()[5]! == 800_000 && report[2].Rows.Count == 2, "Customer report differs from the collection index.");
    string excel = Path.Combine(path, "test.xlsx");
    ExcelReport.Save(excel, report, store.Currency, value => value, (_, value) => value?.ToString() ?? "");
    using (var workbook = ZipFile.OpenRead(excel))
    {
        using var sheet = workbook.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        Assert(XDocument.Load(sheet).Descendants(ns + "v").Any(v => v.Value == "8000"), "Excel report did not export a numeric balance.");
        using var styles = workbook.GetEntry("xl/styles.xml")!.Open();
        var format = (string?)XDocument.Load(styles).Descendants(ns + "numFmt").Single().Attribute("formatCode");
        Assert(format == store.Currency.ExcelFormat, "Excel did not use the selected currency.");
    }
    store.Reverse(late, "Test correction", dec3.AddDays(1));
    Assert(store.CollectionAccounts(dec3).Single().Outstanding == 800_000, "A later reversal changed the historical position.");
    Assert(store.Outstanding(1) == 900_000, "Reversal did not restore the current balance.");
    Reject(() => store.PostPayment(1, 900_001, "Cash", dec3.AddDays(1)));
    store.PostPayment(1, 900_000, "Cash", dec3.AddDays(1));
    Assert(store.CustomerReport(dec1, dec3.AddDays(1), "Closed")[1].Rows.Count == 1,
        "An advance payment that settles the balance should close the account.");
    Console.WriteLine("Ramesh acceptance example, EMI previews, typed fields, currency changes, Excel, reversals and advance closing passed.");
}

void AccountNumbering(string path)
{
    var today = DataStore.BusinessDate;
    using (var store = new DataStore(path))
    {
        store.Initialize(original);
        store.Login(original);
        store.AddCustomer("Account numbering fixture", "555-0111", "Test address");
        store.OpenFinance(1, "ac-009", 5000, 2500, today, today);
        store.OpenFinance(1, "AC-120A", 5000, 2500, today, today);
        store.DefineField(null, "Finance account", "Reference note", "Text", null, true, 0, true);
        Reject(() => store.OpenFinance(1, null, 5000, 2500, today, today));
        store.OpenFinance(1, null, 5000, 2500, today, today, new Dictionary<long, FieldValue> { [1] = new("First automatic account") });
    }
    using var reopened = new DataStore(path);
    Assert(reopened.Open() && reopened.Login(original) is not null, "The account numbering fixture did not reopen.");
    reopened.OpenFinance(1, null, 5000, 2500, today, today, new Dictionary<long, FieldValue> { [1] = new("Second automatic account") }, DataStore.Monthly);
    string[] expected = ["ac-009", "AC-120A", "AC-010", "AC-011"];
    Assert(reopened.Read("SELECT reference FROM accounts ORDER BY id").Select(row => (string)row[0]!).SequenceEqual(expected),
        "Automatic account numbers should advance across restarts and failed saves while preserving existing references.");
    Assert(reopened.Read("SELECT detail FROM audit WHERE action='Account opened' ORDER BY id").Select(row => (string)row[0]!).SequenceEqual(expected),
        "Account audit entries should use the saved account numbers.");
    Console.WriteLine("Account numbers incremented after reopening, kept legacy references and skipped failed saves.");
}

void ScheduleChanges(string path)
{
    var first = DataStore.BusinessDate.AddDays(-4);
    var second = first.AddDays(1);
    using (var store = new DataStore(path))
    {
        store.Initialize(original);
        store.Login(original);
        store.CreateUser(collector, "Collector");
        store.AddCustomer("Schedule fixture", "555-0104", "Test address");
        foreach (string scope in DataStore.FieldScopes)
            store.DefineField(null, scope, "Reference note", "Text", null, false, 0, true);
        store.Login(collector);
        store.OpenFinance(1, "EMI-CHANGE", 120_000, 20_000, first, first);
        Assert(store.CollectionAccounts(first).Single().Today == 20_000, "The first daily instalment did not become due.");
        var next = store.CollectionAccounts(second).Single();
        Assert(next.Today == 20_000 && next.Overdue == 20_000 && next.Outstanding == 120_000,
            "The next day did not automatically accrue the daily EMI.");
        long payment = store.PostPayment(1, 25_000, "Cash", first,
            fields: new Dictionary<long, FieldValue> { [5] = new("payment note") });
        var plan = store.PreviewEmiChange(1, 12_500, second, second);
        Assert(plan.Starts == second.AddDays(1) && plan.PreservedCount == 2 && plan.Schedule[^1].Amount == 5000,
            "The preview did not protect the advance allocation or calculate the final instalment.");
        store.ChangeDailyEmi(1, 12_500, second, second);
        Assert(store.Outstanding(1) == 95_000 && store.CollectionAccounts(second).Single().Today == 15_000,
            "Changing EMI altered the balance or the second day's existing allocation.");
        Assert(store.CollectionAccounts(plan.Starts).Single().Today == 12_500, "The revised daily EMI did not become due automatically.");
        Assert(store.Schedule(1).Sum(row => (long)row[1]!) == 120_000 && store.Read("SELECT count(*) FROM payments").Single()[0] is 1L,
            "Changing EMI altered the scheduled principal or created a payment.");
        Assert(store.Values("Payment history", payment)[5].Text == "payment note", "The payment field was not saved with its payment.");
        var monthly = DataStore.Preview(250_000, 100_000, new DateOnly(2027, 1, 31), DataStore.Monthly);
        Assert(monthly.Select(line => DataStore.Iso(line.Due)).SequenceEqual(["2027-01-31", "2027-02-28", "2027-03-31"])
            && monthly.Select(line => line.Amount).SequenceEqual([100_000L, 100_000L, 50_000L]),
            "Monthly instalments did not fall on the same day of each month (month-end clamped).");
        store.OpenFinance(1, "MONTHLY-1", 250_000, 100_000, first, first.AddDays(1), null, DataStore.Monthly);
        Assert(store.Read("SELECT count(*) FROM installments i JOIN accounts a ON a.id=i.account_id WHERE a.reference='MONTHLY-1'").Single()[0] is 3L
            && store.Read("SELECT frequency FROM accounts WHERE reference='MONTHLY-1'").Single()[0] is "Monthly"
            && store.Read("SELECT frequency FROM accounts WHERE reference='EMI-CHANGE'").Single()[0] is "Daily",
            "The installment type was not stored per account.");
        long monthlyId = (long)store.Read("SELECT id FROM accounts WHERE reference='MONTHLY-1'").Single()[0]!;
        var monthlyPlan = store.PreviewEmiChange(monthlyId, 125_000, first.AddDays(1), first.AddDays(1));
        Assert(monthlyPlan.Schedule.Count == 2 && monthlyPlan.Schedule[0].Due.AddMonths(1) == monthlyPlan.Schedule[1].Due,
            "Changing a monthly EMI did not keep monthly spacing.");
        var key = $"1:{DataStore.Iso(first)}";
        store.UpdateFields("Daily Collection", key, new Dictionary<long, FieldValue> { [3] = new("collection note") });
        Assert(store.Values("Daily Collection", $"1:{DataStore.Iso(second)}").Count == 0,
            "A collection field value leaked between dates.");
        store.UpdateFields("Overdue", 1, new Dictionary<long, FieldValue> { [4] = new("overdue note") });
        long userId = store.RequireUser().Id;
        store.UpdateFields("Profile Settings", userId, new Dictionary<long, FieldValue> { [8] = new("profile note") });
        Reject(() => store.UpdateFields("Administration", "business", new Dictionary<long, FieldValue> { [7] = new("denied") }));
        Reject(() => store.UpdateFields("Profile Settings", 1, new Dictionary<long, FieldValue> { [8] = new("denied") }));
        store.Login(original);
        store.UpdateFields("All Customer Report", "test-report", new Dictionary<long, FieldValue> { [6] = new("report note") });
        store.UpdateFields("Administration", "business", new Dictionary<long, FieldValue> { [7] = new("business note") });
    }
    using var reopened = new DataStore(path);
    Assert(reopened.Open() && reopened.Login(original) is not null, "The revised data did not reopen.");
    var today = reopened.CollectionAccounts(second.AddDays(2)).Single(account => account.Reference == "EMI-CHANGE");
    Assert(today.Today == 12_500 && today.Overdue == 27_500, "Missed days after rescheduling did not accrue correctly.");
    Assert(reopened.Values("Administration", "business")[7].Text == "business note"
        && reopened.Values("All Customer Report", "test-report")[6].Text == "report note"
        && reopened.Values("Overdue", 1)[4].Text == "overdue note", "Module data did not survive reopening.");
    Console.WriteLine("Automatic daily dues, collector EMI changes, protected allocations, and module custom fields passed.");
}

void VerifyUpgrade(string path, int version = 1)
{
    Verify(path);
    using (var db = new Sqlite(FindDatabase(path), readOnly: true))
    {
        Assert(Equals(db.Scalar("PRAGMA user_version"), (long)Schema.Version), "Schema was not upgraded.");
        Assert(Equals(db.Scalar("SELECT currency_code FROM receipts"), "INR"), "Legacy receipts must retain their original INR denomination.");
    }
    var preMigration = Directory.GetFiles(Path.Combine(path, "Backups"), $"pre-upgrade-v{version}-*.sqlite").Single();
    using var backupDb = new Sqlite(preMigration, readOnly: true);
    Assert(Equals(backupDb.Scalar("PRAGMA user_version"), (long)version), "Pre-upgrade backup has the wrong schema.");
    Assert(Equals(backupDb.Scalar("SELECT amount FROM payments"), 2500L), "Pre-upgrade backup lost the payment.");
}

static string FindDatabase(string path) =>
    Path.Combine(path, "Databases", File.ReadAllText(Path.Combine(path, "active-database")), "collection.sqlite");

static void Assert(bool condition, string error)
{
    if (!condition) throw new Exception(error);
}

static void Reject(Action action)
{
    try { action(); }
    catch (InvalidOperationException) { return; }
    catch (IOException) { return; }
    throw new Exception("Expected the operation to be rejected.");
}
