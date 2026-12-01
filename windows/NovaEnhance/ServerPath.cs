using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace NovaEnhance;

/// <summary>
/// 🖧 Office folders by UNC, not by drive letter. Nova reaches S: / O: / N: through the real network path
/// (\\192.168.1.16\MZA-Site Projects\…) instead of the mapped drive letter, because the letter drops the moment the VPN
/// drops ("the folder S:\ no longer exists") and often stays disconnected after it comes back, while the UNC path keeps
/// working. The letter→UNC map is read live from Windows (WNetGetConnection, the share each mapped drive points at), so
/// nothing is hard-coded; it is cleared on every VPN reconnect so a stale mapping is never trusted. All read-only.
/// Designed by A.HAMROUNI
/// </summary>
static class ServerPath
{
    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    static extern int WNetGetConnection(string localName, StringBuilder remoteName, ref int length);

    const int NO_ERROR = 0;

    // "S:" (upper) → "\\192.168.1.16\MZA-Site Projects"  ·  "" means "this letter is not a network drive".
    static readonly ConcurrentDictionary<string, string> uncOf = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Forget every cached letter→UNC mapping (called when the VPN reconnects, so a new mapping is read fresh).</summary>
    public static void Forget() => uncOf.Clear();

    /// <summary>The UNC share a mapped drive letter points at (\\server\share), or "" when the letter is not a network drive.</summary>
    static string UncRoot(string letter)
    {
        return uncOf.GetOrAdd(letter, l =>
        {
            try
            {
                var sb = new StringBuilder(600);
                int len = sb.Capacity;
                int rc = WNetGetConnection(l, sb, ref len);
                if (rc == NO_ERROR && sb.Length > 0 && sb[0] == '\\') return sb.ToString().TrimEnd('\\');
            }
            catch { }
            return "";
        });
    }

    /// <summary>
    /// A drive-letter path on a network drive → its UNC form (\\server\share\rest); any other path is returned unchanged.
    /// So S:\MZA-Site Projects\… becomes \\192.168.1.16\…\… and survives a VPN reconnect.
    /// </summary>
    public static string ToUnc(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        var m = Regex.Match(path, @"^([A-Za-z]):\\(.*)$", RegexOptions.Singleline);
        if (!m.Success) return path;                      // already UNC, \\?\, or relative — leave it
        var root = UncRoot(m.Groups[1].Value + ":");
        if (root.Length == 0) return path;                // a real local drive (C:, D:…) — leave it
        var rest = m.Groups[2].Value;
        return rest.Length > 0 ? root + "\\" + rest : root;
    }

    /// <summary>True when the path points at a mapped network drive (S:/O:/N:…), i.e. an office-server file.</summary>
    public static bool IsServerDrive(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var m = Regex.Match(path, @"^([A-Za-z]):\\");
        return m.Success && UncRoot(m.Groups[1].Value + ":").Length > 0;
    }

    /// <summary>A quick reachability check (no reading): does this file/folder, by its UNC form, exist right now?</summary>
    public static bool Reachable(string path)
    {
        try
        {
            var u = ToUnc(path);
            return File.Exists(u) || Directory.Exists(u) || File.Exists(FileCheck.Exact(u)) || Directory.Exists(FileCheck.Exact(u));
        }
        catch { return false; }
    }
}
