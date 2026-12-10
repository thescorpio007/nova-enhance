using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace NovaEnhance;

/// <summary>
/// 🗂 Nova Explorer — browse the office server (MZA DC) and your local data inside Nova, in one window that works with the
/// same index, the Submittal log and your emails. Tree of server + local + pinned + recent on the left, the folder's files in
/// the middle (name · type · rev/status · size · modified), a big 👁 preview on the right, and every file action from Nova's
/// right-click menu (open, open in Nova, copy, cut/paste, rename, new folder, ask Nova, attach to email, review vs contract,
/// show in the Submittal log, search inside). Offline server folders are flagged and Nova's offline copy opens instead.
/// Designed by A.HAMROUNI
/// </summary>
class ExplorerForm : NovaForm
{
    // ---------------------------------------------------------------- controls
    readonly TreeView tree;
    readonly FlowLayoutPanel crumbs;
    readonly TextBox filter;
    readonly TextBox address, search;
    readonly List<(string Key, Button Btn)> typeChips = new();
    readonly List<(string Key, Button Btn)> scopeChips = new();
    readonly List<(string Key, Button Btn)> modeChips = new();
    string filterType = "all";
    string searchScope = "folder";   // folder | project | everywhere
    bool searchInside;               // false = Names, true = Inside
    readonly ListView list;
    readonly PreviewPane preview;
    readonly Label status;
    readonly Button backBtn, upBtn;
    readonly SplitContainer outer, inner;

    // ---------------------------------------------------------------- state
    string cur = "";                       // the folder shown now ("" = the roots page)
    readonly List<string> back = new();    // ◀ history
    readonly List<string> clip = new();    // 📋 / ✂ clipboard
    bool clipCut;
    int sortCol = -1; bool sortDesc;
    int navId;                             // the latest listing wins

    static readonly char[] Sep = { '\\', '/' };

    public ExplorerForm()
    {
        Text = "Nova Enhance · Explorer";
        Width = 1500; Height = 940;
        MinimumSize = new Size(960, 620);
        KeyPreview = true;
        InitSide("explorer");

        // ============================================================ top area (one host → stable top-to-bottom order)
        var topHost = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Th.Bg };

