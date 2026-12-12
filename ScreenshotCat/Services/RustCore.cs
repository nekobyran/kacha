using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using ScreenshotCat.Models;

namespace ScreenshotCat.Services;

internal static partial class RustCore
{
    [LibraryImport("kacha_winui", EntryPoint = "kacha_render", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Render(string job);

    [LibraryImport("kacha_winui", EntryPoint = "kacha_free")]
    private static partial void Free(nint result);

    private static string Run(string source, JsonArray point, string? output = null,
        JsonArray? rect = null, int? index = null, JsonArray? shapes = null, JsonArray? notes = null)
    {
        var job = new JsonObject
        {
            ["source"] = source, ["output"] = output,
            ["font"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "segoeuib.ttf"),
            ["point"] = point, ["rect"] = rect, ["index"] = index,
            ["shapes"] = shapes ?? new JsonArray(), ["notes"] = notes ?? new JsonArray()
        };
        var result = Render(job.ToJsonString());
        try
        {
            var value = Marshal.PtrToStringUTF8(result)!;
            if (value.StartsWith('!')) throw new InvalidOperationException(value[1..]);
            return value;
        }
        finally { Free(result); }
    }

    public static void RenderComment(string sourcePath, AnnotationSessionComment comment, string outputPath)
    {
        var r = comment.Selection;
        Run(sourcePath, new JsonArray(comment.Anchor.X, comment.Anchor.Y), outputPath,
            new JsonArray(r.X, r.Y, r.Width, r.Height), comment.Index);
    }

    public static void SaveScreenshot(CaptureResult capture, Rectangle rect, IReadOnlyList<Annotation> annotations,
        IReadOnlyList<MarkerNote> markers, string path)
    {
        var shapes = new JsonArray();
        foreach (var a in annotations)
            shapes.Add(new JsonArray(a.Kind == AnnotationKind.Arrow, a.Start.X, a.Start.Y, a.End.X, a.End.Y, a.ColorArgb));
        var notes = new JsonArray();
        foreach (var n in markers)
            notes.Add(new JsonArray(n.Index, n.Position.X, n.Position.Y));
        var bounds = capture.MonitorBounds;
        Run(capture.PreviewPath, new JsonArray(bounds.Left, bounds.Top), path,
            new JsonArray(rect.Left, rect.Top, rect.Width, rect.Height), shapes: shapes, notes: notes);
    }

    public static Rectangle? DetectCard(CaptureResult capture, Point screen)
    {
        var bounds = capture.MonitorBounds;
        var result = Run(capture.PreviewPath, new JsonArray(screen.X - bounds.Left, screen.Y - bounds.Top));
        if (result.Length == 0) return null;
        var r = Array.ConvertAll(result.Split(','), int.Parse);
        return new Rectangle(bounds.Left + r[0], bounds.Top + r[1], r[2], r[3]);
    }
}
