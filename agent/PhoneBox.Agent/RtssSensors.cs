using System.Buffers.Binary;
using System.Text;
#if WINDOWS
using System.Buffers;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Microsoft.Win32;
#endif

namespace PhoneBox.Agent;

/// <summary>Availability state of RivaTuner Statistics Server's shared memory.</summary>
internal enum RtssStatus
{
    NotInstalled,
    NotRunning,
    NoGame,
    GameNotDetected,
    Ok,
}

/// <summary>One parsed reading from RTSS shared memory.</summary>
internal sealed record RtssReading(
    RtssStatus Status,
    double? Fps = null,
    string? App = null,
    uint? ProcessId = null,
    uint? Frames = null,
    uint? Time1Ms = null,
    double? FrameTimeMs = null);

/// <summary>
/// Live FPS and foreground/drawing app info from RivaTuner Statistics Server's shared memory ("RTSSSharedMemoryV2").
/// Windows-only and strictly read-only: never starts, launches, injects into, or modifies anything in RTSS.
/// The layout follows <c>RTSSSharedMemory.h</c> (v2.x) in the RTSS SDK (<c>SDK\Include</c>).
/// </summary>
internal static class RtssSensors
{
    internal const uint Signature = 0x52545353;       // 'RTSS'; 0xDEAD while RTSS shuts down
    internal const uint SupportedMajor = 2;           // v2.x layout
    internal const int HeaderLength = 36;             // dwSignature .. dwOSDFrame
    internal const int MinHeaderLength = 20;          // through dwAppArrSize (enough to locate app entries)
    internal const int NameLength = 260;              // MAX_PATH
    internal const int MinAppEntrySize = 4 + NameLength + 16; // pid, szName[260], flags, time0, time1, frames
    internal const int MaxAppEntries = 1024;
    internal const int MaxAppEntrySize = 64 * 1024;
    internal const int MaxArrOffset = 64 * 1024 * 1024;
    internal const double MaxPlausibleFps = 2000.0;
    internal const uint StaleEntryMs = 2_000;         // entries older than ~2 s are treated as not drawing
    internal const uint MaxFrameWindowMs = 60_000;    // upper bound for dwTime1 - dwTime0 (handles 32-bit rollover)

    internal static string Code(RtssStatus status) => status switch
    {
        RtssStatus.NotInstalled => "not_installed",
        RtssStatus.NotRunning => "not_running",
        RtssStatus.NoGame => "no_game",
        RtssStatus.GameNotDetected => "game_not_detected",
        RtssStatus.Ok => "ok",
        _ => "not_running",
    };

    internal static string Message(RtssStatus status) => status switch
    {
        RtssStatus.NotInstalled => "RTSS not installed",
        RtssStatus.NotRunning => "RTSS not running",
        RtssStatus.NoGame => "No game",
        RtssStatus.GameNotDetected => "Game not detected",
        RtssStatus.Ok => "OK",
        _ => "RTSS not running",
    };

#if WINDOWS
    private const string MapName = "RTSSSharedMemoryV2";

    [DllImport("kernel32.dll")]
    private static extern uint GetTickCount();

