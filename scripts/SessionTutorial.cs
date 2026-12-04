using Godot;
using RogueDeck.Run;
using RogueDeck.Sandbox.Run;

namespace BnbGodot;

// THE COACH (TUTORIAL_PLAN.md). While a tutorial is being played, every screen is looked at after it is drawn and
// the first MOMENT it offers that the player has not been told about yet is explained: a panel with a title, a few
// sentences and "Next", and a gold frame around the thing it is talking about. The frontend decides WHEN a moment
// has come — it is the one that knows what is on screen; the words are the game's (Presentation.Game.Extra,
// "tutorial:<moment>" and "tutorial.text:<moment>", bnb-content's Tutorial.cs).
//
// The coach never blocks the game: the frame ignores the mouse and the panel only covers itself, so a player who
// would rather play than read simply plays. "Skip tutorial" silences it for the rest of the run.
public partial class SessionScreen
{
    private const string CoachName = "Coach";
    private const int CoachWidth = 520;
    private readonly HashSet<string> _coachSeen = new(StringComparer.Ordinal);
    private bool _coachSilenced;

    // The moments this screen offers, in the order they should be explained.
    private List<string> MomentsHere(InteractiveRunSession session)
    {
        var moments = new List<string>();
        // A branching map knows its current node by id; a linear one (the tutorial's) only by its position.
        var run = session.Run;
        var here = run.CurrentNodeId is { } id
            ? run.Map.Nodes.FirstOrDefault(n => n.Id.Value == id.Value)
            : run.Position >= 0 && run.Position < run.Map.Nodes.Count ? run.Map.Nodes[run.Position] : null;

        if (session.IsComplete)
            return ["compendium", "complete"];
        if (session.IsAwaitingNodeChoice)
            return ["welcome", "map"];
        if (session.IsAwaitingEntities && session.PendingEntities is { } pick
            && pick.Purpose.StartsWith("reward", StringComparison.Ordinal))
            return IsWitch(session) ? ["reward", "witch.recipes"] : ["reward"];
        if (session.IsAwaitingChoice)
        {
            if (session.PendingShopShelf is not null)
                return ["shop"];
            if (here?.HasTag(MapNodeTags.Rest) == true)
                return ["rest"];
            return ["event"];
        }
        if (Play?.Seat?.Current is { IsHeroTurn: true } combat)
        {
            // The tutorial's walk is fixed — there is no fork to stand at — so the welcome and the map are told
            // at the first fight's first turn, with the map opened for the purpose.
            moments.AddRange(["welcome", "map"]);
            var enemies = combat.State.Combatants.Count(c => c.Id != combat.HeroId
                && c.TeamId == RogueDeck.Core.Combat.StandardCombatIds.EnemyTeam && c.IsAlive);
            if (_ruled.Count > 0)
                moments.Add("elite.rules");
            if (enemies > 1)
                moments.Add("combat.multiple");
            moments.AddRange(["combat.hand", "combat.energy", "combat.intent", "combat.block", "combat.endturn"]);
            // Statuses and relics are explained the first fight they are actually there to look at.
            if (combat.State.Combatants.Any(c => c.Statuses.Any(s => s.Visibility == RogueDeck.Core.Combat.StatusVisibility.Visible)))
                moments.Add("combat.statuses");
            if (session.Run.Relics.Count > 0)
                moments.Add("combat.relics");
            // Act III's shared law has no chip of its own (it would sit on every body); it is told once here.
            if (combat.State.Combatants.Any(c => c.Statuses.Any(s => s.DefinitionId.value == "green_docket_body")))
                moments.Add("act3.docket");
            // …and so is Act IV's: the three words of the Licensing Labyrinth.
            if (combat.State.Combatants.Any(c => c.Statuses.Any(s => s.DefinitionId.value == "labyrinth_body")))
                moments.Add("act4.labyrinth");
            moments.AddRange(WitchMomentsHere(combat));
            moments.AddRange(ApprenticeMomentsHere(combat));
            moments.AddRange(LieutenantMomentsHere(combat));
            moments.AddRange(BureaucratMomentsHere(combat));
        }
        return moments;
    }

