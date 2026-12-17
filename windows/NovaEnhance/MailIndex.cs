using System.Text.Json.Nodes;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace NovaEnhance;

/// <summary>Talks to the classic Outlook already installed and signed in on this PC.</summary>
/// <summary>Stops an index pass at once when Outlook goes away or is busy; the next pass carries on where this one stopped.</summary>
class OutlookPause : Exception { public readonly bool Closed; public OutlookPause(bool closed, Exception inner) : base(closed ? "Outlook was closed" : "Outlook is busy", inner) { Closed = closed; } }

static class Outlook
{
    [DllImport("ole32.dll")] static extern int CLSIDFromProgID([MarshalAs(UnmanagedType.LPWStr)] string progId, out Guid clsid);
    [DllImport("oleaut32.dll")] static extern int GetActiveObject(ref Guid clsid, IntPtr reserved, [MarshalAs(UnmanagedType.IUnknown)] out object obj);

    public static bool Installed => Type.GetTypeFromProgID("Outlook.Application") != null;

    /// <summary>The running Outlook, or null (the index never starts Outlook by itself).</summary>
    public static dynamic Running()
    {
        try
        {
            if (SendCheck.Closing) return null;   // you closed Outlook: let it go
            if (CLSIDFromProgID("Outlook.Application", out var clsid) != 0) return null;
            return GetActiveObject(ref clsid, IntPtr.Zero, out var o) == 0 ? o : null;
        }
        catch { return null; }
    }

    /// <summary>The running Outlook, or starts it (used when the user opens an email or a draft).</summary>
    public static dynamic Get()
    {
        var o = Running();
        if (o != null) return o;
        var t = Type.GetTypeFromProgID("Outlook.Application") ?? throw new InvalidOperationException("Outlook isn't installed on this PC");
        return Activator.CreateInstance(t);
    }

    /// <summary>Outlook was closed, restarted or crashed while Nova was reading it (the connection is gone).</summary>
    public static bool Gone(Exception e)
    {
        for (var x = e; x != null; x = x.InnerException)
            if ((uint)x.HResult is 0x800706BA or 0x800706BE or 0x80010108 or 0x80010012) return true;
        return false;
    }

    /// <summary>Outlook is busy (a dialog is open, or it is syncing) and refused the call for now.</summary>
    public static bool Busy(Exception e)
    {
        for (var x = e; x != null; x = x.InnerException)
            if ((uint)x.HResult is 0x80010001 or 0x8001010A) return true;
        return false;
    }

    public static void Release(object o)
    {
        try { if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); } catch { }
    }

    /// <summary>An email by its Outlook address. If its archive was renamed or moved (archive.pst → archive1.pst), Nova finds it in the
    /// archives open in Outlook — inside a .pst every email keeps its identity — and moves the whole archive in the index to the new file.</summary>
    public static dynamic Item(dynamic ns, string entry, string store)
    {
        // 📦 Moved by AutoArchive (found before): straight to its new place.
        var mv = MailIndex.MovedTo(entry);
        if (mv.Entry.Length > 0) try { return ns.GetItemFromID(mv.Entry, mv.Store); } catch { }
        try { return ns.GetItemFromID(entry, store); }
        catch (Exception first)
        {
            // The same email kept in another file of the index (AutoArchive moved it: Outlook gave it a new address).
            foreach (var (e2, s2) in MailIndex.CopiesOf(entry))
                try { var it = ns.GetItemFromID(e2, s2); MailIndex.SetMoved(entry, e2, s2); return it; } catch { }
            if (string.IsNullOrEmpty(store)) throw;
            var moved = MailIndex.MovedStore(store);
            if (moved.Length > 0) try { return ns.GetItemFromID(entry, moved); } catch { }
            if (Archives.Reopen(ns, store)) try { return ns.GetItemFromID(entry, store); } catch { }
            dynamic stores = null;
            try
            {
                stores = ns.Stores;
                int n = (int)stores.Count;
                for (int i = 1; i <= n; i++)
                {
                    dynamic st = null; string sid = "";
                    try { st = stores.Item(i); sid = Convert.ToString(st.StoreID) ?? ""; } catch { } finally { Release(st); }
                    if (sid.Length == 0 || sid == store || sid == moved) continue;
                    try
                    {
                        var it = ns.GetItemFromID(entry, sid);
                        var oldId = store; var newId = sid;
                        _ = Task.Run(() => { try { MailIndex.MoveStore(oldId, newId); } catch (Exception e) { Log.Warn("archives", "relink: " + e.Message); } });
                        return it;
                    }
                    catch { }
                }
            }
            catch { }
            finally { Release(stores); }
            // Last resort: Outlook changes an email's ID when it moves it into an archive, so the ID is gone.
            // Search every OPEN store/archive for the same email by subject + sent/received time, and re-link it.
            try { var byContent = FindByContent(ns, entry); if (byContent != null) return byContent; } catch (Exception ce) { Log.Warn("archives", "content find: " + ce.Message); }
            if (first.Message.Contains("cannot be found", StringComparison.OrdinalIgnoreCase) || first.Message.Contains("could not be found", StringComparison.OrdinalIgnoreCase))
                throw new MovedException();
            var m = Regex.Match(first.Message, @"[A-Za-z]:\\[^""]+?\.(pst|ost)", RegexOptions.IgnoreCase);
            if (m.Success)
                throw new InvalidOperationException($"This email was in “{Path.GetFileName(m.Value)}”, which was renamed or moved. Open the renamed archive in Outlook (File → Open & Export → Open Outlook Data File) or in Nova's 📂 Archive reader, then try again — Nova will link it by itself.", first);
            throw;
        }
    }

    /// <summary>
    /// An email moved into an archive gets a NEW Outlook ID, so the stored ID no longer resolves. Here we re-find it the way
    /// Outlook's own search does — by its subject, in every store/archive currently open — and match it to the saved email by
    /// its sent/received time (same email keeps the same time). On a match, we cache the new ID so next time is instant.
    /// </summary>
    static dynamic FindByContent(dynamic ns, string entry)
    {
        var row = MailIndex.ByEntry(entry);
        if (row == null) return null;
        string msgid = (row.Msgid ?? "").Trim();
        string subject = row.Subject ?? "";
        var want = row.Date;
        if (msgid.Length == 0 && string.IsNullOrWhiteSpace(subject)) return null;

        // 1) Everything already open in Outlook (your mailbox + the archives you have open).
        var hit = SearchOpenStores(ns, msgid, subject, want, entry);
        if (hit != null) return hit;

        // 2) Closed .pst archives Nova can discover (Documents\Outlook Files + next to your open archives):
        //    open each, search it, keep the one that has the email open so it can be saved/copied, close the rest.
        try
        {
            foreach (var a in Archives.Find())
            {
                if (a.Added || !File.Exists(a.Path)) continue;   // a.Added = already open/tracked → covered by step 1
                dynamic st = OpenPst(ns, a.Path);
                if (st == null) continue;
                string sid = ""; dynamic root = null;
                try { sid = Convert.ToString(st.StoreID) ?? ""; } catch { }
                try { root = st.GetRootFolder(); } catch { }
                var h2 = (root != null && sid.Length > 0) ? Scan(ns, root, 0, msgid, subject, want, entry, sid) : null;
                Release(root);
                if (h2 != null) { Log.Warn("archives", "found in closed archive, kept open: " + a.Path); Release(st); return h2; }
                try { dynamic r2 = st.GetRootFolder(); ns.RemoveStore(r2); Release(r2); } catch (Exception e) { Log.Warn("archives", "close after search: " + e.Message); }
                Release(st);
            }
        }
        catch (Exception e) { Log.Warn("archives", "closed-archive search: " + e.Message); }
        return null;
    }

    static dynamic SearchOpenStores(dynamic ns, string msgid, string subject, DateTime want, string oldEntry)
    {
        dynamic stores = null;
        try
        {
            stores = ns.Stores;
            int n = (int)stores.Count;
            for (int i = 1; i <= n; i++)
            {
                dynamic st = null, root = null; string sid = "";
                try
                {
                    st = stores.Item(i);
                    try { sid = Convert.ToString(st.StoreID) ?? ""; } catch { }
                    try { root = st.GetRootFolder(); } catch { }
                    if (root == null || sid.Length == 0) continue;
                    var hit = Scan(ns, root, 0, msgid, subject, want, oldEntry, sid);
                    if (hit != null) return hit;
                }
                catch { }
                finally { Release(root); Release(st); }
            }
        }
        catch { }
        finally { Release(stores); }
        return null;
    }

    /// <summary>Open a .pst and return its Store (left open); null if it could not be opened.</summary>
    static dynamic OpenPst(dynamic ns, string path)
    {
        try { ns.AddStore(path); } catch { return null; }
        dynamic stores = null;
        try
        {
            stores = ns.Stores;
            for (int i = 1; i <= (int)stores.Count; i++)
            {
                dynamic st = stores.Item(i);
                try { if (Outlook.S(() => st.FilePath).Equals(path, StringComparison.OrdinalIgnoreCase)) return st; } catch { }
                Release(st);
            }
        }
        catch { }
        finally { Release(stores); }
        return null;
    }

    /// <summary>In one store's folder tree: match by Message-ID first (exact), then by subject + sent/received time (±2 min).</summary>
    static dynamic Scan(dynamic ns, dynamic folder, int depth, string msgid, string subject, DateTime want, string oldEntry, string sid)
    {
        if (depth > 8) return null;
        if (msgid.Length > 0)
        {
            var e = TableFind(folder, "@SQL=\"urn:schemas:httpmail:messageid\" = '" + msgid.Replace("'", "''") + "'", want, false);
            if (e != null) return Relink(ns, oldEntry, e, sid);
        }
        if (!string.IsNullOrWhiteSpace(subject))
        {
            var e = TableFind(folder, "@SQL=\"urn:schemas:httpmail:subject\" = '" + subject.Replace("'", "''") + "'", want, true);
            if (e != null) return Relink(ns, oldEntry, e, sid);
        }
        dynamic subs = null;
        try
        {
            subs = folder.Folders; int c = (int)subs.Count;
            for (int j = 1; j <= c; j++)
            {
                dynamic s = null;
                try { s = subs.Item(j); var hit = Scan(ns, s, depth + 1, msgid, subject, want, oldEntry, sid); if (hit != null) return hit; }
                catch { }
                finally { if (s != null) Release(s); }
            }
        }
        catch { }
        finally { Release(subs); }
        return null;
    }

    static string TableFind(dynamic folder, string filter, DateTime want, bool checkTime)
    {
        try
        {
            dynamic t = folder.GetTable(filter); dynamic cols = t.Columns;
            cols.RemoveAll(); cols.Add("EntryID"); cols.Add("ReceivedTime"); cols.Add("SentOn");
            try
            {
                while (!(bool)t.EndOfTable)
                {
                    var arr = (object[,])t.GetArray(2000);
                    int r0 = arr.GetLowerBound(0), r1 = arr.GetUpperBound(0), k = arr.GetLowerBound(1);
                    for (int r = r0; r <= r1; r++)
                    {
                        var e = arr[r, k] as string; if (string.IsNullOrEmpty(e)) continue;
                        if (!checkTime || want == DateTime.MinValue) return e;
                        DateTime d = arr[r, k + 1] is DateTime dr ? dr : (arr[r, k + 2] is DateTime ds ? ds : DateTime.MinValue);
                        if (d != DateTime.MinValue && Math.Abs((d - want).TotalMinutes) <= 2) return e;
                    }
                }
            }
            finally { Release(t); }
        }
        catch { }
        return null;
    }

    static dynamic Relink(dynamic ns, string oldEntry, string e, string sid)
    {
        try { var it = ns.GetItemFromID(e, sid); try { MailIndex.SetMoved(oldEntry, e, sid); } catch { } return it; }
        catch { return null; }
    }

    public static string S(Func<object> f)
    {
        try { return Convert.ToString(f()) ?? ""; } catch { return ""; }
    }

    /// <summary>Outlook's own mark on a received email: 102 replied · 103 replied to all · 104 forwarded, with when. (0, null) when unknown.</summary>
    public static (int Verb, DateTime? When) LastVerb(dynamic ns, string entry, string store)
    {
        dynamic item = null;
        try
        {
            item = Item(ns, entry, store);
            dynamic pa = item.PropertyAccessor;
            int verb = 0; DateTime? when = null;
            try { verb = Convert.ToInt32(pa.GetProperty("http://schemas.microsoft.com/mapi/proptag/0x10810003")); } catch { }
            try { when = ((DateTime)pa.UTCToLocalTime(pa.GetProperty("http://schemas.microsoft.com/mapi/proptag/0x10820040"))); } catch { }
            Release(pa);
            return (verb, when);
        }
        catch { return (0, null); }
        finally { Release(item); }
    }

    /// <summary>Saves the email as an Outlook .msg file (with its attachments).</summary>
    public static void SaveMsg(string entry, string store, string path)
    {
        dynamic app = Get();
        dynamic ns = app.GetNamespace("MAPI");
        dynamic item = Item(ns, entry, store);
        try { item.SaveAs(path, 9); }   // olMSGUnicode
        finally { Release(item); Release(ns); }
    }

    public static void Open(string entry, string store)
    {
        // 📂 An email read directly from a .pst file: it opens in Nova's archive reader.
        if (entry != null && entry.StartsWith("pst:")) { Program.UiContext?.Post(_ => Screens.PstReader(entry), null); return; }
        using var step = UiWatch.Outlook("opening an email");
        dynamic app = Get();
        dynamic ns = app.GetNamespace("MAPI");
        // 📂 An archive Nova closed after indexing is opened again; a renamed archive is found (Item).
        dynamic item = Item(ns, entry, store);
        item.Display(false);
    }

    /// <summary>✉ A new email with these files attached, shown in Outlook.</summary>
    public static void NewWithAttachments(List<string> paths)
    {
        dynamic app = Running() ?? Activator.CreateInstance(Type.GetTypeFromProgID("Outlook.Application"));
        dynamic m = app.CreateItem(0);
        foreach (var p in paths) m.Attachments.Add(p);
        m.Display(false);
    }

    /// <summary>✍ Puts text into the email you are writing (at the cursor, or over the selected text) — the open draft with this subject.</summary>
    public static bool InsertIntoDraft(string subject, string text)
    {
        dynamic app = Running();
        if (app == null) return false;
        dynamic insps = app.Inspectors;
        int n = (int)insps.Count;
        for (int i = 1; i <= n; i++)
        {
            dynamic insp = insps.Item(i);
            try
            {
                dynamic it = insp.CurrentItem;
                bool sent = true; try { sent = (bool)it.Sent; } catch { }
                if (sent) continue;
                if (!string.IsNullOrEmpty(subject) && !string.Equals(S(() => it.Subject), subject, StringComparison.OrdinalIgnoreCase) && n > 1) continue;
                dynamic doc = insp.WordEditor;
                dynamic sel = doc.Windows(1).Selection;
                sel.TypeText(text);
                try { insp.Activate(); } catch { }
                return true;
            }
            catch { }
        }
        return false;
    }

    /// <summary>The text you highlighted in the open email (reading or reply window), or "".</summary>
    public static string SelectedText()
    {
        try
        {
            dynamic app = Running();
            if (app == null) return "";
            dynamic w = app.ActiveInspector();
            if (w == null) return "";
            dynamic doc = w.WordEditor;
            return ((string)doc.Application.Selection.Text ?? "").Trim();
        }
        catch { return ""; }
    }

    /// <summary>The email selected (or open) in Outlook right now — from the index when it is there, else read from Outlook.</summary>
    public static MailHit CurrentMail()
    {
        dynamic app = Running();
        if (app == null) throw new InvalidOperationException("Outlook is not open");
        dynamic item = null;
        try { dynamic w = app.ActiveWindow(); try { item = w.CurrentItem; } catch { item = null; } } catch { }
        if (item == null) { try { dynamic sel = app.ActiveExplorer().Selection; if ((int)sel.Count > 0) item = sel.Item(1); } catch { } }
        if (item == null) return null;
        string entry = S(() => item.EntryID), store = S(() => item.Parent.StoreID);
        var h = entry.Length > 0 ? MailIndex.ByEntry(entry) : null;
        if (h != null) { if (string.IsNullOrEmpty(h.StoreId)) h.StoreId = store; return h; }
        var atts = new List<string>();
        try { dynamic a = item.Attachments; int n = (int)a.Count; for (int i = 1; i <= n; i++) { dynamic x = a.Item(i); atts.Add(S(() => x.FileName)); } } catch { }
        DateTime date = DateTime.Now;
        try { date = (DateTime)item.ReceivedTime; } catch { try { date = (DateTime)item.SentOn; } catch { } }
        var from = S(() => item.SenderEmailAddress);
        bool draft = false;
        try { draft = !(bool)item.Sent; } catch { }
        if (draft)
            return new MailHit
            {
                Entry = entry, StoreId = store, Conv = S(() => item.ConversationID), Folder = "Draft", Subject = S(() => item.Subject),
                FromName = "You (draft)", FromAddr = "", To = S(() => item.To), Cc = S(() => item.CC), Body = S(() => item.Body),
                AttNames = string.Join(";", atts.Where(x => x.Length > 0)), Date = DateTime.Now, Sent = true, IsDraft = true
            };
        return new MailHit
        {
            Entry = entry, StoreId = store, Conv = S(() => item.ConversationID), Folder = S(() => item.Parent.Name), Subject = S(() => item.Subject),
            FromName = S(() => item.SenderName), FromAddr = from, To = S(() => item.To), Cc = S(() => item.CC), Body = S(() => item.Body),
            AttNames = string.Join(";", atts.Where(x => x.Length > 0)), Date = date, Sent = Me.IsMe(from)
        };
    }

    /// <summary>The whole text of an email (the index keeps a shorter copy).</summary>
    public static string FullBody(string entry, string store)
    {
        dynamic app = Get();
        dynamic ns = app.GetNamespace("MAPI");
        dynamic item = Item(ns, entry, store);
        try { var b = S(() => item.Body); return b.Length > 20000 ? b[..20000] : b; } finally { Release(item); Release(ns); }
    }

    /// <summary>Opens a reply in Outlook with the draft on top. Nothing is sent: the user checks and sends.
    /// Your signature and the earlier emails below stay exactly as Outlook made them; the AI's own closing is dropped when you have a signature.</summary>
    public static void Reply(string entry, string store, string draft, bool all)
    {
        dynamic app = Get();
        dynamic ns = app.GetNamespace("MAPI");
        dynamic item = Item(ns, entry, store);
        dynamic reply = all ? item.ReplyAll() : item.Reply();
        reply.Display(false);
        string existing = Convert.ToString(reply.HTMLBody) ?? "";
        if (Sig.HasSignature(existing)) draft = Sig.StripClosing(draft);
        var html = System.Net.WebUtility.HtmlEncode(draft ?? "").Replace("\r\n", "\n").Replace("\n", "<br>");
        var div = "<div style=\"font-family:Calibri,Arial,sans-serif;font-size:11pt\">" + html + "</div>";
        var m = Regex.Match(existing, "<body[^>]*>", RegexOptions.IgnoreCase);
        reply.HTMLBody = m.Success ? existing.Insert(m.Index + m.Length, div) : div + existing;
    }
}

