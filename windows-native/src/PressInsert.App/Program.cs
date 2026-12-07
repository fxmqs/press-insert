using System.Runtime.InteropServices;

namespace PressInsert.App;

/// <summary>
/// Explicit entry point ensuring Per-Monitor V2 DPI awareness is locked in
/// BEFORE WPF's <see cref="System.Windows.Application"/> constructor initializes
/// internal Win32 dispatcher windows.
/// </summary>
public static class Program
{
    private static readonly nint DpiAwarenessContextPerMonitorAwareV2 = new(-4);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(nint value);

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            _ = SetProcessDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2);
        }
        catch
        {
            // Ignore on older OS versions where PerMonitorV2 is unavailable.
        }

        var app = new App(args);
        app.InitializeComponent();
        return app.Run();
    }
}
