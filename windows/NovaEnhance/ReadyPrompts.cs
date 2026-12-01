using System.Text.Json.Nodes;

namespace NovaEnhance;

/// <summary>
/// ✨ Ready prompts — one-tap prompt chips shown above every ask box, tailored to the user's field and the current subject.
/// The user sees, edits, adds, reorders, turns on/off and pins them in Settings → ✦ Ready prompts. Stored with the brain so
/// they sync to the phone and ride in the backup. Designed by A.HAMROUNI
/// </summary>
static class ReadyPrompts
{
    public class P
    {
        public string Id = Guid.NewGuid().ToString("N")[..8];
        public string Chip = "";     // short label on the chip
        public string Text = "";     // the full prompt, with [code] [project] [tower] [zone] [Division xx]
        public bool On = true;
        public bool Pin = false;
        public string Tags = "";     // when it's most relevant: submittal drawing spec email rfi (space-separated); "" = always
        public JsonObject Json() => new() { ["id"] = Id, ["chip"] = Chip, ["text"] = Text, ["on"] = On, ["pin"] = Pin, ["tags"] = Tags };
        public static P From(JsonObject o) => new()
        {
            Id = o["id"]?.ToString() ?? Guid.NewGuid().ToString("N")[..8],
            Chip = o["chip"]?.ToString() ?? "", Text = o["text"]?.ToString() ?? "",
            On = o["on"]?.GetValue<bool>() ?? true, Pin = o["pin"]?.GetValue<bool>() ?? false, Tags = o["tags"]?.ToString() ?? ""
        };
    }

    static readonly (string Chip, string Text, string Tags)[] Defaults =
    {
        ("⚖ Review submittal vs contract", "Act as a design-coordination architect and review this submittal for contractual compliance. First identify its type, reference and revision. Find the governing contract documents — specification section (Division/clause), the latest IFC drawings, the Particular Technical Conditions (PTCs), the approved makes/vendor list, the BOQ item and any authority requirement (ADCD / Estidama / DCD) — using only the latest approved / IFC revision (flag it if only an older one is found). Produce a compliance table: Requirement | Specified value + source [n] (doc, clause/sheet, rev, page) | Submitted value | ✓ / ✗ / ⚠ | Comment — covering material/standard, model & manufacturer vs approved makes, dimensions, ratings (fire, acoustic, thermal, structural), finishes, testing/certificates and PTC conditions. Then give (a) a verdict with a recommended review code (1 Approved / 2 Approved as noted / 3 Revise & resubmit / 4 Rejected) and the reason, (b) the deviations, and (c) the missing documents or clarifications. For every requirement give a clickable source link that opens the document at the exact page/sheet, and show the page next to each citation. Quote exact values, cite every requirement to its source [n], never invent a clause/value/location, and write \"(not found in your data)\" for anything not found.", "submittal spec contract"),
        ("📎 Latest approved rev", "Find the latest approved revision of [code] and give me the download link.", "submittal drawing"),
        ("📑 Docs referenced", "List every document this submittal references, and show which are IFC-approved (Code 1–2) vs pending, with links.", "submittal"),
        ("⏳ Outstanding submittals", "Show all outstanding submittals in [project] still waiting for MZA DC response, oldest first.", ""),
        ("⚖ Check vs spec", "Check this submittal against the project specification (Division [xx]) and list any non-compliance with the clause reference.", "submittal spec"),
        ("🔁 Compare revisions", "Compare Rev00 and Rev01 of [code] and summarise exactly what changed.", "drawing submittal"),
        ("📜 Contract + authority", "Does this material comply with the contract requirements and the authority (ADCD / Estidama)? Cite the clause.", "submittal spec"),
        ("🔀 Find clashes", "Find clashes between this architectural detail and the latest structural / MEP IFC for the same zone and level.", "drawing"),
        ("❓ RFI status", "List the RFIs raised on [tower / area], their status, and their impact on the IFC set.", "rfi"),
        ("✍ Reply to DC", "Draft a reply to the Document Controller requesting the latest IFC set for [zone], referencing [code].", "email"),
        ("📧 Thread action", "Summarise this email thread and tell me what action is needed from me, and by when.", "email"),
        ("📊 DD status note", "Build a short Design Development status note for [project]: approved, pending and overdue submittals with dates.", ""),
        ("🧩 Coordination log", "Give me a coordination log of open items across architectural, structural and MEP for [tower].", ""),
    };

    static List<P> defaultsList() => Defaults.Select(d => new P { Chip = d.Chip, Text = d.Text, Tags = d.Tags }).ToList();

    public static List<P> All()
    {
        try
        {
            var raw = Store.Str("win_readyprompts", "");
            if (string.IsNullOrWhiteSpace(raw)) return defaultsList();
            var a = JsonNode.Parse(raw) as JsonArray ?? new();
            var list = a.OfType<JsonObject>().Select(P.From).ToList();
            return list.Count > 0 ? list : defaultsList();
        }
        catch { return defaultsList(); }
    }

    public static void Save(List<P> list)
    {
        Store.Set("win_readyprompts", new JsonArray(list.Select(p => (JsonNode)p.Json()).ToArray()).ToJsonString());
    }

    public static void Reset() => Store.Set("win_readyprompts", "");

    /// <summary>The ordered chips to show for a subject: pinned first, then matching the subject tags, then the rest; off ones skipped.</summary>
    public static List<P> ForSubject(string subjectTags)
    {
        var tags = (subjectTags ?? "").ToLowerInvariant();
        bool Match(P p) => p.Tags.Length == 0 || p.Tags.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(t => tags.Contains(t));
        var on = All().Where(p => p.On).ToList();
        int Rank(P p) => p.Pin ? 0 : Match(p) ? 1 : 2;
        return on.OrderBy(Rank).ToList();   // stable: keeps the user's own order within each rank
    }

    /// <summary>The chips as JSON for the chat / ask boxes, with [project] pre-filled when known.</summary>
    public static JsonArray ForWeb(string subjectTags, string project = "", string code = "")
    {
        var arr = new JsonArray();
        foreach (var p in ForSubject(subjectTags))
        {
            var text = p.Text;
            if (project.Length > 0) text = text.Replace("[project]", project);
            if (code.Length > 0) text = text.Replace("[code]", code);
            arr.Add(new JsonObject { ["chip"] = p.Chip, ["text"] = text });
        }
        return arr;
    }
}
