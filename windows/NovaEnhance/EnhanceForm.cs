using System.Diagnostics;

namespace NovaEnhance;

/// <summary>Ctrl+Shift+E: the selected text, enhanced, and put back into the same program.</summary>
class EnhanceForm : NovaForm
{
    public override bool AllowedWhileLocked => true;   // 🔐 works while locked, on its own text only
    TextBox eInstr;
    IntPtr target;
    string targetName = "";
    readonly Stack stack;
    readonly ComboBox aiBox;
    readonly Label from, status;
    readonly TextBox orig, result;
    readonly FlowLayoutPanel modeRow;
    readonly Button replaceBtn;
    readonly Dictionary<string, Button> modeBtns = new();
    CancellationTokenSource cts;
    bool filling;   // true while FillAi() sets the AI box, so switching it programmatically doesn't trigger a re-run

    public EnhanceForm()
    {
        Text = "Nova Enhance";
        Width = 620; Height = 700;
        MinimumSize = new Size(500, 520);
        TopMost = true;
        KeyPreview = true;
        StartPosition = FormStartPosition.Manual;

        stack = new Stack();
        Controls.Add(stack);

        var head = stack.Add(Th.Row(false));
        head.Controls.Add(Th.L("✦ Nova Enhance", 14, Th.Text, true));
        aiBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130, BackColor = Th.Card2, ForeColor = Th.Text, FlatStyle = FlatStyle.Flat, Font = Th.F(9.5f), Margin = new Padding(12, 4, 6, 0) };
        // Switch the AI account/provider → re-enhance instantly (the very-fast way to get past a busy AI).
        aiBox.SelectedIndexChanged += (_, _) =>
        {
            if (aiBox.SelectedItem is not AiItem a) return;
            Store.Target = a.P.Id;
            if (!filling && orig.Text.Trim().Length > 0) Run(Store.Mode);
        };
        head.Controls.Add(aiBox);
        // ⚡ Flip the model fast (e.g. a different Gemini model when one is overloaded) → re-enhances right away.
        var modelBtn = Th.B("⚡ model ▾", null);
        modelBtn.Click += (_, _) => ModelMenu().Show(modelBtn, new Point(0, modelBtn.Height));
        head.Controls.Add(modelBtn);
        head.Controls.Add(Th.B("⚙", () => Screens.Settings()));
        InitSide("enhance");
        head.Controls.Add(SideButton());

        from = stack.Add(Th.Wrap("", 9.5f));

        stack.Add(Th.Section("Original"));
        orig = stack.Add(Th.Box(true, 5), true);

        modeRow = stack.Add(Th.Row());
        foreach (var id in new[] { "grammar", "shorten", "professional", "informal", "expand" })
        {
            var mid = id;
            var b = Th.Chip(Modes.ById(id).Label, false, () => Run(mid));
            modeBtns[id] = b;
            modeRow.Controls.Add(b);
        }
        var tr = Th.Chip("", false, () => Run("translate"));
        modeBtns["translate"] = tr;
        modeRow.Controls.Add(tr);
        var langBtn = Th.Chip("▾", false, null);
        langBtn.Click += (_, _) => LangMenu().Show(langBtn, new Point(0, langBtn.Height));
        modeRow.Controls.Add(langBtn);

        // ✎ More instructions for my AI (kept until you change them)
        eInstr = stack.Add(Th.Prose(Th.Box(true, 2)), true);
        eInstr.PlaceholderText = "✎ More instructions (optional) — e.g. British English · keep it under 80 words · formal, to a client · keep the bullet points";
        eInstr.Text = Store.Str("win_enh_instr");
        eInstr.Visible = eInstr.Text.Length > 0;
        eInstr.Leave += (_, _) => Store.Set("win_enh_instr", eInstr.Text);

        var go = stack.Add(Th.Row(false));
        go.Controls.Add(Th.B("✦ Enhance again", () => Run(Store.Mode), true));
        go.Controls.Add(Th.B("✎", () => { eInstr.Visible = !eInstr.Visible; if (eInstr.Visible) eInstr.Focus(); stack.FitAll(); }));
        status = Th.L("", 9.5f, Th.Muted);
        Thinking.Watch(status);   // ● ● ● dots + timer while it works
        status.Margin = new Padding(4, 8, 0, 0);
        go.Controls.Add(status);

