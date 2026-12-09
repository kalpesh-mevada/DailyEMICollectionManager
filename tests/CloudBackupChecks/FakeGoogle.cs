using DailyEMICollectionManager;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

/// <summary>An in-memory stand-in for Google's OAuth and Drive v3 endpoints, with switches for the failures the checks need.</summary>
sealed class FakeGoogle : HttpMessageHandler
{
    public static readonly GoogleEndpoints Endpoints = new("https://accounts.fake/auth", "https://oauth.fake/token", "https://oauth.fake/revoke",
        "https://drive.fake/drive/v3", "https://drive.fake/upload/drive/v3");

    public sealed class Node
    {
        public required string Id, Name;
        public string Owner = "owner@example.test";
        public bool IsFolder;
        public string? Parent;
        public Dictionary<string, string> Props = [];
        public DateTimeOffset Created;
        public byte[] Content = [];
    }

    public readonly Dictionary<string, Node> Nodes = [];
    public readonly List<string> Requests = [];
    public bool Offline, LoseNextUploadResponse, RevokeRefreshToken;
    public TaskCompletionSource? UploadGate;
    public int SessionsStarted, RevokeCalls, TokenRefreshes;
    public string Email = "owner@example.test";
    private readonly Dictionary<string, string> validAccess = [];
    private readonly Dictionary<string, string> refreshAccounts = [];
    private string challenge = "";
    private int counter = 1;
    private readonly Dictionary<string, (string Owner, JsonElement Metadata)> sessions = [];

    public IEnumerable<Node> Files => Nodes.Values.Where(n => !n.IsFolder);
    public IEnumerable<Node> Folders => Nodes.Values.Where(n => n.IsFolder);

    public Task OpenBrowser(Uri url)
    {
        var query = HttpUtility.ParseQueryString(url.Query);
        if (query["code_challenge_method"] != "S256" || query["response_type"] != "code" || query["access_type"] != "offline")
            throw new InvalidOperationException("The sign-in request must use PKCE, code flow and offline access.");
        if (!(query["scope"] ?? "").Contains("auth/drive.file") || (query["scope"] ?? "").Contains("auth/drive "))
            throw new InvalidOperationException("The app must only ask for the drive.file scope.");
        challenge = query["code_challenge"]!;
        var redirect = query["redirect_uri"]!;
        var state = query["state"]!;
        _ = Task.Run(async () =>
        {
            using var browser = new HttpClient();
            await browser.GetAsync($"{redirect}?code=good-code&state={Uri.EscapeDataString(state)}");
        });
        return Task.CompletedTask;
    }

