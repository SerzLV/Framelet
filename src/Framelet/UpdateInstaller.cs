using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;

namespace Framelet;

/// <summary>A newer release; the links are null when it can only be installed from the release page.</summary>
internal sealed record UpdatePackage(Version Version, Uri? Executable, long Size, Uri? Checksums)
{
    internal bool CanInstall => Executable is not null && Checksums is not null;
}

/// <summary>
/// Installs a newer Framelet.exe over the running one: downloads it from the GitHub release, checks it against the
/// release checksums, swaps the files and starts the new copy. Only the single-file EXE is updated this way.
/// </summary>
internal static partial class UpdateInstaller
{
    internal const string ExecutableName = "Framelet.exe";
    internal const string ChecksumsName = "SHA256SUMS.txt";
    internal const string UpdatedArgument = "--updated";
    private const string DownloadSuffix = ".download";
    private const string OldSuffix = ".old";
    private const long MaxExecutableSize = 512L * 1024 * 1024;
    private const int MaxChecksumsSize = 64 * 1024;

    private static readonly HttpClient Client = CreateClient();

    /// <summary>
    /// The EXE that can be replaced, or null when this copy runs from a build folder: there the program is made of
    /// many files, and only the single-file release unpacks itself elsewhere.
    /// </summary>
    internal static string? ReplaceableExecutable
    {
        get
        {
            var process = Environment.ProcessPath;
            if (process is null || !Path.GetFileName(process).Equals(ExecutableName, StringComparison.OrdinalIgnoreCase))
                return null;
            var folder = Path.GetDirectoryName(process);
            return string.Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), folder, StringComparison.OrdinalIgnoreCase)
                ? null : process;
        }
    }

    private static readonly Lazy<string?> Installable = new(() =>
        ReplaceableExecutable is { } executable && CanWriteNextTo(executable) ? executable : null);

    /// <summary>
    /// The EXE an update can replace in place: a single-file copy in a folder this user can write to. Null for a copy in
    /// Program Files or another protected folder, which is updated from the release page instead.
    /// </summary>
    internal static string? InstallableExecutable => Installable.Value;

    /// <summary>True when a file can be created and removed next to <paramref name="executable"/>.</summary>
    internal static bool CanWriteNextTo(string executable)
    {
        try
        {
            var probe = Path.Combine(Path.GetDirectoryName(executable)!, $".framelet-update-{Guid.NewGuid():N}.tmp");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Trace.WriteLine(ex);
            return false;
        }
    }

    /// <summary>Reads the checksum of <paramref name="fileName"/> from a SHA256SUMS file.</summary>
    internal static byte[]? FindChecksum(string checksums, string fileName)
    {
        foreach (var line in checksums.Split('\n'))
        {
            var match = ChecksumLine().Match(line.Trim());
            if (match.Success && match.Groups[2].Value.Equals(fileName, StringComparison.OrdinalIgnoreCase))
                return Convert.FromHexString(match.Groups[1].Value);
        }
        return null;
    }

    /// <summary>Downloads the new EXE next to <paramref name="executable"/> and checks it. Returns the downloaded file.</summary>
    internal static async Task<string> DownloadAsync(UpdatePackage package, string executable, IProgress<double>? progress,
        CancellationToken cancel)
    {
        if (!package.CanInstall)
            throw new InvalidOperationException("The release has no EXE to install.");
        if (package.Size > MaxExecutableSize)
            throw new InvalidDataException("The update is larger than expected.");

        var checksums = await ReadTextAsync(package.Checksums!, cancel);
        var expected = FindChecksum(checksums, ExecutableName) ?? throw new InvalidDataException("The release has no checksum for the EXE.");
        var target = executable + DownloadSuffix;
        try
        {
            using var response = await Client.GetAsync(package.Executable, HttpCompletionOption.ResponseHeadersRead, cancel);
            response.EnsureSuccessStatusCode();
            var length = response.Content.Headers.ContentLength ?? package.Size;
            if (length > MaxExecutableSize)
                throw new InvalidDataException("The update is larger than expected.");

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var source = await response.Content.ReadAsStreamAsync(cancel))
            await using (var file = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                var buffer = new byte[1 << 16];
                var total = 0L;
                int read;
                while ((read = await source.ReadAsync(buffer, cancel)) > 0)
                {
                    total += read;
                    if (total > MaxExecutableSize)
                        throw new InvalidDataException("The update is larger than expected.");
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancel);
                    if (length > 0)
                        progress?.Report(Math.Min(total / (double)length, 1));
                }
            }
            if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), expected))
                throw new InvalidDataException("The downloaded update does not match the release checksum.");
            return target;
        }
        catch
        {
            TryDelete(target);
            throw;
        }
    }

    /// <summary>
    /// Puts the downloaded EXE in place of the running one. Windows lets a running program be renamed, so the old
    /// copy moves aside and is removed when the new version starts.
    /// </summary>
    internal static void Replace(string executable, string download)
    {
        var old = executable + OldSuffix;
        TryDelete(old);
        File.Move(executable, old);
        try
        {
            File.Move(download, executable);
        }
        catch
        {
            File.Move(old, executable);
            throw;
        }
    }

    /// <summary>Undoes <see cref="Replace"/> when the new copy could not be started.</summary>
    internal static void Restore(string executable)
    {
        var old = executable + OldSuffix;
        if (!File.Exists(old))
            return;
        TryDelete(executable);
        File.Move(old, executable);
    }

    /// <summary>Starts the new copy, which waits for this one to close before it opens.</summary>
    internal static void Start(string executable, bool tray)
    {
        var arguments = $"{UpdatedArgument} {Environment.ProcessId}" + (tray ? " " + LoginStartup.TrayArgument : "");
        using var process = Process.Start(new ProcessStartInfo(executable, arguments) { UseShellExecute = false })
            ?? throw new InvalidOperationException("Windows did not start the new version.");
    }

    /// <summary>Waits until the copy that installed the update has closed, so the new one can take over.</summary>
    internal static void WaitForPrevious(string[] arguments)
    {
        var index = Array.FindIndex(arguments, argument => argument.Equals(UpdatedArgument, StringComparison.OrdinalIgnoreCase));
        if (index < 0 || index + 1 >= arguments.Length || !int.TryParse(arguments[index + 1], out var id))
            return;
        try
        {
            using var previous = Process.GetProcessById(id);
            previous.WaitForExit(TimeSpan.FromSeconds(20));
        }
        catch (ArgumentException)
        {
            // It has already closed.
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Trace.WriteLine(ex);
        }
    }

    internal static bool WasUpdated(string[] arguments)
        => arguments.Any(argument => argument.Equals(UpdatedArgument, StringComparison.OrdinalIgnoreCase));

    /// <summary>Removes the previous EXE and unfinished downloads left by an update.</summary>
    internal static void RemoveLeftovers(string? executable)
    {
        if (executable is null)
            return;
        TryDelete(executable + OldSuffix);
        TryDelete(executable + DownloadSuffix);
    }

    private static async Task<string> ReadTextAsync(Uri uri, CancellationToken cancel)
    {
        using var response = await Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancel);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxChecksumsSize)
            throw new InvalidDataException("The checksums file is too large.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancel);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancel)) > 0)
        {
            if (buffer.Length + read > MaxChecksumsSize)
                throw new InvalidDataException("The checksums file is too large.");
            buffer.Write(chunk, 0, read);
        }
        return System.Text.Encoding.ASCII.GetString(buffer.ToArray());
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(ex);
        }
    }

    private static HttpClient CreateClient()
    {
        // The EXE is about 70 MB; a slow connection needs more than the 20 seconds a version check gets.
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Framelet", UpdateCheck.Current.ToString(3)));
        return client;
    }

    [GeneratedRegex(@"^([0-9a-fA-F]{64})\s+\*?(\S+)$", RegexOptions.CultureInvariant)]
    private static partial Regex ChecksumLine();
}
