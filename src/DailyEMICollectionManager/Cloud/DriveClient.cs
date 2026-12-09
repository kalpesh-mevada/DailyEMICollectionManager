using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace DailyEMICollectionManager;

internal sealed record DriveFile(string Id, string Name, long Size, DateTimeOffset Created, IReadOnlyDictionary<string, string> Properties, string? Parent = null)
{
    public string Property(string key) => Properties.GetValueOrDefault(key, "");
}

internal interface IBackupCloud
{
    /// <summary>Finds or creates nested private folders and returns the innermost folder's id.</summary>
    Task<string> EnsurePathAsync(IReadOnlyList<string> names, CancellationToken cancellation);
    Task<DriveFile?> FindAsync(string folderId, string name, CancellationToken cancellation);
    /// <summary>Uploads a file once. If a complete copy with the same name and checksum exists, nothing is uploaded again.</summary>
    Task<DriveFile> UploadAsync(string folderId, string name, string path, IReadOnlyDictionary<string, string> properties, CancellationToken cancellation);
    Task<List<DriveFile>> ListBackupsAsync(CancellationToken cancellation);
    Task DownloadAsync(string fileId, string destination, CancellationToken cancellation);
    Task DeleteAsync(string fileId, CancellationToken cancellation);
    Task DeleteFolderIfEmptyAsync(string folderId, CancellationToken cancellation);
}

/// <summary>
/// Google Drive v3 over HTTPS with the drive.file scope. The app only ever creates private files and folders;
/// it never creates a sharing permission or a public link.
/// </summary>
internal sealed class DriveClient(HttpClient http, GoogleEndpoints endpoints, Func<bool, CancellationToken, Task<string>> accessToken) : IBackupCloud
{
    public const string FolderType = "application/vnd.google-apps.folder";
    public const string Marker = "demi";
    public const string MarkerValue = "backup";
    private const string Fields = "id,name,size,createdTime,appProperties,parents";

    public async Task<string> EnsurePathAsync(IReadOnlyList<string> names, CancellationToken cancellation)
    {
        string? parent = null;
        foreach (var name in names)
        {
            var query = $"mimeType='{FolderType}' and name='{Escape(name)}' and trashed=false" + (parent is null ? "" : $" and '{Escape(parent)}' in parents");
            var found = (await QueryAsync(query, cancellation)).FirstOrDefault();
            if (found is not null) { parent = found.Id; continue; }
            var body = new Dictionary<string, object> { ["name"] = name, ["mimeType"] = FolderType };
            if (parent is not null) body["parents"] = new[] { parent };
            using var response = await SendAsync(() => Json(HttpMethod.Post, $"{endpoints.DriveUrl}/files?fields={Fields}", body), cancellation);
            parent = Parse(await Text(response, cancellation)).Id;
        }
        return parent ?? throw new ArgumentException("A folder name is required.", nameof(names));
    }

    public async Task<DriveFile?> FindAsync(string folderId, string name, CancellationToken cancellation) =>
        (await QueryAsync($"name='{Escape(name)}' and '{Escape(folderId)}' in parents and trashed=false and mimeType!='{FolderType}'", cancellation)).FirstOrDefault();

