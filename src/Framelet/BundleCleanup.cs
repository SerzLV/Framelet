using System.Diagnostics;

namespace Framelet;

/// <summary>Removes copies that earlier versions of the single-file EXE unpacked into the temp folder.</summary>
internal static class BundleCleanup
{
    private const string Removed = ".removed-";
    private static readonly TimeSpan RecentlyWritten = TimeSpan.FromMinutes(10);

    /// <returns>The number of copies removed.</returns>
    internal static int RemoveOldCopies(string currentDirectory, DateTime nowUtc)
    {
        var current = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentDirectory)));
        // Only a copy unpacked by the .NET single-file host lives in %TEMP%\.net\<name>\<id>.
        if (current.Parent is not { } copies || copies.Parent?.Name != ".net"
            || !copies.Name.Equals("framelet", StringComparison.OrdinalIgnoreCase))
            return 0;

        var removed = 0;
        foreach (var copy in copies.EnumerateDirectories())
        {
            if (copy.Name.Equals(current.Name, StringComparison.OrdinalIgnoreCase)
                || nowUtc - copy.LastWriteTimeUtc < RecentlyWritten)
                continue;
            try
            {
                var target = copy.FullName;
                if (!copy.Name.Contains(Removed, StringComparison.Ordinal))
                {
                    // A running version keeps its files open, and Windows then refuses to rename the folder.
                    target = copy.FullName + Removed + Guid.NewGuid().ToString("N")[..8];
                    copy.MoveTo(target);
                }
                Directory.Delete(target, recursive: true);
                removed++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine(error);
            }
        }
        return removed;
    }
}
