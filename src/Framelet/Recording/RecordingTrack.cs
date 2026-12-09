using System.Text.Json;
using System.Text.Json.Serialization;

namespace Framelet.Recording;

/// <summary>A click during a recording, in pixels of the recorded area, at a time of the video.</summary>
internal readonly record struct TrackClick(long Time, int X, int Y, bool Right);

/// <summary>
/// Where the pointer went and where it clicked during a recording, on the video's own clock (pauses left out). The
/// edit window uses it to zoom in on clicks. Positions are only stored when the pointer moves, so an idle minute costs
/// nothing.
/// </summary>
internal sealed class RecordingTrack(int width, int height)
{
    private readonly List<long> _times = [];
    private readonly List<int> _xs = [];
    private readonly List<int> _ys = [];
    private readonly List<TrackClick> _clicks = [];

    internal int Width { get; } = width;
    internal int Height { get; } = height;
    internal IReadOnlyList<TrackClick> Clicks => _clicks;
    internal int PositionCount => _times.Count;

    internal void AddPosition(long time, int x, int y)
    {
        var last = _times.Count - 1;
        if (last >= 0 && (time < _times[last] || (_xs[last] == x && _ys[last] == y)))
            return;
        _times.Add(time);
        _xs.Add(x);
        _ys.Add(y);
    }

    internal void AddClick(long time, int x, int y, bool right)
    {
        _clicks.Add(new TrackClick(time, x, y, right));
        AddPosition(time, x, y);
    }

    /// <summary>Where the pointer was at <paramref name="time"/>, or null before it was first seen.</summary>
    internal (int X, int Y)? PositionAt(long time)
    {
        var index = _times.BinarySearch(time);
        if (index < 0)
            index = ~index - 1;
        return index < 0 ? null : (_xs[index], _ys[index]);
    }

    /// <summary>
    /// The same track for a copy that keeps only <paramref name="keep"/> of this recording, with times moved to where
    /// those parts land in the copy.
    /// </summary>
    internal RecordingTrack Remap(IReadOnlyList<TimeRange> keep)
    {
        var copy = new RecordingTrack(Width, Height);
        var offset = 0L;
        foreach (var part in keep)
        {
            // The position just before the part starts is where the pointer is when the part opens.
            if (PositionAt(part.Start) is var (x, y))
                copy.AddPosition(offset, x, y);
            for (var index = 0; index < _times.Count; index++)
                if (_times[index] >= part.Start && _times[index] < part.End)
                    copy.AddPosition(offset + _times[index] - part.Start, _xs[index], _ys[index]);
            foreach (var click in _clicks.Where(click => click.Time >= part.Start && click.Time < part.End))
                copy._clicks.Add(click with { Time = offset + click.Time - part.Start });
            offset += part.Length;
        }
        return copy;
    }

    internal void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var points = new long[_times.Count * 3];
        for (var index = 0; index < _times.Count; index++)
        {
            points[index * 3] = _times[index] / 10_000;
            points[index * 3 + 1] = _xs[index];
            points[index * 3 + 2] = _ys[index];
        }
        var clicks = _clicks.SelectMany(click => new[] { click.Time / 10_000, click.X, click.Y, click.Right ? 1L : 0L }).ToArray();
        var part = path + ".part";
        File.WriteAllText(part, JsonSerializer.Serialize(new Stored(1, Width, Height, points, clicks)));
        File.Move(part, path, overwrite: true);
    }

    /// <summary>Reads a saved track; null when it is missing or not one Framelet wrote.</summary>
    internal static RecordingTrack? Load(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(path));
            if (stored is not { Version: 1, Width: > 0, Height: > 0, Points: { } points, Clicks: { } clicks } || points.Length % 3 != 0 || clicks.Length % 4 != 0)
                return null;
            var track = new RecordingTrack(stored.Width, stored.Height);
            for (var index = 0; index < stored.Points.Length; index += 3)
                track.AddPosition(stored.Points[index] * 10_000, (int)stored.Points[index + 1], (int)stored.Points[index + 2]);
            for (var index = 0; index < stored.Clicks.Length; index += 4)
                track._clicks.Add(new TrackClick(stored.Clicks[index] * 10_000, (int)stored.Clicks[index + 1], (int)stored.Clicks[index + 2],
                    stored.Clicks[index + 3] != 0));
            return track;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            System.Diagnostics.Trace.WriteLine(ex);
            return null;
        }
    }

    // Times are kept in milliseconds and every list is flat, so ten minutes of movement stays around a megabyte.
    private sealed record Stored(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("w")] int Width,
        [property: JsonPropertyName("h")] int Height,
        [property: JsonPropertyName("p")] long[] Points,
        [property: JsonPropertyName("c")] long[] Clicks);
}