    public async Task<DriveFile> UploadAsync(string folderId, string name, string path, IReadOnlyDictionary<string, string> properties, CancellationToken cancellation)
    {
        long length = new FileInfo(path).Length;
        var existing = await FindAsync(folderId, name, cancellation);
        if (existing is not null)
        {
            if (existing.Size == length && existing.Property("sha") == properties.GetValueOrDefault("sha", "?")) return existing;
            await DeleteAsync(existing.Id, cancellation);
        }
        var metadata = new Dictionary<string, object> { ["name"] = name, ["parents"] = new[] { folderId }, ["appProperties"] = properties };
        using var start = await SendAsync(() =>
        {
            var request = Json(HttpMethod.Post, $"{endpoints.UploadUrl}/files?uploadType=resumable&fields={Fields}", metadata);
            request.Headers.Add("X-Upload-Content-Type", "application/octet-stream");
            request.Headers.Add("X-Upload-Content-Length", length.ToString());
            return request;
        }, cancellation);
        var session = start.Headers.Location ?? throw new CloudException(CloudFailure.Transient, "Google did not start the upload.");
        if (!string.Equals(session.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            throw new CloudException(CloudFailure.Other, "Google connections must use HTTPS.");
        using var done = await SendAsync(() =>
        {
            var content = new StreamContent(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Headers.ContentLength = length;
            return new HttpRequestMessage(HttpMethod.Put, session) { Content = content };
        }, cancellation);
        var uploaded = Parse(await Text(done, cancellation));
        if (uploaded.Size != length)
        {
            await DeleteAsync(uploaded.Id, cancellation);
            throw new CloudException(CloudFailure.Transient, "The uploaded file size did not match.");
        }
        return uploaded;
    }

    public async Task<List<DriveFile>> ListBackupsAsync(CancellationToken cancellation) =>
        await QueryAsync($"appProperties has {{ key='{Marker}' and value='{MarkerValue}' }} and trashed=false", cancellation);

    public async Task DownloadAsync(string fileId, string destination, CancellationToken cancellation)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{endpoints.DriveUrl}/files/{Uri.EscapeDataString(fileId)}?alt=media"),
            cancellation, HttpCompletionOption.ResponseHeadersRead);
        try
        {
            await using var source = await response.Content.ReadAsStreamAsync(cancellation);
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await source.CopyToAsync(output, cancellation);
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            File.Delete(destination);
            throw new CloudException(CloudFailure.Offline, error.Message, error);
        }
        catch { File.Delete(destination); throw; }
    }

    public async Task DeleteAsync(string fileId, CancellationToken cancellation)
    {
        try { using var _ = await SendAsync(() => new HttpRequestMessage(HttpMethod.Delete, $"{endpoints.DriveUrl}/files/{Uri.EscapeDataString(fileId)}"), cancellation); }
        catch (CloudException error) when (error.Message.Contains("404", StringComparison.Ordinal)) { }
    }

    public async Task DeleteFolderIfEmptyAsync(string folderId, CancellationToken cancellation)
    {
        if ((await QueryAsync($"'{Escape(folderId)}' in parents and trashed=false", cancellation)).Count == 0) await DeleteAsync(folderId, cancellation);
    }

    private async Task<List<DriveFile>> QueryAsync(string query, CancellationToken cancellation)
    {
        var files = new List<DriveFile>();
        string? page = null;
        do
        {
            var url = $"{endpoints.DriveUrl}/files?q={Uri.EscapeDataString(query)}&fields={Uri.EscapeDataString($"nextPageToken,files({Fields})")}" +
                "&orderBy=createdTime%20desc&pageSize=100&spaces=drive" + (page is null ? "" : $"&pageToken={Uri.EscapeDataString(page)}");
            using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), cancellation);
            using var document = JsonDocument.Parse(await Text(response, cancellation));
            foreach (var item in document.RootElement.GetProperty("files").EnumerateArray()) files.Add(Parse(item));
            page = document.RootElement.TryGetProperty("nextPageToken", out var next) ? next.GetString() : null;
        } while (page is not null);
        return files;
    }

    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> create, CancellationToken cancellation,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var request = create();
            if (!request.RequestUri!.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                throw new CloudException(CloudFailure.Other, "Google connections must use HTTPS.");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await accessToken(attempt > 0, cancellation));
            HttpResponseMessage response;
            try { response = await http.SendAsync(request, completion, cancellation); }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw new CloudException(CloudFailure.Offline, "The connection timed out."); }
            catch (HttpRequestException error) { throw new CloudException(CloudFailure.Offline, error.Message, error); }
            catch (IOException error) { throw new CloudException(CloudFailure.Offline, error.Message, error); }
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) { response.Dispose(); continue; }
            if (response.IsSuccessStatusCode) return response;
            var failure = await Failure(response, cancellation);
            response.Dispose();
            throw failure;
        }
    }

    private static async Task<CloudException> Failure(HttpResponseMessage response, CancellationToken cancellation)
    {
        string reason = "";
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
            reason = document.RootElement.GetProperty("error").GetProperty("errors")[0].GetProperty("reason").GetString() ?? "";
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException) { }
        var status = (int)response.StatusCode;
        var kind = status == 401 ? CloudFailure.Auth
            : reason is "storageQuotaExceeded" or "quotaExceeded" or "driveStorageFull" ? CloudFailure.Quota
            : status == 403 && reason is not ("rateLimitExceeded" or "userRateLimitExceeded") ? CloudFailure.Auth
            : status is 408 or 429 || status >= 500 || reason is "rateLimitExceeded" or "userRateLimitExceeded" ? CloudFailure.Transient
            : CloudFailure.Other;
        return new CloudException(kind, $"Google Drive returned {status} {reason}".Trim());
    }

    private static HttpRequestMessage Json(HttpMethod method, string url, object body) => new(method, url)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };

    private static async Task<string> Text(HttpResponseMessage response, CancellationToken cancellation) =>
        await response.Content.ReadAsStringAsync(cancellation);

    private static DriveFile Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Parse(document.RootElement);
    }

    private static DriveFile Parse(JsonElement item)
    {
        var properties = new Dictionary<string, string>();
        if (item.TryGetProperty("appProperties", out var app))
            foreach (var property in app.EnumerateObject()) properties[property.Name] = property.Value.GetString() ?? "";
        long size = item.TryGetProperty("size", out var s) && long.TryParse(s.GetString(), out var parsed) ? parsed : 0;
        var created = item.TryGetProperty("createdTime", out var c) && DateTimeOffset.TryParse(c.GetString(), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var time) ? time : DateTimeOffset.MinValue;
        var parent = item.TryGetProperty("parents", out var parents) && parents.GetArrayLength() > 0 ? parents[0].GetString() : null;
        return new DriveFile(item.GetProperty("id").GetString()!, item.GetProperty("name").GetString()!, size, created, properties, parent);
    }

    private static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);
}
