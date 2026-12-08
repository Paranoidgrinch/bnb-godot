using RogueDeck.Run;

namespace BnbGodot;

// What every named thing in the game MEANS, in one lookup.
//
// A player meets a word — "Paperwork", "Ratified", "Still in Force", "Gate: Half-Raised" — on a card, on an
// enemy's chip, in an intent, in a shop. The name alone is a riddle, and the explanation exists (statuses carry
// a DescriptionKey, cards and relics carry their rules text in the presentation manifest); it just was not
// reaching the hover. This is the layer that puts it there: ask it about an id, or hand it any piece of text
// and it names the terms that text uses.
//
// Built once per game document, off the blueprint rather than off a live fight, so it answers the same
// question on the map, in a shop and in combat.
public static class Glossary
{
    private static readonly Dictionary<string, string> ById = new(StringComparer.Ordinal);

    // Every term the glossary can spot inside a sentence, longest name first — so "Seal Intact" is matched
    // before the "Seal" inside it and the player is told the more specific thing.
    private static readonly List<(string Name, string Explanation)> Terms = [];

    private static readonly Dictionary<string, IReadOnlyList<string>> Memo = new(StringComparer.Ordinal);

    // A term's explanation by the NAME it is written under ("Seal Intact" ⇒ "Seal Intact — …"), for the hover
    // over one highlighted word. Case-insensitive, because a sentence capitalises a term where it starts.
    private static readonly Dictionary<string, string> ByName = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, IReadOnlyList<(int At, int Length, string Name)>> SpanMemo = new(StringComparer.Ordinal);

    private static string _builtFor = "";

    // THE ENGINE'S OWN STATUSES carry localisation keys, not words ("status.standard.stun.name"): BnB names most of
    // them itself, but a few reach the screen as they are (audit 2026-12-08: a buried hero wore
    // "status.standard.stun.name"). A key is read as a word here; anything else passes through unchanged.
    private static readonly Dictionary<string, string> EngineWords = new(StringComparer.Ordinal)
    {
        ["status.standard.stun.name"] = "Stunned",
        ["status.standard.stun.description"] = "Loses its next turn.",
    };

    public static string Readable(string? key)
    {
        if (string.IsNullOrEmpty(key) || !key.StartsWith("status.", StringComparison.Ordinal))
            return key ?? "";
        if (EngineWords.TryGetValue(key, out var word))
            return word;
        var parts = key.Split('.');
        if (parts.Length >= 3 && parts[^1] == "description")
            return "";
        var stem = parts.Length >= 3 ? parts[^2] : key;
        return stem.Length == 0 ? key : char.ToUpperInvariant(stem[0]) + stem[1..].Replace('_', ' ');
    }

    public static void Build(RunBlueprint blueprint)
    {
        ArgumentNullException.ThrowIfNull(blueprint);
        var stamp = $"{blueprint.Statuses.Count}/{blueprint.Cards.Count}/{blueprint.Relics.Count}";
        if (_builtFor == stamp)
            return;
        _builtFor = stamp;
        ById.Clear();
        Terms.Clear();
        Memo.Clear();
        ByName.Clear();
        SpanMemo.Clear();

        foreach (var status in blueprint.Statuses)
        {
            var name = Trimmed(status.NameKey) ?? status.Id;
            var rules = Trimmed(status.DescriptionKey);
            if (rules is null)
                continue;
            ById[status.Id] = $"{name} — {rules}";
            Terms.Add((name, $"{name} — {rules}"));
        }

        // Cards and relics explain themselves through the presentation manifest, which is where this game keeps
        // its rules text. A card named in an event ("gain a Citation") then hovers as its own rules.
        foreach (var (id, entry) in blueprint.Presentation.Cards)
            Note(id, blueprint.Cards.FirstOrDefault(c => c.Id == id)?.NameKey, entry.FlavorText);
        foreach (var (id, entry) in blueprint.Presentation.Relics)
            Note(id, blueprint.Relics.FirstOrDefault(r => r.Id == id)?.DisplayName, entry.FlavorText);

        Terms.Sort((a, b) => b.Name.Length.CompareTo(a.Name.Length));
        foreach (var (name, explanation) in Terms)
            ByName.TryAdd(name, explanation);
    }

    private static void Note(string id, string? name, string? rules)
    {
        var text = Trimmed(rules);
        var title = Trimmed(name);
        if (text is null || title is null)
            return;
        ById.TryAdd(id, $"{title} — {text}");
        Terms.Add((title, $"{title} — {text}"));
    }

    // What one named thing is, by its id ("paperwork" ⇒ "Paperwork — At the end of its turn…"). Null if the
    // document never said.
    public static string? Of(string id) => ById.GetValueOrDefault(id);

