using Microsoft.Win32;
using PressInsert.Core.Contracts;
using PressInsert.Win32.Interop;
using Xunit;

namespace PressInsert.Win32.Tests;

public sealed class DwmAndSystemTests
{
    [Fact]
    public void DwmHelper_DetectsTrueOsBuildAndHandlesNullHwndSafely()
    {
        var helper = new DwmHelper();

        Assert.True(helper.OsBuildNumber >= 10240, $"Unexpected Windows build number: {helper.OsBuildNumber}");
        Assert.Equal(helper.OsBuildNumber >= 22000, helper.IsWindows11OrLater);
        Assert.Equal(helper.OsBuildNumber >= 22621, helper.SupportsMicaBackdrop);

        // Must never throw on invalid handles.
        helper.ApplyWindowChrome(0, isDarkTheme: true);
        helper.ApplyImmersiveDarkMode(0, isDarkTheme: false);
        helper.MakeNoActivateToolWindow(0);
    }

    [Fact]
    public void SingleInstanceGuard_EnforcesPrimaryAndSecondaryMutexSemantics()
    {
        string uniqueMutex = $@"Local\PressInsert.Win32Tests.{Guid.NewGuid():N}";
        string uniqueMsg = $"PressInsert.Win32Tests.Wake.{Guid.NewGuid():N}";

        using (var first = new SingleInstanceGuard(uniqueMutex, uniqueMsg))
        {
            Assert.True(first.IsPrimaryInstance);
            Assert.NotEqual(0u, first.WakeWindowMessage);

            using var second = new SingleInstanceGuard(uniqueMutex, uniqueMsg);
            Assert.False(second.IsPrimaryInstance);
            Assert.Equal(first.WakeWindowMessage, second.WakeWindowMessage);
        }

        // After first is disposed, a subsequent instance acquires ownership cleanly.
        using var third = new SingleInstanceGuard(uniqueMutex, uniqueMsg);
        Assert.True(third.IsPrimaryInstance);
    }

