using DailyEMICollectionManager;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

// Online backup checks. Google is replaced by an in-memory fake, so nothing here needs a network or a Google account.
_ = Task.Delay(TimeSpan.FromMinutes(4)).ContinueWith(_ => { Console.Error.WriteLine("The checks timed out."); Environment.Exit(2); });
var root = Path.Combine(Path.GetTempPath(), "daily-emi-cloud-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var admin = new Credentials("owner", "Test password 2026");
var ist = TimeSpan.FromHours(5.5);

await Crypto();
await BrowserBackup();
await ConnectAndDailyBackup();
await OfflineThenReconnect();
await AutoSyncChanges();
await LostResponseDoesNotDuplicate();
await PaymentsDuringBackup();
await Retention();
await ExpiredAndRevokedSignIn();
await RestoreOnAnotherPc();
await BadBackupsNeverReplaceData();
await OneOperationAtATime();
await ScheduleAndWarnings();
await DisconnectAndDownload();
await PrivacyOfStoredData();
Console.WriteLine($"All online backup checks passed. Test data is in {root}");
return 0;

// ---- Checks ---------------------------------------------------------------------------------------------------

async Task BrowserBackup()
{
    var google = new FakeGoogle();
    using var source = new Pc(root, "browser-backup", google, At(2026, 12, 9, 20, 0, 0), configured: false);
    source.Seed();
    Assert(!source.Cloud.Configured, "Browser backup must run without an OAuth client.");
    var key = source.Cloud.CreateRecoveryKey();
    var file = await source.Cloud.PrepareBrowserBackupAsync();
    var secondFile = await source.Cloud.PrepareBrowserBackupAsync();
    Assert(Path.GetDirectoryName(file) == source.Cloud.LocalBackupFolder && file != secondFile &&
        File.Exists(file) && File.Exists(secondFile), "Browser backups should be saved to unique files without a file picker.");
    Assert(source.Cloud.History().Count == 2 &&
        source.Cloud.History().All(row => row is { Kind: "Browser", LocalStatus: "Verified", UploadStatus: "Browser" }) &&
        source.Cloud.Status() is { LastSuccess: null, Pending: 0 } && google.Requests.Count == 0,
        "Browser history should distinguish a local backup from a confirmed Drive upload.");
    using var target = new Pc(root, "browser-restore", google, At(2026, 12, 9, 20, 0, 0), configured: false);
    using var prepared = target.Cloud.PrepareRestoreFromFile(file, key);
    target.Store.Restore(prepared.DatabasePath, admin);
    Assert(target.Store.Login(admin)?.IsAdmin == true && target.Store.Outstanding(1) == source.Store.Outstanding(1),
        "Browser backup did not restore the original business and balance.");
    Console.WriteLine("The encrypted browser backup exported and restored without an OAuth client.");
}

async Task Crypto()
{
    var dir = Directory.CreateDirectory(Path.Combine(root, "crypto")).FullName;
    var key = BackupCrypto.NewKey();
    foreach (var size in new[] { 0, 1, 1000, 1 << 20, (1 << 20) + 1, 2_621_440 })
    {
        var plain = Path.Combine(dir, $"p{size}.bin");
        File.WriteAllBytes(plain, RandomNumberGenerator.GetBytes(size));
        var encrypted = plain + ".enc";
        BackupCrypto.Encrypt(plain, encrypted, key);
        if (size >= 64) Assert(!Contains(File.ReadAllBytes(encrypted), File.ReadAllBytes(plain)[..64]), "Plaintext leaked into the encrypted file.");
        var back = plain + ".out";
        BackupCrypto.Decrypt(encrypted, back, key);
        Assert(File.ReadAllBytes(back).SequenceEqual(File.ReadAllBytes(plain)), $"{size}-byte round trip differs.");
        BackupCrypto.Verify(encrypted, key);
    }
    var source = Path.Combine(dir, "p2621440.bin.enc");
    ExpectDecryption(() => BackupCrypto.Decrypt(source, Path.Combine(dir, "wrong.out"), BackupCrypto.NewKey()), BackupCrypto.WrongKey);
    Assert(!File.Exists(Path.Combine(dir, "wrong.out")), "A failed decryption left a file.");
    var bytes = File.ReadAllBytes(source);
    bytes[bytes.Length / 2] ^= 1;
    File.WriteAllBytes(Path.Combine(dir, "flipped.enc"), bytes);
    ExpectDecryption(() => BackupCrypto.Verify(Path.Combine(dir, "flipped.enc"), key), BackupCrypto.Damaged);
    var whole = File.ReadAllBytes(source);
    File.WriteAllBytes(Path.Combine(dir, "short.enc"), whole[..^100]);
    ExpectDecryption(() => BackupCrypto.Verify(Path.Combine(dir, "short.enc"), key), BackupCrypto.Damaged);
    // Dropping the last chunk entirely (cut on a chunk boundary) must be caught too.
    int firstChunk = 24 + 4 + (1 << 20) + 16;
    File.WriteAllBytes(Path.Combine(dir, "boundary.enc"), whole[..firstChunk]);
    ExpectDecryption(() => BackupCrypto.Verify(Path.Combine(dir, "boundary.enc"), key), BackupCrypto.Damaged);
    File.WriteAllText(Path.Combine(dir, "text.enc"), "plain text, not a backup");
    ExpectDecryption(() => BackupCrypto.Verify(Path.Combine(dir, "text.enc"), key), BackupCrypto.NotBackup);
    var shown = BackupCrypto.FormatKey(key);
    Assert(Regex.IsMatch(shown, "^([A-Z2-7]{4}-){12}[A-Z2-7]{4}$"), "Recovery key format is unexpected: " + shown);
    Assert(BackupCrypto.TryParseKey(shown.ToLowerInvariant().Replace("-", " "), out var parsed) && parsed.SequenceEqual(key), "Recovery key did not round trip.");
    Assert(!BackupCrypto.TryParseKey(shown[..^1], out _) && !BackupCrypto.TryParseKey("", out _) && !BackupCrypto.TryParseKey(shown.Replace(shown[0], (char)49), out _),
        "A malformed recovery key was accepted.");
    Console.WriteLine("AES-256-GCM backups round-trip, and wrong keys, flipped bits, truncation and plain files are all rejected.");
    await Task.CompletedTask;
}

async Task ConnectAndDailyBackup()
{
    var google = new FakeGoogle();
    using var pc = new Pc(root, "pc-a", google, At(2026, 12, 9, 20, 0, 0));
    pc.Seed();
    Assert(!pc.Cloud.Status().Connected, "A new PC started connected.");
    var notices = new List<BackupNotice>();
    pc.Cloud.Notice += notices.Add;
    var result = await pc.Cloud.ConnectAsync(google.OpenBrowser, default);
    Assert(result.Email == "owner@example.test", "The Google account was not read.");
    Assert(result.NewRecoveryKey is { Length: 64 }, "A recovery key should be created at first connection.");
    var status = pc.Cloud.Status();
    Assert(status is { Connected: true, HasKey: true, ReconnectNeeded: false } && status.Email == "owner@example.test", "Connection status is wrong.");
    Assert(await pc.Cloud.ConnectAsync(google.OpenBrowser, default) is { NewRecoveryKey: null }, "Reconnecting must keep the existing recovery key.");
    google.Nodes.Add("other", new FakeGoogle.Node { Id = "other", Name = "Other files", IsFolder = true });
    google.Nodes.Add("nested", new FakeGoogle.Node { Id = "nested", Name = "Daily EMI Collector Manager Backup", IsFolder = true, Parent = "other" });

    // First backup right after connecting, like the Sync Now button.
    var first = await pc.Cloud.BackupNowAsync();
    Assert(first is { Ok: true, Code: "Uploaded" }, "Sync Now failed: " + first);
    Assert(notices.Any(n => n is { Code: "Uploaded", Success: true }), "No success notice after the backup.");
    Assert(google.Files.Count() == 1, "Expected one uploaded backup.");
    var firstFile = google.Files.Single();
    Assert(PathOf(google, firstFile) == "Daily EMI Collector Manager Backup" &&
        await pc.Cloud.GetBackupFolderIdAsync() == firstFile.Parent,
        "Sync Now and Open Google backup folder must use the same folder in My Drive.");

    // Daily schedule at 22:00 India time.
    pc.Now = At(2026, 12, 9, 21, 59, 59);
    await pc.Cloud.TickAsync();
    Assert(google.Files.Count() == 1, "A backup ran before the scheduled time.");
    Assert(pc.Cloud.Status().Next == At(2026, 12, 9, 22, 0, 0), "Next scheduled time is wrong.");
    pc.Now = At(2026, 12, 9, 22, 0, 5);
    await pc.Cloud.TickAsync();
    var file = google.Files.MaxBy(item => item.Props["at"])!;
    Assert(file.Props["biz"] == pc.Store.EnsureBusinessId() && file.Props["bname"] == "Shree Test Finance", "Backup properties are wrong.");
    Assert(Regex.IsMatch(file.Name, @"^Shree-Test-Finance_20261209_220005_[0-9a-f]{6}\.demibak$"), "Backup file name is wrong: " + file.Name);
    Assert(file.Parent == firstFile.Parent && PathOf(google, file) == "Daily EMI Collector Manager Backup",
        "Scheduled backups should use the same folder as Sync Now.");
    Assert(!Encoding.Latin1.GetString(file.Content).Contains("SQLite format 3") && !Encoding.UTF8.GetString(file.Content).Contains("Asha"), "The uploaded file is not encrypted.");
    Assert(pc.Cloud.Status() is { LastResult: "Uploaded", Stale: false, Pending: 0 } s && s.LastSuccess == pc.Now && s.LastSuccessSize == file.Content.Length, "Status after the daily backup is wrong.");
    await pc.Cloud.TickAsync();
    Assert(google.Files.Count() == 2, "The same schedule slot ran twice or replaced the manual backup.");

    // The uploaded copy decrypts to the live database.
    var key = BackupCrypto.TryParseKey(pc.Cloud.RecoveryKeyText(), out var k) ? k : throw new Exception("No key.");
    var temp = Path.Combine(root, "pc-a-check.enc");
    File.WriteAllBytes(temp, file.Content);
    var plain = Path.Combine(root, "pc-a-check.sqlite");
    BackupCrypto.Decrypt(temp, plain, key);
    using (var db = new Sqlite(plain, readOnly: true))
        Assert(Equals(db.Scalar("SELECT name FROM customers WHERE id=1"), "Asha Patel") && Equals(db.Scalar("PRAGMA integrity_check"), "ok"), "The uploaded backup is not a valid copy.");
    Assert(google.Requests.All(r => !r.Contains("permissions") && Regex.IsMatch(r, @"^\w+ https://")), "A request was not HTTPS or touched sharing.");
    Console.WriteLine("Google connect, first sync, the 10:00 PM schedule, folder layout, file names and encrypted upload work.");
}

async Task OfflineThenReconnect()
{
    var google = new FakeGoogle();
    using var pc = new Pc(root, "pc-offline", google, At(2026, 12, 9, 12, 0, 0));
    pc.Seed();
    await pc.Cloud.ConnectAsync(google.OpenBrowser, default);
    Assert((await pc.Cloud.BackupNowAsync()).Ok, "First backup failed.");
    var notices = new List<BackupNotice>();
    pc.Cloud.Notice += notices.Add;

    // The internet goes away: the app keeps working and the next backup waits.
    google.Offline = true;
    pc.Online = false;
    pc.Store.PostPayment(1, 10_000, "UPI", DataStore.BusinessDate);
    Assert((long)pc.Store.Read("SELECT COUNT(*) FROM payments").Single()[0]! == 2, "A payment could not be saved while offline.");
    pc.Now = At(2026, 12, 10, 22, 0, 1);
    var before = google.Requests.Count;
    await pc.Cloud.TickAsync();      // local backup made, upload cannot start
    var pending = pc.Cloud.Status();
    Assert(pending is { Pending: 1, LastResult: "Pending" }, "An offline backup should be pending: " + pending);
    Assert(pc.Cloud.History().Single(r => r.UploadStatus == "Pending") is { LocalStatus: "Verified" } row && File.Exists(row.LocalPath), "The offline backup was not kept on this PC.");
    Assert(google.Files.Count() == 1, "Nothing should have uploaded while offline.");
    Assert(notices.Count(n => n.Code is "Offline" or "Pending") == 1, "The administrator should be told once.");
    pc.Store.PostPayment(1, 5_000, "Cash", DataStore.BusinessDate);

    // Still offline: no network traffic is attempted at all.
    pc.Now = pc.Now.AddMinutes(10);
    var requests = google.Requests.Count;
    await pc.Cloud.TickAsync();
    Assert(google.Requests.Count == requests, "The app tried to use a network that is known to be down.");

    // Network is back but Google is unreachable: the retry fails quietly.
    pc.Online = true;
    pc.Cloud.NetworkRestored();
    await pc.Cloud.TickAsync();
    Assert(pc.Cloud.Status().Pending == 1 && notices.Count(n => n.Code is "Offline" or "Pending") == 1, "A repeated failure was announced again.");

    // Google is reachable again: pending backups upload once.
    google.Offline = false;
    pc.Now = pc.Now.AddMinutes(10);
    pc.Cloud.NetworkRestored();
    await pc.Cloud.TickAsync();
    Assert(pc.Cloud.Status() is { Pending: 0, LastResult: "Uploaded" }, "The pending backup was not uploaded after reconnecting.");
    Assert(google.Files.Count() == 2, "Expected the first backup and the retried backup.");
    Assert(google.Files.Select(f => f.Name).Distinct().Count() == google.Files.Count(), "A backup was uploaded twice.");
    Assert(notices.Any(n => n is { Code: "Uploaded", Success: true }), "No success notice after the retry.");
    Console.WriteLine("Working offline keeps the app usable; pending backups wait quietly and upload once when the connection returns.");
}

async Task AutoSyncChanges()
{
    var google = new FakeGoogle();
    using var pc = new Pc(root, "pc-auto-sync", google, At(2026, 12, 9, 12, 0, 0));
    pc.Seed();
    await pc.Cloud.ConnectAsync(google.OpenBrowser, default);
    pc.Cloud.Configure(false, "22:00", autoSync: true);
    Assert((await pc.Cloud.BackupNowAsync()).Ok, "Manual sync failed.");

    int Uploaded() => pc.Cloud.History().Count(row => row.UploadStatus == "Uploaded");
    pc.Store.AddCustomer("Added online", "98250 00010", "Anand");
    await pc.Cloud.TickAsync();
    Assert(Uploaded() == 1, "Automatic sync should allow time to group recent changes.");
    pc.Now = pc.Now.AddSeconds(31);
    await pc.Cloud.TickAsync();
    Assert(Uploaded() == 2, "The online change was not synced.");
    pc.Now = pc.Now.AddMinutes(1);
    await pc.Cloud.TickAsync();
    Assert(Uploaded() == 2, "Automatic sync uploaded again with no changes.");

    pc.Online = false;
    pc.Store.PostPayment(1, 5_000, "Cash", DataStore.BusinessDate);
    await pc.Cloud.TickAsync();
    Assert(Uploaded() == 2, "An offline change should wait for the network.");
    pc.Online = true;
    pc.Cloud.NetworkRestored();
    await pc.Cloud.TickAsync();
    Assert(Uploaded() == 3, "The offline change did not sync on reconnect.");
    Assert(pc.Cloud.History().Count(row => row.Kind == "Automatic" && row.UploadStatus == "Uploaded") == 2,
        "The sync uploads should appear in backup history.");

    pc.Cloud.Configure(false, "22:00", autoSync: false);
    pc.Store.AddCustomer("Added with sync off", "98250 00011", "Anand");
    pc.Now = pc.Now.AddMinutes(1);
    await pc.Cloud.TickAsync();
    Assert(Uploaded() == 3 && (await pc.Cloud.BackupNowAsync()).Ok && Uploaded() == 4,
        "Turning automatic sync off should leave manual sync available.");
    Console.WriteLine("Manual sync, automatic change detection, and sync on reconnect work independently of the daily schedule.");
}

async Task LostResponseDoesNotDuplicate()
{
    var google = new FakeGoogle();
    using var pc = new Pc(root, "pc-lost", google, At(2026, 12, 9, 12, 0, 0));
    pc.Seed();
    await pc.Cloud.ConnectAsync(google.OpenBrowser, default);
    google.LoseNextUploadResponse = true;      // Google stores the file but the answer never reaches us.
    var outcome = await pc.Cloud.BackupNowAsync();
    Assert(!outcome.Ok && pc.Cloud.Status().Pending == 1 && google.Files.Count() == 1, "A lost response should leave the backup pending.");
    pc.Now = pc.Now.AddMinutes(5);
    int sessions = google.SessionsStarted;
    await pc.Cloud.TickAsync();
    Assert(pc.Cloud.Status() is { Pending: 0, LastResult: "Uploaded" }, "The retry did not finish.");
    Assert(google.Files.Count() == 1, "The retry uploaded a duplicate.");
    Assert(google.SessionsStarted == sessions, "The retry started a second upload instead of reusing the stored file.");
    Console.WriteLine("A retry after a lost response reuses the stored file instead of uploading a duplicate.");
}

async Task PaymentsDuringBackup()
{
    var google = new FakeGoogle();
    using var pc = new Pc(root, "pc-live", google, At(2026, 12, 9, 12, 0, 0));
    pc.Seed();
    var today = DataStore.BusinessDate;
    pc.Store.OpenFinance(2, "BIG-1", 2_000_000, 1_000, today.AddDays(-1), today.AddDays(-1));
    long account = (long)pc.Store.Read("SELECT id FROM accounts WHERE reference='BIG-1'").Single()[0]!;
    await pc.Cloud.ConnectAsync(google.OpenBrowser, default);
    int posted = 0;
    var snapshots = Task.Run(async () =>
    {
        for (int i = 0; i < 6; i++)
        {
            Assert((await pc.Cloud.BackupNowAsync()).Ok, "A backup failed while payments were being saved.");
            await Task.Delay(20);
        }
    });
    while (!snapshots.IsCompleted)
    {
        pc.Store.PostPayment(account, 100, "Cash", today);
        posted++;
    }
    await snapshots;
    Assert(posted > 0, "No payments were saved during the backups.");
    // Every uploaded backup is a complete, consistent database.
    var key = BackupCrypto.TryParseKey(pc.Cloud.RecoveryKeyText(), out var k) ? k : throw new Exception("No key.");
    foreach (var file in google.Files)
    {
        var enc = Path.Combine(root, "live.enc");
        var plain = Path.Combine(root, "live.sqlite");
        File.Delete(enc); File.Delete(plain);
        File.WriteAllBytes(enc, file.Content);
        BackupCrypto.Decrypt(enc, plain, key);
        using var db = new Sqlite(plain, readOnly: true);
        Assert(Equals(db.Scalar("PRAGMA integrity_check"), "ok") && db.Query("PRAGMA foreign_key_check").Count == 0, "A backup taken during payments is damaged.");
        long paid = (long)db.Scalar("SELECT COALESCE(SUM(amount),0) FROM payments WHERE account_id=?", account)!;
        long allocated = (long)db.Scalar("SELECT COALESCE(SUM(a.amount),0) FROM allocations a JOIN payments p ON p.id=a.payment_id WHERE p.account_id=?", account)!;
        Assert(paid == allocated, "A backup caught a payment half way (payment and allocation differ).");
    }
    Console.WriteLine($"{posted} payments were saved while 6 backups ran; each one is complete and consistent.");
}

async Task Retention()
{
    var google = new FakeGoogle();
    using var pc = new Pc(root, "pc-retention", google, At(2026, 11, 1, 9, 0, 0));
    pc.Seed();
    await pc.Cloud.ConnectAsync(google.OpenBrowser, default);
    // Upgraded installations may still have a saved daily limit from a previous release.
    pc.Cloud.Store.Set("retention", "1");
    Assert((await pc.Cloud.BackupNowAsync()).Ok, "First backup failed.");
    var first = pc.Cloud.History().Single();
    Assert((await pc.Cloud.BackupNowAsync()).Ok, "Second backup failed.");
    Assert(google.Files.Count() == 2, "A second same-day backup removed the first from Drive.");
    for (int day = 0; day < 33; day++)
    {
        pc.Now = At(2026, 11, 1, 22, 0, 5).AddDays(day);
        await pc.Cloud.TickAsync();
    }
    Assert(google.Files.Count() == 35 && google.Files.Any(file => file.Id == first.DriveFileId),
        "Drive should retain every same-day and scheduled backup, including the oldest.");
    Assert(pc.Cloud.History().All(row => row.LocalStatus == "Verified" && File.Exists(row.LocalPath)),
        "One or more verified local copies were removed.");

    pc.Online = false;
    Assert(!(await pc.Cloud.BackupNowAsync()).Ok && !(await pc.Cloud.BackupNowAsync()).Ok,
        "Offline backups should wait for upload.");
    Assert(pc.Cloud.Status().Pending == 2 && google.Files.Count() == 35, "Both offline backups should be pending.");
    pc.Online = true;
    pc.Cloud.NetworkRestored();
    await pc.Cloud.TickAsync();
    Assert(pc.Cloud.Status().Pending == 0 && google.Files.Count() == 37, "Reconnecting should upload both pending backups.");
    Assert(Directory.EnumerateFiles(pc.Cloud.LocalBackupFolder, "*.demibak").Count() == 37, "All local copies should still exist.");
    Assert(google.Requests.All(request => !request.StartsWith("DELETE ", StringComparison.Ordinal)), "Sync issued a Drive delete request.");
    using var restored = pc.Cloud.PrepareRestoreFromFile(first.LocalPath, null);
    Assert(File.Exists(restored.DatabasePath), "The oldest retained local copy should still open for restore.");
    Console.WriteLine("Every verified backup is retained on disk and Drive, even after 30 days and an offline backlog.");
}

async Task ExpiredAndRevokedSignIn()
{
    var google = new FakeGoogle();
    using var pc = new Pc(root, "pc-auth", google, At(2026, 12, 9, 12, 0, 0));
    pc.Seed();
    await pc.Cloud.ConnectAsync(google.OpenBrowser, default);
    google.ExpireAccessTokens();     // access tokens last about an hour; a 401 must trigger a quiet refresh
    var refreshes = google.TokenRefreshes;
    Assert((await pc.Cloud.BackupNowAsync()).Ok && google.TokenRefreshes > refreshes, "An expired access token should be refreshed automatically.");

    var notices = new List<BackupNotice>();
    pc.Cloud.Notice += notices.Add;
    google.ExpireAccessTokens();
    google.RevokeRefreshToken = true;    // the user removed the app from their Google account
    var outcome = await pc.Cloud.BackupNowAsync();
    Assert(outcome.Code == "Failed" && pc.Cloud.Status() is { ReconnectNeeded: true, Connected: true }, "A revoked sign-in should ask for reconnection.");
    Assert(notices.Any(n => n is { Code: "Failed", Success: false }), "The administrator was not told that the sign-in failed.");
    int requests = google.Requests.Count;
    pc.Now = At(2026, 12, 10, 22, 1, 0);
    await pc.Cloud.TickAsync();
    Assert(google.Requests.Count == requests, "The app kept retrying with a revoked sign-in.");

    google.RevokeRefreshToken = false;
    await pc.Cloud.ConnectAsync(google.OpenBrowser, default);
    Assert(!pc.Cloud.Status().ReconnectNeeded, "Reconnecting did not clear the warning.");
    pc.Cloud.NetworkRestored();
    await pc.Cloud.TickAsync();
    Assert(pc.Cloud.Status() is { Pending: 0, LastResult: "Uploaded" }, "The backup made before reconnecting was not uploaded afterwards.");
    Console.WriteLine("Expired sign-ins refresh quietly; revoked sign-ins stop retrying, warn the administrator, and resume after reconnecting.");
}

async Task RestoreOnAnotherPc()
{
    var google = new FakeGoogle();
    string recovery;
    string[] expectedBalances, expectedUsers, expectedReceipts, expectedFields;
    string businessId;
    long expectedAudit;
    using (var original = new Pc(root, "pc-source", google, At(2026, 12, 9, 12, 0, 0)))
    {
        original.Seed();
        businessId = original.Store.EnsureBusinessId();
        recovery = (await original.Cloud.ConnectAsync(google.OpenBrowser, default)).NewRecoveryKey!;
        Assert((await original.Cloud.BackupNowAsync()).Ok, "The source backup failed.");
        // Simulate backups created with the previous release's destination.
        google.Files.Single().Parent = await original.Cloud.ConnectedSession()!.Cloud.EnsureRootFolderAsync("Daily EMI Collection Manager Backups", default);
        expectedBalances = original.Store.AccountBalances().Select(Join).ToArray();
        expectedUsers = original.Store.Read("SELECT username,role,salt,hash FROM users ORDER BY id").Select(Join).ToArray();
        expectedReceipts = original.Store.Read("SELECT payment_id,content,currency_code FROM receipts ORDER BY payment_id").Select(Join).ToArray();
        expectedFields = original.Store.Read("SELECT f.label,v.value FROM field_values v JOIN field_definitions f ON f.id=v.field_id ORDER BY f.id").Select(Join).ToArray();
        expectedAudit = (long)original.Store.Read("SELECT COUNT(*) FROM audit").Single()[0]!;
        Assert(expectedReceipts.Length == 1 && expectedFields.Length == 1 && expectedUsers.Length == 2, "The source business was not seeded as expected.");
    }

    // A different PC: no business, no key, no Google sign-in.
    using var other = new Pc(root, "pc-restore", google, At(2026, 12, 12, 9, 0, 0));
    Assert(!other.Store.Open() && !other.Cloud.Connected && other.Cloud.RecoveryKeyText() is null, "The second PC should start empty.");
    var session = await other.Cloud.SignInAsync(google.OpenBrowser, default);
    var backups = await other.Cloud.ListAsync(session, default);
    Assert(backups.Count == 1 && backups[0].Property("bname") == "Shree Test Finance" && backups[0].Size > 0 && backups[0].Created > DateTimeOffset.MinValue,
        "The backup list does not show the business name, size and date.");

    Assert(await Fails<RecoveryKeyRequiredException>(() => other.Cloud.PrepareRestoreAsync(session, backups[0], null, null, default)),
        "A backup was opened without a recovery key.");
    Assert((await FailsWith<BackupDecryptionException>(() => other.Cloud.PrepareRestoreAsync(session, backups[0], null, BackupCrypto.FormatKey(BackupCrypto.NewKey()), default))).Message == BackupCrypto.WrongKey,
        "A wrong recovery key was not rejected clearly.");
    Assert((await FailsWith<BackupDecryptionException>(() => other.Cloud.PrepareRestoreAsync(session, backups[0], null, "not-a-key", default))).Message == BackupCrypto.InvalidKey,
        "A malformed recovery key was accepted.");
    Assert(!other.Store.Open(), "A failed restore attempt created a business.");

    using (var prepared = await other.Cloud.PrepareRestoreAsync(session, backups[0], null, recovery, default))
    {
        Assert(await Fails<BackupBusyException>(() => other.Cloud.PrepareRestoreAsync(session, backups[0], null, recovery, default)), "Two restores ran at once.");
        Assert((await other.Cloud.BackupNowAsync()).Code is "NotConnected" or "Busy", "A backup started during a restore.");
        other.Store.Restore(prepared.DatabasePath, admin);
        other.Cloud.CompleteRestore(prepared, session.Token, "Google Drive");
    }
    Assert(other.Store.Login(admin)?.IsAdmin == true, "The restored administrator cannot sign in.");
    Assert(other.Store.AccountBalances().Select(Join).SequenceEqual(expectedBalances), "Restored balances differ.");
    Assert(other.Store.Read("SELECT username,role,salt,hash FROM users ORDER BY id").Select(Join).SequenceEqual(expectedUsers), "Restored users differ.");
    Assert(other.Store.Read("SELECT payment_id,content,currency_code FROM receipts ORDER BY payment_id").Select(Join).SequenceEqual(expectedReceipts), "Restored receipts differ.");
    Assert(other.Store.Read("SELECT f.label,v.value FROM field_values v JOIN field_definitions f ON f.id=v.field_id ORDER BY f.id").Select(Join).SequenceEqual(expectedFields), "Restored custom fields differ.");
    Assert((long)other.Store.Read("SELECT COUNT(*) FROM audit").Single()[0]! >= expectedAudit, "Restored audit history is shorter than the original.");
    Assert(other.Store.Read("SELECT value FROM settings WHERE key='Business name'").Single()[0] as string == "Shree Test Finance", "The business name was not restored.");
    Assert(other.Store.Read("SELECT amount FROM payments ORDER BY id").Single()[0] is 30_000L, "The restored payment differs.");
    Assert(other.Store.CollectionReport().Sum(r => (long)r[3]!) == 30_000, "The restored collection report differs.");
    Assert(other.Store.Login(new Credentials("collector", "Collector password 1"))?.Role == "Collector", "The restored collector cannot sign in.");
    Assert(other.Store.EnsureBusinessId() == businessId, "The business identity changed during the restore.");
    Assert(other.Cloud.Status() is { Connected: true, HasKey: true } && other.Cloud.RecoveryKeyText() == recovery, "The restored PC did not keep the Google account and key.");

    // The new PC uses the new destination while the older backup remains available.
    other.Store.Login(admin);
    Assert((await other.Cloud.BackupNowAsync()).Ok, "The restored PC could not back up.");
    Assert(google.Files.Count() == 2 && google.Files.Select(f => f.Props["biz"]).Distinct().Single() == businessId &&
        google.Files.Select(f => PathOf(google, f)).ToHashSet().SetEquals(["Daily EMI Collection Manager Backups", "Daily EMI Collector Manager Backup"]) &&
        (await other.Cloud.ListAsync(session, default)).Count == 2,
        "The new and previous backup folders should both be available to restore.");
    Console.WriteLine("A second Windows PC restored customers, accounts, payments, receipts, users, custom fields, settings and audit history with the recovery key.");
}

async Task BadBackupsNeverReplaceData()
{
    var google = new FakeGoogle();
    using var pc = new Pc(root, "pc-guard", google, At(2026, 12, 9, 12, 0, 0));
    pc.Seed();
    var recovery = (await pc.Cloud.ConnectAsync(google.OpenBrowser, default)).NewRecoveryKey!;
    Assert((await pc.Cloud.BackupNowAsync()).Ok, "Backup failed.");
    var session = pc.Cloud.ConnectedSession()!;
    var file = (await pc.Cloud.ListAsync(session, default)).Single();
    string Customers() => string.Join('|', pc.Store.Read("SELECT name FROM customers ORDER BY id").Select(r => (string)r[0]!));
    var before = Customers();

    // 1. Damaged in Drive: caught by the checksum before anything is touched.
    var stored = google.Nodes[file.Id];
    var original = stored.Content.ToArray();
    stored.Content[stored.Content.Length / 2] ^= 0x55;
    Assert((await FailsWith<BackupDecryptionException>(() => pc.Cloud.PrepareRestoreAsync(session, file, null, recovery, default))).Message == BackupCrypto.Damaged,
        "A damaged download was accepted.");
    stored.Content = original;

    // 2. Encrypted correctly but not a valid database: the database check refuses it and the current data stays.
    var key = BackupCrypto.TryParseKey(recovery, out var k) ? k : throw new Exception("No key.");
    var garbage = Path.Combine(root, "garbage.sqlite");
    File.WriteAllBytes(garbage, RandomNumberGenerator.GetBytes(5000));
    var garbageEnc = Path.Combine(root, "garbage.demibak");
    File.Delete(garbageEnc);
    BackupCrypto.Encrypt(garbage, garbageEnc, key);
    using (var prepared = await pc.Cloud.PrepareRestoreAsync(null, null, garbageEnc, null, default))
        Assert(Throws(() => pc.Store.Restore(prepared.DatabasePath, null)), "A corrupt database was restored.");
    Assert(Customers() == before && pc.Store.Login(admin) is not null, "A rejected restore changed the current data.");

    // 3. A database from another program.
    var other = Path.Combine(root, "other.sqlite");
    using (var db = new Sqlite(other, create: true)) db.Script("CREATE TABLE x(a); INSERT INTO x VALUES(1);");
    Assert(Throws(() => pc.Store.Restore(other, null)) && Customers() == before, "A foreign database was restored.");

    // 4. A good restore first saves the current database.
    pc.Store.AddCustomer("Added after backup", "98250 00009", "Anand");
    var afterBackup = Customers();
    using (var prepared = await pc.Cloud.PrepareRestoreAsync(session, file, null, null, default))
    {
        pc.Store.Restore(prepared.DatabasePath, null);
        pc.Cloud.CompleteRestore(prepared, null, "Google Drive");
    }
    pc.Store.Login(admin);
    Assert(Customers() == before, "The restore did not bring back the backed-up data.");
    var preRestore = Directory.GetFiles(Path.Combine(pc.Root, "Backups"), "pre-restore-*.sqlite").Single();
    using (var db = new Sqlite(preRestore, readOnly: true))
        Assert(string.Join('|', db.Query("SELECT name FROM customers ORDER BY id").Select(r => (string)r[0]!)) == afterBackup, "The automatic pre-restore backup is missing data.");
    Console.WriteLine("Damaged, foreign and corrupt backups are refused without changing the current data; a good restore first saves the current database.");
}

async Task OneOperationAtATime()
{
    var google = new FakeGoogle();
    using var pc = new Pc(root, "pc-busy", google, At(2026, 12, 9, 12, 0, 0));
    pc.Seed();
    var recovery = (await pc.Cloud.ConnectAsync(google.OpenBrowser, default)).NewRecoveryKey!;
    Assert((await pc.Cloud.BackupNowAsync()).Ok, "Backup failed.");
    var session = pc.Cloud.ConnectedSession()!;
    var file = (await pc.Cloud.ListAsync(session, default)).Single();

    google.UploadGate = new TaskCompletionSource();
    var running = pc.Cloud.BackupNowAsync();
    for (int i = 0; i < 100 && !pc.Cloud.Status().Running; i++) await Task.Delay(20);
    Assert(pc.Cloud.Status().Running, "The backup did not start.");
    Assert((await pc.Cloud.BackupNowAsync()).Code == "Busy", "A second backup started at the same time.");
    Assert(await Fails<BackupBusyException>(() => pc.Cloud.PrepareRestoreAsync(session, file, null, recovery, default)), "A restore started during a backup.");
    google.UploadGate.SetResult();
    Assert((await running).Ok, "The running backup did not finish.");
    using (pc.Cloud.Exclusive())
    {
        Assert((await pc.Cloud.BackupNowAsync()).Code == "Busy", "A backup started during an exclusive operation.");
        Assert(Throws(() => pc.Cloud.Exclusive()), "Two exclusive operations ran at once.");
    }
    Assert((await pc.Cloud.BackupNowAsync()).Ok, "Backups did not resume after the lock was released.");
    Console.WriteLine("Backups and restores never run at the same time.");
}

async Task ScheduleAndWarnings()
{
    var google = new FakeGoogle();
    using var pc = new Pc(root, "pc-schedule", google, At(2026, 12, 9, 8, 0, 0));
    pc.Seed();
    Assert(pc.Cloud.Status() is { Enabled: true, Time: "22:00", Next: null }, "The default schedule should be 22:00.");
    foreach (var bad in new[] { "25:00", "9pm", "", "22:60" })
        Assert(Throws(() => pc.Cloud.Configure(true, bad)), $"The time '{bad}' was accepted.");
    await pc.Cloud.ConnectAsync(google.OpenBrowser, default);
    Assert((await pc.Cloud.BackupNowAsync()).Ok, "Backup failed.");
    var success = pc.Now;

    pc.Now = success.AddHours(23);
    Assert(!pc.Cloud.Status().Stale, "A backup under 24 hours old was called stale.");
    pc.Now = success.AddHours(24).AddMinutes(1);
    Assert(pc.Cloud.Status().Stale, "A backup over 24 hours old was not flagged.");

    // The PC was switched off at 10 PM: the missed backup runs as soon as the program starts again.
    pc.Now = At(2026, 12, 10, 23, 30, 0);
    await pc.Cloud.TickAsync();
    Assert(google.Files.Count() >= 1 && pc.Cloud.Status() is { Stale: false, LastResult: "Uploaded" } && pc.Cloud.Status().LastSuccess == pc.Now, "A missed daily backup did not catch up.");

    // Turning the schedule off stops automatic backups but not Sync Now.
    pc.Cloud.Configure(false, "22:00");
    pc.Now = At(2026, 12, 11, 23, 0, 0);
    var count = google.Files.Count();
    await pc.Cloud.TickAsync();
    Assert(google.Files.Count() == count && pc.Cloud.Status().Next is null, "A disabled schedule still ran.");
    Assert((await pc.Cloud.BackupNowAsync()).Ok, "Sync Now should work when the schedule is off.");

    // Never succeeded for a day after connecting also warns.
    var google2 = new FakeGoogle();
    using var pc2 = new Pc(root, "pc-never", google2, At(2026, 12, 9, 8, 0, 0));
    pc2.Seed();
    await pc2.Cloud.ConnectAsync(google2.OpenBrowser, default);
    google2.Offline = true;
    pc2.Now = pc2.Now.AddHours(25);
    Assert(pc2.Cloud.Status() is { Stale: true, LastSuccess: null }, "A connection without any backup for a day was not flagged.");
    Console.WriteLine("Schedule defaults, validation, catch-up after being switched off, and the 24-hour warning work.");
}

async Task DisconnectAndDownload()
{
    var google = new FakeGoogle();
    using var pc = new Pc(root, "pc-disconnect", google, At(2026, 12, 9, 12, 0, 0));
    pc.Seed();
    var recovery = (await pc.Cloud.ConnectAsync(google.OpenBrowser, default)).NewRecoveryKey!;
    Assert((await pc.Cloud.BackupNowAsync()).Ok, "Backup failed.");
    var session = pc.Cloud.ConnectedSession()!;
    var file = (await pc.Cloud.ListAsync(session, default)).Single();

    var saved = Path.Combine(root, "downloaded" + BackupService.Extension);
    await pc.Cloud.DownloadAsync(session, file, saved, default);
    Assert(File.ReadAllBytes(saved).SequenceEqual(google.Nodes[file.Id].Content), "The downloaded backup differs from the one in Drive.");
    Assert(Throws(() => { using var db = new Sqlite(saved, readOnly: true); db.Scalar("SELECT 1 FROM sqlite_master"); }), "A downloaded backup is not encrypted.");
    // A downloaded file restores with the recovery key, even with no internet.
    google.Offline = true;
    using (var prepared = await pc.Cloud.PrepareRestoreAsync(null, null, saved, recovery, default))
    using (var db = new Sqlite(prepared.DatabasePath, readOnly: true))
        Assert(Equals(db.Scalar("SELECT name FROM customers WHERE id=1"), "Asha Patel"), "The downloaded file did not restore.");
    google.Offline = false;

    await pc.Cloud.DisconnectAsync(default);
    Assert(google.RevokeCalls == 1, "The Google sign-in was not revoked on disconnect.");
    Assert(pc.Cloud.Status() is { Connected: false, HasKey: true, Next: null } && pc.Cloud.ConnectedSession() is null, "Disconnect left the account connected, or deleted the key.");
    Assert((await pc.Cloud.BackupNowAsync()).Code == "NotConnected", "A backup ran without a Google account.");
    Assert(!File.Exists(Path.Combine(pc.Root, "Cloud", "google-account.bin")), "The saved Google sign-in was not deleted.");
    google.Email = "second@example.test";
    Assert((await pc.Cloud.ConnectAsync(google.OpenBrowser, default)).Email == "second@example.test" && pc.Cloud.Status().Connected, "Reconnecting with another account failed.");
    google.ExpireAccessTokens();
    Assert((await pc.Cloud.BackupNowAsync()).Ok, "The second account could not upload a backup after refreshing its sign-in.");
    var secondSession = pc.Cloud.ConnectedSession()!;
    var secondBackup = (await pc.Cloud.ListAsync(secondSession, default)).Single();
    Assert(secondBackup.Id != file.Id && google.Nodes[secondBackup.Id].Owner == secondSession.Token.Email &&
        secondBackup.Parent != file.Parent && PathOf(google, google.Nodes[secondBackup.Id]) == "Daily EMI Collector Manager Backup",
        "Sync should store the backup in the selected Google account's My Drive folder.");
    Assert(google.Nodes[file.Id].Owner == session.Token.Email, "Changing accounts should preserve the first account's backup.");
    Assert(pc.Cloud.Activity().Select(a => a.Event).Intersect(["Google Drive connected", "Google Drive disconnected", "Backup uploaded", "Backup downloaded"]).Count() == 4,
        "The activity log is missing events.");
    Console.WriteLine("Download keeps the backup encrypted, disconnect revokes and removes the sign-in, and another account can be connected.");
}

async Task PrivacyOfStoredData()
{
    var google = new FakeGoogle();
    using var pc = new Pc(root, "pc-privacy", google, At(2026, 12, 9, 12, 0, 0));
    pc.Seed();
    var recovery = (await pc.Cloud.ConnectAsync(google.OpenBrowser, default)).NewRecoveryKey!;
    Assert((await pc.Cloud.BackupNowAsync()).Ok, "Backup failed.");
    var raw = BackupCrypto.TryParseKey(recovery, out var key) ? key : throw new Exception("No key.");
    var cloudFolder = Path.Combine(pc.Root, "Cloud");
    foreach (var file in Directory.GetFiles(cloudFolder, "*", SearchOption.AllDirectories))
    {
        var bytes = ReadShared(file);
        Assert(!Contains(bytes, Encoding.UTF8.GetBytes("rt-secret-")), $"{Path.GetFileName(file)} holds a Google token in the clear.");
        Assert(!Contains(bytes, raw) && !Contains(bytes, Encoding.ASCII.GetBytes(recovery)), $"{Path.GetFileName(file)} holds the backup key in the clear.");
    }
    foreach (var file in Directory.GetFiles(pc.Root, "*", SearchOption.AllDirectories).Where(f => !f.StartsWith(cloudFolder, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(f) != "application.lock"))
        Assert(!Contains(ReadShared(file), Encoding.UTF8.GetBytes("rt-secret-")), "A Google token reached the business data folder.");
    Assert(Dpapi.Unprotect(File.ReadAllBytes(Path.Combine(cloudFolder, "backup-key.bin"))).SequenceEqual(raw), "The key file cannot be unprotected with Windows DPAPI.");
    Assert(!google.Files.Any(f => Contains(f.Content, Encoding.UTF8.GetBytes("Asha")) || Contains(f.Content, Encoding.UTF8.GetBytes("Shree Test Finance")) || Contains(f.Content, Encoding.UTF8.GetBytes(admin.Password))),
        "Customer, business or password data is readable inside an uploaded file.");
    Assert(google.Requests.All(r => !r.Contains("permissions") && !r.Contains("webViewLink") && r.Contains("https://")), "The app used sharing or a non-HTTPS address.");
    Assert(google.Nodes.Values.All(n => n.Parent is not null || n.Name == BackupService.RootFolder), "Files were created outside the backup folder.");
    Console.WriteLine("Tokens and keys are DPAPI-protected, uploads contain no readable data, and nothing is shared or made public.");
    await Task.CompletedTask;
}

// ---- Helpers --------------------------------------------------------------------------------------------------

DateTimeOffset At(int year, int month, int day, int hour, int minute, int second) => new(year, month, day, hour, minute, second, ist);

string PathOf(FakeGoogle google, FakeGoogle.Node file)
{
    var names = new List<string>();
    for (var parent = file.Parent; parent is not null; parent = google.Nodes[parent].Parent) names.Insert(0, google.Nodes[parent].Name);
    return string.Join('/', names);
}

string Join(object?[] row) => string.Join('|', row.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)));

