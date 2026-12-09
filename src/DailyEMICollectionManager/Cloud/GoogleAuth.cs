using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DailyEMICollectionManager;

internal enum CloudFailure { Offline, Auth, Quota, Transient, Other }

internal sealed class CloudException(CloudFailure kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public CloudFailure Kind { get; } = kind;
}

internal sealed record GoogleEndpoints(string AuthUrl, string TokenUrl, string RevokeUrl, string DriveUrl, string UploadUrl)
{
    public static GoogleEndpoints Production { get; } = new("https://accounts.google.com/o/oauth2/v2/auth",
        "https://oauth2.googleapis.com/token", "https://oauth2.googleapis.com/revoke",
        "https://www.googleapis.com/drive/v3", "https://www.googleapis.com/upload/drive/v3");
}

/// <summary>
/// The release can ship the OAuth client of the Google Cloud project that owns this app.
/// Existing installations may still have a manually provisioned Desktop app client.
/// A desktop client's "secret" is not confidential; the user's Google password is never seen by this app.
/// </summary>
internal sealed record GoogleClientConfig(string ClientId, string ClientSecret)
{
    public const string FileName = "google-client.json";

    public static GoogleClientConfig? Load(params string[] folders)
    {
        foreach (var folder in folders)
            if (LoadFile(Path.Combine(folder, FileName)) is { } client) return client;
        return null;
    }

    public static GoogleClientConfig? LoadFile(string path)
    {
        {
            try
            {
                if (!File.Exists(path)) return null;
                using var document = JsonDocument.Parse(File.ReadAllBytes(path));
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("web", out _)) return null;
                if (root.TryGetProperty("installed", out var inner)) root = inner;
                if (root.ValueKind != JsonValueKind.Object) return null;
                var id = root.TryGetProperty("client_id", out var a) ? a.GetString() : null;
                var secret = root.TryGetProperty("client_secret", out var b) ? b.GetString() : null;
                if (!string.IsNullOrWhiteSpace(id)) return new GoogleClientConfig(id!, secret ?? "");
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { }
        }
        return null;
    }
}

/// <summary>Google OAuth 2.0 for installed apps: system browser, loopback redirect and PKCE.</summary>
internal sealed class GoogleAuth(HttpClient http, GoogleEndpoints endpoints, GoogleClientConfig client, Func<DateTimeOffset>? clock = null)
{
    // drive.file only lets the app see files it created itself, not the rest of the user's Drive.
    private const string Scopes = "openid email https://www.googleapis.com/auth/drive.file";
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Dictionary<string, (string Access, DateTimeOffset Expires)> cache = [];
    private readonly object gate = new();

    public GoogleEndpoints Endpoints => endpoints;