    public void ExpireAccessTokens() => validAccess.Clear();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        Requests.Add($"{request.Method} {request.RequestUri}");
        if (Offline) throw new HttpRequestException("No such host is known.");
        var uri = request.RequestUri!;
        if (uri.Host == "oauth.fake") return await OAuth(request, uri);
        if (uri.AbsolutePath.Contains("permissions", StringComparison.OrdinalIgnoreCase)) return Reply(HttpStatusCode.InternalServerError, "{}");
        var token = request.Headers.Authorization?.Parameter ?? "";
        if (!validAccess.TryGetValue(token, out var owner)) return Error(HttpStatusCode.Unauthorized, "authError");
        var path = uri.AbsolutePath;
        var query = HttpUtility.ParseQueryString(uri.Query);
        if (request.Method == HttpMethod.Get && path == "/drive/v3/files")
        {
            var matches = Match(query["q"] ?? "", owner).OrderByDescending(n => n.Created).ToList();
            return Reply(HttpStatusCode.OK, JsonSerializer.Serialize(new { files = matches.Select(Describe).ToList() }));
        }
        if (request.Method == HttpMethod.Post && path == "/drive/v3/files")
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellation));
            var folder = Add(owner, body.RootElement.GetProperty("name").GetString()!, true, ParentOf(body.RootElement), [], []);
            return Reply(HttpStatusCode.OK, JsonSerializer.Serialize(Describe(folder)));
        }
        if (request.Method == HttpMethod.Post && path == "/upload/drive/v3/files")
        {
            SessionsStarted++;
            var id = "session-" + counter++;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellation));
            var parent = ParentOf(body.RootElement);
            if (parent is not null && (!Nodes.TryGetValue(parent, out var folder) || folder.Owner != owner))
                return Error(HttpStatusCode.NotFound, "notFound");
            sessions[id] = (owner, body.RootElement.Clone());
            var response = Reply(HttpStatusCode.OK, "{}");
            response.Headers.Location = new Uri($"https://drive.fake/upload/session/{id}");
            return response;
        }
        if (request.Method == HttpMethod.Put && path.StartsWith("/upload/session/", StringComparison.Ordinal))
        {
            if (!sessions.TryGetValue(path["/upload/session/".Length..], out var session) || session.Owner != owner)
                return Error(HttpStatusCode.NotFound, "notFound");
            var meta = session.Metadata;
            var content = await request.Content!.ReadAsByteArrayAsync(cancellation);
            if (UploadGate is not null) await UploadGate.Task.WaitAsync(cancellation);
            var props = meta.TryGetProperty("appProperties", out var p) ? p.EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetString()!) : [];
            var file = Add(owner, meta.GetProperty("name").GetString()!, false, ParentOf(meta), props, content);
            if (LoseNextUploadResponse)
            {
                LoseNextUploadResponse = false;
                throw new HttpRequestException("The connection was lost after Google stored the file.");
            }
            return Reply(HttpStatusCode.OK, JsonSerializer.Serialize(Describe(file)));
        }
        if (path.StartsWith("/drive/v3/files/", StringComparison.Ordinal))
        {
            var id = path["/drive/v3/files/".Length..];
            if (!Nodes.TryGetValue(id, out var node) || node.Owner != owner) return Error(HttpStatusCode.NotFound, "notFound");
            if (request.Method == HttpMethod.Delete)
            {
                Nodes.Remove(id);
                return Reply(HttpStatusCode.NoContent, "");
            }
            if (request.Method == HttpMethod.Get && query["alt"] == "media")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(node.Content) };
        }
        return Error(HttpStatusCode.BadRequest, "invalid");
    }

    private async Task<HttpResponseMessage> OAuth(HttpRequestMessage request, Uri uri)
    {
        var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync());
        if (uri.AbsolutePath == "/revoke")
        {
            RevokeCalls++;
            return Reply(HttpStatusCode.OK, "{}");
        }
        if (form["client_id"] != "client-id" || form["client_secret"] != "client-secret")
            return Reply(HttpStatusCode.Unauthorized, """{"error":"invalid_client"}""");
        if (form["grant_type"] == "authorization_code")
        {
            var verifier = form["code_verifier"] ?? "";
            var expected = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            if (form["code"] != "good-code" || expected != challenge) return Reply(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""");
            var refresh = "rt-secret-" + counter++;
            refreshAccounts[refresh] = Email;
            return Reply(HttpStatusCode.OK, JsonSerializer.Serialize(new { access_token = NewAccess(Email), refresh_token = refresh, expires_in = 3600, id_token = IdToken() }));
        }
        if (form["grant_type"] == "refresh_token")
        {
            if (RevokeRefreshToken || !refreshAccounts.TryGetValue(form["refresh_token"] ?? "", out var owner))
                return Reply(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""");
            TokenRefreshes++;
            return Reply(HttpStatusCode.OK, JsonSerializer.Serialize(new { access_token = NewAccess(owner), expires_in = 3600 }));
        }
        return Reply(HttpStatusCode.BadRequest, "{}");
    }

    private string NewAccess(string owner)
    {
        var token = "at-" + counter++;
        validAccess.Add(token, owner);
        return token;
    }

    private string IdToken()
    {
        static string Part(object value) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{Part(new { alg = "none" })}.{Part(new { email = Email })}.sig";
    }

    private static string? ParentOf(JsonElement element) =>
        element.TryGetProperty("parents", out var parents) && parents.GetArrayLength() > 0 ? parents[0].GetString() : null;

    private Node Add(string owner, string name, bool folder, string? parent, Dictionary<string, string> props, byte[] content)
    {
        var node = new Node { Id = "id-" + counter++, Owner = owner, Name = name, IsFolder = folder, Parent = parent, Props = props, Content = content,
            Created = DateTimeOffset.UtcNow.AddMilliseconds(counter) };
        Nodes[node.Id] = node;
        return node;
    }

    private IEnumerable<Node> Match(string q, string owner)
    {
        IEnumerable<Node> items = Nodes.Values.Where(node => node.Owner == owner);
        if (q.Contains("mimeType!='application/vnd.google-apps.folder'", StringComparison.Ordinal)) items = items.Where(n => !n.IsFolder);
        else if (q.Contains("mimeType='application/vnd.google-apps.folder'", StringComparison.Ordinal)) items = items.Where(n => n.IsFolder);
        var name = Regex.Match(q, @"(?<![A-Za-z])name='((?:[^'\\]|\\.)*)'");
        if (name.Success)
        {
            var wanted = Regex.Replace(name.Groups[1].Value, @"\\(.)", "$1");
            items = items.Where(n => n.Name == wanted);
        }
        var parent = Regex.Match(q, @"'((?:[^'\\]|\\.)*)' in parents");
        if (parent.Success)
        {
            var wanted = Regex.Replace(parent.Groups[1].Value, @"\\(.)", "$1");
            items = items.Where(n => n.Parent == (wanted == "root" ? null : wanted));
        }
        if (q.Contains("appProperties has", StringComparison.Ordinal))
            items = items.Where(n => n.Props.GetValueOrDefault("demi") == "backup");
        return items.ToList();
    }

    private static object Describe(Node node) => node.IsFolder
        ? new { id = node.Id, name = node.Name, createdTime = node.Created.ToString("O"), parents = node.Parent is null ? Array.Empty<string>() : [node.Parent] }
        : (object)new { id = node.Id, name = node.Name, size = node.Content.Length.ToString(), createdTime = node.Created.ToString("O"),
            appProperties = node.Props, parents = node.Parent is null ? Array.Empty<string>() : [node.Parent] };

    private static HttpResponseMessage Reply(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Error(HttpStatusCode status, string reason) =>
        Reply(status, JsonSerializer.Serialize(new { error = new { code = (int)status, errors = new[] { new { reason } } } }));
}
