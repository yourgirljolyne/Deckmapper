using System.Buffers.Binary;
using System.Text.Json;

namespace DeckMapper;

/// <summary>One mouse button: what it does and how it was stored.</summary>
public sealed class MouseButtonConfig
{
    public KeyAction Action = KeyAction.Default;
    /// <summary>Action file and options of the loaded assignment (0 when it had none).</summary>
    public ushort File, Options;
    public MouseButtonConfig Clone() => (MouseButtonConfig)MemberwiseClone();
}

/// <summary>A snapshot of the mouse's button setup, as files plus the parsed model.</summary>
public sealed class MouseState
{
    public ushort ProfileId, AssignFile, MapFile;
    public string ProfileName = "";
    public byte[] MapBytes = [];
    /// <summary>Bytes 2-3 of the assignments file, written back as they were.</summary>
    public byte[] AssignExtra = [0, 0];
    public Dictionary<byte, MouseButtonConfig> Buttons = [];
    /// <summary>Assignments on layers other than the main one (the mouse has none we know of): kept exactly.</summary>
    public List<(byte key, RawAssign a)> OtherAssigns = [];
    public List<byte> AssignOrder = [];
    public Dictionary<ushort, byte[]> Files = [];
    /// <summary>The profile list, the profile and every file it points at: never an action file.</summary>
    public HashSet<ushort> ProfileFiles = [];

    public MouseState Clone()
    {
        var s = (MouseState)MemberwiseClone();
        s.Buttons = Buttons.ToDictionary(b => b.Key, b => b.Value.Clone());
        return s;
    }
}

/// <summary>
/// Reads and writes the SCIMITAR ELITE WIRELESS SE's button assignments. Same layout as the keyboard (see
/// <see cref="KeyStore"/>): profile list 15 -> profile -> assignments (offset 6, tag 0xAC3D instead of 45) and key
/// mappings (offset 14, one byte per button, bit 0 = the button does its own default). Only the main layer exists.
/// Buttons: 0 left, 1 right, 2 wheel click, 3 the button behind the wheel, 4 the button underneath, 5-16 side keys 1-12.
/// </summary>
public sealed class MouseStore : IDisposable
{
    public const ushort AssignTag = 0xAC3D;
    public const int ButtonCount = 17;
    /// <summary>Left click is never changed, so a mistake can't leave the mouse without a way to click.</summary>
    public const byte LockedButton = 0;

    private MouseDevice? _m;
    public Action<string>? Log { get; set; }

    public static string Name(byte id) => id switch
    {
        0 => "Left click", 1 => "Right click", 2 => "Wheel click", 3 => "Button behind the wheel", 4 => "Button underneath",
        _ => $"Side key {id - 4}",
    };

    private MouseDevice Device()
    {
        if (_m != null) return _m;
        var m = MouseDevice.Open() ?? throw new BragiException(MouseDevice.OnReceiverOnly()
            ? "The mouse is on its wireless receiver. Plug in its USB cable: its buttons can only be changed over the cable."
            : "Mouse not found. Plug the SCIMITAR ELITE WIRELESS SE in with its USB cable.");
        m.Log = Log;
        return _m = m;
    }

    public void Dispose() { _m?.Dispose(); _m = null; }

    public static string BackupRoot => KeyStore.BackupRoot;

    // ---------------- loading ----------------

