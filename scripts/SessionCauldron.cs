using Godot;
using RogueDeck.Core.Combat;
using RogueDeck.Scenario.Scripting;

namespace BnbGodot;

// THE HEDGE WITCH'S POT on the fight screen (hedge_witch_master.md v2 §12). An iron pot over her effects with the
// cards inside it as small cards (a Morsel as a token in its family's colour), how many of its places are taken,
// and — on its hover, and on the card being dragged onto it — what the next card would make. It boils by itself
// when it is full (the content's rule), so there is nothing to click:
//
//   drag a card from the hand onto the pot   Into the Pot (the first each turn free, then 1 Energy)
//
// The gesture answers the card prompt "Into the Pot" raises with the card that was dragged (SessionWand's gesture,
// shared), so there is no second way of putting a card in. A hero without a pot gets none of this.
public partial class SessionScreen
{
    private const string CauldronAction = "cauldron_add";
    private static readonly string[] FamilyTags = ["fam_fang", "fam_hex", "fam_husk", "fam_hearth", "fam_fortune"];

    private static bool HasPot(ICombatView combat) => combat.Actions.Any(a => a.value == CauldronAction);

    private void BuildHeroActions(HBoxContainer controls, ICombatView combat)
    {
        if (combat.Actions.Count == 0)
            return;

        if (HasPot(combat))
        {
            var book = new Button { Text = "Recipes", Name = "RecipeBookButton", TooltipText = "The Recipe Book." };
            book.Pressed += () => RecipeBookPanel.Open(this);
            controls.AddChild(book);
        }

        foreach (var action in combat.Actions.Where(a => !IsWandAction(a) && a.value != CauldronAction))
        {
            var target = FirstLivingEnemy(combat);
            var cost = combat.ActionCost(action, target).Sum(c => c.Amount);
            var name = GameHost.Instance.Blueprint.Cards.FirstOrDefault(c => c.Id == action.value)?.NameKey ?? action.value;
            var button = new Button
            {
                Text = action.value == TakeWingAction ? TakeWingLabel(combat, name) : $"{name} ({cost}⚡)",
                Name = $"Action_{action.value}",
                Disabled = !combat.CanUse(action, target),
                TooltipText = GameHost.Instance.Blueprint.Presentation.Cards.GetValueOrDefault(action.value)?.FlavorText ?? "",
            };
            if (button.Disabled && WhyNot(combat, action, cost) is { } why)
                button.TooltipText = $"{why}\n\n{button.TooltipText}";
            var chosen = action;
            button.Pressed += () =>
            {
                if (Play?.Seat is not { } driver || driver.Current is not { } now)
                    return;
                _armedCard = null;
                driver.UseAction(chosen, FirstLivingEnemy(now));
                SurfaceNewProblems();
                GameHost.Instance.AutoSave();
            };
            controls.AddChild(button);
        }
    }

    // Wê's Take Wing (bnb-content We/WeKeywords): it costs Surplus, not Energy, so its button shows the pool and the
    // price instead. The content keeps both as counters on him (we_wing_price, we_surplus_cap), so the button reads
    // the rules' own numbers and never repeats their arithmetic.
    private const string TakeWingAction = "we_take_wing";

    private static string TakeWingLabel(ICombatView combat, string name)
    {
        var hero = combat.State.GetCombatant(combat.HeroId);
        int Read(string counter) => hero.GetCounter(new CounterId(counter));
        return $"{name} — Surplus {Read("we_surplus")}/{Read("we_surplus_cap")}, costs {Read("we_wing_price")}";
    }

    private static string? WhyNot(ICombatView combat, CardDefinitionId action, int cost)
    {
        if (!combat.IsHeroTurn)
            return "Not now: it is not your turn.";
        if (action.value == CauldronAction)
        {
            var cookable = combat.Hand.Count(c => !(GameHost.Instance.Blueprint.Cards
                .FirstOrDefault(d => d.Id == c.DefinitionId.value)?.Tags.Any(t => t.value == "uncookable") ?? false));
            if (cookable == 0)
                return "No card in your hand will go into the pot.";
        }
        if (action.value == TakeWingAction)
            return combat.State.GetCombatant(combat.HeroId).Statuses.Any(st => st.DefinitionId.value == "we_on_the_wing")
                ? "You are already on the wing until your next turn."
                : "Not enough Surplus: Feed beyond full HP to fill the pool.";
        if (combat.HeroEnergy < cost)
            return $"Costs {cost} Energy, you have {combat.HeroEnergy}."
                + (action.value == CauldronAction ? " (Only the first card each turn is free.)" : "");
        return "A rule in this fight forbids it right now.";
    }