    // HIS SIDE (Tutorial.ApprenticeSteps): told only while the hero carries a wand — the wand and Focus at once, the
    // cast once a card is in it, Exhaustion once a cast has added some, the elements once one is on the table.
    private static IEnumerable<string> ApprenticeMomentsHere(RogueDeck.Scenario.Scripting.ICombatView combat)
    {
        // The rebuilt Apprentice (Tutorial.ZauberlehrlingSteps) has brooms, not a wand: the brooms at once, a bucket
        // once one stands, the Puddles once the first is fetched, Sweepings once an enemy carries some.
        if (combat.State.GetBroomLine(combat.HeroId) is { } line)
        {
            yield return "ap.brooms";
            if (line.Figures.Any(f => f.IsBucket))
                yield return "ap.bucket";
            if (line.Puddles >= 1 || line.Overflows >= 1)
                yield return "ap.puddles";
            if (combat.State.Combatants.Any(c => c.IsAlive && c.Statuses.Any(s => s.DefinitionId.value == "zl_sweepings")))
                yield return "ap.sweepings";
            yield break;
        }
        if (!combat.Actions.Any(a => a.value == WandCast) || combat.State.GetWand(combat.HeroId) is not { } wand)
            yield break;
        yield return "ap.wand";
        yield return "ap.focus";
        if (wand.Occupied >= 1)
            yield return "ap.cast";
        if (wand.Exhaustion >= 1)
            yield return "ap.exhaustion";
        string[] elements = ["singe", "grit", "flow", "gust"];
        if (combat.State.Combatants.Any(c => c.IsAlive && c.Statuses.Any(s => elements.Contains(s.DefinitionId.value))))
            yield return "ap.elements";
    }

    // HIS (Tutorial.BureaucratSteps): told only while the hero keeps a desk — the desk at once, a stamp once one lands, an
    // Approval once one happens, the Queue once a card waits in it, Ratified once an enemy carries it.
    private static IEnumerable<string> BureaucratMomentsHere(RogueDeck.Scenario.Scripting.ICombatView combat)
    {
        if (combat.State.GetDesk(combat.HeroId) is not { } desk)
            yield break;
        yield return "bu.desk";
        if (desk.Stamps >= 1 || desk.StampedThisTurn >= 1)
            yield return "bu.stamp";
        if (desk.Approved >= 1)
            yield return "bu.approved";
        if (combat.State.GetCardZones(combat.HeroId).Queue.Count >= 1)
            yield return "bu.queue";
        if (combat.State.Combatants.Any(c => c.IsAlive && c.Statuses.Any(s => s.DefinitionId.value == "ratified")))
            yield return "bu.ratified";
    }

    // HERS (Tutorial.LieutenantSteps): told only while the hero carries her command — Authority at once, then each
    // promise and Open Guard the first time one is on the table, and spending Strength once she has some to spend.
    private const string LieutenantCommand = "lt_command";

    private static IEnumerable<string> LieutenantMomentsHere(RogueDeck.Scenario.Scripting.ICombatView combat)
    {
        var hero = combat.State.GetCombatant(combat.HeroId);
        if (!hero.Statuses.Any(s => s.DefinitionId.value == LieutenantCommand))
            yield break;
        yield return "lt.authority";
        if (hero.Statuses.Any(s => s.DefinitionId.value.StartsWith("lt_o_", StringComparison.Ordinal)))
            yield return "lt.order";
        if (combat.State.Combatants.Any(c => c.Id != combat.HeroId
                && c.Statuses.Any(s => s.DefinitionId.value.StartsWith("lt_c_", StringComparison.Ordinal))))
            yield return "lt.challenge";
        if (hero.Statuses.Any(s => s.DefinitionId.value == "lt_open_guard"))
            yield return "lt.open_guard";
        if (hero.Statuses.Any(s => s.DefinitionId.value == "strength" && s.Stacks > 0))
            yield return "lt.strength";
    }

