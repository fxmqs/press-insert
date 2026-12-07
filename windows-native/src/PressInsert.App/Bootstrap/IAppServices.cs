using PressInsert.Core.Contracts;
using PressInsert.Core.Insertion;
using PressInsert.Core.Ocr;

namespace PressInsert.App.Bootstrap;

/// <summary>
/// Aggregate container for all PressInsert.Core and PressInsert.Win32 services
/// consumed by the WPF UI layer.
/// </summary>
public interface IAppServices : IDisposable
{
    IPressInsertDatabase Database { get; }
    IRapidExpressionParser ExpressionParser { get; }
    ITemplateEngine TemplateEngine { get; }
    IInsertSequencePlanner InsertPlanner { get; }
    IArchiveService ArchiveService { get; }
    IFindLostFilesService FindLostFilesService { get; }
    OcrIndexStore OcrIndexStore { get; }
    PasteStackState PasteStack { get; }

    IClipboardEngine ClipboardEngine { get; }
    IClipboardMonitorService ClipboardMonitor { get; }
    IForegroundTracker ForegroundTracker { get; }
    IKeyboardHookService KeyboardHook { get; }
    IGlobalHotkeyService GlobalHotkey { get; }
    IPasteExecutor PasteExecutor { get; }
    ISystemTrayService SystemTray { get; }
    IAutoStartService AutoStart { get; }
    IDwmHelper DwmHelper { get; }
    IOcrService OcrService { get; }

    /// <summary>
    /// True when wired to concrete Core + Win32 implementations; false when running
    /// on the compile-time fallback container.
    /// </summary>
    bool IsProductionWired { get; }
}
