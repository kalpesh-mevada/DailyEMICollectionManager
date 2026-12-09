using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DailyEMICollectionManager;

internal enum BackupKind { Scheduled, Manual, Automatic }

internal sealed class BackupBusyException() : InvalidOperationException("Another backup or restore is already running. Try again in a minute.");
internal sealed class RecoveryKeyRequiredException() : InvalidOperationException("Enter the recovery key for this backup.");

internal sealed record BackupOutcome(bool Ok, string Code, string Message = "");
internal sealed record BackupNotice(string Code, string Detail, bool Success);
internal sealed record DriveSession(GoogleToken Token, IBackupCloud Cloud);
internal sealed record ConnectResult(string Email, string? NewRecoveryKey);

internal sealed record BackupStatus(bool Configured, bool Connected, string Email, bool ReconnectNeeded, bool HasKey, bool Enabled, string Time,
    int Retention, DateTimeOffset? LastSuccess, long LastSuccessSize, DateTimeOffset? Next, string LastResult, string LastError, int Pending,
    bool Running, bool Stale);

/// <summary>
/// Encrypted online backups of the business database to the administrator's Google Drive.
/// It never touches EMI calculations or payment allocation: it only takes a verified copy of the database through
/// SQLite's online backup API on a separate read-only connection, encrypts it, and uploads it.
/// </summary>
internal sealed class BackupService : IDisposable
{
    public const string RootFolder = "Daily EMI Collection Manager Backups";
    public const string Extension = ".demibak";
    internal static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("India Standard Time");

    private readonly string outbox, work;
    private readonly CloudStore store;
    private readonly CloudSecrets secrets;
    private readonly Action<string> snapshot;
    private readonly GoogleAuth? auth;
    private readonly Func<GoogleToken, IBackupCloud> cloudFactory;
    private readonly Func<DateTimeOffset> clock;
    private readonly Func<bool> online;
    private readonly Func<string?>? revision;
    private readonly SemaphoreSlim operation = new(1, 1);
    private DateTimeOffset nextRetry = DateTimeOffset.MinValue, nextScheduledTry = DateTimeOffset.MinValue;
    private DateTimeOffset nextAutoTry = DateTimeOffset.MinValue, revisionObservedAt;
    private string? observedRevision;
    private int retryImmediately, ticking;

    public event Action<BackupNotice>? Notice;
    public event Action? Changed;

    public BackupService(string folder, Action<string> snapshot, HttpClient http, GoogleEndpoints endpoints, GoogleClientConfig? client,
        Func<DateTimeOffset>? clock = null, Func<bool>? online = null, Func<string?>? revision = null)
    {
        Directory.CreateDirectory(folder);
        outbox = Path.Combine(folder, "Outbox");
        work = Path.Combine(folder, "Work");
        Directory.CreateDirectory(outbox);
        Directory.CreateDirectory(work);
        store = new CloudStore(folder);
        secrets = new CloudSecrets(folder);
        this.snapshot = snapshot;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.online = online ?? (() => System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable());
        this.revision = revision;
        if (client is not null) auth = new GoogleAuth(http, endpoints, client, this.clock);
        cloudFactory = token => new DriveClient(http, endpoints, (force, cancellation) => auth!.AccessTokenAsync(token, force, cancellation));
        store.ResetInterrupted();
        foreach (var leftover in Directory.GetDirectories(work)) TryDelete(leftover);
        foreach (var leftover in Directory.GetFiles(work)) TryDelete(leftover);
    }

    internal CloudStore Store => store;
    public bool Configured => auth is not null;
    public bool Connected => secrets.LoadToken() is not null;

    // ---- Status ----------------------------------------------------------------------------------------------