    /// <summary>Checks common install paths and uninstall registry keys without starting anything.</summary>
    public static bool IsInstalled()
    {
        try
        {
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (!string.IsNullOrEmpty(pf86) && File.Exists(Path.Combine(pf86, "RivaTuner Statistics Server", "RTSS.exe")))
                return true;
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrEmpty(pf) && File.Exists(Path.Combine(pf, "RivaTuner Statistics Server", "RTSS.exe")))
                return true;
            foreach (var subKey in new[]
            {
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\RTSS",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\RTSS",
            })
            {
                using var key = Registry.LocalMachine.OpenSubKey(subKey);
                if (key is not null) return true;
            }
        }
        catch
        {
            // ignore registry / filesystem access errors
        }
        return false;
    }

    /// <summary>Reads the current RTSS shared memory snapshot strictly read-only.</summary>
    public static RtssReading Read()
    {
        try
        {
            using var map = MemoryMappedFile.OpenExisting(MapName, MemoryMappedFileRights.Read);
            using var view = map.CreateViewStream(0, 0, MemoryMappedFileAccess.Read);
            Span<byte> header = stackalloc byte[HeaderLength];
            if (view.Length < MinHeaderLength) return new RtssReading(RtssStatus.NotRunning);
            var toRead = (int)Math.Min(HeaderLength, view.Length);
            view.ReadExactly(header[..toRead]);
            if (Length(header[..toRead]) is not { } length || length > view.Length)
                return new RtssReading(RtssStatus.NotRunning);
            var buffer = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                view.Position = 0;
                view.ReadExactly(buffer, 0, length);
                return Parse(buffer.AsSpan(0, length), GetTickCount());
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch
        {
            return new RtssReading(IsInstalled() ? RtssStatus.NotRunning : RtssStatus.NotInstalled);
        }
    }
#else
    public static bool IsInstalled() => false;

    public static RtssReading Read() => new(RtssStatus.NotInstalled);
#endif

    /// <summary>
    /// The byte offset where the app entry array ends, or null for a header layout this parser does not know.
    /// </summary>
    internal static int? Length(ReadOnlySpan<byte> header)
    {
        if (header.Length < MinHeaderLength) return null;
        if (U32(header, 0) != Signature || U32(header, 4) >> 16 != SupportedMajor) return null;
        var entrySize = U32(header, 8);
        var arrOffset = U32(header, 12);
        var arrSize = U32(header, 16);
        if (entrySize is < MinAppEntrySize or > MaxAppEntrySize) return null;
        if (arrSize > MaxAppEntries) return null;
        if (arrOffset is < MinHeaderLength or > MaxArrOffset) return null;
        var end = (ulong)arrOffset + (ulong)arrSize * entrySize;
        if (end > int.MaxValue) return null;
        return (int)end;
    }

    /// <summary>
    /// Reads a copy of RTSS shared memory and selects the active drawing app with valid FPS.
    /// When <paramref name="nowTickMs"/> is supplied (32-bit <c>GetTickCount()</c> clock), entries whose
    /// <c>dwTime1</c> is older than <see cref="StaleEntryMs"/> are treated as not drawing (wraparound-safe).
    /// </summary>
    internal static RtssReading Parse(ReadOnlySpan<byte> mem, uint? nowTickMs = null)
    {
        if (Length(mem) is not { } length || length > mem.Length)
            return new RtssReading(RtssStatus.NotRunning);
        var entrySize = (int)U32(mem, 8);
        var arrOffset = (int)U32(mem, 12);
        var arrSize = (int)U32(mem, 16);

        uint? firstPid = null;
        string? firstApp = null;
        RtssReading? best = null;
        uint bestTime1 = 0;

        for (var i = 0; i < arrSize; i++)
        {
            var o = arrOffset + i * entrySize;
            var pid = U32(mem, o);
            if (pid == 0) continue;

            var name = ShortName(mem.Slice(o + 4, NameLength));
            var time0 = U32(mem, o + 4 + NameLength + 4);
            var time1 = U32(mem, o + 4 + NameLength + 8);
            var frames = U32(mem, o + 4 + NameLength + 12);

            var windowMs = unchecked(time1 - time0);
            if (frames == 0 || windowMs == 0 || windowMs > MaxFrameWindowMs)
            {
                // Process exists in RTSS, no valid frame window yet.
                firstPid ??= pid;
                firstApp ??= name;
                continue;
            }

            // Treat stale entries (older than ~2 s on the 32-bit tick clock, wraparound-safe) as not drawing.
            if (nowTickMs is { } tick && unchecked(tick - time1) > StaleEntryMs)
                continue;

            var fps = 1000.0 * frames / windowMs;
            if (!double.IsFinite(fps) || fps <= 0 || fps > MaxPlausibleFps) continue;

            var roundedFps = Math.Round(fps, 1);
            var ftMs = Math.Round(1000.0 / fps, 1);

            // Prefer the most recently updated drawing entry (wraparound-safe); break ties by higher FPS.
            if (best is null || IsNewer(time1, bestTime1) || (time1 == bestTime1 && roundedFps > (best.Fps ?? 0)))
            {
                bestTime1 = time1;
                best = new RtssReading(RtssStatus.Ok, roundedFps, name, pid, frames, time1, ftMs);
            }
        }

        if (best is not null) return best;
        if (firstPid is not null) return new RtssReading(RtssStatus.GameNotDetected, App: firstApp, ProcessId: firstPid);
        return new RtssReading(RtssStatus.NoGame);
    }

    internal static string ShortName(ReadOnlySpan<byte> rawName)
    {
        var end = rawName.IndexOf((byte)0);
        if (end >= 0) rawName = rawName[..end];
        if (rawName.IsEmpty) return "";
        var text = Encoding.ASCII.GetString(rawName).Trim();
        var sep = text.LastIndexOfAny(['\\', '/']);
        return sep >= 0 && sep + 1 < text.Length ? text[(sep + 1)..] : text;
    }

    private static bool IsNewer(uint candidate, uint current) => unchecked((int)(candidate - current)) > 0;

    private static uint U32(ReadOnlySpan<byte> mem, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(mem[offset..]);
}

