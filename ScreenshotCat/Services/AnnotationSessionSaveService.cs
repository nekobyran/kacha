using System.Globalization;
using System.Text;
using ScreenshotCat.Models;

namespace ScreenshotCat.Services;

public sealed class AnnotationSessionSaveService
{
    private readonly string _outputDirectory;

    public AnnotationSessionSaveService(string? outputDirectory = null)
    {
        _outputDirectory = outputDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "ScreenshotCat");
        Directory.CreateDirectory(_outputDirectory);
    }

    public AnnotationSessionSaveResult Save(IReadOnlyList<AnnotationSessionComment> comments)
    {
        if (comments.Count == 0)
        {
            throw new InvalidOperationException("请先添加至少一条批注。");
        }

        foreach (var comment in comments)
        {
            if (!File.Exists(comment.SourcePath))
            {
                throw new FileNotFoundException("批注底图不存在。", comment.SourcePath);
            }
        }

        var sessionName = $"annotation-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        var sessionDirectory = Path.Combine(_outputDirectory, sessionName);
        Directory.CreateDirectory(sessionDirectory);

        var imagePaths = new List<string>(comments.Count);
        foreach (var comment in comments)
        {
            var imagePath = Path.Combine(
                sessionDirectory,
                $"annotation-{comment.Index.ToString("D2", CultureInfo.InvariantCulture)}.png");
            RustCore.RenderComment(comment.SourcePath, comment, imagePath);
            imagePaths.Add(imagePath);
        }

        var summary = ComposeSummary(imagePaths, comments);
        var textPath = Path.Combine(sessionDirectory, "annotations.txt");
        File.WriteAllText(textPath, summary, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return new AnnotationSessionSaveResult(imagePaths, summary, textPath);
    }

    private static string ComposeSummary(
        IReadOnlyList<string> imagePaths,
        IReadOnlyList<AnnotationSessionComment> comments)
    {
        var builder = new StringBuilder();
        builder.AppendLine("图片路径：");
        for (var index = 0; index < imagePaths.Count; index++)
        {
            builder.Append(index + 1);
            builder.Append('：');
            builder.AppendLine(imagePaths[index]);
        }

        builder.AppendLine();
        builder.AppendLine("批注内容：");
        foreach (var comment in comments)
        {
            builder.Append(comment.Index);
            builder.Append('：');
            builder.AppendLine(comment.Text.Trim());
        }

        return builder.ToString().TrimEnd();
    }
}
