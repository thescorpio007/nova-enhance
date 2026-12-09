using System.IO.Compression;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace NovaEnhance;

/// <summary>Exact phrase · all words · any word, with optional match case and whole word.</summary>
class Matcher
{
    public readonly string Query, Mode;
    readonly List<Regex> rxs = new();
    public readonly List<string> Tokens;

    /// <summary>Wildcards or regular expression: no full-text shortcut, every piece is checked.</summary>
    public bool Special => Mode is "wildcard" or "regex";

    public Matcher(string q, string mode, bool matchCase, bool wholeWord)
    {
        Mode = mode;
        Query = mode == "regex" ? (q ?? "").Trim() : (q ?? "").Trim().Trim('"');
        var opts = RegexOptions.CultureInvariant | (matchCase ? RegexOptions.None : RegexOptions.IgnoreCase);
        string Wrap(string core) => wholeWord ? $@"(?<![\p{{L}}\p{{N}}]){core}(?![\p{{L}}\p{{N}}])" : core;
        string Flex(string s) => Regex.Replace(Regex.Escape(s), @"(\\ |\\s|\\t)+", @"\s+");
        Tokens = Regex.Matches(Query, @"[\p{L}\p{N}]+").Select(m => m.Value).ToList();
        if (mode == "regex")
        {
            try { rxs.Add(new Regex(Query, opts, TimeSpan.FromSeconds(2))); }
            catch (ArgumentException e) { throw new ArgumentException("This regular expression is not valid: " + e.Message); }
            return;
        }
        if (mode == "wildcard")
        {
            var wc = Regex.Escape(Query).Replace(@"\*", @"\S*?").Replace(@"\?", @"\S");
            wc = Regex.Replace(wc, @"(\\ |\\s|\\t)+", @"\s+");
            rxs.Add(new Regex(Wrap(wc), opts));
            return;
        }
        if (mode == "phrase" || Query.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 1)
            rxs.Add(new Regex(Wrap(Flex(Query)), opts));
        else
            foreach (var w in Query.Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct())
                rxs.Add(new Regex(Wrap(Regex.Escape(w)), opts));
    }

    /// <summary>The places in the text that match, or none.</summary>
    public List<(int Index, int Length)> Find(string text)
    {
        var res = new List<(int, int)>();
        if (string.IsNullOrEmpty(text) || Query.Length == 0) return res;
        if (Mode == "all" && rxs.Count > 1)
        {
            foreach (var r in rxs) { var m = r.Match(text); if (!m.Success) return new(); }
        }
        foreach (var r in rxs)
            try { foreach (Match m in r.Matches(text)) { if (m.Length > 0) res.Add((m.Index, m.Length)); if (res.Count > 50) break; } }
            catch (RegexMatchTimeoutException) { }
        return res.OrderBy(x => x.Item1).ToList();
    }

    /// <summary>Full-text query used to pick candidate pieces quickly; the regex then decides.</summary>
    public string Fts()
    {
        if (Tokens.Count == 0 || Special) return null;
        var q = Tokens.Select(t => "\"" + t + "\"").ToList();
        if (Mode == "phrase") return "\"" + string.Join(" ", Tokens) + "\"";
        return string.Join(Mode == "any" ? " OR " : " AND ", q);
    }
}

class FileHit
{
    public bool NameHit;   // 📄 the file NAME matched the query (like Explorer) — shown first and labelled
    public string Path, Root, Kind;
    /// <summary>Google Drive file: "id|mimeType" (opened in the browser).</summary>
    public string Remote;
    public long Size, Mtime;
    public List<PieceHit> Pieces = new();
    public int Hits => Pieces.Sum(p => Math.Max(1, p.Matches?.Count ?? 1));
    public string Name => System.IO.Path.GetFileName(Path);
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";
}

class PieceHit
{
    public string Loc, Goto, Text;
    public List<(int Index, int Length)> Matches;
}

/// <summary>
/// Remembered folders: the text of their files is kept in an encrypted index (Documents\Nova Enhance\Folder Index),
/// so the next search in the same folder is instant and only new or changed files are read again.
/// </summary>
static class FolderIndex
{
    static readonly object InitLock = new();
    static bool inited, batteries;
    public static bool Fts { get; private set; } = true;
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Nova Enhance folder index");

    public static bool Local { get => Store.Bool("win_fs_local", false); set => Store.SetBool("win_fs_local", value); }
    public static int MaxMb { get => Math.Max(1, Store.Int("win_fs_maxmb", 200)); set => Store.SetInt("win_fs_maxmb", value); }
    public static bool Menu { get => Store.Bool("win_fs_menu", true); set => Store.SetBool("win_fs_menu", value); }

    static string Dir
    {
        get
        {
            var p = Local
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nova Enhance", "Folder Index")
                : Path.Combine(Paths.Root, "Folder Index");
            Directory.CreateDirectory(p);
            return p;
        }
    }

    public static string DirPath => Dir;

    static string KeyHex()
    {
        var f = Path.Combine(Dir, "key.bin");
        byte[] key;
        if (File.Exists(f)) key = ProtectedData.Unprotect(File.ReadAllBytes(f), Entropy, DataProtectionScope.CurrentUser);
        else { key = RandomNumberGenerator.GetBytes(32); File.WriteAllBytes(f, ProtectedData.Protect(key, Entropy, DataProtectionScope.CurrentUser)); }
        return Convert.ToHexString(key);
    }