        stack.Add(Th.Section("Enhanced"));
        result = stack.Add(Th.Box(true, 8), true);
        result.BackColor = Color.FromArgb(0x1A, 0x1D, 0x2B);

        var act = stack.Add(Th.Row());
        replaceBtn = Th.B("⇄ Replace", Replace, true);
        act.Controls.Add(replaceBtn);
        act.Controls.Add(Th.B("⧉ Copy", () => { if (result.Text.Length > 0) { Clipboard.SetText(result.Text); Status("⧉ Copied", Th.Good); } }));
        var origBtn = Th.B("📄 Originals ▾", null);
        origBtn.ForeColor = Th.Yellow;
        origBtn.Click += (_, _) => OriginalsMenu().Show(origBtn, new Point(0, origBtn.Height));
        act.Controls.Add(origBtn);
        act.Controls.Add(Th.B("✕", Hide));

        stack.Add(Th.Wrap("Ctrl+Enter = Replace · Esc = close · the text before each enhancement is saved in Documents\\Nova Enhance\\Originals", 8.5f));
        stack.Add(Th.Signature());

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) { Hide(); e.Handled = true; }
            if (e.KeyCode == Keys.Enter && e.Control) { Replace(); e.Handled = true; e.SuppressKeyPress = true; }
        };
        FormClosing += (_, e) => { if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); } };
    }

    class AiItem { public Provider P; public override string ToString() => P.Label + " ▾"; }

    void FillAi()
    {
        filling = true;
        aiBox.Items.Clear();
        foreach (var p in Ai.WithKeys) aiBox.Items.Add(new AiItem { P = p });
        var act = Ai.ForFeature("enhance");   // ⚙ AI for each feature
        for (int i = 0; i < aiBox.Items.Count; i++) if (((AiItem)aiBox.Items[i]).P.Id == act?.Id) aiBox.SelectedIndex = i;
        aiBox.Visible = aiBox.Items.Count > 0;
        filling = false;
    }

    // ⚡ Quick model switch for the current AI — flip to another model and re-enhance at once.
    ContextMenuStrip ModelMenu()
    {
        var m = new ContextMenuStrip { Font = Th.F(10) };
        var p = (aiBox.SelectedItem as AiItem)?.P ?? Ai.Active();
        if (p == null) { m.Items.Add(new ToolStripMenuItem("Add an AI key first (⚙ → AI & API keys)") { Enabled = false }); return m; }
        var cur = Store.Model(p.Id);
        m.Items.Add(new ToolStripMenuItem($"Model for {p.Label}") { Enabled = false });
        bool canAuto = p.Api == "openai" || p.Id == "gemini";
        if (canAuto)
        {
            var autoLabel = (p.Id is "groq" or "openrouter" or "gemini") ? "⚡ Auto — pick a free, fast, working model for me" : "⚡ Auto — pick a working model for me";
            var ai = new ToolStripMenuItem(autoLabel) { Checked = string.Equals(cur, "auto", StringComparison.OrdinalIgnoreCase) };
            ai.Click += (_, _) => { Store.SetModel(p.Id, "auto"); if (orig.Text.Trim().Length > 0) Run(Store.Mode); };
            m.Items.Add(ai);
            m.Items.Add(new ToolStripSeparator());
        }
        var choices = Ai.ModelChoices(p.Id).ToList();
        // Don't also list the literal "auto" as a model (it shows as the ⚡ item above).
        if (!string.Equals(cur, "auto", StringComparison.OrdinalIgnoreCase) && !choices.Any(x => x.Equals(cur, StringComparison.OrdinalIgnoreCase))) choices.Insert(0, cur);
        foreach (var mdl in choices)
        {
            var it = new ToolStripMenuItem(mdl) { Checked = mdl.Equals(cur, StringComparison.OrdinalIgnoreCase) };
            var v = mdl;
            it.Click += (_, _) => { Store.SetModel(p.Id, v); if (orig.Text.Trim().Length > 0) Run(Store.Mode); };
            m.Items.Add(it);
        }
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("✎ Type a model…", null, (_, _) =>
        {
            var v = Prompt.Ask(this, "Model", $"Model name for {p.Label}:", cur);
            if (!string.IsNullOrWhiteSpace(v)) { Store.SetModel(p.Id, v.Trim()); if (orig.Text.Trim().Length > 0) Run(Store.Mode); }
        });
        return m;
    }

    void DrawModes()
    {
        modeBtns["translate"].Text = "🌐 → " + Modes.LangLabel();
        foreach (var (id, b) in modeBtns) Th.SetChip(b, id == Store.Mode);
    }

    bool outlookBody, wholeText;

    public void Start(IntPtr h, string text, string mode = null, bool outlookBody = false, bool wholeText = false)
    {
        target = h;
        this.outlookBody = outlookBody; this.wholeText = wholeText;
        targetName = h == IntPtr.Zero ? "" : Selection.AppName(h);
        FillAi();
        DrawModes();
        text ??= "";
        from.Text = text.Trim().Length > 0
            ? (outlookBody ? $"✉ Your email in {targetName} · {Words(text)} words · the closing, your signature and earlier emails stay untouched"
               : wholeText ? $"All the text in {targetName} · {Words(text)} words (nothing was selected)"
               : $"Selected in {targetName} · {Words(text)} words")
            : (targetName.Length > 0 ? $"Nothing was selected in {targetName} — type or paste text here" : "Type or paste text here");
        replaceBtn.Text = targetName.Length > 0 ? "⇄ Replace in " + Short(targetName) : "⇄ Copy result";
        orig.Text = Crlf(text);
        result.Text = "";
        Status("", Th.Muted);
        if (!SideOn) PlaceNearCursor();
        Screens.Show(this);
        if (Ai.Active() == null) { Status("⚠ Add an AI key first: ⚙ → AI & API keys", Th.Warn); return; }
        if (text.Trim().Length > 0) Run(mode != null && Modes.All.Any(m => m.Id == mode) ? mode : "grammar"); else orig.Focus();
    }

    void PlaceNearCursor()
    {
        var p = Cursor.Position;
        var wa = Screen.FromPoint(p).WorkingArea;
        int x = Math.Min(Math.Max(wa.Left, p.X - Width / 2), wa.Right - Width);
        int y = Math.Min(Math.Max(wa.Top, p.Y + 20), wa.Bottom - Height);
        Location = new Point(x, y);
    }

    static int Words(string s) => s.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Length;
    static string Short(string s) => s.Length > 22 ? s[..22] + "…" : s;
    static string Crlf(string s) => (s ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n");

    void Status(string s, Color c) { status.Text = s; status.ForeColor = c; }

    async void Run(string mode)
    {
        AdminLock.Sandbox();   // 🔐 locked: no Brain, history or saved originals
        var text = orig.Text;
        if (text.Trim().Length == 0) { Status("Type or paste text first", Th.Warn); orig.Focus(); return; }
        var p = (aiBox.SelectedItem as AiItem)?.P ?? Ai.Active();
        if (p == null) { Status("⚠ Add an AI key first: ⚙ → AI & API keys", Th.Warn); return; }
        Store.Mode = mode;
        DrawModes();
        cts?.Cancel();
        var my = cts = new CancellationTokenSource();
        Status($"✦ {Modes.Label(mode)} with {p.Label}…", Th.AccentText);
        var sw = Stopwatch.StartNew();
        try
        {
            Store.Set("win_enh_instr", eInstr.Text);
            using var aiFor = Ai.For("enhance", Ai.Picked(p, "enhance"));   // ⚙ AI for each feature (your pick in this window wins)
            var outText = await Ai.Enhance(p, mode, text, my.Token, eInstr.Visible ? eInstr.Text.Trim() : "");
            if (my.IsCancellationRequested) return;
            result.Text = Crlf(outText);
            if (!AdminLock.InSandbox)
            {
                History.SaveOriginal(mode, text, outText);
                History.Add("enhance", p.Id, Store.Model(p.Id), mode, text, outText);
            }
            // ⚠ Local AI not available → the default AI answered: said here.
            if (Ai.LastNote.Length > 0) Status($"{Ai.LastNote} · {sw.Elapsed.TotalSeconds:0.0} s", Th.Warn);
            else Status($"✓ {Modes.Label(mode)} · by {Ai.LastBy} · {sw.Elapsed.TotalSeconds:0.0} s" + (AdminLock.InSandbox ? "" : " · original saved"), Th.Good);
            result.Focus();
            result.SelectionStart = 0;
        }
        catch (Exception e)
        {
            if (my.IsCancellationRequested) return;
            bool busy = System.Text.RegularExpressions.Regex.IsMatch(e.Message, "busy|quota|overload|429|503|rate", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            Status("⚠ " + e.Message + (busy ? "  —  tap ⚡ model ▾ or the AI box above to switch instantly" : ""), Th.Bad);
            Log.Error("enhance", e);
        }
    }

    async void Replace()
    {
        var t = result.Text;
        if (t.Trim().Length == 0) { Status("Nothing to put back yet", Th.Warn); return; }
        if (target == IntPtr.Zero) { Clipboard.SetText(t); Status("⧉ Copied — paste it where you need it", Th.Good); return; }
        Hide();
        if (outlookBody)
        {
            // ✉ Only your text in the email — closing, signature and earlier emails untouched.
            if (OutlookBody.Replace(t)) { Program.Balloon("✓ Replaced in your email", "Only your text changed — the signature is untouched. Ctrl+Z in Outlook to undo."); return; }
            Status(OutlookBody.LastReason.Length > 0 ? "⚠ Not replaced — " + OutlookBody.LastReason + " (or ⧉ Copy)" : "⚠ Not replaced — Outlook refused, or Nova could not tell where your signature starts. Select your text and try again (or ⧉ Copy)", Th.Warn); Show(); return;
        }
        await Selection.Paste(target, t);
        Program.Balloon("✓ Replaced in " + targetName, (wholeText ? "All the text was replaced (as plain text). " : "") + "Press Ctrl+Z there to undo. The original is saved in 📄 Originals.");
    }

    ContextMenuStrip LangMenu()
    {
        var m = new ContextMenuStrip { Font = Th.F(10) };
        void Add(ToolStripItemCollection items, string v, string label)
        {
            var it = new ToolStripMenuItem(label) { Checked = v.Equals(Store.TrLang, StringComparison.OrdinalIgnoreCase) };
            it.Click += (_, _) => { Store.TrLang = v; DrawModes(); Run("translate"); };
            items.Add(it);
        }
        foreach (var (v, l) in Modes.MainLangs) Add(m.Items, v, l);
        var others = new ToolStripMenuItem("Others");
        foreach (var (v, l) in Modes.OtherLangs) Add(others.DropDownItems, v, l);
        m.Items.Add(others);
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("✎ Type any language…", null, (_, _) =>
        {
            var v = Prompt.Ask(this, "Translate to", "Any language, e.g. Japanese, Dutch, Greek:");
            if (!string.IsNullOrWhiteSpace(v)) { Store.TrLang = v.Trim(); DrawModes(); Run("translate"); }
        });
        return m;
    }

    ContextMenuStrip OriginalsMenu()
    {
        var m = new ContextMenuStrip { Font = Th.F(10) };
        var list = History.LastOriginals(20);
        if (AdminLock.Locked) list.Clear();   // 🔐 your earlier texts stay hidden while locked
        if (list.Count == 0) m.Items.Add(new ToolStripMenuItem("No original saved yet") { Enabled = false });
        foreach (var o in list)
        {
            var when = DateTimeOffset.FromUnixTimeMilliseconds(o.Ts).LocalDateTime;
            var first = (o.Text ?? "").Replace("\r", " ").Replace("\n", " ");
            if (first.Length > 60) first = first[..60] + "…";
            var item = new ToolStripMenuItem($"{when:dd MMM HH:mm} · {Modes.Label(o.Mode)} · {first}");
            var copy = o;
            item.DropDownItems.Add("↩ Put this original in the box", null, (_, _) => { orig.Text = Crlf(copy.Text); result.Text = Crlf(copy.Text); Status("↩ Original loaded — ⇄ Replace puts it back", Th.Yellow); });
            item.DropDownItems.Add("⧉ Copy the original", null, (_, _) => { Clipboard.SetText(copy.Text ?? ""); Status("⧉ Original copied", Th.Good); });
            m.Items.Add(item);
        }
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("📁 Open the Originals folder", null, (_, _) => Shell.Open(Paths.Originals));
        return m;
    }
}
