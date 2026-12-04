using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace DeckMapper;

/// <summary>
/// The SCIMITAR ELITE WIRELESS SE: its buttons on the left, the editor for the selected one on the right. Writes to the
/// mouse's own memory, so the buttons work wherever the mouse goes; Admiral plays them while SignalRGB holds the mouse.
/// </summary>
internal sealed class MouseForm : Form
{
    private readonly MouseStore _store = new();
    private MouseState? _loaded, _edited;
    private bool _busy, _dirty, _closing;
    private byte? _selected;

    private readonly MouseView _view = new() { Dock = DockStyle.Fill, MinimumSize = new Size(480, 320) };
    private readonly Button _apply = Btn("Apply to mouse"), _reload = Btn("Reload"), _undo = Btn("Undo changes"), _backups = Btn("Backups…");
    private readonly Panel _side = new() { Dock = DockStyle.Right, Width = 380, Padding = new Padding(14, 10, 10, 10), AutoScroll = true };
    private readonly KeyCatcher _tester = new() { Dock = DockStyle.Fill, Hint = "Key tester: click here and press mouse buttons that send keys, to see what Windows receives" };
    private readonly ToolStripStatusLabel _status = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolTip _tips = new();

    public MouseForm()
    {
        Text = "DeckMapper: mouse";
        Font = new Font("Segoe UI", 9.5f);
        ClientSize = new Size(1040, 620);
        MinimumSize = new Size(900, 520);
        StartPosition = FormStartPosition.CenterScreen;

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8, 6, 8, 2), WrapContents = false };
        top.Controls.AddRange([_apply, _undo, _reload, Spacer(24), _backups]);
        _apply.Font = new Font(Font, FontStyle.Bold);
        var testerHost = new Panel { Dock = DockStyle.Bottom, Height = 64, Padding = new Padding(10, 6, 10, 6) };
        testerHost.Controls.Add(_tester);
        var status = new StatusStrip();
        status.Items.Add(_status);

        Controls.Add(_view);
        Controls.Add(_side);
        Controls.Add(top);
        Controls.Add(testerHost);
        Controls.Add(status);

        _tips.SetToolTip(_apply, "Write the changes to the mouse (a backup of the current setup is saved first)");
        _tips.SetToolTip(_undo, "Forget the changes you haven't applied");
        _tips.SetToolTip(_reload, "Read the buttons from the mouse again");
        _tips.SetToolTip(_backups, "Open or restore the mouse backups DeckMapper saved before each change");

        _view.ButtonSelected += id => { _selected = id; ShowEditor(); };
        _apply.Click += async (_, _) => await ApplyAsync();
        _reload.Click += async (_, _) => { if (ConfirmDiscard()) await LoadAsync(); };
        _undo.Click += (_, _) => { if (_loaded != null) { SetState(_loaded.Clone(), dirty: false); SetStatus("Changes undone."); } };
        _backups.Click += async (_, _) => await BackupsAsync();
        var history = new List<string>();
        _tester.KeyPressed += (code, held, name) =>
        {
            history.Insert(0, code == 0 ? name : held.Count > 1 ? KeyCodes.ComboName(held) : KeyCodes.KeyName(code));
            if (history.Count > 12) history.RemoveAt(history.Count - 1);
            _tester.Shown = $"Windows received:  {history[0]}\n{string.Join("  ·  ", history.Skip(1))}";
            _tester.Invalidate();
        };

        Shown += async (_, _) => await LoadAsync();
        FormClosing += OnClosing;
        UpdateUi();
        ShowEditor();
    }

    private static Button Btn(string text) => new() { Text = text, AutoSize = true, Padding = new Padding(6, 2, 6, 2), Margin = new Padding(0, 0, 6, 0) };
    private static Control Spacer(int w) => new Panel { Width = w, Height = 1 };

    // ---------------- mouse I/O ----------------

    private async Task RunAsync(string what, Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        UpdateUi();
        SetStatus(what + "…");
        Cursor = Cursors.WaitCursor;
        try { await action(); }
        catch (Exception e) when (e is BragiException or IOException or InvalidOperationException or InvalidDataException)
        {
            SetStatus(e.Message);
            if (what.StartsWith("Writing")) MessageBox.Show(this, e.Message, "DeckMapper", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            Cursor = Cursors.Default;
            _busy = false;
            UpdateUi();
        }
    }

    private Task LoadAsync() => RunAsync("Reading the buttons from the mouse", async () =>
    {
        _loaded = await _store.LoadAsync();
        SetState(_loaded.Clone(), dirty: false);
        int changed = _loaded.Buttons.Values.Count(c => c.Action.Kind != ActionKind.Default);
        SetStatus($"Mouse profile \"{_loaded.ProfileName}\": {changed} button{(changed == 1 ? "" : "s")} changed from default.");
    });

    private Task ApplyAsync() => RunAsync("Writing to the mouse", async () =>
    {
        if (_loaded == null || _edited == null) return;
        var r = await _store.SaveAsync(_loaded, _edited, new Progress<string>(SetStatus));
        TellAdmiral();
        _loaded = await _store.LoadAsync();
        SetState(_loaded.Clone(), dirty: false);
        SetStatus(r.Writes.Count == 0 ? "Nothing to change."
            : $"Done: wrote {r.Writes.Count} file{(r.Writes.Count == 1 ? "" : "s")}. Try the buttons (and the key tester below).");
    });

    /// <summary>Admiral plays the mouse's buttons while SignalRGB holds it: tell it to read them again.</summary>
    private static void TellAdmiral()
    {
        if (EventWaitHandle.TryOpenExisting("Admiral.ReloadKeys", out var ev)) { ev.Set(); ev.Dispose(); }
    }

    private async Task BackupsAsync()
    {
        Directory.CreateDirectory(MouseStore.BackupRoot);
        using var d = new FolderBrowserDialog
        {
            Description = "Pick a mouse backup to put back on the mouse (Cancel to just look). Mouse backups have \"mouse\" in their name.",
            InitialDirectory = MouseStore.BackupRoot, UseDescriptionForTitle = true, ShowNewFolderButton = false,
        };
        if (d.ShowDialog(this) != DialogResult.OK)
        {
            if (MessageBox.Show(this, "Open the backups folder?", "DeckMapper", MessageBoxButtons.YesNo) == DialogResult.Yes)
                Process.Start(new ProcessStartInfo("explorer.exe", MouseStore.BackupRoot) { UseShellExecute = true });
            return;
        }
        if (!MouseStore.IsMouseBackup(d.SelectedPath))
        {
            MessageBox.Show(this, "That folder isn't a mouse backup. Keyboard backups are restored from the keyboard window.", "DeckMapper");
            return;
        }
        if (MessageBox.Show(this, $"Put the mouse buttons from\n{Path.GetFileName(d.SelectedPath)}\nback on the mouse?\n\nWhat's on it now is backed up first.",
            "Restore mouse backup", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        await RunAsync("Writing the backup to the mouse", async () =>
        {
            int n = await _store.RestoreAsync(d.SelectedPath, new Progress<string>(SetStatus));
            TellAdmiral();
            _loaded = await _store.LoadAsync();
            SetState(_loaded.Clone(), dirty: false);
            SetStatus($"Backup restored ({n} file{(n == 1 ? "" : "s")} written).");
        });
    }

    // ---------------- editing ----------------

    private void SetState(MouseState s, bool dirty)
    {
        _edited = s;
        _dirty = dirty;
        _view.State = s;
        ShowEditor();
        UpdateUi();
    }

    private void Changed()
    {
        _dirty = true;
        _view.Invalidate();
        UpdateUi();
    }

    private void ShowEditor()
    {
        _side.SuspendLayout();
        foreach (Control c in _side.Controls) c.Dispose();
        _side.Controls.Clear();
        var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Top };
        _side.Controls.Add(flow);

        if (_edited == null || _selected is not { } id)
        {
            flow.Controls.Add(Para(_edited == null ? "Reading the mouse…" :
                "Click a button to change what it does.\n\n" +
                "Blue buttons are changed from the default. Changes go into the mouse's own memory, so they work on any PC " +
                "and on the wireless receiver. While SignalRGB holds the mouse on its cable, Admiral plays them.\n\n" +
                "Changes are only written when you press Apply to mouse."));
        }
        else ButtonEditor(flow, id);
        _side.ResumeLayout();
    }

    private void ButtonEditor(FlowLayoutPanel flow, byte id)
    {
        var c = _edited!.Buttons[id];
        flow.Controls.Add(new Label { Text = MouseStore.Name(id), AutoSize = true, Font = new Font("Segoe UI Semibold", 14f), Margin = new Padding(0, 0, 0, 6) });

        if (id == MouseStore.LockedButton)
        {
            flow.Controls.Add(Para("Left click can't be changed here, so a mistake can never leave the mouse without a way to click."));
            return;
        }
        if (!MouseStore.CanChange(_edited, id))
        {
            flow.Controls.Add(Para($"Does: {Describe(c.Action)}.\n\n" +
                "This button has no action slot on the mouse yet, and the mouse won't let DeckMapper add one. " +
                "Give it any action once in iCUE; DeckMapper can change it from then on."));
            return;
        }

        flow.Controls.Add(Para(id == 4 && c.Action.Kind == ActionKind.Kept
            ? "Default: the mouse's own function. It now runs a built-in Corsair function, which DeckMapper keeps as it is unless you pick something else."
            : "Default: the mouse's own function for this button."));
        flow.Controls.Add(new Label { Text = "Does", AutoSize = true, Font = new Font("Segoe UI Semibold", 10f), Margin = new Padding(0, 10, 0, 4) });
        var ed = new ActionEditor(allowDisabled: false) { Value = c.Action };
        flow.Controls.Add(ed);
        ed.Changed += (_, _) => { c.Action = ed.Value; Changed(); };

        if (id == 3)
            flow.Controls.Add(Para("While SignalRGB holds the mouse, it also uses this button for DPI up. Its \"DPI Buttons As Macro Keys\" setting stops that (it sends F13 instead)."));
        flow.Controls.Add(Para("Macros: Admiral plays every step. The mouse on its own may only play keys and waits, like the keyboard."));

        var reset = Btn("Reset to default");
        reset.Margin = new Padding(0, 16, 0, 0);
        reset.Click += (_, _) => { c.Action = KeyAction.Default; Changed(); ShowEditor(); };
        _tips.SetToolTip(reset, "Back to the mouse's own function. The button keeps its action slot, so it can get an action again later.");
        flow.Controls.Add(reset);
    }

    internal static string Describe(KeyAction a) => a.Kind switch
    {
        ActionKind.Default => "its own function",
        ActionKind.Disabled => "nothing (switched off)",
        _ => a.Describe(),
    };

    private static Label Para(string t, int w = 340) => new() { Text = t, AutoSize = true, MaximumSize = new Size(w, 0), Margin = new Padding(0, 4, 0, 8), ForeColor = SystemColors.GrayText };

    // ---------------- misc ----------------

    private void UpdateUi()
    {
        bool ready = !_busy && _edited != null;
        _apply.Enabled = ready && _dirty;
        _undo.Enabled = ready && _dirty;
        _reload.Enabled = !_busy;
        _backups.Enabled = !_busy;
        _view.Enabled = ready;
        _side.Enabled = ready;
        Text = _dirty ? "DeckMapper: mouse • not applied yet" : "DeckMapper: mouse";
    }

    private void SetStatus(string s) => _status.Text = s;

    private bool ConfirmDiscard() => !_dirty || MessageBox.Show(this, "Forget the changes you haven't applied?", "DeckMapper",
        MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;

    private async void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (_closing) return;
        if (!ConfirmDiscard()) { e.Cancel = true; return; }
        e.Cancel = true;
        _closing = true;
        while (_busy) await Task.Delay(50);
        _store.Dispose();
        Close();
    }
}

/// <summary>The SCIMITAR's buttons: top (left, wheel, right, the one behind the wheel), underneath, and the 12 side keys.</summary>
internal sealed class MouseView : Control
{
    private static readonly Color Board = Color.FromArgb(24, 25, 28), Cap = Color.FromArgb(52, 54, 60), CapHover = Color.FromArgb(68, 71, 79),
        Remapped = Color.FromArgb(31, 111, 178), RemappedHover = Color.FromArgb(44, 130, 200), Locked = Color.FromArgb(36, 37, 41),
        Text1 = Color.FromArgb(236, 237, 240), Text2 = Color.FromArgb(150, 154, 163), SelectColor = Color.FromArgb(255, 204, 0);
    private const float W = 10.4f, H = 6.6f;

    private MouseState? _state;
    private byte? _selected, _hover;
    private readonly ToolTip _tip = new();

    public event Action<byte>? ButtonSelected;

    public MouseView()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    public MouseState? State { get => _state; set { _state = value; Invalidate(); } }

    /// <summary>Each button's place in layout units, and its short label.</summary>
    private static readonly (byte Id, RectangleF R, string Label)[] Buttons = BuildLayout();

    private static (byte, RectangleF, string)[] BuildLayout()
    {
        var l = new List<(byte, RectangleF, string)>
        {
            (0, new RectangleF(0.3f, 0.7f, 1.45f, 2.6f), "Left click"),
            (2, new RectangleF(1.8f, 0.7f, 1.4f, 1.0f), "Wheel"),
            (1, new RectangleF(3.25f, 0.7f, 1.45f, 2.6f), "Right click"),
            (3, new RectangleF(1.8f, 1.75f, 1.4f, 1.55f), "Behind wheel"),
            (4, new RectangleF(0.3f, 4.2f, 4.4f, 1.1f), "Underneath"),
        };
        for (int i = 0; i < 12; i++)
            l.Add(((byte)(5 + i), new RectangleF(5.4f + (i % 3) * 1.6f, 0.7f + (i / 3) * 1.4f, 1.5f, 1.3f), (i + 1).ToString()));
        return [.. l];
    }

    private (float s, float ox, float oy) Geometry()
    {
        float s = Math.Min(Width / W, Height / H);
        return (s, (Width - W * s) / 2, (Height - H * s) / 2);
    }

    private RectangleF Rect(RectangleF r)
    {
        var (s, ox, oy) = Geometry();
        return new RectangleF(ox + r.X * s, oy + r.Y * s, r.Width * s, r.Height * s);
    }

    private byte? HitTest(Point p)
    {
        foreach (var (id, r, _) in Buttons) if (Rect(r).Contains(p)) return id;
        return null;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var h = HitTest(e.Location);
        if (h != _hover)
        {
            _hover = h;
            Cursor = h != null ? Cursors.Hand : Cursors.Default;
            _tip.SetToolTip(this, h is { } id && _state != null ? $"{MouseStore.Name(id)}: {MouseForm.Describe(_state.Buttons[id].Action)}" : "");
            Invalidate();
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e) { _hover = null; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (HitTest(e.Location) is { } id) { _selected = id; Invalidate(); ButtonSelected?.Invoke(id); }
        base.OnMouseDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.Clear(Board);
        var (s, ox, oy) = Geometry();
        using var headFont = new Font("Segoe UI Semibold", Math.Max(8f, s * 0.2f), GraphicsUnit.Pixel);
        using var capFont = new Font("Segoe UI", Math.Max(7f, s * 0.15f), GraphicsUnit.Pixel);
        using var actFont = new Font("Segoe UI Semibold", Math.Max(7f, s * 0.16f), GraphicsUnit.Pixel);

        Draw(g, "Top", headFont, Rect(new RectangleF(0.3f, 0.2f, 4f, 0.4f)), Text2, StringAlignment.Near, StringAlignment.Center);
        Draw(g, "Underneath", headFont, Rect(new RectangleF(0.3f, 3.7f, 4f, 0.4f)), Text2, StringAlignment.Near, StringAlignment.Center);
        Draw(g, "Side keys", headFont, Rect(new RectangleF(5.4f, 0.2f, 4.6f, 0.4f)), Text2, StringAlignment.Near, StringAlignment.Center);

        foreach (var (id, lr, label) in Buttons)
        {
            var r = RectangleF.Inflate(Rect(lr), -Math.Max(2f, s * 0.04f), -Math.Max(2f, s * 0.04f));
            var c = _state?.Buttons.GetValueOrDefault(id);
            var act = c?.Action ?? KeyAction.Default;
            bool hover = _hover == id;
            bool locked = _state != null && !MouseStore.CanChange(_state, id);
            Color fill = locked ? Locked : act.Kind == ActionKind.Default ? (hover ? CapHover : Cap) : hover ? RemappedHover : Remapped;
            using var path = Round(r, Math.Max(3f, s * 0.12f));
            using (var b = new SolidBrush(fill)) g.FillPath(b, path);
            if (_selected == id) using (var p = new Pen(SelectColor, Math.Max(2f, s * 0.05f))) g.DrawPath(p, path);
            var inner = RectangleF.Inflate(r, -s * 0.08f, -s * 0.06f);
            Draw(g, label, capFont, inner, act.Kind == ActionKind.Default || locked ? Text2 : Color.FromArgb(190, 220, 245), StringAlignment.Near, StringAlignment.Near);
            string text = act.Kind == ActionKind.Default
                ? (!locked ? "" : id == MouseStore.LockedButton ? "locked" : "no slot")
                : MouseForm.Describe(act);
            if (text.Length > 0)
            {
                var tr = new RectangleF(inner.X, inner.Y + capFont.Height, inner.Width, inner.Height - capFont.Height);
                Draw(g, text, actFont, tr, act.Kind == ActionKind.Default ? Text2 : Text1, StringAlignment.Center, StringAlignment.Center);
            }
        }
    }

    private static void Draw(Graphics g, string text, Font f, RectangleF r, Color c, StringAlignment h, StringAlignment v)
    {
        using var b = new SolidBrush(c);
        using var sf = new StringFormat { Alignment = h, LineAlignment = v, Trimming = StringTrimming.EllipsisCharacter };
        g.DrawString(text, f, b, r, sf);
    }

    private static GraphicsPath Round(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