/// <summary>The user's own name and addresses, so Nova knows when "I" was in To or Cc.</summary>
static class Me
{
    public static string Name = "";
    public static List<string> Addrs = new();

    public static string FirstName
    {
        get
        {
            var n = Name.Trim();
            if (n.Contains(',')) n = n[(n.IndexOf(',') + 1)..].Trim();   // "Hamrouni, Ahmed"
            var parts = n.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 ? parts[0] : "";
        }
    }

    public static bool IsMe(string addr) => !string.IsNullOrEmpty(addr) && Addrs.Any(a => a.Equals(addr, StringComparison.OrdinalIgnoreCase));
}

class MailHit
{
    public long Id;
    public string Entry, StoreId, Conv, Folder, FromName, FromAddr, To, Cc, ToAddr, CcAddr, Subject, Body, AttNames, Msgid;
    public bool Sent, Unread, IsDraft;   // IsDraft: the email you are writing now (not sent yet)
    public int Importance;
    public DateTime Date;
    /// <summary>needs · week · fyi · follow · "" (plain search)</summary>
    public string Status = "";
    public string Summary = "";
    public bool? NeedsReply;
    /// <summary>Outstanding lists: why Nova thinks it was probably answered already (shown in the grey section), or "".</summary>
    public string MaybeAnswered = "";
    /// <summary>Outstanding lists: how many earlier emails of the same conversation/topic are folded into this card.</summary>
    public int Earlier;
    /// <summary>✦ Prompts: the AI check's short reason for keeping this email.</summary>
    public string Why = "";

    public string NewPart => MailIndex.NewPart(Body ?? "");
    public string FirstLines(int n = 300) { var t = Regex.Replace(NewPart, @"\s+", " ").Trim(); return t.Length > n ? t[..n] + "…" : t; }
    public int DaysWaiting => Math.Max(0, (int)(DateTime.Now - Date).TotalDays);
}

class MailQuery
{
    public List<string> From = new(), To = new(), Cc = new(), Words = new();
    /// <summary>🧭 Agent: in To OR Cc (a name, an address or a domain such as gefinorproperties.com).</summary>
    public List<string> ToOrCc = new();
    /// <summary>🧭 Agent: any of these words (in addition to <see cref="Words"/>, which must all be there).</summary>
    public List<string> AnyWords = new();
    public string Phrase = "";
    public string MeIn;            // to · cc · any · null
    public DateTime? After, Before;
    public string Folder = "any";  // received · sent · any
    public bool? HasAttach, Unread;
    public bool Unanswered, FollowUp;
    public int Limit = 50;
    /// <summary>🧭 Highest Limit allowed (the agent's follow-up reads every email of 2–3 years: up to 20 000).</summary>
    public int Cap = 500;
    /// <summary>Only the first N characters of each body (0 = all) — for big lists.</summary>
    public int BodyChars = 0;
    /// <summary>🧭 Sent by me OR from any of these (names / addresses / domains) — e.g. my colleagues.</summary>
    public List<string> FromOrSent = new();
    /// <summary>📁 Project: "" = all, "?" = unsorted, else the project code (emails not sorted yet are kept while Nova sorts).</summary>
    public string Project = "";
    /// <summary>Only the emails of one mailbox / archive (e.g. "pst:…" for an archive read directly).</summary>
    public string Store = "";
    /// <summary>A phrase may have up to this many words in between ("fire hose cabinet" finds "fire hose reel cabinet").</summary>
    public int Near = 0;
}

/// <summary>
/// A private search index of the Outlook mail on this PC (and attachment text), so Ask Nova answers in about a second.
/// The database is encrypted (SQLCipher) with a key locked to this Windows account.
/// </summary>
static class MailIndex
{
    static Thread th;
    static readonly AutoResetEvent wake = new(false);
    static volatile bool stop;
    static readonly object InitLock = new();
    static bool inited, batteries;
    static readonly Dictionary<string, string> exCache = new(StringComparer.OrdinalIgnoreCase);

    public static volatile string Status = "Index not started yet";
    public static bool Fts { get; private set; } = true;
    public static bool Running => th != null;

    static string Dir => Store.IndexLocal ? Paths.MailIndexLocal : Paths.MailIndexDocs;
    internal static string DbPath => Path.Combine(Dir, "mail.db");
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Nova Enhance mail index");

    static string KeyHex()
    {
        var f = Path.Combine(Dir, "key.bin");
        byte[] key;
        if (File.Exists(f)) key = ProtectedData.Unprotect(File.ReadAllBytes(f), Entropy, DataProtectionScope.CurrentUser);
        else
        {
            key = RandomNumberGenerator.GetBytes(32);
            File.WriteAllBytes(f, ProtectedData.Protect(key, Entropy, DataProtectionScope.CurrentUser));
        }
        return Convert.ToHexString(key);
    }

    /// <summary>The same email kept in two places (archive1 and archive2, or an archive and the mailbox): same subject, minute and sender.</summary>
    public static string SameKey(MailHit h) =>
        System.Text.RegularExpressions.Regex.Replace((h.Subject ?? "").ToLowerInvariant(), @"\s+", " ").Trim() + "|" + h.Date.ToString("yyyyMMddHHmm") + "|" + (h.FromAddr ?? h.FromName ?? "").ToLowerInvariant() + "|" + (h.Sent ? "s" : "r");

    // ------------------------------------------------------------------ 📦 emails moved by AutoArchive (new address in Outlook)

    static bool movedTable;
    static void EnsureMoved(SqliteConnection c)
    {
        if (movedTable) return;
        using var cmd = c.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS moved(entry TEXT PRIMARY KEY, new_entry TEXT, new_store TEXT, at INTEGER)";
        cmd.ExecuteNonQuery();
        movedTable = true;
    }

