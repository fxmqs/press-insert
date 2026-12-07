using PressInsert.Core.Contracts;

namespace PressInsert.Win32;

/// <summary>
/// Background adaptive clipboard monitor (<c>250 -> 500 -> 750 -> 1000ms</c>) driven by
/// <c>GetClipboardSequenceNumber</c> with ref-counted RAII pause guards that resync the sequence
/// number on resume so self-pastes and snapshot restores are never captured.
/// Enforces K8 capture/privacy decoupling: sensitive clipboard interception runs ONLY while
/// <see cref="CaptureStatus"/> is <see cref="ClipboardCaptureStatus.Listening"/> and
/// <see cref="IsPrivacyShieldEnabled"/> is <c>true</c>; paused monitors never emit fake blocks.
/// </summary>
public sealed class ClipboardMonitorService : IClipboardMonitorService
{
    private static readonly int[] BackoffIntervalsMs = [250, 500, 750, 1000];
    private const int ConsecutiveReadErrorsForFaulted = 5;

    private readonly IClipboardEngine _clipboardEngine;
    private readonly string? _clipboardMediaDirectory;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _readerGate = new(1, 1);

    private Thread? _workerThread;
    private CancellationTokenSource? _runCts;
    private volatile bool _isRunning;
    private volatile bool _isPrivacyShieldEnabled = true;
    private volatile bool _hasEverStarted;
    private volatile bool _isFaulted;
    private int _pauseRefCount;
    private uint _lastObservedSequence;
    private string[] _additionalBlockedProcesses = [];
    private bool _disposed;

    // Internal test seam for deterministic privacy shield tests without mutating host processes.
    internal Func<(bool Blocked, string? Reason, string? SourceProcess)>? PrivacyCheckOverrideForTesting { get; set; }

    public bool IsRunning => _isRunning;

    public ClipboardCaptureStatus CaptureStatus
    {
        get
        {
            if (_isFaulted)
            {
                return ClipboardCaptureStatus.Faulted;
            }

            if (!_hasEverStarted)
            {
                return ClipboardCaptureStatus.Unknown;
            }

            if (!_isRunning || Volatile.Read(ref _pauseRefCount) > 0)
            {
                return ClipboardCaptureStatus.Paused;
            }

            return ClipboardCaptureStatus.Listening;
        }
    }

    public bool IsPrivacyShieldEnabled
    {
        get => _isPrivacyShieldEnabled;
        set => _isPrivacyShieldEnabled = value;
    }

    public IReadOnlyCollection<string> AdditionalBlockedProcesses
    {
        get
        {
            lock (_sync)
            {
                return _additionalBlockedProcesses.ToArray();
            }
        }
    }

    public event EventHandler<ClipboardCapturedItem>? ClipboardChanged;
    public event EventHandler<ClipboardPrivacyBlockedEventArgs>? SensitiveClipboardBlocked;

    public ClipboardMonitorService(IClipboardEngine clipboardEngine, string? clipboardMediaDirectory = null)
    {
        _clipboardEngine = clipboardEngine ?? throw new ArgumentNullException(nameof(clipboardEngine));
        _clipboardMediaDirectory = string.IsNullOrWhiteSpace(clipboardMediaDirectory)
            ? null
            : clipboardMediaDirectory.Trim();
    }