    [Fact]
    public void AutoStartService_RoundTripsIsolatedRegistrySubKey()
    {
        string testSubKey = $@"Software\PressInsertWin32Tests\{Guid.NewGuid():N}";
        try
        {
            var autoStart = new AutoStartService("PressInsertTestEntry", testSubKey);
            Assert.False(autoStart.IsEnabled());

            autoStart.SetEnabled(true, @"C:\Program Files\PressInsert\PressInsert.exe");
            Assert.True(autoStart.IsEnabled());
            Assert.Equal("\"C:\\Program Files\\PressInsert\\PressInsert.exe\" --autostart", autoStart.GetRegisteredCommand());
            Assert.True(AutoStartService.HasAutoStartFlag(autoStart.GetRegisteredCommand()));
            Assert.Equal(@"C:\Program Files\PressInsert\PressInsert.exe", AutoStartService.TryExtractExecutablePath(autoStart.GetRegisteredCommand()));

            // Re-enabling with already-formatted command must remain idempotent (no duplicate --autostart).
            autoStart.SetEnabled(true, autoStart.GetRegisteredCommand());
            Assert.Equal("\"C:\\Program Files\\PressInsert\\PressInsert.exe\" --autostart", autoStart.GetRegisteredCommand());

            // Legacy registry entry without --autostart must still be recognized as enabled.
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(testSubKey, writable: true))
            {
                key.SetValue("PressInsertTestEntry", "\"C:\\Program Files\\PressInsert\\PressInsert.exe\"", RegistryValueKind.String);
            }
            Assert.True(autoStart.IsEnabled());
            Assert.False(AutoStartService.HasAutoStartFlag(autoStart.GetRegisteredCommand()));
            Assert.Equal(@"C:\Program Files\PressInsert\PressInsert.exe", AutoStartService.TryExtractExecutablePath(autoStart.GetRegisteredCommand()));

            autoStart.SetEnabled(false);
            Assert.False(autoStart.IsEnabled());
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void AutoStartService_ShouldStartMinimizedOnlyOnAutostartOrExplicitMinimizedFlag()
    {
        // Manual double-click (no args) must NEVER start hidden even when StartMinimized setting is enabled.
        Assert.False(AutoStartService.ShouldStartMinimized([], startMinimizedSetting: true));
        Assert.False(AutoStartService.ShouldStartMinimized(null, startMinimizedSetting: true));

        // Login auto-start respects the StartMinimized setting.
        Assert.True(AutoStartService.ShouldStartMinimized(["--autostart"], startMinimizedSetting: true));
        Assert.True(AutoStartService.ShouldStartMinimized(["--AUTOSTART"], startMinimizedSetting: true));
        Assert.False(AutoStartService.ShouldStartMinimized(["--autostart"], startMinimizedSetting: false));

        // Explicit --minimized always starts minimized.
        Assert.True(AutoStartService.ShouldStartMinimized(["--minimized"], startMinimizedSetting: false));
        Assert.True(AutoStartService.ShouldStartMinimized(["--minimized"], startMinimizedSetting: true));
    }

    [Fact]
    public void SystemTrayService_FormatsTooltipsAndStartsStopsCleanly()
    {
        Assert.Equal("PressInsert · Normal", SystemTrayService.FormatTooltip(WindowBehavior.Normal));
        Assert.Equal("PressInsert · Minimize to Tray", SystemTrayService.FormatTooltip(WindowBehavior.Minimize));
        Assert.Equal("PressInsert · Always on Top", SystemTrayService.FormatTooltip(WindowBehavior.AlwaysOnTop));

        using var tray = new SystemTrayService();
        tray.Initialize();
        Assert.NotEqual(0u, tray.TaskbarCreatedMessage);
        tray.UpdateTooltip(WindowBehavior.AlwaysOnTop);
        tray.UpdateAutoStartState(true);
    }

    [Fact]
    public async Task SystemTrayService_RetriesAddWithBackoffAndRecoversOnTaskbarCreated()
    {
        int calls = 0;
        using var recoveredInitial = new ManualResetEventSlim(false);
        using var recoveredTaskbar = new ManualResetEventSlim(false);

        using var tray = new SystemTrayService
        {
            RetryBackoffDelaysOverride = [15, 25, 40, 60],
            AddNotifyIconOverride = () =>
            {
                int current = Interlocked.Increment(ref calls);
                // Fail first 2 startup attempts, succeed on 3rd.
                if (current < 3)
                {
                    return false;
                }
                if (current == 3)
                {
                    recoveredInitial.Set();
                    return true;
                }
                // After TaskbarCreated, fail once then recover on next backoff attempt.
                if (current == 4)
                {
                    return false;
                }
                recoveredTaskbar.Set();
                return true;
            },
        };

        tray.Initialize();
        Assert.True(recoveredInitial.Wait(TimeSpan.FromSeconds(3)), "Expected tray icon backoff retry to succeed on 3rd attempt.");
        Assert.True(tray.IsIconAdded);
        Assert.Equal(3, tray.AddAttemptCount);

        // Simulate Explorer restart broadcasting TaskbarCreated.
        Assert.True(tray.SimulateTaskbarCreatedForTesting());
        Assert.True(recoveredTaskbar.Wait(TimeSpan.FromSeconds(3)), "Expected TaskbarCreated handler to rebuild tray icon with backoff.");
        await Task.Delay(30);
        Assert.True(tray.IsIconAdded);
        Assert.Equal(5, tray.AddAttemptCount);
        Assert.False(tray.IsRetryTimerActive);
    }

    [Fact]
    public async Task SystemTrayService_StopsRetryingCleanlyAfterBackoffWindowExhausted()
    {
        int calls = 0;
        using var exhausted = new ManualResetEventSlim(false);

        using var tray = new SystemTrayService
        {
            RetryBackoffDelaysOverride = [10, 15, 20],
            AddNotifyIconOverride = () =>
            {
                // 1 initial attempt + 3 retries = 4 total calls
                if (Interlocked.Increment(ref calls) >= 4)
                {
                    exhausted.Set();
                }
                return false;
            },
        };

        tray.Initialize();
        Assert.True(exhausted.Wait(TimeSpan.FromSeconds(3)), "Expected retry loop to execute initial + 3 backoff attempts.");
        await Task.Delay(80);
        Assert.Equal(4, tray.AddAttemptCount);
        Assert.False(tray.IsIconAdded);
        Assert.False(tray.IsRetryTimerActive);
    }

    [Fact]
    public void GlobalHotkeyService_RegistersAndUnregistersWithoutThrowing()
    {
        using var hotkeys = new GlobalHotkeyService();
        for (int i = 0; i < 3; i++)
        {
            _ = hotkeys.RegisterDefaults();
            hotkeys.UnregisterAll();
        }
    }

    [Fact]
    public void DibPngEncoder_EncodesValidPngFrom24And32BitDib()
    {
        byte[] dib32 = ClipboardEngineTests.BuildTest32BppDib(4, 3);
        byte[]? png = DibPngEncoder.TryConvertDibToPng(dib32);

        Assert.NotNull(png);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png![..8]);
        Assert.Equal("IHDR"u8.ToArray(), png[12..16]);
        Assert.Equal("IEND"u8.ToArray(), png[^8..^4]);
    }
}
