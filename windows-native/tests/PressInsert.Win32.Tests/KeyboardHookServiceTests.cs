using System.Text;
using PressInsert.Core.Contracts;
using PressInsert.Core.Parsing;
using PressInsert.Win32.Interop;
using Xunit;

namespace PressInsert.Win32.Tests;

public sealed class KeyboardHookServiceTests
{
    [Fact]
    public void ProcessKeyEvent_DetectsTriggerSwallowsEnterAndResetsBuffer()
    {
        using var hook = new KeyboardHookService(new StubRapidParser(), idleResetSeconds: 8);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        nint targetHwnd = new(0x1001);

        Assert.False(hook.ProcessKeyEvent(0, '*', false, false, targetHwnd, false, now, out _));
        Assert.False(hook.ProcessKeyEvent(0, '-', false, false, targetHwnd, false, now, out _));
        Assert.False(hook.ProcessKeyEvent(0, '4', false, false, targetHwnd, false, now, out _));
        Assert.False(hook.ProcessKeyEvent(0, '2', false, false, targetHwnd, false, now, out _));

        bool swallowed = hook.ProcessKeyEvent(
            NativeMethods.VK_RETURN,
            null,
            isInjected: false,
            isShortcutModifierPressed: false,
            foregroundHwnd: targetHwnd,
            isOwnProcessForeground: false,
            now,
            out DirectTriggerDetectedEventArgs? detected);

        Assert.True(swallowed);
        Assert.NotNull(detected);
        Assert.Equal(targetHwnd, detected!.ForegroundHwnd);
        Assert.Equal("*-", detected.Expression.Prefix);
        Assert.Equal(4, detected.Expression.TriggerCharCount);
        Assert.Equal(string.Empty, hook.GetBufferSnapshotForTesting());
    }

    [Fact]
    public void ProcessKeyEvent_ClearsOnWindowSwitchIdleTimeoutOwnProcessAndSupportsBackspace()
    {
        using var hook = new KeyboardHookService(new StubRapidParser(), idleResetSeconds: 8);
        DateTimeOffset t0 = DateTimeOffset.UtcNow;
        nint hwndA = new(0x2001);
        nint hwndB = new(0x2002);

        // Type "*-12", backspace -> "*-1"
        hook.ProcessKeyEvent(0, '*', false, false, hwndA, false, t0, out _);
        hook.ProcessKeyEvent(0, '-', false, false, hwndA, false, t0, out _);
        hook.ProcessKeyEvent(0, '1', false, false, hwndA, false, t0, out _);
        hook.ProcessKeyEvent(0, '2', false, false, hwndA, false, t0, out _);
        hook.ProcessKeyEvent(NativeMethods.VK_BACK, null, false, false, hwndA, false, t0, out _);
        Assert.Equal("*-1", hook.GetBufferSnapshotForTesting());

        // Switching foreground window clears stale buffer
        hook.ProcessKeyEvent(0, '9', false, false, hwndB, false, t0.AddSeconds(1), out _);
        Assert.Equal("9", hook.GetBufferSnapshotForTesting());

        // Idle timeout (> 8s) clears buffer before appending next char
        hook.ProcessKeyEvent(0, '-', false, false, hwndB, false, t0.AddSeconds(10), out _);
        Assert.Equal("-", hook.GetBufferSnapshotForTesting());

        // Own process foreground clears buffer
        hook.ProcessKeyEvent(0, 'a', false, false, hwndB, isOwnProcessForeground: true, t0.AddSeconds(11), out _);
        Assert.Equal(string.Empty, hook.GetBufferSnapshotForTesting());
    }

