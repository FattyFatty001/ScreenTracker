using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LucasScreentime.Settings;
using Timer = System.Threading.Timer;

namespace LucasScreentime.Logging;

public sealed class GitHubLogUploader : IDisposable
{
    private readonly AppSettings _settings;
    private Timer? _timer;
    private static readonly HttpClient _http = new();

    public event Action<Exception>? OnError;
    public event Action? OnSuccess;

    public GitHubLogUploader(AppSettings settings) => _settings = settings;

    public void Start(int intervalMinutes)
    {
        var interval = TimeSpan.FromMinutes(Math.Max(1, intervalMinutes));
        _timer = new Timer(async _ => await UploadAsync(), null, TimeSpan.FromSeconds(30), interval);
    }

    public async Task UploadAsync()
    {
        var repo = _settings.EffectiveLogRepo;
        if (string.IsNullOrWhiteSpace(_settings.GitHubPat) || string.IsNullOrWhiteSpace(repo))
            return;

        try
        {
            var today = DateTime.Now.Date;

            // Yesterday first: whatever was logged between its last upload and
            // midnight (or shutdown) would otherwise never leave this PC.
            await UploadDayAsync(repo, today.AddDays(-1));
            await UploadDayAsync(repo, today);
            OnSuccess?.Invoke();
        }
        catch (Exception ex)
        {
            OnError?.Invoke(ex);
        }
    }

    private async Task UploadDayAsync(string repo, DateTime date)
    {
        var logPath = AppLogger.GetLogPathForDate(date);
        if (!File.Exists(logPath)) return;

        var content = AppLogger.ReadAllBytesShared(logPath);
        var repoPath = $"logs/{date:yyyy-MM-dd}.log";

        // Each upload is a commit, so skip it when GitHub already has these exact
        // bytes. Successful uploads are deliberately not logged: the log line
        // itself would change the file and force another commit every cycle.
        var remoteSha = await GetFileShaAsync(repo, repoPath);
        if (remoteSha == GitBlobSha(content)) return;

        await PutFileAsync(repo, repoPath, Convert.ToBase64String(content), remoteSha);
    }

    /// <summary>The SHA GitHub reports for a file: SHA-1 over "blob {length}\0" + content.</summary>
    private static string GitBlobSha(byte[] content)
    {
        var header = Encoding.ASCII.GetBytes($"blob {content.Length}\0");
        var blob = new byte[header.Length + content.Length];
        Buffer.BlockCopy(header, 0, blob, 0, header.Length);
        Buffer.BlockCopy(content, 0, blob, header.Length, content.Length);
        return Convert.ToHexString(SHA1.HashData(blob)).ToLowerInvariant();
    }

    private async Task<string?> GetFileShaAsync(string repo, string path)
    {
        using var req = BuildRequest(HttpMethod.Get, repo, path);
        using var resp = await _http.SendAsync(req);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("sha").GetString();
    }

    private async Task PutFileAsync(string repo, string path, string base64Content, string? sha)
    {
        var body = new Dictionary<string, object?>
        {
            ["message"] = $"log update {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC",
            ["content"] = base64Content,
        };
        if (sha != null) body["sha"] = sha;

        using var req = BuildRequest(HttpMethod.Put, repo, path);
        req.Content = new StringContent(
            JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
    }

    private HttpRequestMessage BuildRequest(HttpMethod method, string repo, string path)
    {
        var req = new HttpRequestMessage(method,
            $"https://api.github.com/repos/{repo}/contents/{path}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.GitHubPat);
        req.Headers.UserAgent.Add(new ProductInfoHeaderValue("LucasScreentime", "1.0"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return req;
    }

    public void Dispose() => _timer?.Dispose();
}
