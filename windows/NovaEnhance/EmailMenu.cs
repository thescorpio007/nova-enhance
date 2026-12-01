using System.Text.RegularExpressions;

namespace NovaEnhance;

/// <summary>
/// Right-click on any email (Ask Nova, the morning brief, My Work, the reading pane, Ask about this email):
/// the usual options in one menu. The Menu key and Shift+F10 open it too. Designed by A.HAMROUNI
/// </summary>
static class EmailMenu
{
    static readonly Regex RefRx = new(@"\b[A-Z][A-Z0-9]{1,6}(?:-[A-Z0-9]{1,8}){2,9}\b");

    public static void Show(MailHit h, Control owner, Point screen, Action<MailHit> summary = null, Action<MailHit> draft = null, Action<MailHit> handled = null, Action<MailHit> preview = null, string rowText = null)
    {
        if (h == null) return;
        var form = owner.FindForm();
        var m = new ContextMenuStrip { Font = Th.F(10), ShowImageMargin = false, BackColor = Color.FromArgb(0x1D, 0x21, 0x30), ForeColor = Th.Text, Renderer = new ToolStripProfessionalRenderer(new DarkColors()) };
        void Add(string text, Action a, bool bold = false) { var i = m.Items.Add(text, null, (_, _) => { try { a(); } catch (Exception e) { MessageBox.Show(e.Message, "Nova Enhance"); } }); if (bold) i.Font = Th.F(10, true); }
        void Sep() => m.Items.Add(new ToolStripSeparator());

        var doc = Related.BaseOf(h);
        if (doc.Length > 0) m.Items.Add(new ToolStripLabel(doc) { ForeColor = Th.AccentText, Font = Th.F(9) });
        Add("👁 Open in Nova", () => { if (preview != null) preview(h); else Screens.MailAsk(h); }, true);
        Add("✉ Open in Outlook", () => { var (e, st) = (h.Entry, h.StoreId); var mv = MailIndex.MovedTo(e); if (!string.IsNullOrEmpty(mv.Entry)) (e, st) = mv; Outlook.Open(e, st); });
        var rel = new ToolStripMenuItem("🔗 Find related" + (doc.Length > 0 ? " — " + doc : ""));
        rel.DropDownItems.Add("🔗 In Nova — timeline (all revisions)", null, (_, _) => Related.Find(h, false));
        rel.DropDownItems.Add("🔎 In Outlook — search results", null, (_, _) => Related.Find(h, true));
        m.Items.Add(rel);
        if (!string.IsNullOrEmpty(h.Conv)) Add("🧵 Show the whole thread", () => Related.Thread(h));
        Sep();
        Add("✦ Summary", () => { if (summary != null) summary(h); else MailWindow.Open(h, "summary"); });
        Add(h.Sent ? "✦ Draft follow-up" : "✦ Draft reply", () => { if (draft != null) draft(h); else DraftTo(h, false, form); });
        if (!h.Sent) Add("✦ Draft reply all", () => DraftTo(h, true, form));
        Add("↪ Forward (draft)", () => Forward(h));
        Add("⏰ Draft a reminder", () => Reminder(h, doc));
        Add("💬 Talk about this email", () => Screens.MailAsk(h));
        Sep();
        if (!h.Sent)
        {
            if (Outstanding.IsHandled(h)) Add("↩ Undo handled", () => { Outstanding.MarkHandled(h, false); Program.Tray?.ShowBalloonTip(3000, "Nova Enhance", "↩ It shows as waiting again (after the next refresh).", ToolTipIcon.Info); });
            else Add("✓ Mark as handled", () => { if (handled != null) handled(h); else { Outstanding.MarkHandled(h, true); Work.LogMail(h, "✓ Handled"); } });
            if (!Outstanding.IsHandled(h)) Add("🙅 Not my action", () => { NotMine.Mark(h); if (handled != null) handled(h); Program.Balloon("Nova Enhance", "🙅 Marked as not your action — hidden, Nova is learning."); });
        }
        Add("📌 Save as task", () => Screens.Saved(Work.FromMail(h.Subject, null, "mail", new List<MailHit> { h }, "menu")));
        var add = new ToolStripMenuItem("➕ Add to a task");
        foreach (var t in Work.All().Where(t => t.Status != "done").OrderByDescending(t => t.Created).Take(15))
        {
            var tt = t;
            add.DropDownItems.Add(tt.Title, null, (_, _) =>
            {
                tt.Items.Add(Work.FromHit(h));
                tt.Add("Email added: " + h.Subject);
                Work.Save(tt);
                Program.Tray?.ShowBalloonTip(3000, "📌 My Work", $"Added to “{tt.Title}”", ToolTipIcon.Info);
            });
        }
        if (add.DropDownItems.Count == 0) add.DropDownItems.Add(new ToolStripLabel("No open tasks yet"));
        m.Items.Add(add);
        m.Items.Add(ProjectItems(new List<MailHit> { h }));
        Sep();
        Add("💾 Save as…", () => MailFile.SaveAs(h, form));
        if ((h.AttNames ?? "").Length > 0) Add("📎 Save all attachments…", () => SaveAll(h, form));
        Add("📄 Save as PDF…", () => SavePdf(h, form));
        Add("⧉ Copy as file (.msg)", () => MailFile.Copy(h, form));
        var copy = new ToolStripMenuItem("⧉ Copy");
        copy.DropDownItems.Add("Subject", null, (_, _) => Clipboard.SetText(h.Subject ?? ""));
        if ((h.FromAddr ?? "").Length > 0) copy.DropDownItems.Add($"Sender's email — {h.FromAddr}", null, (_, _) => Clipboard.SetText(h.FromAddr));
        foreach (var r in RefRx.Matches(h.Subject ?? "").Select(x => x.Value).Distinct().Take(4))
        { var rr = r; copy.DropDownItems.Add("Reference — " + rr, null, (_, _) => Clipboard.SetText(rr)); }
        copy.DropDownItems.Add("The email text", null, (_, _) => Clipboard.SetText(h.NewPart.Length > 0 ? h.NewPart : h.Body ?? ""));
        if (h.Id > 0) copy.DropDownItems.Add("The link (✉ Open in Nova)", null, (_, _) => Clipboard.SetText(Export.NovaUrl(h.Id)));
        if (!string.IsNullOrWhiteSpace(rowText)) copy.DropDownItems.Add("This row", null, (_, _) => Clipboard.SetText(rowText.Trim()));
        m.Items.Add(copy);
        Sep();
        var dwg = Revisions.Numbers((h.Subject ?? "") + "\n" + (h.NewPart.Length > 0 ? h.NewPart : h.Body ?? "")).FirstOrDefault();
        if (dwg != null) Add("📂 Find " + dwg + " in the project files", () => Screens.FindFile(dwg));
        var names = (h.AttNames ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(n => !Regex.IsMatch(n, @"^image\d*\.(png|jpe?g|gif)$", RegexOptions.IgnoreCase)).ToList();
        foreach (var n in names.Take(8))
        {
            var nn = n;
            var a = new ToolStripMenuItem("📎 " + n);
            a.DropDownItems.Add("👁 Preview", null, (_, _) => MailPreview.PreviewAttachment(h, nn, form));
            a.DropDownItems.Add("💾 Save…", null, (_, _) => MailPreview.SaveAttachmentAs(h, nn, form));
            m.Items.Add(a);
        }
        foreach (ToolStripItem i in m.Items) Dark(i);
        m.Show(screen);
    }

    static void Forward(MailHit h)
    {
        using var step = UiWatch.Outlook("preparing a forward");
        dynamic app = Outlook.Get(); dynamic ns = app.GetNamespace("MAPI");
        var (e, st) = (h.Entry, h.StoreId); var mv = MailIndex.MovedTo(e); if (!string.IsNullOrEmpty(mv.Entry)) (e, st) = mv;
        dynamic it = Outlook.Item(ns, e, st);
        dynamic f = it.Forward(); f.Display(false);   // a draft: you add the people and send it yourself
    }

    static void Reminder(MailHit h, string doc)
    {
        using var step = UiWatch.Outlook("preparing a reminder");
        dynamic app = Outlook.Get(); dynamic ns = app.GetNamespace("MAPI");
        var (e, st) = (h.Entry, h.StoreId); var mv = MailIndex.MovedTo(e); if (!string.IsNullOrEmpty(mv.Entry)) (e, st) = mv;
        dynamic it = Outlook.Item(ns, e, st);
        dynamic r = h.Sent ? it.ReplyAll() : it.Reply();
        if (h.Sent) { try { r.To = it.To; r.CC = it.CC; } catch { } }
        var days = Math.Max(1, (int)(DateTime.Now - h.Date).TotalDays);
        r.Subject = "Reminder - " + Regex.Replace(h.Subject ?? "", @"^\s*((re|fw|fwd|reminder)\s*[:\-]\s*)+", "", RegexOptions.IgnoreCase);
        r.HTMLBody = $"<div style=\"font-family:Calibri;font-size:11pt\">Dear Sir,<br><br>Kindly note that we are still awaiting your feedback on {System.Net.WebUtility.HtmlEncode(doc.Length > 0 ? doc : "the below")}, sent on {h.Date:dd MMM yyyy} ({days} days ago).<br>We would appreciate your response at your earliest convenience.<br><br>Best regards,</div>" + r.HTMLBody;
        r.Display(false);   // a draft: never sent by Nova
    }

    static void SaveAll(MailHit h, Form form)
    {
        using var d = new FolderBrowserDialog { Description = "Save every attachment of this email in…", UseDescriptionForTitle = true };
        if (d.ShowDialog(form) != DialogResult.OK) return;
        var dir = d.SelectedPath;
        _ = Task.Run(async () =>
        {
            int n = 0;
            foreach (var name in (h.AttNames ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(x => !Regex.IsMatch(x, @"^image\d*\.(png|jpe?g|gif)$", RegexOptions.IgnoreCase)))
                try { await MailPreview.SaveAttachment(h, name, dir); n++; } catch { }
            Shell.Open(dir);
            Program.Balloon("📎 Nova", $"{n} attachment(s) saved");
        });
    }

    static void SavePdf(MailHit h, Form form)
    {
        var name = Regex.Replace(h.Subject ?? "email", @"[\\/:*?""<>|]+", " ").Trim();
        if (name.Length > 80) name = name[..80];
        using var d = new SaveFileDialog { Filter = "PDF|*.pdf", FileName = name + ".pdf" };
        if (d.ShowDialog(form) != DialogResult.OK) return;
        var path = d.FileName;
        _ = Task.Run(async () =>
        {
            try
            {
                var tmp = await MailPreview.Render(h);   // the email as a page (Nova's preview file)
                if (string.IsNullOrEmpty(tmp) || !File.Exists(tmp)) throw new Exception("Outlook is not open, or the email could not be read");
                Program.UiContext?.Post(async _ =>
                {
                    try
                    {
                        using var wv = new Microsoft.Web.WebView2.WinForms.WebView2();
                        using var f = new Form { ShowInTaskbar = false, Opacity = 0, Width = 900, Height = 1200 };
                        f.Controls.Add(wv); f.Show();
                        await wv.EnsureCoreWebView2Async(await HubForm.Env());
                        var done = new TaskCompletionSource<bool>();
                        wv.CoreWebView2.NavigationCompleted += (_, _) => done.TrySetResult(true);
                        wv.CoreWebView2.Navigate(new Uri(tmp).AbsoluteUri);
                        await done.Task;
                        await wv.CoreWebView2.PrintToPdfAsync(path);
                        f.Close();
                        Shell.Select(path);
                    }
                    catch (Exception x) { MessageBox.Show("Could not make the PDF: " + x.Message, "Nova Enhance"); }
                }, null);
            }
            catch (Exception x) { MessageBox.Show("Could not read the email: " + x.Message, "Nova Enhance"); }
        });
    }

    /// <summary>Right-click on several picked emails: every action applies to all of them.</summary>
    public static void ShowMany(List<MailHit> hs, Control owner, Point screen, Action<List<MailHit>> handledMany = null, Action<List<MailHit>> askMany = null)
    {
        if (hs == null || hs.Count == 0) return;
        var form = owner.FindForm();
        var m = new ContextMenuStrip { Font = Th.F(10), ShowImageMargin = false, BackColor = Color.FromArgb(0x1D, 0x21, 0x30), ForeColor = Th.Text, Renderer = new ToolStripProfessionalRenderer(new DarkColors()) };
        var head = new ToolStripLabel($"{hs.Count} emails selected") { Font = Th.F(10, true), ForeColor = Th.AccentText };
        m.Items.Add(head);
        m.Items.Add(new ToolStripSeparator());
        void Add(string text, Action a) => m.Items.Add(text, null, (_, _) => { try { a(); } catch (Exception e) { MessageBox.Show(e.Message, "Nova Enhance"); } });
        foreach (var (text, act) in Bulk.Actions(hs, form, handledMany, askMany)) if (text == "-") m.Items.Add(new ToolStripSeparator()); else Add(text, act);
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add(ProjectItems(hs));
        foreach (ToolStripItem i in m.Items) Dark(i);
        m.Show(screen);
    }

    /// <summary>📁 Move to project… (and ✋ Always: this sender → project) — your correction always wins.</summary>
    static ToolStripMenuItem ProjectItems(List<MailHit> hs)
    {
        var cur = hs.Count == 1 ? MailProjects.Of(hs[0].Id) : "";
        var mv = new ToolStripMenuItem("📁 Move to project" + (cur.Length > 0 ? $" (now {cur})" : "") + "…");
        foreach (var (code, label) in MailProjects.Choices())
        {
            var cc = code;
            var it = new ToolStripMenuItem(label) { Checked = cur == code };
            it.Click += (_, _) => { MailProjects.Move(hs, cc); Program.Tray?.ShowBalloonTip(2500, "📁 Nova", $"{hs.Count} email(s) → {cc}", ToolTipIcon.Info); };
            mv.DropDownItems.Add(it);
        }
        var senders = hs.Where(h => !h.Sent).Select(h => (h.FromAddr ?? "").ToLowerInvariant()).Where(a => a.Length > 0).Distinct().ToList();
        if (senders.Count == 1)
        {
            mv.DropDownItems.Add(new ToolStripSeparator());
            var al = new ToolStripMenuItem($"✋ Always: {senders[0]} →");
            foreach (var (code, label) in MailProjects.Choices())
            {
                var cc = code;
                al.DropDownItems.Add(label, null, (_, _) => { MailProjects.AlwaysSender(senders[0], cc); Program.Tray?.ShowBalloonTip(2500, "📁 Nova", $"Emails from {senders[0]} → {cc}", ToolTipIcon.Info); });
            }
            mv.DropDownItems.Add(al);
        }
        if (mv.DropDownItems.Count == 0) mv.DropDownItems.Add(new ToolStripLabel("Add your projects first (Settings → 📁 Projects)"));
        return mv;
    }

    static void Dark(ToolStripItem i)
    {
        i.ForeColor = Th.Text;
        if (i is ToolStripMenuItem mi) foreach (ToolStripItem k in mi.DropDownItems) { k.ForeColor = Th.Text; k.BackColor = Color.FromArgb(0x1D, 0x21, 0x30); Dark(k); }
    }

    /// <summary>Hooks right-click (and the Menu key / Shift+F10 on the form) onto a card and everything inside it.</summary>
    public static void Hook(Control c, MailHit h, Func<Point, bool> show)
    {
        c.MouseUp += (_, e) => { if (e.Button == MouseButtons.Right) show(Cursor.Position); };
        foreach (Control k in c.Controls) Hook(k, h, show);
    }

    public static async void DraftTo(MailHit h, bool all, Form owner)
    {
        if (!Store.AiSeesFull && !ConfirmSend.LocalHandlesPrivate) { MessageBox.Show(owner, "✦ Draft reply needs Settings → Email & AI → AI sees C or D (or the local AI).", "Nova Enhance"); return; }
        var instr = Prompt.AskLong(owner, all ? "✦ Draft reply all" : "✦ Draft reply", "✎ Instructions for your AI (optional) — what to say, tone, length, language…");
        if (instr == null) return;
        try
        {
            var d = await Assistant.Draft(h, (h.Sent ? "This is a polite follow-up to my own email that got no answer. " : "") + instr, CancellationToken.None);
            Outlook.Reply(h.Entry, h.StoreId, d, all);
        }
        catch (Exception e) { MessageBox.Show(owner, "⚠ " + e.Message, "Nova Enhance"); }
    }

    class DarkColors : ProfessionalColorTable
    {
        public override Color MenuItemSelected => Color.FromArgb(0x2E, 0x2A, 0x55);
        public override Color MenuItemBorder => Color.FromArgb(0x7C, 0x6C, 0xFF);
        public override Color ToolStripDropDownBackground => Color.FromArgb(0x1D, 0x21, 0x30);
        public override Color ImageMarginGradientBegin => Color.FromArgb(0x1D, 0x21, 0x30);
        public override Color ImageMarginGradientMiddle => Color.FromArgb(0x1D, 0x21, 0x30);
        public override Color ImageMarginGradientEnd => Color.FromArgb(0x1D, 0x21, 0x30);
        public override Color MenuBorder => Color.FromArgb(0x3A, 0x42, 0x56);
        public override Color SeparatorDark => Color.FromArgb(0x2E, 0x35, 0x46);
        public override Color MenuItemSelectedGradientBegin => Color.FromArgb(0x2E, 0x2A, 0x55);
        public override Color MenuItemSelectedGradientEnd => Color.FromArgb(0x2E, 0x2A, 0x55);
        public override Color MenuItemPressedGradientBegin => Color.FromArgb(0x2E, 0x2A, 0x55);
        public override Color MenuItemPressedGradientEnd => Color.FromArgb(0x2E, 0x2A, 0x55);
    }
}

/// <summary>👁 One email in its own window (formatted preview, attachments, the usual buttons).</summary>
class MailWindow : NovaForm
{
    readonly ReadPane pane;

    MailWindow(MailHit h)
    {
        Text = "Nova Enhance · 👁 " + h.Subject;
        Width = 980; Height = 820;
        pane = new ReadPane { Dock = DockStyle.Fill };
        Controls.Add(pane);
        pane.OnSummary = async m =>
        {
            pane.ShowAi("✦ Summarising…");
            try { pane.ShowAi("✦ " + m.Subject + "\n\n" + await Assistant.Summarize(m, CancellationToken.None)); } catch (Exception e) { pane.ShowAi("⚠ " + e.Message); }
        };
        pane.OnDraft = m => EmailMenu.DraftTo(m, false, this);
        pane.OnHandled = m => { Outstanding.MarkHandled(m, true); Work.LogMail(m, "✓ Handled"); pane.ShowAi("✓ Marked as handled — it won't show as waiting again."); };
        pane.OnNotMine = m => { NotMine.Mark(m); pane.ShowAi("🙅 Marked as not your action — hidden, and Nova is learning the pattern."); };
        Shown += (_, _) => pane.Show(h);
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };
    }

    public static void Open(MailHit h, string then = null)
    {
        var w = new MailWindow(h);
        w.Show();
        if (then == "summary") w.Shown += (_, _) => w.pane.OnSummary?.Invoke(h);
    }
}

/// <summary>Actions on several emails at once (picked with Ctrl+click · Shift+click · Ctrl+A). More than 5 asks first.</summary>
static class Bulk
{
    static bool Sure(Form owner, string what, int n) =>
        n <= 5 || MessageBox.Show(owner, $"{what} {n} emails?", "Nova Enhance", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

    public static List<(string Text, Action Act)> Actions(List<MailHit> hs, Form owner, Action<List<MailHit>> handledMany, Action<List<MailHit>> askMany)
    {
        var l = new List<(string, Action)>();
        var mine = hs.Where(h => !h.Sent).ToList();
        if (mine.Count > 0)
        {
            l.Add(($"✓ Mark as handled ({mine.Count})", () =>
            {
                if (!Sure(owner, "Mark as handled", mine.Count)) return;
                foreach (var h in mine) { Outstanding.MarkHandled(h, true); Work.LogMail(h, "✓ Handled"); }
                handledMany?.Invoke(mine);
                Program.Balloon("Nova Enhance", $"✓ {mine.Count} emails marked as handled");
            }));
            l.Add(($"🙅 Not my action ({mine.Count})", () =>
            {
                if (!Sure(owner, "mark as not your action", mine.Count)) return;
                foreach (var h in mine) NotMine.Mark(h);
                handledMany?.Invoke(mine);
                Program.Balloon("Nova Enhance", $"🙅 {mine.Count} marked as not your action — hidden, Nova is learning.");
            }));
            l.Add(("↩ Undo handled", () => { foreach (var h in mine) Outstanding.MarkHandled(h, false); Program.Balloon("Nova Enhance", "↩ They show as waiting again (after the next refresh)."); }));
        }
        l.Add(("💬 Ask Nova about these", () => { if (askMany != null) askMany(hs); else Screens.MailAsk(hs[0]); }));
        l.Add(($"✦ Draft a reply to each ({hs.Count})", () => DraftEach(hs, owner)));
        l.Add(("-", null));
        l.Add(($"📌 Save as one task ({hs.Count} emails)", () => Screens.Saved(Work.FromMail($"{hs.Count} emails — {Outstanding.NormSubject(hs[0].Subject ?? "")}…", null, "mail", hs, "menu"))));
        l.Add(("➕ Add to a task…", () =>
        {
            var open = Work.All().Where(t => t.Status != "done").OrderByDescending(t => t.Created).Take(25).ToList();
            if (open.Count == 0) { MessageBox.Show(owner, "No open tasks yet.", "Nova Enhance"); return; }
            var menu = new ContextMenuStrip { Font = Th.F(10), ShowImageMargin = false };
            foreach (var t in open)
            {
                var tt = t;
                menu.Items.Add(tt.Title, null, (_, _) => { foreach (var h in hs) tt.Items.Add(Work.FromHit(h)); tt.Add($"{hs.Count} emails added"); Work.Save(tt); Program.Balloon("📌 My Work", $"{hs.Count} emails added to “{tt.Title}”"); });
            }
            menu.Show(Cursor.Position);
        }));
        l.Add(("📊 Export the list (Excel)", () => Export(hs)));
        l.Add(("-", null));
        l.Add(($"💾 Save all as .msg into a folder…", () => SaveAll(hs, owner)));
        l.Add(("⧉ Copy all as files (paste into a folder or an email)", () => { var p = ToFiles(hs); if (p.Count > 0) { var c = new System.Collections.Specialized.StringCollection(); c.AddRange(p.ToArray()); Clipboard.SetFileDropList(c); Program.Balloon("Nova Enhance", $"✓ {p.Count} emails copied — Ctrl+V in a folder or an email"); } }));
        l.Add(("📎 Attach all to a new email", () => { var p = ToFiles(hs); if (p.Count > 0) Outlook.NewWithAttachments(p); }));
        l.Add(($"Open all in Outlook ({hs.Count})", () => { if (!Sure(owner, "Open", hs.Count)) return; foreach (var h in hs) try { Outlook.Open(h.Entry, h.StoreId); } catch { } }));
        return l;
    }

    static List<string> ToFiles(List<MailHit> hs)
    {
        var dir = Path.Combine(Paths.Cache, "copied emails", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(dir);
        var res = new List<string>();
        foreach (var h in hs)
            try
            {
                var f = Path.Combine(dir, MailFile.Name(h) + ".msg");
                for (int i = 2; File.Exists(f); i++) f = Path.Combine(dir, MailFile.Name(h) + $" ({i}).msg");
                Outlook.SaveMsg(h.Entry, h.StoreId, f);
                res.Add(f);
            }
            catch (Exception e) { Log.Warn("bulk", "save " + h.Subject + ": " + e.Message); }
        return res;
    }

    static void SaveAll(List<MailHit> hs, Form owner)
    {
        using var d = new FolderBrowserDialog { Description = $"Save {hs.Count} emails (.msg with attachments) into…" };
        var last = Store.Str("win_msg_dir");
        if (last.Length > 0 && Directory.Exists(last)) d.SelectedPath = last;
        if (d.ShowDialog(owner) != DialogResult.OK) return;
        int ok = 0;
        foreach (var h in hs)
            try
            {
                var f = Path.Combine(d.SelectedPath, MailFile.Name(h) + ".msg");
                for (int i = 2; File.Exists(f); i++) f = Path.Combine(d.SelectedPath, MailFile.Name(h) + $" ({i}).msg");
                Outlook.SaveMsg(h.Entry, h.StoreId, f);
                Work.LogMail(h, "💾 Saved as " + Path.GetFileName(f));
                ok++;
            }
            catch (Exception e) { Log.Warn("bulk", "save " + h.Subject + ": " + e.Message); }
        Store.Set("win_msg_dir", d.SelectedPath);
        Program.Balloon("Nova Enhance", $"💾 {ok} of {hs.Count} emails saved in {Path.GetFileName(d.SelectedPath)}");
    }

    public static void Export(List<MailHit> hs)
    {
        var head = new[] { "No.", "Date", "From", "To", "Cc", "Subject", "Status", "Waiting (days)", "Attachments", "Folder" };
        var data = hs.Select((h, i) => new[]
        {
            (i + 1).ToString(), h.Date.ToString("dd MMM yyyy HH:mm"), h.Sent ? "Me" : h.FromName, h.To, h.Cc, h.Subject,
            h.Status switch { "needs" or "week" => "waiting for my reply", "follow" => "no answer yet", "fyi" => "FYI", _ => "" }, h.DaysWaiting > 0 ? h.DaysWaiting.ToString() : "", h.AttNames, h.Folder
        }).ToList();
        var path = Path.Combine(Prompts.Folder, $"{hs.Count} emails {DateTime.Now:dd MMM yyyy HHmm}.xlsx");
        Prompts.Xlsx(path, $"{hs.Count} emails", head, data);
        Shell.Open(path);
    }

    static async void DraftEach(List<MailHit> hs, Form owner)
    {
        if (!Store.AiSeesFull && !ConfirmSend.LocalHandlesPrivate) { MessageBox.Show(owner, "✦ Draft reply needs Settings → Email & AI → AI sees C or D (or the local AI).", "Nova Enhance"); return; }
        if (MessageBox.Show(owner, $"Nova will write a draft reply to each of the {hs.Count} emails and open them in Outlook (nothing is sent).", "Nova Enhance", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
        var instr = Prompt.AskLong(owner, $"✦ Draft {hs.Count} replies", "✎ Instructions for all the replies (optional) — what to say, tone, length, language…");
        if (instr == null) return;
        int ok = 0;
        foreach (var h in hs)
            try
            {
                var d = await Assistant.Draft(h, (h.Sent ? "This is a polite follow-up to my own email that got no answer. " : "") + instr, CancellationToken.None);
                Outlook.Reply(h.Entry, h.StoreId, d, false);
                ok++;
            }
            catch (Exception e) { Log.Warn("bulk", "draft " + h.Subject + ": " + e.Message); }
        Program.Balloon("Nova Enhance", $"✦ {ok} draft replies opened in Outlook — check them and send.");
    }
}

/// <summary>The bar shown when several emails are picked: “5 selected” and the actions for all of them.</summary>
class PickBar : FlowLayoutPanel
{
    readonly Label count;
    readonly Func<List<MailHit>> get;
    readonly Action clear;
    public Action<List<MailHit>> HandledMany, AskMany;

    public PickBar(Func<List<MailHit>> get, Action clear)
    {
        this.get = get; this.clear = clear;
        AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink; WrapContents = true; Visible = false;
        BackColor = Color.FromArgb(0x2A, 0x25, 0x52); Padding = new Padding(8, 3, 8, 3); Margin = new Padding(0, 2, 0, 6);
        count = Th.L("", 10, Color.White, true); count.Margin = new Padding(0, 7, 10, 0);
    }

    public void Refresh2()
    {
        var hs = get();
        SuspendLayout();
        foreach (Control c in Controls) if (c != count) c.Dispose();
        Controls.Clear();
        Visible = hs.Count > 1;
        if (Visible)
        {
            count.Text = $"☑ {hs.Count} selected";
            Controls.Add(count);
            foreach (var (text, act) in Bulk.Actions(hs, FindForm(), HandledMany, AskMany).Where(x => x.Text != "-").Take(6))
            {
                var b = Th.B(text, act); b.Font = Th.F(9); Controls.Add(b);
            }
            var more = Th.B("More ▾", null); more.Font = Th.F(9);
            more.Click += (_, _) => EmailMenu.ShowMany(get(), more, more.PointToScreen(new Point(0, more.Height)), HandledMany, AskMany);
            Controls.Add(more);
            var x = Th.B("✗ Clear (Esc)", clear); x.Font = Th.F(9); Controls.Add(x);
        }
        ResumeLayout();
        (Parent as Stack)?.FitAll();
    }
}