    public bool Enabled => store.Get("enabled") != "0";
    public bool AutoSyncEnabled => store.Get("auto_sync") == "1";
    public bool NetworkAvailable => online();
    public string ScheduleTime => TimeOnly.TryParseExact(store.Get("time"), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t.ToString("HH:mm", CultureInfo.InvariantCulture) : "22:00";
    public int Retention => int.TryParse(store.Get("retention"), out var days) && days is >= 1 and <= 365 ? days : 30;

    public BackupStatus Status()
    {
        var now = clock();
        var token = secrets.LoadToken();
        var last = store.LastUploaded();
        var latest = store.Latest();
        bool connected = token is not null;
        var connectedAt = DateTimeOffset.TryParse(store.Get("connected_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var c) ? c : (DateTimeOffset?)null;
        bool stale = connected && (last?.UploadedAt is { } at ? now - at > TimeSpan.FromHours(24) : connectedAt is { } since && now - since > TimeSpan.FromHours(24));
        string result = latest is null ? "None" : latest.UploadStatus;
        return new BackupStatus(Configured, connected, token?.Email ?? "", connected && store.Get("reconnect") == "1", secrets.LoadKey() is not null,
            Enabled, ScheduleTime, Retention, last?.UploadedAt, last?.Size ?? 0, connected && Enabled ? NextScheduled(now) : null,
            result, latest is { UploadStatus: "Pending" or "Failed" } ? latest.Error : "", store.Pending().Count, operation.CurrentCount == 0, stale);
    }

    public IReadOnlyList<BackupRow> History(int limit = 500) => store.Backups(limit);
    public IReadOnlyList<ActivityRow> Activity(int limit = 500) => store.Activity(limit);

    public void Configure(bool enabled, string time, int retention, bool? autoSync = null)
    {
        if (!TimeOnly.TryParseExact(time.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            throw new InvalidOperationException("Enter the time as HH:MM, for example 22:00.");
        if (retention is < 1 or > 365) throw new InvalidOperationException("Keep between 1 and 365 daily backups.");
        store.Set("enabled", enabled ? "1" : "0");
        store.Set("time", parsed.ToString("HH:mm", CultureInfo.InvariantCulture));
        store.Set("retention", retention.ToString(CultureInfo.InvariantCulture));
        if (autoSync is bool enabledOnChange) store.Set("auto_sync", enabledOnChange ? "1" : "0");
        store.Log(clock(), "Backup settings changed", $"{(enabled ? "On" : "Off")}, {parsed:HH\\:mm} India time, keep {retention} daily backups");
        Changed?.Invoke();
    }

    private DateTimeOffset NextScheduled(DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, Zone);
        var today = At(local.Date, Time());
        return today > now ? today : today.AddDays(1);
    }

    private TimeOnly Time() => TimeOnly.ParseExact(ScheduleTime, "HH:mm", CultureInfo.InvariantCulture);
    private static DateTimeOffset At(DateTime date, TimeOnly time) { var local = date + time.ToTimeSpan(); return new DateTimeOffset(local, Zone.GetUtcOffset(local)); }

    /// <summary>The slot is the most recent scheduled time that has already passed. A slot is due once, even if the PC was off at that time.</summary>
    private bool ScheduleDue(DateTimeOffset now, out string slot)
    {
        var local = TimeZoneInfo.ConvertTime(now, Zone);
        var slotDay = At(local.Date, Time()) <= now ? local.Date : local.Date.AddDays(-1);
        slot = slotDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var done = store.Get("last_slot");
        return done is null || string.CompareOrdinal(done, slot) < 0;
    }

    // ---- Google account ----------------------------------------------------------------------------------------

    /// <summary>Signs in and returns the account without saving anything. Use <see cref="ConnectAsync"/> to keep it.</summary>
    public async Task<DriveSession> SignInAsync(Func<Uri, Task> openBrowser, CancellationToken cancellation)
    {
        var token = await (auth ?? throw new InvalidOperationException("Google Drive is not set up on this PC.")).SignInAsync(openBrowser, cancellation);
        return new DriveSession(token, cloudFactory(token));
    }

    public DriveSession? ConnectedSession()
    {
        var token = secrets.LoadToken();
        return token is null || auth is null ? null : new DriveSession(token, cloudFactory(token));
    }

    public async Task<ConnectResult> ConnectAsync(Func<Uri, Task> openBrowser, CancellationToken cancellation)
    {
        var session = await SignInAsync(openBrowser, cancellation);
        SaveConnection(session.Token);
        string? newKey = null;
        if (secrets.LoadKey() is null) newKey = CreateRecoveryKey();
        return new ConnectResult(session.Token.Email, newKey);
    }

    public void SaveConnection(GoogleToken token)
    {
        if (secrets.LoadToken()?.Email != token.Email) store.Remove("captured_revision");
        secrets.SaveToken(token);
        store.Remove("reconnect");
        store.Set("connected_at", clock().UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        store.ReopenFailedUploads();
        nextRetry = DateTimeOffset.MinValue;
        // The first backup is taken right away by the caller; the daily schedule starts from the next scheduled time.
        if (ScheduleDue(clock(), out var slot)) store.Set("last_slot", slot);
        store.Log(clock(), "Google Drive connected", token.Email);
        Changed?.Invoke();
    }

    public async Task DisconnectAsync(CancellationToken cancellation)
    {
        var token = secrets.LoadToken();
        secrets.DeleteToken();
        store.Remove("reconnect");
        store.Remove("connected_at");
        if (token is not null && auth is not null) await auth.RevokeAsync(token, cancellation);
        store.Log(clock(), "Google Drive disconnected", token?.Email ?? "");
        Changed?.Invoke();
    }

    // ---- Recovery key ------------------------------------------------------------------------------------------

    public string? RecoveryKeyText() => secrets.LoadKey() is { } key ? BackupCrypto.FormatKey(key) : null;

    /// <summary>Makes a new key. Backups made with an older key can then only be opened with that older key.</summary>
    public string CreateRecoveryKey()
    {
        var key = BackupCrypto.NewKey();
        secrets.SaveKey(key);
        store.Log(clock(), "Recovery key created", "Key " + BackupCrypto.KeyIdText(key));
        Changed?.Invoke();
        return BackupCrypto.FormatKey(key);
    }

    public void NoteRecoveryKeyShown() => store.Log(clock(), "Recovery key shown", "An administrator viewed the recovery key.");

    // ---- Backing up --------------------------------------------------------------------------------------------

    /// <summary>The scheduler: call it about every 30 seconds. It starts the daily backup when due and retries pending uploads.</summary>
    public async Task TickAsync(CancellationToken cancellation = default)
    {
        if (Interlocked.Exchange(ref ticking, 1) != 0) return;
        try { await TickCoreAsync(cancellation); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // The scheduler must never take the app down; the problem is kept in the activity log.
            store.Log(clock(), "Backup check failed", error.Message, ok: false);
        }
        finally { Volatile.Write(ref ticking, 0); }
    }

    private async Task TickCoreAsync(CancellationToken cancellation)
    {
        if (auth is null || secrets.LoadToken() is null || store.Get("reconnect") == "1") return;
        var now = clock();
        bool isOnline = online();
        bool reconnected = isOnline && Interlocked.Exchange(ref retryImmediately, 0) != 0;
        if (reconnected) nextRetry = DateTimeOffset.MinValue;
        if (Enabled && ScheduleDue(now, out _) && now >= nextScheduledTry)
        {
            await BackupNowAsync(BackupKind.Scheduled, cancellation);
            return;
        }
        if (AutoSyncEnabled && revision is not null && isOnline && now >= nextAutoTry && operation.CurrentCount != 0)
        {
            string? current = await Task.Run(revision, cancellation);
            if (current != observedRevision)
            {
                observedRevision = current;
                revisionObservedAt = now;
            }
            if (current is not null && current != store.Get("captured_revision")
                && (reconnected || now - revisionObservedAt >= TimeSpan.FromSeconds(30)))
            {
                var result = await BackupNowAsync(BackupKind.Automatic, cancellation);
                if (!result.Ok && result.Code != "Busy") nextAutoTry = now.AddMinutes(1);
                return;
            }
        }
        if (now >= nextRetry && store.Pending().Count > 0 && isOnline) await RetryPendingAsync(cancellation);
    }

    /// <summary>Call when the network comes back so pending uploads start without waiting.</summary>
    public void NetworkRestored() => Interlocked.Exchange(ref retryImmediately, 1);

    public Task<BackupOutcome> BackupNowAsync(BackupKind kind = BackupKind.Manual, CancellationToken cancellation = default) =>
        Task.Run(() => RunBackupAsync(kind, cancellation), CancellationToken.None);

    public async Task ExportEncryptedBackupAsync(string destination, CancellationToken cancellation = default)
    {
        if (!operation.Wait(0)) throw new BackupBusyException();
        var plain = Path.Combine(work, Guid.NewGuid().ToString("N") + ".sqlite");
        var staged = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var key = secrets.LoadKey() ?? throw new RecoveryKeyRequiredException();
            await SnapshotAsync(plain, cancellation);
            BackupCrypto.Encrypt(plain, staged, key);
            BackupCrypto.Verify(staged, key);
            File.Move(staged, destination);
            store.Log(clock(), "Encrypted backup exported", Path.GetFileName(destination));
        }
        finally
        {
            TryDelete(plain);
            TryDelete(staged);
            operation.Release();
        }
    }

    private async Task<BackupOutcome> RunBackupAsync(BackupKind kind, CancellationToken cancellation)
    {
        if (auth is null) return new BackupOutcome(false, "NotConfigured");
        var token = secrets.LoadToken();
        if (token is null) return new BackupOutcome(false, "NotConnected");
        if (!operation.Wait(0)) return new BackupOutcome(false, "Busy");
        long id = 0;
        string? plain = null;
        try
        {
            var now = clock();
            string? slot = null;
            if (kind == BackupKind.Scheduled) ScheduleDue(now, out slot);
            var key = secrets.LoadKey();
            id = store.AddBackup(now, kind.ToString());
            Changed?.Invoke();
            if (key is null)
            {
                store.SetLocal(id, "Failed", "", "", "", 0, "");
                store.SetUpload(id, "Failed", "The recovery key is missing. Create a new recovery key in Backup & Restore.");
                return Finish(new BackupOutcome(false, "KeyMissing"), kind, "The recovery key is missing.");
            }
            plain = Path.Combine(work, Guid.NewGuid().ToString("N") + ".sqlite");
            try
            {
                await SnapshotAsync(plain, cancellation);
                var meta = ReadMeta(plain);
                var local = TimeZoneInfo.ConvertTime(now, Zone);
                var name = $"{Slug(meta.Name)}_{local:yyyyMMdd}_{local:HHmmss}_{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}{Extension}";
                var encrypted = Path.Combine(outbox, name);
                BackupCrypto.Encrypt(plain, encrypted, key);
                BackupCrypto.Verify(encrypted, key);
                var info = new FileInfo(encrypted);
                var sidecar = JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["biz"] = meta.Id, ["bname"] = meta.Name, ["schema"] = meta.Schema.ToString(CultureInfo.InvariantCulture),
                    ["at"] = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture), ["kid"] = BackupCrypto.KeyIdText(key)
                });
                store.SetLocal(id, "Verified", meta.Name, name, encrypted, info.Length, Hash(encrypted), sidecar);
                if (revision is not null)
                {
                    using var captured = new Sqlite(plain, readOnly: true);
                    store.Set("captured_revision", DataStore.BackupRevision(captured));
                }
                if (slot is not null) store.Set("last_slot", slot);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                store.SetLocal(id, "Failed", "", "", "", 0, "");
                store.SetUpload(id, "Failed", Describe(error));
                nextScheduledTry = clock().AddMinutes(15);
                store.Log(clock(), "Backup failed", Describe(error), ok: false);
                return Finish(new BackupOutcome(false, "LocalFailed", Describe(error)), kind, Describe(error));
            }
            finally { TryDelete(plain); }
            var outcome = await UploadAsync(store.Backup(id)!, token, cancellation);
            return Finish(outcome, kind, outcome.Message);
        }
        finally { operation.Release(); }
    }

    public async Task<BackupOutcome> RetryPendingAsync(CancellationToken cancellation = default)
    {
        var token = secrets.LoadToken();
        if (auth is null || token is null) return new BackupOutcome(false, "NotConnected");
        if (!operation.Wait(0)) return new BackupOutcome(false, "Busy");
        try
        {
            var pending = store.Pending();
            if (pending.Count == 0) return new BackupOutcome(true, "Nothing");
            foreach (var older in pending.Skip(1))
            {
                store.SetUpload(older.Id, "Superseded", "A newer backup replaced this one.");
                RemoveLocal(older);
            }
            var newest = pending[0];
            if (!File.Exists(newest.LocalPath))
            {
                store.SetUpload(newest.Id, "Failed", "The saved backup file is missing.");
                return Finish(new BackupOutcome(false, "Failed", "The saved backup file is missing."), BackupKind.Scheduled, "The saved backup file is missing.");
            }
            var outcome = await UploadAsync(newest, token, cancellation);
            return Finish(outcome, BackupKind.Scheduled, outcome.Message);
        }
        finally { operation.Release(); }
    }

    private async Task<BackupOutcome> UploadAsync(BackupRow row, GoogleToken token, CancellationToken cancellation)
    {
        var now = clock();
        try
        {
            var meta = JsonSerializer.Deserialize<Dictionary<string, string>>(row.Meta) ?? [];
            var at = DateTimeOffset.ParseExact(meta.GetValueOrDefault("at", now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)),
                "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            var properties = new Dictionary<string, string>
            {
                [DriveClient.Marker] = DriveClient.MarkerValue, ["biz"] = meta.GetValueOrDefault("biz", ""), ["bname"] = FitBytes(row.Business, 100),
                ["at"] = meta.GetValueOrDefault("at", ""), ["sha"] = row.Sha256, ["kid"] = meta.GetValueOrDefault("kid", ""),
                ["schema"] = meta.GetValueOrDefault("schema", ""), ["ver"] = typeof(BackupService).Assembly.GetName().Version?.ToString(3) ?? ""
            };
            if (!online()) throw new CloudException(CloudFailure.Offline, "This PC has no internet connection.");
            store.SetUpload(row.Id, "Uploading", attempt: true);
            Changed?.Invoke();
            var cloud = cloudFactory(token);
            var folderId = await cloud.EnsurePathAsync([RootFolder, FolderName(row.Business), TimeZoneInfo.ConvertTime(at, Zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)], cancellation);
            var file = await cloud.UploadAsync(folderId, row.FileName, row.LocalPath, properties, cancellation);
            store.SetUpload(row.Id, "Uploaded", "", file.Id, clock());
            store.Log(clock(), "Backup uploaded", $"{row.FileName} ({row.Size.ToString("N0", CultureInfo.InvariantCulture)} bytes)");
            try { await PruneAsync(cloud, properties["biz"], file.Id, cancellation); }
            catch (CloudException error) { store.Log(clock(), "Old backups were not cleaned up", error.Message, ok: false); }
            foreach (var older in store.Pending().Where(r => r.Id < row.Id))
            {
                store.SetUpload(older.Id, "Superseded", "A newer backup replaced this one.");
                RemoveLocal(older);
            }
            foreach (var other in store.WithLocalFiles().Where(r => r.Id != row.Id && r.UploadStatus is "Uploaded" or "Superseded")) RemoveLocal(other);
            nextRetry = DateTimeOffset.MinValue;
            return new BackupOutcome(true, "Uploaded", row.FileName);
        }
        catch (CloudException error)
        {
            string message, status = "Pending";
            switch (error.Kind)
            {
                case CloudFailure.Offline:
                    message = "No internet connection. The backup will upload automatically when the connection returns.";
                    nextRetry = now.AddMinutes(2);
                    break;
                case CloudFailure.Auth:
                    message = "Google sign-in expired or was removed. Connect Google Drive again.";
                    status = "Failed";
                    store.Set("reconnect", "1");
                    break;
                case CloudFailure.Quota:
                    message = "Google Drive is full. Free some space; the backup will be tried again.";
                    nextRetry = now.AddHours(1);
                    break;
                default:
                    message = "Google Drive could not take the backup now. It will be tried again.";
                    nextRetry = now.AddMinutes(error.Kind == CloudFailure.Transient ? 5 : 30);
                    break;
            }
            store.SetUpload(row.Id, status, message);
            store.Log(clock(), status == "Pending" ? "Backup upload waiting" : "Backup upload failed", $"{message} ({error.Message})", ok: false);
            return new BackupOutcome(false, error.Kind == CloudFailure.Offline ? "Offline" : status == "Failed" ? "Failed" : "Pending", message);
        }
        catch (OperationCanceledException)
        {
            store.SetUpload(row.Id, "Pending", "The upload was stopped. It will be tried again.");
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            store.SetUpload(row.Id, "Pending", "The saved backup file could not be read. It will be tried again.");
            nextRetry = now.AddMinutes(10);
            store.Log(clock(), "Backup upload waiting", error.Message, ok: false);
            return new BackupOutcome(false, "Pending", error.Message);
        }
    }

    /// <summary>
    /// Keeps the newest backup of each of the last N days and deletes the rest. It only runs after a new upload succeeded,
    /// and it always keeps the backup that was just uploaded, so the latest good backup is never removed.
    /// </summary>
    private async Task PruneAsync(IBackupCloud cloud, string business, string keepId, CancellationToken cancellation)
    {
        var files = (await cloud.ListBackupsAsync(cancellation)).Where(f => f.Property("biz") == business).ToList();
        var keep = new HashSet<string> { keepId };
        foreach (var day in files.GroupBy(DayOf).OrderByDescending(g => g.Key).Take(Retention))
            keep.Add(day.OrderByDescending(Taken).First().Id);
        var parents = new HashSet<string>();
        foreach (var file in files.Where(f => !keep.Contains(f.Id)))
        {
            await cloud.DeleteAsync(file.Id, cancellation);
            if (file.Parent is not null) parents.Add(file.Parent);
            store.Log(clock(), "Old backup removed", file.Name);
        }
        foreach (var parent in parents) await cloud.DeleteFolderIfEmptyAsync(parent, cancellation);
    }

    private static DateTimeOffset Taken(DriveFile file) =>
        DateTimeOffset.TryParseExact(file.Property("at"), "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : file.Created;

    private static string DayOf(DriveFile file) => TimeZoneInfo.ConvertTime(Taken(file), Zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private string lastNoticeCode = "";

    /// <summary>Raises the notification. A repeated "waiting" or "failed" result from automatic retries is only announced once.</summary>
    private BackupOutcome Finish(BackupOutcome outcome, BackupKind kind, string detail)
    {
        Changed?.Invoke();
        if (outcome.Code is "Busy" or "Nothing") return outcome;
        if (kind != BackupKind.Manual && !outcome.Ok && lastNoticeCode == outcome.Code) return outcome;
        lastNoticeCode = outcome.Ok ? "" : outcome.Code;
        Notice?.Invoke(new BackupNotice(outcome.Code, detail, outcome.Ok));
        return outcome;
    }

    private async Task SnapshotAsync(string destination, CancellationToken cancellation)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await Task.Run(() => snapshot(destination), cancellation);
                return;
            }
            catch (SqliteException error) when (attempt < 3 && (error.Result & 255) is 5 or 6)
            {
                TryDelete(destination);
                await Task.Delay(TimeSpan.FromSeconds(2), cancellation);
            }
        }
    }