bool Contains(byte[] haystack, byte[] needle) => needle.Length > 0 && haystack.AsSpan().IndexOf(needle) >= 0;

byte[] ReadShared(string path)
{
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    using var copy = new MemoryStream();
    stream.CopyTo(copy);
    return copy.ToArray();
}

void ExpectDecryption(Action action, string message)
{
    try { action(); }
    catch (BackupDecryptionException error) { Assert(error.Message == message, $"Expected '{message}' but got '{error.Message}'."); return; }
    throw new Exception($"Expected: {message}");
}

bool Throws(Action action)
{
    try { action(); return false; }
    catch (Exception) { return true; }
}

async Task<bool> Fails<T>(Func<Task> action) where T : Exception
{
    try { await action(); return false; }
    catch (T) { return true; }
}

async Task<T> FailsWith<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T error) { return error; }
    throw new Exception($"Expected {typeof(T).Name}.");
}

void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

sealed class Pc : IDisposable
{
    public readonly string Root;
    public readonly DataStore Store;
    public readonly BackupService Cloud;
    public DateTimeOffset Now;
    public bool Online = true;

    public Pc(string parent, string name, FakeGoogle google, DateTimeOffset now, bool configured = true)
    {
        Root = Path.Combine(parent, name);
        Now = now;
        Store = new DataStore(Root);
        Cloud = new BackupService(Path.Combine(Root, "Cloud"), Store.SnapshotTo, new HttpClient(google), FakeGoogle.Endpoints,
            configured ? new GoogleClientConfig("client-id", "client-secret") : null, () => Now, () => Online, Store.BackupRevision);
    }

    public void Seed()
    {
        var admin = new Credentials("owner", "Test password 2026");
        Store.Initialize(admin, "Shree Test Finance", new FirstCustomer("Asha Patel", "98250 00001", "Anand"));
        Store.Login(admin);
        Store.CreateUser(new Credentials("collector", "Collector password 1"), "Collector");
        Store.AddCustomer("Ravi Shah", "98250 00002", "Nadiad");
        var today = DataStore.BusinessDate;
        Store.OpenFinance(1, "AC-1", 1_000_000, 10_000, today.AddDays(-5), today.AddDays(-5));
        Store.PostPayment(1, 30_000, "Cash", today);
        Store.DefineField(null, "Customer", "Area", "Text", null, false, 1, true);
        var area = Store.Definitions("Customer").Single(d => d.Label == "Area").Id;
        Store.UpdateFields("Customer", 1, new Dictionary<long, FieldValue> { [area] = new(Text: "Market Yard") });
        Store.EnsureBusinessId();
    }

    public void Dispose()
    {
        Cloud.Dispose();
        Store.Dispose();
    }
}