    [Fact]
    public void ProcessKeyEvent_RespectsInjectedFilterModifiersAndSuspendCapture()
    {
        using var hook = new KeyboardHookService(new StubRapidParser(), idleResetSeconds: 8)
        {
            AllowInjectedEvents = false,
        };
        DateTimeOffset now = DateTimeOffset.UtcNow;
        nint hwnd = new(0x3001);

        // Injected keys ignored by default
        hook.ProcessKeyEvent(0, '*', isInjected: true, false, hwnd, false, now, out _);
        Assert.Equal(string.Empty, hook.GetBufferSnapshotForTesting());

        // Allowing injected keys lets them through
        hook.AllowInjectedEvents = true;
        hook.ProcessKeyEvent(0, '*', isInjected: true, false, hwnd, false, now, out _);
        Assert.Equal("*", hook.GetBufferSnapshotForTesting());

        // Shortcut modifiers (Ctrl/Alt/Win) skipped
        hook.ProcessKeyEvent(0, 'c', isInjected: false, isShortcutModifierPressed: true, hwnd, false, now, out _);
        Assert.Equal("*", hook.GetBufferSnapshotForTesting());

        // Nested SuspendCapture guards suppress capture completely
        using (hook.SuspendCapture())
        {
            using (hook.SuspendCapture())
            {
                hook.ProcessKeyEvent(0, '-', false, false, hwnd, false, now, out _);
                Assert.Equal("*", hook.GetBufferSnapshotForTesting());
            }
            // Still suspended while outer guard is held
            hook.ProcessKeyEvent(0, '-', false, false, hwnd, false, now, out _);
            Assert.Equal("*", hook.GetBufferSnapshotForTesting());
        }

        // Resumed after all guards disposed
        hook.ProcessKeyEvent(0, '-', false, false, hwnd, false, now, out _);
        Assert.Equal("*-", hook.GetBufferSnapshotForTesting());
    }

    [Fact]
    public void UpdateModifierState_TracksFifoShiftAndShortcutModifiersAcrossKeyDownAndKeyUp()
    {
        using var hook = new KeyboardHookService(new StubRapidParser());

        Assert.True(hook.UpdateModifierState(NativeMethods.VK_LSHIFT, isKeyDown: true));
        Assert.True(hook.IsShiftActive());
        Assert.False(hook.IsShortcutModifierActive());

        Assert.True(hook.UpdateModifierState(NativeMethods.VK_LSHIFT, isKeyDown: false));
        Assert.False(hook.IsShiftActive());

        Assert.True(hook.UpdateModifierState(NativeMethods.VK_LCONTROL, isKeyDown: true));
        Assert.True(hook.UpdateModifierState(NativeMethods.VK_LMENU, isKeyDown: true));
        Assert.True(hook.IsShortcutModifierActive());

        Assert.True(hook.UpdateModifierState(NativeMethods.VK_LMENU, isKeyDown: false));
        Assert.True(hook.IsShortcutModifierActive()); // Ctrl still held

        Assert.True(hook.UpdateModifierState(NativeMethods.VK_LCONTROL, isKeyDown: false));
        Assert.False(hook.IsShortcutModifierActive());

        // Non-modifier keys must return false so HookCallback processes them normally.
        Assert.False(hook.UpdateModifierState(NativeMethods.VK_RETURN, isKeyDown: true));
    }

    [Fact]
    public void UpdateModifierState_GenericModifierDownReleasedByLeftModifierUpDoesNotStick()
    {
        using var hook = new KeyboardHookService(new StubRapidParser());

        Assert.True(hook.UpdateModifierState(NativeMethods.VK_CONTROL, isKeyDown: true));
        Assert.True(hook.IsShortcutModifierActive());
        Assert.True(hook.UpdateModifierState(NativeMethods.VK_LCONTROL, isKeyDown: false));
        Assert.False(hook.IsShortcutModifierActive());

        Assert.True(hook.UpdateModifierState(NativeMethods.VK_SHIFT, isKeyDown: true));
        Assert.True(hook.IsShiftActive());
        Assert.True(hook.UpdateModifierState(NativeMethods.VK_LSHIFT, isKeyDown: false));
        Assert.False(hook.IsShiftActive());

        Assert.True(hook.UpdateModifierState(NativeMethods.VK_MENU, isKeyDown: true));
        Assert.True(hook.IsShortcutModifierActive());
        Assert.True(hook.UpdateModifierState(NativeMethods.VK_LMENU, isKeyDown: false));
        Assert.False(hook.IsShortcutModifierActive());
    }

