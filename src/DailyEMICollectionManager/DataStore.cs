using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DailyEMICollectionManager;

internal sealed record Credentials(string Name, string Password);
internal sealed record ViewPreferences(string Language, bool DarkMode, string DateFormat = "dd/MM/yyyy", bool Use24Hour = false)
{
    public static ViewPreferences Default { get; } = new("en", false);
}
internal sealed record FirstCustomer(string Name, string Mobile, string Address = "", string Notes = "");
internal sealed record CollectionAccount(long Id, string Reference, string Customer, string Mobile,
    long Today, long Overdue, long Outstanding, long Collected = 0, string? LaterPaid = null)
{
    public long AmountDue => Today + Overdue;
    public bool CanPay => Outstanding > 0;

    public bool Matches(string search)
    {
        if (Customer.Contains(search, StringComparison.CurrentCultureIgnoreCase)
            || Reference.Contains(search, StringComparison.OrdinalIgnoreCase)) return true;
        var digits = new string(search.Where(char.IsDigit).Select(Digit).ToArray());
        return digits.Length > 0 && search.All(character => char.IsDigit(character) || " +-().".Contains(character))
            && new string(Mobile.Where(char.IsDigit).Select(Digit).ToArray()).Contains(digits, StringComparison.Ordinal);
    }

    private static char Digit(char character) => (char)('0' + char.GetNumericValue(character));
}

internal sealed record User(long Id, string Name, string Role)
{
    public bool IsAdmin => Role == "Administrator";
}

internal sealed partial class DataStore : IDisposable
{
    private const string DatabaseName = "collection.sqlite";
    private const int Iterations = 600_000;
    private static readonly string[] Companions = ["-wal", "-shm", "-journal"];
    private readonly FileStream lease;
    private readonly string root;
    private string Pointer => Path.Combine(root, "active-database");
    private string Backups => Path.Combine(root, "Backups");
    private Sqlite? connection;
    private Sqlite Db => connection ?? throw new InvalidOperationException("Open the database first.");
    public User? CurrentUser { get; private set; }

