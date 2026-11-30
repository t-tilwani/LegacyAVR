using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LegacyAVR.UI.Services;

/// <summary>Result of an update check (shown in Engine Settings).</summary>
/// <param name="Ok">The check itself worked (false: no internet, repository not reachable, ...).</param>
/// <param name="UpdateAvailable">A newer release than this one is published.</param>
/// <param name="Message">One line for the user.</param>
/// <param name="Url">The release page to open (null: the releases list).</param>
public sealed record UpdateCheckResult(bool Ok, bool UpdateAvailable, string Message, string? Url);

/// <summary>
/// v1.7.0: asks GitHub whether a newer LegacyAVR release exists. Only on request, or at start-up when
/// the user switched that on. Nothing is downloaded or installed: the user opens the release page.
/// The request sends no personal data (only the program name and version as the User-Agent, which
/// GitHub requires).
/// </summary>
public static class UpdateChecker
{
    public const string LatestReleaseApi = "https://api.github.com/repos/T-Tilwani/LegacyAVR/releases/latest";
    public const string ReleasesPage = "https://github.com/T-Tilwani/LegacyAVR/releases";

    /// <summary>This program's version (Major.Minor.Build of the assembly, i.e. the csproj Version).</summary>
    public static Version CurrentVersion
    {
        get
        {
            var v = typeof(UpdateChecker).Assembly.GetName().Version ?? new Version(0, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    /// <summary>"v1.7.0", "1.7.0", "LegacyAVR v1.7" -> 1.7.0; null if there is no version in it.</summary>
    public static Version? ParseVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        int start = -1;
        for (int i = 0; i < tag.Length; i++)
            if (char.IsDigit(tag[i])) { start = i; break; }
        if (start < 0) return null;
        int end = start;
        while (end < tag.Length && (char.IsDigit(tag[end]) || tag[end] == '.')) end++;
        var parts = tag[start..end].Trim('.').Split('.');
        if (parts.Length is < 1 or > 4) return null;
        int[] n = new int[3];
        for (int i = 0; i < Math.Min(3, parts.Length); i++)
            if (!int.TryParse(parts[i], out n[i])) return null;
        return new Version(n[0], n[1], n[2]);
    }

    /// <summary>Reads GitHub's "latest release" JSON: version (from tag_name) and page (html_url).
    /// Null when it is not a usable release (draft, pre-release, no version).</summary>
    public static (Version Version, string Url, string Tag)? ParseLatest(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return null;
            if (root.TryGetProperty("prerelease", out var pr) && pr.ValueKind == JsonValueKind.True) return null;
            var tag = root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var version = ParseVersion(tag);
            if (version is null || tag is null) return null;
            var url = root.TryGetProperty("html_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            if (url is null || !url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) url = ReleasesPage;
            return (version, url, tag);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The message for a parsed release compared with <paramref name="current"/>.</summary>
    public static UpdateCheckResult Evaluate((Version Version, string Url, string Tag)? latest, Version current)
    {
        if (latest is not { } l) return new(false, false, "No published release was found.", ReleasesPage);
        return l.Version > current
            ? new(true, true, $"LegacyAVR {l.Version.ToString(3)} is available (you have {current.ToString(3)}). Open the release page to download it.", l.Url)
            : new(true, false, $"You have the latest version ({current.ToString(3)}).", l.Url);
    }

    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken cancel = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("LegacyAVR", CurrentVersion.ToString(3)));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var resp = await http.SendAsync(req, cancel).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound)
                return new(false, false, "No published release was found (the repository may be private).", ReleasesPage);
            if (!resp.IsSuccessStatusCode)
                return new(false, false, $"The update check failed: GitHub answered {(int)resp.StatusCode} {resp.ReasonPhrase}.", ReleasesPage);
            var json = await resp.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
            return Evaluate(ParseLatest(json), CurrentVersion);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return new(false, false, "The update check failed: no connection to GitHub (" + ex.Message + ").", ReleasesPage);
        }
    }
}
