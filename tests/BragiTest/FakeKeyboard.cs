using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace DeckMapper;

/// <summary>Stands in for the real lock, so tests never hold up the real apps.</summary>
public static class KeyboardLock
{
    private sealed class None : IDisposable { public void Dispose() { } }
    public static Task<IDisposable> AcquireAsync() => Task.FromResult<IDisposable>(new None());
}

/// <summary>The keyboard's file commands with its one shared buffer, plus ways to make things go wrong.</summary>
public sealed class FakeKeyboard
{
    public static FakeKeyboard Current = new();
    public readonly Dictionary<ushort, byte[]> Files = [];
    public int Open = -1;
    public byte LastSession;
    public int SessionStarts;
    public (byte Cmd, int Ms)? DelayNext;
    public byte? DropNext; // the command never arrives
    public (byte Cmd, Action Do)? BeforeNext, AfterNext;
    private readonly HashSet<byte> _sessions = [];
    private readonly ConcurrentQueue<byte[]> _input = new();
    private readonly SemaphoreSlim _ready = new(0);
    private int _readAt, _size;
    private List<byte> _write = [];

    public static byte[] Reply(byte cmd, byte session, byte status, byte[]? data = null, byte error = 0)
    {
        var r = new byte[1024];
        r[1] = error; r[2] = session; r[3] = cmd; r[4] = status;
        data?.CopyTo(r, 5);
        return r;
    }
    public void Queue(byte[] r) { _input.Enqueue(r); _ready.Release(); }
    public void Flush() { while (_ready.Wait(0)) _input.TryDequeue(out _); }
    public void ExpireSessions() => _sessions.Clear();
    public async Task<byte[]> NextAsync(CancellationToken ct) { await _ready.WaitAsync(ct); _input.TryDequeue(out var r); return r!; }

    public void Send(byte[] p)
    {
        byte cmd = p[3];
        if (DropNext == cmd) { DropNext = null; return; }
        if (BeforeNext is { } b && b.Cmd == cmd) { BeforeNext = null; b.Do(); }
        var r = Handle(p);
        if (AfterNext is { } a && a.Cmd == cmd) { AfterNext = null; a.Do(); }
        if (DelayNext is { } d && d.Cmd == cmd) { DelayNext = null; _ = Task.Delay(d.Ms).ContinueWith(_ => Queue(r)); }
        else Queue(r);
    }

    private byte[] Handle(byte[] p)
    {
        byte session = p[2], cmd = p[3];
        var a = p.AsSpan(4);
        if (cmd == 27)
        {
            if (a[0] != 1) return Reply(cmd, session, 0);
            _sessions.Add(++LastSession); SessionStarts++;
            return Reply(cmd, session, 0, [0, 0, 0, 0, LastSession]);
        }
        if (!_sessions.Contains(session)) return Reply(cmd, session, 0, error: 15);
        ushort id = BinaryPrimitives.ReadUInt16LittleEndian(a), openId = BinaryPrimitives.ReadUInt16LittleEndian(a[1..]);
        switch (cmd)
        {
            case 5: Open = -1; return Reply(cmd, session, 0);
            case 11: Files[id] = []; return Reply(cmd, session, 0);
            case 12: Files.Remove(id); return Reply(cmd, session, 0);
            case 13:
                if (Open >= 0) return Reply(cmd, session, 3);
                if (!Files.ContainsKey(openId)) return Reply(cmd, session, 6);
                Open = openId; _readAt = 0;
                return Reply(cmd, session, 0);
        }
        if (Open < 0) return Reply(cmd, session, 3);
        var f = Files[(ushort)Open];
        switch (cmd)
        {
            case 9:
                var d = new byte[6];
                BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(2), f.Length);
                return Reply(cmd, session, 0, d);
            case 8:
                var chunk = f.Skip(_readAt).Take(1019).ToArray();
                _readAt += chunk.Length;
                return Reply(cmd, session, 0, chunk);
            case 6:
                _size = BinaryPrimitives.ReadInt32LittleEndian(a[1..]);
                _write = [.. a[5..].ToArray().Take(_size)];
                break;
            case 7: _write.AddRange(a[1..].ToArray().Take(_size - _write.Count)); break;
            default: return Reply(cmd, session, 1);
        }
        Files[(ushort)Open] = [.. _write];
        return Reply(cmd, session, 0);
    }
}

/// <summary>Same surface as the real HidDevice, as far as Bragi.cs uses it.</summary>
public sealed class HidDevice : IDisposable
{
    public string Path => "fake";
    public int OutputReportLength => 1025;
    public static HidDevice? Open(ushort vid, ushort pid, ushort page, ushort usage) => new();
    public Task WriteAsync(ReadOnlyMemory<byte> packet, CancellationToken ct)
    {
        var p = new byte[1024]; packet.Span.CopyTo(p);
        FakeKeyboard.Current.Send(p);
        return Task.CompletedTask;
    }
    public Task<byte[]> ReadAsync(CancellationToken ct) => FakeKeyboard.Current.NextAsync(ct);
    public void FlushInput() => FakeKeyboard.Current.Flush();
    public void Dispose() { }
}