    public DataStore(string root)
    {
        this.root = root;
        Directory.CreateDirectory(root);
        lease = new FileStream(Path.Combine(root, "application.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
    }

    private string ActivePath()
    {
        if (!Exists(Pointer)) return Path.Combine(root, DatabaseName);
        var generation = File.ReadAllText(Pointer).Trim();
        if (!Guid.TryParseExact(generation, "N", out _))
            throw new IOException("The database location record is damaged.");
        return Path.Combine(root, "Databases", generation, DatabaseName);
    }

    private static bool Exists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    public bool Open()
    {
        connection?.Dispose();
        connection = null;
        CurrentUser = null;
        var path = ActivePath();
        if (!Exists(path))
        {
            if (Exists(Pointer) || Companions.Any(suffix => Exists(path + suffix)))
                throw new IOException("The active database is missing. Its location record or SQLite companion files still exist.");
            return false;
        }
        // A write-capable SQLite connection can delete an invalid companion when it closes.
        // Verify without write access before opening the business database for normal use.
        try
        {
            using var inspection = new Sqlite(path, readOnly: true);
            Verify(inspection);
        }
        catch (SqliteException error) when (error.Result is 264 or 520 or 776 or 1288)
        {
            // SQLite needs write access to recover an interrupted transaction or initialize a WAL index.
            PreserveInterruptedFiles(path);
        }
        var candidate = new Sqlite(path);
        try
        {
            Migrate(candidate);
            connection = candidate;
            return true;
        }
        catch
        {
            candidate.Dispose();
            throw;
        }
    }

    public void Initialize(Credentials admin, string? businessName = null, FirstCustomer? firstCustomer = null,
        string language = "en")
    {
        var name = businessName is null ? null : Required(businessName, "Business name");
        var customerName = firstCustomer is null ? null : Required(firstCustomer.Name, "Customer name");
        if (firstCustomer is not null)
        {
            Required(firstCustomer.Mobile, "Mobile number");
            Required(firstCustomer.Address, "Address");
        }
        Required(admin.Name, "Username");
        ValidatePassword(admin.Password);
        var path = ActivePath();
        if (connection is not null || Exists(path) || Exists(Pointer) ||
            Companions.Any(suffix => Exists(path + suffix)))
            throw new InvalidOperationException("Existing business data was detected.");
        var generation = NewGeneration();
        using (var db = new Sqlite(GenerationPath(generation), create: true))
        {
            db.Transaction(() =>
            {
                db.Script($"PRAGMA application_id={Schema.ApplicationId};");
                ApplyMigrations(db, 0);
                AddUser(db, admin, "Administrator");
                Log(db, admin.Name.Trim(), "Initialized", "Created the business database.");
                if (name is not null)
                    db.Run("UPDATE settings SET value=? WHERE key='Business name'", name);
                if (customerName is not null)
                {
                    db.Run("INSERT INTO customers(name,phone,address,notes) VALUES(?,?,?,?)", customerName,
                        firstCustomer!.Mobile.Trim(), firstCustomer.Address.Trim(), firstCustomer.Notes.Trim());
                    Log(db, admin.Name.Trim(), "Customer added", customerName);
                }
                SetSetting(db, "Language", language);
                SetSetting(db, "DefaultLanguage", language);
            });
            Verify(db);
        }
        Activate(generation);
        Open();
    }

    private void PreserveInterruptedFiles(string path)
    {
        var folder = Path.Combine(Backups, $"interrupted-{Timestamp()}");
        Directory.CreateDirectory(folder);
        foreach (var name in Companions.Prepend(""))
        {
            var file = path + name;
            if (Exists(file)) File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        }
    }

    private void Migrate(Sqlite db)
    {
        int version = Verify(db);
        if (version == Schema.Version) return;
        Directory.CreateDirectory(Backups);
        Snapshot(db, Path.Combine(Backups, $"pre-upgrade-v{version}-{Timestamp()}.sqlite"));
        db.Transaction(() =>
        {
            ApplyMigrations(db, version);
            Log(db, "System", "Schema upgraded", $"Version {version} to {Schema.Version}");
            Verify(db);
        });
    }

    private static void ApplyMigrations(Sqlite db, int version)
    {
        for (int index = version; index < Schema.Version; index++)
        {
            db.Script(Schema.Migrations[index]);
            db.Script($"PRAGMA user_version={index + 1};");
        }
    }

    private static int Verify(Sqlite db)
    {
        if (!Equals(db.Scalar("PRAGMA application_id"), (long)Schema.ApplicationId))
            throw new IOException("The file is not a Daily EMI Collection Manager database.");
        var version = (long)db.Scalar("PRAGMA user_version")!;
        if (version < 1 || version > Schema.Version)
            throw new IOException($"Database schema version {version} is unsupported by this application version.");
        if (!Equals(db.Scalar("PRAGMA integrity_check"), "ok") || db.Query("PRAGMA foreign_key_check").Count != 0)
            throw new IOException("SQLite found database integrity errors.");
        foreach (var table in new[] { "users", "customers", "accounts", "installments", "payments", "allocations",
                     "reversals", "receipts", "audit", "custom_fields", "picklist_options", "customer_values", "settings" })
            db.Scalar($"SELECT count(*) FROM {table}");
        if (version >= 3)
            foreach (var table in new[] { "field_definitions", "field_options", "field_values" })
                db.Scalar($"SELECT count(*) FROM {table}");
        if (version >= 4)
            db.Scalar("SELECT currency_code FROM receipts LIMIT 1");
        if (version >= 5)
            db.Scalar("SELECT count(*) FROM module_field_values");
        string admins = "SELECT count(*) FROM users WHERE role='Administrator'" + (version >= 3 ? " AND active=1" : "");
        if (Equals(db.Scalar(admins), 0L))
            throw new IOException("The database does not contain an administrator account.");
        return (int)version;
    }

    public void Backup(string destination)
    {
        RequireAdmin();
        Snapshot(Db, destination);
    }

    /// <summary>
    /// A verified copy of the business database for the online backup service. It uses its own read-only connection and
    /// SQLite's online backup API, so it is safe from any thread while payments are being saved.
    /// </summary>
    internal void SnapshotTo(string destination)
    {
        var path = ActivePath();
        if (!Exists(path)) throw new IOException("The active database is missing. Its location record or SQLite companion files still exist.");
        using var source = new Sqlite(path, readOnly: true);
        Snapshot(source, destination);
    }

    internal string? BackupRevision()
    {
        var path = ActivePath();
        if (!File.Exists(path)) return null;
        using var db = new Sqlite(path, readOnly: true);
        return BackupRevision(db);
    }

    internal static string BackupRevision(Sqlite db) => (string?)db.Scalar("""
        SELECT CAST(id AS TEXT) || ':' || occurred_at FROM audit ORDER BY id DESC LIMIT 1
        """) ?? "";

    /// <summary>A permanent random id for this business. It travels inside backups, so a restored business keeps its identity.</summary>
    public string EnsureBusinessId()
    {
        if (Setting("BusinessId") is { Length: > 0 } existing) return existing;
        var id = Guid.NewGuid().ToString("N");
        Db.Run("INSERT OR IGNORE INTO settings(key,value) VALUES('BusinessId',?)", id);
        return Setting("BusinessId") ?? id;
    }

    public void ConfirmPassword(string password)
    {
        var user = RequireUser();
        if (Authenticate(Db, new Credentials(user.Name, password)) is null)
            throw new InvalidOperationException("The current password is incorrect.");
    }

    /// <summary>Adds a line to the audit history for an event such as a backup, restore or Google connection.</summary>
    public void RecordActivity(string action, string detail) => Write(action, detail, () => { });

    private static void Snapshot(Sqlite source, string destination)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var copy = new Sqlite(temporary, create: true))
            {
                source.CopyTo(copy);
                copy.Script("PRAGMA journal_mode=DELETE;");
                Verify(copy);
            }
            using (var copy = new Sqlite(temporary, readOnly: true)) Verify(copy);
            File.Move(temporary, destination);
        }
        finally { File.Delete(temporary); }
    }

    public void Restore(string backup, Credentials? recoveryAdmin)
    {
        if (connection is not null) RequireAdmin();
        string generation;
        string? actor = CurrentUser?.Name;
        using (var source = new Sqlite(backup, readOnly: true))
        {
            Verify(source);
            // The backup is valid. Before anything is replaced, keep a verified copy of the records being replaced.
            // The old database generation is never deleted either.
            if (connection is not null)
            {
                Directory.CreateDirectory(Backups);
                Snapshot(Db, Path.Combine(Backups, $"pre-restore-{Timestamp()}.sqlite"));
            }
            if (actor is null)
            {
                if (recoveryAdmin is null || Authenticate(source, recoveryAdmin, (long)source.Scalar("PRAGMA user_version")! >= 3)
                    is not { IsAdmin: true } administrator)
                    throw new InvalidOperationException("Enter an administrator username and password from the selected backup.");
                actor = administrator.Name;
            }
            generation = NewGeneration();
            Snapshot(source, GenerationPath(generation));
        }
        using (var restored = new Sqlite(GenerationPath(generation)))
        {
            Migrate(restored);
            restored.Transaction(() => Log(restored, actor, "Backup restored", Path.GetFileName(backup)));
            Verify(restored);
        }
        Activate(generation);
        Open();
    }

    private string NewGeneration()
    {
        var name = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.GetDirectoryName(GenerationPath(name))!);
        return name;
    }

    private string GenerationPath(string name) => Path.Combine(root, "Databases", name, DatabaseName);

    private void Activate(string name)
    {
        var pending = Pointer + "." + name + ".tmp";
        using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(Encoding.ASCII.GetBytes(name));
            file.Flush(true);
        }
        File.Move(pending, Pointer, overwrite: true);
    }

    public User? Login(Credentials credentials) => CurrentUser = Authenticate(Db, credentials);
    public void Logout() => CurrentUser = null;

    private static User? Authenticate(Sqlite db, Credentials credentials, bool hasActiveColumn = true)
    {
        var row = db.Query("SELECT id,username,role,salt,hash,iterations FROM users WHERE username=?" +
            (hasActiveColumn ? " AND active=1" : ""),
            credentials.Name.Trim()).SingleOrDefault();
        if (row is null) return null;
        var expected = Convert.FromBase64String((string)row[4]!);
        var actual = Hash(credentials.Password, Convert.FromBase64String((string)row[3]!), (int)(long)row[5]!);
        return CryptographicOperations.FixedTimeEquals(expected, actual)
            ? new User((long)row[0]!, (string)row[1]!, (string)row[2]!) : null;
    }

    public void ChangePassword(string current, string replacement)
    {
        var user = RequireUser();
        if (Authenticate(Db, new Credentials(user.Name, current)) is null)
            throw new InvalidOperationException("The current password is incorrect.");
        var (salt, hash) = PasswordData(replacement);
        Write("Password changed", user.Name, () =>
            Db.Run("UPDATE users SET salt=?,hash=?,iterations=? WHERE id=?", salt, hash, Iterations, user.Id));
    }

    public void CreateUser(Credentials credentials, string role)
    {
        RequireAdmin();
        Write("User created", credentials.Name.Trim(), () => AddUser(Db, credentials, role));
    }

    public void ManageUser(long id, string role, bool active, string newPassword)
    {
        RequireAdmin();
        var admin = RequireUser();
        if (id == admin.Id && (!active || role != "Administrator"))
            throw new InvalidOperationException("Keep your own administrator account active.");
        var username = (string)Read("SELECT username FROM users WHERE id=?", id).Single()[0]!;
        Write("User updated", username, () =>
        {
            Db.Run("UPDATE users SET role=?,active=? WHERE id=?", role, active ? 1 : 0, id);
            if (newPassword.Length == 0) return;
            var (salt, hash) = PasswordData(newPassword);
            Db.Run("UPDATE users SET salt=?,hash=?,iterations=? WHERE id=?", salt, hash, Iterations, id);
        });
    }

    private static void AddUser(Sqlite db, Credentials credentials, string role)
    {
        var name = Required(credentials.Name, "Username");
        var (salt, hash) = PasswordData(credentials.Password);
        db.Run("INSERT INTO users(username,salt,hash,iterations,role) VALUES(?,?,?,?,?)",
            name, salt, hash, Iterations, role);
    }

    private static (string Salt, string Hash) PasswordData(string password)
    {
        ValidatePassword(password);
        var salt = RandomNumberGenerator.GetBytes(32);
        return (Convert.ToBase64String(salt), Convert.ToBase64String(Hash(password, salt, Iterations)));
    }

    internal static void ValidatePassword(string password)
    {
        if (password.Length < 10 || password.Length > 256)
            throw new InvalidOperationException("Use a password between 10 and 256 characters.");
    }

    private static byte[] Hash(string password, byte[] salt, int iterations)
    {
        if (iterations is < 100_000 or > 2_000_000)
            throw new IOException("The stored password hash has an invalid work factor.");
        return Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);
    }

    public List<object?[]> Read(string sql, params object?[] args)
    {
        RequireUser();
        return Db.Query(sql, args);
    }

    private void Write(string action, string detail, Action update) => Write(action, () =>
    {
        update();
        return detail;
    });

    private void Write(string action, Func<string> update)
    {
        var user = RequireUser();
        Db.Transaction(() => Log(Db, user.Name, action, update()));
    }

    internal static void Log(Sqlite db, string actor, string action, string detail) =>
        db.Run("INSERT INTO audit(occurred_at,actor,action,detail) VALUES(?,?,?,?)",
            DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture), actor, action, detail);

    public User RequireUser() => CurrentUser ?? throw new InvalidOperationException("Sign in first.");
    public void RequireAdmin()
    {
        if (!RequireUser().IsAdmin) throw new InvalidOperationException("This action requires an administrator.");
    }

    internal static string Required(string value, string label) => string.IsNullOrWhiteSpace(value)
        ? throw new InvalidOperationException($"{label} is required.") : value.Trim();

    private static string Timestamp() => DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff", CultureInfo.InvariantCulture);

    public void Dispose()
    {
        connection?.Dispose();
        lease.Dispose();
    }

    private const string Remaining = """
        WITH remaining AS (
            SELECT i.id,i.account_id,i.due_date,i.amount - COALESCE(SUM(
                CASE WHEN r.payment_id IS NULL THEN a.amount ELSE 0 END),0) AS balance
            FROM installments i LEFT JOIN allocations a ON a.installment_id=i.id
            LEFT JOIN reversals r ON r.payment_id=a.payment_id GROUP BY i.id
        )
        """;

    public List<object?[]> Dues(DateOnly date, bool overdueOnly) => Read(AsOf + """
        SELECT a.reference,c.name,r.due_date,r.balance FROM remaining r
        JOIN accounts a ON a.id=r.account_id JOIN customers c ON c.id=a.customer_id
        WHERE r.balance>0 AND (r.due_date < ?1 OR (r.due_date=?1 AND ?2=0))
        ORDER BY r.due_date,a.reference
        """, Iso(date), overdueOnly ? 1 : 0);

    public long Outstanding(long account) => (long)(Read(Remaining + """
        SELECT COALESCE(SUM(balance),0) FROM remaining WHERE account_id=?
        """, account).Single()[0] ?? 0L);

    public List<object?[]> AccountBalances() => Read(Remaining + """
        SELECT a.reference,c.name,a.first_due,a.installment_count,a.total,SUM(r.balance)
        FROM accounts a JOIN customers c ON c.id=a.customer_id JOIN remaining r ON r.account_id=a.id
        GROUP BY a.id ORDER BY a.reference
        """);

    public List<object?[]> CollectionReport()
    {
        RequireAdmin();
        return Read("""
        WITH activity(day,received,reversed) AS (
            SELECT paid_on,amount,0 FROM payments
            UNION ALL SELECT r.reversed_on,0,p.amount FROM reversals r JOIN payments p ON p.id=r.payment_id)
        SELECT day,SUM(received),SUM(reversed),SUM(received)-SUM(reversed)
        FROM activity GROUP BY day ORDER BY day DESC
        """);
    }

    public List<object?[]> Schedule(long account) => Read(Remaining + """
        SELECT i.due_date,i.amount,i.amount-r.balance,r.balance FROM installments i
        JOIN remaining r ON r.id=i.id WHERE i.account_id=? ORDER BY i.due_date
        """, account);

    public long PostPayment(long account, long amount, string method, DateOnly date, string reference = "", Guid? submission = null,
        IReadOnlyDictionary<long, FieldValue>? fields = null)
    {
        var user = RequireUser();
        method = Required(method, "Payment method");
        if (amount <= 0) throw new InvalidOperationException("Enter a payment greater than zero.");
        long payment = 0;
        string? token = submission?.ToString("N");
        Db.Transaction(() =>
        {
            var existing = token is null ? null : Db.Query("""
                SELECT id,account_id,amount,method,paid_on,user_id,payment_reference FROM payments WHERE submission_id=?
                """, token).SingleOrDefault();
            if (existing is not null)
            {
                if (!existing.Skip(1).SequenceEqual(new object[] { account, amount, method, Iso(date), user.Id, reference.Trim() }))
                    throw new InvalidOperationException("This payment was already saved. Open a new payment to record another.");
                payment = (long)existing[0]!;
                return;
            }
            var rows = Db.Query(Remaining + """
                SELECT id,balance FROM remaining WHERE account_id=? AND balance>0 ORDER BY due_date,id
                """, account);
            if (amount > rows.Sum(row => (long)row[1]!))
                throw new InvalidOperationException("Enter an amount no greater than the outstanding balance.");
            Db.Run("INSERT INTO payments(account_id,paid_on,amount,method,user_id,payment_reference,submission_id) VALUES(?,?,?,?,?,?,?)",
                account, Iso(date), amount, method, user.Id, reference.Trim(), token);
            payment = Db.LastId;
            SaveFields("Payment history", RecordKey(payment), fields ?? new Dictionary<long, FieldValue>(), creating: true);
            long unapplied = amount;
            foreach (var row in rows)
            {
                long applied = Math.Min(unapplied, (long)row[1]!);
                Db.Run("INSERT INTO allocations(payment_id,installment_id,amount) VALUES(?,?,?)", payment, row[0], applied);
                unapplied -= applied;
                if (unapplied == 0) break;
            }
            var info = Db.Query("""
                SELECT a.reference,c.name,(SELECT value FROM settings WHERE key='Business name') FROM accounts a
                JOIN customers c ON c.id=a.customer_id WHERE a.id=?
                """, account).Single();
            string language = Language;
            var currency = Currency;
            string Label(string key) => UiText.For(language, key);
            string receipt = string.Join('\n', (string)info[2]!,
                string.Format(CultureInfo.InvariantCulture, Label("Payment receipt #{0:D6}"), payment),
                $"{Label("Date")}: {Iso(date)}", $"{Label("Customer")}: {info[1]}", $"{Label("Account")}: {info[0]}",
                $"{Label("Amount")}: {currency.Format(amount)} ({currency.Code})", $"{Label("Method")}: {Label(method)}", $"{Label("Received by")}: {user.Name}");
            if (!string.IsNullOrWhiteSpace(reference)) receipt += $"\n{Label("Payment reference")}: {reference.Trim()}";
            Db.Run("INSERT INTO receipts(payment_id,content,currency_code) VALUES(?,?,?)", payment, receipt, currency.Code);
            Log(Db, user.Name, "Payment recorded", $"{currency.Format(amount)} ({currency.Code}) on account #{account}");
        });
        return payment;
    }

    public void Reverse(long payment, string reason, DateOnly date)
    {
        RequireAdmin();
        var user = RequireUser();
        reason = Required(reason, "Reversal reason");
        Write("Payment reversed", $"Receipt #{payment:D6}. {reason}", () =>
        {
            if (Db.Scalar("SELECT 1 FROM reversals WHERE payment_id=?", payment) is not null)
                throw new InvalidOperationException("This payment is already reversed.");
            Db.Run("INSERT INTO reversals(payment_id,reason,reversed_on,user_id) VALUES(?,?,?,?)",
                payment, reason, Iso(date), user.Id);
        });
    }

    public BusinessCurrency Currency => BusinessCurrency.Find(Setting("BusinessCurrency")) ?? BusinessCurrency.Default;

    public void SetBusinessSettings(string name, string currencyCode)
    {
        RequireAdmin();
        name = Required(name, "Business name");
        var currency = BusinessCurrency.Find(currencyCode) ?? throw new InvalidOperationException("Choose a supported currency.");
        var previousCurrency = Currency;
        Write("Settings changed", name, () =>
        {
            SetSetting(Db, "Business name", name);
            if (previousCurrency != currency)
            {
                SetSetting(Db, "BusinessCurrency", currency.Code);
                Log(Db, RequireUser().Name, "Business currency changed", $"{previousCurrency.Code} → {currency.Code}");
            }
        });
    }

    public void SetBusinessName(string name) => SetBusinessSettings(name, Currency.Code);

    public ViewPreferences SignInPreferences => ReadPreferences("", "en");

    public ViewPreferences ProfilePreferences => ReadPreferences($"User:{RequireUser().Id}:", Setting("DefaultLanguage") ?? Setting("Language"));

    public string Language => CurrentUser is null ? SignInPreferences.Language : ProfilePreferences.Language;

    public void SavePreferences(ViewPreferences preferences)
    {
        var prefix = $"User:{RequireUser().Id}:";
        var language = preferences.Language == "gu" ? "gu" : "en";
        var appearance = preferences.DarkMode ? "dark" : "light";
        var dateFormat = preferences.DateFormat is "MM/dd/yyyy" or "yyyy-MM-dd" ? preferences.DateFormat : "dd/MM/yyyy";
        var timeFormat = preferences.Use24Hour ? "24" : "12";
        if (ProfilePreferences == new ViewPreferences(language, preferences.DarkMode, dateFormat, preferences.Use24Hour) &&
            Setting(prefix + "Language") is not null && Setting("Language") == language && Setting("Appearance") == appearance &&
            SignInPreferences.DateFormat == dateFormat && SignInPreferences.Use24Hour == preferences.Use24Hour)
            return;
        Db.Transaction(() =>
        {
            if (Setting("DefaultLanguage") is null)
                SetSetting(Db, "DefaultLanguage", SignInPreferences.Language);
            SetSetting(Db, prefix + "Language", language);
            SetSetting(Db, prefix + "Appearance", appearance);
            SetSetting(Db, prefix + "DateFormat", dateFormat);
            SetSetting(Db, prefix + "TimeFormat", timeFormat);
            SetSetting(Db, "Language", language);
            SetSetting(Db, "Appearance", appearance);
            SetSetting(Db, "DateFormat", dateFormat);
            SetSetting(Db, "TimeFormat", timeFormat);
        });
    }

    private ViewPreferences ReadPreferences(string prefix, string? fallbackLanguage) =>
        new((Setting(prefix + "Language") ?? fallbackLanguage) == "gu" ? "gu" : "en",
            Setting(prefix + "Appearance") == "dark",
            Setting(prefix + "DateFormat") is string format && format is ("MM/dd/yyyy" or "yyyy-MM-dd") ? format : "dd/MM/yyyy",
            Setting(prefix + "TimeFormat") == "24");

    private string? Setting(string key) => (string?)Db.Scalar("SELECT value FROM settings WHERE key=?", key);

    private static void SetSetting(Sqlite db, string key, string value) =>
        db.Run("INSERT OR REPLACE INTO settings(key,value) VALUES(?,?)", key, value);

    public static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