    // HER SIDE OF THE LESSON (Tutorial.WitchSteps): told only while the hero has a pot, each the first time the fight
    // shows it — the pot at once, the families when the first card is in, the boil when a Brew is in her hand, Pluck
    // when a Morsel is in the pot, and Hexed, Misfortune and Mend the first time an enemy carries the one or she has
    // HP to mend.
    private static IEnumerable<string> WitchMomentsHere(RogueDeck.Scenario.Scripting.ICombatView combat)
    {
        if (!combat.Actions.Any(a => a.value == CauldronAction))
            yield break;
        yield return "witch.cauldron";
        var pot = combat.State.GetCardZones(combat.HeroId).SetAside;
        if (pot.Count >= 1)
            yield return "witch.families";
        if (combat.Hand.Any(c => c.DefinitionId.value.StartsWith("brew_", StringComparison.Ordinal)
                || c.DefinitionId.value.StartsWith("recipe_", StringComparison.Ordinal)))
            yield return "witch.brew";
        if (pot.Any(c => c.DefinitionId.value.StartsWith("morsel_", StringComparison.Ordinal)))
            yield return "witch.pluck";
        var enemies = combat.State.Combatants.Where(c => c.Id != combat.HeroId && c.IsAlive).ToList();
        if (enemies.Any(e => e.Statuses.Any(st => st.DefinitionId.value == "hexed")))
            yield return "witch.hexed";
        if (enemies.Any(e => e.Statuses.Any(st => st.DefinitionId.value == "misfortune")))
            yield return "witch.misfortune";
        var hero = combat.State.GetCombatant(combat.HeroId);
        if (hero.Health.Current < hero.Health.Max)
            yield return "witch.hearth";
    }

    private static bool IsWitch(InteractiveRunSession session) =>
        session.Run.CombatActions.Any(a => a.value == CauldronAction);

    private void CoachAfterDraw(InteractiveRunSession session)
    {
        DropCoach();
        if (!GameHost.Instance.IsTutorial || _coachSilenced)
            return;
        var extra = GameHost.Instance.Blueprint.Presentation.Game?.Extra ?? new Dictionary<string, string>();
        var moment = MomentsHere(session).FirstOrDefault(m => !_coachSeen.Contains(m) && extra.ContainsKey($"tutorial:{m}"));
        if (moment is null)
            return;
        // The frame is laid over what was just drawn, so wait for the layout to settle before measuring it.
        CallDeferred(nameof(ShowCoach), moment, extra[$"tutorial:{moment}"], extra.GetValueOrDefault($"tutorial.text:{moment}") ?? "");
    }

    // The moment on screen now, for the probe that walks the tutorial.
    private string? _coachMoment;