    [Fact]
    public void MapVirtualKeyToChar_DecodesDirectInsertSymbolsAndUnicodePackets()
    {
        // Standard US/zh-CN hardware VKs for Direct Insert trigger symbols (-, _, =, +, *)
        Assert.Equal('-', KeyboardHookService.MapVirtualKeyToChar(0xBD, 0, shiftPressed: false, foregroundHwnd: 0));
        Assert.Equal('_', KeyboardHookService.MapVirtualKeyToChar(0xBD, 0, shiftPressed: true, foregroundHwnd: 0));
        Assert.Equal('=', KeyboardHookService.MapVirtualKeyToChar(0xBB, 0, shiftPressed: false, foregroundHwnd: 0));
        Assert.Equal('+', KeyboardHookService.MapVirtualKeyToChar(0xBB, 0, shiftPressed: true, foregroundHwnd: 0));
        Assert.Equal('*', KeyboardHookService.MapVirtualKeyToChar(0x38, 0, shiftPressed: true, foregroundHwnd: 0));

        // KEYEVENTF_UNICODE (VK_PACKET = 0xE7) passes UTF-16 code unit via scanCode
        Assert.Equal('*', KeyboardHookService.MapVirtualKeyToChar(0xE7, '*', shiftPressed: false, foregroundHwnd: 0));
        Assert.Equal('_', KeyboardHookService.MapVirtualKeyToChar(0xE7, '_', shiftPressed: false, foregroundHwnd: 0));
        Assert.Null(KeyboardHookService.MapVirtualKeyToChar(0xE7, '\r', shiftPressed: false, foregroundHwnd: 0));
    }

    [Fact]
    public void StartAndStop_InstallsAndUnhooksRealLowLevelKeyboardHook()
    {
        using var hook = new KeyboardHookService(new StubRapidParser());
        hook.Start();
        Assert.True(hook.IsInstalled);

        hook.Stop();
        Assert.False(hook.IsInstalled);
    }

    [Fact]
    public void HookCallback_IsolatesManagedExceptionsAndStillCallsNextHook()
    {
        using var hook = new KeyboardHookService(new StubRapidParser());
        int nextHookCalls = 0;
        hook.CallNextHookOverrideForTesting = (_, _, _) =>
        {
            nextHookCalls++;
            return new nint(42);
        };
        hook.HookCallbackFaultInjectionForTesting = () => throw new InvalidOperationException("Simulated callback fault");

        nint result = hook.InvokeHookCallbackForTesting(0, NativeMethods.WM_KEYDOWN, 0);

        Assert.Equal(new nint(42), result);
        Assert.Equal(1, nextHookCalls);
    }

    [Fact]
    public void IgnoredProcessBlacklist_FiltersDefaultRemoteDesktopAndCustomGameProcesses()
    {
        using var hook = new KeyboardHookService(new StubRapidParser());

        Assert.True(hook.IsIgnoredProcessName("mstsc.exe"));
        Assert.True(hook.IsIgnoredProcessName("MSTSC"));
        Assert.True(hook.IsIgnoredProcessName(@"C:\Windows\System32\mstsc.exe"));
        Assert.False(hook.IsIgnoredProcessName("notepad.exe"));

        hook.SetIgnoredProcesses(["Valorant.exe", "cs2"]);
        Assert.True(hook.IsIgnoredProcessName("valorant.exe"));
        Assert.True(hook.IsIgnoredProcessName("cs2.exe"));
        Assert.False(hook.IsIgnoredProcessName("mstsc.exe"));

        DateTimeOffset t0 = DateTimeOffset.UtcNow;
        nint targetHwnd = new(0x3333);

        // Build buffer normally, then simulate ignored foreground app clearing buffer without triggering.
        hook.ProcessKeyEvent(0x38, '*', false, false, targetHwnd, false, t0, out _);
        hook.ProcessKeyEvent(0xBD, '-', false, false, targetHwnd, false, t0.AddMilliseconds(5), out _);
        hook.ProcessKeyEvent(0x31, '1', false, false, targetHwnd, false, t0.AddMilliseconds(10), out _);
        Assert.Equal("*-1", hook.GetBufferSnapshotForTesting());

        bool swallow = hook.ProcessKeyEvent(
            NativeMethods.VK_RETURN,
            null,
            isInjected: false,
            isShortcutModifierPressed: false,
            foregroundHwnd: targetHwnd,
            isOwnProcessForeground: false,
            now: t0.AddMilliseconds(15),
            out DirectTriggerDetectedEventArgs? detected,
            isIgnoredProcessForeground: true);

        Assert.False(swallow);
        Assert.Null(detected);
        Assert.Equal(string.Empty, hook.GetBufferSnapshotForTesting());
    }

