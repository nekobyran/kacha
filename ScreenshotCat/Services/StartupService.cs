using Microsoft.Win32;

namespace ScreenshotCat.Services;

public sealed class StartupService
{
    public const string StartupArgument = "--startup";

    public bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        return string.Equals(key?.GetValue("kacha") as string,
            $"\"{Environment.ProcessPath}\" {StartupArgument}", StringComparison.OrdinalIgnoreCase);
    }
}
