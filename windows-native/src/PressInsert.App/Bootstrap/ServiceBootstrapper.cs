using PressInsert.App.Services;
using PressInsert.Core.Contracts;
using PressInsert.Core.Data;
using PressInsert.Core.ImportExport;
using PressInsert.Core.Insertion;
using PressInsert.Core.Ocr;
using PressInsert.Core.Parsing;
using PressInsert.Core.Templates;
using PressInsert.Win32;

namespace PressInsert.App.Bootstrap;

/// <summary>
/// Single isolated DI composition root wiring <c>PressInsert.Core</c> and <c>PressInsert.Win32</c>
/// concrete implementations behind <see cref="IAppServices"/>.
/// </summary>
public static class ServiceBootstrapper
{
    public static IAppServices CreateProductionServices(AppLogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        logger.Info("Bootstrap", "Wiring production PressInsert.Core + PressInsert.Win32 service graph.");

        var database = new PressInsertDatabase();
        var dataPaths = new DataPaths(database.AppDataDirectory, database.DatabasePath);
        var ocrIndexStore = new OcrIndexStore(dataPaths.OcrCachePath);
        var pasteStack = new PasteStackState();
        var expressionParser = new RapidExpressionParser();
        var templateEngine = new TemplateEngine();
        var insertPlanner = new InsertSequencePlanner(templateEngine);
        var archiveService = new PressInsertArchiveService(database);
        var findLostFilesService = new FindLostFilesService(database);

        var dwmHelper = new DwmHelper();
        var autoStart = new AutoStartService();
        var foregroundTracker = new ForegroundTracker();
        var clipboardEngine = new ClipboardEngine();
        // Per #20/#21 parity audit: PressInsertDatabase.UpsertClipboardContent already persists
        // ImageBytes into clipboard_media_files/, so keep clipboardMediaDirectory null to avoid duplicate files.
        var clipboardMonitor = new ClipboardMonitorService(clipboardEngine, clipboardMediaDirectory: null);
        var keyboardHook = new KeyboardHookService(expressionParser, InsertTimingConfig.Default.TriggerBufferIdleResetSeconds);
        var globalHotkey = new GlobalHotkeyService();
        var ocrService = new WindowsOcrService();
        var pasteExecutor = new PasteExecutor(
            database,
            templateEngine,
            insertPlanner,
            clipboardEngine,
            clipboardMonitor,
            foregroundTracker,
            keyboardHook,
            InsertTimingConfig.Default,
            ocrTextLookup: ocrIndexStore.GetValidTextOrNull);
        var systemTray = new SystemTrayService(autoStart);

        return new ProductionAppServices(
            database,
            expressionParser,
            templateEngine,
            insertPlanner,
            archiveService,
            findLostFilesService,
            ocrIndexStore,
            pasteStack,
            clipboardEngine,
            clipboardMonitor,
            foregroundTracker,
            keyboardHook,
            globalHotkey,
            pasteExecutor,
            systemTray,
            autoStart,
            dwmHelper,
            ocrService);
    }

    private sealed class ProductionAppServices(
        IPressInsertDatabase database,
        IRapidExpressionParser expressionParser,
        ITemplateEngine templateEngine,
        IInsertSequencePlanner insertPlanner,
        IArchiveService archiveService,
        IFindLostFilesService findLostFilesService,
        OcrIndexStore ocrIndexStore,
        PasteStackState pasteStack,
        ClipboardEngine clipboardEngine,
        IClipboardMonitorService clipboardMonitor,
        IForegroundTracker foregroundTracker,
        IKeyboardHookService keyboardHook,
        IGlobalHotkeyService globalHotkey,
        IPasteExecutor pasteExecutor,
        ISystemTrayService systemTray,
        IAutoStartService autoStart,
        IDwmHelper dwmHelper,
        IOcrService ocrService) : IAppServices
    {
        private readonly ClipboardEngine _clipboardEngineDisposable = clipboardEngine;
        private bool _disposed;

        public IPressInsertDatabase Database { get; } = database;
        public IRapidExpressionParser ExpressionParser { get; } = expressionParser;
        public ITemplateEngine TemplateEngine { get; } = templateEngine;
        public IInsertSequencePlanner InsertPlanner { get; } = insertPlanner;
        public IArchiveService ArchiveService { get; } = archiveService;
        public IFindLostFilesService FindLostFilesService { get; } = findLostFilesService;
        public OcrIndexStore OcrIndexStore { get; } = ocrIndexStore;
        public PasteStackState PasteStack { get; } = pasteStack;
        public IClipboardEngine ClipboardEngine => _clipboardEngineDisposable;
        public IClipboardMonitorService ClipboardMonitor { get; } = clipboardMonitor;
        public IForegroundTracker ForegroundTracker { get; } = foregroundTracker;
        public IKeyboardHookService KeyboardHook { get; } = keyboardHook;
        public IGlobalHotkeyService GlobalHotkey { get; } = globalHotkey;
        public IPasteExecutor PasteExecutor { get; } = pasteExecutor;
        public ISystemTrayService SystemTray { get; } = systemTray;
        public IAutoStartService AutoStart { get; } = autoStart;
        public IDwmHelper DwmHelper { get; } = dwmHelper;
        public IOcrService OcrService { get; } = ocrService;
        public bool IsProductionWired => true;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            SafeDispose(SystemTray);
            SafeDispose(GlobalHotkey);
            SafeDispose(KeyboardHook);
            SafeDispose(ClipboardMonitor);
            SafeDispose(ForegroundTracker);
            SafeDispose(_clipboardEngineDisposable);
            SafeDispose(Database);
        }

        private static void SafeDispose(IDisposable resource)
        {
            try
            {
                resource.Dispose();
            }
            catch
            {
                // Isolate individual disposal faults so remaining native handles & DB still release cleanly.
            }
        }
    }
}
