namespace Framelet.Recording;

/// <summary>
/// Mixes sound from several sources into one 48 kHz stereo track. Each packet is placed by its position in the
/// recording, so missing packets (silence on the speakers) become quiet and the sources stay in step with the picture.
/// </summary>
internal sealed class AudioMixer
{
    internal const int Rate = Mp4Writer.AudioRate;
    private const int Channels = 2;
    // Packets that arrive this close to the expected position are joined without a gap, so timing jitter does not click.
    private const int Tolerance = Rate / 50;

    private readonly Source[] _sources;
    private readonly object _gate = new();
    private long _readFrame;

    internal AudioMixer(int sourceCount)
    {
        _sources = new Source[sourceCount];
        for (var index = 0; index < sourceCount; index++)
            _sources[index] = new Source();
    }

    /// <summary>The position up to which the track has been handed out, in 100 ns units.</summary>
    internal long Written
    {
        get
        {
            lock (_gate)
                return _readFrame * 10_000_000 / Rate;
        }
    }

    /// <summary>Adds interleaved samples from <paramref name="source"/> that start at <paramref name="position"/> (100 ns units).</summary>
    internal void Add(int source, ReadOnlySpan<float> samples, int channels, int rate, long position)
    {
        if (channels <= 0 || rate <= 0 || samples.Length < channels)
            return;

        lock (_gate)
        {
            var state = _sources[source];
            var target = position * Rate / 10_000_000;
            var end = state.Start + state.Count;
            // A packet far from where the previous one ended means the device clock drifted or packets were lost.
            if (state.Count == 0 && state.Resampler.Rate == rate && Math.Abs(target - Math.Max(end, _readFrame)) <= Tolerance)
                target = Math.Max(end, _readFrame);
            else if (Math.Abs(target - end) <= Tolerance && state.Resampler.Rate == rate)
                target = end;
            else
                state.Resampler.Reset(rate);

            var frames = state.Resampler.Convert(samples, channels);
            var skip = (int)Math.Max(0, _readFrame - target);
            if (skip >= frames.Length / Channels)
                return;
            target += skip;
            state.Place(target, frames.AsSpan(skip * Channels), _readFrame);
        }
    }

    /// <summary>Hands out the mixed track up to <paramref name="position"/> (100 ns units) as 16-bit samples.</summary>
    internal short[] Read(long position, out long start)
    {
        lock (_gate)
        {
            start = _readFrame * 10_000_000 / Rate;
            var frames = (int)Math.Max(0, position * Rate / 10_000_000 - _readFrame);
            var output = new short[frames * Channels];
            if (frames == 0)
                return output;

            var mixed = new float[frames * Channels];
            foreach (var source in _sources)
                source.MixInto(mixed, _readFrame);
            for (var index = 0; index < mixed.Length; index++)
                output[index] = (short)Math.Round(Math.Clamp(mixed[index], -1f, 1f) * short.MaxValue);
            _readFrame += frames;
            return output;
        }
    }

    private sealed class Source
    {
        private float[] _frames = new float[Rate * Channels];

        internal long Start { get; private set; }
        internal long Count { get; private set; }
        internal Resampler Resampler { get; } = new();

        internal void Place(long target, ReadOnlySpan<float> frames, long readFrame)
        {
            if (Count == 0 || Start < readFrame)
                Trim(readFrame);
            if (Count == 0)
                Start = target;
            var offset = target - Start;
            if (offset < 0)
            {
                // Sound before the buffered part cannot be inserted any more; the rest replaces what is buffered.
                var overlap = (int)Math.Min(-offset * Channels, frames.Length);
                frames = frames[overlap..];
                offset = 0;
            }

            var needed = (offset * Channels) + frames.Length;
            if (needed > _frames.Length)
                Array.Resize(ref _frames, (int)Math.Max(needed, _frames.Length * 2L));
            var at = (int)(offset * Channels);
            if (at > Count * Channels)
                Array.Clear(_frames, (int)(Count * Channels), at - (int)(Count * Channels));
            frames.CopyTo(_frames.AsSpan(at));
            Count = Math.Max(Count, offset + frames.Length / Channels);
        }

        internal void MixInto(float[] mixed, long readFrame)
        {
            Trim(readFrame);
            // After trimming, buffered sound starts at or after the read position; the frames before it stay quiet.
            var delay = Math.Max(0, Start - readFrame);
            var available = (int)Math.Min(Count, mixed.Length / Channels - delay);
            if (Count == 0 || available <= 0)
                return;
            var at = (int)(delay * Channels);
            for (var index = 0; index < available * Channels; index++)
                mixed[at + index] += _frames[index];
        }

        /// <summary>Drops sound that has already been handed out.</summary>
        private void Trim(long readFrame)
        {
            var used = readFrame - Start;
            if (used <= 0 || Count == 0)
                return;
            if (used >= Count)
            {
                Count = 0;
                Start = readFrame;
                return;
            }
            Array.Copy(_frames, (int)(used * Channels), _frames, 0, (int)((Count - used) * Channels));
            Start = readFrame;
            Count -= used;
        }
    }

    /// <summary>Converts any channel layout and rate to 48 kHz stereo by linear interpolation, carrying state between packets.</summary>
    internal sealed class Resampler
    {
        private double _phase;
        private float _lastLeft;
        private float _lastRight;
        private bool _hasLast;

        internal int Rate { get; private set; }

        internal void Reset(int rate)
        {
            Rate = rate;
            _phase = 0;
            _hasLast = false;
        }

        internal float[] Convert(ReadOnlySpan<float> samples, int channels)
        {
            var count = samples.Length / channels;
            if (Rate == AudioMixer.Rate)
            {
                var direct = new float[count * Channels];
                for (var frame = 0; frame < count; frame++)
                {
                    var (left, right) = Stereo(samples, frame, channels);
                    direct[frame * 2] = left;
                    direct[frame * 2 + 1] = right;
                }
                return direct;
            }

            // Position -1 is the last frame of the previous packet, so the curve continues across packets.
            var step = (double)Rate / AudioMixer.Rate;
            var output = new List<float>((int)(count / step) + 2);
            var position = _hasLast ? _phase - 1 : _phase;
            while (position <= count - 1)
            {
                var index = (int)Math.Floor(position);
                var fraction = (float)(position - index);
                var (leftA, rightA) = index < 0 ? (_lastLeft, _lastRight) : Stereo(samples, index, channels);
                var (leftB, rightB) = index + 1 < count ? Stereo(samples, index + 1, channels) : (leftA, rightA);
                output.Add(leftA + (leftB - leftA) * fraction);
                output.Add(rightA + (rightB - rightA) * fraction);
                position += step;
            }
            _phase = position - (count - 1);
            (_lastLeft, _lastRight) = Stereo(samples, count - 1, channels);
            _hasLast = true;
            return [.. output];
        }

        private static (float Left, float Right) Stereo(ReadOnlySpan<float> samples, int frame, int channels)
        {
            var left = samples[frame * channels];
            return channels == 1 ? (left, left) : (left, samples[frame * channels + 1]);
        }
    }
}