    [Fact]
    public void TriggerBufferChanged_StreamsActivePrefixWithoutLeakingPriorTextAndClearsOnEscapeOrEnter()
    {
        using var hook = new KeyboardHookService(new RapidExpressionParser());
        var events = new List<TriggerBufferChangedEventArgs>();
        hook.TriggerBufferChanged += (_, args) => events.Add(args);

        DateTimeOffset t = DateTimeOffset.UtcNow;
        nint hwnd = new(0x4444);

        // Regular typing before prefix must emit zero autocomplete events.
        foreach (char ch in "secret ")
        {
            hook.ProcessKeyEvent(0x41, ch, false, false, hwnd, false, t, out _);
            t = t.AddMilliseconds(5);
        }
        Assert.Empty(events);

        // Typing "--fb" streams only the active trigger slice, never prior text.
        foreach (char ch in "--fb")
        {
            hook.ProcessKeyEvent(0x41, ch, false, false, hwnd, false, t, out _);
            t = t.AddMilliseconds(5);
        }

        Assert.Equal(3, events.Count);
        Assert.Equal("--", events[0].Buffer);
        Assert.Equal(TriggerMode.Standard, events[0].PrefixMode);
        Assert.Equal(hwnd, events[0].ForegroundHwnd);
        Assert.Equal("--f", events[1].Buffer);
        Assert.Equal("--fb", events[2].Buffer);

        // Escape clears buffer and notifies UI to dismiss caret popup.
        hook.ProcessKeyEvent(NativeMethods.VK_ESCAPE, null, false, false, hwnd, false, t.AddMilliseconds(5), out _);
        Assert.Equal(4, events.Count);
        Assert.Equal(string.Empty, events[3].Buffer);
        Assert.Null(events[3].PrefixMode);

        // PlainText prefix "=-a" then Enter emits trigger and dismisses popup.
        foreach (char ch in "=-a")
        {
            hook.ProcessKeyEvent(0x41, ch, false, false, hwnd, false, t.AddMilliseconds(10), out _);
            t = t.AddMilliseconds(10);
        }
        bool swallowed = hook.ProcessKeyEvent(NativeMethods.VK_RETURN, null, false, false, hwnd, false, t.AddMilliseconds(10), out DirectTriggerDetectedEventArgs? detected);
        Assert.True(swallowed);
        Assert.NotNull(detected);
        Assert.Equal(TriggerMode.PlainText, detected!.Expression.Mode);
        Assert.Equal(string.Empty, events[^1].Buffer);
        Assert.Null(events[^1].PrefixMode);
    }

    private sealed class StubRapidParser : IRapidExpressionParser
    {
        public ParsedTriggerExpression? ExtractDirectTrigger(string buffer)
        {
            foreach (string prefix in PressInsertConstants.TriggerPrefixes)
            {
                int idx = buffer.LastIndexOf(prefix, StringComparison.Ordinal);
                if (idx < 0) continue;
                string expr = buffer[(idx + prefix.Length)..];
                if (long.TryParse(expr, out long id) && id > 0)
                {
                    return new ParsedTriggerExpression(prefix, [RapidToken.FromId(id)], prefix.Length + expr.Length);
                }
            }
            return null;
        }

        public IReadOnlyList<RapidToken>? ParseExpression(string expression) => null;
        public bool IsValidRapidAlias(string? alias, out string? errorMessage) { errorMessage = null; return true; }

        public string AppendBufferCharWithLimit(string buffer, char ch, int maxUtf8Bytes = 128)
        {
            string next = buffer + ch;
            while (Encoding.UTF8.GetByteCount(next) > maxUtf8Bytes && next.Length > 0)
            {
                next = next[1..];
            }
            return next;
        }
    }
}