    // Every term this piece of text USES, as explanation lines — the glossary for a card's rules, an intent, an
    // event's offer. Capped, because a tooltip nobody finishes reading explains nothing; the longest names win,
    // which is also the most specific reading of the sentence.
    public static IReadOnlyList<string> In(string? text, int limit = 5)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];
        // The same card, the same status and the same intent are looked up again on every redraw, and a lookup
        // reads every term the document knows. Remember the answer instead.
        var key = $"{limit}|{text}";
        if (Memo.TryGetValue(key, out var remembered))
            return remembered;
        var found = new List<string>();
        var claimed = new List<string>();
        foreach (var (name, explanation) in Terms)
        {
            if (found.Count >= limit)
                break;
            if (name.Length < 4 || !Mentions(text, name))
                continue;
            // A longer term already covering this one has spoken for it ("Seal Intact" swallows "Seal").
            if (claimed.Any(c => c.Contains(name, StringComparison.OrdinalIgnoreCase)))
                continue;
            claimed.Add(name);
            if (!found.Contains(explanation, StringComparer.Ordinal))
                found.Add(explanation);
        }
        Memo[key] = found;
        return found;
    }

    // The NAMES of every term this text uses, for the clerk who underlines them on a card. The same reading as
    // In — longest names first, a longer term speaking for the shorter one inside it — but not capped: every
    // term on a card is underlined, not just the five a tooltip has room for.
    public static IReadOnlyList<string> NamesIn(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];
        var key = $"names|{text}";
        if (Memo.TryGetValue(key, out var remembered))
            return remembered;
        var found = new List<string>();
        foreach (var (name, _) in Terms)
        {
            if (name.Length < 4 || !Mentions(text, name))
                continue;
            if (found.Any(c => c.Contains(name, StringComparison.OrdinalIgnoreCase)))
                continue;
            found.Add(name);
        }
        Memo[key] = found;
        return found;
    }

    // What one highlighted word means: the explanation of the term written under that name, or null.
    public static string? Term(string name) => ByName.GetValueOrDefault(name.Trim());

    // WHERE the terms stand in a text: every occurrence of every term NamesIn finds, as character spans in
    // reading order, none overlapping (a longer term claims its characters first). The card's clerk underlines
    // these spans and the rich-text labels tint them; both must agree on what counts as a term.
    public static IReadOnlyList<(int At, int Length, string Name)> Spans(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];
        if (SpanMemo.TryGetValue(text, out var remembered))
            return remembered;
        var claimed = new bool[text.Length];
        var spans = new List<(int At, int Length, string Name)>();
        foreach (var name in NamesIn(text))
        {
            var from = 0;
            while (from < text.Length)
            {
                var at = text.IndexOf(name, from, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                    break;
                from = at + 1;
                var end = at + name.Length;
                if ((at > 0 && char.IsLetter(text[at - 1])) || (end < text.Length && char.IsLetter(text[end])))
                    continue;
                if (claimed[at] || claimed[end - 1])
                    continue;
                for (var k = at; k < end; k++)
                    claimed[k] = true;
                spans.Add((at, name.Length, name));
            }
        }
        spans.Sort((a, b) => a.At.CompareTo(b.At));
        SpanMemo[text] = spans;
        return spans;
    }

    // A whole-word match, so "Seal" is not found inside "Sealed" and "Doubt" not inside "Doubtful".
    private static bool Mentions(string text, string name)
    {
        var from = 0;
        while (from < text.Length)
        {
            var at = text.IndexOf(name, from, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
                return false;
            var before = at == 0 || !char.IsLetter(text[at - 1]);
            var afterAt = at + name.Length;
            var after = afterAt >= text.Length || !char.IsLetter(text[afterAt]);
            if (before && after)
                return true;
            from = at + 1;
        }
        return false;
    }

    // One tooltip. ⚠ SINCE 2026-11-25 A TOOLTIP THAT HAS WORDS OF ITS OWN DOES NOT SPELL OUT THE TERMS IN THEM
    // (playtest: "the relic list writes every keyword out in full"). The tooltip tints each term it uses and
    // explains a term only while the pointer is on that word (Tooltips, Keywords) — so `own` comes back as it
    // is. Only a hover with nothing of its own to say (`own` empty: the words are on the button itself, which
    // cannot tint a word) still lists what the words in `termsFrom` mean.
    public static string Explain(string? own, string? termsFrom = null)
    {
        if (!string.IsNullOrWhiteSpace(own))
            return own!.Trim();
        return string.Join("\n", In(termsFrom));
    }

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