    public static (string Entry, string Store) MovedTo(string entry)
    {
        try
        {
            using var c = Open(); EnsureMoved(c);
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT new_entry, new_store FROM moved WHERE entry=$e";
            cmd.Parameters.AddWithValue("$e", entry ?? "");
            using var r = cmd.ExecuteReader();
            if (r.Read()) return (r.IsDBNull(0) ? "" : r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1));
        }
        catch { }
        return ("", "");
    }

    /// <summary>new_entry "" = not found anywhere in Outlook (moved to a file that is not open, or deleted).</summary>
    public static void SetMoved(string entry, string newEntry, string newStore)
    {
        for (int attempt = 1; attempt <= 4; attempt++)
        try
        {
            using var c = Open(); EnsureMoved(c);
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO moved(entry,new_entry,new_store,at) VALUES($e,$n,$s,$t)";
            cmd.Parameters.AddWithValue("$e", entry); cmd.Parameters.AddWithValue("$n", newEntry ?? ""); cmd.Parameters.AddWithValue("$s", newStore ?? "");
            cmd.Parameters.AddWithValue("$t", DateTimeOffset.Now.ToUnixTimeMilliseconds());
            cmd.ExecuteNonQuery();
            return;
        }
        catch (Exception e) when (attempt < 4 && (e.Message.Contains("locked") || e.Message.Contains("busy"))) { Thread.Sleep(1500 * attempt); }
        catch (Exception e) { Log.Warn("moved emails", e.Message); return; }
    }

    /// <summary>The other copies of this email in the index (same subject, minute, sender and direction).</summary>
    public static List<(string Entry, string Store)> CopiesOf(string entry)
    {
        var res = new List<(string, string)>();
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"SELECT b.entry, b.store FROM mail a JOIN mail b ON b.subject=a.subject AND b.sent=a.sent AND lower(ifnull(b.from_addr,''))=lower(ifnull(a.from_addr,''))
                                AND abs(b.date-a.date) < 60000 AND b.entry<>a.entry WHERE a.entry=$e LIMIT 5";
            cmd.Parameters.AddWithValue("$e", entry ?? "");
            using var r = cmd.ExecuteReader();
            while (r.Read()) res.Add((r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1)));
        }
        catch { }
        return res;
    }

    /// <summary>📦 Once a night (outside working hours): the last 90 days of the mailbox are checked in Outlook; emails AutoArchive moved
    /// get their new address (from their copy in the index), so they open at once.</summary>
    public static void CheckMovedNightly()
    {
        var day = DateTime.Today.ToString("yyyy-MM-dd");
        if (Store.Str("win_moved_check", "") == day || Gentle.WorkingNow) return;
        Store.Set("win_moved_check", day);
        using var act = Activity.Begin("📦 moved emails check", "last 90 days");
        var rows = new List<(string Entry, string Store)>();
        using (var c = Open())
        {
            EnsureMoved(c);
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT entry, store FROM mail WHERE date > $d AND entry NOT LIKE 'pst:%' AND entry NOT IN (SELECT entry FROM moved)";
            cmd.Parameters.AddWithValue("$d", DateTimeOffset.Now.AddDays(-90).ToUnixTimeMilliseconds());
            using var r = cmd.ExecuteReader();
            while (r.Read()) rows.Add((r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1)));
        }
        int moved = 0, gone = 0, checkedN = 0;
        dynamic app = Outlook.Get();
        dynamic ns = app.GetNamespace("MAPI");
        try
        {
            foreach (var (e, s) in rows)
            {
                if (Gentle.WorkingNow) break;
                checkedN++;
                dynamic it = null;
                try { it = ns.GetItemFromID(e, s); continue; }
                catch
                {
                    var found = false;
                    foreach (var (e2, s2) in CopiesOf(e))
                        try { var x = ns.GetItemFromID(e2, s2); Outlook.Release(x); SetMoved(e, e2, s2); moved++; found = true; break; } catch { }
                    if (!found) { SetMoved(e, "", ""); gone++; }
                }
                finally { Outlook.Release(it); }
                Thread.Sleep(40);
            }
        }
        finally { Outlook.Release(ns); }
        act.Result = $"{checkedN:N0} checked · {moved} moved (linked to their new place) · {gone} not in Outlook any more";
    }

    /// <summary>Renamed / moved archives: old Outlook store address → new one.</summary>
    public static string MovedStore(string oldId)
    {
        try { var m = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(Store.Str("win_store_moved", "{}")); return m != null && m.TryGetValue(oldId, out var v) ? v : ""; }
        catch { return ""; }
    }

    /// <summary>Every email of a renamed / moved archive now points to its new file (one step, no re-indexing).</summary>
    public static void MoveStore(string oldId, string newId)
    {
        Dictionary<string, string> m;
        try { m = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(Store.Str("win_store_moved", "{}")) ?? new(); } catch { m = new(); }
        m[oldId] = newId;
        foreach (var k in m.Keys.ToList()) if (m[k] == oldId) m[k] = newId;
        Store.Set("win_store_moved", System.Text.Json.JsonSerializer.Serialize(m));
        int n;
        using (var c = Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "UPDATE mail SET store=$n WHERE store=$o";
            cmd.Parameters.AddWithValue("$n", newId); cmd.Parameters.AddWithValue("$o", oldId);
            n = cmd.ExecuteNonQuery();
        }
        Log.Warn("archives", $"🔗 a renamed / moved archive was found again in Outlook — {n:N0} emails linked to it");
    }

    public static SqliteConnection Open()
    {
        lock (InitLock)
        {
            if (!batteries) { SQLitePCL.Batteries_V2.Init(); batteries = true; }
        }
        var cs = new SqliteConnectionStringBuilder { DataSource = DbPath, Password = KeyHex(), Pooling = false, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        var c = new SqliteConnection(cs);
        c.Open();
        Exec(c, "PRAGMA busy_timeout=8000;");
        lock (InitLock)
        {
            if (!inited) { Init(c); inited = true; }
        }
        return c;
    }

    static void Exec(SqliteConnection c, string sql, params (string, object)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    static object Scalar(SqliteConnection c, string sql, params (string, object)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd.ExecuteScalar();
    }

    static void Init(SqliteConnection c)
    {
        Exec(c, "PRAGMA journal_mode=WAL;");
        Exec(c, @"CREATE TABLE IF NOT EXISTS mail(id INTEGER PRIMARY KEY, entry TEXT UNIQUE, store TEXT, conv TEXT, folder TEXT, sent INTEGER,
            date INTEGER, from_name TEXT, from_addr TEXT, to_list TEXT, cc_list TEXT, to_addr TEXT, cc_addr TEXT, subject TEXT, body TEXT,
            att_names TEXT, att_text TEXT, unread INTEGER, importance INTEGER, flagged INTEGER);");
        Exec(c, "CREATE INDEX IF NOT EXISTS mail_conv ON mail(conv, date);");
        Exec(c, "CREATE INDEX IF NOT EXISTS mail_date ON mail(date);");
        Exec(c, "CREATE TABLE IF NOT EXISTS state(k TEXT PRIMARY KEY, v TEXT);");
        // Which Outlook folder each email came from (for the folder list in Settings and leaving folders out).
        try { Exec(c, "ALTER TABLE mail ADD COLUMN fid TEXT;"); } catch { }
        Exec(c, "CREATE INDEX IF NOT EXISTS mail_fid ON mail(fid);");
        // 📨 The one id Outlook never changes, even when it archives or moves the email — used to re-find it exactly.
        try { Exec(c, "ALTER TABLE mail ADD COLUMN msgid TEXT;"); } catch { }
        Exec(c, "CREATE INDEX IF NOT EXISTS mail_msgid ON mail(msgid);");
        Exec(c, "CREATE TABLE IF NOT EXISTS folders(fid TEXT PRIMARY KEY, store TEXT, store_name TEXT, path TEXT, total INTEGER, seen INTEGER);");
        try
        {
            Exec(c, "CREATE VIRTUAL TABLE IF NOT EXISTS mail_fts USING fts5(subject, body, from_name, to_list, cc_list, att_names, att_text, content='mail', content_rowid='id', tokenize='unicode61 remove_diacritics 2');");
            Fts = true;
        }
        catch (Exception e) { Fts = false; Log.Write("Full-text search not available, using simple search: " + e.Message); }
        var n = Get(c, "me_name"); if (n != null) Me.Name = n;
        var a = Get(c, "me_addrs"); if (a != null) Me.Addrs = a.Split('|', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    static string Get(SqliteConnection c, string k) => Scalar(c, "SELECT v FROM state WHERE k=$k", ("$k", k)) as string;
    static void Put(SqliteConnection c, string k, string v) => Exec(c, "INSERT INTO state(k,v) VALUES($k,$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$k", k), ("$v", v));
    static long GetL(SqliteConnection c, string k, long def) => long.TryParse(Get(c, k), out var x) ? x : def;

    /// <summary>For the progress line: emails indexed, and emails in the folders Nova reads (left-out folders not counted).</summary>
    public static (long Done, long Total) Totals()
    {
        try
        {
            if (!File.Exists(DbPath)) return (0, 0);
            using var c = Open();
            var left = LeftOut();
            long done = 0, total = 0;
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT fid, COUNT(*) FROM mail GROUP BY fid";
                using var r = cmd.ExecuteReader();
                while (r.Read()) if (r.IsDBNull(0) || !left.Contains(r.GetString(0))) done += r.GetInt64(1);
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT fid, total FROM folders";
                using var r = cmd.ExecuteReader();
                while (r.Read()) if (!left.Contains(r.GetString(0)) && !r.IsDBNull(1)) total += r.GetInt64(1);
            }
            return (done, total);
        }
        catch { return (0, 0); }
    }

    public static long Count()
    {
        try { using var c = Open(); return Convert.ToInt64(Scalar(c, "SELECT COUNT(*) FROM mail")); } catch { return 0; }
    }

    // ================================================================== background indexer

    public static void Start()
    {
        if (th != null) return;
        stop = false;
        th = new Thread(() => Guard.Run("email index", Loop)) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Nova mail index" };
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
    }

    public static void Stop()
    {
        stop = true;
        wake.Set();
        try { th?.Join(5000); } catch { }
        th = null;
    }

    public static void Now() => wake.Set();

    static void Loop()
    {
        if (!stop) wake.WaitOne(TimeSpan.FromSeconds(10));
        while (!stop)
        {
            try
            {
                if (Store.EmailSource == "m365") Status = "Microsoft 365 connection comes in build 2 (needs IT approval) — choose \"Outlook on this PC\" or \"Both\"";
                else Pass();
            }
            catch (Exception e) when (e is OutlookPause || Outlook.Gone(e) || Outlook.Busy(e))
            {
                bool closed = e is OutlookPause op ? op.Closed : Outlook.Gone(e);
                Status = closed ? $"Outlook was closed at {DateTime.Now:HH:mm} — the index carries on by itself when Outlook is open"
                                : $"Outlook was busy at {DateTime.Now:HH:mm} — trying again in 2 minutes";
                Log.Warn("index", closed ? "Outlook was closed or restarted while the mail index was reading it — will continue later (nothing lost)" : "Outlook was busy — will try again");
                wake.WaitOne(TimeSpan.FromMinutes(2));
                continue;
            }
            catch (Exception e) { Status = "⚠ " + e.Message; Log.Error("index", e); }
            IndexProgress.PassEnded();
            // ⚡ Index now: the next pass starts at once until everything is in.
            wake.WaitOne(IndexProgress.Rushing && !(Complete && !Deferred) ? TimeSpan.FromSeconds(5) : TimeSpan.FromMinutes(10));
        }
    }

    /// <summary>Deletes the index and builds it again (e.g. after changing the search range).</summary>
    public static void Rebuild()
    {
        Stop();
        Store.SetBool("win_mail_complete", false);
        try
        {
            lock (InitLock) inited = false;
            foreach (var f in new[] { "mail.db", "mail.db-wal", "mail.db-shm" }) { var p = Path.Combine(Dir, f); if (File.Exists(p)) File.Delete(p); }
            Status = "Index deleted — building again";
        }
        catch (Exception e) { Status = "⚠ Could not delete the index: " + e.Message; }
        Start();
        Now();
    }

    /// <summary>Moves the index between Documents\Nova Enhance and this PC only.</summary>
    public static void Move(bool local)
    {
        Stop();
        var from = Dir;
        Store.IndexLocal = local;
        var to = Dir;
        try
        {
            if (!from.Equals(to, StringComparison.OrdinalIgnoreCase))
                foreach (var f in new[] { "mail.db", "mail.db-wal", "mail.db-shm", "key.bin" })
                {
                    var a = Path.Combine(from, f);
                    if (File.Exists(a)) File.Move(a, Path.Combine(to, f), true);
                }
            lock (InitLock) inited = false;
        }
        catch (Exception e) { Log.Error("index move", e); }
        Start();
    }

    static void Pass()
    {
        dynamic app = Outlook.Running();
        if (app == null)
        {
            Status = Outlook.Installed ? "Waiting for Outlook — open Outlook and the index updates by itself" : "Outlook isn't installed on this PC";
            return;
        }
        dynamic ns = null;
        try
        {
            ns = app.GetNamespace("MAPI");
            using var c = Open();
            LoadMe((object)ns, c);
            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in new[] { 3, 4, 16, 23 }) // deleted, outbox, drafts, junk
                try { skip.Add(Outlook.S(() => ns.GetDefaultFolder(id).EntryID)); } catch { }
            string sentId = "";
            try { sentId = Outlook.S(() => ns.GetDefaultFolder(5).EntryID); } catch { }
            skipIds = skip;
            var cutoff = Store.CutOff;
            Status = "Preparing the index — checking your mailboxes and archives…";
            // Emails from me filed in other folders count as sent (fixes rows indexed before build 19).
            foreach (var a in Me.Addrs) Exec(c, "UPDATE mail SET sent=1 WHERE sent=0 AND from_addr=$a COLLATE NOCASE", ("$a", a));
            if (Me.Name.Length > 0) Exec(c, "UPDATE mail SET sent=1 WHERE sent=0 AND from_name=$n COLLATE NOCASE", ("$n", Me.Name));
            doneThisPass = new(StringComparer.OrdinalIgnoreCase);
            Deferred = false;
            // 🔧 Sync + repair: “Update now”, and once a night outside working hours (the self-check against Outlook).
            var today = DateTime.Today.ToString("yyyy-MM-dd");
            bool nightly = !Gentle.WorkingNow && Store.Str("win_sync_day", "") != today;
            syncForced = syncAsked; syncThisPass = syncAsked || nightly; syncAsked = false;
            pendingGone = new(); sAdded = sMoved = sRemoved = sFolders = sHeld = 0;
            openStores = new(StringComparer.OrdinalIgnoreCase);
            if (syncThisPass) Status = "↻ Sync + repair — comparing every folder with Outlook…";
            folderOrder = 0;
            // Every store except public folders: your mailbox first, then shared mailboxes / Online Archive / Groups, then .pst archives.
            // ExchangeStoreType: 0 primary · 1 delegate/shared · 2 public folders · 3 not Exchange (.pst) · 4 additional mailbox
            // 📂 Archive files you added in Settings that are not open in Outlook: opened for this pass, closed again after (option B).
            var addedPst = Archives.OpenForIndex(ns);
            dynamic stores = ns.Stores;
            int n = (int)stores.Count;
            var order = new List<(int Index, int Rank)>();
            for (int i = 1; i <= n; i++)
            {
                int type = 0;
                try { dynamic st0 = stores.Item(i); try { type = (int)st0.ExchangeStoreType; } catch { } Outlook.Release(st0); } catch { }
                if (type == 2) continue;
                order.Add((i, type == 0 ? 0 : type == 3 ? 2 : 1));
            }
            foreach (var (i, _) in order.OrderBy(x => x.Rank).ThenBy(x => x.Index))
            {
                if (stop) break;
                dynamic st = stores.Item(i);
                try
                {
                    string storeId = Outlook.S(() => st.StoreID);
                    storeName = Outlook.S(() => st.DisplayName);
                    openStores.Add(storeId);
                    // Inbox and Sent Items first, so new mail and your replies are known early.
                    foreach (var which in new[] { 6, 5 })
                    {
                        if (stop) break;
                        dynamic df = null;
                        try { df = st.GetDefaultFolder(which); } catch { }
                        if (df == null) continue;
                        try { IndexOne(c, (object)df, Outlook.S(() => df.EntryID), Outlook.S(() => df.Name), Outlook.S(() => df.Name), storeId, which == 5 ? Outlook.S(() => df.EntryID) : sentId, cutoff); }
                        finally { Outlook.Release(df); }
                    }
                    dynamic root = st.GetRootFolder();
                    Walk(c, (object)root, storeId, sentId, skip, cutoff, 0);
                    Outlook.Release(root);
                }
                catch (OutlookPause) { throw; }
                catch (Exception e) when (Outlook.Gone(e) || Outlook.Busy(e)) { throw new OutlookPause(Outlook.Gone(e), e); }
                catch (Exception e) { Log.Error("index store", e); }
                finally { Outlook.Release(st); }
            }
            Outlook.Release(stores);
            if (!stop) FinishSync(c, (object)ns, nightly, today);
            Archives.CloseAfterIndex(ns, addedPst, !stop && !Deferred);
            if (!stop)
            {
                if (!Deferred) Store.SetBool("win_mail_complete", true);
                var count = Convert.ToInt64(Scalar(c, "SELECT COUNT(*) FROM mail"));
                Status = Deferred
                    ? $"✓ {count:N0} emails indexed · new mail is up to date · older mail continues after {Gentle.EndHour}:00 (gentle indexing)"
                    : $"✓ {count:N0} emails indexed · updated {DateTime.Now:HH:mm}";
            }
        }
        finally { Outlook.Release(ns); Outlook.Release(app); }
    }

    static void LoadMe(dynamic ns, SqliteConnection c)
    {
        try
        {
            var addrs = new List<string>();
            dynamic cu = ns.CurrentUser;
            var name = Outlook.S(() => cu.Name);
            try
            {
                dynamic ae = cu.AddressEntry;
                string a = Outlook.S(() => ae.Address);
                try { dynamic u = ae.GetExchangeUser(); if (u != null) { a = Outlook.S(() => u.PrimarySmtpAddress); Outlook.Release(u); } } catch { }
                if (a.Length > 0) addrs.Add(a);
                Outlook.Release(ae);
            }
            catch { }
            try
            {
                dynamic accs = ns.Accounts;
                for (int i = 1; i <= (int)accs.Count; i++)
                {
                    dynamic acc = accs.Item(i);
                    var s = Outlook.S(() => acc.SmtpAddress);
                    if (s.Length > 0 && !addrs.Contains(s, StringComparer.OrdinalIgnoreCase)) addrs.Add(s);
                    Outlook.Release(acc);
                }
            }
            catch { }
            if (name.Length > 0) { Me.Name = name; Put(c, "me_name", name); }
            if (addrs.Count > 0) { Me.Addrs = addrs; Put(c, "me_addrs", string.Join("|", addrs)); }
        }
        catch (Exception e) { Log.Error("me", e); }
    }

    static readonly string[] SkipNames = { "Sync Issues", "Conversation History", "RSS Feeds", "RSS Subscriptions", "Calendar", "Contacts", "Tasks", "Notes", "Journal", "Search Folders", "Finder", "Search Root" };

    /// <summary>Folders the user left out (Settings → Email & AI → Mailboxes and folders).</summary>
    public static HashSet<string> LeftOut()
    {
        try { return new HashSet<string>((JsonNode.Parse(Store.Str("win_mail_skip", "[]"))?.AsArray() ?? new JsonArray()).Select(x => x?.ToString() ?? ""), StringComparer.OrdinalIgnoreCase); }
        catch { return new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
    }

    public static void SetLeftOut(string fid, bool leftOut)
    {
        var s = LeftOut();
        if (leftOut) s.Add(fid); else s.Remove(fid);
        Store.Set("win_mail_skip", new JsonArray(s.Select(x => (JsonNode)x).ToArray()).ToJsonString());
    }

    /// <summary>Every mail folder Nova has seen, with Outlook's count and how many are in the index.</summary>
    /// <summary>Per mailbox / archive: emails indexed, emails in Outlook, oldest and newest date.</summary>
    static (DateTime At, List<(string, int, int, DateTime?, DateTime?)> V) statsCache;
    static readonly object statsLock = new();

    /// <summary>Shared by every progress row: counted at most every 10 s, by one reader at a time.</summary>
    /// <summary>
    /// 🔍 What Outlook itself holds in each mailbox / archive (not the index): every mail folder with its item count and newest date,
    /// next to what Nova indexed. Finds an archive that is open in Outlook but empty for Nova, or not readable. Designed by A.HAMROUNI
    /// </summary>
    /// <summary>🔎 One folder, Outlook against Nova (read only): counts, how many ids match, sample ids from both sides (the first
    /// characters only), whether Nova's ids still open an email in Outlook (and where it is now), and how many emails match by date.</summary>
    public static string FolderDiff(string folderName, string storeName = "")
    {
        var sb = new StringBuilder();
        dynamic app = Outlook.Running();
        if (app == null) return "⚠ Outlook is not running";
        dynamic ns = app.GetNamespace("MAPI");
        dynamic stores = ns.Stores;
        dynamic found = null; string storeId = "", path = "", stName = "";
        for (int i = 1; i <= (int)stores.Count && found == null; i++)
        {
            dynamic st = stores.Item(i);
            string nm = Outlook.S(() => st.DisplayName);
            if (storeName.Length > 0 && !nm.Contains(storeName, StringComparison.OrdinalIgnoreCase)) continue;
            int type = -1; try { type = (int)st.ExchangeStoreType; } catch { }
            if (storeName.Length == 0 && type != 0) continue;
            dynamic root = null; try { root = st.GetRootFolder(); } catch { }
            if (root == null) continue;
            dynamic Find(dynamic f, int depth, string p)
            {
                if (depth > 6) return null;
                dynamic subs = f.Folders;
                for (int j = 1; j <= (int)subs.Count; j++)
                {
                    dynamic s = subs.Item(j); string n = Outlook.S(() => s.Name);
                    if (n.Equals(folderName, StringComparison.OrdinalIgnoreCase)) { path = p + n; return s; }
                    var r = Find(s, depth + 1, p + n + " › "); if (r != null) return r;
                }
                return null;
            }
            found = Find(root, 0, "");
            if (found != null) { storeId = Outlook.S(() => st.StoreID); stName = nm; }
        }
        if (found == null) return $"⚠ No folder “{folderName}” found" + (storeName.Length > 0 ? " in " + storeName : " in your mailbox");
        string fid = Outlook.S(() => found.EntryID);
        sb.AppendLine($"🔎 {stName} › {path}");
        // Outlook: the same fast table read as Sync + repair
        var ol = new List<(string E, DateTime D)>(); int other = 0;
        dynamic t = found.GetTable(); dynamic cols = t.Columns;
        cols.RemoveAll(); cols.Add("EntryID"); cols.Add("MessageClass"); cols.Add("ReceivedTime");
        while (!(bool)t.EndOfTable)
        {
            var arr = (object[,])t.GetArray(5000);
            int r0 = arr.GetLowerBound(0), r1 = arr.GetUpperBound(0), k = arr.GetLowerBound(1);
            for (int r = r0; r <= r1; r++)
            {
                var e = arr[r, k] as string; var cls = arr[r, k + 1] as string ?? "";
                if (string.IsNullOrEmpty(e)) continue;
                if (!cls.StartsWith("IPM.Note", StringComparison.OrdinalIgnoreCase)) { other++; continue; }
                ol.Add((e, arr[r, k + 2] is DateTime d ? d : DateTime.MinValue));
            }
        }
        var nova = new List<(string E, long D)>();
        using (var c = Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT entry, date FROM mail WHERE fid=$f";
            cmd.Parameters.AddWithValue("$f", fid);
            using var rd = cmd.ExecuteReader();
            while (rd.Read()) if (!rd.IsDBNull(0)) nova.Add((rd.GetString(0), rd.IsDBNull(1) ? 0 : rd.GetInt64(1)));
        }
        var olSet = ol.Select(x => x.E).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var match = nova.Count(x => olSet.Contains(x.E));
        sb.AppendLine($"Outlook: {ol.Count:N0} emails (+{other:N0} other items) · Nova: {nova.Count:N0} rows for this folder · ids that match: {match:N0}");
        static string Id(string e) => $"{(e.Length > 28 ? e[..28] : e)}… ({e.Length} characters)";
        sb.AppendLine("Outlook's ids (fast list): " + string.Join(" | ", ol.Take(3).Select(x => Id(x.E))));
        sb.AppendLine("Nova's ids:               " + string.Join(" | ", nova.Take(3).Select(x => Id(x.E))));
        // the same emails with another id? match by received time (to the second)
        var olDates = ol.Select(x => Ms(x.D) / 1000).ToHashSet();
        var byDate = nova.Count(x => olDates.Contains(x.D / 1000));
        sb.AppendLine($"Nova rows whose date matches an Outlook email in this folder: {byDate:N0} of {nova.Count:N0}");
        // do Nova's ids still open an email? where is it now, and what id does Outlook give it today?
        foreach (var (e, _) in nova.Take(3))
        {
            dynamic it = null;
            try
            {
                it = ns.GetItemFromID(e, storeId);
                string now = Outlook.S(() => it.EntryID), where = ""; try { where = Outlook.S(() => it.Parent.Name); } catch { }
                sb.AppendLine($"· Nova id {Id(e)} → opens ✓ · now in “{where}” · {(now.Equals(e, StringComparison.OrdinalIgnoreCase) ? "same id" : "Outlook now calls it " + Id(now))} · in the fast list: {(olSet.Contains(now) ? "yes" : "no")}");
            }
            catch (Exception x) { sb.AppendLine($"· Nova id {Id(e)} → does not open ({x.Message.Split('\n')[0]})"); }
            finally { Outlook.Release(it); }
        }
        // and the other way: an Outlook email of the fast list, opened, then its id
        foreach (var (e, _) in ol.Take(2))
        {
            dynamic it = null;
            try { it = ns.GetItemFromID(e, storeId); string now = Outlook.S(() => it.EntryID); sb.AppendLine($"· Outlook id {Id(e)} → item id {(now.Equals(e, StringComparison.OrdinalIgnoreCase) ? "the same" : Id(now))}"); }
            catch (Exception x) { sb.AppendLine($"· Outlook id {Id(e)} → does not open ({x.Message.Split('\n')[0]})"); }
            finally { Outlook.Release(it); }
        }
        var novaDates = nova.Select(n => n.D / 1000).ToHashSet();
        var missing = ol.Count(x => !novaDates.Contains(Ms(x.D) / 1000));
        sb.AppendLine($"Outlook emails with no Nova row of the same date in this folder: {missing:N0}");
        Outlook.Release(found);
        return sb.ToString();
    }

    public static List<(string Store, string Kind, string File, int Folders, int Items, int Indexed, string Newest, string Problem, List<string> Lines)> StoreProbe(int maxFolders = 400)
    {
        var res = new List<(string, string, string, int, int, int, string, string, List<string>)>();
        dynamic app = Outlook.Running();
        if (app == null) return res;
        dynamic ns = null;
        var idx = StoreStats().ToDictionary(x => x.Store, x => x.Indexed, StringComparer.OrdinalIgnoreCase);
        try
        {
            ns = app.GetNamespace("MAPI");
            dynamic stores = ns.Stores;
            int n = (int)stores.Count;
            for (int i = 1; i <= n; i++)
            {
                dynamic st = stores.Item(i);
                string name = "", file = "", kind = "", problem = ""; int folders = 0, items = 0; DateTime newest = DateTime.MinValue;
                var lines = new List<string>();
                try
                {
                    name = Outlook.S(() => st.DisplayName);
                    try { file = Outlook.S(() => st.FilePath); } catch { }
                    int type = -1; try { type = (int)st.ExchangeStoreType; } catch { }
                    kind = type switch { 0 => "mailbox", 1 => "shared / delegate", 2 => "public folders", 3 => "pst / ost file", 4 => "additional mailbox (online archive?)", _ => "?" };
                    if (type == 2) { Outlook.Release(st); continue; }
                    dynamic root = null;
                    try { root = st.GetRootFolder(); } catch (Exception e) { problem = "cannot open: " + e.Message; }
                    if (root != null)
                    {
                        void Scan(dynamic f, int depth, string path)
                        {
                            if (depth > 6 || folders >= maxFolders) return;
                            string fn = Outlook.S(() => f.Name);
                            int t = -1; try { t = (int)f.DefaultItemType; } catch { }
                            if (t == 0 && depth > 0)
                            {
                                folders++;
                                int c = 0; try { c = (int)f.Items.Count; } catch (Exception e) { problem = $"“{fn}” items not readable: {e.Message}"; }
                                items += c;
                                if (c > 0)
                                {
                                    string last = "";
                                    try { dynamic its = f.Items; its.Sort("[ReceivedTime]", true); dynamic it = its.GetFirst(); if (it != null) { DateTime d = it.ReceivedTime; if (d > newest) newest = d; last = d.ToString("yyyy-MM-dd"); Outlook.Release(it); } Outlook.Release(its); } catch { }
                                    if (lines.Count < 25) lines.Add($"{path}{fn}: {c:N0}{(last.Length > 0 ? " · newest " + last : "")}");
                                }
                            }
                            dynamic subs = null;
                            try
                            {
                                subs = f.Folders; int k = (int)subs.Count;
                                for (int j = 1; j <= k && folders < maxFolders; j++) { dynamic s = subs.Item(j); try { Scan(s, depth + 1, depth == 0 ? "" : path + fn + " › "); } finally { Outlook.Release(s); } }
                            }
                            catch (Exception e) { problem = $"sub-folders of “{fn}” not readable: {e.Message}"; }
                            finally { Outlook.Release(subs); }
                        }
                        Scan(root, 0, "");
                        Outlook.Release(root);
                    }
                    idx.TryGetValue(name, out var ixd);
                    if (problem.Length == 0 && items > 0 && ixd == 0) problem = "⚠ has emails in Outlook but none in Nova's index";
                    if (problem.Length == 0 && items == 0 && file.Length > 0 && File.Exists(file) && new FileInfo(file).Length > 50_000_000) problem = $"⚠ the file is {new FileInfo(file).Length / 1_048_576:N0} MB but Outlook shows no emails (open it in Outlook and check it is connected)";
                    res.Add((name, kind, file, folders, items, ixd, newest == DateTime.MinValue ? "" : newest.ToString("yyyy-MM-dd"), problem, lines));
                }
                catch (Exception e) { res.Add((name, kind, file, folders, items, 0, "", "error: " + e.Message, lines)); }
                finally { Outlook.Release(st); }
            }
            Outlook.Release(stores);
        }
        finally { Outlook.Release(ns); Outlook.Release(app); }
        return res;
    }

    public static List<(string Store, int Indexed, int Total, DateTime? Oldest, DateTime? Newest)> StoreStats()
    {
        lock (statsLock)
        {
            if (statsCache.V != null && DateTime.Now - statsCache.At < TimeSpan.FromSeconds(10)) return statsCache.V;
            var v = StoreStatsNow();
            statsCache = (DateTime.Now, v);
            return v;
        }
    }

    static List<(string Store, int Indexed, int Total, DateTime? Oldest, DateTime? Newest)> StoreStatsNow()
    {
        var res = new List<(string, int, int, DateTime?, DateTime?)>();
        try
        {
            var folders = Folders();
            var span = new Dictionary<string, (long Min, long Max)>(StringComparer.OrdinalIgnoreCase);
            using (var c = Open())
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT fid, MIN(date), MAX(date) FROM mail WHERE fid IS NOT NULL GROUP BY fid";
                using var r = cmd.ExecuteReader();
                while (r.Read()) span[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2));
            }
            foreach (var g in folders.GroupBy(f => f.StoreName))
            {
                long mn = long.MaxValue, mx = 0;
                foreach (var f in g) if (span.TryGetValue(f.Fid, out var sp)) { mn = Math.Min(mn, sp.Min); mx = Math.Max(mx, sp.Max); }
                res.Add((g.Key.Length > 0 ? g.Key : "Mailbox", g.Sum(f => f.Indexed), g.Sum(f => Math.Max(f.Total, f.Indexed)),
                    mn == long.MaxValue ? null : DateTimeOffset.FromUnixTimeMilliseconds(mn).LocalDateTime, mx == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(mx).LocalDateTime));
            }
        }
        catch (Exception e) { Log.Warn("Mail index", "stats: " + e.Message); }
        return res;
    }

    static (DateTime At, string Text) oldest;
    /// <summary>"oldest 14 Feb 2016" — how far back the index goes (refreshed every minute).</summary>
    public static string OldestText
    {
        get
        {
            if (DateTime.Now - oldest.At < TimeSpan.FromMinutes(1)) return oldest.Text;
            var t = "";
            try
            {
                using var c = Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT MIN(date) FROM mail";
                var v = cmd.ExecuteScalar();
                if (v is long l && l > 0) t = "oldest " + DateTimeOffset.FromUnixTimeMilliseconds(l).LocalDateTime.ToString("dd MMM yyyy");
            }
            catch { }
            oldest = (DateTime.Now, t);
            return t;
        }
    }

    public static List<(string Fid, string StoreName, string Path, int Total, int Indexed)> Folders()
    {
        var res = new List<(string, string, string, int, int)>();
        try
        {
            using var c = Open();
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT fid, COUNT(*) FROM mail WHERE fid IS NOT NULL GROUP BY fid";
                using var r = cmd.ExecuteReader();
                while (r.Read()) counts[r.GetString(0)] = r.GetInt32(1);
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT fid, store_name, path, total FROM folders ORDER BY seen, store_name, path";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var fid = r.GetString(0);
                    // Emails moved or deleted in Outlook stay counted under their old folder: never show more indexed than the folder holds.
                    var total = r.IsDBNull(3) ? 0 : r.GetInt32(3);
                    var n = counts.TryGetValue(fid, out var cn) ? cn : 0;
                    res.Add((fid, r.IsDBNull(1) ? "" : r.GetString(1), r.IsDBNull(2) ? "" : r.GetString(2), total, total > 0 ? Math.Min(n, total) : n));
                }
            }
        }
        catch (Exception e) { Log.Error("folder list", e); }
        return res;
    }

    public static bool Deferred;
    public static bool Complete => Store.Bool("win_mail_complete", false);
    static HashSet<string> doneThisPass = new(StringComparer.OrdinalIgnoreCase);
    static string storeName = "";
    static int folderOrder;

    static void IndexOne(SqliteConnection c, dynamic folder, string id, string name, string path, string storeId, string sentId, DateTime cutoff)
    {
        if (!doneThisPass.Add(id)) return;
        Status = $"Checking {storeName} › {path}…";
        int total = 0;
        try { total = (int)folder.Items.Count; } catch { }
        // The % counts emails only (Outlook's count also holds meeting requests, read receipts, delivery reports…).
        long cnt = GetL(c, "cnt:" + id, -1), mc = GetL(c, "mc:" + id, -1);
        int itemsCount = total;
        if (cnt == total && mc >= 0) total = (int)mc;
        // Older rows (before build 19) get their folder id now; no rebuild needed.
        Exec(c, "UPDATE mail SET fid=$fid WHERE fid IS NULL AND store=$s AND folder=$f", ("$fid", id), ("$s", storeId), ("$f", name));
        Exec(c, "INSERT INTO folders(fid,store,store_name,path,total,seen) VALUES($fid,$s,$sn,$p,$t,$o) ON CONFLICT(fid) DO UPDATE SET store_name=$sn, path=$p, total=$t, seen=$o",
            ("$fid", id), ("$s", storeId), ("$sn", storeName), ("$p", path), ("$t", total), ("$o", folderOrder++));
        if (LeftOut().Contains(id)) return;
        bool sent = id.Equals(sentId, StringComparison.OrdinalIgnoreCase) || name.Contains("Sent", StringComparison.OrdinalIgnoreCase);
        // ⚡ Nothing changed in this folder since the last check (same count, completely read): skipped in a blink — the old
        // archives are no longer walked email by email every 10 minutes (that was the “Checking archive1 › Inbox…” wait).
        bool done = GetL(c, "end:" + id, 0) == 1 && GetL(c, "hi:" + id, 0) != 0;
        if (done && cnt == itemsCount && !syncThisPass) return;
        IndexFolder(c, (object)folder, id, name, storeId, sent, cutoff);
        if (stop || GetL(c, "end:" + id, 0) != 1) return;
        Status = $"↻ Comparing {storeName} › {path} with Outlook…";
        (int Mail, int Held)? r = SyncFolder(c, (object)folder, id, name, storeId, sent, cutoff);
        if (r is { } x)
        {
            sFolders++;
            if (x.Held == 0) { Put(c, "cnt:" + id, itemsCount.ToString()); Put(c, "mc:" + id, x.Mail.ToString()); }
            Exec(c, "UPDATE folders SET total=$t WHERE fid=$f", ("$t", x.Mail), ("$f", id));
        }
    }

    // ================================================================== 🔧 Sync + repair (Outlook ⇄ Nova, per folder)

    static volatile bool syncAsked;
    static bool syncThisPass, syncForced;
    static List<(long Id, string Entry)> pendingGone = new();
    static HashSet<string> openStores = new(StringComparer.OrdinalIgnoreCase), skipIds = new(StringComparer.OrdinalIgnoreCase);
    static int sAdded, sMoved, sRemoved, sFolders, sHeld;

    /// <summary>↻ Update + repair: the next pass compares every folder with Outlook — adds what is missing, follows emails you moved
    /// (archive ⇄ mailbox, folder to folder), removes what you deleted.</summary>
    /// <summary>You asked for it (↻ Update + repair): older mail is not held back for the evening during this pass.</summary>
    public static bool SyncForcedNow => syncForced;

    public static void SyncNow() { syncAsked = true; Status = "↻ Sync + repair asked — starting…"; wake.Set(); }

    /// <summary>The last sync + repair, for Settings (“✓ 22 Nov 18:40 · 3 added · 1 moved · 1 removed”).</summary>
    public static string LastSync => Store.Str("win_sync_last", "");

    static bool Exists(dynamic ns, string entry, string store)
    {
        if (string.IsNullOrEmpty(entry)) return false;
        foreach (var st in new[] { store, MovedStore(store ?? "") }.Where(x => !string.IsNullOrEmpty(x)).Distinct())
        {
            dynamic it = null;
            try { it = ns.GetItemFromID(entry, st); return true; }
            catch (Exception e) when (Outlook.Gone(e) || Outlook.Busy(e)) { throw new OutlookPause(Outlook.Gone(e), e); }
            catch { }
            finally { Outlook.Release(it); }
        }
        return false;
    }

    /// <summary>One folder: Outlook's list of emails (one fast table read) against Nova's rows. Missing → added (or re-linked when it is an
    /// email you moved from another mailbox / archive: it keeps its project); a row whose email left the folder → moved to its new folder,
    /// or removed at the end of the pass when Outlook has it nowhere. null = could not compare (nothing changed).</summary>
    static (int Mail, int Held)? SyncFolder(SqliteConnection c, dynamic folder, string fid, string fname, string storeId, bool sent, DateTime cutoff)
    {
        var ol = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        dynamic t = null;
        try
        {
            t = folder.GetTable();
            dynamic cols = t.Columns;
            cols.RemoveAll(); cols.Add("EntryID"); cols.Add("MessageClass"); cols.Add(sent ? "SentOn" : "ReceivedTime");
            Outlook.Release(cols);
            while (!(bool)t.EndOfTable)
            {
                if (stop) return null;
                var arr = (object[,])t.GetArray(5000);
                int r0 = arr.GetLowerBound(0), r1 = arr.GetUpperBound(0), k = arr.GetLowerBound(1);
                for (int r = r0; r <= r1; r++)
                {
                    var e = arr[r, k] as string; var cls = arr[r, k + 1] as string ?? "";
                    if (string.IsNullOrEmpty(e) || !cls.StartsWith("IPM.Note", StringComparison.OrdinalIgnoreCase)) continue;
                    if (arr[r, k + 2] is DateTime d && d >= cutoff) ol[e] = Ms(d);
                }
            }
        }
        catch (Exception e) when (Outlook.Gone(e) || Outlook.Busy(e)) { throw new OutlookPause(Outlook.Gone(e), e); }
        catch (Exception e) { Log.Warn("Sync + repair", $"“{fname}” ({storeName}): Outlook's list could not be read — {e.Message}"); return null; }
        finally { Outlook.Release(t); }

        var nova = new Dictionary<string, (long Id, long Date)>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id, entry, date FROM mail WHERE fid=$f";
            cmd.Parameters.AddWithValue("$f", fid);
            using var rd = cmd.ExecuteReader();
            while (rd.Read()) if (!rd.IsDBNull(1)) nova[rd.GetString(1)] = (rd.GetInt64(0), rd.IsDBNull(2) ? 0 : rd.GetInt64(2));
        }
        // Safety: Outlook's ids and Nova's do not match at all (another id format) → compare nothing rather than re-index everything.
        if (nova.Count >= 20 && ol.Count >= 20 && !nova.Keys.Any(ol.ContainsKey))
        {
            if (Store.Str("win_repairwarn_" + fname, "") != DateTime.Today.ToString("yyyyMMdd"))
            {
                Store.Set("win_repairwarn_" + fname, DateTime.Today.ToString("yyyyMMdd"));
                Log.Warn("Sync + repair", $"“{fname}” ({storeName}): Outlook's ids do not match Nova's — folder left as it is (shown once a day)");
            }
            return null;
        }
        dynamic ns = folder.Session;
        int held = 0, n = 0;
        try
        {
            // ➕ in Outlook, not in Nova (newest first)
            foreach (var (e, ms) in ol.Where(x => !nova.ContainsKey(x.Key)).OrderByDescending(x => x.Value).ToList())
            {
                if (stop) break;
                if (!syncForced && Gentle.HoldBacklog(DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime)) { held++; continue; }
                if (++n % 25 == 0) { Gentle.Pause(); Status = $"↻ {storeName} › {fname}: {n} to bring in…"; }
                // moved inside the same file: same id, another folder
                if (Scalar(c, "SELECT id FROM mail WHERE entry=$e", ("$e", e)) is { } same)
                {
                    Exec(c, "UPDATE mail SET fid=$f, folder=$fn, store=$s WHERE id=$id", ("$f", fid), ("$fn", fname), ("$s", storeId), ("$id", same));
                    sMoved++; continue;
                }
                dynamic it = null;
                try
                {
                    it = ns.GetItemFromID(e, storeId);
                    string subj = Outlook.S(() => it.Subject);
                    // moved from another mailbox / archive: its old row (same date and subject) points to an email Outlook no longer has
                    long relink = 0;
                    var cands = new List<(long Id, string Entry, string Store)>();
                    using (var cmd = c.CreateCommand())
                    {
                        cmd.CommandText = "SELECT id, entry, store FROM mail WHERE date BETWEEN $a AND $b AND subject=$s AND entry<>$e AND entry NOT LIKE 'pst:%' LIMIT 5";
                        cmd.Parameters.AddWithValue("$a", ms - 2000); cmd.Parameters.AddWithValue("$b", ms + 2000);
                        cmd.Parameters.AddWithValue("$s", subj); cmd.Parameters.AddWithValue("$e", e);
                        using var rd = cmd.ExecuteReader();
                        while (rd.Read()) cands.Add((rd.GetInt64(0), rd.GetString(1), rd.IsDBNull(2) ? "" : rd.GetString(2)));
                    }
                    foreach (var (oid, oe, os) in cands)
                        if (openStores.Contains(os) && !Exists(ns, oe, os)) { relink = oid; break; }
                    if (relink > 0)
                    {
                        Exec(c, "UPDATE mail SET entry=$e, store=$s, fid=$f, folder=$fn WHERE id=$id", ("$e", e), ("$s", storeId), ("$f", fid), ("$fn", fname), ("$id", relink));
                        sMoved++;
                    }
                    else { Insert(c, (object)it, e, storeId, fname, sent, ms, fid); sAdded++; }
                }
                catch (OutlookPause) { throw; }
                catch (Exception x) when (Outlook.Gone(x) || Outlook.Busy(x)) { throw new OutlookPause(Outlook.Gone(x), x); }
                catch (Exception x) { Log.Warn("Sync + repair", "one email could not be added: " + x.Message); }
                finally { Outlook.Release(it); }
            }
            // ➖ in Nova, not in this folder any more: moved elsewhere (follow it) or gone (removed at the end of the pass)
            var cutMs = Ms(cutoff);
            int checkedN = 0;
            foreach (var (e, (id, d)) in nova.Where(x => !ol.ContainsKey(x.Key) && x.Value.Date >= cutMs).ToList())
            {
                if (stop || ++checkedN > 3000) break;
                if (checkedN % 25 == 0) Gentle.Pause();
                dynamic it = null;
                try
                {
                    it = ns.GetItemFromID(e, storeId);
                    dynamic par = it.Parent;
                    string pid = Outlook.S(() => par.EntryID), pname = Outlook.S(() => par.Name);
                    Outlook.Release(par);
                    // deleted (in Deleted Items / Junk) = gone for Nova; moved to another folder = follow it
                    if (skipIds.Contains(pid) || SkipNames.Any(x => pname.StartsWith(x, StringComparison.OrdinalIgnoreCase))) { lock (pendingGone) pendingGone.Add((id, e)); }
                    else if (!pid.Equals(fid, StringComparison.OrdinalIgnoreCase)) { Exec(c, "UPDATE mail SET fid=$f, folder=$fn WHERE id=$id", ("$f", pid), ("$fn", pname), ("$id", id)); sMoved++; }
                }
                catch (Exception x) when (Outlook.Gone(x) || Outlook.Busy(x)) { throw new OutlookPause(Outlook.Gone(x), x); }
                catch { lock (pendingGone) pendingGone.Add((id, e)); }
                finally { Outlook.Release(it); }
            }
        }
        finally { Outlook.Release(ns); }
        sHeld += held;
        return (ol.Count, held);
    }

    /// <summary>One email out of the index (and out of the word search).</summary>
    static void Remove(SqliteConnection c, long id)
    {
        if (Fts)
            try
            {
                Exec(c, "INSERT INTO mail_fts(mail_fts,rowid,subject,body,from_name,to_list,cc_list,att_names,att_text) SELECT 'delete',id,subject,body,from_name,to_list,cc_list,att_names,att_text FROM mail WHERE id=$id", ("$id", id));
            }
            catch { }
        Exec(c, "DELETE FROM mail WHERE id=$id", ("$id", id));
    }

    /// <summary>End of a pass: rows whose email Outlook has nowhere (and that no other folder took over) are removed; once a night,
    /// 50 random emails are confirmed in Outlook too. The result goes to Activity and to Settings.</summary>
    static void FinishSync(SqliteConnection c, dynamic ns, bool nightly, string today)
    {
        foreach (var (id, e) in pendingGone)
            if (Scalar(c, "SELECT entry FROM mail WHERE id=$id", ("$id", id)) is string now && now.Equals(e, StringComparison.OrdinalIgnoreCase)) { Remove(c, id); sRemoved++; }
        string sample = "";
        if (syncThisPass)
        {
            int ok = 0, gone = 0;
            var rows = new List<(long Id, string Entry, string Store)>();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT id, entry, store FROM mail WHERE entry NOT LIKE 'pst:%' ORDER BY random() LIMIT 200";
                using var rd = cmd.ExecuteReader();
                while (rd.Read()) rows.Add((rd.GetInt64(0), rd.GetString(1), rd.IsDBNull(2) ? "" : rd.GetString(2)));
            }
            foreach (var (id, e, st) in rows.Where(r => openStores.Contains(r.Store)).Take(50))
                if (Exists(ns, e, st)) ok++; else { gone++; Remove(c, id); sRemoved++; }
            sample = $" · {ok + gone} random emails checked in Outlook: {ok} found" + (gone > 0 ? $", {gone} gone (removed)" : "");
        }
        if (syncThisPass || sAdded + sMoved + sRemoved > 0)
        {
            var line = $"✓ {DateTime.Now:dd MMM HH:mm} · {sFolders} folders compared with Outlook · {sAdded} added · {sMoved} moved · {sRemoved} removed" +
                       (sHeld > 0 ? $" · {sHeld} older ones after working hours" : "") + sample;
            Store.Set("win_sync_last", line);
            using var act = Activity.Begin(nightly && !syncForced ? "🔧 nightly check with Outlook" : "↻ sync + repair", "every folder vs Outlook");
            act.Result = line;
        }
        if (nightly && sHeld == 0) Store.Set("win_sync_day", today);
    }

    static void Walk(SqliteConnection c, dynamic folder, string storeId, string sentId, HashSet<string> skip, DateTime cutoff, int depth, string path = "")
    {
        if (stop || depth > 8) return;
        string id = Outlook.S(() => folder.EntryID);
        string name = Outlook.S(() => folder.Name);
        if (skip.Contains(id) || SkipNames.Any(s => name.StartsWith(s, StringComparison.OrdinalIgnoreCase))) return;
        var here = depth == 0 ? "" : (path.Length > 0 ? path + " › " : "") + name;
        int type = -1;
        try { type = (int)folder.DefaultItemType; } catch { }
        if (type == 0 && depth > 0)
        {
            try { IndexOne(c, (object)folder, id, name, here, storeId, sentId, cutoff); }
            catch (OutlookPause) { throw; }
            catch (Exception e) when (Outlook.Gone(e) || Outlook.Busy(e)) { throw new OutlookPause(Outlook.Gone(e), e); }
            catch (Exception e) { Log.Error("index folder " + name, e); }
        }
        dynamic subs = null;
        try
        {
            subs = folder.Folders;
            int n = (int)subs.Count;
            for (int i = 1; i <= n && !stop; i++)
            {
                dynamic f = subs.Item(i);
                try { Walk(c, (object)f, storeId, sentId, skip, cutoff, depth + 1, here); } finally { Outlook.Release(f); }
            }
        }
        catch (OutlookPause) { throw; }
        catch (Exception e) when (Outlook.Gone(e)) { throw new OutlookPause(true, e); }
        catch (Exception e) { Log.Warn("Mail index", $"sub-folders of “{Outlook.S(() => folder.Name)}” ({storeName}) not readable: {e.Message}"); }
        finally { Outlook.Release(subs); }
    }

    static long Ms(DateTime d) => TimeMs.Of(d);

    /// <summary>
    /// Newest first. "hi/lo" remember which date span of this folder is already complete, so later passes only add new mail
    /// and continue further back after an interruption.
    /// </summary>
    static void IndexFolder(SqliteConnection c, dynamic folder, string fid, string fname, string storeId, bool sent, DateTime cutoff)
    {
        dynamic items = folder.Items;
        try
        {
            if ((int)items.Count == 0) { Put(c, "end:" + fid, "1"); if (GetL(c, "hi:" + fid, 0) == 0) Put(c, "hi:" + fid, "1"); return; }
            items.Sort(sent ? "[SentOn]" : "[ReceivedTime]", true);
            long hi = GetL(c, "hi:" + fid, 0), lo = GetL(c, "lo:" + fid, long.MaxValue);
            // Read to the end once already: new mail is on top, gaps further down are found by Sync + repair — stop at the known span.
            bool endDone = GetL(c, "end:" + fid, 0) == 1, held = false;
            bool fresh = hi == 0;
            long oldHi = hi, newHi = hi;
            bool segDone = fresh;
            int batch = 0, errors = 0, seen = 0;
            var tx = c.BeginTransaction();
            dynamic it = items.GetFirst();
            while (it != null && !stop)
            {
                try
                {
                    int cls = 0;
                    try { cls = (int)it.Class; } catch { }
                    if (cls == 43)
                    {
                        DateTime d = sent ? (DateTime)it.SentOn : (DateTime)it.ReceivedTime;
                        if (d < cutoff) { Outlook.Release(it); it = null; break; }
                        long ms = Ms(d);
                        // Gentle indexing: in working hours only new mail (and the last 14 days); older mail waits for the evening.
                        if (ms <= oldHi && Gentle.HoldBacklog(d)) { Deferred = true; held = true; Outlook.Release(it); it = null; break; }
                        bool doIt;
                        if (fresh) { doIt = true; if (hi == 0) hi = ms; lo = ms; }
                        else if (ms > oldHi) { doIt = true; newHi = Math.Max(newHi, ms); }
                        else if (ms >= lo) { doIt = false; if (!segDone) { hi = newHi; segDone = true; } if (endDone) { Outlook.Release(it); it = null; break; } }
                        else { doIt = true; if (!segDone) { hi = newHi; segDone = true; } lo = ms; }
                        if (doIt)
                        {
                            string entry = Outlook.S(() => it.EntryID);
                            if (entry.Length > 0 && Scalar(c, "SELECT 1 FROM mail WHERE entry=$e", ("$e", entry)) == null)
                            {
                                Insert(c, (object)it, entry, storeId, fname, sent, ms, fid);
                                batch++;
                            }
                        }
                    }
                }
                catch (Exception e) when (Outlook.Gone(e) || Outlook.Busy(e)) { Outlook.Release(it); throw new OutlookPause(Outlook.Gone(e), e); }
                catch (Exception e) { if (errors++ < 3) Log.Error("index item", e); }
                Outlook.Release(it);
                if (batch >= 50)
                {
                    Put(c, "hi:" + fid, (segDone ? hi : oldHi).ToString());
                    if (lo != long.MaxValue) Put(c, "lo:" + fid, lo.ToString());
                    tx.Commit(); tx.Dispose(); tx = c.BeginTransaction(); batch = 0;
                    Status = $"Indexing {fname}… {Convert.ToInt64(Scalar(c, "SELECT COUNT(*) FROM mail")):N0} emails so far";
                }
                if (++seen % 25 == 0) Gentle.Pause();
                it = stop ? null : items.GetNext();
            }
            if (!stop && !segDone) hi = newHi;
            if (!stop && !held && errors < 50) Put(c, "end:" + fid, "1");
            Put(c, "hi:" + fid, hi.ToString());
            if (lo != long.MaxValue) Put(c, "lo:" + fid, lo.ToString());
            tx.Commit(); tx.Dispose();
        }
        finally { Outlook.Release(items); }
    }

    static string ExAddr(string raw, Func<object> addressEntry)
    {
        if (string.IsNullOrEmpty(raw) || !raw.StartsWith("/o=", StringComparison.OrdinalIgnoreCase)) return raw ?? "";
        lock (exCache) if (exCache.TryGetValue(raw, out var hit)) return hit;
        string smtp = raw;
        try
        {
            dynamic ae = addressEntry();
            dynamic u = ae?.GetExchangeUser();
            if (u != null) { smtp = Outlook.S(() => u.PrimarySmtpAddress); Outlook.Release(u); }
            Outlook.Release(ae);
        }
        catch { }
        if (string.IsNullOrEmpty(smtp)) smtp = raw;
        lock (exCache) exCache[raw] = smtp;
        return smtp;
    }

    static void Insert(SqliteConnection c, dynamic it, string entry, string storeId, string folder, bool sent, long ms, string fid)
    {
        string fromName = Outlook.S(() => it.SenderName);
        string fromAddr = ExAddr(Outlook.S(() => it.SenderEmailAddress), () => (object)it.Sender);
        // Sent by me = my address (or name) as the sender, in ANY folder: Sent Items › To Do, project folders, archives…
        if (!sent && (Me.IsMe(fromAddr) || (Me.Name.Length > 0 && fromName.Equals(Me.Name, StringComparison.OrdinalIgnoreCase)))) sent = true;
        var to = new List<string>(); var cc = new List<string>(); var toA = new List<string>(); var ccA = new List<string>();
        try
        {
            dynamic rs = it.Recipients;
            int n = (int)rs.Count;
            for (int i = 1; i <= n && i <= 60; i++)
            {
                dynamic r = rs.Item(i);
                try
                {
                    int type = (int)r.Type;
                    string name = Outlook.S(() => r.Name);
                    string addr = ExAddr(Outlook.S(() => r.Address), () => (object)r.AddressEntry);
                    if (type == 1) { to.Add(name); toA.Add(addr); }
                    else if (type == 2) { cc.Add(name); ccA.Add(addr); }
                }
                finally { Outlook.Release(r); }
            }
            Outlook.Release(rs);
        }
        catch { }
        string subject = Outlook.S(() => it.Subject);
        string body = Outlook.S(() => it.Body);
        if (body.Length > 40000) body = body[..40000];
        string conv = Outlook.S(() => it.ConversationID);
        string msgid = "";
        try { dynamic pa = it.PropertyAccessor; try { msgid = Convert.ToString(pa.GetProperty("http://schemas.microsoft.com/mapi/proptag/0x1035001F")) ?? ""; } catch { } Outlook.Release(pa); } catch { }
        bool unread = false; int imp = 1, flag = 0;
        try { unread = (bool)it.UnRead; } catch { }
        try { imp = (int)it.Importance; } catch { }
        try { flag = (int)it.FlagStatus; } catch { }
        var attNames = new List<string>();
        var attText = new StringBuilder();
        try
        {
            dynamic atts = it.Attachments;
            int n = (int)atts.Count;
            for (int i = 1; i <= n && i <= 20; i++)
            {
                dynamic a = atts.Item(i);
                try
                {
                    string name = Outlook.S(() => a.FileName);
                    if (name.Length == 0 || Regex.IsMatch(name, @"^image\d+\.(png|jpe?g|gif)$", RegexOptions.IgnoreCase)) continue;
                    attNames.Add(name);
                    if (!Store.IndexAttachments || attText.Length > 60000) continue;
                    var ext = Path.GetExtension(name).ToLowerInvariant();
                    if (ext is not (".pdf" or ".docx" or ".txt" or ".csv")) continue;
                    int size = 0, atype = 1;
                    try { size = (int)a.Size; } catch { }
                    try { atype = (int)a.Type; } catch { }
                    if (atype != 1 || size > 8_000_000) continue;
                    var tmp = Path.Combine(Paths.Cache, Guid.NewGuid().ToString("N") + ext);
                    try
                    {
                        a.SaveAsFile(tmp);
                        var t = DocText.Extract(tmp);
                        if (t.Length > 0) attText.Append(name).Append(": ").Append(t).Append('\n');
                    }
                    catch { }
                    finally { try { File.Delete(tmp); } catch { } }
                }
                finally { Outlook.Release(a); }
            }
            Outlook.Release(atts);
        }
        catch { }
        var at = attText.ToString();
        if (at.Length > 60000) at = at[..60000];

        Exec(c, @"INSERT OR IGNORE INTO mail(entry,store,conv,folder,sent,date,from_name,from_addr,to_list,cc_list,to_addr,cc_addr,subject,body,att_names,att_text,unread,importance,flagged,fid,msgid)
                  VALUES($e,$s,$cv,$f,$sent,$d,$fn,$fa,$to,$cc,$toa,$cca,$sub,$body,$an,$at,$u,$imp,$fl,$fid,$mid)",
            ("$e", entry), ("$s", storeId), ("$cv", conv), ("$f", folder), ("$sent", sent ? 1 : 0), ("$d", ms), ("$fid", fid),
            ("$fn", fromName), ("$fa", fromAddr), ("$to", string.Join("; ", to)), ("$cc", string.Join("; ", cc)),
            ("$toa", string.Join("; ", toA)), ("$cca", string.Join("; ", ccA)), ("$sub", subject), ("$body", body),
            ("$an", string.Join("; ", attNames)), ("$at", at), ("$u", unread ? 1 : 0), ("$imp", imp), ("$fl", flag), ("$mid", msgid));
        if (Fts)
        {
            var id = Scalar(c, "SELECT id FROM mail WHERE entry=$e", ("$e", entry));
            if (id != null)
                Exec(c, "INSERT INTO mail_fts(rowid,subject,body,from_name,to_list,cc_list,att_names,att_text) VALUES($id,$sub,$body,$fn,$to,$cc,$an,$at)",
                    ("$id", id), ("$sub", subject), ("$body", body), ("$fn", fromName), ("$to", string.Join("; ", to)), ("$cc", string.Join("; ", cc)),
                    ("$an", string.Join("; ", attNames)), ("$at", at));
        }
    }

    // ================================================================== 📂 emails read directly from .pst files (no Outlook)

    /// <summary>The index id of an Outlook email (empty when it is not indexed).</summary>
    public static long[] IdsOfEntry(string entry)
    {
        try { using var c = Open(); var v = Scalar(c, "SELECT id FROM mail WHERE entry=$e", ("$e", entry ?? "")); return v == null ? Array.Empty<long>() : new[] { Convert.ToInt64(v) }; }
        catch { return Array.Empty<long>(); }
    }

    public static bool HasEntry(SqliteConnection c, string entry) => Scalar(c, "SELECT 1 FROM mail WHERE entry=$e", ("$e", entry)) != null;

    /// <summary>The same email is already in Nova (same time and subject — e.g. from Outlook or another copy of the archive).</summary>
    public static bool HasSame(SqliteConnection c, DateTime date, string subject)
    {
        var ms = Ms(date);
        return Scalar(c, "SELECT 1 FROM mail WHERE date BETWEEN $a AND $b AND subject=$s LIMIT 1", ("$a", ms - 1000), ("$b", ms + 1000), ("$s", subject ?? "")) != null;
    }

    public static void UpsertFolder(SqliteConnection c, string fid, string store, string storeName, string path, int total, int seen) =>
        Exec(c, "INSERT INTO folders(fid,store,store_name,path,total,seen) VALUES($fid,$s,$sn,$p,$t,$o) ON CONFLICT(fid) DO UPDATE SET store_name=$sn, path=$p, total=$t, seen=$o",
            ("$fid", fid), ("$s", store), ("$sn", storeName), ("$p", path), ("$t", total), ("$o", seen));

    public static void InsertExternal(SqliteConnection c, string entry, string store, string conv, string folder, bool sent, DateTime date, string fromName, string fromAddr,
        string to, string cc, string toA, string ccA, string subject, string body, string attNames, string attText, string fid)
    {
        Exec(c, @"INSERT OR IGNORE INTO mail(entry,store,conv,folder,sent,date,from_name,from_addr,to_list,cc_list,to_addr,cc_addr,subject,body,att_names,att_text,unread,importance,flagged,fid)
                  VALUES($e,$s,$cv,$f,$sent,$d,$fn,$fa,$to,$cc,$toa,$cca,$sub,$body,$an,$at,0,1,0,$fid)",
            ("$e", entry), ("$s", store), ("$cv", conv), ("$f", folder), ("$sent", sent ? 1 : 0), ("$d", Ms(date)), ("$fid", fid),
            ("$fn", fromName), ("$fa", fromAddr), ("$to", to), ("$cc", cc), ("$toa", toA), ("$cca", ccA), ("$sub", subject), ("$body", body), ("$an", attNames), ("$at", attText));
        if (Fts)
        {
            var id = Scalar(c, "SELECT id FROM mail WHERE entry=$e", ("$e", entry));
            if (id != null)
                Exec(c, "INSERT INTO mail_fts(rowid,subject,body,from_name,to_list,cc_list,att_names,att_text) VALUES($id,$sub,$body,$fn,$to,$cc,$an,$at)",
                    ("$id", id), ("$sub", subject), ("$body", body), ("$fn", fromName), ("$to", to), ("$cc", cc), ("$an", attNames), ("$at", attText));
        }
    }

    /// <summary>For the start-up test: adds one email without Outlook.</summary>
    public static void InsertTest(string entry, string from, string to, string cc, string subject, string body, DateTime date, bool sent, string conv)
    {
        using var c = Open();
        Exec(c, @"INSERT OR IGNORE INTO mail(entry,store,conv,folder,sent,date,from_name,from_addr,to_list,cc_list,to_addr,cc_addr,subject,body,att_names,att_text,unread,importance,flagged)
                  VALUES($e,'test',$cv,'Inbox',$sent,$d,$fn,$fa,$to,$cc,$to,$cc,$sub,$body,'','',0,1,0)",
            ("$e", entry), ("$cv", conv), ("$sent", sent ? 1 : 0), ("$d", Ms(date)), ("$fn", from), ("$fa", from.ToLowerInvariant() + "@test.local"),
            ("$to", to), ("$cc", cc), ("$sub", subject), ("$body", body));
        if (Fts)
        {
            var id = Scalar(c, "SELECT id FROM mail WHERE entry=$e", ("$e", entry));
            Exec(c, "INSERT INTO mail_fts(rowid,subject,body,from_name,to_list,cc_list,att_names,att_text) VALUES($id,$sub,$body,$fn,$to,$cc,'','')",
                ("$id", id), ("$sub", subject), ("$body", body), ("$fn", from), ("$to", to), ("$cc", cc));
        }
    }

    // ================================================================== search

    public static string NewPart(string body)
    {
        if (string.IsNullOrEmpty(body)) return "";
        var m = Regex.Match(body, @"(^|\n)\s*(From:|De :|De:|من:|-----Original Message|_{10,}|On .{5,120} wrote:)", RegexOptions.IgnoreCase);
        return (m.Success && m.Index > 0 ? body[..m.Index] : body).Trim();
    }

    static string Fold(string s) => s.Replace("\"", "").Trim();

    static (List<string> Where, List<(string, object)> Ps) Build(MailQuery q)
    {
        var where = new List<string>();
        var ps = new List<(string, object)>();
        int pi = 0;
        string P(object v) { var n = "$p" + pi++; ps.Add((n, v)); return n; }

        string NameClause(List<string> names, string nameCol, string addrCol)
        {
            var ors = names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n =>
            {
                var like = "%" + Fold(n) + "%";
                return $"({nameCol} LIKE {P(like)} OR {addrCol} LIKE {P(like)})";
            }).ToList();
            return ors.Count == 0 ? null : "(" + string.Join(" OR ", ors) + ")";
        }

        string MeClause(string listCol, string addrCol)
        {
            var ors = new List<string>();
            foreach (var a in Me.Addrs) ors.Add($"{addrCol} LIKE {P("%" + a + "%")}");
            if (Me.Name.Length > 0) ors.Add($"{listCol} LIKE {P("%" + Me.Name + "%")}");
            return ors.Count == 0 ? null : "(" + string.Join(" OR ", ors) + ")";
        }

        if (NameClause(q.From, "m.from_name", "m.from_addr") is { } f) where.Add(f);
        if (q.FromOrSent.Count > 0 && NameClause(q.FromOrSent, "m.from_name", "m.from_addr") is { } fs) where.Add($"(m.sent=1 OR {fs})");
        if (NameClause(q.To, "m.to_list", "m.to_addr") is { } t) where.Add(t);
        if (NameClause(q.Cc, "m.cc_list", "m.cc_addr") is { } cc) where.Add(cc);
        if (q.ToOrCc.Count > 0 && NameClause(q.ToOrCc, "m.to_list", "m.to_addr") is { } toa && NameClause(q.ToOrCc, "m.cc_list", "m.cc_addr") is { } cca) where.Add($"({toa} OR {cca})");
        if (q.AnyWords.Count > 0)
        {
            var ors = q.AnyWords.Where(w => w.Trim().Length > 1).Select(w => { var l = "%" + w.Trim() + "%"; return $"(m.subject LIKE {P(l)} OR m.body LIKE {P(l)} OR m.att_names LIKE {P(l)})"; }).ToList();
            if (ors.Count > 0) where.Add("(" + string.Join(" OR ", ors) + ")");
        }
        switch (q.MeIn)
        {
            case "to": if (MeClause("m.to_list", "m.to_addr") is { } a) where.Add(a); break;
            case "cc": if (MeClause("m.cc_list", "m.cc_addr") is { } b) where.Add(b); break;
            case "any":
                var x = MeClause("m.to_list", "m.to_addr"); var y = MeClause("m.cc_list", "m.cc_addr");
                if (x != null && y != null) where.Add($"({x} OR {y})");
                break;
        }
        if (q.Folder == "received") where.Add("m.sent=0");
        if (q.Folder == "sent") where.Add("m.sent=1");
        if (q.After is DateTime af) where.Add($"m.date >= {P(Ms(af))}");
        if (q.Before is DateTime bf) where.Add($"m.date < {P(Ms(bf))}");
        if (q.HasAttach == true) where.Add("m.att_names <> ''");
        if (q.HasAttach == false) where.Add("m.att_names = ''");
        if (q.Unread == true) where.Add("m.unread=1");
        if (!string.IsNullOrEmpty(q.Store)) where.Add($"m.store={P(q.Store)}");
        if (!string.IsNullOrEmpty(q.Project))
        {
            try { MailProjects.Ensure(); } catch { }
            where.Add(q.Project == "?"
                ? "m.id NOT IN (SELECT id FROM mproj WHERE proj<>'')"
                : $"(m.id IN (SELECT id FROM mproj WHERE proj={P(q.Project)}) OR m.id NOT IN (SELECT id FROM mproj WHERE proj<>''))");   // + unsorted ones (checked by Fits)
        }

        // Symbols alone (“#”, “//”, “-”) are not words: in the full-text index they match nothing and emptied every search.
        var words = q.Words.Select(Fold).Where(w => w.Length > 0 && System.Text.RegularExpressions.Regex.IsMatch(w, @"[\p{L}\p{N}]")).ToList();
        var phrase = Fold(q.Phrase ?? "");
        if (words.Count > 0 || phrase.Length > 0)
        {
            if (Fts)
            {
                var parts = words.Select(w => "\"" + w + "\"*").ToList();
                if (phrase.Length > 0)
                {
                    var toks = System.Text.RegularExpressions.Regex.Split(phrase, @"[^\p{L}\p{N}]+").Where(t => t.Length > 0).ToList();
                    parts.Add(q.Near > 0 && toks.Count >= 2
                        ? "NEAR(" + string.Join(" ", toks.Select((t, i) => "\"" + t + "\"" + (i == toks.Count - 1 ? "*" : ""))) + ", " + q.Near + ")"
                        : "\"" + phrase + "\"");
                }
                where.Add($"m.id IN (SELECT rowid FROM mail_fts WHERE mail_fts MATCH {P(string.Join(" AND ", parts))})");
            }
            else
            {
                var ws = q.Near > 0 ? words.Concat(phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries)) : words.Append(phrase);
                foreach (var w in ws.Where(w => w.Length > 0))
                {
                    var like = P("%" + w + "%");
                    where.Add($"(m.subject LIKE {like} OR m.body LIKE {like} OR m.att_names LIKE {like} OR m.att_text LIKE {like} OR m.from_name LIKE {like})");
                }
            }
        }
        var leftOut = LeftOut();
        if (leftOut.Count > 0)
        {
            var ids = leftOut.Select(P).ToList();
            where.Add($"(m.fid IS NULL OR m.fid NOT IN ({string.Join(",", ids)}))");
        }
        if (q.Unanswered)
            where.Add("m.sent=0 AND NOT EXISTS (SELECT 1 FROM mail s WHERE s.sent=1 AND s.conv=m.conv AND m.conv<>'' AND s.date>m.date)");
        if (q.FollowUp)
            where.Add("m.sent=1 AND NOT EXISTS (SELECT 1 FROM mail r WHERE r.sent=0 AND r.conv=m.conv AND m.conv<>'' AND r.date>m.date)");

        return (where, ps);
    }

    /// <summary>✦ AI search: every matching email (id and date only — fast), so old emails are scored too, not just the newest.</summary>
    public static List<(long Id, long Date)> SearchIds(MailQuery q, int max = 20000)
    {
        var (where, ps) = Build(q);
        var res = new List<(long, long)>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT m.id, m.date FROM mail m" + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "") + $" ORDER BY m.date DESC LIMIT {Math.Clamp(max, 1, 200000)}";
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        while (r.Read()) res.Add((r.GetInt64(0), r.GetInt64(1)));
        return res;
    }

    /// <summary>How many emails match, counted up to <paramref name="cap"/> (fast: no sorting).</summary>
    public static int CountIds(MailQuery q, int cap)
    {
        var (where, ps) = Build(q);
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM (SELECT 1 FROM mail m" + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "") + $" LIMIT {cap})";
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>📋 Submittal log: every email whose subject (or attachment names) match one of these LIKE patterns, between two dates, with the start of the body.</summary>
    public static List<MailHit> SubmittalsLike(IEnumerable<string> subjectLikes, IEnumerable<string> attLikes, DateTime after, DateTime before, int max = 80000, int bodyChars = 6000)
    {
        var list = new List<MailHit>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        var ors = new List<string>();
        int i = 0;
        foreach (var l in subjectLikes.Distinct()) { ors.Add($"m.subject LIKE $s{i}"); cmd.Parameters.AddWithValue("$s" + i, l); i++; }
        foreach (var l in attLikes.Distinct()) { ors.Add($"m.att_names LIKE $s{i}"); cmd.Parameters.AddWithValue("$s" + i, l); i++; }
        if (ors.Count == 0) return list;
        cmd.CommandText = $"SELECT m.id,m.entry,m.store,m.conv,m.folder,m.sent,m.date,m.from_name,m.from_addr,m.to_list,m.cc_list,m.to_addr,m.cc_addr,m.subject,substr(m.body,1,{Math.Clamp(bodyChars, 200, 20000)}),m.att_names,m.unread,m.importance FROM mail m " +
                          $"WHERE ({string.Join(" OR ", ors)}) AND m.date >= $a AND m.date <= $b ORDER BY m.date LIMIT {Math.Clamp(max, 1, 300000)}";
        cmd.Parameters.AddWithValue("$a", TimeMs.Of(after));
        cmd.Parameters.AddWithValue("$b", TimeMs.Of(before));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string Str(int k) => r.IsDBNull(k) ? "" : r.GetString(k);
            list.Add(new MailHit
            {
                Id = r.GetInt64(0), Entry = Str(1), StoreId = Str(2), Conv = Str(3), Folder = Str(4), Sent = r.GetInt64(5) == 1,
                Date = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(6)).LocalDateTime,
                FromName = Str(7), FromAddr = Str(8), To = Str(9), Cc = Str(10), ToAddr = Str(11), CcAddr = Str(12),
                Subject = Str(13), Body = Str(14), AttNames = Str(15), Unread = r.GetInt64(16) == 1, Importance = (int)r.GetInt64(17)
            });
        }
        return list.GroupBy(h => (h.Subject, h.Date, h.FromAddr)).Select(g => g.First()).ToList();
    }

    /// <summary>📋 Submittal log: every email whose subject holds one of these document types (e.g. “-WIR-”), between two dates, with the start of the body.</summary>
    public static List<MailHit> Submittals(IEnumerable<string> types, DateTime after, DateTime before, int max = 60000, int bodyChars = 6000)
    {
        var list = new List<MailHit>();
        var ts = types.Select(t => System.Text.RegularExpressions.Regex.Replace(t ?? "", @"[^A-Za-z]", "").ToUpperInvariant()).Where(t => t.Length is >= 2 and <= 6).Distinct().ToList();
        if (ts.Count == 0) return list;
        using var c = Open();
        using var cmd = c.CreateCommand();
        var ors = new List<string>();
        for (int i = 0; i < ts.Count; i++) { ors.Add($"m.subject LIKE $t{i}"); cmd.Parameters.AddWithValue("$t" + i, "%-" + ts[i] + "-%"); }
        cmd.CommandText = $"SELECT m.id,m.entry,m.store,m.conv,m.folder,m.sent,m.date,m.from_name,m.from_addr,m.to_list,m.cc_list,m.to_addr,m.cc_addr,m.subject,substr(m.body,1,{Math.Clamp(bodyChars, 200, 20000)}),m.att_names,m.unread,m.importance FROM mail m " +
                          $"WHERE ({string.Join(" OR ", ors)}) AND m.date >= $a AND m.date <= $b ORDER BY m.date LIMIT {Math.Clamp(max, 1, 200000)}";
        cmd.Parameters.AddWithValue("$a", TimeMs.Of(after));
        cmd.Parameters.AddWithValue("$b", TimeMs.Of(before));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string Str(int i) => r.IsDBNull(i) ? "" : r.GetString(i);
            list.Add(new MailHit
            {
                Id = r.GetInt64(0), Entry = Str(1), StoreId = Str(2), Conv = Str(3), Folder = Str(4), Sent = r.GetInt64(5) == 1,
                Date = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(6)).LocalDateTime,
                FromName = Str(7), FromAddr = Str(8), To = Str(9), Cc = Str(10), ToAddr = Str(11), CcAddr = Str(12),
                Subject = Str(13), Body = Str(14), AttNames = Str(15), Unread = r.GetInt64(16) == 1, Importance = (int)r.GetInt64(17)
            });
        }
        return list.GroupBy(h => (h.Subject, h.Date, h.FromAddr)).Select(g => g.First()).ToList();
    }

    public static List<MailHit> Search(MailQuery q)
    {
        var (where, ps) = Build(q);
        var body = q.BodyChars > 0 ? $"substr(m.body,1,{q.BodyChars})" : "m.body";
        var sql = $"SELECT m.id,m.entry,m.store,m.conv,m.folder,m.sent,m.date,m.from_name,m.from_addr,m.to_list,m.cc_list,m.to_addr,m.cc_addr,m.subject,{body},m.att_names,m.unread,m.importance FROM mail m"
                  + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "")
                  + $" ORDER BY m.date DESC LIMIT {Math.Clamp(q.Limit, 1, Math.Clamp(q.Cap, 1, 20000))}";
        var list = new List<MailHit>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string Str(int i) => r.IsDBNull(i) ? "" : r.GetString(i);
            list.Add(new MailHit
            {
                Id = r.GetInt64(0), Entry = Str(1), StoreId = Str(2), Conv = Str(3), Folder = Str(4), Sent = r.GetInt64(5) == 1,
                Date = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(6)).LocalDateTime,
                FromName = Str(7), FromAddr = Str(8), To = Str(9), Cc = Str(10), ToAddr = Str(11), CcAddr = Str(12),
                Subject = Str(13), Body = Str(14), AttNames = Str(15), Unread = r.GetInt64(16) == 1, Importance = (int)r.GetInt64(17)
            });
        }
        // The same email can sit in two folders (e.g. moved copies): keep one per subject+date+sender.
        return list.GroupBy(h => (h.Subject, h.Date, h.FromAddr)).Select(g => g.First()).ToList();
    }

    /// <summary>Emails I sent after a date (subject, people, start of the text) — to find answers given outside the conversation.</summary>
    /// <summary>One email from the index by its Outlook id (null when it is not indexed).</summary>
    public static MailHit ByEntry(string entry)
    {
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id,entry,store,conv,folder,sent,date,from_name,from_addr,to_list,cc_list,to_addr,cc_addr,subject,body,att_names,unread,importance,msgid FROM mail WHERE entry=$e LIMIT 1";
            cmd.Parameters.AddWithValue("$e", entry ?? "");
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            string Str(int i) => r.IsDBNull(i) ? "" : r.GetString(i);
            return new MailHit
            {
                Id = r.GetInt64(0), Entry = Str(1), StoreId = Str(2), Conv = Str(3), Folder = Str(4), Sent = r.GetInt64(5) == 1,
                Date = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(6)).LocalDateTime,
                FromName = Str(7), FromAddr = Str(8), To = Str(9), Cc = Str(10), ToAddr = Str(11), CcAddr = Str(12),
                Subject = Str(13), Body = Str(14), AttNames = Str(15), Unread = r.GetInt64(16) == 1, Importance = (int)r.GetInt64(17), Msgid = Str(18)
            };
        }
        catch { return null; }
    }

    /// <summary>Emails by their index id (meaning search results).</summary>
    /// <summary>Which of these Outlook EntryIDs Nova's index has.</summary>
    public static HashSet<string> KnownEntries(List<string> entries)
    {
        var res = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (entries.Count == 0) return res;
        try
        {
            using var c = Open();
            foreach (var chunk in entries.Chunk(200))
            {
                using var cmd = c.CreateCommand();
                var ps = chunk.Select((e, i) => { cmd.Parameters.AddWithValue("$e" + i, e); return "$e" + i; });
                cmd.CommandText = $"SELECT entry FROM mail WHERE entry IN ({string.Join(",", ps)})";
                using var r = cmd.ExecuteReader();
                while (r.Read()) res.Add(r.GetString(0));
            }
        }
        catch (Exception e) { Log.Warn("Mail index", "known: " + e.Message); }
        return res;
    }

    public static List<MailHit> ByEntries(List<string> entries)
    {
        var ids = new List<long>();
        try
        {
            using var c = Open();
            foreach (var e in entries) if (Scalar(c, "SELECT id FROM mail WHERE entry=$e", ("$e", e)) is { } v) ids.Add(Convert.ToInt64(v));
        }
        catch (Exception e) { Log.Warn("Mail index", "by entries: " + e.Message); }
        return ByIds(ids, 500, 2000);
    }

    /// <summary>🔧 The folder is read completely again on the next pass (only missing emails are added; nothing is deleted).</summary>
    public static int ForgetWatermarks(string pathLike)
    {
        int n = 0;
        using var c = Open();
        var fids = new List<string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT fid FROM folders WHERE path LIKE $p OR store_name LIKE $p";
            cmd.Parameters.AddWithValue("$p", "%" + pathLike + "%");
            using var r = cmd.ExecuteReader();
            while (r.Read()) fids.Add(r.GetString(0));
        }
        foreach (var f in fids) { Exec(c, "DELETE FROM state WHERE k=$a OR k=$b", ("$a", "hi:" + f), ("$b", "lo:" + f)); n++; }
        Store.SetBool("win_mail_complete", false);
        return n;
    }

    public static List<MailHit> ByIds(IEnumerable<long> ids, int max = 500, int bodyChars = 0)
    {
        var list = ids.Distinct().Take(max).ToList();
        var res = new List<MailHit>();
        if (list.Count == 0) return res;
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT id,entry,store,conv,folder,sent,date,from_name,from_addr,to_list,cc_list,to_addr,cc_addr,subject,{(bodyChars > 0 ? $"substr(body,1,{bodyChars})" : "body")},att_names,unread,importance FROM mail WHERE id IN ({string.Join(",", list)})";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string Str(int i) => r.IsDBNull(i) ? "" : r.GetString(i);
                res.Add(new MailHit
                {
                    Id = r.GetInt64(0), Entry = Str(1), StoreId = Str(2), Conv = Str(3), Folder = Str(4), Sent = r.GetInt64(5) == 1,
                    Date = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(6)).LocalDateTime,
                    FromName = Str(7), FromAddr = Str(8), To = Str(9), Cc = Str(10), ToAddr = Str(11), CcAddr = Str(12),
                    Subject = Str(13), Body = Str(14), AttNames = Str(15), Unread = r.GetInt64(16) == 1, Importance = (int)r.GetInt64(17)
                });
            }
        }
        catch (Exception e) { Log.Warn("Mail index", "by ids: " + e.Message); }
        var order = list.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
        return res.OrderBy(h => order.TryGetValue(h.Id, out var i) ? i : 0).ToList();
    }

    /// <summary>How many indexed emails have this text in the subject (for matching project folders with your emails).</summary>
    public static long CountSubject(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || !File.Exists(DbPath)) return 0;
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM mail WHERE subject LIKE $s";
            cmd.Parameters.AddWithValue("$s", "%" + text + "%");
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
        catch { return 0; }
    }

    /// <summary>The emails of one Outlook conversation, newest first.</summary>
    public static List<MailHit> ByConv(string conv, int limit)
    {
        var res = new List<MailHit>();
        if (string.IsNullOrEmpty(conv)) return res;
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT entry FROM mail WHERE conv=$c ORDER BY date DESC LIMIT $n";
        cmd.Parameters.AddWithValue("$c", conv); cmd.Parameters.AddWithValue("$n", limit);
        var entries = new List<string>();
        using (var r = cmd.ExecuteReader()) while (r.Read()) entries.Add(r.GetString(0));
        foreach (var e in entries) { var h = ByEntry(e); if (h != null) res.Add(h); }
        return res;
    }

    public static List<MailHit> SentAfter(DateTime after, int limit = 5000)
    {
        var list = new List<MailHit>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT conv,date,subject,to_addr,cc_addr,to_list,cc_list,substr(body,1,4000) FROM mail WHERE sent=1 AND date >= $d ORDER BY date DESC LIMIT $n";
        cmd.Parameters.AddWithValue("$d", Ms(after));
        cmd.Parameters.AddWithValue("$n", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string Str(int i) => r.IsDBNull(i) ? "" : r.GetString(i);
            list.Add(new MailHit
            {
                Sent = true, Conv = Str(0), Date = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1)).LocalDateTime, Subject = Str(2),
                ToAddr = Str(3), CcAddr = Str(4), To = Str(5), Cc = Str(6), Body = Str(7)
            });
        }
        return list;
    }

    /// <summary>Names of the people in your recent emails — the spell checker never marks them.</summary>
    public static List<string> KnownNames(int limit)
    {
        var res = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(DbPath)) return res.ToList();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT from_name,to_list,cc_list FROM mail ORDER BY date DESC LIMIT $n";
        cmd.Parameters.AddWithValue("$n", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            for (int i = 0; i < 3; i++)
                if (!r.IsDBNull(i)) foreach (var n in r.GetString(i).Split(';', StringSplitOptions.RemoveEmptyEntries)) res.Add(n.Trim());
        return res.ToList();
    }
}

