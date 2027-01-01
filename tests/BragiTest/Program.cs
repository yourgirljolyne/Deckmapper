using System.Buffers.Binary;
using DeckMapper;

// Runs Bragi.cs against a simulated keyboard (FakeKeyboard.cs). No real keyboard is touched.
byte[] list = Convert.FromHexString("13000500606D0000000000000000"), card = Convert.FromHexString("3800BD7F000000000000000000000000"),
    mine = Convert.FromHexString("3800C76D000000000000000000000000");
int failed = 0;

async Task Test(string name, Func<FakeKeyboard, Bragi, Task<bool>> body)
{
    var kb = FakeKeyboard.Current = new FakeKeyboard();
    kb.Files[15] = list; kb.Files[62] = mine;
    using var b = Bragi.Open()!;
    b.Timeout = TimeSpan.FromMilliseconds(150);
    bool ok; string note = "";
    try { await b.StartSessionAsync(); ok = await body(kb, b); } catch (Exception e) { ok = false; note = " (" + e.Message + ")"; }
    if (!kb.Files[15].SequenceEqual(list)) { ok = false; note += " PROFILE LIST OVERWRITTEN"; }
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}{note}");
    if (!ok) failed++;
}
bool Is(byte[]? a, byte[] b) => a != null && a.SequenceEqual(b);
async Task<bool> Quiet(Func<Task> t) { try { await t(); return true; } catch (BragiException) { return false; } }

await Test("plain read, write, create and missing file", async (kb, b) =>
{
    var big = new byte[3000]; new Random(1).NextBytes(big);
    await b.WriteFileAsync(62, card); await b.WriteFileAsync(31000, big);
    return Is(kb.Files[62], card) && Is(await b.ReadFileAsync(31000), big) && await b.ReadFileAsync(40000) == null;
});
await Test("queued 'opened' reply for file 15, buffer still holding 15", async (kb, b) =>
{
    // Another handle with the same session id opened 15; its reply is queued here and 15 is still on the buffer.
    kb.Open = 15; kb.Queue(FakeKeyboard.Reply(13, kb.LastSession, 0));
    await b.WriteFileAsync(62, card);
    return Is(kb.Files[62], card);
});
await Test("queued 'no session' reply of another program", async (kb, b) =>
{
    int before = kb.SessionStarts;
    kb.Queue(FakeKeyboard.Reply(13, 99, 0, error: 15));
    await b.WriteFileAsync(62, card);
    return Is(kb.Files[62], card) && kb.SessionStarts == before;
});
await Test("open reply comes after the timeout", async (kb, b) =>
{
    kb.DelayNext = (13, 400); kb.DropNext = 5; // 15 opens late, and the close is lost
    await Quiet(() => b.ReadFileAsync(15));
    await Quiet(() => b.WriteFileAsync(62, card));
    await b.WriteFileAsync(62, card);
    return Is(kb.Files[62], card);
});
await Test("session lost before the write, another program opens 15", async (kb, b) =>
{
    kb.BeforeNext = (6, () => { kb.ExpireSessions(); kb.Open = 15; });
    await b.WriteFileAsync(62, card);
    return Is(kb.Files[62], card);
});
await Test("session lost halfway through a long write", async (kb, b) =>
{
    var big = new byte[5000]; new Random(2).NextBytes(big);
    kb.BeforeNext = (7, () => { kb.ExpireSessions(); kb.Open = 15; });
    await b.WriteFileAsync(32701, big);
    return Is(kb.Files[32701], big);
});
await Test("session lost halfway through a read", async (kb, b) =>
{
    kb.BeforeNext = (8, () => { kb.ExpireSessions(); kb.Open = 15; });
    return Is(await b.ReadFileAsync(62), mine);
});
await Test("another program swaps the file once after the open", async (kb, b) =>
{
    kb.AfterNext = (13, () => kb.Open = 15);
    await b.WriteFileAsync(62, card);
    return Is(kb.Files[62], card);
});
await Test("told to write a screen entry into the profile list: refused", async (kb, b) => !await Quiet(() => b.WriteFileAsync(15, card)));
await Test("same kind of file is still allowed", async (kb, b) => { await b.WriteFileAsync(15, list); return true; });

Console.WriteLine(failed == 0 ? "All passed." : $"{failed} failed.");
return failed;