    public async Task<GoogleToken> SignInAsync(Func<Uri, Task> openBrowser, CancellationToken cancellation)
    {
        Require(endpoints.AuthUrl);
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(24));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
            var url = $"{endpoints.AuthUrl}?client_id={Uri.EscapeDataString(client.ClientId)}&redirect_uri={Uri.EscapeDataString(redirect)}" +
                $"&response_type=code&scope={Uri.EscapeDataString(Scopes)}&code_challenge={challenge}&code_challenge_method=S256" +
                $"&state={state}&access_type=offline&prompt=select_account%20consent";
            await openBrowser(new Uri(url));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            string code;
            try { code = await WaitForCodeAsync(listener, state, timeout.Token); }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw new CloudException(CloudFailure.Other, "Google sign-in was not finished in time. Try again.");
            }
            return await ExchangeAsync(code, verifier, redirect, cancellation);
        }
        finally { listener.Stop(); }
    }

    private async Task<GoogleToken> ExchangeAsync(string code, string verifier, string redirect, CancellationToken cancellation)
    {
        Require(endpoints.TokenUrl);
        using var document = await PostFormAsync(endpoints.TokenUrl, new Dictionary<string, string>
        {
            ["code"] = code, ["client_id"] = client.ClientId, ["client_secret"] = client.ClientSecret, ["code_verifier"] = verifier,
            ["grant_type"] = "authorization_code", ["redirect_uri"] = redirect
        }, cancellation);
        var root = document.RootElement;
        var refresh = root.TryGetProperty("refresh_token", out var r) ? r.GetString() : null;
        if (string.IsNullOrEmpty(refresh))
            throw new CloudException(CloudFailure.Auth, "Google did not allow offline access. Remove this app at myaccount.google.com/permissions and try again.");
        var token = new GoogleToken(refresh, EmailFrom(root.TryGetProperty("id_token", out var i) ? i.GetString() : null));
        if (root.TryGetProperty("access_token", out var a) && a.GetString() is { } access)
            lock (gate) cache[refresh] = (access, now().AddSeconds((root.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 3600) - 60));
        return token;
    }

    public async Task<string> AccessTokenAsync(GoogleToken token, bool force, CancellationToken cancellation)
    {
        lock (gate)
            if (!force && cache.TryGetValue(token.RefreshToken, out var cached) && cached.Expires > now()) return cached.Access;
        Require(endpoints.TokenUrl);
        using var document = await PostFormAsync(endpoints.TokenUrl, new Dictionary<string, string>
        {
            ["refresh_token"] = token.RefreshToken, ["client_id"] = client.ClientId, ["client_secret"] = client.ClientSecret,
            ["grant_type"] = "refresh_token"
        }, cancellation);
        var access = document.RootElement.GetProperty("access_token").GetString()!;
        int seconds = document.RootElement.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 3600;
        lock (gate) cache[token.RefreshToken] = (access, now().AddSeconds(seconds - 60));
        return access;
    }

    public async Task RevokeAsync(GoogleToken token, CancellationToken cancellation)
    {
        lock (gate) cache.Remove(token.RefreshToken);
        try
        {
            Require(endpoints.RevokeUrl);
            using var _ = await PostFormAsync(endpoints.RevokeUrl, new Dictionary<string, string> { ["token"] = token.RefreshToken }, cancellation);
        }
        catch (CloudException) { /* Disconnecting must work offline too; the token is deleted locally either way. */ }
    }

    private async Task<JsonDocument> PostFormAsync(string url, Dictionary<string, string> form, CancellationToken cancellation)
    {
        HttpResponseMessage response;
        try { response = await http.PostAsync(url, new FormUrlEncodedContent(form), cancellation); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw new CloudException(CloudFailure.Offline, "Timed out."); }
        catch (HttpRequestException error) { throw new CloudException(CloudFailure.Offline, error.Message, error); }
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellation);
            if (!response.IsSuccessStatusCode)
            {
                bool invalid = body.Contains("invalid_grant", StringComparison.Ordinal) || body.Contains("invalid_client", StringComparison.Ordinal)
                    || response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest;
                throw new CloudException(invalid ? CloudFailure.Auth : (int)response.StatusCode >= 500 ? CloudFailure.Transient : CloudFailure.Other,
                    $"Google returned {(int)response.StatusCode}.");
            }
            try { return JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body); }
            catch (JsonException error) { throw new CloudException(CloudFailure.Transient, "Google sent an unreadable answer.", error); }
        }
    }

    private static async Task<string> WaitForCodeAsync(TcpListener listener, string state, CancellationToken cancellation)
    {
        while (true)
        {
            using var connection = await listener.AcceptTcpClientAsync(cancellation);
            connection.ReceiveTimeout = connection.SendTimeout = 10_000;
            using var stream = connection.GetStream();
            var request = new StringBuilder();
            var buffer = new byte[2048];
            try
            {
                while (request.Length < 8192 && !request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    int read = await stream.ReadAsync(buffer, cancellation);
                    if (read == 0) break;
                    request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }
            }
            catch (IOException) { continue; }
            var line = request.ToString().Split('\n')[0].Trim().Split(' ');
            if (line.Length < 2 || line[0] != "GET" || !line[1].StartsWith("/?", StringComparison.Ordinal))
            {
                await Reply(stream, 404, "Not found.", cancellation);
                continue;
            }
            var query = line[1][2..].Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
                .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => p.Length > 1 ? Uri.UnescapeDataString(p[1].Replace('+', ' ')) : "");
            if (query.GetValueOrDefault("state") != state)
            {
                await Reply(stream, 400, "This sign-in link does not belong to this window.", cancellation);
                continue;
            }
            if (query.ContainsKey("error"))
            {
                await Reply(stream, 200, "Google sign-in was cancelled. You can close this tab and return to Daily EMI Collection Manager.", cancellation);
                throw new CloudException(CloudFailure.Auth, "Google sign-in was cancelled.");
            }
            if (query.GetValueOrDefault("code") is { Length: > 0 } code)
            {
                await Reply(stream, 200, "Google sign-in finished. You can close this tab and return to Daily EMI Collection Manager.", cancellation);
                return code;
            }
            await Reply(stream, 400, "Missing sign-in code.", cancellation);
        }
    }

    private static async Task Reply(Stream stream, int status, string message, CancellationToken cancellation)
    {
        var body = Encoding.UTF8.GetBytes($"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>Daily EMI Collection Manager</title></head>" +
            $"<body style=\"font-family:Segoe UI,sans-serif;margin:48px\"><h2>Daily EMI Collection Manager</h2><p>{WebUtility.HtmlEncode(message)}</p></body></html>");
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nContent-Type: text/html; charset=utf-8\r\n" +
            $"Content-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
        try
        {
            await stream.WriteAsync(head, cancellation);
            await stream.WriteAsync(body, cancellation);
            await stream.FlushAsync(cancellation);
        }
        catch (IOException) { }
    }

    private static string EmailFrom(string? idToken)
    {
        try
        {
            var payload = (idToken ?? "").Split('.')[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var document = JsonDocument.Parse(Convert.FromBase64String(payload));
            return document.RootElement.TryGetProperty("email", out var email) ? email.GetString() ?? "" : "";
        }
        catch (Exception error) when (error is FormatException or JsonException or IndexOutOfRangeException) { return ""; }
    }

    private void Require(string url)
    {
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            throw new CloudException(CloudFailure.Other, "Google connections must use HTTPS.");
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
