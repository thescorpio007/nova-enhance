namespace NovaEnhance;

/// <summary>
/// 🗂 Local &amp; Online — one simple page where each project shows its 💻 local folder(s) and its 🏢 online (master server)
/// folder(s), two groups per project. Add / change location / edit / remove either one with a tick box and a bulk bar;
/// local and online are kept and read as separate sources. Remove only unlinks from Nova (it never deletes files) and online
/// stays read-only. Designed by A.HAMROUNI
/// </summary>
partial class SettingsForm
{
    const string LoSection = "🗂 Local & Online";
    readonly HashSet<string> loSel = new(StringComparer.OrdinalIgnoreCase);
    readonly List<Action> liveActions = new();   // the live timer calls these ~every 2 s to move the bars / lights in place

    static bool IsOnline(ProjectSource s) => s != null && Projects.ReadAll.IsNetwork(s.Path);

    void LocalOnlinePage()
    {
        Note("One page for each project's folders — 💻 Local (this PC) and 🏢 Online (the master server). Add, change location, edit or remove either one; local and online are kept and read separately. Tick the boxes to act on several at once. Remove only unlinks the folder from Nova — it never deletes files, and online stays read-only.");

        var tb = page.Add(Th.Row());
        tb.Controls.Add(Th.B("＋ New project…", NewProjectFolder, true));
        tb.Controls.Add(Th.B("📁 Add local folder…", () => AddSource(false, null)));
        tb.Controls.Add(Th.B("🏢 Add online folder…", () => AddSource(true, null)));
        tb.Controls.Add(Th.B("📖 Read inside now", () => { Projects.Indexer.Refresh(); Draw(LoSection); }));
        tb.Controls.Add(Th.B("↻ Re-check", () => { Projects.Indexer.Refresh(); Draw(LoSection); }));

        if (loSel.Count > 0)
        {
            var bb = page.Add(Th.Row());
            bb.Controls.Add(Th.L($"✓ {loSel.Count} selected", 10, Th.AccentText, true));
            bb.Controls.Add(Th.B("🗑 Remove", RemoveSelected));
            bb.Controls.Add(Th.B("📁 Change location", ChangeLocationSelected));
            bb.Controls.Add(Th.B("✎ Edit kind", EditKindSelected));
            bb.Controls.Add(Th.B("⚡ Index on / off", IndexToggleSelected));
            bb.Controls.Add(Th.B("✗ Clear", () => { loSel.Clear(); Draw(LoSection); }));
        }

        // Projects that HAVE folders added float to the top; empty ones sink to the bottom (stable within each group).
        foreach (var proj in Projects.All().Where(p => p.Code.Length > 0)
                     .OrderByDescending(p => (p.Sources?.Count ?? 0) > 0))
        {
            page.Add(Th.Section($"■ {proj.Code} · {proj.Name}"));
            var srcs = proj.Sources ?? new();
            var locals = srcs.Where(s => !IsOnline(s)).ToList();
            var onlines = srcs.Where(IsOnline).ToList();

            if (locals.Count == 0) EmptyRow(proj.Code, false);
            else foreach (var s in locals) SourceRow(proj.Code, s, false);

            if (onlines.Count == 0) EmptyRow(proj.Code, true);
            else foreach (var s in onlines) SourceRow(proj.Code, s, true);
        }
    }

    static readonly Color NamesBlue = Color.FromArgb(0x4A, 0xA3, 0xFF);
    static readonly Color ReadGreen = Color.FromArgb(0x39, 0xD3, 0x6A);

    static bool SafeExists(string p) { try { return Directory.Exists(p); } catch { return false; } }

    static readonly Color ErrPink = Color.FromArgb(0xFF, 0x8E, 0x8E);

