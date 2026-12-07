using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using PressInsert.Core.Contracts;
using PressInsert.Win32.Interop;

namespace PressInsert.Win32;

/// <summary>
/// Full-format Win32 clipboard snapshot holding raw <c>HGLOBAL</c> byte payloads (plus serialized
/// <c>CF_ENHMETAFILE</c> bitstreams) for every copyable clipboard format.
/// Non-serializable delayed/GDI-handle formats (<c>CF_BITMAP</c>, <c>CF_PALETTE</c>, <c>CF_METAFILEPICT</c>,
/// <c>CF_OWNERDISPLAY</c>, <c>CF_DSP*</c>) are skipped because Windows synthesizes <c>CF_DIB</c>/<c>CF_DIBV5</c>
/// for bitmaps and owner-rendered GDI handles cannot be safely detached across processes.
/// </summary>
public sealed class Win32ClipboardSnapshot : IClipboardSnapshot
{
    internal readonly record struct FormatEntry(uint FormatId, string? FormatName, byte[] Data, bool IsEnhMetaFile = false);

    internal IReadOnlyList<FormatEntry> Entries { get; }
    public bool IsEmpty => Entries.Count == 0;
    public int FormatCount => Entries.Count;

    internal Win32ClipboardSnapshot(IReadOnlyList<FormatEntry> entries)
    {
        Entries = entries;
    }

    public void Dispose()
    {
        // Managed byte arrays require no unmanaged cleanup.
    }
}

/// <summary>
/// Dedicated-STA native Win32 clipboard engine supporting full multi-format snapshot/restore,
/// UTF-16 <c>CF_UNICODETEXT</c>, clean <c>CF_HDROP</c> (clearing residual text), and rich item capture
/// (text, URL, GIF/PNG/DIB-to-PNG binary images, and file paths).
/// </summary>
public sealed class ClipboardEngine : IClipboardEngine, IDisposable
{
    public const string FormatExcludeFromMonitorProcessing = "ExcludeClipboardContentFromMonitorProcessing";
    public const string FormatCanIncludeInClipboardHistory = "CanIncludeInClipboardHistory";
    public const string FormatClipboardViewerIgnore = "Clipboard Viewer Ignore";

    public static IReadOnlyList<string> DefaultBlockedPasswordManagerProcesses =>
        PressInsertConstants.DefaultPasswordManagerProcesses;