    private static CombatantId? FirstLivingEnemy(ICombatView combat) =>
        combat.State.Combatants
            .FirstOrDefault(c => c.Id != combat.HeroId && c.IsAlive && c.TeamId == StandardCombatIds.EnemyTeam)?.Id;

    // The pot as last drawn, for the drop test.
    private Control? _potView;
    private const int PotHeight = 80;

    // ── what the pot is and holds ────────────────────────────────────────────────────────────────────────

    private static bool Wears(ICombatView combat, string status) =>
        combat.State.GetCombatant(combat.HeroId).Statuses.Any(s => s.DefinitionId.value == status);

    // Three places; four with False-Bottom Pot; two with Cracked Cauldron (the content's WitchPot says the same).
    private static int Capacity(ICombatView combat) =>
        3 + (Wears(combat, "false_bottom_pot") ? 1 : 0) - (Wears(combat, "cracked_cauldron") ? 1 : 0);

    private static RogueDeck.Scenario.Authoring.CardData? Data(string id) =>
        GameHost.Instance.Blueprint.Cards.FirstOrDefault(c => c.Id == id);

    private static bool Tagged(RogueDeck.Scenario.Authoring.CardData? data, string tag) =>
        data?.Tags.Any(t => t.value == tag) ?? false;

    private static string? FamilyOf(RogueDeck.Scenario.Authoring.CardData? data) =>
        data?.Tags.Select(t => t.value).FirstOrDefault(FamilyTags.Contains);

    private static int PlacesOf(ICombatView combat, RogueDeck.Scenario.Authoring.CardData? data) =>
        1 + (Tagged(data, "fills_two") || (Tagged(data, "morsel") && Wears(combat, "blood_pudding")) ? 1 : 0);

    private static int PlacesTaken(ICombatView combat) =>
        combat.State.GetCardZones(combat.HeroId).SetAside.Sum(c => PlacesOf(combat, Data(c.DefinitionId.value)));

    // What these cards would boil into, by name — a Hidden Recipe only once the book has found it.
    private static string WouldMake(ICombatView combat, IReadOnlyList<string> ids)
    {
        var datas = ids.Select(Data).ToList();
        var recipePlaces = Wears(combat, "cracked_cauldron") ? 2 : 3;
        var families = new List<string>();
        foreach (var data in datas)
        {
            if (families.Count >= recipePlaces)
                break;
            var family = FamilyOf(data);
            var size = Math.Min(recipePlaces - families.Count, PlacesOf(combat, data));
            if (family is not null)
                families.AddRange(Enumerable.Repeat(family, size));
        }
        var blueprint = GameHost.Instance.Blueprint;
        if (recipePlaces == 3 && !Wears(combat, "hag_stone"))
            foreach (var recipe in RecipeBook.Hidden(blueprint))
            {
                var rare = recipe.Cards[0];
                if (!ids.Take(3).Any(id => id.TrimEnd('+') == rare))
                    continue;
                var need = recipe.Cards.Skip(1).Append(FamilyOf(Data(rare)) ?? "").GroupBy(f => f);
                if (need.All(g => families.Count(f => f == g.Key) >= g.Count()))
                    return RecipeBook.Discovered(recipe.Number) ? recipe.Name : "something new…";
            }
        if (Wears(combat, "hag_stone") && families.GroupBy(f => f).FirstOrDefault(g => g.Count() >= 2) is { } two)
            families = [two.Key, two.Key, two.Key];
        if (families.Count == 0)
            return "nothing — only Junk";
        var ordered = families.OrderBy(f => Array.IndexOf(FamilyTags, f)).ToList();
        var key = (ordered.Count == 3 ? "recipe:" : "thin:") + string.Join("+", ordered);
        var said = RecipeBook.Said(blueprint, key);
        return said is { } s ? $"{s.Name} ({s.Effect})" : "a Brew";
    }