    void SourceRow(string code, ProjectSource s, bool online)
    {
        var r = page.Add(Th.Row(false));
        var cb = Th.Check("", loSel.Contains(s.Path), on => { if (on) loSel.Add(s.Path); else loSel.Remove(s.Path); Draw(LoSection); });
        cb.Margin = new Padding(0, 4, 2, 0);
        r.Controls.Add(cb);

        var lamp = new PictureBox { Width = 16, Height = 16, SizeMode = PictureBoxSizeMode.CenterImage, BackColor = Color.Transparent, Margin = new Padding(0, 3, 2, 0) };
        r.Controls.Add(lamp);
        r.Controls.Add(Th.L(online ? "🏢 Online" : "💻 Local", 10, online ? Th.AccentText : Th.Text, true));
        r.Controls.Add(Th.L(s.Path, 9.5f, Th.Text));
        r.Controls.Add(Th.L("· " + s.Kind + " ·", 9.5f, Th.Muted));
        var (nHost, nFill, nFig) = MakeBar("📇");   // blue = Names (listing)
        var (rHost, rFill, rFig) = MakeBar("📖");   // green = Read inside
        r.Controls.Add(nHost); r.Controls.Add(rHost);
        r.Controls.Add(Th.B("✎", () => EditSource(code, s)));
        r.Controls.Add(Th.B("🗑", () => RemoveOne(s.Path)));

        // one updater, run now and again on the live timer — moves the bars and the light in place, no full redraw
        void Update()
        {
            if (lamp.IsDisposed) return;
            Projects.Status.TryGetValue(s.Path, out var st);
            bool listed = st != null && st.Phase == "listed";
            bool listing = st != null && st.Phase == "listing";
            int namesPct = listed ? 100 : listing ? (st.Expected > 0 ? Math.Clamp(st.Files * 100 / st.Expected, 1, 99) : 50) : 0;
            int readPct = (st != null && st.Files > 0) ? Math.Clamp(st.Read * 100 / st.Files, 0, 100) : 0;
            bool reading = listed && readPct > 0 && readPct < 100;
            bool reachable = listed || listing || (!online && SafeExists(s.Path));
            var kind = !reachable ? Lights.Kind.Red : (listing || reading) ? Lights.Kind.Yellow : Lights.Kind.Green;
            var img = Lights.Image(kind, 13);
            if (!ReferenceEquals(lamp.Image, img)) lamp.Image = img;
            SetBar(nFill, nFig, namesPct, reachable, NamesBlue);
            SetBar(rFill, rFig, s.Depth == "text" ? readPct : -1, reachable, ReadGreen);
        }
        Update();
        liveActions.Add(Update);
    }

