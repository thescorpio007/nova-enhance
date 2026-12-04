namespace NovaEnhance;

/// <summary>
/// 🪫 Reduce AI usage — one switch that sets every AI option to its lean value so the keys last far longer. Turning it ON
/// snapshots the current values and applies the conserve values; turning it OFF restores them. While ON the user can still
/// change any managed option (it just overrides, and sticks until the switch is turned off). Designed by A.HAMROUNI
/// </summary>
static class Conserve
{
    public static bool On => Store.Bool("win_conserve", false);
    public static string Level { get => Store.Str("win_conserve_lvl", "save"); set => Store.Set("win_conserve_lvl", value); }

    /// <summary>The lean value each managed option takes right now (for the "what it sets" summary and the greyed labels).</summary>
    public static bool AiSearchLean => Level == "balanced";   // save = off, balanced = on, full = user's own

    public static void Set(bool on)
    {
        if (on)
        {
            if (!On) Snapshot();     // remember the user's own values once, when turning ON
            Apply();
            Store.SetBool("win_conserve", true);
        }
        else
        {
            if (On) Restore();
            Store.SetBool("win_conserve", false);
        }
    }

    static void Snapshot()
    {
        Store.Set("pre_aisees", Store.AiSees);
        Store.SetBool("pre_smart", SmartSearch.On);
        Store.SetBool("pre_rank", SmartSearch.RankSees);
        Store.Set("pre_meaning", Semantic.By);
    }

    /// <summary>Apply the conserve values. Safe to call again when the level changes.</summary>
    public static void Apply()
    {
        if (Level == "full") { Restore(); return; }
        Store.AiSees = "C";                                // full email to the AI only when you tap it
        SmartSearch.On = AiSearchLean;                     // save = off, balanced = on
        SmartSearch.RankSees = false;
        if (Semantic.By != "local") Semantic.By = "off";   // stop the big Gemini embedding job (keep a local one if set)
        try { Semantic.Start(); } catch { }
    }

    static void Restore()
    {
        Store.AiSees = Store.Str("pre_aisees", "C");
        SmartSearch.On = Store.Bool("pre_smart", true);
        SmartSearch.RankSees = Store.Bool("pre_rank", true);
        Semantic.By = Store.Str("pre_meaning", "off");
        try { Semantic.Start(); } catch { }
    }
}

partial class SettingsForm
{
    const string ReduceSection = "🪫 Reduce AI usage";

    void ConservePage()
    {
        Note("One switch to make Nova lean on its own search and cache, and call the AI only when it truly needs to — so your Gemini keys last far longer and Nova stays fast. The options it manages stay visible but set to save quota; change any to override it.");

        page.Add(Th.Check("🪫 Reduce AI usage — " + (Conserve.On ? "ON" : "OFF"), Conserve.On, v => { Conserve.Set(v); Draw(ReduceSection); }));

        page.Add(Th.Section("How hard to conserve"));
        Opt(new[]
        {
            ("save", "◀ Save quota — most local, AI only when you ask (meaning search + AI search off)"),
            ("balanced", "Balanced — AI search on, meaning search off"),
            ("full", "Full AI — no limits (same as off)")
        }, Conserve.Level, v => { Conserve.Level = v; if (Conserve.On) { Conserve.Apply(); Draw(ReduceSection); } });

        page.Add(Th.Section("What it sets — change any on 3.1 Email & AI to override"));
        page.Add(Th.L("• What the AI may see → C (full email only when you tap it)", 10, Th.Muted));
        page.Add(Th.L("• AI search in every search → " + (Conserve.AiSearchLean ? "on" : "off"), 10, Th.Muted));
        page.Add(Th.L("• Meaning search → off (stops the big Gemini embedding job over your whole mailbox)", 10, Th.Muted));
        page.Add(Th.L("• Send only the relevant pages, text first — never the whole file", 10, Th.Muted));
        page.Add(Th.L("• Rotate across your keys, cache answers, and stop retrying when a key's quota is out", 10, Th.Muted));

        if (Conserve.On) Note("🪫 Reduce AI usage is ON — the options above are set to save quota. Open 3.1 Email & AI to change any (it will override until you turn this off). Estimated effect: far fewer Gemini calls, most answers served from Nova's own data.", Th.Good);
        else Note("Turn it on to apply all of the above at once. Your current settings are kept and restored when you turn it off.", Th.Muted);
    }
}
