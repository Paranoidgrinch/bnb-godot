using RogueDeck.Run;
using RogueDeck.Sandbox.Composition;
using RogueDeck.Sandbox.Run;

namespace BnbGodot;

// THE HEDGE WITCH'S RECIPE BOOK (hedge_witch_master.md v2 §9, §12) — what the pot makes, and which of its secrets the
// player has found. Read from Into the Pot's presentation (Witch/WitchRecipes in the content):
//   • EVERYDAY BREWING — the 35 family Brews, open from the start ("recipe:<fam>+<fam>+<fam>" = "Name|effect|id").
//   • THINGS THAT WORKED ONCE — the Hidden Recipes found ("hidden:<n>" = "Name|rare+<fam>+<fam>|effect|id").
//   • NOTES IN THE MARGIN — a clue for each one not yet found ("clue:<n>").
//
// Discovery is the player's KNOWLEDGE, kept in `user://recipes-v2.json` (v1's book numbered other recipes) — beside
// the archive's fund book and for the same reason (Archive.cs: the meta profile is snapshotted at a run's start and
// written back at its end). The engine never reads it: a recipe is found the first time its card is in her hand.
public sealed record FamilyRecipe(string Families, string Name, string Effect);
// Cards: the Rare's card id, then its two partner families.
public sealed record HiddenRecipe(int Number, string Name, IReadOnlyList<string> Cards, string Effect, string Clue, string BrewId);

public static class RecipeBook
{
    private const string PotAction = "cauldron_add";
    private const string Path = "user://recipes-v2.json";

    // ── the catalogue, from the game document ────────────────────────────────────────────────────────────

    public static IReadOnlyList<FamilyRecipe> Family(RunBlueprint blueprint) =>
        [.. Extra(blueprint)
            .Where(p => p.Key.StartsWith("recipe:", StringComparison.Ordinal))
            .Select(p => (Families: Short(p.Key["recipe:".Length..]), Said: Split(p.Value, 3)))
            .Select(r => new FamilyRecipe(r.Families, r.Said[0], r.Said[1]))
            .OrderBy(r => r.Name, StringComparer.Ordinal)];

    public static IReadOnlyList<HiddenRecipe> Hidden(RunBlueprint blueprint)
    {
        var extra = Extra(blueprint);
        return [.. extra
            .Where(p => p.Key.StartsWith("hidden:", StringComparison.Ordinal))
            .Select(p => (Number: int.Parse(p.Key["hidden:".Length..], System.Globalization.CultureInfo.InvariantCulture),
                Said: Split(p.Value, 4)))
            .Select(r => new HiddenRecipe(r.Number, r.Said[0], r.Said[1].Split('+'), r.Said[2],
                extra.GetValueOrDefault($"clue:{r.Number}") ?? "", r.Said[3]))
            .OrderBy(r => r.Number)];
    }

    public static bool HasCauldron(RunBlueprint blueprint) => Extra(blueprint).Count > 0;

    // One Brew's name and effect by its key ("recipe:…" or "thin:…").
    public static (string Name, string Effect)? Said(RunBlueprint blueprint, string key) =>
        Extra(blueprint).GetValueOrDefault(key) is { } said && Split(said, 3) is var parts ? (parts[0], parts[1]) : null;

    private static IReadOnlyDictionary<string, string> Extra(RunBlueprint blueprint) =>
        blueprint.Presentation.Cards.GetValueOrDefault(PotAction)?.Extra ?? new Dictionary<string, string>();

    private static string[] Split(string said, int parts)
    {
        var pieces = said.Split('|', parts);
        return [.. pieces, .. Enumerable.Repeat("", parts - pieces.Length)];
    }

    private static string Short(string families) =>
        string.Join(" + ", families.Split('+').Select(f => f.StartsWith("fam_", StringComparison.Ordinal)
            ? char.ToUpperInvariant(f[4]) + f[5..] : f));

    // ── the player's book ────────────────────────────────────────────────────────────────────────────────

    private static readonly HashSet<int> Found = [];
    private static bool _loaded;

    private static void Load()
    {
        if (_loaded)
            return;
        _loaded = true;
        if (!Godot.FileAccess.FileExists(Path))
            return;
        try
        {
            foreach (var n in System.Text.Json.JsonSerializer.Deserialize<int[]>(Godot.FileAccess.GetFileAsString(Path)) ?? [])
                Found.Add(n);
        }
        catch
        {
            // An unreadable book must never block playing, nor block filling itself again.
        }
    }

    private static void Save()
    {
        using var file = Godot.FileAccess.Open(Path, Godot.FileAccess.ModeFlags.Write);
        file?.StoreString(System.Text.Json.JsonSerializer.Serialize(Found.Order().ToArray()));
    }

    // ⚠ A ROBOT DOES NOT FILL A PLAYER'S BOOK (Archive.Robot): the probes record in memory and never write.
    private static bool? _robot;

    private static bool Robot => _robot ??= Godot.OS.GetCmdlineUserArgs().Any(a =>
        a.StartsWith("--sim", StringComparison.Ordinal) || a.StartsWith("--smoke", StringComparison.Ordinal));

    public static bool Discovered(int number)
    {
        Load();
        return Found.Contains(number);
    }

    public static int DiscoveredCount
    {
        get
        {
            Load();
            return Found.Count;
        }
    }

    // Called with every redraw of the run screen: a Hidden Recipe's card anywhere in her piles is a recipe made; the
    // first time it is seen it is news, and its name comes back for the screen to announce.
    public static string? Observe(RunPlayback? play, RunBlueprint blueprint)
    {
        if (play?.Seat?.Current is not { } fight)
            return null;
        var made = fight.State.GetCardZones(fight.HeroId).AllCards
            .Select(c => c.DefinitionId.value).Where(id => id.StartsWith("recipe_", StringComparison.Ordinal)).ToHashSet();
        if (made.Count == 0)
            return null;
        Load();
        foreach (var recipe in Hidden(blueprint).Where(r => made.Contains(r.BrewId)))
            if (Found.Add(recipe.Number))
            {
                if (!Robot)
                    Save();
                return recipe.Name;
            }
        return null;
    }

    // For the probe and the player's own reveal: write one in, or forget them all.
    internal static void Discover(int number)
    {
        Load();
        if (Found.Add(number) && !Robot)
            Save();
    }

    public static void Reset()
    {
        Found.Clear();
        _loaded = true;
        if (Godot.FileAccess.FileExists(Path))
            Godot.DirAccess.RemoveAbsolute(Godot.ProjectSettings.GlobalizePath(Path));
    }
}