    /// <summary>A small progress pill — icon + a coloured track (empty) + a figure label — returned so the live timer can move it.</summary>
    static (Control Host, Panel Fill, Label Fig) MakeBar(string icon)
    {
        var host = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = Color.Transparent, Margin = new Padding(8, 0, 0, 0) };
        host.Controls.Add(Th.L(icon, 9.5f));
        var track = new Panel { Width = 72, Height = 7, BackColor = Color.FromArgb(0x26, 0x2D, 0x39), Margin = new Padding(3, 6, 3, 0) };
        var fill = new Panel { Width = 0, Height = 7, Dock = DockStyle.Left };
        track.Controls.Add(fill);
        host.Controls.Add(track);
        var fig = Th.L("", 9f, Th.Muted);
        host.Controls.Add(fig);
        return (host, fill, fig);
    }

    /// <summary>Set a bar's fill width + figure. pct &lt; 0 = "names only" (reading off). Safe to call every tick.</summary>
    static void SetBar(Panel fill, Label fig, int pct, bool reachable, Color col)
    {
        if (fill.IsDisposed) return;
        int w = !reachable || pct < 0 ? 0 : Math.Clamp(72 * pct / 100, 0, 72);
        if (fill.Width != w) fill.Width = w;
        if (fill.BackColor != col) fill.BackColor = col;
        var text = !reachable ? "⚠" : pct < 0 ? "names" : pct >= 100 ? "✓" : pct <= 0 ? "⏳" : pct + "%";
        if (fig.Text != text) fig.Text = text;
        var fc = !reachable ? ErrPink : Th.Muted;
        if (fig.ForeColor != fc) fig.ForeColor = fc;
    }

    void EmptyRow(string code, bool online)
    {
        var r = page.Add(Th.Row(false));
        r.Controls.Add(Th.L("   "));
        r.Controls.Add(Th.L(online ? "🏢 Online" : "💻 Local", 10, Th.Muted, true));
        r.Controls.Add(Th.L("— not linked —", 9.5f, Th.Muted));
        r.Controls.Add(Th.B(online ? "＋ Add online folder" : "＋ Add local folder", () => AddSource(online, code)));
    }

    // ---------------------------------------------------------------- single-row actions
    void RemoveOne(string path)
    {
        if (MessageBox.Show(this, "Remove this folder from Nova?\n\n" + path + "\n\nThis only unlinks it — your files are NOT deleted.", "Nova Enhance", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        ProjectSources.Remove(path, true); loSel.Remove(path); Projects.Indexer.Refresh(); Draw(LoSection);
    }

    void EditSource(string code, ProjectSource s)
    {
        if (SourceDialog("Edit this folder", code, s, out var proj, out var edited))
        {
            // path unchanged here (Save replaces the record with the same path); re-point is "Change location".
            edited.Path = s.Path; edited.Added = s.Added;
            ProjectSources.Save(proj, edited); Draw(LoSection);
        }
    }

    // ---------------------------------------------------------------- bulk actions
    IEnumerable<(string Code, ProjectSource S)> Selected() =>
        ProjectSources.All().Where(x => loSel.Contains(x.S.Path)).Select(x => (x.P.Code, x.S));

    void RemoveSelected()
    {
        var list = Selected().ToList();
        if (list.Count == 0) return;
        if (MessageBox.Show(this, $"Remove {list.Count} folder(s) from Nova?\n\nThis only unlinks them — your files are NOT deleted.", "Nova Enhance", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        foreach (var (_, s) in list) ProjectSources.Remove(s.Path, true);
        loSel.Clear(); Projects.Indexer.Refresh(); Draw(LoSection);
    }

    void ChangeLocationSelected()
    {
        var list = Selected().ToList();
        if (list.Count != 1) { MessageBox.Show(this, "Pick exactly one folder to change its location.", "Nova Enhance"); return; }
        var (code, s) = list[0];
        using var d = new FolderBrowserDialog { Description = "New location for " + s.Name };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        if (Projects.Private.IsMatch(d.SelectedPath)) { MessageBox.Show(this, "🔒 That folder looks private — Nova never reads it.", "Nova Enhance"); return; }
        ProjectSources.Remove(s.Path, true);                 // drop the old link
        s.Path = d.SelectedPath; s.Synced = default;         // re-point; re-scan just this source
        ProjectSources.Save(code, s);
        loSel.Clear(); Projects.Indexer.Refresh(); Draw(LoSection);
    }

    void EditKindSelected()
    {
        var list = Selected().ToList();
        if (list.Count == 0) return;
        if (PickKind("Set the kind for the selected folder(s)", out var kind))
        {
            foreach (var (code, s) in list) { s.Kind = kind; ProjectSources.Save(code, s); }
            Draw(LoSection);
        }
    }

    void IndexToggleSelected()
    {
        var list = Selected().ToList();
        if (list.Count == 0) return;
        // "Index on" = read the text inside (depth = text); "off" = file names only.
        bool anyNames = list.Any(x => x.S.Depth != "text");
        foreach (var (code, s) in list) { s.Depth = anyNames ? "text" : "names"; ProjectSources.Save(code, s); }
        Projects.Indexer.Refresh(); Draw(LoSection);
    }

    // ---------------------------------------------------------------- add + small dialogs
    void NewProjectFolder()
    {
        using var d = new FolderBrowserDialog { Description = "The project's folder" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        if (Projects.Private.IsMatch(d.SelectedPath)) { MessageBox.Show(this, "🔒 That folder looks private — Nova never reads it.", "Nova Enhance"); return; }
        var name = new System.IO.DirectoryInfo(d.SelectedPath).Name;
        if (!AskText("New project", "A short code for this project (e.g. SLV):", name.Length > 6 ? name[..6] : name, out var code) || string.IsNullOrWhiteSpace(code)) return;
        var all = Projects.All();
        if (!all.Any(p => p.Code.Equals(code, StringComparison.OrdinalIgnoreCase)))
        { all.Add(new Project { Code = code.Trim(), Name = name, Folders = new() { d.SelectedPath }, Sources = new() }); Projects.SaveAll(all); }
        ProjectSources.Save(code.Trim(), new ProjectSource { Path = d.SelectedPath, Name = name, Kind = ProjectSources.GuessKind(name), Depth = "names" });
        Draw(LoSection);
    }

    void AddSource(bool online, string presetCode)
    {
        using var d = new FolderBrowserDialog { Description = (online ? "Online (server) folder — e.g. \\\\mza-srv\\Master\\Projects\\…" : "Local folder on this PC") };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        if (Projects.Private.IsMatch(d.SelectedPath)) { MessageBox.Show(this, "🔒 That folder looks private — Nova never reads it.", "Nova Enhance"); return; }
        var name = new System.IO.DirectoryInfo(d.SelectedPath.TrimEnd('\\')).Name;
        var s = new ProjectSource
        {
            Path = d.SelectedPath,
            Name = name,
            Kind = online ? ProjectSources.Everything : ProjectSources.GuessKind(name),   // the master server defaults to Everything (auto-sort)
            Depth = "names"
        };
        if (SourceDialog(online ? "Add this online folder" : "Add this local folder", presetCode, s, out var proj, out var edited))
        { edited.Path = s.Path; ProjectSources.Save(proj, edited); Projects.Indexer.Refresh(); Draw(LoSection); }
    }

    /// <summary>A compact modal: project, name, kind, and "read the text inside". Returns false on Cancel.</summary>
    bool SourceDialog(string title, string presetCode, ProjectSource src, out string project, out ProjectSource result)
    {
        project = presetCode ?? ""; result = src;
        using var f = new Form { Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(440, 230), BackColor = Th.Bg, ForeColor = Th.Text, MaximizeBox = false, MinimizeBox = false };
        var codes = Projects.All().Select(p => p.Code).Where(c => c.Length > 0).ToArray();
        var pBox = new ComboBox { Left = 150, Top = 18, Width = 260, DropDownStyle = ComboBoxStyle.DropDownList };
        pBox.Items.AddRange(codes);
        pBox.SelectedItem = codes.Contains(presetCode) ? presetCode : (codes.FirstOrDefault() ?? "");
        var nBox = new TextBox { Left = 150, Top = 58, Width = 260, Text = src.Name };
        var kBox = new ComboBox { Left = 150, Top = 98, Width = 260, DropDownStyle = ComboBoxStyle.DropDownList };
        kBox.Items.AddRange(ProjectSources.Kinds);
        kBox.SelectedItem = ProjectSources.Kinds.Contains(src.Kind) ? src.Kind : "Other";
        var txtChk = new CheckBox { Left = 150, Top = 138, Width = 270, Text = "Read the text inside (not just file names)", Checked = src.Depth == "text", ForeColor = Th.Text };
        void Lbl(string t, int top) => f.Controls.Add(new Label { Left = 16, Top = top + 2, Width = 130, Text = t, ForeColor = Th.Muted });
        Lbl("Project", 18); Lbl("Name (how Nova calls it)", 58); Lbl("Kind", 98);
        var ok = new Button { Text = "Save", Left = 230, Top = 180, Width = 90, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", Left = 325, Top = 180, Width = 90, DialogResult = DialogResult.Cancel };
        f.Controls.AddRange(new Control[] { pBox, nBox, kBox, txtChk, ok, cancel });
        f.AcceptButton = ok; f.CancelButton = cancel;
        if (f.ShowDialog(this) != DialogResult.OK) return false;
        project = pBox.SelectedItem?.ToString() ?? presetCode ?? "";
        if (string.IsNullOrWhiteSpace(project)) { MessageBox.Show(this, "Pick a project (or make one first).", "Nova Enhance"); return false; }
        result = new ProjectSource { Path = src.Path, Name = nBox.Text.Trim().Length > 0 ? nBox.Text.Trim() : src.Name, Kind = kBox.SelectedItem?.ToString() ?? src.Kind, Depth = txtChk.Checked ? "text" : "names", Offline = src.Offline, Added = src.Added };
        return true;
    }

    bool AskText(string title, string prompt, string def, out string text)
    {
        text = "";
        using var f = new Form { Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(380, 130), BackColor = Th.Bg, ForeColor = Th.Text, MaximizeBox = false, MinimizeBox = false };
        f.Controls.Add(new Label { Left = 16, Top = 16, Width = 348, Text = prompt, ForeColor = Th.Muted });
        var box = new TextBox { Left = 16, Top = 44, Width = 348, Text = def };
        var ok = new Button { Text = "OK", Left = 174, Top = 82, Width = 90, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", Left = 270, Top = 82, Width = 90, DialogResult = DialogResult.Cancel };
        f.Controls.AddRange(new Control[] { box, ok, cancel }); f.AcceptButton = ok; f.CancelButton = cancel;
        if (f.ShowDialog(this) != DialogResult.OK) return false;
        text = box.Text.Trim(); return true;
    }

    bool PickKind(string title, out string kind)
    {
        kind = "Other";
        using var f = new Form { Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(360, 120), BackColor = Th.Bg, ForeColor = Th.Text, MaximizeBox = false, MinimizeBox = false };
        var kBox = new ComboBox { Left = 16, Top = 20, Width = 320, DropDownStyle = ComboBoxStyle.DropDownList };
        kBox.Items.AddRange(ProjectSources.Kinds); kBox.SelectedIndex = 0;
        var ok = new Button { Text = "Apply", Left = 150, Top = 70, Width = 90, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", Left = 246, Top = 70, Width = 90, DialogResult = DialogResult.Cancel };
        f.Controls.AddRange(new Control[] { kBox, ok, cancel }); f.AcceptButton = ok; f.CancelButton = cancel;
        if (f.ShowDialog(this) != DialogResult.OK) return false;
        kind = kBox.SelectedItem?.ToString() ?? "Other"; return true;
    }
}
