using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace ScreenshotCat.Services;

// WinUI's default backdrop treats WS_EX_NOACTIVATE windows as inactive.
// Keep the desktop acrylic active while retaining the system theme and contrast policy.
// https://github.com/microsoft/microsoft-ui-xaml/issues/10570
public sealed class ToolbarAcrylicBackdrop : DesktopAcrylicBackdrop
{
    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(target, xamlRoot);
        KeepInputActive(target, xamlRoot);
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(
        ICompositionSupportsSystemBackdrop target,
        XamlRoot xamlRoot)
    {
        base.OnDefaultSystemBackdropConfigurationChanged(target, xamlRoot);
        KeepInputActive(target, xamlRoot);
    }

    private void KeepInputActive(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        var configuration = GetDefaultSystemBackdropConfiguration(target, xamlRoot);
        if (!configuration.IsInputActive)
        {
            configuration.IsInputActive = true;
        }
    }
}
