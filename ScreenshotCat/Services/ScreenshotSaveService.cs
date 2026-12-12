using System.Drawing;
using ScreenshotCat.Models;
using System.Globalization;
using System.Text;

namespace ScreenshotCat.Services;

public sealed class ScreenshotSaveService
{
    private readonly string _outputDirectory;

    public ScreenshotSaveService(string? outputDirectory = null)
    {
        _outputDirectory = outputDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "ScreenshotCat");
        Directory.CreateDirectory(_outputDirectory);
    }

    public SaveResult Save(
        CaptureResult capture,
        Rectangle selectionScreenRect,
        IReadOnlyList<Annotation> annotations,
        IReadOnlyList<MarkerNote> markerNotes)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var imagePath = Path.Combine(_outputDirectory, $"shot-{stamp}-{Guid.NewGuid().ToString("N")[..6]}.png");
        RustCore.SaveScreenshot(capture, selectionScreenRect, annotations, markerNotes, imagePath);

        var noteText = ComposeMarkerNotes(markerNotes);

        var logPath = Path.Combine(_outputDirectory, "annotations.txt");
        File.AppendAllText(logPath, $"{imagePath} 批注:{noteText}{Environment.NewLine}");
        return new SaveResult(imagePath, noteText, logPath);
    }

    private static string ComposeMarkerNotes(IReadOnlyList<MarkerNote> markerNotes)
    {
        if (markerNotes.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        for (var i = 0; i < markerNotes.Count; i++)
        {
            var note = markerNotes[i];
            builder.Append(i == 0 ? string.Empty : Environment.NewLine);
            builder.Append(note.Index.ToString(CultureInfo.InvariantCulture));
            builder.Append(". ");
            builder.Append(note.Text.Trim());
        }

        return builder.ToString();
    }
}