    private static (string Name, string Id, long Schema) ReadMeta(string database)
    {
        using var db = new Sqlite(database, readOnly: true);
        var name = (string?)db.Scalar("SELECT value FROM settings WHERE key='Business name'") ?? "Business";
        var id = (string?)db.Scalar("SELECT value FROM settings WHERE key='BusinessId'")
            ?? "n" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..16].ToLowerInvariant();
        return (name, id, (long)db.Scalar("PRAGMA user_version")!);
    }

    private void RemoveLocal(BackupRow row)
    {
        if (row.LocalPath.Length > 0) TryDelete(row.LocalPath);
        store.SetLocalGone(row.Id);
    }

    // ---- Restoring and downloading -----------------------------------------------------------------------------

    public async Task<List<DriveFile>> ListAsync(DriveSession session, CancellationToken cancellation) =>
        (await session.Cloud.ListBackupsAsync(cancellation)).OrderByDescending(Taken).ToList();

    /// <summary>Holds the "one backup or restore at a time" lock until disposed.</summary>
    public IDisposable Exclusive()
    {
        if (!operation.Wait(0)) throw new BackupBusyException();
        return new Lease(operation);
    }

    public sealed class RestoreSession : IDisposable
    {
        private readonly string folder;
        private readonly SemaphoreSlim gate;
        private int released;
        internal RestoreSession(string folder, string path, byte[] key, bool keyFromUser, SemaphoreSlim gate)
        {
            this.folder = folder; DatabasePath = path; Key = key; KeyFromUser = keyFromUser; this.gate = gate;
        }
        public string DatabasePath { get; }
        internal byte[] Key { get; }
        internal bool KeyFromUser { get; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 1) return;
            TryDelete(folder);
            gate.Release();
        }
    }

    /// <summary>
    /// Downloads (if needed), checks and decrypts a backup into a temporary plain database. The caller then restores it with
    /// <see cref="DataStore.Restore"/>, which validates it again before replacing anything. The restore lock is held until disposed.
    /// </summary>
    public async Task<RestoreSession> PrepareRestoreAsync(DriveSession? session, DriveFile? file, string? encryptedPath, string? recoveryKey,
        CancellationToken cancellation)
    {
        if (!operation.Wait(0)) throw new BackupBusyException();
        var folder = Path.Combine(work, "restore-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(folder);
            var encrypted = encryptedPath;
            if (file is not null)
            {
                encrypted = Path.Combine(folder, "download" + Extension);
                await (session ?? throw new InvalidOperationException("Sign in to Google first.")).Cloud.DownloadAsync(file.Id, encrypted, cancellation);
                CheckDownload(file, encrypted);
            }
            return Decrypted(folder, encrypted ?? throw new ArgumentNullException(nameof(encryptedPath)), recoveryKey);
        }
        catch
        {
            TryDelete(folder);
            operation.Release();
            throw;
        }
    }

    /// <summary>The same as <see cref="PrepareRestoreAsync"/> for an encrypted backup file already on this PC.</summary>
    public RestoreSession PrepareRestoreFromFile(string encryptedPath, string? recoveryKey)
    {
        if (!operation.Wait(0)) throw new BackupBusyException();
        var folder = Path.Combine(work, "restore-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(folder);
            return Decrypted(folder, encryptedPath, recoveryKey);
        }
        catch
        {
            TryDelete(folder);
            operation.Release();
            throw;
        }
    }

    private RestoreSession Decrypted(string folder, string encrypted, string? recoveryKey)
    {
        var keyId = BackupCrypto.ReadKeyId(encrypted);
        byte[]? key = null;
        bool fromUser = false;
        if (!string.IsNullOrWhiteSpace(recoveryKey))
        {
            if (!BackupCrypto.TryParseKey(recoveryKey, out var parsed)) throw new BackupDecryptionException(BackupCrypto.InvalidKey);
            key = parsed;
            fromUser = true;
        }
        else if (secrets.LoadKey() is { } local && BackupCrypto.KeyId(local).AsSpan().SequenceEqual(keyId)) key = local;
        if (key is null) throw new RecoveryKeyRequiredException();
        var plain = Path.Combine(folder, "restore.sqlite");
        BackupCrypto.Decrypt(encrypted, plain, key);
        return new RestoreSession(folder, plain, key, fromUser, operation);
    }

    /// <summary>Call after the database was restored. Keeps the recovery key and Google account so this PC keeps backing up.</summary>
    public void CompleteRestore(RestoreSession restored, GoogleToken? token, string source)
    {
        if (restored.KeyFromUser || secrets.LoadKey() is null) secrets.SaveKey(restored.Key);
        if (token is not null) SaveConnection(token);
        store.Log(clock(), "Backup restored", source);
        Changed?.Invoke();
        Notice?.Invoke(new BackupNotice("Restored", source, true));
    }

    /// <summary>Saves an encrypted copy of a Drive backup as a file. It stays encrypted; restore it later with the recovery key.</summary>
    public async Task DownloadAsync(DriveSession session, DriveFile file, string destination, CancellationToken cancellation)
    {
        using var _ = Exclusive();
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await session.Cloud.DownloadAsync(file.Id, temporary, cancellation);
            CheckDownload(file, temporary);
            File.Move(temporary, destination);
            store.Log(clock(), "Backup downloaded", file.Name);
        }
        finally { TryDelete(temporary); }
    }

    private static void CheckDownload(DriveFile file, string path)
    {
        if (new FileInfo(path).Length != file.Size) throw new BackupDecryptionException(BackupCrypto.Damaged);
        var expected = file.Property("sha");
        if (expected.Length > 0 && !string.Equals(Hash(path), expected, StringComparison.OrdinalIgnoreCase))
            throw new BackupDecryptionException(BackupCrypto.Damaged);
    }

    // ---- Helpers -----------------------------------------------------------------------------------------------

    internal static string Slug(string name)
    {
        var text = new StringBuilder();
        foreach (var character in name.Trim()) text.Append(char.IsLetterOrDigit(character) ? character : '-');
        var slug = string.Join('-', text.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "business" : slug[..Math.Min(60, slug.Length)];
    }

    internal static string FolderName(string name)
    {
        var clean = new string(name.Where(c => !char.IsControl(c) && c != '/' && c != '\\').ToArray()).Trim();
        return clean.Length == 0 ? "Business" : clean[..Math.Min(100, clean.Length)];
    }

    private static string FitBytes(string text, int limit)
    {
        while (Encoding.UTF8.GetByteCount(text) > limit) text = text[..^1];
        return text;
    }

    private static string Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string Describe(Exception error) => error switch
    {
        SqliteException => "The database could not be copied right now. It will be tried again.",
        IOException or UnauthorizedAccessException => "The backup could not be saved on this PC. Check free disk space and Windows access.",
        _ => error.Message
    };

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
            else File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0) gate.Release();
        }
    }

    public void Dispose() => operation.Dispose();
}
