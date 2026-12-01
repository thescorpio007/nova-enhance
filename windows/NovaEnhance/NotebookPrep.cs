using System.Text;

namespace NovaEnhance;

/// <summary>
/// 📓 Prepare NotebookLM sources (Option B). Consumer NotebookLM has no API, so Nova gathers each project's material into a
/// per-project folder under Documents\Nova Enhance\NotebookLM\&lt;project&gt;: the project's folder addresses (local / server /
/// Google Drive) as a README, plus each Nova conversation about that project exported as a readable .md. The user then adds
/// them to the matching notebook in a couple of clicks (NotebookLM imports from Drive / a folder). Designed by A.HAMROUNI
/// </summary>
static class NotebookPrep
{
    public static string Root { get { var d = Path.Combine(Paths.Root, "NotebookLM"); Directory.CreateDirectory(d); return d; } }

    static string Safe(string s) => string.Join("_", (s ?? "project").Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.');

    /// <summary>Builds the per-project folders. Returns a short report of what was written.</summary>
    public static string PrepareAll(Action<string> progress = null)
    {
        var projects = Projects.All().Where(p => p.Code.Length > 0).ToList();
        var convs = Conversations.All();
        int projectsDone = 0, convsWritten = 0;
        foreach (var p in projects)
        {
            progress?.Invoke($"📁 {p.Code}…");
            var dir = Path.Combine(Root, Safe(p.Code + (p.Name.Length > 0 && !p.Name.Equals(p.Code, StringComparison.OrdinalIgnoreCase) ? " - " + p.Name : "")));
            Directory.CreateDirectory(dir);

            // README: where this project's source documents live (so NotebookLM can import them from Drive / the folder)
            var rm = new StringBuilder();
            rm.AppendLine($"# {p.Code} — {p.Name}").AppendLine().AppendLine("Nova gathered this project's material for your NotebookLM notebook.").AppendLine();
            rm.AppendLine("## Where the documents are").AppendLine();
            var folders = p.Sources.Count > 0 ? p.Sources.Select(s => s.Path) : p.Folders;
            foreach (var f in folders.Where(f => !string.IsNullOrWhiteSpace(f)))
                rm.AppendLine($"- {(Projects.ReadAll.IsNetwork(f) ? "🏢 server" : "💻 local")}: `{f}`");
            rm.AppendLine().AppendLine("Add these folders (or their files) to the notebook — in NotebookLM, **+ Add source → Google Drive**, or drag the files in. This file and the conversations next to it can be added directly.").AppendLine();

            // the Nova conversations about this project, as readable markdown
            int n = 0;
            foreach (var it in convs)
            {
                if (Projects.ForText((it.Title ?? "") + " " + (it.Preview ?? ""))?.Code != p.Code) continue;
                try
                {
                    var c = it.NovaChat ? Conversations.FromNovaChat(it.Path) : Conversations.Load(it.Path);
                    if (c == null || c.Msgs.Count == 0) continue;
                    var md = ConversationMd(c);
                    File.WriteAllText(Path.Combine(dir, Safe((c.Title.Length > 0 ? c.Title : "conversation") + " - " + c.Created.ToString("yyyy-MM-dd")) + ".md"), md);
                    n++; convsWritten++;
                }
                catch { }
                if (n >= 100) break;
            }
            rm.AppendLine($"## Conversations included: {n}");
            File.WriteAllText(Path.Combine(dir, "_README.md"), rm.ToString());
            projectsDone++;
        }
        return $"✓ {projectsDone} project folder(s) ready in {Root} · {convsWritten} conversation(s) exported. Open NotebookLM, open the matching notebook, and add the folder / files from here (or from Google Drive if this is in your synced folder).";
    }

    static string ConversationMd(Conversation c)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {c.Title}").AppendLine($"_{c.Kind} · {c.Created:yyyy-MM-dd HH:mm}_").AppendLine();
        foreach (var m in c.Msgs)
        {
            sb.AppendLine(m.Role == "nova" ? $"**Nova ({m.Ai}):**" : "**Me:**").AppendLine();
            sb.AppendLine(m.Text?.Trim()).AppendLine();
            if (m.Src is { Count: > 0 })
            {
                sb.AppendLine("Sources:");
                foreach (var s in m.Src) sb.AppendLine($"- {s.Title}{(s.Path.Length > 0 ? $" (`{s.Path}`)" : "")}");
                sb.AppendLine();
            }
        }
        sb.AppendLine("---").AppendLine("_Prepared by Nova Enhance for NotebookLM · Designed by A.HAMROUNI_");
        return sb.ToString();
    }
}
