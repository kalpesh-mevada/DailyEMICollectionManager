using System.Globalization;
using System.Numerics;

namespace DailyEMICollectionManager;

internal sealed record EmiLine(DateOnly Due, long Amount);
internal sealed record EmiRevision(DateOnly Starts, int PreservedCount, List<EmiLine> Schedule);
internal sealed record OverdueCustomer(long Id, string Customer, string Mobile, long Amount, DateOnly Oldest, int Days);
internal sealed record CollectionDashboard(long Collected, long Pending, long Overdue, long Outstanding, List<OverdueCustomer> Customers);
internal sealed record ReportSection(string Name, string[] Headers, List<object?[]> Rows, int[] MoneyColumns);

internal sealed partial class DataStore
{
    private static readonly TimeZoneInfo BusinessZone = TimeZoneInfo.FindSystemTimeZoneById("India Standard Time");
    public static DateOnly BusinessDate => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, BusinessZone));
    public static long SuggestedEmi(long amount) => Math.Max(1, amount / 100 + (amount % 100 >= 50 ? 1 : 0));

    public const string Daily = "Daily", Monthly = "Monthly";
    private const int MaxMonthly = 600;

    public static string CheckFrequency(string frequency) =>
        frequency is Daily or Monthly ? frequency : throw new InvalidOperationException("Choose Daily or Monthly installments.");

    /// <summary>Builds the instalments. Monthly dues fall on the same day each month; a day missing from a shorter month falls on its last day.</summary>
    public static List<EmiLine> Preview(long amount, long emi, DateOnly first, string frequency = Daily)
    {
        bool monthly = CheckFrequency(frequency) == Monthly;
        if (amount <= 0 || emi <= 0 || emi > amount)
            throw new InvalidOperationException(monthly ? "Enter a monthly EMI greater than zero and no higher than the amount given."
                : "Enter a daily EMI greater than zero and no higher than the amount given.");
        long count = (amount - 1) / emi + 1;
        if (monthly ? count > MaxMonthly || first.AddMonths(0).Year + count / 12 + 1 > 9999 : count > 3660 || first.DayNumber + count - 1 > DateOnly.MaxValue.DayNumber)
            throw new InvalidOperationException(monthly ? "Use a monthly EMI that produces no more than 600 instalments."
                : "Use a daily EMI that produces no more than 3,660 instalments.");
        var rows = new List<EmiLine>((int)count);
        for (int index = 0; index < count; index++)
            rows.Add(new EmiLine(monthly ? first.AddMonths(index) : first.AddDays(index), Math.Min(emi, amount - index * emi)));
        return rows;
    }

    public void AddCustomer(string name, string phone, string address, string notes = "",
        IReadOnlyDictionary<long, FieldValue>? fields = null)
    {
        name = Required(name, "Customer name");
        phone = Required(phone, "Mobile number");
        address = Required(address, "Address");
        Write("Customer added", name, () =>
        {
            Db.Run("INSERT INTO customers(name,phone,address,notes) VALUES(?,?,?,?)", name, phone.Trim(), address.Trim(), notes.Trim());
            SaveFields("Customer", Db.LastId, fields ?? new Dictionary<long, FieldValue>(), creating: true);
        });
    }

    public void UpdateCustomer(long id, string name, string phone, string address, string notes,
        IReadOnlyDictionary<long, FieldValue> fields)
    {
        name = Required(name, "Customer name");
        phone = Required(phone, "Mobile number");
        address = Required(address, "Address");
        Write("Customer updated", name, () =>
        {
            Db.Run("UPDATE customers SET name=?,phone=?,address=?,notes=? WHERE id=?", name, phone.Trim(), address.Trim(), notes.Trim(), id);
            SaveFields("Customer", id, fields);
        });
    }

    public void OpenFinance(long customer, string? reference, long amount, long emi, DateOnly disbursed, DateOnly first,
        IReadOnlyDictionary<long, FieldValue>? fields = null, string frequency = Daily)
    {
        RequireUser();
        if (disbursed > BusinessDate || first < disbursed)
            throw new InvalidOperationException("Choose a disbursement date through today and a first due date on or after disbursement.");
        CreateAccount(customer, reference, amount, disbursed, emi, Preview(amount, emi, first, frequency), fields, frequency);
    }

    public void AddAccount(long customer, string reference, long total, int count, DateOnly first)
    {
        if (count < 1 || count > 3660 || total < count)
            throw new InvalidOperationException("Enter between 1 and 3,660 instalments with at least 0.01 per instalment.");
        var schedule = Enumerable.Range(0, count).Select(i => new EmiLine(first.AddDays(i),
            total / count + (i < total % count ? 1 : 0))).ToList();
        CreateAccount(customer, reference, total, null, schedule[0].Amount, schedule, null);
    }

    private void CreateAccount(long customer, string? reference, long amount, DateOnly? disbursed, long emi, List<EmiLine> schedule,
        IReadOnlyDictionary<long, FieldValue>? fields, string frequency = Daily)
    {
        Write("Account opened", () =>
        {
            string number = reference is null ? NextAccountNumber() : Required(reference, "Account number");
            Db.Run("""
                INSERT INTO accounts(reference,customer_id,total,first_due,installment_count,disbursed_on,daily_emi,daily_emi_effective,frequency)
                VALUES(?,?,?,?,?,?,?,?,?)
                """, number, customer, amount, Iso(schedule[0].Due), schedule.Count, disbursed is { } day ? Iso(day) : null,
                emi, Iso(schedule[0].Due), CheckFrequency(frequency));
            long id = Db.LastId;
            foreach (var line in schedule)
                Db.Run("INSERT INTO installments(account_id,due_date,amount) VALUES(?,?,?)", id, Iso(line.Due), line.Amount);
            SaveFields("Finance account", id, fields ?? new Dictionary<long, FieldValue>(), creating: true);
            return number;
        });
    }

    private string NextAccountNumber()
    {
        // Strip leading zeroes so even long account numbers can be compared as text without SQLite integer overflow.
        var latest = (string?)Db.Scalar("""
            SELECT suffix FROM (
                SELECT ltrim(substr(reference,4), '0') AS suffix FROM accounts WHERE reference LIKE 'AC-%'
            )
            WHERE suffix <> '' AND suffix NOT GLOB '*[^0-9]*'
            ORDER BY length(suffix) DESC, suffix DESC LIMIT 1
            """);
        var next = BigInteger.Parse(latest ?? "0", CultureInfo.InvariantCulture) + 1;
        return "AC-" + next.ToString("D3", CultureInfo.InvariantCulture);
    }

    public EmiRevision PreviewEmiChange(long account, long emi, DateOnly effective, DateOnly today)
    {
        if (effective < today)
            throw new InvalidOperationException("Choose today or a later date for the new daily EMI.");
        var summary = Read("""
            SELECT a.total,a.first_due,a.frequency,
                (SELECT MAX(i.due_date) FROM installments i JOIN allocations al ON al.installment_id=i.id WHERE i.account_id=a.id)
            FROM accounts a WHERE a.id=?
            """, account).Single();
        long amount = (long)summary[0]!;
        string frequency = (string)summary[2]!;
        if (emi <= 0 || emi > amount)
            throw new InvalidOperationException(frequency == Monthly ? "Enter a monthly EMI greater than zero and no higher than the amount given."
                : "Enter a daily EMI greater than zero and no higher than the amount given.");

        var first = DateOnly.ParseExact((string)summary[1]!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var start = effective < first ? first : effective;
        if (summary[3] is string protectedDate)
        {
            var lastAllocation = DateOnly.ParseExact(protectedDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (lastAllocation == DateOnly.MaxValue)
                throw new InvalidOperationException("There are no unallocated instalments to reschedule from this date.");
            if (lastAllocation >= start) start = lastAllocation.AddDays(1);
        }
        var remaining = Read("""
            SELECT COUNT(CASE WHEN due_date<?2 THEN 1 END),COALESCE(SUM(CASE WHEN due_date>=?2 THEN amount END),0)
            FROM installments WHERE account_id=?1
            """, account, Iso(start)).Single();
        long rescheduled = (long)remaining[1]!;
        if (rescheduled == 0)
            throw new InvalidOperationException("There are no unallocated instalments to reschedule from this date.");
        int preserved = (int)(long)remaining[0]!;
        var schedule = Preview(rescheduled, Math.Min(emi, rescheduled), start, frequency);
        if (preserved + schedule.Count > (frequency == Monthly ? MaxMonthly : 3660))
            throw new InvalidOperationException(frequency == Monthly ? "Use a monthly EMI that produces no more than 600 instalments."
                : "Use a daily EMI that produces no more than 3,660 instalments.");
        return new EmiRevision(start, preserved, schedule);
    }

    public void ChangeDailyEmi(long account, long emi, DateOnly effective, DateOnly today)
    {
        var user = RequireUser();
        Db.Transaction(() =>
        {
            var revision = PreviewEmiChange(account, emi, effective, today);
            var reference = (string)Db.Scalar("SELECT reference FROM accounts WHERE id=?", account)!;
            Db.Run("DELETE FROM installments WHERE account_id=? AND due_date>=?", account, Iso(revision.Starts));
            foreach (var line in revision.Schedule)
                Db.Run("INSERT INTO installments(account_id,due_date,amount) VALUES(?,?,?)", account, Iso(line.Due), line.Amount);
            Db.Run("UPDATE accounts SET daily_emi=?,daily_emi_effective=?,installment_count=? WHERE id=?",
                emi, Iso(revision.Starts), revision.PreservedCount + revision.Schedule.Count, account);
            Log(Db, user.Name, "Daily EMI changed", $"{reference} · {Currency.Format(emi)} · {Iso(revision.Starts)}");
        });
    }

    private const string AsOf = """
        WITH remaining AS (
            SELECT i.id,i.account_id,i.due_date,i.amount - COALESCE(SUM(
                CASE WHEN p.paid_on<=?1 AND (r.reversed_on IS NULL OR r.reversed_on>?1) THEN a.amount ELSE 0 END),0) AS balance
            FROM installments i JOIN accounts ac ON ac.id=i.account_id
            LEFT JOIN allocations a ON a.installment_id=i.id LEFT JOIN payments p ON p.id=a.payment_id
            LEFT JOIN reversals r ON r.payment_id=p.id
            WHERE ac.disbursed_on IS NULL OR ac.disbursed_on<=?1 GROUP BY i.id
        )
        """;

    public List<CollectionAccount> CollectionAccounts(DateOnly date) => CollectionAccounts(date, date);

    public List<CollectionAccount> CollectionAccounts(DateOnly from, DateOnly date) => Read(AsOf + """
        , daily AS (
            SELECT p.account_id,SUM(p.amount) AS amount FROM payments p
            LEFT JOIN reversals rev ON rev.payment_id=p.id
            WHERE p.paid_on BETWEEN ?3 AND ?1 AND (rev.reversed_on IS NULL OR rev.reversed_on>?1) GROUP BY p.account_id
        ), later AS (
            SELECT r.account_id,GROUP_CONCAT(DISTINCT p.paid_on) AS dates
            FROM remaining r JOIN allocations al ON al.installment_id=r.id JOIN payments p ON p.id=al.payment_id
            LEFT JOIN reversals rev ON rev.payment_id=p.id
            WHERE r.due_date BETWEEN ?3 AND ?1 AND r.balance>0 AND p.paid_on>?1 AND p.paid_on<=?2
                AND (rev.reversed_on IS NULL OR rev.reversed_on>?2) GROUP BY r.account_id
        )
        SELECT a.id,a.reference,c.name,c.phone,
            SUM(CASE WHEN r.due_date BETWEEN ?3 AND ?1 THEN r.balance ELSE 0 END),
            SUM(CASE WHEN r.due_date<?3 THEN r.balance ELSE 0 END),SUM(r.balance),COALESCE(d.amount,0),l.dates
        FROM accounts a JOIN customers c ON c.id=a.customer_id JOIN remaining r ON r.account_id=a.id
        LEFT JOIN daily d ON d.account_id=a.id LEFT JOIN later l ON l.account_id=a.id
        GROUP BY a.id ORDER BY 6 DESC,5 DESC,c.name,a.reference
        """, Iso(date), Iso(BusinessDate), Iso(from)).Select(row => new CollectionAccount((long)row[0]!, (string)row[1]!,
            (string)row[2]!, (string)row[3]!, (long)row[4]!, (long)row[5]!, (long)row[6]!, (long)row[7]!, (string?)row[8])).ToList();

    public CollectionDashboard Dashboard(DateOnly date)
    {
        var accounts = CollectionAccounts(date);
        var overdue = Read(AsOf + """
            SELECT c.id,c.name,c.phone,SUM(r.balance),MIN(r.due_date)
            FROM remaining r JOIN accounts a ON a.id=r.account_id JOIN customers c ON c.id=a.customer_id
            WHERE r.due_date<?1 AND r.balance>0 GROUP BY c.id ORDER BY MIN(r.due_date),c.name
            """, Iso(date)).Select(row =>
            {
                var oldest = DateOnly.ParseExact((string)row[4]!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                return new OverdueCustomer((long)row[0]!, (string)row[1]!, (string)row[2]!, (long)row[3]!,
                    oldest, date.DayNumber - oldest.DayNumber);
            }).ToList();
        return new CollectionDashboard(accounts.Sum(a => a.Collected), accounts.Sum(a => a.Today),
            overdue.Sum(c => c.Amount), accounts.Sum(a => a.Outstanding), overdue);
    }

    public List<object?[]> OverdueDetails(long customer, DateOnly date) => Read(AsOf + """
        SELECT a.reference,r.due_date,r.balance FROM remaining r JOIN accounts a ON a.id=r.account_id
        WHERE a.customer_id=?2 AND r.due_date<?1 AND r.balance>0 ORDER BY r.due_date,a.reference
        """, Iso(date), customer);

    public ReportSection[] CustomerReport(DateOnly from, DateOnly through, string status)
    {
        RequireAdmin();
        if (from > through) throw new InvalidOperationException("The start date must be on or before the end date.");
        var arguments = new object?[] { Iso(through), status, Iso(from) };
        var accounts = Read(ReportAccounts + """
            SELECT c.id,c.name,a.reference,a.disbursed_on,a.first_due,a.total,a.total-s.balance,s.overdue,s.balance,
                CASE WHEN s.balance=0 THEN 'Closed' ELSE 'Open' END
            FROM selected s JOIN accounts a ON a.id=s.account_id JOIN customers c ON c.id=a.customer_id
            ORDER BY c.name,c.id,a.reference
            """, arguments[..2]);
        var customers = accounts.GroupBy(row => ((long)row[0]!, (string)row[1]!)).Select(group => new object?[]
        {
            group.Key.Item1, group.Key.Item2, group.Sum(row => (long)row[5]!), group.Sum(row => (long)row[6]!),
            group.Sum(row => (long)row[7]!), group.Sum(row => (long)row[8]!)
        }).ToList();
        if (status == "All")
        {
            customers.AddRange(Read("""
                SELECT c.id,c.name,0,0,0,0 FROM customers c WHERE NOT EXISTS (
                    SELECT 1 FROM accounts a WHERE a.customer_id=c.id AND (a.disbursed_on IS NULL OR a.disbursed_on<=?))
                """, Iso(through)));
            customers = customers.OrderBy(row => (string)row[1]!, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        customers.Add(new object?[] { null, "Grand totals", customers.Sum(row => (long)row[2]!),
            customers.Sum(row => (long)row[3]!), customers.Sum(row => (long)row[4]!), customers.Sum(row => (long)row[5]!) });
        var payments = Read(ReportAccounts + """
            SELECT c.name,a.reference,p.paid_on,p.amount,p.method,p.payment_reference,u.username,
                CASE WHEN rev.reversed_on<=?1 THEN 'Reversed' ELSE 'Posted' END, p.id
            FROM selected s JOIN accounts a ON a.id=s.account_id JOIN customers c ON c.id=a.customer_id
            JOIN payments p ON p.account_id=a.id JOIN users u ON u.id=p.user_id
            LEFT JOIN reversals rev ON rev.payment_id=p.id
            WHERE p.paid_on BETWEEN ?3 AND ?1 ORDER BY p.paid_on DESC,p.id DESC
            """, arguments);
        return
        [
            new("Customers", ["ID","Customer","Amount given","Received","Overdue amount","Outstanding"], customers, [2,3,4,5]),
            new("Finance accounts", ["ID","Customer","Account","Disbursement date","First due","Amount given","Received",
                "Overdue amount","Outstanding","Status"], accounts, [5,6,7,8]),
            new("Payment history", ["Customer","Account","Date","Amount","Method","Payment reference","Collector","Status","Receipt ID"], payments, [3])
        ];
    }

    private const string ReportAccounts = AsOf + """
        , balances AS (
            SELECT account_id,SUM(balance) AS balance,
                SUM(CASE WHEN due_date<?1 THEN balance ELSE 0 END) AS overdue FROM remaining GROUP BY account_id
        ), selected AS (
            SELECT * FROM balances WHERE ?2='All' OR (?2='Open' AND balance>0) OR (?2='Closed' AND balance=0)
                OR (?2='Overdue' AND overdue>0)
        )
        """;
}
