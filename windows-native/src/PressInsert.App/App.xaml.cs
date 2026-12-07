using System.Windows;
using System.Windows.Threading;
using PressInsert.App.Bootstrap;
using PressInsert.App.Services;
using PressInsert.Win32;

namespace PressInsert.App;

/// <summary>
/// Application lifecycle host for the pure Windows native WPF (.NET 10) PressInsert desktop client.
/// </summary>
public partial class App : Application
{
    private readonly string[] _startupArgs;
    private AppLogger? _logger;
    private SingleInstanceGuard? _singleInstanceGuard;
    private AppController? _controller;
    private int _processExitLogged;

    public App() : this([])
    {
    }

    public App(string[]? startupArgs)
    {
        _startupArgs = startupArgs ?? [];
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var effectiveArgs = _startupArgs.Length > 0 ? _startupArgs : (e.Args ?? []);
        var startupOptions = StartupOptions.Parse(effectiveArgs);

        _logger = new AppLogger();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

        try
        {
            _singleInstanceGuard = new SingleInstanceGuard();
            if (!_singleInstanceGuard.IsPrimaryInstance)
            {
                _logger.Info("App", "Secondary instance detected; waking primary PressInsert instance and exiting.");
                _singleInstanceGuard.NotifyExistingInstance();
                _singleInstanceGuard.Dispose();
                _singleInstanceGuard = null;
                Shutdown(0);
                return;
            }

            _logger.Info(
                "App",
                $"PressInsert native WPF starting (autostart={startupOptions.IsAutoStartLaunch}, minimizedFlag={startupOptions.IsExplicitMinimized}).");
            var services = ServiceBootstrapper.CreateProductionServices(_logger);
            _controller = new AppController(_logger, services);
            MainWindow = _controller.MainWindow;
            _controller.MainWindow.RegisterWakeMessage(_singleInstanceGuard.WakeWindowMessage);
            _controller.Start(effectiveArgs);
            _logger.Info("App", $"PressInsert ready (productionWired={services.IsProductionWired}).");
        }
        catch (Exception ex)
        {
            _logger.Error("App", "Fatal startup failure", ex);
            SafeDispose(_controller);
            _controller = null;
            SafeDispose(_singleInstanceGuard);
            _singleInstanceGuard = null;

            MessageBox.Show(
                $"PressInsert failed to start ({ex.GetType().Name}). See logs for details.",
                "PressInsert",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;

        SafeDispose(_controller);
        _controller = null;

        SafeDispose(_singleInstanceGuard);
        _singleInstanceGuard = null;

        try
        {
            _logger?.Info("App", $"PressInsert exited cleanly (code={e.ApplicationExitCode}).");
        }
        catch
        {
            // Never throw during shutdown.
        }
        SafeDispose(_logger);
        _logger = null;

        base.OnExit(e);
    }

    private static void SafeDispose(IDisposable? disposable)
    {
        if (disposable is null) return;
        try
        {
            disposable.Dispose();
        }
        catch
        {
            // Isolate per-resource cleanup failures so remaining resources still release.
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.Error("UnhandledUI", "Unhandled WPF dispatcher exception", e.Exception);
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            _logger?.Error("UnhandledDomain", $"Unhandled AppDomain exception (terminating={e.IsTerminating})", ex);
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        try
        {
            _logger?.Error("UnhandledTask", "Unobserved background task exception", e.Exception);
            e.SetObserved();
        }
        catch
        {
            // Never throw inside exception diagnostics.
        }
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _processExitLogged, 1) != 0) return;
        try
        {
            _logger?.Info("App", "AppDomain ProcessExit reached.");
        }
        catch
        {
            // Logger may already be disposed during clean shutdown.
        }
    }
}