    /// <summary>A file the folder index has seen, found by its name (newest first) — e.g. the PDF open in a viewer.</summary>
    public static string FindByName(string fileName)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT path FROM files WHERE (remote IS NULL OR remote='') AND path LIKE $p ORDER BY mtime DESC LIMIT 10";
        cmd.Parameters.AddWithValue("$p", "%\\" + fileName);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var p = r.GetString(0);
            if (Path.GetFileName(p).Equals(fileName, StringComparison.OrdinalIgnoreCase) && File.Exists(p)) return p;
        }
        return null;
    }

    public static SqliteConnection Open()
    {
        lock (InitLock) { if (!batteries) { SQLitePCL.Batteries_V2.Init(); batteries = true; } }
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(Dir, "folders.db"), Password = KeyHex(), Pooling = false }.ToString());
        c.Open();
        Exec(c, "PRAGMA busy_timeout=8000;");
        lock (InitLock)
        {
            if (!inited)
            {
                Exec(c, "PRAGMA journal_mode=WAL;");
                Exec(c, "CREATE TABLE IF NOT EXISTS files(id INTEGER PRIMARY KEY, path TEXT UNIQUE, size INTEGER, mtime INTEGER, kind TEXT, note TEXT);");
                try { Exec(c, "ALTER TABLE files ADD COLUMN remote TEXT;"); } catch { }
                Exec(c, "CREATE TABLE IF NOT EXISTS vision(path TEXT, page INTEGER, PRIMARY KEY(path, page));");
                Exec(c, "CREATE TABLE IF NOT EXISTS segs(id INTEGER PRIMARY KEY, file_id INTEGER, loc TEXT, go TEXT, text TEXT);");
                Exec(c, "CREATE INDEX IF NOT EXISTS segs_file ON segs(file_id);");
                Exec(c, "CREATE TABLE IF NOT EXISTS roots(path TEXT PRIMARY KEY, last INTEGER, files INTEGER);");
                // 🗄 the shared layers of the Nova index (every feature reads them first and saves back what it worked out)
                Exec(c, "CREATE TABLE IF NOT EXISTS labels(path TEXT PRIMARY KEY, size INTEGER, mtime INTEGER, ver TEXT, j TEXT);");
                Exec(c, "CREATE TABLE IF NOT EXISTS evid(path TEXT PRIMARY KEY, size INTEGER, mtime INTEGER, stamps TEXT, pages INTEGER, at INTEGER);");
                Exec(c, "CREATE TABLE IF NOT EXISTS vendors(id INTEGER PRIMARY KEY, project TEXT, path TEXT, page INTEGER, division TEXT, product TEXT, row TEXT);");
                Exec(c, "CREATE INDEX IF NOT EXISTS vendors_path ON vendors(path);");
                Exec(c, "CREATE TABLE IF NOT EXISTS vendsrc(path TEXT PRIMARY KEY, size INTEGER, mtime INTEGER, rows INTEGER);");
                Exec(c, "CREATE TABLE IF NOT EXISTS links(a TEXT, b TEXT, kind TEXT, note TEXT, at INTEGER, PRIMARY KEY(a, b, kind));");
                Exec(c, "CREATE INDEX IF NOT EXISTS links_b ON links(b);");
                Exec(c, "CREATE TABLE IF NOT EXISTS creg(project TEXT, path TEXT, j TEXT, PRIMARY KEY(project, path));");
                Exec(c, "CREATE TABLE IF NOT EXISTS cregmeta(project TEXT PRIMARY KEY, built INTEGER, files INTEGER, eyes TEXT);");
                // 📇 the file-name catalogue (every project file name) and the skip list live in this SAME shared DB, so they
                // are created — and re-created on a rebuild — together with the tables above. (Projects.Db() also ensures them,
                // but if the DB is deleted and rebuilt its one-time flag would not re-run, which caused "no such table: pnames".)
                Exec(c, "CREATE TABLE IF NOT EXISTS pnames(path TEXT PRIMARY KEY, root TEXT, name TEXT, ext TEXT, size INTEGER, mtime INTEGER, seen INTEGER);");
                Exec(c, "CREATE INDEX IF NOT EXISTS pnames_root ON pnames(root);");
                Exec(c, "CREATE INDEX IF NOT EXISTS pnames_name ON pnames(name);");
                Exec(c, "CREATE TABLE IF NOT EXISTS pskip(path TEXT PRIMARY KEY, why TEXT, at INTEGER);");
                try
                {
                    Exec(c, "CREATE VIRTUAL TABLE IF NOT EXISTS segs_fts USING fts5(text, content='segs', content_rowid='id', tokenize='unicode61 remove_diacritics 2');");
                    Fts = true;
                }
                catch { Fts = false; }
                inited = true;
            }
        }
        return c;
    }

    internal static void Exec(SqliteConnection c, string sql, params (string, object)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    internal static object Scalar(SqliteConnection c, string sql, params (string, object)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd.ExecuteScalar();
    }

    public static List<(string Path, DateTime Last, long Files)> Roots()
    {
        var res = new List<(string, DateTime, long)>();
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT path,last,files FROM roots ORDER BY last DESC";
            using var r = cmd.ExecuteReader();
            while (r.Read()) res.Add((r.GetString(0), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1)).LocalDateTime, r.GetInt64(2)));
        }
        catch (Exception e) { Log.Error("folder roots", e); }
        return res;
    }

    internal static string Prefix(string root) => root.TrimEnd('\\') + "\\";

    /// <summary>Forgets a folder: its files leave the index (unless another remembered folder holds them).</summary>
    /// <summary>Forgets one file so the next search reads it again (e.g. after turning OCR on).</summary>
    public static void ForgetFile(string path)
    {
        using var c = Open();
        var id = Scalar(c, "SELECT id FROM files WHERE path=$p", ("$p", path));
        if (id != null) DeleteFile(c, Convert.ToInt64(id));
    }

    public static void Forget(string root)
    {
        using var c = Open();
        var pre = Prefix(root);
        var others = Roots().Select(r => r.Path).Where(p => !p.Equals(root, StringComparison.OrdinalIgnoreCase)).Select(Prefix).ToList();
        using var tx = BeginWait(c, CancellationToken.None);
        var ids = new List<(long, string)>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id,path FROM files WHERE lower(substr(path,1,$n))=lower($p)";
            cmd.Parameters.AddWithValue("$n", pre.Length); cmd.Parameters.AddWithValue("$p", pre);
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add((r.GetInt64(0), r.GetString(1)));
        }
        foreach (var (id, path) in ids)
            if (!others.Any(o => path.StartsWith(o, StringComparison.OrdinalIgnoreCase))) DeleteFile(c, id);
        Exec(c, "DELETE FROM roots WHERE path=$p", ("$p", root));
        tx.Commit();
    }

    public static void ForgetAll()
    {
        lock (InitLock) inited = false;
        foreach (var f in new[] { "folders.db", "folders.db-wal", "folders.db-shm" })
            try { var p = Path.Combine(Dir, f); if (File.Exists(p)) File.Delete(p); } catch (Exception e) { Log.Error("forget all", e); }
    }

    public static long SizeMb()
    {
        try { return Directory.GetFiles(Dir, "folders.db*").Sum(f => new FileInfo(f).Length) / (1024 * 1024); } catch { return 0; }
    }

    /// <summary>
    /// The text of a file when ANY Nova feature has read it already and it hasn't changed since (one shared store for
    /// Search inside a folder, Ask AI, Ask about this email, Nova Chat, the PDF panel and attachments). null = not read yet.
    /// </summary>
    public static List<Seg> Known(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return null;
            using var c = Open();
            var id = Scalar(c, "SELECT id FROM files WHERE path=$p AND size=$s AND mtime=$m", ("$p", path), ("$s", fi.Length), ("$m", Ms(fi.LastWriteTime)));
            if (id == null) return null;
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT loc,go,text FROM segs WHERE file_id=$f ORDER BY id";
            cmd.Parameters.AddWithValue("$f", Convert.ToInt64(id));
            var res = new List<Seg>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) res.Add(new Seg(r.IsDBNull(0) ? "" : r.GetString(0), r.IsDBNull(2) ? "" : r.GetString(2), r.IsDBNull(1) ? "" : r.GetString(1)));
            return res;
        }
        catch { return null; }
    }

    /// <summary>The first words Nova read in a file (its title, page 1) — no disk access, only the index. "" when never read.</summary>
    public static string FirstText(string path, int chars = 1500)
    {
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT s.text FROM segs s JOIN files f ON f.id=s.file_id WHERE f.path=$p ORDER BY s.id LIMIT 4";
            cmd.Parameters.AddWithValue("$p", path);
            var sb = new System.Text.StringBuilder();
            using var r = cmd.ExecuteReader();
            while (r.Read() && sb.Length < chars) if (!r.IsDBNull(0)) sb.Append(r.GetString(0)).Append('\n');
            return sb.Length > chars ? sb.ToString(0, chars) : sb.ToString();
        }
        catch { return ""; }
    }

    /// <summary>The files under these folders Nova has already read inside (paths), from the index only.</summary>
    public static HashSet<string> ReadPaths(IEnumerable<string> roots)
    {
        var res = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var c = Open();
            foreach (var root in roots)
            {
                var pre = Prefix(NormalRoot(root));
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT path FROM files WHERE lower(substr(path,1,$n))=lower($p)";
                cmd.Parameters.AddWithValue("$n", pre.Length); cmd.Parameters.AddWithValue("$p", pre);
                using var r = cmd.ExecuteReader();
                while (r.Read()) res.Add(r.GetString(0));
            }
        }
        catch { }
        return res;
    }

    /// <summary>Keeps what a feature read from a file, for every other feature (and for Search inside a folder, which then skips it).</summary>
    public static void Remember(string path, List<Seg> segs) => Remember(path, segs, "read on demand");

    /// <summary>⚡ Quick pass: the file's text layer + its first scanned pages; the rest is read when you open it or ask about it.</summary>
    public const string QuickNote = "quick";
    public static bool IsQuick(string path)
    {
        try { using var c = Open(); return (Scalar(c, "SELECT note FROM files WHERE path=$p", ("$p", path)) as string ?? "").StartsWith(QuickNote); }
        catch { return false; }
    }

    /// <summary>
    /// 🛠 One-time repair: server files that were saved as "read, no text" because the server drive was not connected at that moment
    /// are forgotten, so they are read again (only server files with no text at all).
    /// </summary>
    public static int ForgetEmptyNetwork(Func<string, bool> isNetwork)
    {
        int n = 0;
        try
        {
            using var c = Open();
            var ids = new List<(long, string)>();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT f.id, f.path FROM files f WHERE NOT EXISTS (SELECT 1 FROM segs s WHERE s.file_id=f.id)";
                using var r = cmd.ExecuteReader();
                while (r.Read()) ids.Add((r.GetInt64(0), r.GetString(1)));
            }
            using var tx = BeginWait(c, CancellationToken.None);
            foreach (var (id, path) in ids)
                if (isNetwork(path)) { DeleteFile(c, id); n++; }
            tx.Commit();
        }
        catch (Exception e) { Log.Warn("Folder index", "repair empty server files: " + e.Message); }
        return n;
    }

    public static void Remember(string path, List<Seg> segs, string note)
    {
        // 🔒 "database is locked": another reader is writing — wait a moment and try again (3 times) instead of losing the reading.
        for (int attempt = 1; ; attempt++)
        {
            try { RememberOnce(path, segs, note); return; }
            catch (SqliteException e) when (e.SqliteErrorCode == 5 && attempt < 4) { Thread.Sleep(1500 * attempt); }
            catch (Exception e) { Log.Warn("Folder index", "remember " + Path.GetFileName(path) + ": " + e.Message); return; }
        }
    }

    static void RememberOnce(string path, List<Seg> segs, string note)
    {
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return;
            using var c = Open();
            using var tx = BeginWait(c, CancellationToken.None);
            var existing = Scalar(c, "SELECT id FROM files WHERE path=$p", ("$p", path));
            if (existing != null) DeleteFile(c, Convert.ToInt64(existing));
            Exec(c, "INSERT INTO files(path,size,mtime,kind,note,remote) VALUES($p,$s,$m,$k,$n,NULL)",
                ("$p", path), ("$s", fi.Length), ("$m", Ms(fi.LastWriteTime)), ("$k", FileKinds.KindOf(fi.Extension.ToLowerInvariant())), ("$n", note ?? "read on demand"));
            var fid = Convert.ToInt64(Scalar(c, "SELECT last_insert_rowid()"));
            foreach (var sg in segs ?? new())
            {
                Exec(c, "INSERT INTO segs(file_id,loc,go,text) VALUES($f,$l,$g,$t)", ("$f", fid), ("$l", sg.Loc ?? ""), ("$g", sg.Goto ?? ""), ("$t", sg.Text ?? ""));
                if (Fts) Exec(c, "INSERT INTO segs_fts(rowid,text) VALUES(last_insert_rowid(),$t)", ("$t", sg.Text ?? ""));
            }
            tx.Commit();
        }
    }

    /// <summary>A file or a whole folder moved / renamed: what Nova read there is moved with it (nothing is read again).</summary>
    public static void Relink(string oldPath, string newPath, string oldDir, string newDir)
    {
        try
        {
            using var c = Open();
            if (oldDir != null && newDir != null)
            {
                using (var tx = BeginWait(c, CancellationToken.None))
                {
                    Exec(c, "UPDATE OR IGNORE files SET path = $nd || substr(path, $n + 1) WHERE substr(lower(path),1,$n) = lower($od)", ("$nd", newDir), ("$od", oldDir), ("$n", oldDir.Length));
                    Exec(c, "UPDATE OR IGNORE vision SET path = $nd || substr(path, $n + 1) WHERE substr(lower(path),1,$n) = lower($od)", ("$nd", newDir), ("$od", oldDir), ("$n", oldDir.Length));
                    Exec(c, "UPDATE OR IGNORE roots SET path = $nd || substr(path, $n + 1) WHERE substr(lower(path || '\\'),1,$n) = lower($od)", ("$nd", newDir), ("$od", oldDir), ("$n", oldDir.Length));
                    tx.Commit();
                }
                // Already known at both places: the old copy goes.
                var left = new List<long>();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT id FROM files WHERE substr(lower(path),1,$n) = lower($od)";
                    cmd.Parameters.AddWithValue("$n", oldDir.Length); cmd.Parameters.AddWithValue("$od", oldDir);
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) left.Add(r.GetInt64(0));
                }
                if (left.Count > 0) { using var tx2 = BeginWait(c, CancellationToken.None); foreach (var id in left) DeleteFile(c, id); tx2.Commit(); }
                Log.Warn("Folder index", $"Folder moved: {oldDir} → {newDir} (what Nova read there was kept)");
            }
            else
            {
                Exec(c, "UPDATE OR IGNORE files SET path=$n WHERE path=$o", ("$n", newPath), ("$o", oldPath));
                var id = Scalar(c, "SELECT id FROM files WHERE path=$o", ("$o", oldPath));
                if (id != null) DeleteFile(c, Convert.ToInt64(id));
            }
        }
        catch (Exception e) { Log.Warn("Folder index", "relink: " + e.Message); }
    }

    /// <summary>How many files under a folder have been read inside (by any feature).</summary>
    public static int CountRead(string root)
    {
        try
        {
            var pre = NormalRoot(root).TrimEnd('\\') + "\\";
            using var c = Open();
            return Convert.ToInt32(Scalar(c, "SELECT COUNT(*) FROM files WHERE lower(substr(path,1,$n))=lower($p)", ("$n", pre.Length), ("$p", pre)));
        }
        catch { return 0; }
    }

    static void DeleteFile(SqliteConnection c, long id)
    {
        if (Fts)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id,text FROM segs WHERE file_id=$f";
            cmd.Parameters.AddWithValue("$f", id);
            var rows = new List<(long, string)>();
            using (var r = cmd.ExecuteReader()) while (r.Read()) rows.Add((r.GetInt64(0), r.IsDBNull(1) ? "" : r.GetString(1)));
            foreach (var (sid, text) in rows)
                Exec(c, "INSERT INTO segs_fts(segs_fts,rowid,text) VALUES('delete',$id,$t)", ("$id", sid), ("$t", text));
        }
        Exec(c, "DELETE FROM segs WHERE file_id=$f", ("$f", id));
        Exec(c, "DELETE FROM files WHERE id=$f", ("$f", id));
    }

    public class Progress
    {
        public volatile int Total, Done, Read, Files, Unclear, Found, Hits, Workers;
        public long Bytes, TotalBytes;
        public volatile string Current = "", Phase = "";
        public volatile bool Finished;
        public double Seconds;
        public readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
        /// <summary>Pause: Reset() pauses the reading, Set() continues.</summary>
        public readonly ManualResetEventSlim Gate = new(true);
        public readonly System.Collections.Concurrent.ConcurrentQueue<Problem> Problems = new();
        /// <summary>Folders Windows could not open (skipped, the search went on).</summary>
        public readonly System.Collections.Concurrent.ConcurrentBag<string> Skipped = new();
    }

    public class Problem { public string Path, Name, Reason, Action; }

    /// <summary>⚙ More options of the folder search.</summary>
    public class Options
    {
        public List<Regex> Names = new();
        public List<string> Skip = new();
        public DateTime? After, Before;
        public long MinBytes, MaxBytes = long.MaxValue;
        public bool Subfolders = true, Gentle;
        public bool NoFilters => Names.Count == 0 && Skip.Count == 0 && After == null && Before == null && MinBytes == 0 && MaxBytes == long.MaxValue && Subfolders;

        public static Regex Wild(string p) => new("^" + Regex.Escape(p.Trim()).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static Options From(string names, string skip, DateTime? after, DateTime? before, long min, long max, bool sub, bool gentle)
        {
            var o = new Options { After = after, Before = before, MinBytes = min, MaxBytes = max <= 0 ? long.MaxValue : max, Subfolders = sub, Gentle = gentle };
            foreach (var n in (names ?? "").Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (n != "*" && n != "*.*") o.Names.Add(Wild(n));
            foreach (var f in (skip ?? "").Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) o.Skip.Add(f);
            return o;
        }

        /// <summary>The file passes the filters (rel = path inside the searched folder).</summary>
        public bool Accept(string rel, string name, long size, long mtime)
        {
            if (Names.Count > 0 && !Names.Any(r => r.IsMatch(name))) return false;
            if (size < MinBytes || size > MaxBytes) return false;
            if (After != null || Before != null)
            {
                var t = DateTimeOffset.FromUnixTimeMilliseconds(mtime).LocalDateTime;
                if (After != null && t < After) return false;
                if (Before != null && t >= Before.Value.Date.AddDays(1)) return false;
            }
            var dirs = (Path.GetDirectoryName(rel) ?? "").Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (!Subfolders && dirs.Length > 0) return false;
            if (Skip.Count > 0 && dirs.Any(d => Skip.Any(sk => sk.Contains('*') || sk.Contains('?') ? Wild(sk).IsMatch(d) : d.Equals(sk, StringComparison.OrdinalIgnoreCase)))) return false;
            return true;
        }
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> rootLocks = new(StringComparer.OrdinalIgnoreCase);

    static long Ms(DateTime d) => new DateTimeOffset(d.ToUniversalTime()).ToUnixTimeMilliseconds();

    /// <summary>One file of a folder on this PC or in Google Drive.</summary>
    public class Item
    {
        public string Key, Name, Ext, Remote, RemoteMime, RemoteId;
        public long Size, Mtime;
        public string LocalPath;   // files on this PC
    }

    /// <summary>All files of a folder: on this PC, or (root "gdrive:…") in Google Drive.</summary>
    public static IEnumerable<Item> Items(string root, Progress pg, CancellationToken ct, Options opt = null)
    {
        if (GDrive.IsRoot(root))
        {
            var (id, name) = GDrive.ParseRoot(root);
            var queue = new Queue<(string Id, string Rel)>();
            queue.Enqueue((id, ""));
            while (queue.Count > 0 && !ct.IsCancellationRequested)
            {
                var (fid, rel) = queue.Dequeue();
                pg.Phase = "Listing Google Drive… " + (rel.Length > 0 ? rel : name);
                List<DriveFile> kids;
                try { kids = GDrive.Children(fid, ct).GetAwaiter().GetResult(); }
                catch (Exception e) { Log.Error("drive list", e); continue; }
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var k in kids)
                {
                    var safe = string.Join("_", (k.Name ?? "").Split(Path.GetInvalidFileNameChars()));
                    if (!used.Add(safe)) safe += $" ({k.Id[..Math.Min(6, k.Id.Length)]})";
                    if (k.IsFolder)
                    {
                        if (opt != null && !opt.Subfolders) continue;
                        queue.Enqueue((k.Id, rel.Length == 0 ? safe : rel + "\\" + safe));
                        continue;
                    }
                    if (opt != null && !opt.Accept((rel.Length == 0 ? "" : rel + "\\") + safe, safe, k.Size, k.Modified.ToUnixTimeMilliseconds())) continue;
                    var ext = GDrive.ReadExt(k);
                    yield return new Item
                    {
                        Key = root + "\\" + (rel.Length == 0 ? "" : rel + "\\") + safe, Name = safe, Ext = ext.Length > 0 ? ext : Path.GetExtension(safe).ToLowerInvariant(),
                        Size = k.Size, Mtime = k.Modified.ToUnixTimeMilliseconds(), Remote = k.Id + "|" + k.Mime, RemoteId = k.Id, RemoteMime = k.Mime
                    };
                }
            }
            yield break;
        }
        var opts = new EnumerationOptions { RecurseSubdirectories = opt?.Subfolders ?? true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System, ReturnSpecialDirectories = false };
        pg.Phase = "Listing files…";
        foreach (var f in SafeFiles(root, opts, pg))
        {
            var n = Path.GetFileName(f);
            if (n.StartsWith("~$")) continue;
            FileInfo fi;
            try { fi = new FileInfo(f); } catch { continue; }
            var mt = Ms(fi.LastWriteTime);
            if (opt != null && !opt.Accept(Path.GetRelativePath(root, f), n, fi.Length, mt)) continue;
            yield return new Item { Key = f, Name = n, Ext = fi.Extension.ToLowerInvariant(), Size = fi.Length, Mtime = mt, LocalPath = f };
        }
    }

    /// <summary>Every file under a folder; a folder Windows cannot open is skipped (and noted) — the search goes on.</summary>
    static IEnumerable<string> SafeFiles(string root, EnumerationOptions opts, Progress pg)
    {
        var flat = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = opts.AttributesToSkip, ReturnSpecialDirectories = false };
        var todo = new Stack<string>(); todo.Push(root);
        while (todo.Count > 0)
        {
            var dir = todo.Pop();
            List<string> files = null, subs = null;
            try
            {
                files = Directory.EnumerateFiles(dir, "*", flat).ToList();
                subs = opts.RecurseSubdirectories ? Directory.EnumerateDirectories(dir, "*", flat).ToList() : new List<string>();
            }
            catch (Exception e)
            {
                Log.Warn("Folder index", $"⚠ skipped a folder Windows could not open: {dir} — {e.Message}");
                try { pg?.Skipped?.Add(dir); } catch { }
            }
            if (files != null) foreach (var f in files) yield return f;
            if (subs != null) for (int i = subs.Count - 1; i >= 0; i--) todo.Push(subs[i]);
        }
    }

    public static string NormalRoot(string root)
    {
        if (GDrive.IsRoot(root)) return root;
        root = Path.GetFullPath(root).TrimEnd('\\');
        if (root.Length == 2 && root[1] == ':') root += "\\";
        return root;
    }

    /// <summary>
    /// Search a folder: first instant results from the index, then new and changed files are read (several at once, or one
    /// gently in the background) and remembered, results arriving as they are found. With m == null it only brings the index
    /// up to date (used by ✦ Ask AI). One search per folder at a time: a new one waits for the previous one to stop.
    /// </summary>
    public static void Search(string root, Matcher m, HashSet<string> kinds, Action<FileHit> onHit, Action<string> onRemove, Progress pg, CancellationToken ct, Options opt = null)
    {
        root = NormalRoot(root);
        var gate = rootLocks.GetOrAdd(root, _ => new SemaphoreSlim(1, 1));
        pg.Phase = "Waiting for the previous search of this folder to stop…";
        while (!gate.Wait(200))
            if (ct.IsCancellationRequested) { pg.Finished = true; return; }
        try
        {
            using (Log.Doing($"Search “{m?.Query ?? "(update)"}” in {GDrive.Display(root)}"))
                SearchLocked(root, m, kinds, onHit, onRemove, pg, ct, opt ?? new Options());
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Error("Folder search", e);
            pg.Phase = "⚠ " + e.Message;
        }
        finally
        {
            gate.Release();
            pg.Seconds = pg.Clock.Elapsed.TotalSeconds;
            pg.Finished = true;
        }
    }

    class ReadResult { public Item It; public List<Seg> Segs; public string Note = ""; public Problem Problem; public bool ContentRead; }

    /// <summary>Starts a write on the index, WAITING while another job holds it (the names listing, the background reading) — never fails with
    /// “database is locked”: after 8 s it says “⏳ index busy — waiting…” and tries again, up to 10 minutes.</summary>
    public static SqliteTransaction BeginWait(SqliteConnection c, CancellationToken ct, Action<string> say = null)
    {
        var t0 = DateTime.Now;
        for (int i = 0; ; i++)
        {
            ct.ThrowIfCancellationRequested();
            try { var t = c.BeginTransaction(); if (i > 0) say?.Invoke(""); return t; }
            catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6 && DateTime.Now - t0 < TimeSpan.FromMinutes(10))
            {
                say?.Invoke($"⏳ Nova's index is busy (another job is saving) — waiting {(int)(DateTime.Now - t0).TotalSeconds + 8} s…");
                Thread.Sleep(Math.Min(5000, 500 + 500 * i));
            }
        }
    }

    static void SearchLocked(string root, Matcher m, HashSet<string> kinds, Action<FileHit> onHit, Action<string> onRemove, Progress pg, CancellationToken ct, Options opt)
    {
        var pre = Prefix(root);
        using var c = Open();

        pg.Phase = "Searching what Nova already knows…";
        var known = new Dictionary<string, (long Id, long Size, long Mtime)>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id,path,size,mtime FROM files WHERE lower(substr(path,1,$n))=lower($p)";
            cmd.Parameters.AddWithValue("$n", pre.Length); cmd.Parameters.AddWithValue("$p", pre);
            using var r = cmd.ExecuteReader();
            while (r.Read()) known[r.GetString(1)] = (r.GetInt64(0), r.GetInt64(2), r.GetInt64(3));
        }
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (known.Count > 0 && m != null)
            FromIndex(c, pre, m, kinds, opt, h => { reported.Add(h.Path); pg.Found++; pg.Hits += h.Pieces.Sum(p => p.Matches.Count); onHit(h); }, ct);

        var files = Items(root, pg, ct, opt).ToList();
        pg.Total = files.Count;
        pg.TotalBytes = files.Sum(f => f.Size);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var todo = new List<Item>();
        foreach (var it in files)
        {
            seen.Add(it.Key);
            if (known.TryGetValue(it.Key, out var k) && k.Size == it.Size && k.Mtime == it.Mtime) { pg.Done++; Interlocked.Add(ref pg.Bytes, it.Size); }
            else todo.Add(it);
        }
        pg.Phase = GDrive.IsRoot(root) ? "Reading files from Google Drive…" : "Reading files…";
        long maxBytes = (long)MaxMb * 1024 * 1024;

        // Readers (several files at once; each on its own STA thread for Office/Outlook/OCR), one writer: this thread.
        var queue = new System.Collections.Concurrent.ConcurrentQueue<Item>(todo);
        // Not "using": a reader still busy with a slow file when the search is stopped must never find it disposed (that closed Nova).
        var results = new System.Collections.Concurrent.BlockingCollection<ReadResult>(64);
        int workers = todo.Count == 0 ? 0 : opt.Gentle ? 1 : Math.Clamp(System.Environment.ProcessorCount, 2, 8);
        workers = Math.Min(workers, Math.Max(1, todo.Count));
        pg.Workers = workers;
        int alive = workers;
        var step = Log.CurrentStep;
        for (int w = 0; w < workers; w++)
        {
            var t = new Thread(() =>
            {
                using var doing = Log.Doing(step);
                try
                {
                    while (!ct.IsCancellationRequested && queue.TryDequeue(out var it))
                    {
                        pg.Gate.Wait(ct);
                        pg.Current = it.Name;
                        FileText.PageProgress = (i, n) => pg.Current = $"{it.Name} · page {i:N0} of {n:N0}";
                        var res = ReadOne(it, maxBytes, ct);
                        if (ct.IsCancellationRequested || results.IsAddingCompleted) break;
                        try { results.Add(res, ct); }
                        catch (Exception x) when (x is ObjectDisposedException or InvalidOperationException) { break; }   // search stopped meanwhile
                        if (opt.Gentle) Thread.Sleep(40);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception e) when (e is ObjectDisposedException or InvalidOperationException) { }
                catch (Exception e) { Log.Error("Folder search · reader", e); }
                finally
                {
                    FileText.PageProgress = null;
                    try { OfficeConvert.CloseAll(); } catch { }
                    if (Interlocked.Decrement(ref alive) == 0) try { results.CompleteAdding(); } catch { }
                }
            }) { IsBackground = true, Priority = opt.Gentle ? ThreadPriority.Lowest : ThreadPriority.BelowNormal, Name = "Nova reader" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }
        if (workers == 0) try { results.CompleteAdding(); } catch { }

        // The write lock is held only while saving (never while a file is being read — OCR can take a minute): other writers no longer get “database is locked”.
        SqliteTransaction tx = null;
        int batch = 0;
        try
        {
            foreach (var r in results.GetConsumingEnumerable(ct))
            {
                var it = r.It;
                tx ??= BeginWait(c, ct, w => pg.Phase = w.Length == 0 ? "Reading files…" : w);
                try
                {
                    // Replace whatever the index holds for this file (also when another search saved it meanwhile).
                    var existing = Scalar(c, "SELECT id FROM files WHERE path=$p", ("$p", it.Key));
                    if (existing != null) { DeleteFile(c, Convert.ToInt64(existing)); if (reported.Contains(it.Key)) onRemove?.Invoke(it.Key); }
                    Exec(c, "INSERT INTO files(path,size,mtime,kind,note,remote) VALUES($p,$s,$m,$k,$n,$r)",
                        ("$p", it.Key), ("$s", it.Size), ("$m", it.Mtime), ("$k", FileKinds.KindOf(it.Ext)), ("$n", r.Note), ("$r", it.Remote));
                    var fid = Convert.ToInt64(Scalar(c, "SELECT last_insert_rowid()"));
                    foreach (var sg in r.Segs)
                    {
                        Exec(c, "INSERT INTO segs(file_id,loc,go,text) VALUES($f,$l,$g,$t)", ("$f", fid), ("$l", sg.Loc), ("$g", sg.Goto), ("$t", sg.Text));
                        if (Fts) Exec(c, "INSERT INTO segs_fts(rowid,text) VALUES(last_insert_rowid(),$t)", ("$t", sg.Text));
                        if (sg.Unclear && sg.OcrPage >= 0)
                        {
                            Exec(c, "INSERT OR IGNORE INTO vision(path,page) VALUES($p,$g)", ("$p", it.Key), ("$g", sg.OcrPage));
                            pg.Unclear++;
                        }
                    }
                    if (m != null)
                    {
                        var hit = Match(it.Key, root, FileKinds.KindOf(it.Ext), r.Segs, m, kinds);
                        if (hit != null) { hit.Remote = it.Remote; hit.Size = it.Size; hit.Mtime = it.Mtime; pg.Found++; pg.Hits += hit.Pieces.Sum(p => p.Matches.Count); onHit(hit); }
                    }
                }
                catch (Exception e)
                {
                    Log.Error("Folder search · " + it.Name, e);
                    r.Problem ??= new Problem { Path = it.Key, Name = it.Name, Reason = "Could not save in the index: " + e.Message, Action = "" };
                }
                if (r.Problem != null) pg.Problems.Enqueue(r.Problem);
                if (r.ContentRead) pg.Read++;
                pg.Done++;
                Interlocked.Add(ref pg.Bytes, it.Size);
                if (++batch >= 15 || results.Count == 0) { tx.Commit(); tx.Dispose(); tx = null; batch = 0; }
            }
            tx ??= BeginWait(c, ct, w => pg.Phase = w.Length == 0 ? "Reading files…" : w);
            // Files deleted from the folder leave the index (only when no filter hid them).
            if (!ct.IsCancellationRequested && opt.NoFilters)
                foreach (var (path, k) in known)
                    if (!seen.Contains(path)) { DeleteFile(c, k.Id); onRemove?.Invoke(path); }
            if (!ct.IsCancellationRequested)
                Exec(c, "INSERT INTO roots(path,last,files) VALUES($p,$l,$f) ON CONFLICT(path) DO UPDATE SET last=$l, files=$f",
                    ("$p", root), ("$l", DateTimeOffset.Now.ToUnixTimeMilliseconds()), ("$f", files.Count));
        }
        catch (OperationCanceledException) { }
        finally
        {
            try { tx?.Commit(); } catch { }
            tx?.Dispose();
            pg.Files = files.Count;
        }
    }

    /// <summary>Reads one file on a reader thread. Never throws: problems are returned for the ⚠ Problems tab.</summary>
    static ReadResult ReadOne(Item it, long maxBytes, CancellationToken ct)
    {
        var r = new ReadResult { It = it, Segs = new List<Seg> { new("file name", it.Name) } };
        string local = it.LocalPath, temp = null, temp2 = null;
        bool image = IsImage(it.Ext);
        try
        {
            bool content = FileKinds.ReadContent(it.Ext);
            // Logos and icons (small pictures, under 300 × 300 pixels) have no useful text: not sent to OCR.
            if (content && image && it.LocalPath != null && SmallPicture(it.LocalPath)) { content = false; r.Note = "small image — not read"; }
            if (content && it.Size > maxBytes)
            {
                r.Note = $"skipped: larger than {MaxMb} MB"; content = false;
                r.Problem = new Problem { Path = it.Key, Name = it.Name, Reason = $"Skipped: larger than {MaxMb} MB", Action = "raise the limit in Settings → Folder search" };
            }
            if (it.RemoteId != null && (content || FileKinds.On("J")) && it.Ext.Length > 0 && (content || it.Ext is ".docx" or ".pptx" or ".xlsx" or ".pdf"))
            {
                temp = Path.Combine(Paths.Cache, Guid.NewGuid().ToString("N") + it.Ext);
                try { GDrive.Download(it.RemoteId, it.RemoteMime, temp, ct).GetAwaiter().GetResult(); local = temp; }
                catch (Exception e)
                {
                    local = null; r.Note = "download failed";
                    r.Problem = new Problem { Path = it.Key, Name = it.Name, Reason = "Download from Google Drive failed: " + e.Message, Action = "try again" };
                }
            }
            if (local != null && FileKinds.On("J"))
            {
                var props = it.Ext is ".docx" or ".docm" or ".pptx" or ".pptm" or ".xlsx" or ".xlsm" ? FileText.OfficeProps(local)
                    : it.Ext == ".pdf" ? FileText.PdfProps(local)
                    : !content && it.RemoteId == null ? ShellProps.Get(local) : "";
                if (props.Length > 0) r.Segs.Add(new Seg("file properties", props));
            }
            // A ".pdf" that is really an image, a web page, or a cloud file not downloaded yet.
            if (content && local != null && it.Ext == ".pdf")
            {
                var real = Sniff(local);
                if (real.StartsWith("."))
                {
                    temp2 = Path.Combine(Paths.Cache, Guid.NewGuid().ToString("N") + real);
                    File.Copy(local, temp2, true);
                    local = temp2; image = true;
                    r.Segs.Add(new Seg("file properties", "an image saved with a .pdf name — read with text recognition"));
                }
                else if (real == "html")
                {
                    content = false;
                    r.Problem = new Problem { Path = it.Key, Name = it.Name, Reason = "Not a real PDF — it is a web page saved with a .pdf name", Action = "open the file to check, download it again" };
                }
                else if (real == "empty")
                {
                    content = false;
                    r.Problem = new Problem { Path = it.Key, Name = it.Name, Reason = "Empty, or not downloaded to this PC yet (cloud file)", Action = "right-click → Always keep on this device" };
                }
            }
            if (content && local != null && ReadGuard.Crashed(it.Key))
            {
                content = false;
                r.Problem = new Problem { Path = it.Key, Name = it.Name, Reason = "Skipped: Nova closed while reading this file before (a broken or unusual file)", Action = "open the file to check it" };
            }
            if (content && local != null)
            {
                FileText.LastError = null;
                ReadGuard.Begin(it.Key);
                List<Seg> segs;
                try { segs = FileText.Extract(local); } finally { ReadGuard.End(); }
                r.Segs.AddRange(segs);
                r.ContentRead = true;
                var err = FileText.LastError;
                if (err != null)
                    r.Problem = new Problem
                    {
                        Path = it.Key, Name = it.Name,
                        Reason = err.Contains("password", StringComparison.OrdinalIgnoreCase) || err.Contains("encrypt", StringComparison.OrdinalIgnoreCase) ? "Password protected — can't be read" : "Could not read: " + err,
                        Action = "open the file"
                    };
                else if (segs.Count == 0 || segs.All(sg => sg.Text.Trim().Length == 0))
                {
                    var scanned = it.Ext is ".pdf" or ".jpg" or ".jpeg" or ".png" or ".tif" or ".tiff" or ".bmp";
                    r.Problem = new Problem
                    {
                        Path = it.Key, Name = it.Name,
                        Reason = scanned ? (FileKinds.On("E") ? "Scanned — the text recognition found no text" : "Scanned, no searchable text") : "Empty — no searchable text",
                        Action = scanned && !FileKinds.On("E") ? "read with OCR" : scanned && Ocr.Mode == "pc" ? "try Gemini vision (Settings → Folder search → OCR)" : ""
                    };
                }
            }
        }
        catch (Exception e)
        {
            Log.Error("Folder search · " + it.Name, e);
            r.Problem = new Problem { Path = it.Key, Name = it.Name, Reason = "Could not read: " + e.Message, Action = "open the file" };
        }
        finally
        {
            if (temp != null) try { File.Delete(temp); } catch { }
            if (temp2 != null) try { File.Delete(temp2); } catch { }
        }
        // Photos with no text stay on the ⚠ Problems tab (Gemini vision can still read them) but don't fill the error log.
        if (r.Problem != null && !(image && r.Problem.Reason.StartsWith("Scanned"))) Log.Warn("Folder search", $"{r.Problem.Reason} · {it.Name}");
        return r;
    }

    static bool SmallPicture(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var img = System.Drawing.Image.FromStream(fs, false, false);
            return img.Width < 300 && img.Height < 300 || img.Width * (long)img.Height < 300L * 300;
        }
        catch { return false; }
    }

    static bool IsImage(string ext) => ext is ".jpg" or ".jpeg" or ".png" or ".tif" or ".tiff" or ".bmp" or ".gif" or ".webp";

    /// <summary>What a file really is, from its first bytes: "pdf", ".png"/".jpg"/".tif"/".bmp"/".gif", "html", "empty" or "unknown".</summary>
    static string Sniff(string path)
    {
        try
        {
            var b = new byte[1024];
            int n;
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) n = f.Read(b, 0, b.Length);
            if (n == 0 || b.Take(n).All(x => x == 0)) return "empty";
            var head = System.Text.Encoding.ASCII.GetString(b, 0, n);
            if (head.Contains("%PDF")) return "pdf";
            if (n > 4 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return ".png";
            if (n > 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return ".jpg";
            if (n > 4 && ((b[0] == 0x49 && b[1] == 0x49 && b[2] == 0x2A) || (b[0] == 0x4D && b[1] == 0x4D && b[3] == 0x2A))) return ".tif";
            if (head.StartsWith("GIF8")) return ".gif";
            if (head.StartsWith("BM")) return ".bmp";
            var t = head.TrimStart('\uFEFF', ' ', '\r', '\n', '\t', '\u00EF', '\u00BB', '\u00BF');
            if (t.StartsWith("<")) return "html";
            return "unknown";
        }
        catch { return "unknown"; }
    }

    // ================================================================== Gemini vision for unclear scanned pages

    public static List<(string Path, int Page)> VisionPending(string root)
    {
        var res = new List<(string, int)>();
        var pre = Prefix(NormalRoot(root));
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT path,page FROM vision WHERE lower(substr(path,1,$n))=lower($p) ORDER BY path,page LIMIT 500";
        cmd.Parameters.AddWithValue("$n", pre.Length); cmd.Parameters.AddWithValue("$p", pre);
        using var r = cmd.ExecuteReader();
        while (r.Read()) res.Add((r.GetString(0), r.GetInt32(1)));
        return res;
    }

    public static void VisionClear(string root)
    {
        var pre = Prefix(NormalRoot(root));
        using var c = Open();
        Exec(c, "DELETE FROM vision WHERE lower(substr(path,1,$n))=lower($p)", ("$n", pre.Length), ("$p", pre));
    }

    /// <summary>Sends the given pages to Gemini vision (the user agreed) and replaces their OCR text in the index.</summary>
    public static int VisionRun(List<(string Path, int Page)> pages, Action<string> progress, CancellationToken ct)
    {
        int done = 0;
        using var c = Open();
        foreach (var g in pages.GroupBy(p => p.Path))
        {
            if (ct.IsCancellationRequested) break;
            string local = g.Key, temp = null;
            try
            {
                var remote = Scalar(c, "SELECT remote FROM files WHERE path=$p", ("$p", g.Key)) as string;
                if (!string.IsNullOrEmpty(remote))
                {
                    var parts = remote.Split('|');
                    temp = Path.Combine(Paths.Cache, Guid.NewGuid().ToString("N") + Path.GetExtension(g.Key));
                    GDrive.Download(parts[0], parts.Length > 1 ? parts[1] : "", temp, ct).GetAwaiter().GetResult();
                    local = temp;
                }
                var fid = Scalar(c, "SELECT id FROM files WHERE path=$p", ("$p", g.Key));
                foreach (var (_, page) in g)
                {
                    if (ct.IsCancellationRequested) break;
                    progress?.Invoke($"Gemini vision · {Path.GetFileName(g.Key)}{(page > 0 ? " · page " + page : "")} ({done + 1}/{pages.Count})");
                    try
                    {
                        var (data, mime) = Ocr.Picture(local, page);
                        var text = Ai.Vision(data, mime, ct).GetAwaiter().GetResult();
                        var oldLoc = page > 0 ? $"page {page} (OCR)" : "image text (OCR)";
                        var newLoc = page > 0 ? $"page {page} (Gemini vision)" : "image text (Gemini vision)";
                        var go = page > 0 ? $"page:{page}" : "";
                        if (fid != null)
                        {
                            using (var cmd = c.CreateCommand())
                            {
                                cmd.CommandText = "SELECT id,text FROM segs WHERE file_id=$f AND loc=$l";
                                cmd.Parameters.AddWithValue("$f", fid); cmd.Parameters.AddWithValue("$l", oldLoc);
                                var rows = new List<(long, string)>();
                                using (var r = cmd.ExecuteReader()) while (r.Read()) rows.Add((r.GetInt64(0), r.IsDBNull(1) ? "" : r.GetString(1)));
                                foreach (var (sid, t) in rows)
                                {
                                    if (Fts) Exec(c, "INSERT INTO segs_fts(segs_fts,rowid,text) VALUES('delete',$id,$t)", ("$id", sid), ("$t", t));
                                    Exec(c, "DELETE FROM segs WHERE id=$id", ("$id", sid));
                                }
                            }
                            Exec(c, "INSERT INTO segs(file_id,loc,go,text) VALUES($f,$l,$g,$t)", ("$f", fid), ("$l", newLoc), ("$g", go), ("$t", text));
                            if (Fts) Exec(c, "INSERT INTO segs_fts(rowid,text) VALUES(last_insert_rowid(),$t)", ("$t", text));
                        }
                        Exec(c, "DELETE FROM vision WHERE path=$p AND page=$g", ("$p", g.Key), ("$g", page));
                        done++;
                    }
                    catch (Exception e) { Log.Error("vision " + Path.GetFileName(g.Key), e); progress?.Invoke("⚠ " + e.Message); if (e is AiException) return done; }
                }
            }
            catch (Exception e) { Log.Error("vision file", e); }
            finally { if (temp != null) try { File.Delete(temp); } catch { } }
        }
        return done;
    }

    // ================================================================== ✦ Ask AI: best passages for a question

    public class Passage
    {
        public string Path, Kind, Remote, Loc, Goto, Text, Root;
        public double Score;
    }

    /// <summary>The most relevant pieces of the folder for these words (full-text ranking), at most 4 per file.</summary>
    public static List<Passage> Retrieve(string root, List<string> words, int max = 14, int perFileMax = 4, Dictionary<string, double> boosts = null, bool deep = false)
    {
        root = NormalRoot(root);
        var pre = Prefix(root);
        var terms = words.Select(w => Regex.Replace(w ?? "", @"[^\p{L}\p{N}\s\-\.]", " ").Trim()).Where(w => w.Length > 1).Distinct(StringComparer.OrdinalIgnoreCase).Take(24).ToList();
        if (terms.Count == 0) return new();
        var res = new List<Passage>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        if (Fts)
        {
            var q = string.Join(" OR ", terms.Select(t =>
            {
                var toks = Regex.Matches(t, @"[\p{L}\p{N}]+").Select(x => x.Value).ToList();
                return toks.Count == 0 ? null : "\"" + string.Join(" ", toks) + "\"";
            }).Where(x => x != null).Distinct());
            cmd.CommandText = "SELECT f.path,f.kind,f.remote,s.loc,s.go,s.text,bm25(segs_fts) AS sc FROM segs_fts JOIN segs s ON s.id=segs_fts.rowid JOIN files f ON f.id=s.file_id " +
                              "WHERE segs_fts MATCH $q AND lower(substr(f.path,1,$n))=lower($p) ORDER BY sc LIMIT " + (deep ? 1200 : 300);
            cmd.Parameters.AddWithValue("$q", q);
        }
        else
        {
            cmd.CommandText = "SELECT f.path,f.kind,f.remote,s.loc,s.go,s.text,0 FROM segs s JOIN files f ON f.id=s.file_id WHERE lower(substr(f.path,1,$n))=lower($p) AND (" +
                              string.Join(" OR ", terms.Select((t, i) => $"s.text LIKE $w{i}")) + ") LIMIT " + (deep ? 1200 : 300);
            for (int i = 0; i < terms.Count; i++) cmd.Parameters.AddWithValue("$w" + i, "%" + terms[i] + "%");
        }
        cmd.Parameters.AddWithValue("$n", pre.Length); cmd.Parameters.AddWithValue("$p", pre);
        var rows = new List<Passage>();
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                rows.Add(new Passage
                {
                    Path = r.GetString(0), Kind = r.IsDBNull(1) ? "J" : r.GetString(1), Remote = r.IsDBNull(2) ? null : r.GetString(2),
                    Loc = r.GetString(3), Goto = r.IsDBNull(4) ? "" : r.GetString(4), Text = r.IsDBNull(5) ? "" : r.GetString(5), Score = r.GetDouble(6), Root = root
                });
        // Prefer pieces that contain more of the different words; at most 4 per file.
        foreach (var p in rows) p.Score -= terms.Count(t => p.Text.Contains(t, StringComparison.OrdinalIgnoreCase)) * 2.0;
        // 🧠 Files you liked or pointed to for similar questions rank higher; the latest revision ranks before superseded ones.
        if (boosts != null) foreach (var p in rows) if (boosts.TryGetValue(p.Path, out var b)) p.Score -= Math.Min(12, b * 3);
        foreach (var p in rows) if (Revisions.Superseded(root, p.Path)) p.Score += 3;
        // Deep search: file names and titles count too (a BOQ or drawing title that matches).
        if (deep) foreach (var p in rows) p.Score -= terms.Count(t => System.IO.Path.GetFileName(p.Path).Contains(t, StringComparison.OrdinalIgnoreCase)) * 2.5;
        var perFile = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in rows.Where(p => deep || p.Loc != "file name").OrderBy(p => p.Score))
        {
            perFile.TryGetValue(p.Path, out var n);
            if (n >= perFileMax) continue;
            perFile[p.Path] = n + 1;
            p.Text = Window(p.Text, terms, 750);
            res.Add(p);
            if (res.Count >= max) break;
        }
        // ✓ Only files that are really there (followed when their folder was renamed or moved).
        foreach (var x in res.Where(x => string.IsNullOrEmpty(x.Remote) && !File.Exists(x.Path)).ToList())
        {
            var real = FileCheck.Resolve(x.Path, out _);
            if (real == null) res.Remove(x); else x.Path = real;
        }
        return res;
    }

    static string Window(string text, List<string> terms, int size)
    {
        if (text.Length <= size) return text;
        var first = terms.Select(t => text.IndexOf(t, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
        var a = Math.Max(0, first - size / 3);
        var b = Math.Min(text.Length, a + size);
        return (a > 0 ? "…" : "") + text[a..b] + (b < text.Length ? "…" : "");
    }

    static bool KindOk(HashSet<string> kinds, string kind) => kinds == null || kinds.Count == 0 || kinds.Contains(kind);

    static FileHit Match(string path, string root, string kind, List<Seg> segs, Matcher m, HashSet<string> kinds)
    {
        if (!KindOk(kinds, kind)) return null;
        FileHit hit = null;
        // 📄 Does the file NAME match (like Explorer)? Surfaced first and labelled.
        var name = System.IO.Path.GetFileName(path);
        var nameFound = m.Find(name);
        if (nameFound.Count > 0)
        {
            hit = new FileHit { Path = path, Root = root, Kind = kind, NameHit = true };
            hit.Pieces.Add(new PieceHit { Loc = "📄 file name", Goto = "", Text = name, Matches = nameFound });
        }
        foreach (var s in segs)
        {
            var found = m.Find(s.Text);
            if (found.Count == 0) continue;
            hit ??= new FileHit { Path = path, Root = root, Kind = kind };
            hit.Pieces.Add(new PieceHit { Loc = s.Loc, Goto = s.Goto, Text = s.Text, Matches = found });
            if (hit.Pieces.Count >= 200) break;
        }
        return hit;
    }

    static void FromIndex(SqliteConnection c, string pre, Matcher m, HashSet<string> kinds, Options opt, Action<FileHit> onHit, CancellationToken ct)
    {
        var fts = Fts ? m.Fts() : null;
        var like = m.Special ? null : "%" + (m.Tokens.FirstOrDefault() ?? m.Query) + "%";
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT f.path,f.kind,s.loc,s.go,s.text,f.remote,f.size,f.mtime FROM segs s JOIN files f ON f.id=s.file_id WHERE lower(substr(f.path,1,$n))=lower($p)"
                          + (fts != null ? " AND s.id IN (SELECT rowid FROM segs_fts WHERE segs_fts MATCH $q)" : like != null ? " AND s.text LIKE $like" : "")
                          + $" ORDER BY f.path, s.id LIMIT {(m.Special ? 400000 : 20000)}";
        cmd.Parameters.AddWithValue("$n", pre.Length); cmd.Parameters.AddWithValue("$p", pre);
        if (fts != null) cmd.Parameters.AddWithValue("$q", fts);
        else if (like != null) cmd.Parameters.AddWithValue("$like", like);
        // ✓ A remembered result is shown only when the file is really there — followed when its folder was renamed or moved.
        void Emit(FileHit h)
        {
            if (h.Pieces.Count == 0) return;
            if (!string.IsNullOrEmpty(h.Remote) || File.Exists(h.Path)) { onHit(h); return; }
            var real = FileCheck.Resolve(h.Path, out _);
            if (real == null) return;
            h.Path = real;
            onHit(h);
        }

        // 📄 Name matches first (like Explorer): files in this root whose NAME matches, independent of content.
        var nameHits = new Dictionary<string, FileHit>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var nameLike = m.Special ? null : "%" + (m.Tokens.FirstOrDefault() ?? "").ToLower() + "%";
            using var ncmd = c.CreateCommand();
            ncmd.CommandText = "SELECT path,kind,remote,size,mtime FROM files WHERE lower(substr(path,1,$n))=lower($p)"
                             + (nameLike != null && nameLike != "%%" ? " AND lower(path) LIKE $nl" : "") + " LIMIT 200000";
            ncmd.Parameters.AddWithValue("$n", pre.Length); ncmd.Parameters.AddWithValue("$p", pre);
            if (nameLike != null && nameLike != "%%") ncmd.Parameters.AddWithValue("$nl", nameLike);
            using var nr = ncmd.ExecuteReader();
            while (nr.Read() && !ct.IsCancellationRequested)
            {
                var npath = nr.GetString(0);
                var nkind = nr.IsDBNull(1) ? "J" : nr.GetString(1);
                if (!KindOk(kinds, nkind)) continue;
                var nname = Path.GetFileName(npath);
                var nf = m.Find(nname);
                if (nf.Count == 0) continue;
                if (!opt.NoFilters && !opt.Accept(npath.Length > pre.Length ? npath[pre.Length..] : npath, nname, nr.GetInt64(3), nr.GetInt64(4))) continue;
                var h = new FileHit { Path = npath, Root = pre.TrimEnd('\\'), Kind = nkind, NameHit = true, Remote = nr.IsDBNull(2) ? null : nr.GetString(2), Size = nr.GetInt64(3), Mtime = nr.GetInt64(4) };
                h.Pieces.Add(new PieceHit { Loc = "📄 file name", Goto = "", Text = nname, Matches = nf });
                nameHits[npath] = h;
            }
        }
        catch { }

        using var r = cmd.ExecuteReader();
        FileHit cur = null;
        while (r.Read() && !ct.IsCancellationRequested)
        {
            var path = r.GetString(0);
            if (cur != null && !cur.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) { Emit(cur); cur = null; }
            var kind = r.IsDBNull(1) ? "J" : r.GetString(1);
            if (!KindOk(kinds, kind)) continue;
            if (!opt.NoFilters && !opt.Accept(path.Length > pre.Length ? path[pre.Length..] : path, Path.GetFileName(path), r.GetInt64(6), r.GetInt64(7))) continue;
            var text = r.IsDBNull(4) ? "" : r.GetString(4);
            var found = m.Find(text);
            if (found.Count == 0) continue;
            if (cur == null)
            {
                cur = new FileHit { Path = path, Root = pre.TrimEnd('\\'), Kind = kind, Remote = r.IsDBNull(5) ? null : r.GetString(5), Size = r.GetInt64(6), Mtime = r.GetInt64(7) };
                // this file's NAME also matched → mark it and show the name piece first
                if (nameHits.Remove(path, out var nh)) { cur.NameHit = true; cur.Pieces.InsertRange(0, nh.Pieces); }
            }
            if (cur.Pieces.Count < 200) cur.Pieces.Add(new PieceHit { Loc = r.GetString(2), Goto = r.IsDBNull(3) ? "" : r.GetString(3), Text = text, Matches = found });
        }
        if (cur != null) Emit(cur);
        foreach (var nh in nameHits.Values) { if (ct.IsCancellationRequested) break; Emit(nh); }   // name-only matches (no content hit)
    }

    public static string Export(string title, IEnumerable<FileHit> hits)
    {
        var dir = Paths.SearchResults;
        Directory.CreateDirectory(dir);
        var stamp = DateTime.Now.ToString("yyyy-MM-dd-HHmm");
        var csv = Path.Combine(dir, $"{History.SafeName(title, 40)} {stamp}.csv");
        string C(string s) => "\"" + (s ?? "").Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ") + "\"";
        var sb = new StringBuilder("File,Folder,Where,Preview\r\n");
        var hb = new StringBuilder($"<!doctype html><meta charset=utf-8><title>{System.Net.WebUtility.HtmlEncode(title)}</title><style>body{{font-family:Segoe UI,Arial;margin:24px}}td,th{{border-bottom:1px solid #ddd;padding:6px 8px;text-align:left;font-size:13px;vertical-align:top}}th{{background:#f3f1ff}}mark{{background:#ffe27a}}</style><h2>{System.Net.WebUtility.HtmlEncode(title)}</h2><p>{DateTime.Now:dddd dd MMMM yyyy HH:mm} · {Program.Sign}</p><table><tr><th>File</th><th>Where</th><th>Preview</th></tr>");
        foreach (var h in hits)
            foreach (var p in h.Pieces)
            {
                var (pre, mid, post) = Preview(p, 90);
                sb.Append(string.Join(",", C(h.Name), C(h.Folder), C(Where(p)), C(pre + mid + post))).Append("\r\n");
                hb.Append($"<tr><td><b>{Enc(h.Name)}</b><br><small>{Enc(h.Folder)}</small></td><td>{Enc(Where(p))}</td><td>{Enc(pre)}<mark>{Enc(mid)}</mark>{Enc(post)}</td></tr>");
            }
        File.WriteAllText(csv, sb.ToString(), new UTF8Encoding(true));
        File.WriteAllText(Path.ChangeExtension(csv, ".html"), hb.Append("</table>").ToString(), new UTF8Encoding(false));
        return csv;
    }

    static string Enc(string s) => System.Net.WebUtility.HtmlEncode(s ?? "");

    /// <summary>"page 12", "slide 4", "Sheet "BOQ" · D45", "line 120"…</summary>
    public static string Where(PieceHit p)
    {
        if (p.Goto.StartsWith("zip:") && p.Goto.Contains('|'))
        {
            var entry = p.Goto[4..p.Goto.IndexOf('|')];
            var inner = new PieceHit { Loc = p.Loc, Goto = p.Goto[(p.Goto.IndexOf('|') + 1)..], Text = p.Text, Matches = p.Matches };
            var w = Where(inner);
            return w == p.Loc ? p.Loc : $"› {entry} · {w}";
        }
        var first = p.Matches.Count > 0 ? p.Matches[0].Index : 0;
        if (p.Goto.StartsWith("cell:"))
        {
            var cell = FileText.CellAt(p.Text, first);
            var sheet = p.Goto[5..p.Goto.LastIndexOf('!')];
            return cell.Length > 0 ? $"Sheet \"{sheet}\" · {cell}" : p.Loc;
        }
        if (p.Goto.StartsWith("line:"))
        {
            var line = FileText.LineAt(new Seg(p.Loc, p.Text, p.Goto), first);
            return line > 0 ? $"line {line}" : p.Loc;
        }
        return p.Loc;
    }

    /// <summary>Text before, the match, and text after — for the small preview.</summary>
    public static (string Pre, string Mid, string Post) Preview(PieceHit p, int around)
    {
        if (p.Matches.Count == 0) return (p.Text.Length > around * 2 ? p.Text[..(around * 2)] + "…" : p.Text, "", "");
        var (i, len) = p.Matches[0];
        int a = Math.Max(0, i - around), b = Math.Min(p.Text.Length, i + len + around);
        string Flat(string s) => Regex.Replace(s, @"\s+", " ");
        return ((a > 0 ? "…" : "") + Flat(p.Text[a..i]), Flat(p.Text.Substring(i, len)), Flat(p.Text[(i + len)..b]) + (b < p.Text.Length ? "…" : ""));
    }
}

