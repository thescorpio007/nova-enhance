using System.Text.Json.Nodes;

namespace NovaEnhance;

/// <summary>
/// 🙅 "Not my action" — an email that is informational or clearly owned by someone else (e.g. the Document Controller
/// confirming "Proceed" while leaving the addressee list unchanged). It is marked done with that reason in Nova's own
/// store (Outlook is never touched), the brain learns the pattern, and an AI pass can confirm it and pre-flag likely ones.
/// Designed by A.HAMROUNI
/// </summary>
static class NotMine
{
    /// <summary>When on, marking "Not my action" also reads the email with the AI to learn WHY (one small call). Off = offline learning only.</summary>
    public static bool LearnWithAi { get => Store.Bool("win_notmine_ai", true); set => Store.SetBool("win_notmine_ai", value); }

    static readonly string[] ConfirmWords = { "proceed", "approved", "approve", "noted", "no objection", "acknowledged", "for your information", "fyi", "for information", "no action", "well received", "received with thanks", "closed", "confirmed" };
    static readonly string[] DcHints = { "document control", "doc control", "controller", "dc team", "aconex", "thinkproject", "asite" };

    /// <summary>A quick, offline guess (no AI): short reason if this email is probably not the user's to action, else "".</summary>
    public static string Likely(MailHit h)
    {
        if (h == null || h.Sent) return "";
        var inTo = BriefLogic.InTo(h);
        var body = (h.FirstLines(600) ?? "").ToLowerInvariant();
        var from = ((h.FromName ?? "") + " " + (h.FromAddr ?? "")).ToLowerInvariant();
        bool fromDc = DcHints.Any(from.Contains);
        bool confirm = ConfirmWords.Any(body.Contains);
        bool veryShort = body.Replace(" ", "").Length < 60;
        // Only in Cc (not addressed to me), and the message reads like a confirmation / FYI, or comes from the document controller.
        if (!inTo && (confirm || veryShort || fromDc)) return fromDc ? "from Document Control · you're only in Cc" : confirm ? "a confirmation · you're only in Cc" : "you're only in Cc";
        // Addressed to me but a pure confirmation from the DC that needs nothing from me.
        if (fromDc && confirm) return "Document Control confirmation — nothing needed from you";
        return "";
    }

    /// <summary>
    /// The AI reads From / To / Cc / body and judges whether the email needs the user's action.
    /// Returns (notYours, oneLineReason). Also appended to the brain so Nova learns.
    /// </summary>
    public static async Task<(bool NotYours, string Reason)> Review(MailHit h, CancellationToken ct = default)
    {
        var sys = "You decide whether an email needs ACTION from the reader (an architect / design coordinator), or is informational / owned by someone else " +
                  "(e.g. a Document Controller confirming \"Proceed\" or \"Code 2\", a reply where the reader is only in Cc, an FYI, a forward for the record). " +
                  "The reader is: " + Me.Name + " <" + string.Join(", ", Me.Addrs) + ">." + LearnedContext() + " " +
                  "Answer ONLY compact JSON: {\"mine\":true|false,\"reason\":\"max 12 words\"}. mine=false means it is NOT the reader's action.";
        var user = $"From: {h.FromName} <{h.FromAddr}>\nTo: {h.To}\nCc: {h.Cc}\nSubject: {h.Subject}\n\n{h.FirstLines(1200)}";
        try
        {
            var raw = await Ai.Chat(sys, user, fast: true, json: true, ct: ct);
            var o = JsonNode.Parse(raw) as JsonObject;
            bool mine = o?["mine"]?.GetValue<bool>() ?? true;
            var reason = o?["reason"]?.ToString() ?? "";
            if (!mine) Learn($"\"{Outstanding.NormSubject(h.Subject)}\" from {h.FromName} — {reason}");
            return (!mine, reason);
        }
        catch (Exception e) { Log.Warn("not my action", e.Message); return (false, ""); }
    }

    /// <summary>The patterns Nova has learned (shown in the Brain conversation, and given to the AI as context).</summary>
    public static List<string> Lessons()
    {
        try { return (JsonNode.Parse(Store.Str("win_notmine", "[]")) as JsonArray ?? new()).Select(x => x!.ToString()).ToList(); }
        catch { return new(); }
    }
    static void Learn(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        var a = Lessons();
        if (a.Contains(line)) return;
        a.Add(line);
        Store.Set("win_notmine", new JsonArray(a.TakeLast(200).Select(x => (JsonNode)x).ToArray()).ToJsonString());
    }

    /// <summary>The learned patterns, as a short block to give the AI as context so it keeps getting better.</summary>
    static string LearnedContext()
    {
        var l = Lessons();
        return l.Count == 0 ? "" :
            "\nPatterns you already learned from THIS user (apply them):\n- " + string.Join("\n- ", l.TakeLast(40));
    }

    /// <summary>
    /// The user has just decided this email is NOT their action. The AI reads From / To / Cc / body carefully and
    /// returns a short reason WHY (who owns it / why nothing is needed), and Nova learns a reusable rule from it,
    /// so next time it can pre-flag and explain similar emails. Returns the plain reason to show the user.
    /// </summary>
    public static async Task<string> Explain(MailHit h, CancellationToken ct = default)
    {
        var sys = "An architect / design coordinator has decided this email does NOT need their action. " +
                  "Read From / To / Cc / Subject / body carefully and say WHY it is not their action — who it belongs to " +
                  "(e.g. the Document Controller, another discipline), or why nothing is needed (a confirmation / \"Proceed\" / \"Code 2\", " +
                  "the reader is only in Cc, an FYI, a forward for the record, already answered). " +
                  "The reader is: " + Me.Name + " <" + string.Join(", ", Me.Addrs) + ">." + LearnedContext() + " " +
                  "Answer ONLY compact JSON: {\"reason\":\"max 14 words, plain English\",\"rule\":\"a short reusable pattern, max 12 words\"}.";
        var user = $"From: {h.FromName} <{h.FromAddr}>\nTo: {h.To}\nCc: {h.Cc}\nSubject: {h.Subject}\n\n{h.FirstLines(1500)}";
        try
        {
            var raw = await Ai.Chat(sys, user, fast: true, json: true, ct: ct);
            var o = JsonNode.Parse(raw) as JsonObject;
            var reason = (o?["reason"]?.ToString() ?? "").Trim();
            var rule = (o?["rule"]?.ToString() ?? "").Trim();
            if (rule.Length > 0) Learn($"\"{Outstanding.NormSubject(h.Subject)}\" from {h.FromName} — {rule}");
            return reason;
        }
        catch (Exception e) { Log.Warn("not my action explain", e.Message); return ""; }
    }

    /// <summary>Marks it done with the reason (Outlook untouched), learns the offline pattern now, and (if runAi) reads it with the AI to learn WHY.</summary>
    public static void Mark(MailHit h, bool runAi = true)
    {
        Outstanding.MarkHandled(h, true, "not my action");
        Work.LogMail(h, "🙅 Not my action");
        // Learn immediately from the user's decision — works even with no AI or quota out.
        var off = Likely(h);
        if (off.Length > 0) Learn($"\"{Outstanding.NormSubject(h.Subject)}\" from {h.FromName} — {off}");
        // Then read it carefully with the AI to learn the real reason (background; respects quota — just skips on failure).
        if (runAi && LearnWithAi && Store.AiSeesFull) _ = Task.Run(async () => { try { await Explain(h); } catch { } });
    }
}
