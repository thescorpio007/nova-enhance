using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace NovaEnhance;

/// <summary>
/// 🔎 Which file is open in that app, exactly. Reads the open-file HANDLE of a viewer/editor process (PDF-XChange, Acrobat,
/// Foxit, Word, Excel…) and resolves its real path — local or network (\\192.168.1.16\…) — so Nova works on the file already
/// open with no "Where is…?" dialog and no upload. Returns null on anything unexpected, so the caller just falls back to the
/// old name/index lookup. All read-only. Designed by A.HAMROUNI
/// </summary>
static class OpenDoc
{
    // ── Win32 ───────────────────────────────────────────────────────────────
    [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int ret);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool DuplicateHandle(IntPtr srcProc, IntPtr src, IntPtr dstProc, out IntPtr dst, int access, bool inherit, int opts);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] static extern int GetFileType(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern int GetFinalPathNameByHandle(IntPtr h, StringBuilder path, int len, int flags);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    const int SystemExtendedHandleInformation = 0x40;
    const int DUPLICATE_SAME_ACCESS = 0x2;
    const int PROCESS_DUP_HANDLE = 0x40;
    const int FILE_TYPE_DISK = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEM_HANDLE_EX
    {
        public IntPtr Object;
        public IntPtr ProcessId;
        public IntPtr Handle;
        public uint GrantedAccess;
        public ushort CreatorBackTraceIndex;
        public ushort ObjectTypeIndex;
        public uint HandleAttributes;
        public uint Reserved;
    }

    /// <summary>The PID that owns a window.</summary>
    public static int Pid(IntPtr window)
    {
        if (window == IntPtr.Zero) return 0;
        GetWindowThreadProcessId(window, out var pid);
        return (int)pid;
    }

    /// <summary>The PDF open in that process (matching nameHint when given), or null.</summary>
    public static string PdfInProcess(int pid, string nameHint = "") =>
        FileInProcess(pid, nameHint, new[] { ".pdf" });

    /// <summary>
    /// The file open in that process that matches nameHint (or, if none given, the single/newest file of the wanted kinds).
    /// Read-only: it duplicates the handle only to read the path, never to touch the file.
    /// </summary>
    public static string FileInProcess(int pid, string nameHint, string[] exts)
    {
        if (pid <= 0 || pid == Environment.ProcessId) return null;
        var bare = nameHint ?? "";
        try
        {
            var hits = PathsOpenBy(pid, exts);
            if (hits.Count == 0) return null;
            if (bare.Length > 0)
            {
                var want = Path.GetFileNameWithoutExtension(bare);
                var m = hits.FirstOrDefault(p => Path.GetFileNameWithoutExtension(p).Equals(want, StringComparison.OrdinalIgnoreCase))
                     ?? hits.FirstOrDefault(p => Path.GetFileNameWithoutExtension(p).StartsWith(want, StringComparison.OrdinalIgnoreCase));
                if (m != null) return m;
            }
            // No hint, or no name match: if exactly one file of the wanted kind is open, it is the one; else the most recently written.
            if (hits.Count == 1) return hits[0];
            return hits.OrderByDescending(p => { try { return File.GetLastWriteTimeUtc(p); } catch { return DateTime.MinValue; } }).First();
        }
        catch (Exception e) { Log.Warn("open doc", e.Message); return null; }
    }

    /// <summary>Every on-disk file of the wanted extensions that the process currently holds open. Best-effort, read-only.</summary>
    public static List<string> PathsOpenBy(int pid, string[] exts)
    {
        var res = new List<string>();
        var self = GetCurrentProcess();
        IntPtr proc = OpenProcess(PROCESS_DUP_HANDLE, false, pid);
        if (proc == IntPtr.Zero) return res;   // not enough rights (e.g. elevated viewer): caller falls back
        IntPtr buf = IntPtr.Zero;
        try
        {
            int len = 1 << 20, ret;
            while (true)
            {
                buf = Marshal.AllocHGlobal(len);
                int st = NtQuerySystemInformation(SystemExtendedHandleInformation, buf, len, out ret);
                if (st == 0) break;
                Marshal.FreeHGlobal(buf); buf = IntPtr.Zero;
                if (unchecked((uint)st) == 0xC0000004 && ret > 0) { len = ret + (1 << 16); continue; }   // STATUS_INFO_LENGTH_MISMATCH
                if (unchecked((uint)st) == 0xC0000004) { len *= 2; if (len > (1 << 27)) return res; continue; }
                return res;
            }

            IntPtr p = buf;
            long count = IntPtr.Size == 8 ? Marshal.ReadInt64(p) : Marshal.ReadInt32(p);
            p += IntPtr.Size * 2;   // count + reserved, pointer-sized
            int entrySize = Marshal.SizeOf<SYSTEM_HANDLE_EX>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (long i = 0; i < count; i++)
            {
                var e = Marshal.PtrToStructure<SYSTEM_HANDLE_EX>(p + (int)(i * entrySize));
                if ((int)e.ProcessId != pid) continue;
                IntPtr dup;
                if (!DuplicateHandle(proc, e.Handle, self, out dup, 0, false, DUPLICATE_SAME_ACCESS)) continue;
                try
                {
                    if (GetFileType(dup) != FILE_TYPE_DISK) continue;   // skip pipes/sockets/consoles (and the NtQueryObject hang they cause)
                    var sb = new StringBuilder(600);
                    int n = GetFinalPathNameByHandle(dup, sb, sb.Capacity, 0);
                    if (n <= 0 || n >= sb.Capacity) continue;
                    var path = Dos(sb.ToString());
                    if (path.Length == 0) continue;
                    var ext = Path.GetExtension(path);
                    if (exts != null && exts.Length > 0 && !exts.Any(x => x.Equals(ext, StringComparison.OrdinalIgnoreCase))) continue;
                    if (seen.Add(path) && File.Exists(path)) res.Add(path);
                }
                finally { CloseHandle(dup); }
            }
        }
        catch (Exception e) { Log.Warn("open doc", "scan: " + e.Message); }
        finally { if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf); CloseHandle(proc); }
        return res;
    }

    /// <summary>\\?\C:\x → C:\x · \\?\UNC\server\share\x → \\server\share\x.</summary>
    static string Dos(string p)
    {
        if (string.IsNullOrEmpty(p)) return "";
        if (p.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + p.Substring(8);
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) return p.Substring(4);
        return p;
    }
}
