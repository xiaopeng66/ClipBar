using ClipBar.App.Localization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClipBar.Core.Security;

namespace ClipBar.App.Services;

/// <summary>Result of one update check. Failures are values, never exceptions, so the tray
/// command can report them without a crash dialog.</summary>
public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    Failed,
}

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string CurrentVersion,
    string? LatestVersion = null,
    string? DownloadUrl = null,
    string? ReleaseUrl = null,
    string? Error = null);

/// <summary>
/// Reads the release metadata the official site publishes at /release.json. The site is updated
/// as part of every release and is not subject to GitHub's anonymous API rate limit; the payload
/// also carries the exact installer and portable URLs. ClipBar only reads metadata — the
/// installer is never downloaded or executed here. The caller opens the chosen URL through
/// <see cref="SafeUrl"/> in the shell.
/// </summary>
public sealed class UpdateService
{
    public const string ReleaseFeedUrl = "https://clipbar.us.ci/release.json";

    private const string ReleasePageBase = "https://github.com/xiaopeng66/ClipBar/releases/";
    private const int MaxMetadataBytes = 64 * 1024;
    private static readonly TimeSpan MaximumCheckDuration = TimeSpan.FromSeconds(8);

    private static readonly HttpClient SharedClient = CreateClient();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _client;
    private readonly Func<string> _currentVersion;

    public UpdateService(HttpClient? client = null, Func<string>? currentVersion = null)
    {
        _client = client ?? SharedClient;
        _currentVersion = currentVersion ?? DefaultCurrentVersion;
    }

    /// <summary>Checks the official release feed. Network, HTTP and JSON errors become
    /// <see cref="UpdateCheckStatus.Failed"/> results instead of throwing.</summary>
    public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        var current = Normalize(_currentVersion());
        if (!TryParse(current, out var currentVersion))
        {
            return Failed(current, L.Get("Update.CurrentVersionInvalid"));
        }

        // ResponseHeadersRead makes HttpClient.Timeout stop at the headers. Keep one deadline
        // for headers AND the complete body, honoring a shorter timeout on an injected client.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var clientTimeout = _client.Timeout;
        deadline.CancelAfter(clientTimeout != Timeout.InfiniteTimeSpan && clientTimeout < MaximumCheckDuration
            ? clientTimeout
            : MaximumCheckDuration);
        var checkToken = deadline.Token;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ReleaseFeedUrl);
            request.Headers.UserAgent.ParseAdd("ClipBar/" + current);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await _client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, checkToken)
                .ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri is { } responseUri
                && (!responseUri.IsAbsoluteUri || !string.Equals(responseUri.AbsoluteUri, ReleaseFeedUrl, StringComparison.Ordinal)))
            {
                return Failed(current, L.Get("Update.ServerUnavailable"));
            }

            if (!response.IsSuccessStatusCode)
            {
                return Failed(current, response.StatusCode == HttpStatusCode.Forbidden
                    ? L.Get("Update.ServerUnavailable")
                    : L.Format("Update.ServerStatus", (int)response.StatusCode));
            }

            if (response.Content.Headers.ContentLength > MaxMetadataBytes)
            {
                return Failed(current, L.Get("Update.MetadataTooLarge"));
            }

            await using var stream = await response.Content
                .ReadAsStreamAsync(checkToken)
                .ConfigureAwait(false);
            // Never trust Content-Length (it may be absent or understated). Read at most the
            // byte budget plus one sentinel byte, including unknown JSON fields and whitespace.
            var bytes = new byte[MaxMetadataBytes + 1];
            var total = 0;
            while (true)
            {
                var read = await stream.ReadAsync(bytes.AsMemory(total), checkToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > MaxMetadataBytes)
                {
                    return Failed(current, L.Get("Update.MetadataTooLarge"));
                }
            }

            checkToken.ThrowIfCancellationRequested();
            var feed = JsonSerializer.Deserialize<ReleaseFeed>(bytes.AsSpan(0, total), JsonOptions);
            checkToken.ThrowIfCancellationRequested();
            if (feed is null || string.IsNullOrWhiteSpace(feed.Version))
            {
                return Failed(current, L.Get("Update.Incomplete"));
            }

            var latest = Normalize(feed.Version);
            var expectedTag = "v" + latest;
            if (!TryParse(latest, out var latestVersion)
                || (feed.Tag is not null && !string.Equals(feed.Tag, expectedTag, StringComparison.Ordinal)))
            {
                return Failed(current, L.Get("Update.LatestVersionInvalid"));
            }

            if (latestVersion <= currentVersion)
            {
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate, current, latest);
            }

            var releaseUrl = ReleasePageBase + "tag/" + expectedTag;
            var downloadBase = ReleasePageBase + "download/" + expectedTag + "/";
            var download = FindSafeAsset(feed, "installer", downloadBase + $"ClipBar-Setup-{latest}.exe")
                ?? FindSafeAsset(feed, "standard", downloadBase + "ClipBar-win-x64.exe")
                ?? releaseUrl;

            return new UpdateCheckResult(
                UpdateCheckStatus.UpdateAvailable,
                current,
                latest,
                download,
                releaseUrl);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed(current, L.Get("Update.Timeout"));
        }
        catch (HttpRequestException ex)
        {
            return Failed(current, L.Format("Update.NetworkError", ex.Message));
        }
        catch (IOException ex)
        {
            return Failed(current, L.Format("Update.NetworkError", ex.Message));
        }
        catch (JsonException)
        {
            return Failed(current, L.Get("Update.InvalidJson"));
        }
    }

    private static string? FindSafeAsset(ReleaseFeed feed, string key, string expectedUrl)
        => feed.Assets?.Any(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)
            && string.Equals(pair.Value?.Url, expectedUrl, StringComparison.Ordinal)) == true
            ? expectedUrl : null;

    private static UpdateCheckResult Failed(string current, string error)
        => new(UpdateCheckStatus.Failed, current, Error: error);

    private static string DefaultCurrentVersion()
        => typeof(UpdateService).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private static string Normalize(string value)
    {
        var normalized = (value ?? string.Empty).Trim();
        return normalized.StartsWith("v", StringComparison.OrdinalIgnoreCase)
            ? normalized[1..]
            : normalized;
    }

    /// <summary>Accepts only a stable three-component version.</summary>
    private static bool TryParse(string value, out Version version)
    {
        if (Version.TryParse(value, out var parsed) && parsed.Build >= 0 && parsed.Revision < 0
            && string.Equals(parsed.ToString(), value, StringComparison.Ordinal))
        {
            version = parsed;
            return true;
        }

        version = new Version(0, 0, 0);
        return false;
    }

    private static HttpClient CreateClient() => new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = MaximumCheckDuration,
    };

    private sealed class ReleaseFeed
    {
        [JsonPropertyName("version")]
        public string? Version { get; set; }

        [JsonPropertyName("tag")]
        public string? Tag { get; set; }

        [JsonPropertyName("assets")]
        public Dictionary<string, ReleaseAsset>? Assets { get; set; }
    }

    private sealed class ReleaseAsset
    {
        [JsonPropertyName("url")]
        public string? Url { get; set; }
    }
}