    private async void ShowCoach(string moment, string title, string text)
    {
        if (moment == "map" && GetNodeOrNull(MapOverlayName) is null)
            ToggleMapOverlay();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        DropCoach();
        _coachMoment = moment;
        var layer = new CanvasLayer { Name = CoachName, Layer = 20 };
        AddChild(layer);

        var screen = GetViewportRect().Size;
        Rect2? target = CoachTarget(moment) is { } control && IsInstanceValid(control) && control.IsVisibleInTree()
            ? control.GetGlobalRect()
            : null;
        if (target is { } rect)
        {
            var frame = new Panel { MouseFilter = MouseFilterEnum.Ignore, Position = rect.Position - new Vector2(6, 6),
                Size = rect.Size + new Vector2(12, 12) };
            var box = MoonvineTheme.Panel(new Color(0, 0, 0, 0), MoonvineTheme.Signal, radius: 8);
            box.BorderWidthTop = box.BorderWidthBottom = box.BorderWidthLeft = box.BorderWidthRight = 3;
            // A frame, not a fill: with a shadow the whole framed area came out tinted gold and the cards under it
            // could hardly be read.
            box.DrawCenter = false;
            frame.AddThemeStyleboxOverride("panel", box);
            layer.AddChild(frame);
            var pulse = frame.CreateTween().SetLoops();
            pulse.TweenProperty(frame, "modulate:a", 0.45f, 0.7).SetTrans(Tween.TransitionType.Sine);
            pulse.TweenProperty(frame, "modulate:a", 1f, 0.7).SetTrans(Tween.TransitionType.Sine);
        }

        // A CanvasLayer cuts the theme off, so the panel is handed the screen's own (as the other overlays are);
        // without it the coach was set in Godot's default face.
        var panel = new PanelContainer { MouseFilter = MouseFilterEnum.Stop, Theme = Theme };
        var style = MoonvineTheme.Panel(MoonvineTheme.BgRaised, MoonvineTheme.Signal, radius: 8);
        style.BorderWidthTop = style.BorderWidthBottom = style.BorderWidthLeft = style.BorderWidthRight = 2;
        style.ContentMarginLeft = style.ContentMarginRight = 18;
        style.ContentMarginTop = style.ContentMarginBottom = 12;
        panel.AddThemeStyleboxOverride("panel", style);
        var column = new VBoxContainer { CustomMinimumSize = new Vector2(CoachWidth, 0) };
        column.AddThemeConstantOverride("separation", 8);
        var head = new Label { Text = title };
        head.AddThemeFontSizeOverride("font_size", 20);
        head.AddThemeColorOverride("font_color", MoonvineTheme.Signal);
        column.AddChild(head);
        // ⚠ A WRAPPING LABEL NEEDS ITS WIDTH BEFORE IT IS MEASURED. Without one its first minimum height is one
        // word per line — hundreds of points — and the panel standing on that measure put its words off-screen.
        var body = new Label
        {
            Text = text,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            CustomMinimumSize = new Vector2(CoachWidth, 0),
        };
        body.AddThemeFontSizeOverride("font_size", 15);
        column.AddChild(body);
        var buttons = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
        buttons.AddThemeConstantOverride("separation", 10);
        var skip = new Button { Text = "Skip tutorial", Flat = true };
        skip.AddThemeColorOverride("font_color", MoonvineTheme.TextMuted);
        skip.Pressed += () =>
        {
            _coachSilenced = true;
            DropCoach();
        };
        var next = new Button { Text = "Next", CustomMinimumSize = new Vector2(110, 36) };
        next.Pressed += () =>
        {
            _coachSeen.Add(moment);
            if (moment == "map")
                GetNodeOrNull(MapOverlayName)?.QueueFree();
            if (Session is { } session)
                CoachAfterDraw(session);
        };
        buttons.AddChild(skip);
        buttons.AddChild(next);
        column.AddChild(buttons);
        panel.AddChild(column);
        layer.AddChild(panel);

        // The panel stands where the frame is NOT: above a thing in the lower half, below one in the upper half,
        // and in the middle when there is nothing to frame. Measured after a frame of layout, for the reason above.
        panel.Visible = false;
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        if (!IsInstanceValid(panel))
            return;
        panel.ResetSize();
        var size = panel.GetCombinedMinimumSize();
        panel.Size = size;
        panel.Visible = true;
        var x = (screen.X - size.X) / 2;
        var y = target is not { } at ? (screen.Y - size.Y) / 2
            : at.GetCenter().Y > screen.Y / 2 ? Math.Max(52, at.Position.Y - size.Y - 18)
            : Math.Min(screen.Y - size.Y - 12, at.End.Y + 18);
        panel.Position = new Vector2(x, y);
        GD.Print($"coach: {moment}{(target is null ? "" : " (framed)")}");
    }

    // What each moment frames.
    private Control? CoachTarget(string moment) => moment switch
    {
        "map" => Find<MapView>(GetNodeOrNull(MapOverlayName) ?? this),
        "combat.hand" => _regionHand,
        "combat.energy" => FindNamed(this, "EnergyLine"),
        "combat.intent" => FindNamed(this, "IntentPlate"),
        "combat.block" => FindNamed(this, "Incoming"),
        "combat.endturn" => FindNamed(this, "EndTurnButton"),
        "combat.statuses" => FindNamed(this, "StatusChips"),
        "combat.relics" => FindNamed(_combatRoot, RelicGridName),
        "combat.multiple" => _enemyRow,
        "elite.rules" => FindNamed(this, "FightRules"),
        "witch.cauldron" => FindNamed(this, "Cauldron"),
        "witch.brew" => _regionHand,
        "witch.families" or "witch.pluck" => FindNamed(this, "Cauldron"),
        "witch.recipes" => FindNamed(this, "RecipeBookButton") ?? _main,
        "witch.hexed" or "witch.misfortune" => _enemyRow,
        "witch.hearth" => FindNamed(this, "Incoming"),
        "ap.wand" => FindNamed(this, "WandRow"),
        "ap.focus" => FindNamed(this, "WandFocus"),
        "ap.cast" => FindNamed(this, "WandRow"),
        "ap.exhaustion" => FindNamed(this, "WandExhaustion"),
        "ap.elements" => _enemyRow,
        "ap.brooms" or "ap.bucket" or "ap.puddles" => FindNamed(this, "Brooms"),
        "ap.sweepings" => _enemyRow,
        "lt.authority" or "lt.order" or "lt.open_guard" or "lt.strength" => FindNamed(this, "StatusChips"),
        "lt.challenge" => _enemyRow,
        "reward" or "event" or "shop" or "rest" => _main,
        _ => null,
    };