    public async Task<MouseState> LoadAsync()
    {
        var m = Device();
        var s = new MouseState();
        async Task<byte[]?> Read(ushort id)
        {
            if (id == 0) return null;
            if (s.Files.TryGetValue(id, out var c)) return c;
            var d = await m.ReadFileAsync(id);
            if (d != null) s.Files[id] = d;
            return d;
        }

        var list = await Read(15) ?? throw new BragiException("The mouse has no profile list.");
        if (list.Length < 6 || BinaryPrimitives.ReadUInt16LittleEndian(list.AsSpan(2)) == 0)
            throw new BragiException("The mouse has no profiles.");
        s.ProfileId = BinaryPrimitives.ReadUInt16LittleEndian(list.AsSpan(4));
        var p = await Read(s.ProfileId) ?? throw new BragiException($"Mouse profile {s.ProfileId} is missing.");
        ushort U(int o) => o + 2 <= p.Length ? BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(o)) : (ushort)0;
        s.AssignFile = U(6);
        s.MapFile = U(14);
        int nameLen = U(30);
        if (32 + nameLen <= p.Length) s.ProfileName = System.Text.Encoding.UTF8.GetString(p, 32, nameLen).TrimEnd('\0');
        s.ProfileFiles.Add(15);
        s.ProfileFiles.Add(s.ProfileId);
        for (int o = 6; o <= 28; o += 2) if (U(o) != 0) s.ProfileFiles.Add(U(o));
        if (s.AssignFile == 0 || s.MapFile == 0)
            throw new BragiException("This mouse profile has no button files yet. Change any button once in iCUE, then try again.");

        s.MapBytes = await Read(s.MapFile) ?? throw new BragiException("The mouse's key mapping file is missing.");
        if (s.MapBytes.Length < 2 + ButtonCount) throw new BragiException($"The mouse's key mapping file is too short ({s.MapBytes.Length} bytes).");
        var assign = await Read(s.AssignFile) ?? [];
        var main = new Dictionary<byte, RawAssign>();
        if (assign.Length >= 4)
        {
            ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(assign);
            if (tag != AssignTag) throw new BragiException($"Unknown mouse assignment format ({tag}). DeckMapper only knows {AssignTag}.");
            s.AssignExtra = assign[2..4];
            int a = 4;
            while (a + 2 <= assign.Length)
            {
                byte key = assign[a];
                int n = assign[a + 1];
                a += 2;
                if (!s.AssignOrder.Contains(key)) s.AssignOrder.Add(key);
                for (int j = 0; j < n && a + 6 <= assign.Length; j++, a += 6)
                {
                    var ra = new RawAssign(BinaryPrimitives.ReadUInt16LittleEndian(assign.AsSpan(a)),
                        BinaryPrimitives.ReadUInt16LittleEndian(assign.AsSpan(a + 2)),
                        BinaryPrimitives.ReadUInt16LittleEndian(assign.AsSpan(a + 4)));
                    if (s.ProfileFiles.Contains(ra.FileId)) { Log?.Invoke($"button {key} pointed at profile file {ra.FileId}; dropped"); continue; }
                    if (ra.Flags == Flags.Main && key < ButtonCount && !main.ContainsKey(key)) main[key] = ra;
                    else s.OtherAssigns.Add((key, ra));
                }
            }
        }

