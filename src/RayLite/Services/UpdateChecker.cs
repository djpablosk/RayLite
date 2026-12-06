using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace RayLite.Services;

public enum UpdateState { UpToDate, Newer, Failed }

public sealed record UpdateCheckResult(
    UpdateState State,
    string CurrentVersion,
    string? LatestVersion,
    string? ReleaseUrl,
    string? Error);

/// <summary>
/// On-demand check against the GitHub Releases API. Only runs when the user asks (Settings button or tray menu);
/// there are no background timers and the HttpClient is disposed right after the request.
/// </summary>
internal static class UpdateChecker
{
    private const string Owner = "Smrzo";
    private const string Repo = "RayLite";
    private const string LatestApi = "https://api.github.com/repos/" + Owner + "/" + Repo + "/releases/latest";
    private const string ReleasesPage = "https://github.com/" + Owner + "/" + Repo + "/releases/latest";

    public static Version CurrentVersion
        => Normalize(typeof(UpdateChecker).Assembly.GetName().Version ?? new Version(0, 0, 0));

    public static string CurrentVersionText => "RayLite v" + FormatVersion(CurrentVersion);

    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        string current = FormatVersion(CurrentVersion);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("RayLite/" + current);
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

            using HttpResponseMessage response = await http.GetAsync(LatestApi, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return Failed(current, "no published release was found on GitHub yet.");
            response.EnsureSuccessStatusCode();

            await using Stream stream = await response.Content.ReadAsStreamAsync(ct);
            using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            JsonElement root = document.RootElement;

            string tag = root.GetProperty("tag_name").GetString() ?? string.Empty;

            string url = ReleasesPage;
            if (root.TryGetProperty("html_url", out JsonElement htmlUrl) &&
                htmlUrl.ValueKind == JsonValueKind.String &&
                htmlUrl.GetString() is string link)
            {
                url = link;
            }

            if (!TryParseTag(tag, out Version latest))
                return Failed(current, $"unrecognized release tag \"{tag}\".");

            return new UpdateCheckResult(
                latest > CurrentVersion ? UpdateState.Newer : UpdateState.UpToDate,
                current,
                FormatVersion(latest),
                url,
                null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
                                       or KeyNotFoundException or InvalidOperationException or IOException)
        {
            string reason = ex is TaskCanceledException ? "the request timed out." : ex.Message;
            return Failed(current, reason);
        }
    }

    private static UpdateCheckResult Failed(string current, string error)
        => new(UpdateState.Failed, current, null, null, error);

    /// <summary>Accepts tags such as "v1.3.0", "1.3", or "v1.3.0-beta".</summary>
    private static bool TryParseTag(string tag, out Version version)
    {
        string text = tag.Trim().TrimStart('v', 'V');
        int cut = text.IndexOfAny(new[] { '-', '+' });
        if (cut >= 0) text = text[..cut];

        if (Version.TryParse(text, out Version? parsed))
        {
            version = Normalize(parsed);
            return true;
        }

        version = new Version(0, 0, 0);
        return false;
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    private static string FormatVersion(Version v) => $"{v.Major}.{v.Minor}.{v.Build}";
}