        var header = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Padding = new Padding(12, 10, 12, 4), BackColor = Th.Bg };
        header.Controls.Add(Th.L("🗂 Nova Explorer", 13, Th.Text, true));
        header.Controls.Add(SideButton());
        topHost.Controls.Add(header);

        var bar = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Padding = new Padding(12, 2, 12, 6), BackColor = Th.Bg };
        backBtn = Tool("◀ Back", () => { if (back.Count > 0) { var p = back[^1]; back.RemoveAt(back.Count - 1); Nav(p, false); } });
        upBtn = Tool("▲ Up", Up);
        bar.Controls.Add(backBtn);
        bar.Controls.Add(upBtn);
        bar.Controls.Add(Tool("⟳ Refresh", () => Nav(cur, false)));
        bar.Controls.Add(Gap());
        bar.Controls.Add(Tool("📋 Copy", () => ClipSet(false)));
        bar.Controls.Add(Tool("✂ Cut", () => ClipSet(true)));
        bar.Controls.Add(Tool("📌 Paste", Paste));
        bar.Controls.Add(Tool("✎ Rename", Rename));
        bar.Controls.Add(Tool("🗑 Delete", Delete));
        bar.Controls.Add(Tool("➕ New folder", NewFolder));
        bar.Controls.Add(Gap());
        bar.Controls.Add(Tool("★ Pin here", PinHere));
        bar.Controls.Add(Tool("↩ Undo server delete", UndoServerDelete));
        topHost.Controls.Add(bar);

        var widthKids = new List<Control>();

        // breadcrumb
        var navRow = new Panel { Height = 30, Width = 1400, BackColor = Th.Bg, Padding = new Padding(12, 2, 12, 2) };
        crumbs = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = false, WrapContents = false, BackColor = Th.Bg };
        navRow.Controls.Add(crumbs);
        topHost.Controls.Add(navRow); widthKids.Add(navRow);

        // ===== ① Address bar — paste any PC/server path or a file link from an email =====
        var aRow = new Panel { Height = 36, Width = 1400, BackColor = Th.Bg, Padding = new Padding(12, 3, 12, 1) };
        var aLab = new Label { Dock = DockStyle.Left, Width = 78, Text = "📍 Address", ForeColor = Th.Muted, Font = Th.F(9.5f), TextAlign = ContentAlignment.MiddleLeft };
        var aGo = Mini("➜ Go", GoAddress, true); aGo.Dock = DockStyle.Right;
        var aPaste = Mini("📋 Paste", () => { try { if (Clipboard.ContainsText()) { address.Text = Clipboard.GetText().Trim(); GoAddress(); } } catch { } }); aPaste.Dock = DockStyle.Right;
        address = new TextBox { Dock = DockStyle.Fill, BackColor = Th.Card, ForeColor = Th.Text, BorderStyle = BorderStyle.FixedSingle, Font = Th.F(10.5f), PlaceholderText = @"Paste a path or a file link from an email — \\mza-dc\… · S:\… · C:\…  (Enter)" };
        address.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; GoAddress(); } };
        aRow.Controls.Add(address); aRow.Controls.Add(aPaste); aRow.Controls.Add(aGo); aRow.Controls.Add(aLab);
        topHost.Controls.Add(aRow); widthKids.Add(aRow);

        // ===== ② Search bar =====
        var sRow = new Panel { Height = 36, Width = 1400, BackColor = Th.Bg, Padding = new Padding(12, 2, 12, 1) };
        var sLab = new Label { Dock = DockStyle.Left, Width = 78, Text = "🔍 Search", ForeColor = Th.Muted, Font = Th.F(9.5f), TextAlign = ContentAlignment.MiddleLeft };
        var sGo = Mini("Search", DoSearch, true); sGo.Dock = DockStyle.Right;
        var sModeHost = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        foreach (var (k, t) in new[] { ("names", "Names"), ("inside", "Inside") }) { var b = Chip(t, k == "names", () => { searchInside = k == "inside"; Restyle(modeChips, k); }); modeChips.Add((k, b)); sModeHost.Controls.Add(b); }
        var sScopeHost = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        foreach (var (k, t) in new[] { ("folder", "This folder"), ("project", "This project"), ("everywhere", "Everywhere") }) { var b = Chip(t, k == "folder", () => { searchScope = k; Restyle(scopeChips, k); }); scopeChips.Add((k, b)); sScopeHost.Controls.Add(b); }
        search = new TextBox { Dock = DockStyle.Fill, BackColor = Th.Card, ForeColor = Th.Text, BorderStyle = BorderStyle.FixedSingle, Font = Th.F(10.5f), PlaceholderText = "Search files, a letter ref, a code…  (Enter)" };
        search.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; DoSearch(); } };
        sRow.Controls.Add(search); sRow.Controls.Add(sScopeHost); sRow.Controls.Add(sModeHost); sRow.Controls.Add(sGo); sRow.Controls.Add(sLab);
        topHost.Controls.Add(sRow); widthKids.Add(sRow);

        // ===== ③ Filter bar — instant, current folder, by name + type =====
        var fRow = new Panel { Height = 36, Width = 1400, BackColor = Th.Bg, Padding = new Padding(12, 2, 12, 4) };
        var fLab = new Label { Dock = DockStyle.Left, Width = 78, Text = "⑂ Filter", ForeColor = Th.Muted, Font = Th.F(9.5f), TextAlign = ContentAlignment.MiddleLeft };
        var fChipHost = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        foreach (var (k, t) in new[] { ("all", "All"), ("folder", "📁 Folders"), ("Word", "📝 Word"), ("PDF", "📕 PDF"), ("Excel", "📊 Excel"), ("CAD / BIM", "📐 CAD"), ("Image", "🖼 Images"), ("Email", "✉ Emails") })
        { var b = Chip(t, k == "all", () => { filterType = k; Restyle(typeChips, k); FillList(); }); typeChips.Add((k, b)); fChipHost.Controls.Add(b); }
        filter = new TextBox { Dock = DockStyle.Left, Width = 300, BackColor = Th.Card, ForeColor = Th.Text, BorderStyle = BorderStyle.FixedSingle, Font = Th.F(10.5f), PlaceholderText = "Filter the list as you type…" };
        filter.TextChanged += (_, _) => FillList();
        fRow.Controls.Add(fChipHost); fRow.Controls.Add(filter); fRow.Controls.Add(fLab);
        topHost.Controls.Add(fRow); widthKids.Add(fRow);

        Controls.Add(topHost);
        topHost.Resize += (_, _) => { foreach (var c in widthKids) c.Width = topHost.ClientSize.Width; };

        status = new Label { Dock = DockStyle.Bottom, Height = 24, ForeColor = Th.Muted, BackColor = Th.Bg, Font = Th.F(9.5f), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(14, 0, 0, 0) };
        Controls.Add(status);

        // ============================================================ body: tree | list | preview
        outer = new SplitContainer { Dock = DockStyle.Fill, BackColor = Th.Bg, SplitterWidth = 6, FixedPanel = FixedPanel.Panel1 };
        inner = new SplitContainer { Dock = DockStyle.Fill, BackColor = Th.Bg, SplitterWidth = 6 };

        tree = new TreeView
        {
            Dock = DockStyle.Fill, BackColor = Th.Card, ForeColor = Th.Text, BorderStyle = BorderStyle.None,
            Font = Th.F(10), HideSelection = false, ShowRootLines = true, ShowLines = false, FullRowSelect = true, Indent = 16, ItemHeight = 24,
            ImageList = ExplorerIcons.List
        };
        tree.BeforeExpand += (_, e) => Populate(e.Node);
        tree.AfterSelect += (_, e) => { if (e.Node?.Tag is string p && p.Length > 0) Nav(p); };

        list = new ListView
        {
            Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, BackColor = Th.Card, ForeColor = Th.Text,
            BorderStyle = BorderStyle.None, Font = Th.F(10), HideSelection = false, MultiSelect = true, UseCompatibleStateImageBehavior = false,
            SmallImageList = ExplorerIcons.List
        };
        list.Columns.Add("Name", 360);
        list.Columns.Add("Type", 120);
        list.Columns.Add("Rev / Status", 150);
        list.Columns.Add("Size", 90, HorizontalAlignment.Right);
        list.Columns.Add("Modified", 150);
        list.DoubleClick += (_, _) => OpenSelected();
        list.SelectedIndexChanged += (_, _) => PreviewSelected();
        list.ColumnClick += (_, e) => { if (e.Column == sortCol) sortDesc = !sortDesc; else { sortCol = e.Column; sortDesc = false; } FillList(); };
        list.KeyDown += List_Keys;
        list.MouseDown += (_, e) => { if (e.Button == MouseButtons.Right) { var it = list.GetItemAt(e.X, e.Y); if (it != null && !it.Selected) { list.SelectedItems.Clear(); it.Selected = true; it.Focused = true; } } };
        FileMenu.Attach(list, _ => SelPath(), _ => AtOf(SelPath()));

        preview = new PreviewPane { Dock = DockStyle.Fill };
        preview.WindowRequested += full => { if (preview.Hit != null) new PreviewWindow(preview.Hit, preview.Matcher, preview.HitIndex, full).Show(); };

        var right = new Panel { Dock = DockStyle.Fill, BackColor = Th.Bg };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(6, 6, 6, 4), BackColor = Th.Bg };
        actions.Controls.Add(Th.B("Open", OpenSelected, true));
        actions.Controls.Add(Th.B("✦ Ask Nova", () => { var p = SelPath(); if (p != null) Screens.HubAttach(p); }));
        actions.Controls.Add(Th.B("📖 Open in Nova", () => { var p = SelPath(); if (p != null && !Directory.Exists(p)) FileMenu.OpenInNova(p, AtOf(p)); }));
        actions.Controls.Add(Th.B("⋯ More actions", () => { var p = SelPath(); if (p != null) FileMenu.Show(p, list, Cursor.Position, AtOf(p)); }));
        actions.Controls.Add(Th.B("📁 Show in folder", () => { var p = SelPath(); if (p != null) Shell.Select(p); }));
        right.Controls.Add(preview);
        right.Controls.Add(actions);

        inner.Panel1.Controls.Add(list);
        inner.Panel2.Controls.Add(right);
        outer.Panel1.Controls.Add(tree);
        outer.Panel2.Controls.Add(inner);
        Controls.Add(outer);

        // order: body fills, bars dock around it
        outer.BringToFront();
        Shown += (_, _) =>
        {
            try { outer.SplitterDistance = 300; } catch { }
            try { inner.SplitterDistance = (int)(inner.Width * 0.52); } catch { }
            BuildTree();
            if (cur.Length == 0) ShowRoots();
        };
        FormClosing += (_, _) => { preview.Dispose(); };
    }

    public override bool AllowedWhileLocked => false;

    static Button Tool(string s, Action a)
    {
        var b = Th.B(s, a);
        b.Font = Th.F(9.5f); b.MinimumSize = new Size(0, 30); b.Margin = new Padding(2, 2, 2, 0);
        return b;
    }
    static Control Gap() => new Label { Width = 14, Height = 2 };

    static Button Mini(string s, Action a, bool primary = false)
    {
        var b = Th.B(s, a, primary);
        b.Font = Th.F(9f); b.MinimumSize = new Size(0, 28); b.Margin = new Padding(4, 2, 0, 2); b.Padding = new Padding(8, 2, 8, 2);
        return b;
    }

    static readonly Color ChipOn = Color.FromArgb(0x26, 0x40, 0x6e), ChipOff = Color.FromArgb(0x1b, 0x21, 0x2b),
        ChipOnBd = Color.FromArgb(0x39, 0x59, 0x9a), ChipBd = Color.FromArgb(0x2a, 0x32, 0x3d);

    static Button Chip(string text, bool on, Action click)
    {
        var b = new Button { Text = text, AutoSize = false, Height = 26, FlatStyle = FlatStyle.Flat, Font = Th.F(9f), Margin = new Padding(3, 2, 0, 2), Cursor = Cursors.Hand };
        b.FlatAppearance.BorderSize = 1;
        b.Width = TextRenderer.MeasureText(text, b.Font).Width + 22;
        b.Click += (_, _) => click();
        SetChip(b, on);
        return b;
    }
    static void SetChip(Button b, bool on)
    {
        b.BackColor = on ? ChipOn : ChipOff;
        b.ForeColor = on ? Color.White : Color.FromArgb(0xc3, 0xcc, 0xd7);
        b.FlatAppearance.BorderColor = on ? ChipOnBd : ChipBd;
    }
    static void Restyle(List<(string Key, Button Btn)> chips, string active) { foreach (var (k, btn) in chips) SetChip(btn, k == active); }

    // ---- folder colour by location ----
    static readonly Color CSrv = Color.FromArgb(0xFF, 0x6A, 0x5A), CSrvOff = Color.FromArgb(0xC0, 0x49, 0x3F),
        CLoc = Color.FromArgb(0x3E, 0xCF, 0x84), CPc = Color.FromArgb(0x54, 0xB0, 0xF0),
        CPin = Color.FromArgb(0xE0, 0xB2, 0x4A), CRec = Color.FromArgb(0xB4, 0x8C, 0xF0);

    static Color LocColor(string path)
    {
        if (IsNet(path)) return Projects.ReadAll.RootOnline(path) ? CSrv : CSrvOff;
        try { foreach (var f in Projects.All().SelectMany(p => p.Folders)) if (!IsNet(f) && Under(path, f)) return CLoc; } catch { }
        return CPc;
    }

    static bool Under(string p, string root) => Norm(p).StartsWith(Norm(root), StringComparison.OrdinalIgnoreCase);

    static string ProjectRoot(string path)
    {
        string best = null; int bl = -1;
        try { foreach (var f in Projects.All().SelectMany(p => p.Folders)) if (Under(path, f) && Norm(f).Length > bl) { best = f; bl = Norm(f).Length; } } catch { }
        return best;
    }
    static string DriveRoot(string path)
    {
        path = Norm(path);
        if (path.StartsWith(@"\\")) { var parts = path.TrimStart('\\').Split('\\'); return parts.Length >= 2 ? @"\\" + parts[0] + "\\" + parts[1] : path; }
        var r = Path.GetPathRoot(path);
        return string.IsNullOrEmpty(r) ? path : r;
    }

    // ===== ① Address bar =====
    void GoAddress()
    {
        var raw = (address.Text ?? "").Trim().Trim('"');
        if (raw.Length == 0) return;
        if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) { OpenWeb(raw); return; }
        if (raw.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) { OpenWeb(raw); return; }
        var path = raw;
        if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            try { path = new Uri(path).LocalPath; } catch { path = Uri.UnescapeDataString(path.Substring(5).TrimStart('/')); }
        else try { path = Uri.UnescapeDataString(path); } catch { }
        path = path.Trim();
        if (path.Length > 1 && path[1] == ':' && path.Contains('/')) path = path.Replace('/', '\\');

        if (Directory.Exists(path)) { Nav(path); address.Text = cur; return; }
        if (File.Exists(path)) { var dir = Path.GetDirectoryName(path); if (dir != null) { pendingSelect = Path.GetFileName(path); Nav(dir); } return; }
        if (IsNet(path) && !Projects.ReadAll.RootOnline(path)) Warn("That server location isn't reachable — reconnect the VPN (Settings → 🌐 Office VPN).");
        else Warn("Couldn't find that location: " + path);
    }

    static void OpenWeb(string url)
    {
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) url = "https://" + url;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception e) { Log.Error("Explorer open web " + url, e); }
    }

    // ===== ② Search bar =====
    void DoSearch()
    {
        var q = (search.Text ?? "").Trim();
        if (q.Length == 0) { search.Focus(); return; }
        var root = searchScope switch { "project" => ProjectRoot(cur) ?? cur, "everywhere" => DriveRoot(cur) ?? cur, _ => cur };
        if (string.IsNullOrEmpty(root)) { Warn("Open a folder first (or type a location in the address bar)."); return; }
        Screens.ExplorerSearch(root, q, searchInside);
    }

    string pendingSelect;

    // ================================================================ open at a folder (tray / server link / Begin)
    public void Begin(string path)
    {
        if (!IsHandleCreated) { cur = string.IsNullOrEmpty(path) ? "" : path; return; }
        if (string.IsNullOrEmpty(path)) { ShowRoots(); return; }
        Nav(path);
    }

    // ================================================================ the tree
    void BuildTree()
    {
        tree.BeginUpdate();
        tree.Nodes.Clear();

        var pins = Pins();
        if (pins.Count > 0)
        {
            var g = Group("★  Pinned", CPin);
            foreach (var p in pins) g.Nodes.Add(FolderNode(p, Nice(p)));
        }

        var recent = Recent();
        if (recent.Count > 0)
        {
            var g = Group("🕘  Recent", CRec);
            foreach (var p in recent.Take(8)) g.Nodes.Add(FolderNode(p, Nice(p)));
        }

        var server = Roots(true);
        if (server.Count > 0)
        {
            var g = Group("🏢  Server · MZA DC", CSrv);
            foreach (var (code, name, folders) in server)
            {
                var pn = new TreeNode($"■ {code}{(name.Length > 0 ? " · " + name : "")}") { ForeColor = CSrv, ImageIndex = ExplorerIcons.Index("blank"), SelectedImageIndex = ExplorerIcons.Index("blank") };
                foreach (var f in folders) pn.Nodes.Add(FolderNode(f, Nice(f)));
                g.Nodes.Add(pn);
                pn.Expand();
            }
            g.Expand();
        }

        var local = Roots(false);
        if (local.Count > 0)
        {
            var g = Group("💻  Local data", CLoc);
            foreach (var (code, name, folders) in local)
            {
                var pn = new TreeNode($"■ {code}{(name.Length > 0 ? " · " + name : "")}") { ForeColor = CLoc, ImageIndex = ExplorerIcons.Index("blank"), SelectedImageIndex = ExplorerIcons.Index("blank") };
                foreach (var f in folders) pn.Nodes.Add(FolderNode(f, Nice(f)));
                g.Nodes.Add(pn);
                pn.Expand();
            }
            g.Expand();
        }

        var pc = Group("🖥  This PC", CPc);
        var disk = ExplorerIcons.Index("disk");
        foreach (var d in SafeDrives())
        {
            var n = FolderNode(d.Name, $"{(string.IsNullOrWhiteSpace(d.VolumeLabelSafe()) ? "Drive" : d.VolumeLabelSafe())} ({d.Name.TrimEnd('\\')})");
            n.ImageIndex = n.SelectedImageIndex = disk;
            pc.Nodes.Add(n);
        }

        tree.EndUpdate();
    }

    TreeNode Group(string text, Color color)
    {
        var bl = ExplorerIcons.Index("blank");
        var n = new TreeNode(text) { ForeColor = color, NodeFont = new Font(tree.Font, FontStyle.Bold), ImageIndex = bl, SelectedImageIndex = bl };
        tree.Nodes.Add(n);
        return n;
    }

    TreeNode FolderNode(string path, string label)
    {
        var net = IsNet(path);
        var online = !net || Projects.ReadAll.RootOnline(path);
        var badge = net ? (online ? "" : "  ⚡ offline") : "";
        var fi = ExplorerIcons.Index("Folder");
        var n = new TreeNode(label + badge) { Tag = path, ForeColor = LocColor(path), ImageIndex = fi, SelectedImageIndex = fi };
        n.Nodes.Add(new TreeNode("…") { Tag = "@" });   // lazy sentinel
        return n;
    }

    void Populate(TreeNode node)
    {
        if (node.Tag is not string path || path.Length == 0 || path[0] == '@') return;
        if (node.Nodes.Count != 1 || node.Nodes[0].Tag as string != "@") return;   // already filled
        node.Nodes.Clear();
        try
        {
            foreach (var d in SubDirs(path).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                node.Nodes.Add(FolderNode(d, Path.GetFileName(d)));
        }
        catch { }
        if (node.Nodes.Count == 0) node.Nodes.Add(new TreeNode("(no sub-folders)") { ForeColor = Th.Muted, Tag = "@x", ImageIndex = ExplorerIcons.Index("blank"), SelectedImageIndex = ExplorerIcons.Index("blank") });
    }

    void SelectInTree(string path)
    {
        // best-effort: expand the matching root and highlight
        foreach (TreeNode grp in tree.Nodes)
            foreach (TreeNode n in Flatten(grp))
                if (n.Tag is string p && p.Length > 0 && p[0] != '@' && Same(p, path)) { tree.SelectedNode = n; return; }
    }

    static IEnumerable<TreeNode> Flatten(TreeNode n)
    {
        yield return n;
        foreach (TreeNode c in n.Nodes) foreach (var x in Flatten(c)) yield return x;
    }

    // ================================================================ navigation
    void Nav(string path, bool pushHistory = true)
    {
        if (string.IsNullOrEmpty(path)) { ShowRoots(); return; }
        path = Norm(path);
        if (pushHistory && cur.Length > 0 && !Same(cur, path)) { back.Add(cur); if (back.Count > 60) back.RemoveAt(0); }
        cur = path;
        PushRecent(path);
        Crumbs(path);
        backBtn.Enabled = back.Count > 0;
        upBtn.Enabled = Path.GetDirectoryName(path) != null;
        FillList();
    }

    void ShowRoots()
    {
        cur = "";
        back.Clear(); backBtn.Enabled = false; upBtn.Enabled = false;
        crumbs.Controls.Clear();
        crumbs.Controls.Add(Th.L("Pick a folder on the left — 🏢 server, 💻 local, ★ pinned or 🕘 recent.", 10, Th.Muted));
        list.Items.Clear();
        status.Text = "Ready";
        preview.ShowMessage("Select a file to preview it here.");
    }

    void Up()
    {
        var p = Path.GetDirectoryName(cur.TrimEnd(Sep));
        if (!string.IsNullOrEmpty(p)) Nav(p);
    }

    void Crumbs(string path)
    {
        crumbs.Controls.Clear();
        var parts = path.Split(Sep, StringSplitOptions.RemoveEmptyEntries);
        var acc = path.StartsWith(@"\\") ? @"\\" : "";
        for (int i = 0; i < parts.Length; i++)
        {
            acc = acc.Length <= 2 && acc.StartsWith(@"\\") ? acc + parts[i] : (acc.Length == 0 ? parts[i] + "\\" : Path.Combine(acc, parts[i]));
            var target = acc;
            var link = new LinkLabel { Text = parts[i] + "  ›", AutoSize = true, LinkColor = Th.AccentText, ActiveLinkColor = Th.Accent, Font = Th.F(10.5f), Margin = new Padding(0, 6, 2, 0) };
            link.LinkBehavior = LinkBehavior.HoverUnderline;
            link.Click += (_, _) => Nav(target);
            crumbs.Controls.Add(link);
        }
    }

    // ================================================================ the file list
    void FillList()
    {
        if (cur.Length == 0) return;
        var my = ++navId;
        var folder = cur;
        var filt = filter.Text.Trim();
        status.Text = "⟳ Reading " + Nice(folder) + "…";
        list.Items.Clear();

        _ = System.Threading.Tasks.Task.Run(() =>
        {
            string err = null;
            var dirs = new List<string>();
            var files = new List<string>();
            try
            {
                if (IsNet(folder) && !Projects.ReadAll.RootOnline(folder)) err = "⚡ The office server is not reachable (VPN down). Reconnect in Settings → 🌐 Office VPN, or open Nova's offline copy by double-clicking a file.";
                else
                {
                    dirs.AddRange(SubDirs(folder));
                    foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System }))
                        if (!Projects.Private.IsMatch(f.FullName)) files.Add(f.FullName);
                }
            }
            catch (Exception e) { err = e.Message; }

            if (my != navId) return;
            BeginInvoke(() =>
            {
                if (my != navId) return;
                list.BeginUpdate();
                list.Items.Clear();
                var rows = new List<ListViewItem>();
                var showFolders = filterType is "all" or "folder";
                int shownD = 0, shownF = 0;
                if (showFolders)
                    foreach (var d in dirs)
                    {
                        var name = Path.GetFileName(d);
                        if (filt.Length > 0 && !name.Contains(filt, StringComparison.OrdinalIgnoreCase)) continue;
                        DateTime mt = DateTime.MinValue; try { mt = Directory.GetLastWriteTime(d); } catch { }
                        var it = new ListViewItem(new[] { name, "Folder", "", "", mt == DateTime.MinValue ? "" : mt.ToString("dd MMM yyyy HH:mm") }, ExplorerIcons.Index("Folder")) { Tag = d, ForeColor = LocColor(d) };
                        rows.Add(it); shownD++;
                    }
                if (filterType != "folder")
                    foreach (var f in files)
                    {
                        var name = Path.GetFileName(f);
                        if (filt.Length > 0 && !name.Contains(filt, StringComparison.OrdinalIgnoreCase)) continue;
                        var kind = FileType.Of(f);
                        if (filterType != "all" && kind != filterType) continue;
                        long sz = 0; DateTime mt = DateTime.MinValue;
                        try { var fi = new FileInfo(f); sz = fi.Length; mt = fi.LastWriteTime; } catch { }
                        var it = new ListViewItem(new[] { name, kind, RevStatus(f), Human(sz), mt == DateTime.MinValue ? "" : mt.ToString("dd MMM yyyy HH:mm") }, ExplorerIcons.Index(kind)) { Tag = f, ForeColor = Th.Text };
                        rows.Add(it); shownF++;
                    }
                Sort(rows);
                list.Items.AddRange(rows.ToArray());
                list.EndUpdate();
                if (err != null) status.Text = err;
                else
                {
                    var narrow = (filt.Length > 0 || filterType != "all") ? $" · filtered{(filt.Length > 0 ? $" “{filt}”" : "")}{(filterType != "all" ? " · " + filterType : "")}" : "";
                    status.Text = $"{shownD:N0} folder{(shownD == 1 ? "" : "s")} · {shownF:N0} file{(shownF == 1 ? "" : "s")}{narrow}  —  {Nice(folder)}";
                }
                SelectInTree(folder);
                if (pendingSelect != null)
                {
                    foreach (ListViewItem it in list.Items)
                        if (it.Tag is string tp && Same(tp, Path.Combine(folder, pendingSelect))) { it.Selected = true; it.Focused = true; it.EnsureVisible(); break; }
                    pendingSelect = null;
                }
            });
        });
    }

    void Sort(List<ListViewItem> rows)
    {
        if (sortCol < 0) return;
        // folders stay grouped above files, then sort inside each group
        int Cmp(ListViewItem a, ListViewItem b)
        {
            int c;
            if (sortCol == 3) c = Len(a).CompareTo(Len(b));
            else if (sortCol == 4) c = Mt(a).CompareTo(Mt(b));
            else c = string.Compare(a.SubItems[sortCol].Text, b.SubItems[sortCol].Text, StringComparison.OrdinalIgnoreCase);
            return sortDesc ? -c : c;
        }
        long Len(ListViewItem i) { try { return i.Tag is string p && File.Exists(p) ? new FileInfo(p).Length : -1; } catch { return -1; } }
        DateTime Mt(ListViewItem i) { try { return i.Tag is string p ? (File.Exists(p) ? new FileInfo(p).LastWriteTime : Directory.GetLastWriteTime(p)) : DateTime.MinValue; } catch { return DateTime.MinValue; } }
        bool IsDir(ListViewItem i) => i.SubItems[1].Text == "Folder";
        rows.Sort((a, b) => IsDir(a) != IsDir(b) ? (IsDir(a) ? -1 : 1) : Cmp(a, b));
    }

    // ================================================================ selection → preview / open
    string SelPath() => list.SelectedItems.Count > 0 && list.SelectedItems[0].Tag is string p ? p : null;
    IEnumerable<string> SelPaths() => list.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag as string).Where(p => !string.IsNullOrEmpty(p));

    void PreviewSelected()
    {
        var p = SelPath();
        if (p == null || Directory.Exists(p)) { return; }
        try { preview.Show(PlainHit(p), null); } catch { }
    }

    static FileHit PlainHit(string path)
    {
        var h = new FileHit { Path = path, Root = Path.GetDirectoryName(path) ?? "", Kind = KindKey(path) };
        var ext = Path.GetExtension(path).ToLowerInvariant();
        // text-like files have no "pages" to draw — read a slice so the preview shows the content.
        if (FileType.Of(path) == "Text" || ext is ".cs" or ".js" or ".kt" or ".py" or ".java" or ".sql" or ".yml" or ".yaml" or ".ini")
            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length <= 2_000_000)
                {
                    var txt = File.ReadAllText(path);
                    if (txt.Length > 200_000) txt = txt[..200_000] + "\n\n… (shown first 200 KB)";
                    h.Pieces.Add(new PieceHit { Loc = "file", Goto = "", Text = txt });
                }
            }
            catch { }
        return h;
    }

    void OpenSelected()
    {
        var p = SelPath();
        if (p == null) return;
        if (Directory.Exists(p)) Nav(p);
        else Shell.Open(p);
    }

    void List_Keys(object _, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; OpenSelected(); }
        else if (e.KeyCode == Keys.Back) { e.SuppressKeyPress = true; Up(); }
        else if (e.KeyCode == Keys.Delete) { e.SuppressKeyPress = true; Delete(); }
        else if (e.KeyCode == Keys.F2) { e.SuppressKeyPress = true; Rename(); }
        else if (e.KeyCode == Keys.F5) { e.SuppressKeyPress = true; Nav(cur, false); }
        else if (e.Control && e.KeyCode == Keys.C) { e.SuppressKeyPress = true; ClipSet(false); }
        else if (e.Control && e.KeyCode == Keys.X) { e.SuppressKeyPress = true; ClipSet(true); }
        else if (e.Control && e.KeyCode == Keys.V) { e.SuppressKeyPress = true; Paste(); }
    }

    FileMenu.At AtOf(string path) => path == null ? null : new FileMenu.At { Loc = Path.GetDirectoryName(path) ?? cur };

    // ================================================================ file operations
    void ClipSet(bool cut)
    {
        clip.Clear();
        clip.AddRange(SelPaths());
        if (clip.Count == 0) return;
        clipCut = cut;
        status.Text = $"{(cut ? "✂ Cut" : "📋 Copied")} {clip.Count} item{(clip.Count == 1 ? "" : "s")} — go to a folder and press 📌 Paste.";
        // also put the files on the Windows clipboard so you can paste them in real Explorer or an email.
        if (!cut) try { var sc = new System.Collections.Specialized.StringCollection(); sc.AddRange(clip.ToArray()); Clipboard.SetFileDropList(sc); } catch { }
    }

    void Paste()
    {
        if (clip.Count == 0 || cur.Length == 0) { status.Text = "Nothing to paste — 📋 Copy or ✂ Cut some files first."; return; }
        if (IsNet(cur) && !Projects.ReadAll.RootOnline(cur)) { Warn("The office server is not reachable — can't paste here now."); return; }
        int ok = 0;
        foreach (var src in clip.ToList())
        {
            try
            {
                var dest = Path.Combine(cur, Path.GetFileName(src.TrimEnd(Sep)));
                if (Same(src, dest)) continue;
                if (Directory.Exists(src))
                {
                    dest = Unique(dest, true);
                    if (clipCut) Directory.Move(src, dest); else CopyDir(src, dest);
                }
                else if (File.Exists(src))
                {
                    dest = Unique(dest, false);
                    if (clipCut) File.Move(src, dest); else File.Copy(src, dest);
                }
                ok++;
            }
            catch (Exception e) { Log.Error("Explorer paste " + src, e); }
        }
        if (clipCut) { clip.Clear(); clipCut = false; }
        status.Text = $"📌 Pasted {ok} item{(ok == 1 ? "" : "s")}.";
        Nav(cur, false);
    }

    void Rename()
    {
        var p = SelPath();
        if (p == null) return;
        var old = Path.GetFileName(p.TrimEnd(Sep));
        var name = Prompt.Ask(this, "Rename", "New name:", old);
        if (string.IsNullOrWhiteSpace(name) || name == old) return;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) { Warn("That name has characters that aren't allowed."); return; }
        try
        {
            var dest = Path.Combine(Path.GetDirectoryName(p) ?? cur, name);
            if (Directory.Exists(p)) Directory.Move(p, dest); else File.Move(p, dest);
            Nav(cur, false);
        }
        catch (Exception e) { Warn("Couldn't rename: " + e.Message); }
    }

    void Delete()
    {
        var items = SelPaths().ToList();
        if (items.Count == 0) return;
        var server = items.Where(IsNet).ToList();
        var local = items.Where(p => !IsNet(p)).ToList();
        int done = 0;

        // 💻 Local files → your PC's Recycle Bin, one quiet confirmation.
        if (local.Count > 0)
        {
            var what = local.Count == 1 ? "“" + Path.GetFileName(local[0].TrimEnd(Sep)) + "”" : local.Count + " items";
            if (MessageBox.Show($"Send {what} to your PC's Recycle Bin?", "Nova Explorer · delete", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK)
                foreach (var p in local) if (Recycle(p)) done++;
        }

        // 🏢 Server files → by the Settings 2.2 mode.
        if (server.Count > 0)
        {
            var mode = ServerDeleteMode;
            if (mode == "block")
                Warn("🔒 Deleting files on the server is turned off (Settings → 2.2 → “Deleting files on the server”). Nothing on the server was touched.");
            else
            {
                var list = server.Count == 1 ? "“" + Path.GetFileName(server[0].TrimEnd(Sep)) + "”" : server.Count + " server item" + (server.Count == 1 ? "" : "s");
                var msg = mode == "recycle"
                    ? $"⚠ {list} on the SERVER.\n\nNova will MOVE them off the server onto your PC and put them in your PC's Recycle Bin, so you can still restore them (large items copy across the network first).\n\nContinue?"
                    : $"⚠ {list} on the SERVER.\n\nThey will be DELETED PERMANENTLY — the server has no Recycle Bin, so this CANNOT be undone.\n\nContinue?";
                if (MessageBox.Show(msg, "Nova Explorer · delete on the SERVER", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.OK)
                    foreach (var p in server)
                    {
                        if (mode == "permanent") { if (HardDelete(p)) done++; }
                        else { if (MoveToPcRecycle(p)) done++; }
                    }
            }
        }

        if (done > 0) status.Text = $"🗑 Removed {done} item{(done == 1 ? "" : "s")}.";
        Nav(cur, false);
    }

    public static string ServerDeleteMode => Store.Str("win_explorer_server_delete", "block");

    static bool HardDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
            else if (File.Exists(path)) File.Delete(path);
            return true;
        }
        catch (Exception e) { Log.Error("Explorer server delete " + path, e); return false; }
    }

    // ♻ Move a server item off the server → a local staging folder → your PC's Recycle Bin, and remember where it came from.
    bool MoveToPcRecycle(string src)
    {
        try
        {
            var size = SizeOf(src);
            if (size > 500L * 1024 * 1024 &&
                MessageBox.Show($"“{Path.GetFileName(src.TrimEnd(Sep))}” is {Human(size)}. Moving it across the network to your PC may take a while.\n\nMove it?", "Nova Explorer · large server item", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
                return false;

            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            var stage = Directory.CreateDirectory(Path.Combine(StageRoot, stamp)).FullName;
            var dest = Path.Combine(stage, Path.GetFileName(src.TrimEnd(Sep)));
            if (Directory.Exists(src)) MoveDirCrossVol(src, dest);
            else File.Move(src, dest);
            LogServerDelete(src, dest, stamp);
            Recycle(dest);   // into the PC's Recycle Bin (staged copy is local, so it really recycles)
            return true;
        }
        catch (Exception e) { Log.Error("Explorer server→PC recycle " + src, e); Warn("Couldn't move “" + Path.GetFileName(src.TrimEnd(Sep)) + "”: " + e.Message); return false; }
    }

    static long SizeOf(string path)
    {
        try
        {
            if (File.Exists(path)) return new FileInfo(path).Length;
            if (Directory.Exists(path)) return new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => { try { return f.Length; } catch { return 0L; } });
        }
        catch { }
        return 0;
    }

    static void MoveDirCrossVol(string src, string dest)
    {
        try { Directory.Move(src, dest); return; }   // same volume: instant
        catch { }
        CopyDir(src, dest);                            // cross volume (server → PC): copy then remove
        try { Directory.Delete(src, true); } catch { }
    }

    // ---- server-deletion log (for ↩ Undo), newest first ----
    class SrvDel { public string Stamp = "", Server = "", Staged = "", Name = ""; }

    static List<SrvDel> SrvLog()
    {
        try { return JsonSerializer.Deserialize<List<SrvDel>>(Store.Str("win_explorer_srv_trash", "[]")) ?? new(); } catch { return new(); }
    }
    static void SaveSrvLog(List<SrvDel> v) => Store.Set("win_explorer_srv_trash", JsonSerializer.Serialize(v.Take(200).ToList()));

    static void LogServerDelete(string server, string staged, string stamp)
    {
        var l = SrvLog();
        l.Insert(0, new SrvDel { Stamp = stamp, Server = server.TrimEnd(Sep), Staged = staged, Name = Path.GetFileName(server.TrimEnd(Sep)) });
        SaveSrvLog(l);
    }

    // ↩ Undo the most recent server deletion batch: restore from the Recycle Bin → staging → back onto the server.
    void UndoServerDelete()
    {
        var log = SrvLog();
        if (log.Count == 0) { Warn("Nothing to undo — no server file has been deleted from Nova yet."); return; }
        var stamp = log[0].Stamp;
        var batch = log.Where(x => x.Stamp == stamp).ToList();
        var names = string.Join(", ", batch.Select(b => b.Name).Take(6)) + (batch.Count > 6 ? $" +{batch.Count - 6} more" : "");
        if (MessageBox.Show($"Put back on the server:\n{names}\n\nNova will pull them out of your PC's Recycle Bin and copy them back to their server folder. The server must be reachable.\n\nContinue?", "Nova Explorer · undo server delete", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

        int ok = 0; var still = SrvLog();
        foreach (var b in batch)
        {
            try
            {
                if (IsNet(b.Server) && !Projects.ReadAll.RootOnline(b.Server)) { Warn("The server is not reachable — reconnect the VPN, then try undo again."); return; }
                if (!File.Exists(b.Staged) && !Directory.Exists(b.Staged)) RecycleRestore(b.Staged);   // bring it back from the Recycle Bin to staging
                if (!File.Exists(b.Staged) && !Directory.Exists(b.Staged)) { Warn("Couldn't find “" + b.Name + "” in the Recycle Bin — it may have been emptied. Restore it by hand from: " + b.Staged); continue; }
                var target = b.Server;
                if (File.Exists(target) || Directory.Exists(target)) target = Unique(target, Directory.Exists(b.Staged));
                if (Directory.Exists(b.Staged)) MoveDirCrossVol(b.Staged, target); else File.Move(b.Staged, target);
                still.RemoveAll(x => x.Staged.Equals(b.Staged, StringComparison.OrdinalIgnoreCase));
                ok++;
            }
            catch (Exception e) { Log.Error("Explorer undo server delete " + b.Server, e); }
        }
        SaveSrvLog(still);
        status.Text = $"↩ Put {ok} item{(ok == 1 ? "" : "s")} back on the server.";
        Nav(cur, false);
    }

    // Shell.Application COM: invoke the "restore" verb on the Recycle-Bin item whose original location == staged path.
    static void RecycleRestore(string stagedPath)
    {
        try
        {
            var t = Type.GetTypeFromProgID("Shell.Application");
            if (t == null) return;
            dynamic shell = Activator.CreateInstance(t);
            dynamic bin = shell.NameSpace(10);   // ssfBITBUCKET
            dynamic items = bin.Items();
            int n = (int)items.Count;
            for (int i = 0; i < n; i++)
            {
                dynamic it = items.Item(i);
                string orig = "";
                try { orig = (string)bin.GetDetailsOf(it, 1); } catch { }   // "Original Location"
                string full = string.IsNullOrEmpty(orig) ? "" : Path.Combine(orig, (string)it.Name);
                if (!full.Equals(stagedPath, StringComparison.OrdinalIgnoreCase)) continue;
                dynamic verbs = it.Verbs();
                int vn = (int)verbs.Count;
                for (int v = 0; v < vn; v++)
                {
                    dynamic vb = verbs.Item(v);
                    var name = ((string)vb.Name).Replace("&", "");
                    if (name.IndexOf("restore", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("undelete", StringComparison.OrdinalIgnoreCase) >= 0)
                    { vb.DoIt(); return; }
                }
            }
        }
        catch (Exception e) { Log.Error("Explorer recycle-restore " + stagedPath, e); }
    }

    static string StageRoot => Directory.CreateDirectory(Path.Combine(Paths.Root, "Server deletions")).FullName;

    void NewFolder()
    {
        if (cur.Length == 0) { Warn("Open a folder first."); return; }
        if (IsNet(cur) && !Projects.ReadAll.RootOnline(cur)) { Warn("The office server is not reachable — can't create a folder here now."); return; }
        var name = Prompt.Ask(this, "New folder", "Folder name:", "New folder");
        if (string.IsNullOrWhiteSpace(name)) return;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) { Warn("That name has characters that aren't allowed."); return; }
        try { Directory.CreateDirectory(Unique(Path.Combine(cur, name), true)); Nav(cur, false); }
        catch (Exception e) { Warn("Couldn't create the folder: " + e.Message); }
    }

    void SearchHere(bool _)
    {
        if (cur.Length == 0) { Warn("Open a folder first."); return; }
        Screens.FolderSearch(cur);
    }

    void Warn(string s) { status.Text = "⚠ " + s; }

    // ================================================================ pins & recent
    static List<string> Pins() => JsonList("win_explorer_pins");
    static List<string> Recent() => JsonList("win_explorer_recent");

    static List<string> JsonList(string key)
    {
        try { return JsonSerializer.Deserialize<List<string>>(Store.Str(key, "[]")) ?? new(); } catch { return new(); }
    }
    static void SaveList(string key, List<string> v) => Store.Set(key, JsonSerializer.Serialize(v));

    void PinHere()
    {
        if (cur.Length == 0) { Warn("Open a folder to pin it."); return; }
        var pins = Pins();
        if (pins.Any(p => Same(p, cur))) { pins.RemoveAll(p => Same(p, cur)); status.Text = "★ Removed from Pinned."; }
        else { pins.Insert(0, cur); status.Text = "★ Pinned " + Nice(cur) + "."; }
        SaveList("win_explorer_pins", pins.Take(30).ToList());
        BuildTree();
    }

    static void PushRecent(string path)
    {
        var r = Recent();
        r.RemoveAll(p => Same(p, path));
        r.Insert(0, path);
        SaveList("win_explorer_recent", r.Take(20).ToList());
    }

    // ================================================================ helpers
    static bool IsNet(string path) => Projects.ReadAll.IsNetwork(path);
    static bool Same(string a, string b) => Norm(a).Equals(Norm(b), StringComparison.OrdinalIgnoreCase);
    static string Norm(string p) { p = (p ?? "").TrimEnd(Sep); if (p.Length == 2 && p[1] == ':') p += "\\"; return p; }

    static IEnumerable<string> SubDirs(string folder) =>
        new DirectoryInfo(folder).EnumerateDirectories("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.Hidden })
            .Select(d => d.FullName).Where(d => !Projects.Private.IsMatch(d));

    static IEnumerable<DriveInfo> SafeDrives()
    {
        DriveInfo[] all; try { all = DriveInfo.GetDrives(); } catch { yield break; }
        foreach (var d in all) { bool ready; try { ready = d.IsReady; } catch { ready = false; } if (ready) yield return d; }
    }

    static string KindKey(string path) => FileType.Of(path) switch
    {
        "Word" => "A", "PowerPoint" => "B", "Excel" => "C", "PDF" => "D", "Image" => "E",
        "Email" => "F", "Text" => "G", "CAD / BIM" => "H", "Zip" => "I", _ => "J"
    };
    static string Icon(string path) => FileType.Of(path) switch
    {
        "Word" => "📝", "PowerPoint" => "📽", "Excel" => "📊", "PDF" => "📕", "Image" => "🖼",
        "Email" => "✉", "Text" => "📄", "CAD / BIM" => "📐", "Zip" => "🗜", _ => "📄"
    };

    static string Human(long b)
    {
        if (b <= 0) return "";
        string[] u = { "B", "KB", "MB", "GB", "TB" };
        double v = b; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{b} B" : $"{v:0.#} {u[i]}";
    }

    /// <summary>Drawing revision / submittal status, read from Nova's own records when known (cheap, best-effort).</summary>
    static string RevStatus(string path)
    {
        try
        {
            var m = System.Text.RegularExpressions.Regex.Match(Path.GetFileNameWithoutExtension(path), @"(?:[-_ ]|^)(?:R(?:ev)?[-_ ]?(\d{1,2})|P0*(\d{1,2}))(?![0-9])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success) return "Rev " + (m.Groups[1].Success ? m.Groups[1].Value : "P" + m.Groups[2].Value);
        }
        catch { }
        return "";
    }

    static string Nice(string path)
    {
        path = (path ?? "").TrimEnd(Sep);
        var name = Path.GetFileName(path);
        return name.Length > 0 ? name : path;
    }

    static string Unique(string dest, bool dir)
    {
        if (!(dir ? Directory.Exists(dest) : File.Exists(dest))) return dest;
        var folder = Path.GetDirectoryName(dest) ?? "";
        var stem = dir ? Path.GetFileName(dest.TrimEnd(Sep)) : Path.GetFileNameWithoutExtension(dest);
        var ext = dir ? "" : Path.GetExtension(dest);
        for (int i = 2; i < 9999; i++)
        {
            var c = Path.Combine(folder, $"{stem} ({i}){ext}");
            if (!(dir ? Directory.Exists(c) : File.Exists(c))) return c;
        }
        return dest;
    }

    static void CopyDir(string src, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var d in Directory.GetDirectories(src)) CopyDir(d, Path.Combine(dest, Path.GetFileName(d)));
        foreach (var f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dest, Path.GetFileName(f)), false);
    }

    // 🗑 Recycle Bin (recoverable) — SHFileOperation with FOF_ALLOWUNDO.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEOPSTRUCT { public IntPtr hwnd; public uint wFunc; public string pFrom; public string pTo; public ushort fFlags; public int fAnyOperationsAborted; public IntPtr hNameMappings; public string lpszProgressTitle; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperation(ref SHFILEOPSTRUCT p);

    static bool Recycle(string path)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return false;
            var op = new SHFILEOPSTRUCT { wFunc = 3 /*FO_DELETE*/, pFrom = path + "\0\0", fFlags = 0x0040 /*ALLOWUNDO*/ | 0x0010 /*NOCONFIRMATION*/ | 0x0004 /*SILENT*/ };
            return SHFileOperation(ref op) == 0 && op.fAnyOperationsAborted == 0;
        }
        catch (Exception e) { Log.Error("Explorer recycle " + path, e); return false; }
    }

    // roots grouped by project: (code, name, folders) for network / local
    static List<(string Code, string Name, List<string> Folders)> Roots(bool network)
    {
        var outp = new List<(string, string, List<string>)>();
        foreach (var p in Projects.All())
        {
            var fs = p.Folders.Where(f => IsNet(f) == network).ToList();
            if (fs.Count > 0) outp.Add((p.Code.Length > 0 ? p.Code : "Project", p.Name.Equals(p.Code, StringComparison.OrdinalIgnoreCase) ? "" : p.Name, fs));
        }
        return outp;
    }
}

static class DriveExt
{
    public static string VolumeLabelSafe(this DriveInfo d) { try { return d.VolumeLabel ?? ""; } catch { return ""; } }
}

/// <summary>
/// Drawn 18×18 icons for Explorer that do NOT inherit the row's text colour — so the folder stays the classic
/// yellow while the name text is tinted by location (Option A). One ImageList, shared by the ListView and TreeView.
/// </summary>
static class ExplorerIcons
{
    static ImageList _list;
    static readonly Dictionary<string, int> Map = new(StringComparer.OrdinalIgnoreCase);

    public static ImageList List => _list ??= Build();
    public static int Index(string key)
    {
        _ = List;
        if (key != null && Map.TryGetValue(key, out var i)) return i;
        return Map.TryGetValue("default", out var d) ? d : 0;
    }

    static ImageList Build()
    {
        var il = new ImageList { ImageSize = new Size(18, 18), ColorDepth = ColorDepth.Depth32Bit };

        void Add(string key, Action<Graphics> draw)
        {
            var bmp = new Bitmap(18, 18);
            using (var g = Graphics.FromImage(bmp)) { g.SmoothingMode = SmoothingMode.AntiAlias; g.Clear(Color.Transparent); draw(g); }
            Map[key] = il.Images.Count; il.Images.Add(bmp);
        }

        Add("blank", _ => { });
        Add("Folder", DrawFolder);
        Add("disk", DrawDisk);
        Add("Word", g => DrawDoc(g, Color.FromArgb(0x2B, 0x6C, 0xD4)));
        Add("PowerPoint", g => DrawDoc(g, Color.FromArgb(0xD2, 0x47, 0x26)));
        Add("Excel", g => DrawDoc(g, Color.FromArgb(0x1F, 0x8A, 0x4C)));
        Add("PDF", g => DrawDoc(g, Color.FromArgb(0xD1, 0x40, 0x3A)));
        Add("Image", g => DrawDoc(g, Color.FromArgb(0x2A, 0xA7, 0xA0)));
        Add("Email", g => DrawDoc(g, Color.FromArgb(0x8A, 0x93, 0xA0)));
        Add("Text", g => DrawDoc(g, Color.FromArgb(0x9A, 0xA5, 0xB1)));
        Add("CAD / BIM", g => DrawDoc(g, Color.FromArgb(0xD9, 0x8A, 0x2B)));
        Add("Zip", g => DrawDoc(g, Color.FromArgb(0xB0, 0x8A, 0x3A)));
        Add("default", g => DrawDoc(g, Color.FromArgb(0x9A, 0xA5, 0xB1)));
        return il;
    }

    static void DrawFolder(Graphics g)
    {
        using var tab = new SolidBrush(Color.FromArgb(0xC9, 0x9A, 0x2E));
        using var body = new SolidBrush(Color.FromArgb(0xEA, 0xB9, 0x3F));
        using var pen = new Pen(Color.FromArgb(0xA8, 0x80, 0x24));
        g.FillRectangle(tab, new Rectangle(2, 3, 8, 4));
        var r = new Rectangle(1, 6, 16, 10);
        g.FillRectangle(body, r);
        g.DrawRectangle(pen, r);
    }

    static void DrawDoc(Graphics g, Color accent)
    {
        var page = new Rectangle(3, 2, 12, 14);
        using var white = new SolidBrush(Color.FromArgb(0xF2, 0xF4, 0xF7));
        using var bar = new SolidBrush(accent);
        using var fold = new SolidBrush(Color.FromArgb(0xD5, 0xDB, 0xE2));
        using var pen = new Pen(Color.FromArgb(0x55, 0x60, 0x70));
        g.FillRectangle(white, page);
        g.FillRectangle(bar, new Rectangle(3, 2, 12, 3));
        g.FillPolygon(fold, new[] { new Point(11, 2), new Point(15, 2), new Point(15, 6) });
        g.DrawRectangle(pen, page);
    }

    static void DrawDisk(Graphics g)
    {
        var r = new Rectangle(2, 4, 14, 10);
        using var b = new SolidBrush(Color.FromArgb(0x5A, 0x63, 0x70));
        using var slot = new SolidBrush(Color.FromArgb(0x8A, 0x97, 0xA6));
        using var pen = new Pen(Color.FromArgb(0x3A, 0x42, 0x4D));
        g.FillRectangle(b, r);
        g.DrawRectangle(pen, r);
        g.FillRectangle(slot, new Rectangle(10, 6, 4, 2));
    }
}