        for (byte id = 0; id < ButtonCount; id++)
        {
            var c = new MouseButtonConfig();
            bool ownDefault = (s.MapBytes[2 + id] & 1) != 0;
            if (main.TryGetValue(id, out var ra))
            {
                c.File = ra.FileId;
                c.Options = ra.Options;
                var d = await Read(ra.FileId);
                c.Action = d == null ? new KeyAction(ActionKind.Kept, [], $"Missing action file {ra.FileId}") : Decode(d);
                if (c.Action.Macro is { } macro) c.Action = KeyAction.FromMacro(macro with { StopOnRelease = (ra.Options & 64) != 0 });
                // An assignment with the default still switched on isn't active: the button does its own thing.
                if (ownDefault) c.Action = KeyAction.Default;
            }
            else c.Action = ownDefault ? KeyAction.Default : KeyAction.Disabled;
            s.Buttons[id] = c;
        }
        return s;
    }

    /// <summary>The keyboard's decoder; built-in functions get a readable name.</summary>
    public static KeyAction Decode(byte[] d)
    {
        var a = KeyStore.DecodeAction(d);
        if (a.Kind == ActionKind.Kept && a.KeptText == "Internal function" && d.Length >= 10)
            return a with { KeptText = $"Built-in function {BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(8))}" };
        return a;
    }

    // ---------------- saving ----------------

    public sealed record SaveResult(string? Backup, List<ushort> Writes, List<ushort> Deleted, Dictionary<ushort, byte[]> Bytes);

    /// <summary>
    /// Writes <paramref name="edited"/> to the mouse. <paramref name="loaded"/> must be the state it was edited from: the
    /// mouse is read again first and nothing is written if its buttons changed in the meantime (iCUE?). Backs up first,
    /// writes action files before the files that point at them, reads every write back, then gives the profile a new
    /// cookie so the mouse reloads its buttons. Deletes nothing.
    /// </summary>
    /// <remarks>
    /// The mouse refuses to create files (create answers status 1 for any id, 2026-12-03), so a button's action always
    /// goes into the file it already has. A button set back to Default keeps its file and assignment, with its key-mapping
    /// bit 0 (the button's own default) switched on, so it can get an action again later. A button with no file can't
    /// be given one here (<see cref="CanChange"/>).
    /// </remarks>
    public async Task<SaveResult> SaveAsync(MouseState loaded, MouseState edited, IProgress<string>? status = null, bool dryRun = false)
    {
        status?.Report("Checking the mouse");
        var fresh = await LoadAsync();
        foreach (var id in new[] { loaded.AssignFile, loaded.MapFile })
            if (!fresh.Files.TryGetValue(id, out var now) || !loaded.Files.TryGetValue(id, out var was) || !now.SequenceEqual(was))
                throw new BragiException("The mouse's buttons changed since DeckMapper read them (iCUE?). Press Reload, then make your changes again.");
        if (!edited.Buttons[LockedButton].Action.Same(fresh.Buttons[LockedButton].Action))
            throw new BragiException("Left click can't be changed.");

        var m = Device();
        var used = new HashSet<ushort>(fresh.OtherAssigns.Select(o => o.a.FileId));
        foreach (var c in edited.Buttons.Values) if (c.Action.Kind == ActionKind.Kept && c.File != 0) used.Add(c.File);
        var owner = new Dictionary<ushort, byte[]>();

        // The file the button already has. There's no other: the mouse won't create new ones.
        ushort FileFor(byte button, KeyAction a, ushort previous)
        {
            if (previous == 0 || used.Contains(previous) || fresh.ProfileFiles.Contains(previous))
                throw new BragiException($"{Name(button)} has no action slot of its own on the mouse, and the mouse won't let DeckMapper add one. " +
                    "Give it any action once in iCUE; DeckMapper can change it from then on. Nothing was written.");
            used.Add(previous);
            owner[previous] = KeyStore.EncodeAction(a);
            return previous;
        }

        var map = (byte[])fresh.MapBytes.Clone();
        var entries = new Dictionary<byte, List<RawAssign>>();
        for (byte id = 0; id < ButtonCount; id++)
        {
            var c = edited.Buttons[id];
            var list = entries[id] = [];
            if (c.Action.Kind == ActionKind.Disabled && fresh.Buttons[id].Action.Kind != ActionKind.Disabled)
                throw new BragiException($"{Name(id)} can't be switched off here (it would lose its action slot). Nothing was written.");
            bool ownDefault = c.Action.Kind == ActionKind.Default;
            map[2 + id] = (byte)(ownDefault ? map[2 + id] | 1 : map[2 + id] & ~1);
            if (ownDefault)
            {
                // Keep the slot: same assignment, unused while bit 0 is on.
                if (c.File != 0 && !used.Contains(c.File) && !fresh.ProfileFiles.Contains(c.File))
                {
                    used.Add(c.File);
                    list.Add(new RawAssign(Flags.Main, c.File, c.Options));
                }
                continue;
            }
            if (!c.Action.NeedsFile) continue;
            ushort file = c.Action.Kind == ActionKind.Kept ? c.File : FileFor(id, c.Action, c.File);
            list.Add(new RawAssign(Flags.Main, file, c.Action.OptionsFor(c.Options)));
        }
        foreach (var (key, a) in fresh.OtherAssigns)
            (entries.TryGetValue(key, out var l) ? l : entries[key] = []).Add(a);

        var assign = new List<byte>();
        assign.AddRange([AssignTag & 0xFF, AssignTag >> 8]);
        assign.AddRange(fresh.AssignExtra);
        var referenced = new HashSet<ushort>();
        int Rank(byte k) { int i = fresh.AssignOrder.IndexOf(k); return i < 0 ? 1000 + k : i; }
        foreach (var (key, list) in entries.Where(e => e.Value.Count > 0).OrderBy(e => Rank(e.Key)))
        {
            assign.Add(key);
            assign.Add((byte)list.Count);
            foreach (var e in list)
            {
                assign.AddRange([(byte)e.Flags, (byte)(e.Flags >> 8), (byte)e.FileId, (byte)(e.FileId >> 8), (byte)e.Options, (byte)(e.Options >> 8)]);
                referenced.Add(e.FileId);
            }
        }

        var clash = owner.Keys.Where(fresh.ProfileFiles.Contains).ToList();
        if (clash.Count > 0)
            throw new BragiException($"DeckMapper was about to write a button action into mouse file {string.Join(", ", clash)}, which belongs to the profile. Nothing was written.");

        var writes = new Dictionary<ushort, byte[]>();
        foreach (var (id, bytes) in owner)
            if (!(fresh.Files.TryGetValue(id, out var old) && old.SequenceEqual(bytes))) writes[id] = bytes;
        byte[] assignBytes = [.. assign];
        if (!map.SequenceEqual(fresh.MapBytes)) writes[fresh.MapFile] = map;
        if (!assignBytes.SequenceEqual(fresh.Files.GetValueOrDefault(fresh.AssignFile) ?? [])) writes[fresh.AssignFile] = assignBytes;
        // Action files first, then the key mappings, then the assignments that point at the action files.
        var order = writes.Keys.OrderBy(id => id == fresh.AssignFile ? 2 : id == fresh.MapFile ? 1 : 0).ToList();
        if (dryRun || order.Count == 0) return new SaveResult(null, order, [], writes);

        string backup = SaveBackup(fresh, "mouse-before-apply");
        bool switched = await m.EnterHostControlAsync();
        try
        {
            int i = 0;
            foreach (var id in order)
            {
                status?.Report($"Writing {++i} of {order.Count}");
                Log?.Invoke($"mouse write {id}: {Convert.ToHexString(writes[id])}");
                try { await m.WriteFileVerifiedAsync(id, writes[id]); }
                catch (BragiException e) { throw new BragiException($"{e.Message} Nothing after it was written; a backup is in {backup}."); }
            }
            status?.Report("Telling the mouse to reload its buttons");
            await BumpCookieAsync(fresh.ProfileId);
        }
        finally { await m.LeaveHostControlAsync(switched); }
        return new SaveResult(backup, order, [], writes);
    }

    /// <summary>A new cookie (unix time) in bytes 2-5 of the profile file, so the mouse reloads its buttons. Nothing else changes.</summary>
    private async Task BumpCookieAsync(ushort profileId)
    {
        var m = Device();
        var p = await m.ReadFileAsync(profileId) ?? throw new BragiException($"Mouse profile {profileId} is missing.");
        if (p.Length < 6) throw new BragiException($"Mouse profile {profileId} is too short.");
        uint old = BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(2));
        uint now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (now == old) now++;
        var updated = (byte[])p.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(updated.AsSpan(2), now);
        for (int i = 0; i < p.Length; i++)
            if (p[i] != updated[i] && i is < 2 or > 5) throw new InvalidOperationException("cookie update would change more than the cookie");
        Log?.Invoke($"mouse cookie {old} -> {now}");
        await m.WriteFileVerifiedAsync(profileId, updated);
    }

    // ---------------- backups ----------------

    private sealed record Manifest(string Device, string Profile, ushort ProfileId, ushort AssignFile, ushort MapFile, ushort[] Files, string Saved);

    public const string DeviceName = "SCIMITAR ELITE WIRELESS SE";

    public static string SaveBackup(MouseState s, string label)
    {
        string dir = Path.Combine(BackupRoot, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{label}");
        Directory.CreateDirectory(dir);
        foreach (var (id, bytes) in s.Files) File.WriteAllBytes(Path.Combine(dir, $"{id}.bin"), bytes);
        var man = new Manifest(DeviceName, s.ProfileName, s.ProfileId, s.AssignFile, s.MapFile, [.. s.Files.Keys.Order()], DateTime.Now.ToString("s"));
        File.WriteAllText(Path.Combine(dir, "backup.json"), JsonSerializer.Serialize(man, new JsonSerializerOptions { WriteIndented = true }));
        return dir;
    }

    /// <summary>True when the folder is a mouse backup (keyboard backups have no Device field).</summary>
    public static bool IsMouseBackup(string dir)
    {
        try
        {
            var j = File.ReadAllText(Path.Combine(dir, "backup.json"));
            return JsonSerializer.Deserialize<Manifest>(j)?.Device == DeviceName;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Puts a mouse backup back: action files, then key mappings and assignments, then a new cookie. The profile list and
    /// the rest of the profile file are never written. Returns the number of files written.
    /// </summary>
    public async Task<int> RestoreAsync(string dir, IProgress<string>? status = null)
    {
        var man = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(Path.Combine(dir, "backup.json")))
            ?? throw new InvalidDataException("backup.json is empty");
        if (man.Device != DeviceName) throw new BragiException("That backup isn't from the mouse.");
        var current = await LoadAsync();
        if (current.ProfileId != man.ProfileId || current.AssignFile != man.AssignFile || current.MapFile != man.MapFile)
            throw new BragiException("That backup is from a different profile layout than the mouse has now.");
        SaveBackup(current, "mouse-before-restore");
        var m = Device();
        var ids = man.Files.Where(id => id != 15 && id != man.ProfileId)
            .OrderBy(id => id == man.AssignFile ? 2 : id == man.MapFile ? 1 : 0).ToList();
        int written = 0;
        bool switched = await m.EnterHostControlAsync();
        try
        {
            foreach (var id in ids)
            {
                var bytes = File.ReadAllBytes(Path.Combine(dir, $"{id}.bin"));
                if (current.Files.TryGetValue(id, out var now) && now.SequenceEqual(bytes)) continue;
                if (!current.Files.ContainsKey(id) && await m.ReadFileAsync(id) is { } onMouse && onMouse.SequenceEqual(bytes)) continue;
                status?.Report($"Restoring file {id}");
                await m.WriteFileVerifiedAsync(id, bytes);
                written++;
            }
            if (written > 0) await BumpCookieAsync(man.ProfileId);
        }
        finally { await m.LeaveHostControlAsync(switched); }
        return written;
    }

    /// <summary>
    /// True when DeckMapper can change this button: never left click, and only buttons that have an action file
    /// (the mouse won't create one).
    /// </summary>
    public static bool CanChange(MouseState s, byte id) => id != LockedButton && s.Buttons[id].File != 0;

    // ---------------- self-test ----------------

    /// <summary>
    /// Checks the write path without changing anything: writes a button's action file (one packet) and the assignments
    /// file (several packets) back with exactly the bytes they hold, reading each back. Backs up first.
    /// </summary>
    public async Task<string> SelfTestAsync()
    {
        var m = Device();
        var s = await LoadAsync();
        var action = s.Buttons.Values.FirstOrDefault(c => c.File != 0 && !s.ProfileFiles.Contains(c.File))
            ?? throw new BragiException("No button with an action file to test with.");
        string backup = SaveBackup(s, "mouse-before-selftest");
        foreach (var id in new[] { action.File, s.AssignFile })
        {
            var bytes = s.Files[id];
            await m.WriteFileVerifiedAsync(id, bytes);
            Log?.Invoke($"file {id}: {bytes.Length} bytes written back unchanged and read back");
        }
        return backup;
    }
}