    // The hover's answer to "what would the next card make?", one line a family — or what the pot holds.
    private static string PotForecast(ICombatView combat)
    {
        var pot = combat.State.GetCardZones(combat.HeroId).SetAside.Select(c => c.DefinitionId.value).ToList();
        var capacity = Capacity(combat);
        var taken = PlacesTaken(combat);
        if (taken + 1 < capacity)
            return pot.Count == 0
                ? "The pot is empty."
                : $"In the pot: {string.Join(", ", pot.Select(id => Data(id)?.NameKey ?? id))}.";
        var lines = FamilyTags.Select(f => $"+ {FamilyName(f)}: {WouldMake(combat, [.. pot, FamilyCardFor(f)])}");
        return "One more card boils it:\n" + string.Join("\n", lines);
    }

    // A card of that family to stand in for "any card of the family" in a forecast.
    private static string FamilyCardFor(string family) =>
        GameHost.Instance.Blueprint.Cards.FirstOrDefault(c => c.Id.StartsWith("morsel_", StringComparison.Ordinal)
            && c.Tags.Any(t => t.value == family))?.Id ?? family;

    // ── the pot drawn ────────────────────────────────────────────────────────────────────────────────────

    private Control? CauldronPot(ICombatView combat, int width)
    {
        _potView = null;
        if (!HasPot(combat))
            return null;
        var pot = combat.State.GetCardZones(combat.HeroId).SetAside;
        var capacity = Capacity(combat);
        var taken = PlacesTaken(combat);

        var column = new VBoxContainer { Name = "Cauldron", MouseFilter = MouseFilterEnum.Stop };
        column.AddThemeConstantOverride("separation", 0);

        var vessel = new Control { CustomMinimumSize = new Vector2(width, PotHeight), MouseFilter = MouseFilterEnum.Pass };
        var full = taken + 1 >= capacity;
        vessel.Draw += () =>
        {
            var w = vessel.Size.X;
            var top = PotHeight * 0.45f;
            // the bowl: a half-ellipse of dark iron under a lighter rim
            var bowl = new List<Vector2>();
            for (var i = 0; i <= 24; i++)
            {
                var t = Mathf.Pi * i / 24f;
                bowl.Add(new Vector2(w / 2 + Mathf.Cos(t) * (w / 2 - 6), top + Mathf.Sin(t) * (PotHeight - top - 4)));
            }
            vessel.DrawColoredPolygon([.. bowl], new Color("26262c"));
            vessel.DrawPolyline([.. bowl], full ? MoonvineTheme.AccentLight : new Color("4a4a55"), 2f, antialiased: true);
            vessel.DrawRect(new Rect2(4, top - 4, w - 8, 7), full ? MoonvineTheme.AccentLight : new Color("5a5a66"));
            vessel.DrawRect(new Rect2(w * 0.28f, PotHeight - 6, 6, 6), new Color("3a3a44"));
            vessel.DrawRect(new Rect2(w * 0.72f - 6, PotHeight - 6, 6, 6), new Color("3a3a44"));
        };

        // The cards in it, small, standing up out of the pot; a Morsel is a token of its family's colour.
        var inside = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center, MouseFilter = MouseFilterEnum.Pass };
        inside.AddThemeConstantOverride("separation", 3);
        inside.SetAnchorsPreset(LayoutPreset.FullRect);
        inside.OffsetLeft = 10;
        inside.OffsetRight = -10;
        inside.OffsetBottom = -14;
        var slots = Math.Max(capacity, pot.Count);
        var scale = Math.Min((width - 20f - 3 * slots) / slots / CardVisuals.CardW, (PotHeight - 16f) / CardVisuals.CardH);
        foreach (var card in pot)
        {
            var id = card.DefinitionId.value;
            var data = Data(id);
            var rules = data?.DescriptionKey ?? "";
            if (Tagged(data, "morsel"))
                inside.AddChild(MorselToken(data, scale));
            else
            {
                var face = CardVisuals.Face(new CardVisuals.CardFace(
                    Id: id, Title: data?.NameKey ?? id, Cost: CostBadge(id), Rules: rules,
                    Rarity: GameHost.Instance.Blueprint.Presentation.Cards.GetValueOrDefault(id)?.Rarity,
                    CostTip: "", Dimmed: false, Armed: false, Badge: FamilyBadge(id)), scale: scale);
                face.TooltipText = $"{data?.NameKey ?? id} — {FamilyName(FamilyOf(data))}\n{rules}";
                face.MouseFilter = MouseFilterEnum.Pass;
                inside.AddChild(face);
            }
        }
        vessel.AddChild(inside);
        column.AddChild(vessel);