/// <summary>"🔍 Search inside with Nova" when right-clicking a folder in Explorer (per user, no admin).</summary>
static class ExplorerMenu
{
    static readonly string[] Keys =
    {
        @"Software\Classes\Directory\shell\NovaEnhance.Search",
        @"Software\Classes\Directory\Background\shell\NovaEnhance.Search",
        @"Software\Classes\Drive\shell\NovaEnhance.Search"
    };

    public static void Apply()
    {
        try
        {
            var exe = Environment.ProcessPath ?? Application.ExecutablePath;
            for (int i = 0; i < Keys.Length; i++)
            {
                if (!FolderIndex.Menu) { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(Keys[i], false); continue; }
                using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Keys[i]);
                k.SetValue("MUIVerb", "Search inside with Nova");
                k.SetValue("Icon", "\"" + exe + "\",0");
                using var cmd = k.CreateSubKey("command");
                cmd.SetValue("", $"\"{exe}\" --search \"{(i == 1 ? "%V" : "%1")}\"");
            }
        }
        catch (Exception e) { Log.Error("explorer menu", e); }
    }
}

/// <summary>Opens a result where it was found: PDF page, Word page, PowerPoint slide, Excel cell (when the program allows).</summary>
static class Opener
{
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    static extern int AssocQueryString(int flags, int str, string assoc, string extra, StringBuilder outStr, ref uint outLen);

