using System.Buffers.Binary;

namespace DeckMapper;

/// <summary>
/// The CORSAIR SCIMITAR ELITE WIRELESS SE over its USB cable. It speaks the older Bragi protocol (v1): no sessions,
/// packet <c>08 cmd args</c>, reply <c>00 cmd status data</c>. Its file system is the same as the keyboard's.
/// </summary>
/// <remarks>
/// SignalRGB drives the mouse at the same time (lighting on handle 0, the buttons endpoint on handle 1), and v1 replies
/// don't say whose command they answer: SignalRGB's lighting writes (06) and handle checks (09) answer with the same
/// command ids DeckMapper uses. So:
/// - DeckMapper uses its own handle, 2. Data written to a handle can only land in the file open on that handle.
/// - A write's reply is never trusted. Every write is read back (the read command, 08, is one SignalRGB never sends to
///   this mouse, so read replies are ours) and written again if it doesn't match.
/// - Sizes come only from a successful describe, and every file is read until two reads agree.
/// Admiral reads the same files: <see cref="MouseLock"/> keeps the two programs off handle 2 at the same time.
/// </remarks>
public sealed class MouseDevice : IDisposable
{
    public const ushort PidScimitarSE = 0x2B22;
    public const ushort UsagePage = 0xFF42, CommandUsage = 0x01;
    public const ushort PropOperatingMode = 3;
    public const uint ModeSelfOperated = 1, ModeHostControlled = 2;

    private const byte Wired = 0x08, Handle = 2;
    private const byte CmdSet = 1, CmdGet = 2, CmdClose = 5, CmdWriteBegin = 6, CmdWriteCont = 7, CmdRead = 8,
        CmdDescribe = 9, CmdOpen = 0x0D;
    private const byte StatusSuccess = 0, StatusHandleBusy = 3;

    private readonly HidDevice _dev;
    private readonly SemaphoreSlim _lock = new(1, 1);
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMilliseconds(1500);
    public Action<string>? Log { get; set; }

    private MouseDevice(HidDevice dev) { _dev = dev; }

    public static MouseDevice? Open() =>
        HidDevice.Open(Bragi.Vid, PidScimitarSE, UsagePage, CommandUsage) is { } d ? new MouseDevice(d) : null;

    /// <summary>True when the mouse is only reachable through a wireless receiver (so not over its cable).</summary>
    public static bool OnReceiverOnly() => !HidDevice.Describe(Bragi.Vid, PidScimitarSE).Any()
        && Bragi.ReceiverIds.Any(pid => HidDevice.Describe(Bragi.Vid, pid).Any());

    // ---------------- properties ----------------

