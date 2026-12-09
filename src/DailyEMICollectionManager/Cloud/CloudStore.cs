using System.Globalization;
using System.IO;

namespace DailyEMICollectionManager;

internal sealed record BackupRow(long Id, DateTimeOffset CreatedAt, string Kind, string Business, string FileName, string LocalPath,
    long Size, string Sha256, string LocalStatus, string UploadStatus, string? DriveFileId, DateTimeOffset? UploadedAt, string Error, int Attempts, string Meta = "{}");

internal sealed record ActivityRow(long Id, DateTimeOffset At, string Event, string Detail, bool Ok);

/// <summary>
/// Backup bookkeeping (settings, history and activity log). It lives in its own small SQLite file beside the business data,
/// so it can be written from background threads and is never part of a backup itself.
/// </summary>
internal sealed class CloudStore
{
    private readonly string path;
    private readonly object gate = new();

    public CloudStore(string folder)
    {
        Directory.CreateDirectory(folder);
        path = Path.Combine(folder, "backup-history.sqlite");
        With(db => db.Script("""
            CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS backups(id INTEGER PRIMARY KEY, created_at TEXT NOT NULL, kind TEXT NOT NULL,
                business TEXT NOT NULL DEFAULT '', file_name TEXT NOT NULL DEFAULT '', local_path TEXT NOT NULL DEFAULT '',
                size INTEGER NOT NULL DEFAULT 0, sha256 TEXT NOT NULL DEFAULT '', local_status TEXT NOT NULL, upload_status TEXT NOT NULL,
                drive_file_id TEXT, uploaded_at TEXT, error TEXT NOT NULL DEFAULT '', attempts INTEGER NOT NULL DEFAULT 0, meta TEXT NOT NULL DEFAULT '{}');
            CREATE TABLE IF NOT EXISTS activity(id INTEGER PRIMARY KEY, at TEXT NOT NULL, event TEXT NOT NULL, detail TEXT NOT NULL, ok INTEGER NOT NULL);
            """));
    }

    private T With<T>(Func<Sqlite, T> work)
    {
        lock (gate)
        {
            using var db = new Sqlite(path, create: true);
            return work(db);
        }
    }

    private void With(Action<Sqlite> work) => With<object?>(db => { work(db); return null; });

    public string? Get(string key) => With(db => (string?)db.Scalar("SELECT value FROM settings WHERE key=?", key));
    public void Set(string key, string value) => With(db => db.Run("INSERT OR REPLACE INTO settings(key,value) VALUES(?,?)", key, value));
    public void Remove(string key) => With(db => db.Run("DELETE FROM settings WHERE key=?", key));

    public long AddBackup(DateTimeOffset now, string kind) => With(db =>
    {
        db.Run("INSERT INTO backups(created_at,kind,local_status,upload_status) VALUES(?,?,?,?)", Stamp(now), kind, "Creating", "Waiting");
        return db.LastId;
    });

    public void RecordBrowserBackup(DateTimeOffset now, string name, string path, long size) => With(db => db.Run("""
        INSERT INTO backups(created_at,kind,file_name,local_path,size,local_status,upload_status)
        VALUES(?,'Browser',?,?,?,'Verified','Browser')
        """, Stamp(now), name, path, size));

    public void SetLocal(long id, string status, string business, string fileName, string localPath, long size, string sha, string meta = "{}", string error = "") =>
        With(db => db.Run("UPDATE backups SET local_status=?,business=?,file_name=?,local_path=?,size=?,sha256=?,meta=?,error=? WHERE id=?",
            status, business, fileName, localPath, size, sha, meta, error, id));

    public void SetUpload(long id, string status, string error = "", string? driveFileId = null, DateTimeOffset? uploadedAt = null, bool attempt = false) =>
        With(db => db.Run("""
            UPDATE backups SET upload_status=?,error=?,drive_file_id=COALESCE(?,drive_file_id),uploaded_at=COALESCE(?,uploaded_at),
                attempts=attempts+? WHERE id=?
            """, status, error, driveFileId, uploadedAt is null ? null : Stamp(uploadedAt.Value), attempt ? 1 : 0, id));

    public void ReopenFailedUploads() => With(db => db.Run("UPDATE backups SET upload_status='Pending',error='' WHERE upload_status='Failed' AND local_status='Verified' AND local_path<>''"));

    public BackupRow? Backup(long id) => With(db => db.Query(Select + " WHERE id=?", id).Select(Map).SingleOrDefault());
    public List<BackupRow> Backups() => With(db => db.Query(Select + " ORDER BY id DESC").Select(Map).ToList());
    public List<BackupRow> Pending() => With(db => db.Query(Select + " WHERE upload_status='Pending' ORDER BY id DESC").Select(Map).ToList());
    public BackupRow? LastUploaded() => With(db => db.Query(Select + " WHERE upload_status='Uploaded' ORDER BY uploaded_at DESC, id DESC LIMIT 1").Select(Map).FirstOrDefault());
    public BackupRow? Latest() => With(db => db.Query(Select + " WHERE kind<>'Browser' ORDER BY id DESC LIMIT 1").Select(Map).FirstOrDefault());

    /// <summary>An upload that was running when the program stopped is treated as pending, so it is retried.</summary>
    public void ResetInterrupted() => With(db =>
    {
        db.Run("UPDATE backups SET upload_status='Pending',error='The program stopped during the upload. It will be retried.' WHERE upload_status='Uploading'");
        db.Run("UPDATE backups SET local_status='Failed',upload_status='Failed',error='The program stopped while the backup was being made.' WHERE local_status='Creating'");
    });

    public void Log(DateTimeOffset now, string name, string detail, bool ok = true) =>
        With(db => db.Run("INSERT INTO activity(at,event,detail,ok) VALUES(?,?,?,?)", Stamp(now), name, detail, ok ? 1 : 0));

    public List<ActivityRow> Activity(int limit = 500) => With(db => db.Query("SELECT id,at,event,detail,ok FROM activity ORDER BY id DESC LIMIT ?", limit)
        .Select(r => new ActivityRow((long)r[0]!, Parse((string)r[1]!), (string)r[2]!, (string)r[3]!, (long)r[4]! == 1)).ToList());

    private const string Select = """
        SELECT id,created_at,kind,business,file_name,local_path,size,sha256,local_status,upload_status,drive_file_id,uploaded_at,error,attempts,meta FROM backups
        """;

    private static BackupRow Map(object?[] r) => new((long)r[0]!, Parse((string)r[1]!), (string)r[2]!, (string)r[3]!, (string)r[4]!, (string)r[5]!,
        (long)r[6]!, (string)r[7]!, (string)r[8]!, (string)r[9]!, (string?)r[10], r[11] is string u ? Parse(u) : null, (string)r[12]!, (int)(long)r[13]!, (string)r[14]!);

    private static string Stamp(DateTimeOffset time) => time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset Parse(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}