    static string ExeFor(string ext)
    {
        try { uint n = 1024; var sb = new StringBuilder(1024); return AssocQueryString(0, 2, ext, null, sb, ref n) == 0 ? sb.ToString() : ""; }
        catch { return ""; }
    }

    public static void Open(FileHit h, PieceHit p, string term)
    {
        if (!string.IsNullOrEmpty(h.Remote))
        {
            var parts = h.Remote.Split('|');
            Shell.Open(GDrive.WebLink(parts[0], parts.Length > 1 ? parts[1] : ""));
            return;
        }
        // ✓ The file is really there (followed when its folder was renamed or moved).
        var real = FileCheck.Resolve(h.Path, out var why);
        if (real == null) { MessageBox.Show(why, "Nova Enhance · file not found", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        h.Path = real;
        var path = LongPath.ForApps(real);
        var go = p?.Goto ?? "";
        try
        {
            if (go.StartsWith("zip:"))
            {
                var rest = go[4..];
                var entry = rest.Split('|')[0];
                go = rest.Contains('|') ? rest[(rest.IndexOf('|') + 1)..] : "";
                path = ExtractFromZip(path, entry);
                if (path == null) { Shell.Open(h.Path); return; }
            }
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (go.StartsWith("page:") && int.TryParse(go[5..], out var page))
            {
                if (ext == ".pdf") { OpenPdf(path, page); return; }
                if (ext is ".docx" or ".docm") { if (Word(path, page, term)) return; }
            }
            if (go.StartsWith("slide:") && int.TryParse(go[6..], out var slide) && ext is ".pptx" or ".pptm" or ".ppt")
                if (PowerPoint(path, slide)) return;
            if (go.StartsWith("cell:") && p != null && ext is ".xlsx" or ".xlsm" or ".xls")
            {
                var sheet = go[5..go.LastIndexOf('!')];
                var cell = FileText.CellAt(p.Text, p.Matches.Count > 0 ? p.Matches[0].Index : 0);
                if (Excel(path, sheet, cell.Length > 0 ? cell : go[(go.LastIndexOf('!') + 1)..])) return;
            }
            if (ext is ".doc" or ".rtf" or ".odt" or ".docx" or ".docm" && Word(path, 0, term)) return;
            Shell.Open(path);
        }
        catch (Exception e) { Log.Error("open result", e); Shell.Open(path); }
    }

    static string ExtractFromZip(string zip, string entry)
    {
        try
        {
            using var z = System.IO.Compression.ZipFile.OpenRead(zip);
            var e = z.GetEntry(entry);
            if (e == null) return null;
            var dir = Path.Combine(Paths.Cache, "opened", History.SafeName(Path.GetFileNameWithoutExtension(zip)));
            Directory.CreateDirectory(dir);
            var dst = Path.Combine(dir, Path.GetFileName(entry));
            e.ExtractToFile(dst, true);
            return dst;
        }
        catch { return null; }
    }

    static void OpenPdf(string path, int page)
    {
        path = LongPath.Short(path);   // deep project folders: 8.3 form when the path is over 260 characters
        var exe = ExeFor(".pdf");
        var low = exe.ToLowerInvariant();
        if (low.Contains("acro")) { Process.Start(exe, $"/A \"page={page}\" \"{path}\""); return; }
        if (low.Contains("msedge") || low.Contains("chrome") || low.Contains("brave"))
        {
            Process.Start(exe, "\"file:///" + path.Replace('\\', '/').Replace(" ", "%20").Replace("#", "%23") + "#page=" + page + "\"");
            return;
        }
        if (low.Contains("sumatra")) { Process.Start(exe, $"-page {page} \"{path}\""); return; }
        if (low.Contains("foxit")) { Process.Start(exe, $"\"{path}\" /A page={page}"); return; }
        if (low.Contains("pdfxedit") || low.Contains("pdfxcview")) { Process.Start(exe, $"/A \"page={page}\" \"{path}\""); return; }
        if (low.Contains("revu")) { Process.Start(exe, $"\"{path}\""); return; }
        Shell.Open(path);
    }

    static dynamic Office(string progId)
    {
        var t = Type.GetTypeFromProgID(progId);
        if (t == null) return null;
        return Activator.CreateInstance(t);
    }

    static bool Word(string path, int page, string term)
    {
        try
        {
            dynamic w = Office("Word.Application");
            if (w == null) return false;
            w.Visible = true;
            dynamic d = w.Documents.Open(path);
            if (page > 0) w.Selection.GoTo(1, 1, page);
            if (!string.IsNullOrWhiteSpace(term))
            {
                var t = term.Length > 250 ? term[..250] : term;
                dynamic f = w.Selection.Find;
                f.ClearFormatting();
                f.Execute(t);
            }
            w.Activate();
            return true;
        }
        catch (Exception e) { Log.Error("word open", e); return false; }
    }

    static bool PowerPoint(string path, int slide)
    {
        try
        {
            dynamic pp = Office("PowerPoint.Application");
            if (pp == null) return false;
            pp.Visible = -1;
            dynamic p = pp.Presentations.Open(path);
            p.Windows.Item(1).View.GotoSlide(slide);
            pp.Activate();
            return true;
        }
        catch (Exception e) { Log.Error("powerpoint open", e); return false; }
    }

    static bool Excel(string path, string sheet, string cell)
    {
        try
        {
            dynamic x = Office("Excel.Application");
            if (x == null) return false;
            x.Visible = true;
            dynamic wb = x.Workbooks.Open(path);
            dynamic sheets = wb.Worksheets;
            dynamic ws;
            try { ws = sheets[sheet]; } catch { ws = sheets.Item(sheet); }
            ws.Activate();
            dynamic rng;
            try { rng = ws.Range[cell]; } catch { rng = ws.Range(cell); }
            rng.Select();
            return true;
        }
        catch (Exception e) { Log.Error("excel open", e); return false; }
    }
}


/// <summary>🛡 Crash-loop guard: the file being read is written down; if Nova closes while reading it, it is skipped from the next start.</summary>
static class ReadGuard
{
    static string NowPath => Path.Combine(Paths.Logs, "reading-now.txt");
    static string BadPath => Path.Combine(Paths.Logs, "reading-crashed.txt");
    static HashSet<string> bad;

    public static void Begin(string path) { try { File.WriteAllText(NowPath, path); } catch { } }
    public static void End() { try { File.Delete(NowPath); } catch { } }

    /// <summary>Called once at start: the file Nova was reading when it closed goes on the skip list.</summary>
    public static void AtStart()
    {
        try
        {
            if (!File.Exists(NowPath)) return;
            var p = File.ReadAllText(NowPath).Trim();
            File.Delete(NowPath);
            if (p.Length == 0) return;
            File.AppendAllLines(BadPath, new[] { p });
            Log.Warn("Folder index", $"⚠ Nova closed while reading “{p}” — this file is skipped from now on");
        }
        catch { }
    }

    public static bool Crashed(string path)
    {
        try
        {
            bad ??= File.Exists(BadPath) ? new HashSet<string>(File.ReadAllLines(BadPath), StringComparer.OrdinalIgnoreCase) : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return bad.Contains(path);
        }
        catch { return false; }
    }
}
