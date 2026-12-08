using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Cleanup.Services;

/// <summary>
/// Acrylic drawn by Windows itself (DWM's transient-window material), the same one Windows 11 uses for its own
/// windows. WinUI's in-app acrylic clamps its blur at the window's edges, which smears a light band along the
/// right and bottom edges and a rim around the rounded corners. Here XAML draws only a translucent tint behind the
/// content, and DWM blurs, clips and rounds the backdrop together with the frame, so the edges and corners stay clean.
/// </summary>
internal sealed partial class DwmAcrylicBackdrop : SystemBackdrop
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmsbtAuto = 0;
    private const int DwmsbtTransientWindow = 3;

    // XAML's backdrop slot takes a system (Windows.UI) composition brush, which needs a system dispatcher queue.
    [ThreadStatic] private static Windows.UI.Composition.Compositor? t_compositor;
    [ThreadStatic] private static object? t_queueController;

    private IntPtr _window;
    private ICompositionSupportsSystemBackdrop? _target;
    private bool _dark = true;

    /// <summary>Windows 11 22H2 (build 22621) and later draw a system backdrop behind an app's own content.</summary>
    public static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621);

    public void SetDark(bool dark)
    {
        if (_dark == dark) return;
        _dark = dark;
        if (_target is { } target) target.SystemBackdrop = Tint();
        if (_window != IntPtr.Zero) Apply(enabled: true);
    }

    // The system material alone is lighter and more see-through than the app's surfaces were designed for, so a
    // thin layer of the app's own surface color sits on it. DWM still draws the blur, the edges and the corners.
    private Windows.UI.Composition.CompositionColorBrush Tint() => t_compositor!.CreateColorBrush(_dark
        ? Windows.UI.Color.FromArgb(0x80, WindowMaterials.DarkSurface.R, WindowMaterials.DarkSurface.G, WindowMaterials.DarkSurface.B)
        : Windows.UI.Color.FromArgb(0x60, WindowMaterials.LightSurface.R, WindowMaterials.LightSurface.G, WindowMaterials.LightSurface.B));

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot root)
    {
        base.OnTargetConnected(target, root);
        EnsureSystemDispatcherQueue();
        t_compositor ??= new Windows.UI.Composition.Compositor();
        _target = target;
        if (root.Content is FrameworkElement content) _dark = content.ActualTheme != ElementTheme.Light;
        target.SystemBackdrop = Tint();
        _window = Win32Interop.GetWindowFromWindowId(root.ContentIslandEnvironment.AppWindowId);
        Apply(enabled: true);
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        target.SystemBackdrop = null;
        _target = null;
        if (_window != IntPtr.Zero) Apply(enabled: false);
        _window = IntPtr.Zero;
        base.OnTargetDisconnected(target);
    }

    private void Apply(bool enabled)
    {
        // The whole client area is "frame", so DWM's backdrop shows behind all of it.
        var margins = enabled ? new Margins(-1) : new Margins(0);
        DwmExtendFrameIntoClientArea(_window, ref margins);
        int dark = _dark ? 1 : 0;
        DwmSetWindowAttribute(_window, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
        int type = enabled ? DwmsbtTransientWindow : DwmsbtAuto;
        DwmSetWindowAttribute(_window, DwmwaSystemBackdropType, ref type, sizeof(int));
    }

    private static void EnsureSystemDispatcherQueue()
    {
        if (Windows.System.DispatcherQueue.GetForCurrentThread() is not null || t_queueController is not null) return;
        var options = new DispatcherQueueOptions { Size = Marshal.SizeOf<DispatcherQueueOptions>(), ThreadType = 2 /* current thread */, ApartmentType = 2 /* STA */ };
        Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(options, out IntPtr controller));
        t_queueController = WinRT.MarshalInspectable<object>.FromAbi(controller);
        Marshal.Release(controller);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins(int all)
    {
        public int Left = all, Right = all, Top = all, Bottom = all;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        public int Size;
        public int ThreadType;
        public int ApartmentType;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr window, ref Margins margins);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(DispatcherQueueOptions options, out IntPtr controller);
}
