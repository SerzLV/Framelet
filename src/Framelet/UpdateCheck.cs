using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace Framelet;

/// <summary>Asks GitHub for the latest Framelet release. Only the request itself is sent: no screenshots, settings or identifiers.</summary>
internal static partial class UpdateCheck
{
    internal const string ReleasesPage = "https://github.com/SerzLV/Framelet/releases/latest";
    private const string LatestRelease = "https://api.github.com/repos/SerzLV/Framelet/releases/latest";
    private const int MaxResponseBytes = 1 << 20;

    internal static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan Interval = TimeSpan.FromDays(1);
    internal static Version Current { get; } = Normalize(typeof(UpdateCheck).Assembly.GetName().Version ?? new Version(0, 0));

    private static readonly HttpClient Client = CreateClient();

    /// <summary>Returns the newer release, or null when this copy is up to date.</summary>
    internal static async Task<UpdatePackage?> FindNewerAsync(CancellationToken cancel = default)
    {
        using var response = await Client.GetAsync(LatestRelease, HttpCompletionOption.ResponseHeadersRead, cancel);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
            throw new InvalidDataException("The release description is too large.");

        await using var stream = await response.Content.ReadAsStreamAsync(cancel);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancel)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
                throw new InvalidDataException("The release description is too large.");
            buffer.Write(chunk, 0, read);
        }
        return NewerPackage(buffer.ToArray(), Current);
    }

    /// <summary>
    /// Reads a GitHub release description and returns the newer release with its download links. The links are null
    /// when the release has no single-file EXE or checksums, and the release page is offered instead.
    /// </summary>
    internal static UpdatePackage? NewerPackage(ReadOnlyMemory<byte> json, Version current)
    {
        if (Newer(json, current) is not { } version)
            return null;
        using var document = JsonDocument.Parse(json);
        Uri? executable = null, checksums = null;
        var size = 0L;
        if (document.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object
                    || !asset.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                    || !asset.TryGetProperty("browser_download_url", out var link) || link.ValueKind != JsonValueKind.String
                    || !Uri.TryCreate(link.GetString(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                    || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.Equals(name.GetString(), UpdateInstaller.ExecutableName, StringComparison.OrdinalIgnoreCase))
                {
                    executable = uri;
                    size = asset.TryGetProperty("size", out var bytes) && bytes.TryGetInt64(out var value) ? value : 0;
                }
                else if (string.Equals(name.GetString(), UpdateInstaller.ChecksumsName, StringComparison.OrdinalIgnoreCase))
                    checksums = uri;
            }
        }
        return executable is not null && checksums is not null
            ? new UpdatePackage(version, executable, size, checksums)
            : new UpdatePackage(version, null, 0, null);
    }

    /// <summary>Reads a GitHub release description and returns its version when it is newer than <paramref name="current"/>.</summary>
    internal static Version? Newer(ReadOnlyMemory<byte> json, Version current)
    {
        using var document = JsonDocument.Parse(json);
        var release = document.RootElement;
        if (release.ValueKind != JsonValueKind.Object
            || IsTrue(release, "draft") || IsTrue(release, "prerelease")
            || !release.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String
            || !TryParseTag(tag.GetString(), out var version))
            return null;
        return version > Normalize(current) ? version : null;
    }

    internal static bool TryParseTag(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        var match = tag is null ? Match.Empty : TagPattern().Match(tag.Trim());
        if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var parsed))
            return false;
        version = Normalize(parsed);
        return true;
    }

    private static bool IsTrue(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static Version Normalize(Version version) => new(version.Major, version.Minor, Math.Max(version.Build, 0));

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Framelet", Current.ToString(3)));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    [GeneratedRegex(@"^[vV]?(\d{1,4}\.\d{1,4}(?:\.\d{1,6})?)$", RegexOptions.CultureInvariant)]
    private static partial Regex TagPattern();
}