    public void SetAdditionalBlockedProcesses(IEnumerable<string>? processNames)
    {
        string[] normalized = processNames is null
            ? []
            : processNames.Where(static p => !string.IsNullOrWhiteSpace(p))
                .Select(static p => p.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        lock (_sync)
        {
            _additionalBlockedProcesses = normalized;
        }
    }

    public void Start()
    {
        while (true)
        {
            Thread? lingeringThread;
            CancellationTokenSource? lingeringCts;

            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_isRunning)
                {
                    return;
                }

                if (_workerThread is null || !_workerThread.IsAlive)
                {
                    _workerThread = null;
                    _lastObservedSequence = _clipboardEngine.GetSequenceNumber();
                    var cts = new CancellationTokenSource();
                    _runCts = cts;
                    _isFaulted = false;
                    _hasEverStarted = true;
                    _isRunning = true;

                    var thread = new Thread(() => MonitorLoop(cts))
                    {
                        IsBackground = true,
                        Name = "PressInsert-ClipboardMonitor",
                    };
                    _workerThread = thread;
                    thread.Start();
                    return;
                }

                // A previous stopping worker is still unwinding; cancel & wait outside the lock
                // before spawning a replacement so two monitor threads never coexist.
                lingeringThread = _workerThread;
                lingeringCts = _runCts;
            }

            try
            {
                lingeringCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed by exiting worker.
            }

            if (lingeringThread != Thread.CurrentThread)
            {
                lingeringThread.Join(TimeSpan.FromSeconds(2));
            }
            else
            {
                return;
            }
        }
    }

    public void Stop()
    {
        Thread? thread;
        CancellationTokenSource? cts;
        lock (_sync)
        {
            if (!_isRunning && _workerThread is null)
            {
                if (_hasEverStarted)
                {
                    _isFaulted = false;
                }
                return;
            }
            _isRunning = false;
            _isFaulted = false;
            cts = _runCts;
            thread = _workerThread;
            _runCts = null;
            // Keep _workerThread populated until the thread has actually exited so a subsequent
            // Start() cannot launch a concurrent second reader while the previous one is blocked.
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed by worker thread teardown.
        }

        if (thread is not null && thread.IsAlive && thread != Thread.CurrentThread)
        {
            if (thread.Join(TimeSpan.FromSeconds(2)))
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_workerThread, thread))
                    {
                        _workerThread = null;
                    }
                }
            }
        }
    }

    public IDisposable PauseMonitoring()
    {
        Interlocked.Increment(ref _pauseRefCount);
        return new PauseGuard(this);
    }

    private void ReleasePause()
    {
        int remaining = Interlocked.Decrement(ref _pauseRefCount);
        if (remaining <= 0)
        {
            if (remaining < 0)
            {
                Interlocked.Exchange(ref _pauseRefCount, 0);
            }

            // Resync sequence number on resume so any synthetic paste/restore during pause is ignored.
            Volatile.Write(ref _lastObservedSequence, _clipboardEngine.GetSequenceNumber());
        }
    }

    private void MonitorLoop(CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;
        int backoffIndex = 0;
        int consecutiveErrors = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Strict K8: while paused, never read clipboard and never fabricate privacy blocks.
                if (Volatile.Read(ref _pauseRefCount) > 0)
                {
                    if (WaitOrCancelled(ct, BackoffIntervalsMs[0]))
                    {
                        break;
                    }
                    continue;
                }

                uint currentSeq = _clipboardEngine.GetSequenceNumber();
                uint lastSeq = Volatile.Read(ref _lastObservedSequence);

                if (currentSeq == 0 || currentSeq == lastSeq)
                {
                    int delay = BackoffIntervalsMs[backoffIndex];
                    if (backoffIndex < BackoffIntervalsMs.Length - 1)
                    {
                        backoffIndex++;
                    }
                    if (WaitOrCancelled(ct, delay))
                    {
                        break;
                    }
                    continue;
                }

                Volatile.Write(ref _lastObservedSequence, currentSeq);

                // Re-check pause right before reading to close race windows with PasteExecutor.
                if (Volatile.Read(ref _pauseRefCount) > 0)
                {
                    if (WaitOrCancelled(ct, BackoffIntervalsMs[0]))
                    {
                        break;
                    }
                    continue;
                }

                ClipboardCapturedItem? captured = null;
                ClipboardPrivacyBlockedEventArgs? blockedEvent = null;
                bool gateAcquired = false;
                try
                {
                    _readerGate.Wait(ct);
                    gateAcquired = true;
                    if (!ct.IsCancellationRequested && _isRunning && Volatile.Read(ref _pauseRefCount) == 0)
                    {
                        if (_isPrivacyShieldEnabled && TryEvaluatePrivacyShield(out string? reason, out string? sourceProcess))
                        {
                            // Sensitive clipboard detected: skip ReadCurrentItem() completely so secrets
                            // never enter managed text memory or pi.db.
                            blockedEvent = new ClipboardPrivacyBlockedEventArgs(
                                reason ?? "SensitiveClipboard",
                                sourceProcess,
                                DateTimeOffset.UtcNow);
                        }
                        else
                        {
                            captured = _clipboardEngine.ReadCurrentItem();
                        }

                        consecutiveErrors = 0;
                        _isFaulted = false;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // Transient clipboard lock contention; escalate CaptureStatus to Faulted only on sustained failures.
                    consecutiveErrors++;
                    if (consecutiveErrors >= ConsecutiveReadErrorsForFaulted)
                    {
                        _isFaulted = true;
                    }
                    backoffIndex = 0;
                    if (WaitOrCancelled(ct, BackoffIntervalsMs[0]))
                    {
                        break;
                    }
                    continue;
                }
                finally
                {
                    if (gateAcquired)
                    {
                        _readerGate.Release();
                    }
                }

                if (blockedEvent is not null)
                {
                    // K8 double-check: emit SensitiveClipboardBlocked strictly while Listening.
                    if (!ct.IsCancellationRequested && _isRunning && Volatile.Read(ref _pauseRefCount) == 0)
                    {
                        backoffIndex = 0;
                        SafeInvokePrivacyBlocked(blockedEvent);
                    }

                    if (WaitOrCancelled(ct, BackoffIntervalsMs[0]))
                    {
                        break;
                    }
                    continue;
                }

                if (captured is not null && !ct.IsCancellationRequested && _isRunning && Volatile.Read(ref _pauseRefCount) == 0)
                {
                    captured = PersistImageIfConfigured(captured);
                    backoffIndex = 0;
                    SafeInvokeClipboardChanged(captured);
                    if (WaitOrCancelled(ct, BackoffIntervalsMs[0]))
                    {
                        break;
                    }
                }
                else
                {
                    int delay = BackoffIntervalsMs[backoffIndex];
                    if (backoffIndex < BackoffIntervalsMs.Length - 1)
                    {
                        backoffIndex++;
                    }
                    if (WaitOrCancelled(ct, delay))
                    {
                        break;
                    }
                }
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            _isFaulted = true;
            _isRunning = false;
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_workerThread, Thread.CurrentThread))
                {
                    _workerThread = null;
                }
                if (ReferenceEquals(_runCts, cts))
                {
                    _runCts = null;
                }
            }

            // Worker owns disposal of its own per-run CTS so Stop() never disposes it out from under WaitHandle.
            cts.Dispose();
        }
    }

    private bool TryEvaluatePrivacyShield(out string? reason, out string? sourceProcess)
    {
        if (PrivacyCheckOverrideForTesting is not null)
        {
            (bool blocked, string? overrideReason, string? overrideProc) = PrivacyCheckOverrideForTesting();
            reason = overrideReason;
            sourceProcess = overrideProc;
            return blocked;
        }

        if (_clipboardEngine is ClipboardEngine win32Engine)
        {
            string[] extra;
            lock (_sync)
            {
                extra = _additionalBlockedProcesses;
            }
            return win32Engine.TryInspectSensitiveClipboard(out reason, out sourceProcess, extra);
        }

        reason = null;
        sourceProcess = null;
        return false;
    }

    private void SafeInvokeClipboardChanged(ClipboardCapturedItem item)
    {
        try
        {
            ClipboardChanged?.Invoke(this, item);
        }
        catch
        {
            // Isolate subscriber faults from killing the clipboard monitor loop.
        }
    }

    private void SafeInvokePrivacyBlocked(ClipboardPrivacyBlockedEventArgs args)
    {
        try
        {
            SensitiveClipboardBlocked?.Invoke(this, args);
        }
        catch
        {
            // Isolate subscriber faults from killing the clipboard monitor loop.
        }
    }

    private ClipboardCapturedItem PersistImageIfConfigured(ClipboardCapturedItem item)
    {
        if (item.Kind != ClipboardCapturedKind.ImageBytes ||
            string.IsNullOrWhiteSpace(_clipboardMediaDirectory) ||
            item.BinaryData is null ||
            item.BinaryData.Length == 0)
        {
            return item;
        }

        try
        {
            Directory.CreateDirectory(_clipboardMediaDirectory);
            string ext = string.IsNullOrWhiteSpace(item.Extension) ? "png" : item.Extension.TrimStart('.');
            string name = string.IsNullOrWhiteSpace(item.ContentFingerprint)
                ? Guid.NewGuid().ToString("N")
                : item.ContentFingerprint;
            string fullPath = Path.Combine(_clipboardMediaDirectory, $"{name}.{ext}");
            if (!File.Exists(fullPath))
            {
                File.WriteAllBytes(fullPath, item.BinaryData);
            }
            return item with { FilePath = fullPath };
        }
        catch
        {
            return item;
        }
    }

    private static bool WaitOrCancelled(CancellationToken ct, int delayMs)
    {
        return ct.WaitHandle.WaitOne(delayMs);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }
        Stop();

        bool workerExited;
        lock (_sync)
        {
            workerExited = _workerThread is null || !_workerThread.IsAlive;
        }
        if (workerExited)
        {
            _readerGate.Dispose();
        }
    }

    private sealed class PauseGuard(ClipboardMonitorService owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.ReleasePause();
            }
        }
    }
}