    private async Task<uint?> GetPropertyAsync(ushort id)
    {
        var r = await CommandAsync(CmdGet, [(byte)id, (byte)(id >> 8)]);
        return r[2] == StatusSuccess && r.Length >= 7 ? BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(3)) : null;
    }

    /// <summary>The operating mode, read until two answers in a row agree and are a real mode (SignalRGB's own reads interleave).</summary>
    public async Task<uint> GetModeAsync()
    {
        uint? last = null;
        for (int i = 0; i < 6; i++)
        {
            var v = await GetPropertyAsync(PropOperatingMode);
            if (v is ModeSelfOperated or ModeHostControlled && v == last) return v.Value;
            last = v;
        }
        throw new BragiException("The mouse didn't say which mode it's in.");
    }

    /// <summary>
    /// Host-controlled mode for writing, like the keyboard. Returns false (and changes nothing) when it already was,
    /// e.g. because SignalRGB holds it; pass the result to <see cref="LeaveHostControlAsync"/>.
    /// </summary>
    public async Task<bool> EnterHostControlAsync()
    {
        if (await GetModeAsync() == ModeHostControlled) return false;
        await SetModeAsync(ModeHostControlled);
        return true;
    }

    public async Task LeaveHostControlAsync(bool switched)
    {
        if (switched) await SetModeAsync(ModeSelfOperated);
    }

    private async Task SetModeAsync(uint mode)
    {
        var p = new byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(p, PropOperatingMode);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(2), mode);
        await CommandAsync(CmdSet, p);
        if (await GetModeAsync() != mode) throw new BragiException($"The mouse didn't switch to mode {mode}.");
        Log?.Invoke($"mouse mode {mode}");
    }

    // ---------------- files ----------------

    /// <summary>Reads a whole file, or null if it doesn't exist. Holds <see cref="MouseLock"/>.</summary>
    public async Task<byte[]?> ReadFileAsync(ushort fileId)
    {
        using var held = await MouseLock.AcquireAsync();
        return await ReadUnlockedAsync(fileId);
    }

    private async Task<byte[]?> ReadUnlockedAsync(ushort fileId)
    {
        byte[]? last = null;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            byte[]? d;
            // A reply can get lost among SignalRGB's (seen once: a describe timed out); try that read again.
            try { d = await ReadOnceAsync(fileId); }
            catch (BragiException e) when (attempt < 4) { Log?.Invoke($"mouse file {fileId}: {e.Message} Trying again."); continue; }
            if (d == null) return null;
            if (last != null && d.AsSpan().SequenceEqual(last)) return d;
            last = d;
        }
        throw new BragiException($"Mouse file {fileId}: two reads never agreed.");
    }

    /// <summary>True when the file exists. Holds <see cref="MouseLock"/>.</summary>
    public async Task<bool> FileExistsAsync(ushort fileId)
    {
        using var held = await MouseLock.AcquireAsync();
        try { return await OpenAsync(fileId); }
        finally { await CloseAsync(); }
    }

    /// <summary>
    /// Writes a whole existing file and reads it back, writing again up to twice if it doesn't match.
    /// Throws if it never does. Holds <see cref="MouseLock"/> for all of it.
    /// </summary>
    public async Task WriteFileVerifiedAsync(ushort fileId, byte[] content)
    {
        using var held = await MouseLock.AcquireAsync();
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            await WriteOnceAsync(fileId, content);
            var back = await ReadUnlockedAsync(fileId);
            if (back != null && back.AsSpan().SequenceEqual(content)) return;
            Log?.Invoke($"mouse file {fileId}: read back {(back == null ? "nothing" : Convert.ToHexString(back))}, attempt {attempt}");
        }
        throw new BragiException($"Mouse file {fileId} didn't read back as written.");
    }

    private async Task WriteOnceAsync(ushort fileId, byte[] content)
    {
        try
        {
            // Only existing files: the mouse refuses to create new ones (create answers status 1).
            if (!await OpenAsync(fileId)) throw new BragiException($"Mouse file {fileId} doesn't exist; DeckMapper only rewrites existing files.");
            // First packet: 08 06 handle len32 data (57 bytes of data), then 08 07 handle data (61 bytes each).
            int first = _dev.OutputReportLength - 1 - 2 - 5;
            int n = Math.Min(first, content.Length);
            var begin = new byte[5 + n];
            begin[0] = Handle;
            BinaryPrimitives.WriteUInt32LittleEndian(begin.AsSpan(1), (uint)content.Length);
            content.AsSpan(0, n).CopyTo(begin.AsSpan(5));
            await CommandAsync(CmdWriteBegin, begin);
            int step = first + 4;
            for (int off = first; off < content.Length; off += step)
            {
                int m = Math.Min(step, content.Length - off);
                var cont = new byte[1 + m];
                cont[0] = Handle;
                content.AsSpan(off, m).CopyTo(cont.AsSpan(1));
                await CommandAsync(CmdWriteCont, cont);
            }
        }
        finally { await CloseAsync(); }
    }

    private async Task<byte[]?> ReadOnceAsync(ushort fileId)
    {
        try
        {
            if (!await OpenAsync(fileId)) return null;
            var d = await CommandAsync(CmdDescribe, [Handle, 0], r => r[2] == StatusSuccess);
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(5, 4));
            if (size > 64 * 1024) throw new BragiException($"Mouse file {fileId}: unbelievable size {size}.");
            var result = new List<byte>(size);
            while (result.Count < size)
            {
                var c = await CommandAsync(CmdRead, [Handle]);
                if (c[2] != StatusSuccess) throw new BragiException($"Mouse file {fileId}: read failed ({c[2]}).");
                result.AddRange(c.Skip(3).Take(size - result.Count));
            }
            return result.ToArray();
        }
        finally { await CloseAsync(); }
    }

    /// <summary>Opens a file on handle 2. False if it doesn't exist.</summary>
    private async Task<bool> OpenAsync(ushort fileId)
    {
        byte[] p = [Handle, (byte)fileId, (byte)(fileId >> 8)];
        var o = await CommandAsync(CmdOpen, p);
        if (o[2] == StatusHandleBusy)
        {
            await CloseAsync(); // left open after a crash
            o = await CommandAsync(CmdOpen, p);
        }
        return o[2] == StatusSuccess;
    }

    private async Task CloseAsync()
    {
        try { await CommandAsync(CmdClose, [1, Handle]); } catch (BragiException) { /* best effort */ }
    }

    // ---------------- transport ----------------

    /// <summary>Sends <c>08 cmd args</c> and returns the first reply echoing the command (and passing <paramref name="accept"/>).</summary>
    private async Task<byte[]> CommandAsync(byte cmd, byte[] args, Func<byte[], bool>? accept = null)
    {
        await _lock.WaitAsync();
        try
        {
            var pkt = new byte[2 + args.Length];
            pkt[0] = Wired;
            pkt[1] = cmd;
            args.CopyTo(pkt, 2);
            _dev.FlushInput();
            using var cts = new CancellationTokenSource(Timeout);
            await _dev.WriteAsync(pkt, cts.Token);
            while (true)
            {
                var r = await _dev.ReadAsync(cts.Token);
                if (r.Length > 2 && r[1] == cmd && (accept == null || accept(r))) return r;
            }
        }
        catch (OperationCanceledException) { throw new BragiException($"The mouse didn't answer (command {cmd})."); }
        finally { _lock.Release(); }
    }

    public void Dispose() { _dev.Dispose(); _lock.Dispose(); }
}