        // Under the pot: its places, and whether the next card boils it.
        var state = new Label
        {
            Text = pot.Count == 0 ? $"The pot · 0/{capacity}" : full ? $"{taken}/{capacity} · the next card boils it" : $"{taken}/{capacity}",
            HorizontalAlignment = HorizontalAlignment.Center,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            ClipText = true,
            CustomMinimumSize = new Vector2(width, 0),
            MouseFilter = MouseFilterEnum.Pass,
        };
        state.AddThemeFontSizeOverride("font_size", 11);
        state.AddThemeColorOverride("font_color", full ? MoonvineTheme.AccentLight : MoonvineTheme.TextSoft);
        column.AddChild(state);

        var add = new CardDefinitionId(CauldronAction);
        column.TooltipText = string.Join("\n\n", new[]
        {
            PotForecast(combat),
            "Drag a card from your hand onto the pot to put it in (the first each turn is free, then 1 Energy). "
                + "When it is full it boils: you get a Brew, every Hex bursts and every Misfortune rolls.",
            combat.CanUse(add, null) ? null : WhyNot(combat, add, combat.ActionCost(add, null).Sum(c => c.Amount)),
        }.Where(t => !string.IsNullOrWhiteSpace(t)));

        column.GuiInput += input =>
        {
            if (input is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left } press)
            {
                _wandPress = (null, null, press.GlobalPosition);
                _pressOnPot = true;
                column.AcceptEvent();
            }
        };
        _potView = column;
        return column;
    }

    private static Control MorselToken(RogueDeck.Scenario.Authoring.CardData? data, float scale)
    {
        var family = FamilyOf(data);
        var token = new PanelContainer
        {
            CustomMinimumSize = new Vector2(Mathf.Round(CardVisuals.CardW * scale * 0.8f), Mathf.Round(CardVisuals.CardW * scale * 0.8f)),
            SizeFlagsVertical = SizeFlags.ShrinkEnd,
            MouseFilter = MouseFilterEnum.Pass,
            TooltipText = $"{data?.NameKey ?? "Morsel"} — a bit of an enemy. It counts as {FamilyName(family)} and vanishes once boiled.",
        };
        token.AddThemeStyleboxOverride("panel", MoonvineTheme.Panel(new Color(FamilyColor(family), 0.35f), FamilyColor(family), radius: 40));
        var label = new Label
        {
            Text = FamilyName(family)[..1],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        label.AddThemeColorOverride("font_color", MoonvineTheme.AccentLight);
        token.AddChild(label);
        return token;
    }

    private bool _pressOnPot;

    // Put a card in, answering the card prompt with the card that was dragged.
    private void PotDo(string action, CardInstanceId? card)
    {
        if (Play?.Seat is not { } driver || driver.Current is not { } now)
            return;
        var id = new CardDefinitionId(action);
        var target = FirstLivingEnemy(now);
        if (!now.CanUse(id, target))
        {
            Toast(WhyNot(now, id, now.ActionCost(id, target).Sum(c => c.Amount)) ?? "The pot cannot take that now.");
            return;
        }
        _armedCard = null;
        driver.UseAction(id, target);
        if (card is { } chosen && driver.PendingCardChoice is { } offered && offered.Any(o => o.Id == chosen))
            driver.SupplyCardChoice([chosen]);
        SurfaceNewProblems();
        GameHost.Instance.AutoSave();
    }

    // The dragged card's ghost, over the pot, says what it would make (SessionWand calls this as the pointer moves).
    private void PotGhostHint(Control ghost, CardInstanceId card, bool overPot)
    {
        if (Play?.Seat?.Current is not { } now || !HasPot(now) || ghost.GetChildCount() == 0 || ghost.GetChild(0) is not Label label)
            return;
        var name = CardName(now, card);
        if (!overPot)
        {
            label.Text = name;
            return;
        }
        var id = now.Hand.FirstOrDefault(c => c.Id == card)?.DefinitionId.value;
        if (id is null)
            return;
        var pot = now.State.GetCardZones(now.HeroId).SetAside.Select(c => c.DefinitionId.value).ToList();
        var after = PlacesTaken(now) + PlacesOf(now, Data(id));
        label.Text = after >= Capacity(now)
            ? $"{name} → boils into {WouldMake(now, [.. pot, id])}"
            : $"{name} → into the pot ({after}/{Capacity(now)})";
    }

    // ── the families, as the rest of the screen speaks them ──────────────────────────────────────────────

    private static Color FamilyColor(string? family) => family switch
    {
        "fam_fang" => MoonvineTheme.Harm,
        "fam_hex" => MoonvineTheme.Arcane,
        "fam_husk" => MoonvineTheme.Steel,
        "fam_hearth" => MoonvineTheme.Copper,
        "fam_fortune" => MoonvineTheme.Signal,
        _ => MoonvineTheme.TextMuted,
    };

    private static string FamilyName(string? family) => family switch
    {
        "fam_fang" => "Fang",
        "fam_hex" => "Hex",
        "fam_husk" => "Husk",
        "fam_hearth" => "Hearth",
        "fam_fortune" => "Fortune",
        _ => "no family",
    };

    // FAMILY BADGES (user, 2026-12-03): in her runs every card she can hold says its family on its face — hers and
    // the general pool's. A Brew says it is one. Nobody else is shown them.
    private (string Label, Color Color, string Explanation)? FamilyBadge(string definitionId)
    {
        if (Session?.Run.CharacterId != "hedge_witch")
            return null;
        var data = Data(definitionId);
        if (Tagged(data, "brew"))
            return ("BREW", MoonvineTheme.AccentLight, "A Brew: made by the pot. 0 Energy, kept in hand until played, gone once played.");
        var family = FamilyOf(data);
        return family is null
            ? null
            : (FamilyName(family).ToUpperInvariant(), FamilyColor(family),
                $"{FamilyName(family)}: in the pot this card gives {Gift(family)}.");
    }

    private static string Gift(string family) => family switch
    {
        "fam_fang" => "6 damage",
        "fam_hex" => "3 Hexed",
        "fam_husk" => "6 Block",
        "fam_hearth" => "draw 1 and Mend 2",
        "fam_fortune" => "15% Misfortune",
        _ => "nothing",
    };

    private static void Pulse(Control button)
    {
        var tween = button.CreateTween().SetLoops();
        tween.TweenProperty(button, "modulate", new Color(1.25f, 1.15f, 0.8f), 0.5f);
        tween.TweenProperty(button, "modulate", Colors.White, 0.5f);
    }

    // THE POT, WALKED (`--smoke-cauldron --character=hedge_witch`): into the first fight, three cards dragged from the
    // hand onto the pot with real mouse events — two, a turn ended, the third with no Energy left (it is free) — so
    // the pot boils; a picture of it, and what the Brew in hand then does, in numbers.
    private async System.Threading.Tasks.Task SmokeCauldron()
    {
        var session = Session;
        for (var guard = 0; guard < 10 && session is not null && Play?.Seat?.Current is null; guard++)
        {
            if (session.IsAwaitingNodeChoice)
                session.PickNode(session.PendingNodeChoices[0].Id.Value);
            else if (session.IsAwaitingInterlude)
                session.Continue();
            else
                break;
        }
        if (Play?.Seat is not { Current: { } } driver || !HasPot(driver.Current!))
        {
            GD.Print("smoke-cauldron: no fight with a pot reached");
            GetTree().Quit();
            return;
        }
        await Frames(4);
        await DragIntoThePot("turn 1, first (free)");
        await DragIntoThePot("turn 1, second (1 Energy)");
        if (!DisplayServer.GetName().Contains("headless"))
        {
            GetViewport().GetTexture().GetImage().SavePng("user://smoke-cauldron-two.png");
            GD.Print("smoke: screenshot user://smoke-cauldron-two.png · " + (_potView?.TooltipText.Split("\n\n")[0].Replace('\n', ' ') ?? ""));
        }
        driver.EndTurn();
        await Frames(4);
        // Spend the turn's Energy on cards first: the free ingredient must still go in at 0.
        if (driver.Current is { } next && FirstLivingEnemy(next) is { } foe)
            for (var guard = 0; guard < 10 && driver.Current!.HeroEnergy > 0; guard++)
            {
                var spent = driver.Current.HeroEnergy;
                if (driver.Current.Hand.FirstOrDefault(c => driver.Current.CanPlay(c.Id)
                        && !(Data(c.DefinitionId.value)?.Tags.Any(t => t.value == "brew") ?? false)) is not { } card)
                    break;
                driver.PlayCard(card.Id, foe);
                await Frames(2);
                if (driver.PendingCardChoice is not null || driver.PendingOptionChoice is not null
                    || driver.Current?.HeroEnergy == spent)
                    break;
            }
        Rebuild();
        await Frames(4);
        await DragIntoThePot("turn 2, no Energy left");

        Rebuild();
        await Frames(4);
        var combat = driver.Current!;
        var pot = combat.State.GetCardZones(combat.HeroId).SetAside;
        var brew = combat.Hand.FirstOrDefault(c => Data(c.DefinitionId.value)?.Tags.Any(t => t.value == "brew") ?? false);
        GD.Print($"smoke-cauldron: pot={pot.Count} [{string.Join(", ", pot.Select(c => c.DefinitionId.value))}] · "
            + $"brew in hand: {(brew is null ? "none" : Data(brew.DefinitionId.value)?.NameKey)}");
        if (!DisplayServer.GetName().Contains("headless"))
        {
            GetViewport().GetTexture().GetImage().SavePng("user://smoke-cauldron.png");
            GD.Print("smoke: screenshot user://smoke-cauldron.png");
        }

        var enemy = FirstLivingEnemy(combat);
        if (brew is not null && enemy is { } e)
        {
            var before = combat.State.GetCombatant(e).Health.Current;
            driver.PlayCard(brew.Id, e);
            await Frames(2);
            if (driver.Current is { } after)
                GD.Print($"smoke-cauldron [the brew played]: enemy HP {before}→{after.State.GetCombatant(e).Health.Current}"
                    + $" · hero block {after.HeroGuard} · error={Session?.Error ?? Play?.Error ?? "none"}");
            else
                GD.Print("smoke-cauldron [the brew played]: it ended the fight");
        }
        GetTree().Quit();
    }

    private async System.Threading.Tasks.Task Frames(int count)
    {
        for (var i = 0; i < count; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    // One card dragged from the hand onto the pot, and what the pot and the Energy said before and after.
    private async System.Threading.Tasks.Task DragIntoThePot(string when)
    {
        var driver = Play!.Seat!;
        var before = driver.Current!;
        var potBefore = before.State.GetCardZones(before.HeroId).SetAside.Count;
        var energyBefore = before.HeroEnergy;
        var face = _handFaces.FirstOrDefault(f => IsInstanceValid(f));
        if (face is null || _potView is not { } pot || !IsInstanceValid(pot))
        {
            GD.Print($"smoke-cauldron [{when}]: nothing to drag (hand {_handFaces.Count}, pot {(_potView is null ? "missing" : "drawn")})");
            return;
        }
        await Drag(face.GetGlobalRect().GetCenter() + new Vector2(0, 30), pot.GetGlobalRect().GetCenter());
        var after = driver.Current!;
        GD.Print($"smoke-cauldron [{when}]: pot {potBefore}→{after.State.GetCardZones(after.HeroId).SetAside.Count}"
            + $" · energy {energyBefore}→{after.HeroEnergy} · error={Session?.Error ?? Play?.Error ?? "none"}");
        Rebuild();
        await Frames(4);
    }
}