    private static T? Find<T>(Godot.Node node) where T : Godot.Node
    {
        if (node is T found)
            return found;
        foreach (var child in node.GetChildren())
            if (Find<T>(child) is { } deeper)
                return deeper;
        return null;
    }

    private static Control? FindNamed(Godot.Node? node, string prefix)
    {
        if (node is null)
            return null;
        if (node is Control { Visible: true } control && control.Name.ToString().StartsWith(prefix, StringComparison.Ordinal))
            return control;
        foreach (var child in node.GetChildren())
            if (FindNamed(child, prefix) is { } deeper)
                return deeper;
        return null;
    }

    // `--smoke-tutorial`: walk the whole tutorial the way a player does — read every note the coach puts up
    // (pressing Next), then take the simplest answer the screen offers — and photograph each note (windowed).
    // It fails unless the run reaches its end and every one of the coach's moments was shown.
    private async System.Threading.Tasks.Task SmokeTutorial()
    {
        var shown = new List<string>();
        var saveStamp = Godot.FileAccess.GetModifiedTime("user://run-save.json");
        var windowed = !DisplayServer.GetName().Contains("headless");
        for (var step = 0; step < 900 && Session is { } session && Play is { } play; step++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (GetNodeOrNull(CoachName) is not null && _coachMoment is { } moment && !_coachSeen.Contains(moment))
            {
                shown.Add(moment);
                if (windowed)
                {
                    await ToSignal(GetTree().CreateTimer(0.4), SceneTreeTimer.SignalName.Timeout);
                    GetViewport().GetTexture().GetImage().SavePng($"user://tutorial-{shown.Count:00}-{moment}.png");
                }
                _coachSeen.Add(moment);
                if (moment == "map")
                    GetNodeOrNull(MapOverlayName)?.QueueFree();
                CoachAfterDraw(session);
                continue;
            }
            if (session.IsComplete)
            {
                if (_coachSeen.Contains("complete"))
                    break;
                CoachAfterDraw(session);
                continue;
            }
            if (play.Seat is { Current: not null } driver)
            {
                if (driver.PendingOptionChoice is { } options)
                    driver.SupplyOptionChoice([.. Enumerable.Range(0, Math.Min(driver.PendingOptionChoiceCount, options.Count))]);
                else if (driver.PendingCardChoice is { } cards)
                    driver.SupplyCardChoice([.. cards.Take(driver.PendingCardChoiceCount).Select(c => c.Id)]);
                else if (driver.Current!.IsHeroTurn && (WitchMove(driver) || WandMove(driver)))
                {
                }
                else if (driver.Current!.IsHeroTurn)
                {
                    var combat = driver.Current;
                    var hero = combat.State.GetCombatant(combat.HeroId);
                    var card = combat.Hand.FirstOrDefault(c => CanAfford(c));
                    var target = combat.State.Combatants.FirstOrDefault(c => c.Id != combat.HeroId && c.IsAlive
                        && c.TeamId == RogueDeck.Core.Combat.StandardCombatIds.EnemyTeam)?.Id;
                    if (card is not null)
                        driver.PlayCard(card.Id, target);
                    else
                        driver.EndTurn();
                }
            }
            else if (session.IsAwaitingNodeChoice)
                session.PickNode(session.PendingNodeChoices[0].Id.Value);
            else if (session.IsAwaitingInterlude)
                session.Continue();
            else if (session.IsAwaitingEntities)
                session.PickEntities([0]);
            else if (session.IsAwaitingChoice)
                session.Pick(session.PendingChoices[^1].Id);
            Rebuild();
        }
        var extra = GameHost.Instance.Blueprint.Presentation.Game?.Extra ?? new Dictionary<string, string>();
        // A character's own moments are only owed when that character is the one walking.
        var walker = Session?.Run.CharacterId;
        string? own = walker switch
        {
            "hedge_witch" => "witch.",
            "sorcerers_apprentice" => "ap.",
            "lieutenant" => "lt.",
            _ => null,
        };
        string[] prefixes = ["witch.", "ap.", "lt."];
        var all = extra.Keys.Where(k => k.StartsWith("tutorial:", StringComparison.Ordinal))
            .Select(k => k["tutorial:".Length..])
            .Where(m => !prefixes.Any(p => m.StartsWith(p, StringComparison.Ordinal)) || (own is not null && m.StartsWith(own, StringComparison.Ordinal)))
            .ToList();
        var missing = all.Except(shown).ToList();
        var done = Session is { IsComplete: true } end;
        GD.Print($"smoke-tutorial: result={Session?.Run.Result} shown {shown.Count}/{all.Count}: {string.Join(" ", shown)}"
            + (missing.Count > 0 ? $" · NEVER SHOWN: {string.Join(" ", missing)}" : "")
            + $" · the player's save {(Godot.FileAccess.GetModifiedTime("user://run-save.json") == saveStamp ? "untouched" : "WRITTEN")}");
        GetTree().Quit(done && missing.Count == 0 ? 0 : 1);
    }

    // The probe's witch: play a Brew when she holds one, plays Crow's Peck when she can (so a Morsel comes up), and
    // otherwise one card into the pot each turn — so the pot, its families, the boil and the Brew all come up the way
    // a player meets them. False: play a card as usual.
    private bool _cookedThisTurn;
    private int _cookRound = -1;

    private bool WitchMove(ICombatSeat driver)
    {
        var combat = driver.Current!;
        var add = combat.Actions.FirstOrDefault(a => a.value == CauldronAction);
        if (add.value is null)
            return false;
        if (_cookRound != combat.State.CurrentRound)
            (_cookRound, _cookedThisTurn) = (combat.State.CurrentRound, false);
        var target = FirstLivingEnemy(combat);
        foreach (var id in new[] { "brew_", "recipe_", "crows_peck" })
            if (combat.Hand.FirstOrDefault(c => c.DefinitionId.value.StartsWith(id, StringComparison.Ordinal) && combat.CanPlay(c.Id)) is { } card)
            {
                driver.PlayCard(card.Id, target);
                return true;
            }
        if (!_cookedThisTurn && combat.CanUse(add, target))
        {
            _cookedThisTurn = true;
            driver.UseAction(add, target);
            return true;
        }
        return false;
    }

    // The probe's apprentice: inscribe while the wand is nearly empty, cast once a turn when it can — so the wand,
    // the cast and its Exhaustion come up the way a player meets them. False: play a card as usual.
    private int _castRound = -1;

    private bool WandMove(ICombatSeat driver)
    {
        var combat = driver.Current!;
        var inscribe = combat.Actions.FirstOrDefault(a => a.value == WandInscribe);
        var cast = combat.Actions.FirstOrDefault(a => a.value == WandCast);
        if (cast.value is null || combat.State.GetWand(combat.HeroId) is not { } wand)
            return false;
        var target = FirstLivingEnemy(combat);
        if (_castRound != combat.State.CurrentRound && wand.Occupied >= 1 && combat.CanUse(cast, target))
        {
            _castRound = combat.State.CurrentRound;
            driver.UseAction(cast, target);
            return true;
        }
        if (wand.Occupied < 2 && combat.Hand.Count > 1 && combat.CanUse(inscribe, target))
        {
            driver.UseAction(inscribe, target);
            return true;
        }
        return false;
    }

    // Out of the tree at once, not at the end of the frame: a coach queued for freeing still holds its name, and
    // the next one would be renamed past anything that looks for it.
    private void DropCoach()
    {
        if (GetNodeOrNull(CoachName) is { } old)
        {
            RemoveChild(old);
            old.QueueFree();
        }
    }
}