/// <summary>Plain text from PDF, Word (.docx) and text attachments, for the search index only.</summary>
static class DocText
{
    public static string Extract(string path)
    {
        try
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            string t = ext switch
            {
                ".pdf" => Pdf(path),
                ".docx" => Docx(path),
                ".txt" or ".csv" => File.ReadAllText(path),
                _ => ""
            };
            t = Regex.Replace(t, @"[ \t]+", " ");
            return t.Length > 40000 ? t[..40000] : t;
        }
        catch { return ""; }
    }

    static string Pdf(string path)
    {
        var sb = new StringBuilder();
        using var doc = UglyToad.PdfPig.PdfDocument.Open(path);
        int n = 0;
        foreach (var page in doc.GetPages())
        {
            sb.Append(page.Text).Append('\n');
            if (++n >= 60 || sb.Length > 40000) break;
        }
        return sb.ToString();
    }

    static string Docx(string path)
    {
        using var z = ZipFile.OpenRead(path);
        var e = z.GetEntry("word/document.xml");
        if (e == null) return "";
        using var s = new StreamReader(e.Open());
        var xml = s.ReadToEnd();
        xml = Regex.Replace(xml, "</w:p>", "\n");
        xml = Regex.Replace(xml, "<[^>]+>", "");
        return System.Net.WebUtility.HtmlDecode(xml);
    }
}


/// <summary>The email is not in Outlook where Nova indexed it (AutoArchive moved it to a file that is not open, or it was deleted).</summary>
class MovedException : Exception
{
    public MovedException() : base("📦 This email was moved or deleted in Outlook (e.g. by AutoArchive) — showing the copy kept by Nova. Open the archive file it went to in Outlook to open it there.") { }
}
