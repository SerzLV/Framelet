using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Framelet;
using Framelet.Recording;

internal static partial class Program
{
    private static MarkState Rectangle(Color color, double left, double top, double right, double bottom)
        => new(EditorTool.Rectangle, MarkState.Pack(color), 4, [new MarkPoint(left, top), new MarkPoint(right, bottom)], null, false);

    private static void RecordingDrawingsGoIntoFrames()
    {
        // Premultiplied blending: opaque pixels replace, half-covered ones mix, empty ones leave the picture alone.
        var frame = new byte[4 * 4 * 4];
        Array.Fill(frame, (byte)200);
        var layerPixels = new byte[2 * 2 * 4];
        layerPixels.AsSpan(0, 4).Fill(255);
        layerPixels[4] = 0; layerPixels[5] = 0; layerPixels[6] = 100; layerPixels[7] = 128;
        new SketchLayer(layerPixels, new System.Drawing.Rectangle(3, 3, 2, 2)).BlendInto(frame, 4, 4, 16);
        var corner = (3 * 4 + 3) * 4;
        Require(frame[corner] == 255 && frame[corner + 3] == 200 && frame[corner - 4] == 200,
            "An opaque drawing replaces the picture under it and nothing outside the area is touched");
        Require(new SketchLayer(layerPixels, new System.Drawing.Rectangle(-1, -1, 2, 2)) is var clipped
                && TryBlend(clipped), "Drawings that reach past the edge of the area are clipped");
        var mixed = new byte[16];
        Array.Fill(mixed, (byte)200);
        new SketchLayer([0, 0, 100, 128], new System.Drawing.Rectangle(0, 0, 1, 1)).BlendInto(mixed, 1, 1, 4);
        Require(mixed[2] == 100 + (200 * 127 + 127) / 255 && mixed[0] == (200 * 127 + 127) / 255,
            $"Half-transparent strokes mix with the picture ({mixed[0]}, {mixed[2]})");

        Require(EditorSurface.RenderLayer([], 200, 150) is null, "No drawings make no layer");
        var red = Color.FromRgb(255, 0, 0);
        var layer = EditorSurface.RenderLayer([Rectangle(red, 20, 20, 60, 50)], 200, 150)!;
        Require(layer.Bounds.Left is >= 14 and <= 20 && layer.Bounds.Right is >= 60 and <= 66 && layer.Bounds.Bottom <= 56,
            $"The layer covers only the drawings ({layer.Bounds})");
        var stroke = ((20 - layer.Bounds.Y) * layer.Bounds.Width + (40 - layer.Bounds.X)) * 4;
        var inside = ((35 - layer.Bounds.Y) * layer.Bounds.Width + (40 - layer.Bounds.X)) * 4;
        Require(layer.Pieces[0].Pixels[stroke + 2] > 200 && layer.Pieces[0].Pixels[stroke + 3] > 200 && layer.Pieces[0].Pixels[inside + 3] == 0,
            "A rectangle is drawn as its outline, with the inside left clear");
        var spread = EditorSurface.RenderLayer([Rectangle(red, 5, 5, 25, 25), Rectangle(red, 170, 120, 195, 145)], 200, 150)!;
        Require(spread.Pieces.Count == 2 && spread.Pieces.All(piece => piece.Bounds.Width < 40 && piece.Bounds.Height < 40),
            "Drawings far apart stay separate small pieces, so frames do not blend the space between them");
        var spreadFrame = new byte[200 * 150 * 4];
        spread.BlendInto(spreadFrame, 200, 150, 800);
        Require(spreadFrame[(5 * 200 + 15) * 4 + 2] > 200 && spreadFrame[(75 * 200 + 100) * 4 + 2] == 0
                && spreadFrame[(120 * 200 + 180) * 4 + 2] > 200,
            "Both pieces are drawn in their places and nothing between them");

        using var grabber = new FrameGrabber(new System.Drawing.Rectangle(0, 0, 320, 200));
        grabber.Grab(cursor: false);
        System.Threading.Thread.Sleep(50);
        var at = (20 * 320 + 20) * 4;
        var before = grabber.Grab(cursor: false).Slice(at, 3).ToArray();
        var blue = new byte[40 * 30 * 4];
        for (var index = 0; index < blue.Length; index += 4)
        {
            blue[index] = 255;
            blue[index + 3] = 255;
        }
        grabber.Sketch = new SketchLayer(blue, new System.Drawing.Rectangle(10, 10, 40, 30));
        var drawn = grabber.Grab(cursor: false).Slice(at, 4).ToArray();
        grabber.Sketch = null;
        var after = grabber.Grab(cursor: false).Slice(at, 3).ToArray();
        Require(drawn is [255, 0, 0, _], $"Recorded frames include the drawings ({string.Join(",", drawn)})");
        Require(after.SequenceEqual(before), "Once the drawings are cleared, the next frames show the screen again");

        static bool TryBlend(SketchLayer layer)
        {
            var target = new byte[2 * 2 * 4];
            layer.BlendInto(target, 2, 2, 8);
            return target[0] == 0 && target[3] == 0 && target[4] == 0;
        }
    }

    private static void RecordingSketchDrawsOverTheArea()
    {
        UseDispatcherContext();
        var sketch = new RecordingSketch(new System.Drawing.Rectangle(0, 0, 300, 200));
        var updates = 0;
        sketch.LayerChanged += _ => updates++;
        try
        {
            sketch.SetDrawing(true);
            Require(sketch.IsVisible && sketch.IsDrawing, "Drawing shows the layer over the recorded area");
            sketch.SetTool(EditorTool.Redact);
            Require(sketch.Editor.Tool == EditorTool.Pen, "Tools that do not suit a live screen are not offered");
            sketch.SetTool(EditorTool.Arrow);
            Require(sketch.Editor.Tool == EditorTool.Arrow, "The chosen tool is used for the next drawing");

            var blank = BitmapSource.Create(300, 200, 96, 96, PixelFormats.Indexed1,
                new BitmapPalette([Colors.Transparent, Colors.Transparent]), new byte[38 * 200], 38);
            sketch.Editor.Reset(blank, new EditJournal(EditJournal.CurrentVersion, [Rectangle(Colors.Red, 30, 30, 120, 90)], [], []));
            PumpWhile(() => sketch.Layer is null);
            Require(sketch.Layer is { Bounds.Left: >= 24 and <= 30 } && updates > 0,
                $"Drawings are prepared for the video as they change ({sketch.Layer?.Bounds})");

            sketch.SetDrawing(false);
            var style = Native.GetExtendedWindowStyle(new WindowInteropHelper(sketch).Handle);
            Require(sketch.IsVisible && (style & 0x20) != 0,
                "With drawing off the drawings stay on screen and clicks pass through to the windows underneath");

            sketch.ClearAll();
            PumpWhile(() => sketch.Layer is not null);
            Require(sketch.Layer is null && !sketch.IsVisible, "Clearing removes the drawings from the screen and the video");
        }
        finally
        {
            sketch.Close();
        }
    }

    /// <summary>Lets the interface thread work while <paramref name="waiting"/> holds, for at most five seconds.</summary>
    private static void PumpWhile(Func<bool> waiting)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (waiting() && DateTime.UtcNow < deadline)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(15), DispatcherPriority.Background, (_, _) => frame.Continue = false,
                Dispatcher.CurrentDispatcher);
            timer.Start();
            Dispatcher.PushFrame(frame);
            timer.Stop();
        }
    }
}