    private const int OpenRetryCount = 25;
    private const int OpenRetryDelayMs = 10;

    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] Gif87Magic = "GIF87a"u8.ToArray();
    private static readonly byte[] Gif89Magic = "GIF89a"u8.ToArray();
    private static readonly string[] GifFormatNames = ["GIF", "image/gif", "image/x-gif", "gif"];
    private static readonly string[] PngFormatNames = ["PNG", "image/png"];

    private readonly StaWorkerThread _sta = new("PressInsert-ClipboardSTA");
    private nint _ownerHwnd;
    private bool _disposed;

    public ClipboardEngine()
    {
        // Create a real message-only window on the STA thread so OpenClipboard/EmptyClipboard
        // always owns a valid HWND per MSDN requirements for reliable multi-format SetClipboardData.
        _ownerHwnd = _sta.Invoke(CreateOwnerWindow);
    }

    public IClipboardSnapshot CaptureSnapshot()
    {
        return _sta.Invoke(CaptureSnapshotCore);
    }

    public void RestoreSnapshot(IClipboardSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot is not Win32ClipboardSnapshot win32Snapshot)
        {
            throw new ArgumentException("Snapshot must be produced by ClipboardEngine.CaptureSnapshot().", nameof(snapshot));
        }

        _sta.Invoke(() => RestoreSnapshotCore(win32Snapshot));
    }

    public bool SetText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return _sta.Invoke(() => SetTextCore(text));
    }

    public string? GetText()
    {
        return _sta.Invoke(GetTextCore);
    }

    public bool SetFileList(IReadOnlyList<string> filePaths)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        var normalized = filePaths
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .Select(static p => p.Trim())
            .ToArray();

        if (normalized.Length == 0)
        {
            return false;
        }

        return _sta.Invoke(() => SetFileListCore(normalized));
    }

    public IReadOnlyList<string> GetFileList()
    {
        return _sta.Invoke(GetFileListCore);
    }

    public bool IsTextReady(string expectedText)
    {
        string? current = GetText();
        return string.Equals(current, expectedText, StringComparison.Ordinal);
    }

    public bool IsFileListReady()
    {
        return _sta.Invoke(() =>
        {
            if (!NativeMethods.IsClipboardFormatAvailable(NativeMethods.CF_HDROP))
            {
                return false;
            }
            return GetFileListCore().Count > 0;
        });
    }

    public uint GetSequenceNumber() => NativeMethods.GetClipboardSequenceNumber();

    /// <summary>
    /// Inspects Windows privacy clipboard formats (<c>ExcludeClipboardContentFromMonitorProcessing</c>,
    /// <c>CanIncludeInClipboardHistory=0</c>, <c>Clipboard Viewer Ignore</c>) and clipboard owner/foreground
    /// password-manager processes WITHOUT reading <c>CF_UNICODETEXT</c> plaintext into managed memory.
    /// </summary>
    public bool TryInspectSensitiveClipboard(
        out string? reason,
        out string? sourceProcess,
        IReadOnlyCollection<string>? additionalBlockedProcesses = null)
    {
        (bool blocked, string? blockReason, string? proc) = _sta.Invoke(
            () => InspectSensitiveClipboardCore(additionalBlockedProcesses));
        reason = blockReason;
        sourceProcess = proc;
        return blocked;
    }

    /// <summary>
    /// Evaluates whether a process name matches the built-in or caller-supplied password manager list.
    /// </summary>
    public static bool IsBlockedPasswordManagerProcess(
        string? processName,
        IReadOnlyCollection<string>? additionalBlockedProcesses = null)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        string fileName = Path.GetFileName(processName.Trim());
        string withoutExt = Path.GetFileNameWithoutExtension(fileName);

        foreach (string candidate in DefaultBlockedPasswordManagerProcesses)
        {
            if (MatchesProcessName(fileName, withoutExt, candidate))
            {
                return true;
            }
        }

        if (additionalBlockedProcesses is not null)
        {
            foreach (string candidate in additionalBlockedProcesses)
            {
                if (!string.IsNullOrWhiteSpace(candidate) && MatchesProcessName(fileName, withoutExt, candidate))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool MatchesProcessName(string fileName, string withoutExt, string candidate)
    {
        string normalized = Path.GetFileName(candidate.Trim());
        if (string.Equals(fileName, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string candidateWithoutExt = Path.GetFileNameWithoutExtension(normalized);
        return !string.IsNullOrEmpty(candidateWithoutExt) &&
            string.Equals(withoutExt, candidateWithoutExt, StringComparison.OrdinalIgnoreCase);
    }

    private (bool Blocked, string? Reason, string? SourceProcess) InspectSensitiveClipboardCore(
        IReadOnlyCollection<string>? additionalBlockedProcesses)
    {
        string? sourceProcess = TryGetClipboardSourceProcessName();

        // 1. Standard zero-read marker formats checked before opening clipboard.
        uint excludeFmt = NativeMethods.RegisterClipboardFormatW(FormatExcludeFromMonitorProcessing);
        if (excludeFmt != 0 && NativeMethods.IsClipboardFormatAvailable(excludeFmt))
        {
            return (true, FormatExcludeFromMonitorProcessing, sourceProcess);
        }

        uint viewerIgnoreFmt = NativeMethods.RegisterClipboardFormatW(FormatClipboardViewerIgnore);
        if (viewerIgnoreFmt != 0 && NativeMethods.IsClipboardFormatAvailable(viewerIgnoreFmt))
        {
            return (true, FormatClipboardViewerIgnore, sourceProcess);
        }

        // 2. CanIncludeInClipboardHistory: DWORD == 0 explicitly blocks history capture.
        uint historyFmt = NativeMethods.RegisterClipboardFormatW(FormatCanIncludeInClipboardHistory);
        if (historyFmt != 0 && NativeMethods.IsClipboardFormatAvailable(historyFmt))
        {
            if (TryOpenClipboardWithRetry())
            {
                try
                {
                    byte[]? flagBytes = ReadFormatBytesUnsafe(historyFmt);
                    if (IsClipboardHistoryDisallowedPayload(flagBytes))
                    {
                        return (true, $"{FormatCanIncludeInClipboardHistory}=0", sourceProcess);
                    }
                }
                finally
                {
                    _ = NativeMethods.CloseClipboard();
                }
            }
        }

        // 3. Password manager owner/foreground process denylist.
        if (IsBlockedPasswordManagerProcess(sourceProcess, additionalBlockedProcesses))
        {
            return (true, $"PasswordManagerProcess:{sourceProcess}", sourceProcess);
        }

        return (false, null, sourceProcess);
    }

    internal static bool IsClipboardHistoryDisallowedPayload(byte[]? flagBytes)
    {
        if (flagBytes is null || flagBytes.Length == 0)
        {
            return true;
        }

        if (flagBytes.Length >= 4)
        {
            return BitConverter.ToUInt32(flagBytes, 0) == 0;
        }

        for (int i = 0; i < flagBytes.Length; i++)
        {
            if (flagBytes[i] != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static unsafe string? TryGetClipboardSourceProcessName()
    {
        nint hwnd = NativeMethods.GetClipboardOwner();
        if (hwnd == 0)
        {
            hwnd = NativeMethods.GetForegroundWindow();
        }
        if (hwnd == 0)
        {
            return null;
        }

        _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0)
        {
            return null;
        }

        nint hProcess = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProcess == 0)
        {
            return null;
        }

        try
        {
            char* buffer = stackalloc char[1024];
            uint size = 1024;
            if (!NativeMethods.QueryFullProcessImageNameW(hProcess, 0, buffer, ref size) || size == 0)
            {
                return null;
            }

            return Path.GetFileName(new string(buffer, 0, (int)size));
        }
        finally
        {
            _ = NativeMethods.CloseHandle(hProcess);
        }
    }

    public ClipboardCapturedItem? ReadCurrentItem()
    {
        return _sta.Invoke(ReadCurrentItemCore);
    }

    /// <summary>
    /// Registers or resolves a named Win32 clipboard format (e.g. <c>"PNG"</c>, <c>"HTML Format"</c>).
    /// </summary>
    public static uint RegisterFormat(string formatName) =>
        NativeMethods.RegisterClipboardFormatW(formatName);

    /// <summary>
    /// Writes multiple raw binary clipboard formats atomically (used by integration tests and multi-format callers).
    /// </summary>
    public bool SetRawFormats(IReadOnlyDictionary<uint, byte[]> formats)
    {
        ArgumentNullException.ThrowIfNull(formats);
        return _sta.Invoke(() =>
        {
            if (!TryOpenClipboardWithRetry())
            {
                return false;
            }

            try
            {
                if (!NativeMethods.EmptyClipboard())
                {
                    return false;
                }

                foreach (KeyValuePair<uint, byte[]> kvp in formats)
                {
                    if (!WriteHGlobalFormat(kvp.Key, kvp.Value))
                    {
                        return false;
                    }
                }
                return true;
            }
            finally
            {
                _ = NativeMethods.CloseClipboard();
            }
        });
    }

    /// <summary>
    /// Reads the raw bytes of a specific clipboard format if present.
    /// </summary>
    public byte[]? GetRawFormat(uint format)
    {
        return _sta.Invoke(() =>
        {
            if (!TryOpenClipboardWithRetry())
            {
                return null;
            }

            try
            {
                return ReadFormatBytesUnsafe(format);
            }
            finally
            {
                _ = NativeMethods.CloseClipboard();
            }
        });
    }

    public bool HasFormat(uint format) => NativeMethods.IsClipboardFormatAvailable(format);

    public bool Clear()
    {
        return _sta.Invoke(() =>
        {
            if (!TryOpenClipboardWithRetry())
            {
                return false;
            }
            try
            {
                return NativeMethods.EmptyClipboard();
            }
            finally
            {
                _ = NativeMethods.CloseClipboard();
            }
        });
    }

    private Win32ClipboardSnapshot CaptureSnapshotCore()
    {
        if (!TryOpenClipboardWithRetry())
        {
            throw new InvalidOperationException("Failed to open Windows clipboard for multi-format snapshot.");
        }

        try
        {
            var entries = new List<Win32ClipboardSnapshot.FormatEntry>();
            uint format = 0;
            while ((format = NativeMethods.EnumClipboardFormats(format)) != 0)
            {
                if (format == NativeMethods.CF_ENHMETAFILE)
                {
                    byte[]? emfBytes = ReadEnhMetaFileBytesUnsafe();
                    if (emfBytes is not null)
                    {
                        entries.Add(new Win32ClipboardSnapshot.FormatEntry(format, null, emfBytes, IsEnhMetaFile: true));
                    }
                    continue;
                }

                if (IsNonCopyableHandleFormat(format))
                {
                    continue;
                }

                byte[]? bytes = ReadFormatBytesUnsafe(format);
                if (bytes is null)
                {
                    continue;
                }

                string? formatName = format >= 0xC000 ? TryGetFormatName(format) : null;
                entries.Add(new Win32ClipboardSnapshot.FormatEntry(format, formatName, bytes));
            }

            return new Win32ClipboardSnapshot(entries);
        }
        finally
        {
            _ = NativeMethods.CloseClipboard();
        }
    }

    private void RestoreSnapshotCore(Win32ClipboardSnapshot snapshot)
    {
        if (!TryOpenClipboardWithRetry())
        {
            throw new InvalidOperationException("Failed to open Windows clipboard for snapshot restoration.");
        }

        try
        {
            if (!NativeMethods.EmptyClipboard())
            {
                throw new InvalidOperationException($"EmptyClipboard failed during restore (error {Marshal.GetLastWin32Error()}).");
            }

            int failedCount = 0;
            int lastError = 0;
            foreach (Win32ClipboardSnapshot.FormatEntry entry in snapshot.Entries)
            {
                if (entry.IsEnhMetaFile)
                {
                    if (!WriteEnhMetaFileFormat(entry.Data))
                    {
                        failedCount++;
                        lastError = Marshal.GetLastWin32Error();
                    }
                    continue;
                }

                uint formatId = entry.FormatId;
                if (formatId >= 0xC000 && !string.IsNullOrEmpty(entry.FormatName))
                {
                    uint registered = NativeMethods.RegisterClipboardFormatW(entry.FormatName);
                    if (registered != 0)
                    {
                        formatId = registered;
                    }
                }

                if (!WriteHGlobalFormat(formatId, entry.Data))
                {
                    failedCount++;
                    lastError = Marshal.GetLastWin32Error();
                }
            }

            if (failedCount > 0)
            {
                throw new InvalidOperationException(
                    $"Failed to restore {failedCount} of {snapshot.Entries.Count} clipboard format(s) (Win32 error {lastError}).");
            }
        }
        finally
        {
            _ = NativeMethods.CloseClipboard();
        }
    }

    private bool SetTextCore(string text)
    {
        if (!TryOpenClipboardWithRetry())
        {
            return false;
        }

        try
        {
            if (!NativeMethods.EmptyClipboard())
            {
                return false;
            }

            byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
            return WriteHGlobalFormat(NativeMethods.CF_UNICODETEXT, bytes);
        }
        finally
        {
            _ = NativeMethods.CloseClipboard();
        }
    }

    private string? GetTextCore()
    {
        if (!NativeMethods.IsClipboardFormatAvailable(NativeMethods.CF_UNICODETEXT))
        {
            return null;
        }

        if (!TryOpenClipboardWithRetry())
        {
            return null;
        }

        try
        {
            return ReadUnicodeTextUnsafe();
        }
        finally
        {
            _ = NativeMethods.CloseClipboard();
        }
    }

    private bool SetFileListCore(string[] filePaths)
    {
        if (!TryOpenClipboardWithRetry())
        {
            return false;
        }

        try
        {
            // EmptyClipboard guarantees zero residual CF_UNICODETEXT remains when writing CF_HDROP.
            if (!NativeMethods.EmptyClipboard())
            {
                return false;
            }

            byte[] dropBytes = BuildDropFilesBuffer(filePaths);
            return WriteHGlobalFormat(NativeMethods.CF_HDROP, dropBytes);
        }
        finally
        {
            _ = NativeMethods.CloseClipboard();
        }
    }

    private unsafe IReadOnlyList<string> GetFileListCore()
    {
        if (!NativeMethods.IsClipboardFormatAvailable(NativeMethods.CF_HDROP))
        {
            return Array.Empty<string>();
        }

        if (!TryOpenClipboardWithRetry())
        {
            return Array.Empty<string>();
        }

        try
        {
            return ReadFileListUnsafe();
        }
        finally
        {
            _ = NativeMethods.CloseClipboard();
        }
    }

    private ClipboardCapturedItem? ReadCurrentItemCore()
    {
        if (!TryOpenClipboardWithRetry())
        {
            return null;
        }

        try
        {
            // Ignore explicit test sentinel text.
            string? text = NativeMethods.IsClipboardFormatAvailable(NativeMethods.CF_UNICODETEXT)
                ? ReadUnicodeTextUnsafe()
                : null;
            if (string.Equals(text, PressInsertConstants.ClipboardTestSentinel, StringComparison.Ordinal))
            {
                return null;
            }

            // 1. CF_HDROP file list takes priority over text representations of file paths.
            if (NativeMethods.IsClipboardFormatAvailable(NativeMethods.CF_HDROP))
            {
                IReadOnlyList<string> files = ReadFileListUnsafe();
                foreach (string file in files)
                {
                    string trimmed = file.Trim();
                    if (!string.IsNullOrEmpty(trimmed) && File.Exists(trimmed))
                    {
                        return new ClipboardCapturedItem(
                            Kind: ClipboardCapturedKind.FilePath,
                            FilePath: trimmed,
                            ContentFingerprint: ComputeTextSha256(trimmed));
                    }
                }
            }

            // 2. Binary image formats (GIF -> PNG -> CF_DIBV5/CF_DIB converted to PNG).
            ClipboardCapturedItem? imageItem = TryReadImageUnsafe();
            if (imageItem is not null)
            {
                return imageItem;
            }

            // 3. Plain text / HTTP(S) URL.
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            if (text.Length > PressInsertConstants.MaxTextLength)
            {
                text = text[..PressInsertConstants.MaxTextLength];
            }

            string trimmedText = text.Trim();
            if (IsHttpUrl(trimmedText))
            {
                return new ClipboardCapturedItem(
                    Kind: ClipboardCapturedKind.Url,
                    UrlValue: trimmedText,
                    TextValue: trimmedText,
                    ContentFingerprint: ComputeTextSha256(trimmedText));
            }

            return new ClipboardCapturedItem(
                Kind: ClipboardCapturedKind.Text,
                TextValue: text,
                ContentFingerprint: ComputeTextSha256(text));
        }
        finally
        {
            _ = NativeMethods.CloseClipboard();
        }
    }

    private ClipboardCapturedItem? TryReadImageUnsafe()
    {
        foreach (string gifName in GifFormatNames)
        {
            uint fmt = NativeMethods.RegisterClipboardFormatW(gifName);
            if (fmt != 0 && NativeMethods.IsClipboardFormatAvailable(fmt))
            {
                byte[]? bytes = ReadFormatBytesUnsafe(fmt);
                if (bytes is not null && bytes.Length >= 6 &&
                    bytes.Length <= PressInsertConstants.MaxFileDataBytes &&
                    (bytes.AsSpan().StartsWith(Gif87Magic) || bytes.AsSpan().StartsWith(Gif89Magic)))
                {
                    return new ClipboardCapturedItem(
                        Kind: ClipboardCapturedKind.ImageBytes,
                        BinaryData: bytes,
                        Extension: "gif",
                        ContentFingerprint: ComputeBytesSha256(bytes));
                }
            }
        }

        foreach (string pngName in PngFormatNames)
        {
            uint fmt = NativeMethods.RegisterClipboardFormatW(pngName);
            if (fmt != 0 && NativeMethods.IsClipboardFormatAvailable(fmt))
            {
                byte[]? bytes = ReadFormatBytesUnsafe(fmt);
                if (bytes is not null && bytes.Length >= PngMagic.Length &&
                    bytes.Length <= PressInsertConstants.MaxFileDataBytes &&
                    bytes.AsSpan().StartsWith(PngMagic))
                {
                    return new ClipboardCapturedItem(
                        Kind: ClipboardCapturedKind.ImageBytes,
                        BinaryData: bytes,
                        Extension: "png",
                        ContentFingerprint: ComputeBytesSha256(bytes));
                }
            }
        }

        uint dibFormat = NativeMethods.IsClipboardFormatAvailable(NativeMethods.CF_DIBV5)
            ? NativeMethods.CF_DIBV5
            : NativeMethods.IsClipboardFormatAvailable(NativeMethods.CF_DIB)
                ? NativeMethods.CF_DIB
                : 0;

        if (dibFormat != 0)
        {
            byte[]? dibBytes = ReadFormatBytesUnsafe(dibFormat);
            if (dibBytes is not null && dibBytes.Length >= 40)
            {
                byte[]? pngBytes = DibPngEncoder.TryConvertDibToPng(dibBytes);
                if (pngBytes is not null && pngBytes.Length > 0)
                {
                    return new ClipboardCapturedItem(
                        Kind: ClipboardCapturedKind.ImageBytes,
                        BinaryData: pngBytes,
                        Extension: "png",
                        ContentFingerprint: ComputeBytesSha256(pngBytes));
                }
            }
        }

        return null;
    }

    internal static byte[] BuildDropFilesBuffer(IReadOnlyList<string> filePaths)
    {
        int headerSize = Marshal.SizeOf<NativeMethods.DROPFILES>();
        var sb = new StringBuilder();
        foreach (string path in filePaths)
        {
            sb.Append(path);
            sb.Append('\0');
        }
        sb.Append('\0'); // Double null terminator required by CF_HDROP

        byte[] pathBytes = Encoding.Unicode.GetBytes(sb.ToString());
        byte[] buffer = new byte[headerSize + pathBytes.Length];

        var dropFiles = new NativeMethods.DROPFILES
        {
            pFiles = (uint)headerSize,
            pt = new NativeMethods.POINT { X = 0, Y = 0 },
            fNC = 0,
            fWide = 1,
        };

        GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            Marshal.StructureToPtr(dropFiles, pin.AddrOfPinnedObject(), fDeleteOld: false);
        }
        finally
        {
            pin.Free();
        }

        Buffer.BlockCopy(pathBytes, 0, buffer, headerSize, pathBytes.Length);
        return buffer;
    }

    private bool TryOpenClipboardWithRetry()
    {
        for (int attempt = 0; attempt < OpenRetryCount; attempt++)
        {
            if (NativeMethods.OpenClipboard(_ownerHwnd))
            {
                return true;
            }
            if (attempt + 1 < OpenRetryCount)
            {
                Thread.Sleep(OpenRetryDelayMs);
            }
        }
        return false;
    }

    private static nint CreateOwnerWindow()
    {
        return NativeMethods.CreateWindowExW(
            0,
            "STATIC",
            "PressInsertClipboardOwner",
            0,
            0,
            0,
            0,
            0,
            NativeMethods.HWND_MESSAGE,
            0,
            0,
            0);
    }

    private static bool IsNonCopyableHandleFormat(uint format) =>
        format is NativeMethods.CF_BITMAP
            or NativeMethods.CF_METAFILEPICT
            or NativeMethods.CF_PALETTE
            or NativeMethods.CF_ENHMETAFILE
            or NativeMethods.CF_OWNERDISPLAY
            or NativeMethods.CF_DSPTEXT
            or NativeMethods.CF_DSPBITMAP
            or NativeMethods.CF_DSPMETAFILEPICT
            or NativeMethods.CF_DSPENHMETAFILE
        || (format >= NativeMethods.CF_GDIOBJFIRST && format <= NativeMethods.CF_GDIOBJLAST);

    private static byte[]? ReadFormatBytesUnsafe(uint format)
    {
        nint hMem = NativeMethods.GetClipboardData(format);
        if (hMem == 0)
        {
            return null;
        }

        nuint size = NativeMethods.GlobalSize(hMem);
        if (size == 0 || size > int.MaxValue)
        {
            return null;
        }

        nint ptr = NativeMethods.GlobalLock(hMem);
        if (ptr == 0)
        {
            return null;
        }

        try
        {
            byte[] buffer = new byte[(int)size];
            Marshal.Copy(ptr, buffer, 0, buffer.Length);
            return buffer;
        }
        finally
        {
            _ = NativeMethods.GlobalUnlock(hMem);
        }
    }

    private static string? ReadUnicodeTextUnsafe()
    {
        nint hMem = NativeMethods.GetClipboardData(NativeMethods.CF_UNICODETEXT);
        if (hMem == 0)
        {
            return null;
        }

        nint ptr = NativeMethods.GlobalLock(hMem);
        if (ptr == 0)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(ptr);
        }
        finally
        {
            _ = NativeMethods.GlobalUnlock(hMem);
        }
    }

    private static unsafe IReadOnlyList<string> ReadFileListUnsafe()
    {
        nint hDrop = NativeMethods.GetClipboardData(NativeMethods.CF_HDROP);
        if (hDrop == 0)
        {
            return Array.Empty<string>();
        }

        uint count = NativeMethods.DragQueryFileW(hDrop, 0xFFFF_FFFF, null, 0);
        if (count == 0)
        {
            return Array.Empty<string>();
        }

        var result = new List<string>((int)Math.Min(count, 256));
        for (uint i = 0; i < count; i++)
        {
            uint chars = NativeMethods.DragQueryFileW(hDrop, i, null, 0);
            if (chars == 0)
            {
                continue;
            }

            char[] buf = new char[chars + 1];
            fixed (char* ptr = buf)
            {
                uint written = NativeMethods.DragQueryFileW(hDrop, i, ptr, chars + 1);
                if (written > 0)
                {
                    result.Add(new string(buf, 0, (int)written));
                }
            }
        }

        return result;
    }

    private static byte[]? ReadEnhMetaFileBytesUnsafe()
    {
        nint hEmf = NativeMethods.GetClipboardData(NativeMethods.CF_ENHMETAFILE);
        if (hEmf == 0)
        {
            return null;
        }

        uint size = NativeMethods.GetEnhMetaFileBits(hEmf, 0, null);
        if (size == 0 || size > PressInsertConstants.MaxFileDataBytes)
        {
            return null;
        }

        byte[] buffer = new byte[size];
        uint written = NativeMethods.GetEnhMetaFileBits(hEmf, size, buffer);
        return written == size ? buffer : null;
    }

    private static bool WriteEnhMetaFileFormat(byte[] emfBytes)
    {
        if (emfBytes.Length == 0)
        {
            return false;
        }

        nint hEmf = NativeMethods.SetEnhMetaFileBits((uint)emfBytes.Length, emfBytes);
        if (hEmf == 0)
        {
            return false;
        }

        if (NativeMethods.SetClipboardData(NativeMethods.CF_ENHMETAFILE, hEmf) == 0)
        {
            _ = NativeMethods.DeleteEnhMetaFile(hEmf);
            return false;
        }

        // Ownership transferred to Windows clipboard on success.
        return true;
    }

    private static bool WriteHGlobalFormat(uint format, byte[] data)
    {
        nint hMem = NativeMethods.GlobalAlloc(NativeMethods.GMEM_MOVEABLE, (nuint)Math.Max(data.Length, 1));
        if (hMem == 0)
        {
            return false;
        }

        nint ptr = NativeMethods.GlobalLock(hMem);
        if (ptr == 0)
        {
            _ = NativeMethods.GlobalFree(hMem);
            return false;
        }

        bool copied = false;
        try
        {
            if (data.Length > 0)
            {
                Marshal.Copy(data, 0, ptr, data.Length);
            }
            copied = true;
        }
        finally
        {
            _ = NativeMethods.GlobalUnlock(hMem);
            if (!copied)
            {
                _ = NativeMethods.GlobalFree(hMem);
            }
        }

        if (NativeMethods.SetClipboardData(format, hMem) == 0)
        {
            _ = NativeMethods.GlobalFree(hMem);
            return false;
        }

        // Ownership transferred to Windows clipboard on success.
        return true;
    }

    private static unsafe string? TryGetFormatName(uint format)
    {
        char* buf = stackalloc char[256];
        int len = NativeMethods.GetClipboardFormatNameW(format, buf, 256);
        return len > 0 ? new string(buf, 0, len) : null;
    }

    private static bool IsHttpUrl(string value)
    {
        if (value.Contains('\n') || value.Contains('\r') || value.Any(char.IsWhiteSpace))
        {
            return false;
        }

        return Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrWhiteSpace(uri.Host);
    }

    private static string ComputeTextSha256(string text) =>
        ComputeBytesSha256(Encoding.UTF8.GetBytes(text));

    private static string ComputeBytesSha256(byte[] bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_ownerHwnd != 0)
        {
            nint hwndToDestroy = _ownerHwnd;
            _ownerHwnd = 0;
            try
            {
                _sta.Invoke(() => _ = NativeMethods.DestroyWindow(hwndToDestroy));
            }
            catch
            {
                // Ignore if STA worker is already tearing down.
            }
        }
        _sta.Dispose();
    }
}
