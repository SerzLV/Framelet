using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Framelet;
using System.IO;
using System.Runtime.InteropServices;
using Framelet.Recording;
using static Framelet.Recording.MediaFoundation;

internal static partial class Program
{
    private static void RecordingWritesPlayableMp4(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "Recording")).FullName;
        var path = Path.Combine(folder, "split.mp4.part");
        const int width = 321, height = 241, fps = 30;
        var stride = width * 4;
        var frame = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var pixel = y * stride + x * 4;
                // Blue, green, red: red on top, blue at the bottom.
                frame[pixel] = (byte)(y < height / 2 ? 0 : 230);
                frame[pixel + 2] = (byte)(y < height / 2 ? 230 : 0);
                frame[pixel + 3] = 255;
            }
        }

        using (var writer = new Mp4Writer(path, width, height, fps, audio: true))
        {
            Require(writer.Width == 320 && writer.Height == 240, "Odd frame sizes are trimmed to the even size H.264 needs");
            for (var index = 0; index < 60; index++)
                writer.WriteFrame(frame, stride, index * 10_000_000L / fps);

            var tone = new short[Mp4Writer.AudioRate / 10 * Mp4Writer.AudioChannels];
            for (var block = 0; block < 20; block++)
            {
                for (var sample = 0; sample < tone.Length / 2; sample++)
                {
                    var value = (short)(8000 * Math.Sin(2 * Math.PI * 440 * (block * tone.Length / 2 + sample) / Mp4Writer.AudioRate));
                    tone[sample * 2] = tone[sample * 2 + 1] = value;
                }
                writer.WriteAudio(tone, block * 1_000_000L);
            }
            writer.Finish();
        }

        var video = ReadMp4(path);
        Require(Math.Abs(video.Duration.TotalSeconds - 2) < 0.15, $"The MP4 lasts as long as the frames written ({video.Duration.TotalSeconds:0.00} s)");
        Require(video is { Width: 320, Height: 240, HasAudio: true }, "The MP4 keeps the frame size and has a sound track");
        Require(video.Top is { R: > 180, B: < 70 } && video.Bottom is { B: > 180, R: < 70 },
            $"Frames are stored the right way up (top {video.Top}, bottom {video.Bottom})");

        var wide = Path.Combine(folder, "wide.mp4");
        const int wideWidth = 4100, wideHeight = 120;
        var wideFrame = new byte[wideWidth * 4 * wideHeight];
        Array.Fill(wideFrame, (byte)200);
        using (var writer = new Mp4Writer(wide, wideWidth, wideHeight, fps, audio: false))
        {
            Require(writer.Width == 2050 && writer.Height == 60 && !writer.HasAudio,
                "Areas wider than H.264 allows are halved, and silent recordings have no sound track");
            for (var index = 0; index < 10; index++)
                writer.WriteFrame(wideFrame, wideWidth * 4, index * 10_000_000L / fps);
            writer.Finish();
        }
        Require(ReadMp4(wide) is { Width: 2050, Height: 60, HasAudio: false }, "The halved recording plays without sound");
    }

    private static void RecordingClockLeavesOutPauses()
    {
        var now = 1_000L;
        var clock = new RecordingClock(() => now);
        Require(clock.Position(now) is null && clock.Elapsed == 0, "Nothing is recorded before the start");
        clock.Start();
        now += 5_000_000;
        Require(clock.Elapsed == 5_000_000, "The clock counts from the start");
        clock.Pause();
        now += 3_000_000;
        Require(clock.IsPaused && clock.Elapsed == 5_000_000 && clock.Position(now - 1_000_000) is null,
            "A pause stops the clock and its sound is left out");
        clock.Resume();
        now += 2_000_000;
        Require(clock.Elapsed == 7_000_000 && clock.Position(now - 1_000_000) == 6_000_000,
            "After a pause the recording continues where it stopped");
        clock.Stop();
        now += 4_000_000;
        Require(clock.Elapsed == 7_000_000 && clock.Position(now) is null, "Stopping fixes the length of the recording");
    }

    private static void RecordingMixesSoundOnTheTimeline()
    {
        const int rate = AudioMixer.Rate;
        static float[] Constant(int frames, int channels, float value) => Enumerable.Repeat(value, frames * channels).ToArray();

        var mixer = new AudioMixer(2);
        mixer.Add(0, Constant(rate / 10, 2, 0.5f), 2, rate, 0);
        var first = mixer.Read(10_000_000, out var start);
        Require(start == 0 && first.Length == rate * 2, "The mixer hands out the requested length");
        Require(first[0] == 16384 && first[rate / 10 * 2 - 1] == 16384 && first[rate / 10 * 2] == 0 && first[^1] == 0,
            "Sound plays where it was recorded and silence fills the rest");

        mixer = new AudioMixer(2);
        mixer.Add(0, Constant(480, 2, 0.25f), 2, rate, 0);
        mixer.Add(1, Constant(480, 1, 0.25f), 1, rate, 0);
        var mixed = mixer.Read(100_000, out _);
        Require(mixed[0] == 16384 && mixed[1] == 16384, "Microphone and computer sound are added together, and mono plays on both sides");
        mixer = new AudioMixer(2);
        mixer.Add(0, Constant(480, 2, 0.8f), 2, rate, 0);
        mixer.Add(1, Constant(480, 2, 0.8f), 2, rate, 0);
        Require(mixer.Read(100_000, out _)[0] == short.MaxValue, "Loud mixes are limited instead of wrapping around");

        mixer = new AudioMixer(1);
        var jitter = new[] { 0, 15_000, -12_000, 8_000, -3_000, 11_000, 0, -9_000 };
        for (var packet = 0; packet < jitter.Length; packet++)
            mixer.Add(0, Constant(480, 2, 0.5f), 2, rate, packet * 100_000L + jitter[packet]);
        var joined = mixer.Read(jitter.Length * 100_000L, out _);
        Require(joined.All(sample => sample == 16384), "Packets that arrive a little early or late are joined without gaps");

        mixer = new AudioMixer(1);
        mixer.Add(0, Constant(480, 2, 0.5f), 2, rate, 0);
        mixer.Add(0, Constant(480, 2, 0.5f), 2, rate, 2_000_000);
        var gap = mixer.Read(2_100_000, out _);
        Require(gap[960] == 0 && gap[rate / 5 * 2 - 2] == 0 && gap[rate / 5 * 2] == 16384,
            "A long break between packets stays quiet and the next packet keeps its time");

        mixer = new AudioMixer(1);
        var tone = new float[44_100];
        for (var index = 0; index < tone.Length; index++)
            tone[index] = (float)Math.Sin(2 * Math.PI * 441 * index / 44_100) * 0.5f;
        for (var packet = 0; packet < 10; packet++)
            mixer.Add(0, tone.AsSpan(packet * 4_410, 4_410), 1, 44_100, packet * 1_000_000L);
        var resampled = mixer.Read(10_000_000, out _);
        var last = Array.FindLastIndex(resampled, sample => sample != 0) / 2;
        var crossings = 0;
        for (var frame = 1; frame < rate; frame++)
            if (resampled[(frame - 1) * 2] < 0 != resampled[frame * 2] < 0)
                crossings++;
        Require(Math.Abs(last - rate) < 5 && Math.Abs(crossings - 882) <= 3 && resampled[2000] == resampled[2001],
            $"44.1 kHz mono is converted to 48 kHz stereo without changing pitch ({crossings} crossings, {last} frames)");

        mixer = new AudioMixer(1);
        mixer.Read(5_000_000, out _);
        mixer.Add(0, Constant(rate / 5, 2, 0.5f), 2, rate, 4_000_000);
        var late = mixer.Read(10_000_000, out var lateStart);
        Require(lateStart == 5_000_000 && late[0] == 16384 && late[rate / 10 * 2 - 1] == 16384 && late[rate / 10 * 2] == 0,
            "Sound that arrives after its moment was handed out keeps only the part still ahead");
    }

    private static void RecordingWritesAnimatedGif(string root)
    {
        const int width = 200, height = 150;
        var stride = width * 4;
        byte[] Frame(Func<int, int, (byte R, byte G, byte B)> color)
        {
            var pixels = new byte[stride * height];
            for (var y = 0; y < height; y++)
                for (var x = 0; x < width; x++)
                {
                    var (r, g, b) = color(x, y);
                    pixels[y * stride + x * 4] = b;
                    pixels[y * stride + x * 4 + 1] = g;
                    pixels[y * stride + x * 4 + 2] = r;
                    pixels[y * stride + x * 4 + 3] = 255;
                }
            return pixels;
        }

        var red = Frame((_, _) => (220, 30, 30));
        var square = Frame((x, y) => x is >= 50 and < 70 && y is >= 40 and < 60 ? ((byte)20, (byte)40, (byte)230) : ((byte)220, (byte)30, (byte)30));
        // A page above a photo: the white band must stay exactly white, or text pages get speckled and grey.
        var gradient = Frame((x, y) => y < 30 ? ((byte)255, (byte)255, (byte)255) : ((byte)x, (byte)(y * 255 / height), (byte)128));
        var random = new Random(7);
        var noise = Frame((_, _) => ((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)));

        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "Gif")).FullName, "clip.gif");
        using (var writer = new GifWriter(File.Create(path), width, height))
        {
            writer.AddFrame(red, stride, 0);
            writer.AddFrame(square, stride, 1_000_000);
            writer.AddFrame(square, stride, 2_000_000);
            writer.AddFrame(gradient, stride, 3_000_000);
            writer.AddFrame(noise, stride, 4_000_000);
            writer.Finish(6_000_000);
            Require(writer.FrameCount == 4, "Repeated pictures are not stored twice");
        }

        System.Windows.Media.Imaging.GifBitmapDecoder decoder;
        using (var stream = File.OpenRead(path))
            decoder = new System.Windows.Media.Imaging.GifBitmapDecoder(stream,
                System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        int Meta(int frame, string query)
            => Convert.ToInt32(((System.Windows.Media.Imaging.BitmapMetadata)decoder.Frames[frame].Metadata).GetQuery(query));
        byte[] Pixels(int frame)
        {
            var source = new System.Windows.Media.Imaging.FormatConvertedBitmap(decoder.Frames[frame], System.Windows.Media.PixelFormats.Bgra32, null, 0);
            var pixels = new byte[source.PixelWidth * source.PixelHeight * 4];
            source.CopyPixels(pixels, source.PixelWidth * 4, 0);
            return pixels;
        }

        Require(decoder.Frames.Count == 4, "Windows reads every frame of the GIF");
        Require(Meta(0, "/grctlext/Delay") == 10 && Meta(1, "/grctlext/Delay") == 20 && Meta(2, "/grctlext/Delay") == 10
            && Meta(3, "/grctlext/Delay") == 20, "Each frame stays on screen until the picture changes");
        var first = Pixels(0);
        Require(first[2] == 220 && first[1] == 30 && first[0] == 30, "Interface colors are kept exactly");
        Require(decoder.Frames[1].PixelWidth == 20 && decoder.Frames[1].PixelHeight == 20
            && Meta(1, "/imgdesc/Left") == 50 && Meta(1, "/imgdesc/Top") == 40,
            "Only the changed part of a frame is stored");
        var change = Pixels(1);
        Require(change[2] == 20 && change[1] == 40 && change[0] == 230, "The changed part has its own colors");

        var decoded = Pixels(2);
        var error = 0L;
        for (var index = 0; index < gradient.Length; index += 4)
            error += Math.Abs(decoded[index] - gradient[index]) + Math.Abs(decoded[index + 1] - gradient[index + 1])
                + Math.Abs(decoded[index + 2] - gradient[index + 2]);
        var average = error / (double)(width * height * 3);
        Require(average < 8, $"Frames with thousands of colors are reduced to 255 close ones (average error {average:0.0})");
        var whiteStays = true;
        for (var index = 0; index < 30 * stride; index += 4)
            whiteStays &= decoded[index] == 255 && decoded[index + 1] == 255 && decoded[index + 2] == 255;
        Require(whiteStays, "A large white area keeps its exact color next to thousands of others");
        Require(decoder.Frames[3].PixelWidth == width && Pixels(3).Length == width * height * 4, "Noisy frames decode at full size");
    }

    private sealed record Mp4Info(TimeSpan Duration, int Width, int Height, bool HasAudio,
        (byte R, byte G, byte B) Top, (byte R, byte G, byte B) Bottom);

    private static unsafe Mp4Info ReadMp4(string path)
    {
        using var session = MediaFoundation.Start();
        var attributes = CreateAttributes(1);
        Check(attributes.SetUINT32(EnableVideoProcessing, 1));
        Check(MFCreateSourceReaderFromURL(path, attributes, out var reader));
        try
        {
            Check(reader.GetPresentationAttribute(MediaSource, PresentationDuration, out var duration));
            Check(reader.GetNativeMediaType(FirstVideoStream, 0, out var native));
            Check(native.GetUINT64(FrameSize, out var size));
            var width = (int)(size >> 32);
            var height = (int)(size & 0xFFFFFFFF);
            var hasAudio = reader.GetNativeMediaType(FirstAudioStream, 0, out _) >= 0;

            var rgb = CreateMediaType();
            Check(rgb.SetGUID(MajorType, MediaTypeVideo));
            Check(rgb.SetGUID(Subtype, VideoFormatRgb32));
            Check(reader.SetCurrentMediaType(FirstVideoStream, IntPtr.Zero, rgb));
            Check(reader.GetCurrentMediaType(FirstVideoStream, out var current));
            var stride = current.GetUINT32(DefaultStride, out var value) >= 0 ? value : width * 4;

            IMFSample? sample = null;
            for (var attempt = 0; attempt < 10 && sample is null; attempt++)
                Check(reader.ReadSample(FirstVideoStream, 0, out _, out _, out _, out sample));
            if (sample is null)
                throw new InvalidDataException("The MP4 has no video frames.");

            Check(sample.ConvertToContiguousBuffer(out var buffer));
            Check(buffer.Lock(out var data, out _, out _));
            try
            {
                var pixels = (byte*)data;
                (byte, byte, byte) Pixel(int x, int y)
                {
                    var row = stride > 0 ? y : height - 1 - y;
                    var pixel = pixels + (long)row * Math.Abs(stride) + x * 4;
                    return (pixel[2], pixel[1], pixel[0]);
                }
                return new Mp4Info(TimeSpan.FromTicks((long)duration.Value), width, height, hasAudio,
                    Pixel(width / 2, height / 4), Pixel(width / 2, height * 3 / 4));
            }
            finally
            {
                buffer.Unlock();
            }
        }
        finally
        {
            Marshal.ReleaseComObject(reader);
        }
    }
}

