using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ScreenshotCat.Services;

internal static class AnnotationDialogs
{
    public static volatile bool Showing;

    public static Task<ContentDialogResult> ConfirmExitAsync(XamlRoot root) =>
        ShowAsync(root, "要保存批注再退出吗？", "尚未按回车的文字也会保存。放弃后无法恢复本次批注。",
            "保存并退出", "继续编辑", "放弃批注");

    public static async Task<ContentDialogResult> ShowAsync(XamlRoot root, string title, string message,
        string primary, string cancel, string secondary = "")
    {
        if (Showing) return ContentDialogResult.None;
        Showing = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = title, Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = primary, CloseButtonText = cancel, SecondaryButtonText = secondary,
                DefaultButton = ContentDialogButton.Close
            };
            return await dialog.ShowAsync();
        }
        finally { Showing = false; }
    }
}