internal static partial class Program
{
    private static void RecordingPanelRemembersFormatAndSound(string root)
    {
        var saved = new List<(RecordingFormat Format, bool Microphone, bool Speakers)>();
        var window = new RecordingWindow(new System.Drawing.Rectangle(100, 100, 640, 360), RecordingFormat.Mp4,
            microphone: true, speakers: false, root, "Ctrl+Shift+8", (format, mic, speakers) => saved.Add((format, mic, speakers)));
        try
        {
            var mp4 = (RadioButton)window.FindName("Mp4Format");
            var gif = (RadioButton)window.FindName("GifFormat");
            var microphone = (ToggleButton)window.FindName("MicrophoneToggle");
            var speakers = (ToggleButton)window.FindName("SpeakersToggle");
            var hint = (TextBlock)window.FindName("SetupHint");
            Require(mp4.IsChecked == true && microphone.IsEnabled && microphone.IsChecked == true && speakers.IsChecked == false
                && hint.Text == "MP4 video with microphone sound.",
                "The recording panel opens with the remembered format and sound");

            gif.IsChecked = true;
            gif.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Require(window.Format == RecordingFormat.Gif && !microphone.IsEnabled && !speakers.IsEnabled
                && (string)microphone.ToolTip == "GIFs have no sound" && hint.Text.StartsWith("GIF without sound"),
                "GIF turns the sound toggles off and says why");
            Require(saved.Count == 1 && saved[0] == (RecordingFormat.Gif, true, false),
                "Choosing GIF is remembered without forgetting the sound choice");

            mp4.IsChecked = true;
            mp4.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            speakers.IsChecked = true;
            speakers.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Require(microphone.IsEnabled && speakers.IsEnabled && hint.Text == "MP4 video with microphone and computer sound."
                && saved[^1] == (RecordingFormat.Mp4, true, true),
                "Turning on computer sound for MP4 is shown and remembered");
        }
        finally
        {
            window.Close();
        }

        var folder = Directory.CreateDirectory(Path.Combine(root, "RecordingNames")).FullName;
        var first = RecordingFiles.NewPath(folder, RecordingFormat.Mp4);
        File.WriteAllBytes(first + ".part", []);
        var second = RecordingFiles.NewPath(folder, RecordingFormat.Mp4);
        Require(Path.GetFileName(first).StartsWith("Framelet-") && first.EndsWith(".mp4") && second != first && !File.Exists(second),
            "A new recording never takes the name of one still being written");
        Require(RecordingFiles.NewPath(folder, RecordingFormat.Gif).EndsWith(".gif"), "GIF recordings get a .gif name");
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
                yield return match;
            foreach (var nested in FindVisualChildren<T>(child))
                yield return nested;
        }
    }

    private static void RecordingCardIsOnTheHomeScreen(string root)
    {
        var store = new HistoryStore(Path.Combine(root, "recording-card"));
        store.SavePreferences(new Preferences(Hotkeys: false, Language: "en"));
        var window = new MainWindow(store, IntPtr.Zero);
        try
        {
            // The narrowest the window can be, without showing it (that would add a tray icon).
            var content = (FrameworkElement)window.Content;
            content.Measure(new Size(875, 615));
            content.Arrange(new Rect(0, 0, 875, 615));
            content.UpdateLayout();
            var cards = FindVisualChildren<Button>(content).Where(button => button.Tag is string).ToList();
            var recording = cards.FirstOrDefault(button => (string)button.Tag == "Recording");
            Require(recording is not null && recording.ActualWidth > 100,
                "The home screen offers screen recording next to the other captures");
            Require(cards.Where(button => button.Tag is "Screen" or "Window" or "Delayed" or "Scrolling" or "Recording")
                    .Select(button => button.ActualHeight).Distinct().Count() == 1,
                "All five capture cards keep the same height");
        }
        finally
        {
            window.Close();
        }
        var data = Directory.CreateDirectory(Path.Combine(root, "RecordingPreferences")).FullName;
        File.WriteAllText(Path.Combine(data, "preferences.json"), """{"Hotkeys":true}""");
        var preferences = new HistoryStore(data).LoadPreferences();
        Require(preferences.RecordingFormat is null && !preferences.RecordMicrophone && !preferences.RecordSystemAudio,
            "Existing settings start recordings as silent MP4");
    }
}
