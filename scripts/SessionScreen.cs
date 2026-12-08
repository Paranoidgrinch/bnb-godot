using RogueDeck.Bot;
using Godot;
using RogueDeck.Core.Combat;
using RogueDeck.Run;
using RogueDeck.Sandbox.Composition;
using RogueDeck.Sandbox.Run;
using RogueDeck.Scenario.Scripting;

namespace BnbGodot;

// The run screen: renders whichever state the engine session parked in — the exact dispatch order of
// the Studio's RunSessionView (error → event choice → entity pick → path fork → interlude → combat →
// complete) — and forwards every input to the session/driver. The whole screen rebuilds on
// GameHost.StateChanged; the layouts are simple enough that a full rebuild per answer is fine.
public partial class SessionScreen : Control
{
    private VBoxContainer _main = null!;
    private ScrollContainer _mainScroll = null!;
    private Control _combatRoot = null!;
    // THE HUD: gold, health between rooms, the inventory — a small plate floating over the top of the page. It
    // replaced a full-width bar (user, 2026-09-28) whose height the arena now has back; see RenderHud.
    private HBoxContainer _hud = null!;
    private const int HudTop = 6;
    // The reading column every non-fight screen stands in, centred on the page.
    private const int ColumnWidth = 820;
    private RichTextLabel _log = null!;
    private PanelContainer _logPanel = null!;

    // Transient pick state owned by the view (mirrors RunSessionView's _selected/_cardPicks/_combatTarget).
    private readonly HashSet<int> _selectedEntities = [];
    private readonly HashSet<string> _selectedCards = [];

    // Options a card offered and the player has taken so far, IN PICK ORDER — a choice resolves in the order
    // it was chosen, so this is a list rather than a set.
    private readonly List<int> _selectedOptions = [];
    private CardInstanceId? _armedCard; // the hand card waiting for a target click
    private int _seenProblems;

    // The act the screen has already announced, so the title card shows once per act rather than every redraw.
    private int _announcedAct;

    // Draw animation: which hand cards were already on screen last render (so newly-drawn cards fly in from
    // the deck), the card nodes queued for that fly-in, and the deck pile's top node (their start point).
    private readonly HashSet<string> _shownHandIds = [];
    private readonly List<Control> _cardsToAnimate = [];
    // The hand's faces as they were last laid out, so `--smoke-format` can measure the real nodes.
    private readonly List<Control> _handFaces = [];
    private Control? _deckTopNode;
    private Control? _deckHolder;              // the pile itself: made once per fight, never rebuilt
    private readonly List<Control> _deckStills = [];
    private Label? _deckCount;
    private static bool _fastForward;   // a smoke probe is walking: draw the screen, do not animate it

    // WHO IS WATCHING. Drawing the screen is for someone who looks at it: a human always, a smoke probe
    // always (that is what those probes are FOR), and a simulated run only when it was asked for with
    // `--sim-ui`. A batch that draws nothing still walks the identical run — the screen reads the session,
    // it never answers for it — it simply stops rebuilding a few thousand nodes nobody sees.
    // `tools/simulate.sh --ui N` keeps N runs of a batch drawing, so the frontend is still walked daily.
    private static bool ShouldDraw =>
        !IsSimulating || OS.GetCmdlineUserArgs().Contains("--sim-ui");

    private bool _drawing = true;

    // Redraws that threw, counted here and added to the run's problems by the simulator.
    private int _screenFaults;
    private Control? _enemyRow;   // the live enemy row, so a probe can measure what the layout did with it
    private Control? _regionArena;  // the fixed regions, kept so a probe can measure that they stay put
    private Control? _regionHand;

    private static RunPlayback? Play => GameHost.Instance.Play;

    private TextureRect? _actPicture;
    private ColorRect? _actScrim;
    private string? _pictureShown;
    private static InteractiveRunSession? Session => Play?.Session;

    public override void _Ready()
    {
        Theme = MoonvineTheme.Build();
        // ── the room this is all happening in (D8-3) ─────────────────────────────
        // The act's own picture, under everything. `Presentation.Encounters[<id>].Art` names it — the slot the
        // export contract has always had, filled per act by the converter — and a room with no picture (or a
        // picture not yet painted) simply leaves the ground showing, which is what every screen did before.
        var background = new ColorRect { Color = MoonvineTheme.Bg };
        background.SetAnchorsPreset(LayoutPreset.FullRect);
        AddChild(background);


        // ── the page: a slim bar across the top, and the room under it at the full width ──────────────────
        // There was a 320-wide sidebar on the right (hero, gold, seed, relics, the deck as a list, the log).
        // The first alpha's players called it obsolete — the deck is on D, the piles have their own views — and
        // its width is exactly what the arena needed to stand four enemies side by side (playtest 2026-09-26).
        // What it still said lives on: the numbers in the top bar, the relics over the hero, the log on L.
        var page = new VBoxContainer();
        page.SetAnchorsPreset(LayoutPreset.FullRect);
        page.AddThemeConstantOverride("separation", 0);
        AddChild(page);

        // The HUD floats over the page's top edge and takes no row of its own.
        _hud = new HBoxContainer { Name = "Hud" };
        _hud.AddThemeConstantOverride("separation", 14);
        var hudPlate = new PanelContainer { Name = "HudPlate" };
        var plate = MoonvineTheme.Panel(MoonvineTheme.BgRaised, MoonvineTheme.Hairline);
        plate.ContentMarginLeft = plate.ContentMarginRight = 12;
        plate.ContentMarginTop = plate.ContentMarginBottom = 2;
        hudPlate.AddThemeStyleboxOverride("panel", plate);
        // Top RIGHT: the centre is where an act's title plate and a room's heading stand, and the right edge above
        // the enemies is the one strip every screen leaves empty.
        hudPlate.SetAnchorsPreset(LayoutPreset.TopRight);
        hudPlate.GrowHorizontal = GrowDirection.Begin;
        hudPlate.OffsetTop = HudTop;
        hudPlate.OffsetRight = -24;
        hudPlate.AddChild(_hud);
        AddChild(hudPlate);


        var mainPanel = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        // ⚠⚠ THE PAGE IS NOT A TABLET, AND A WALL IS NOT FURNITURE. Making PanelContainer wear wood put the
        // material on this container too, where the tile's repeat is plainly visible and the grain competes
        // with everything standing on it. So the page keeps the near-black ground it has had since D0 — and it
        // is also the surface the act's own picture arrives on in D8-3.
        mainPanel.AddThemeStyleboxOverride("panel", MoonvineTheme.Panel(MoonvineTheme.Bg, MoonvineTheme.Hairline));
        var mainHolder = new Control();
        _mainScroll = new ScrollContainer { HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _mainScroll.SetAnchorsPreset(LayoutPreset.FullRect);
        // EVERY ROOM THAT IS NOT A FIGHT STANDS IN THE MIDDLE OF THE PAGE. An event's words used to start in
        // the top-left corner and its buttons ran the full width under them, which on a wide window is a line
        // of text and an empty screen (playtest 2026-09-26). The frame fills the scroll (it EXPANDS, so the
        // ScrollContainer hands it its whole size), centres its one child vertically, and the column in it is
        // a reading width wide; a map taller than the window simply makes the frame taller and scrolls.
        var frame = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center,
        };
        _main = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            CustomMinimumSize = new Vector2(ColumnWidth, 0),
        };
        _main.AddThemeConstantOverride("separation", 10);
        frame.AddChild(_main);
        _mainScroll.AddChild(frame);
        // ⚠⚠ THE PICTURE GOES INSIDE THE PANE, NOT BEHIND IT: the main pane wears an OPAQUE stylebox, so a
        // backdrop hung on the screen's root is drawn, loaded and paid for, and invisible.
        (_actPicture, _actScrim) = BuildActBackdrop(mainHolder);

        mainHolder.AddChild(_mainScroll);
        // The graphical combat scene lives here (hero left, enemies right, hand bottom) — shown only in combat.
        _combatRoot = new Control { Visible = false };
        _combatRoot.SetAnchorsPreset(LayoutPreset.FullRect);
        mainHolder.AddChild(_combatRoot);
        mainPanel.AddChild(mainHolder);
        page.AddChild(mainPanel);

        // The run's log: what happened, in the engine's words. It had a permanent 200-point box; it is read
        // rarely and only when something needs explaining, so it is an overlay on L (and in the Esc menu).
        _logPanel = new PanelContainer { Visible = false, ZIndex = 50 };
        _logPanel.AddThemeStyleboxOverride("panel", MoonvineTheme.Panel(MoonvineTheme.BgRaised, MoonvineTheme.Accent));
        _logPanel.AnchorLeft = 1f; _logPanel.AnchorRight = 1f; _logPanel.AnchorTop = 0f; _logPanel.AnchorBottom = 1f;
        _logPanel.OffsetLeft = -420; _logPanel.OffsetRight = -12; _logPanel.OffsetTop = 12; _logPanel.OffsetBottom = -12;
        _log = new RichTextLabel { FitContent = false, ScrollFollowing = true, BbcodeEnabled = true };
        _log.AddThemeFontSizeOverride("normal_font_size", 14);
        _log.AddThemeFontSizeOverride("bold_font_size", 14);
        _log.AddThemeFontSizeOverride("italics_font_size", 14);
        _logPanel.AddChild(_log);
        AddChild(_logPanel);

        _drawing = ShouldDraw;
        if (_drawing)
        {
            GameHost.Instance.StateChanged += Rebuild;
            // At a table the votes move without the run moving; the map's markers follow them.
            NetSession.Instance.LobbyChanged += Rebuild;
            Rebuild();
        }

        _fastForward = OS.GetCmdlineUserArgs().Any(a => a.StartsWith("--smoke", StringComparison.Ordinal) && a != "--smoke-effects")
            || IsSimulating;

        if (IsSimulating)
            _ = SimulateRun();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-run"))
            SmokeRun();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-cauldron"))
            _ = SmokeCauldron();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-wand"))
            _ = SmokeWand();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-brooms"))
            _ = SmokeBrooms();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-desk"))
            _ = SmokeDesk();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-target"))
            SmokeTarget();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-draw"))
            _ = SmokeDraw();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-effects"))
            _ = SmokeEffects();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-piles"))
            _ = SmokePiles();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-keywords"))
            _ = SmokeKeywords();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-relicsize"))
            _ = SmokeRelicSize();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-keys"))
            _ = SmokeKeys();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-preview"))
            _ = SmokePreview();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-intents"))
            _ = SmokeIntents();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-peek"))
            _ = SmokePeek();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-report"))
            _ = SmokeReport();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-mapkey"))
            _ = MapKeyShot();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-map"))
            _ = MapShot(); // a fresh run parks at the entry fork — screenshot the map
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-full"))
            SmokeFull();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-timing"))
            SmokeTiming();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-reward"))
            _ = SmokeReward();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-statuses"))
            SmokeStatuses();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-shop"))
            _ = SmokeRoom(MapNodeTags.Shop, "smoke-shop.png");
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-event"))
            _ = SmokeRoom(MapNodeTags.Event, "smoke-event.png");
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-treasure"))
            _ = SmokeRoom(MapNodeTags.Treasure, "smoke-treasure.png");
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-rest"))
            _ = SmokeRoom(MapNodeTags.Rest, "smoke-rest.png");
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-upgrade"))
            _ = SmokeRoom(MapNodeTags.Rest, "smoke-upgrade.png", andThen: "improve");
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-ambush"))
            _ = SmokeRoom(MapNodeTags.MultiCombat, "smoke-ambush.png");
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-elite"))
            _ = SmokeRoom(MapNodeTags.Elite, "smoke-elite.png");
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-screens"))
            _ = SmokeScreens();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-marathon"))
            _ = SmokeMarathon();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-crowd"))
            _ = SmokeCrowd();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-boss"))
            _ = SmokeBoss(BossActArgument());
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-tooltips"))
            _ = SmokeTooltips();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-format"))
            _ = SmokeFormat();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-bug-run"))
            _ = SmokeBugInRun();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-quit") && SmokeQuitLeftAt is not null)
            _ = SmokeResumeLanding();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-quit"))
            _ = SmokeSaveAndQuit();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-shelf"))
            _ = SmokeShelf();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-window"))
            _ = SmokeWindow();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-archive-run"))
            _ = SmokeArchiveRun();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-hover"))
            _ = SmokeHover();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-summaries"))
            SmokeSummaries();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-log"))
            _ = SmokeLog();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-tutorial"))
            _ = SmokeTutorial();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-trial-encounter"))
            _ = SmokeTrialEncounter();
        else if (OS.GetCmdlineUserArgs().Contains("--smoke-trial"))
            _ = SmokeTrial();
        else if (OS.GetCmdlineUserArgs().FirstOrDefault(a => a.StartsWith("--smoke-encounter=", StringComparison.Ordinal)) is { } fight)
            _ = SmokeEncounter(fight["--smoke-encounter=".Length..]);
    }

    // `--smoke-encounter=<id>`: the fight as it opens, then again after one turn of the first playable card
    // aimed at the first enemy — so a rule that answers what the player does is on the picture too.
    private async System.Threading.Tasks.Task SmokeEncounter(string id)
    {
        await ToSignal(GetTree().CreateTimer(2.0), SceneTreeTimer.SignalName.Timeout);
        if (Play?.Seat is not { Current: not null } driver || DisplayServer.GetName().Contains("headless"))
        {
            GD.Print($"!! PROBLEM smoke-encounter {id}: no fight on screen");
            GetTree().Quit(1);
            return;
        }
        GetViewport().GetTexture().GetImage().SavePng($"user://smoke-encounter-{id}-1.png");
        var combat = driver.Current!;
        var hero = combat.State.GetCombatant(combat.HeroId);
        var enemy = combat.State.Combatants.FirstOrDefault(c => c.IsAlive && c.Id != combat.HeroId);
        foreach (var card in combat.Hand.Take(2).ToList())
            if (CanAfford(card) && driver.Current is not null)
                driver.PlayCard(card.Id, enemy?.Id);
        if (driver.Current is not null)
            driver.EndTurn();
        await CaptureThenQuit($"smoke-encounter-{id}-2.png", Play?.Error is null ? 0 : 1);
    }

    // EVERY EVENT BRANCH, SAID IN PLAIN WORDS: the line EffectSummary reads off each choice of each event in the
    // document, and a count of the branches it could only shrug at ("Something …") or had nothing to say about.
    private void SmokeSummaries()
    {
        var blueprint = GameHost.Instance.Blueprint;
        int total = 0, silent = 0, shrug = 0;
        foreach (var (id, script) in blueprint.Events.OrderBy(e => e.Key, StringComparer.Ordinal))
            foreach (var situation in script.Situations.Values)
                foreach (var choice in situation.Choices)
                {
                    total++;
                    var plain = EffectSummary.Of(choice, Play, id, situation);
                    if (plain.Length == 0) silent++;
                    if (plain.Contains("Something", StringComparison.Ordinal)) shrug++;
                    if (OS.GetCmdlineUserArgs().Contains("--all") || plain.Contains("Something", StringComparison.Ordinal))
                        GD.Print($"  {id}/{situation.Id}/{choice.Id}: {Say(choice.TextKey ?? choice.Id)} ⟶ {(plain.Length == 0 ? "(nothing)" : plain)}");
                }
        GD.Print($"smoke-summaries: {total} branches · {total - silent} described · {silent} say nothing (a plain "
            + $"continue or bookkeeping) · {shrug} only half-described");
        GetTree().Quit();
    }

    // Walk the screen the way a mouse would and report what is EXPLAINED and what is not: every piece of text
    // on it, whether hovering it says anything, and — the part that matters — every label that uses a word the
    // glossary knows while offering no hover at all. A name with no explanation is the thing this checks for.
    private async System.Threading.Tasks.Task SmokeTooltips()
    {
        // Get into a fight first: combat is where the most named things are on screen at once.
        var session = Session;
        var play = Play;
        for (var step = 0; step < 400 && session is not null && play is not null; step++)
        {
            if (play.Seat?.Current is not null && session.Run.VisitedNodes.Count > 1)
                break;
            if (play.Seat?.Current is { } fight)
            {
                if (!fight.IsHeroTurn)
                    break;
                var hero = fight.State.GetCombatant(fight.HeroId);
                var card = fight.Hand.FirstOrDefault(c =>
                    !c.DefinitionId.value.Contains("red_tape") && CanAfford(c));
                var target = fight.State.Combatants
                    .FirstOrDefault(c => c.Id != fight.HeroId && c.IsAlive
                        && c.TeamId == StandardCombatIds.EnemyTeam)?.Id;
                if (card is not null)
                    play.Seat.PlayCard(card.Id, target);
                else
                    play.Seat.EndTurn();
            }
            else if (session.IsAwaitingNodeChoice)
                session.PickNode(session.PendingNodeChoices
                    .FirstOrDefault(n => n.HasTag(MapNodeTags.Combat))?.Id.Value
                    ?? session.PendingNodeChoices[0].Id.Value);
            else if (session.IsAwaitingInterlude)
                session.Continue();
            else if (session.IsAwaitingEntities)
                session.PickEntities([0]);
            else if (session.IsAwaitingChoice)
                session.Pick(session.PendingChoices[^1].Id);
            else
                break;
        }
        Rebuild();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        ReportTooltips("combat");
        GetTree().Quit();
    }

    // HOW MANY PICTURES ARE ACTUALLY ON THE SCREEN — counted off the live scene, not off the code that built
    // it. D5's claim is that every place the player chooses something draws the thing rather than describing
    // it, and the only honest way to check that is to walk what was drawn and ask each texture where it came
    // from: an art slot, or the frame and the furniture. A screen that should be offering cards and reports
    // zero cards is the bug this exists to catch.
    private void ReportPictures(string screen)
    {
        // ⚠ THE PANE AND THE SIDEBAR ARE COUNTED APART. The shelf on the right wears the relics the player
        // already owns and is on screen whatever room they are in — counted together with the pane, a room that
        // draws nothing at all would still report a relic, and the number would stop meaning "this screen draws
        // what it is offering", which is the only thing it is for.
        GD.Print($"smoke-pictures [{screen}]: pane {Census(_main)}{Census(_combatRoot, add: true)} · "
            + $"worn {Census(_hud)}");
    }

    private static string Census(Godot.Node? root, bool add = false)
    {
        var slots = new Dictionary<string, int> { ["cards"] = 0, ["relics"] = 0, ["enemies"] = 0, ["characters"] = 0 };
        var furniture = 0;
        if (root is not null)
            Walk(root);

        void Walk(Godot.Node node)
        {
            foreach (var child in node.GetChildren())
            {
                if (child is TextureRect { Texture: { } texture })
                {
                    var path = texture.ResourcePath;
                    var kind = slots.Keys.FirstOrDefault(k => path.StartsWith($"res://assets/art/{k}/", StringComparison.Ordinal));
                    if (kind is not null)
                        slots[kind]++;
                    else
                        furniture++; // the card frame, the deck back — drawn, but not a slot
                }
                Walk(child);
            }
        }

        var total = slots.Values.Sum() + furniture;
        if (add && total == 0)
            return ""; // the combat root is empty outside a fight and has nothing to say about it
        return (add ? " + " : "")
            + $"{slots["cards"]} card · {slots["relics"]} relic · {slots["enemies"]} body · "
            + $"{slots["characters"]} hero · {furniture} frame";
    }

    // HOW MUCH OF A COLUMN THE ARENA ACTUALLY SHOWS. D4a chose to let the arena SCROLL rather than push the
    // hand off the bottom, and "what does not fit is reachable rather than gone" has been the answer ever
    // since — but nobody had ever put a number on how much does not fit. At an Act V boss the answer turned
    // out to be "the telegraph", which is not a thing a player can be asked to go looking for. This is the
    // number to watch whenever anything in a column grows.
    private void ReportArena()
    {
        if (_regionArena is not { } band || !IsInstanceValid(band)
            || _enemyRow is not { } row || !IsInstanceValid(row))
            return;
        var tallest = row.GetChildren().OfType<Control>().Select(c => c.Size.Y).DefaultIfEmpty(0).Max();
        var shown = band.Size.Y;
        GD.Print($"  arena: viewport {shown:0} tall, tallest column {tallest:0}"
            + (tallest > shown + 1 ? $" — {tallest - shown:0} BELOW THE FOLD (scroll)" : " — all of it visible"));
    }

    // What on this screen is explained, and what names something without offering a hover.
    private void ReportTooltips(string screen)
    {
        var explained = 0;
        var mute = new List<string>();
        var samples = new List<string>();
        var all = 0;
        Walk(this, "");

        // `inherited` is the tooltip the mouse would actually find: a label that lets the pointer through
        // (MouseFilter.Ignore, the default for a Label) is hovered as whatever sits beneath it, so a card's
        // rules text is explained by the card's own hover and must not be counted as mute.
        void Walk(Godot.Node node, string inherited)
        {
            foreach (var child in node.GetChildren())
            {
                var passed = inherited;
                if (child is Control control)
                {
                    if (!string.IsNullOrWhiteSpace(control.TooltipText))
                        passed = control.TooltipText;
                    if (TextOf(control) is { Length: > 0 } text)
                    {
                        all++;
                        if (!string.IsNullOrWhiteSpace(passed))
                        {
                            explained++;
                            if (passed.Contains(" — ", StringComparison.Ordinal))
                                samples.Add(passed);
                        }
                        else if (Glossary.In(text, limit: 1).Count > 0)
                            mute.Add(text.Replace("\n", " · "));
                    }
                }
                Walk(child, passed);
            }
        }

        GD.Print($"smoke-tooltips [{screen}]: {all} labelled controls, {explained} with a hover, "
            + $"{mute.Count} naming something the glossary knows with no hover at all");
        foreach (var line in mute.Distinct().Take(15))
            GD.Print($"  UNEXPLAINED: {line}");
        // A couple of the actual hovers, so the check reports what a player would READ, not just that a
        // string is non-empty.
        foreach (var sample in samples.Distinct().Take(3))
            GD.Print($"  EXAMPLE ⟨{sample.Replace("\n", " ⏎ ")}⟩");
    }

    private static string? TextOf(Control control) => control switch
    {
        Button button => button.Text,
        Label label => label.Text,
        _ => null,
    };

    // Play the WHOLE game — every act, every room the route holds, to the last god — through the real screens
    // (every answer goes through the same Rebuild the player sees). What it proves is that the frontend holds
    // up all the way: the map redraws for each new act, the act title card fires, the gauntlet's roll call and
    // divine rule area appear where they should, no screen throws a hundred rooms in. The engine-side coverage
    // lives in bnb-content's own walk; this one is about the UI.
    private async System.Threading.Tasks.Task SmokeMarathon()
    {
        var session = Session;
        var play = Play;
        var rooms = new List<string>();
        // What each room COST to answer, in wall-clock seconds and in answers. Every answer replays the run
        // from its baseline, so this is the one number that says whether a fourth act is affordable — a per-act
        // mean the report can state rather than a hundred room lines somebody has to read.
        var roomCost = new List<(int Act, double Seconds, int Answers)>();
        var acts = 1;
        string? lastRoom = null;
        var roomOpenedAt = 0.0;
        var roomOpenedAtStep = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var reason = "the run finished";

        // The greedy player's three guards, learned the hard way by bnb-content's RunWalker: a play the engine
        // REFUSED must not be tried again, a play that moved NOTHING on the table must not be repeated (a card
        // is allowed to put a fresh copy of itself back in your hand — Act III's Make Amends does it on purpose
        // — and a greedy player will then play it for ever), and both a turn and a fight need a ceiling. A
        // probe without them does not fail: it spends its whole step budget in one room and reports "Ongoing".
        // Note what a fight is NOT identified by: the ICombatView object. Under the replay model the
        // fight is rebuilt from the blueprint on every single answer, so comparing instances says "a new fight"
        // every step and silently resets every counter below. A fight begins when the driver has one and ends
        // when it no longer does; turns are counted where this probe itself ends them.
        var inFight = false;
        var turn = 0;
        var playsThisTurn = 0;
        var refused = new HashSet<CardInstanceId>();
        var barren = new HashSet<string>(StringComparer.Ordinal);
        var timesPlayed = new Dictionary<string, int>(StringComparer.Ordinal);
        string? lastPlayed = null;
        var tableBeforeThePlay = "";
        void NewTurn()
        {
            playsThisTurn = 0;
            lastPlayed = null;
            refused.Clear();
            barren.Clear();
            timesPlayed.Clear();
        }

        for (var step = 0; step < 20000 && session is not null && play is not null && !session.IsComplete; step++)
        {
            if (session.Error is not null || play.Error is not null)
            {
                reason = "an error was raised";
                break;
            }
            // Let the engine breathe. Every answer rebuilds this screen out of fresh Control nodes and frees
            // the old ones with QueueFree, which is DEFERRED: a walk that never yields never lets the tree
            // collect anything, and the whole game's worth of discarded screens is 14 GB of resident memory —
            // the marathon printed its Victory line and was then killed by the OOM killer on the way out.
            // One frame every twenty answers costs nothing and keeps it under a normal footprint.
            if (step % 20 == 19)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            if (session.Run.CurrentNodeId?.Value is { } here && here != lastRoom)
            {
                lastRoom = here;
                var node = session.Run.Map.Nodes.FirstOrDefault(n => n.Id.Value == here);
                rooms.Add($"{session.Run.ActNumber}:{MapView.Role(node ?? throw new InvalidOperationException(here))}");
                if (rooms.Count > 1)
                    roomCost.Add((acts, clock.Elapsed.TotalSeconds - roomOpenedAt, step - roomOpenedAtStep));
                roomOpenedAt = clock.Elapsed.TotalSeconds;
                roomOpenedAtStep = step;
                acts = Math.Max(acts, session.Run.ActNumber);
                // The latency curve, room by room: under the replay model every answer re-runs the whole run,
                // so what this prints is how the game FEELS as it gets longer.
                GD.Print($"  [{clock.Elapsed.TotalSeconds,7:0.0}s, {step,5} answers] "
                    + $"act {session.Run.ActNumber} {here} {rooms[^1].Split(':')[1]}");
            }

            if (play.Seat?.Current is null && inFight)
            {
                inFight = false;
                turn = 0;
                NewTurn();
            }

            if (play.Seat is { Current: not null } driver)
            {
                inFight = true;
                if (driver.PendingOptionChoice is { } options)
                    driver.SupplyOptionChoice(
                        [.. Enumerable.Range(0, Math.Min(driver.PendingOptionChoiceCount, options.Count))]);
                else if (driver.PendingCardChoice is { } cards)
                    driver.SupplyCardChoice([.. cards.Take(driver.PendingCardChoiceCount).Select(c => c.Id)]);
                else if (driver.Current!.IsHeroTurn)
                {
                    var combat = driver.Current;

                    // A play only FINISHES here: a card that asks a question parks halfway through its own
                    // resolution, so a reading taken the moment PlayCard returns straddles an open question.
                    if (lastPlayed is { } finished)
                    {
                        if (TableState(combat) == tableBeforeThePlay)
                            barren.Add(finished);
                        lastPlayed = null;
                    }

                    var hero = combat.State.GetCombatant(combat.HeroId);
                    // How much Energy this turn may still spend: everything, unless a measure is standing.
                    var measure = Measure(hero);
                    var room = measure > 0 ? measure - Spent(combat) : int.MaxValue;
                    if (measure > 0)
                        MeasureSeen(measure, Energy(hero) + Spent(combat));

                    // ⚠⚠ NOT OVERSHOOTING IS NOT THE SAME AS LANDING. "Spend exactly X" asks for a SUBSET of
                    // the hand that sums to X, and a walker that simply takes the first card still fitting
                    // stops at 2 of 3 whenever no 1-cost card comes after it — it missed by one, every time,
                    // and the act reads the distance. Measured before this line existed: 47 measures stood in
                    // front of it and it still died to the Reader. So the order of preference is: the card
                    // that FINISHES the measure exactly, then the cheapest (which leaves the most reachable
                    // remainder). Subset-sum, at the only scale this game ever asks for it.
                    var card = combat.Hand
                        .Where(c =>
                            !c.DefinitionId.value.Contains("red_tape")
                            && !c.DefinitionId.value.Contains("unsigned_form")
                            && !refused.Contains(c.Id) && !barren.Contains(c.DefinitionId.value)
                            && CanAfford(c)
                            && EffectiveCost(hero, c.DefinitionId.value) <= room)
                        .OrderBy(c => measure > 0 && EffectiveCost(hero, c.DefinitionId.value) == room ? 0 : 1)
                        .ThenBy(c => measure > 0 ? EffectiveCost(hero, c.DefinitionId.value) : 0)
                        .FirstOrDefault();
                    var target = combat.State.Combatants
                        .FirstOrDefault(c => c.Id != combat.HeroId && c.IsAlive
                            && c.TeamId == StandardCombatIds.EnemyTeam)?.Id;
                    if (card is not null)
                    {
                        var stepsBefore = combat.Steps.Count;
                        tableBeforeThePlay = TableState(combat);
                        lastPlayed = card.DefinitionId.value;
                        driver.PlayCard(card.Id, target);
                        if (Refused(driver.Current, stepsBefore))
                            refused.Add(card.Id);
                        // THE SAME FOURTH GUARD THE SIMULATOR HAS, and the marathon needed it the moment the
                        // maps changed: Act III's Make Amends puts a fresh COPY of itself in your hand, so
                        // every play moves the table and none of them is barren. A greedy player plays it
                        // fifty times, and this probe then reports a stuck turn that is nothing of the kind.
                        // Nobody plays one card six times in a turn — and with that said, the fifty-card stop
                        // below goes back to meaning what it is for: a turn that genuinely cannot end.
                        timesPlayed[card.DefinitionId.value] = timesPlayed.GetValueOrDefault(card.DefinitionId.value) + 1;
                        if (timesPlayed[card.DefinitionId.value] >= 6)
                            barren.Add(card.DefinitionId.value);
                        if (++playsThisTurn >= PlaysInATurnNobodyMakes)
                        {
                            reason = $"a turn at {Where(session)} played {playsThisTurn} cards without ending "
                                + $"— last '{card.DefinitionId.value}'";
                            break;
                        }
                    }
                    else
                    {
                        if (measure > 0)
                            MeasureTaken(measure, Spent(combat));
                        driver.EndTurn();
                        NewTurn();
                        if (++turn >= TurnsAFightShouldNotNeed)
                        {
                            reason = $"the fight at {Where(session)} did not end in {turn} turns";
                            break;
                        }
                    }
                }
                else
                {
                    // The enemy turn resolves synchronously under replay, so parking here means the fight is
                    // waiting for something this probe does not know how to answer. Say which fight, and say so.
                    reason = $"the fight at {Where(session)} parked on the enemy's turn";
                    break;
                }
            }
            else if (session.IsAwaitingNodeChoice)
                session.PickNode(session.PendingNodeChoices[^1].Id.Value);
            else if (session.IsAwaitingEntities && session.PendingEntities is { } entities)
                session.PickEntities([.. Enumerable.Range(0, Math.Min(entities.Count, entities.Displays.Count))]);
            else if (session.IsAwaitingChoice)
                session.Pick(session.PendingChoices[0].Id);
            else if (session.IsAwaitingInterlude)
                session.Continue();
            else
            {
                reason = $"nothing at {Where(session)} was awaiting an answer";
                break;
            }

            if (step == 19999)
                reason = $"the step limit ran out at {Where(session)}";
        }

        var costByAct = roomCost.GroupBy(c => c.Act).ToDictionary(
            g => g.Key.ToString(System.Globalization.CultureInfo.InvariantCulture),
            g => (Seconds: g.Sum(c => c.Seconds), Rooms: g.Count(), Answers: g.Sum(c => c.Answers)));
        var byAct = rooms.GroupBy(r => r.Split(':')[0])
            .Select(g =>
            {
                var cost = costByAct.GetValueOrDefault(g.Key);
                var perRoom = cost.Rooms == 0 ? 0 : cost.Seconds / cost.Rooms;
                return $"act {g.Key}: {g.Count()} rooms ({string.Join(" ", g.GroupBy(x => x.Split(':')[1]).Select(k => $"{k.Key}×{k.Count()}"))}) "
                    + $"— {cost.Seconds:0.0}s, {perRoom:0.0}s/room over {cost.Answers} answers";
            });
        GD.Print($"smoke-marathon: result={session?.Run.Result} acts={acts} rooms={rooms.Count} "
            + $"seconds={clock.Elapsed.TotalSeconds:0.0} "
            + $"error={session?.Error ?? Play?.Error ?? "none"} stopped because {reason}");
        foreach (var line in byAct)
            GD.Print($"  {line}");
        // WHAT THE RUN FELLED (RunTally) beside the rooms that should have produced it: at least one boss body per
        // boss room and one elite body per elite room, or the ranking counts something other than what it says.
        var tally = RunTally.Counts;
        GD.Print($"smoke-marathon: felled enemies={tally.GetValueOrDefault(RunTally.Enemies)} "
            + $"elites={tally.GetValueOrDefault(RunTally.Elites)} bosses={tally.GetValueOrDefault(RunTally.Bosses)} "
            + $"· elite rooms={rooms.Count(r => r.Split(':')[1] == "elite")} boss rooms={rooms.Count(r => r.Split(':')[1] == "boss")}");
        GD.Print($"smoke-marathon: played {RunTally.Plays.Values.Sum()} cards of {RunTally.Plays.Count} kinds "
            + "(card picks are written by the recorder, which a probe does not attach)");
        // THE MUSIC, OVER A WHOLE GAME. The one place the cue policy is asked every question in the order a
        // player would meet them — five acts, every shop, campfire, elite and boss. The number is the point:
        // it should be a few dozen over a hundred rooms. Thousands would mean the music restarts on redraws,
        // and one would mean it never follows the run at all.
        if (MusicDirector.Instance is { } music)
            GD.Print($"  music: {music.Changes} changes over {rooms.Count} rooms, "
                + $"{music.Visited.Count} of 10 tracks reached "
                + $"({string.Join(" ", music.Visited.OrderBy(t => t.ToString(), StringComparer.Ordinal))}), "
                + $"ending on {music.Current}");
        QuitWhenMapArtDone();
    }

    // With BNB_MAPART_DUMP set the marathon is also the way to see every act's map art: the last act's is still
    // being drawn when the run ends, so the probe waits for it (a minute at most) before it leaves.
    private async void QuitWhenMapArtDone()
    {
        if (System.Environment.GetEnvironmentVariable("BNB_MAPART_DUMP") is not null)
            for (var i = 0; i < 120 && MapArt.Bake.Busy; i++)
                await ToSignal(GetTree().CreateTimer(0.5), SceneTreeTimer.SignalName.Timeout);
        GetTree().Quit();
    }

    // The walk guards, the bot's: a turn that plays this many cards is not a turn, and a fight that needs
    // this many turns is not a fight. Named once (R4) so the probes and the runner cannot disagree about them.
    private const int PlaysInATurnNobodyMakes = RunBot.PlaysInATurnNobodyMakes;

    // ⚠⚠ A BODY THE PROBE CANNOT LOSE — AND 9999 WAS NOT ONE. Every walking probe was started with 9999 hp
    // and the line beside it called that immortal. It is not: the greedy walker plays worse than the
    // simulator's random one, takes more damage over four acts than a whole immortal SIM run takes over five,
    // and DIED. `--smoke-boss 5` ended `act=4 boss=NO ... error=none` at `hero at 0/9999` and exited 0 for as
    // long as anyone had been reading it; `--smoke-screens` hit the same wall on its first run and reported
    // Act V unreached from top to bottom.
    //
    // A screenshot probe is not a balance measurement — it exists to REACH the screen it was aimed at. So the
    // probes get a body that cannot run out, and the balance question keeps its own honest 9999 in
    // `--sim-immortal`, where the golden set measures it.
    public const int ProbeBody = 9_999_999;
    private const int TurnsAFightShouldNotNeed = RunBot.TurnsAFightShouldNotNeed;

    // Everything about the table a play could visibly move — the reading that tells a barren play from a
    // useful one. One definition, in the bot (R4), where the guard that uses it lives.
    private static string TableState(ICombatView combat) => combat switch
    {
        InteractiveCombat solo => RunBot.TableState(solo),
        PartyCombatSeatView seat => RunBot.TableState(seat.Combat, seat.HeroId),
        _ => "",
    };

    // Did the play go through? One definition, in the bot (R4).
    private static bool Refused(ICombatView? combat, int stepsBefore) =>
        RunBot.Refused(combat as InteractiveCombat, stepsBefore);

    // Where the run stands, in the two names that identify a room. ⚠ One definition, in the bot (R4): this
    // string is in every probe's report and in every runner's log, and two copies of it drift.
    internal static string Where(InteractiveRunSession session) => RunBot.Where(session);

    // THE WIDEST FIGHT THE GAME CAN PUT ON ONE SCREEN, which nothing had ever looked at. A boss with three
    // volumes standing beside it is four enemy bodies plus the hero, and this is the one thing a fight cannot
    // report about itself: every rule resolves correctly while the fifth column sits past the right edge with
    // its health bar and its intent on it.
    //
    // So the probe walks to a crowd, measures what the layout actually did — the row's own width against the
    // room it was given — and says whether anything is off the screen. Then it captures the frame, because
    // "it fits" and "it reads" are two different questions and only one of them is arithmetic.
    private async System.Threading.Tasks.Task SmokeCrowd()
    {
        const int Wanted = 3;   // three enemies + the hero = the four bodies G-5 asks about; four is the most
        var crowded = new[] { MapNodeTags.MultiCombat, MapNodeTags.Elite, MapNodeTags.Boss };

        // Which fights an act fields is drawn per run, so ONE seed is not a search: seed 7 walks both acts
        // without ever meeting a third body. Try a handful and stop at the first crowd — this probe exists to
        // look at a wide fight, and a run that has none has nothing to say about how a wide fight is drawn.
        var best = 0;
        foreach (var seed in new[] { 5, 7, 1, 2, 3, 4, 6, 8 })   // 5 is the one this search first found
        {
            GameHost.Instance.StartNewRun(seed, health: ProbeBody, mapGenerator: WalkedGenerator());
            best = Math.Max(best, await WalkUntil(
                stop: () => Enemies().Count >= Wanted,
                prefer: node => crowded.Any(node.HasTag),
                budget: 700));
            if (Enemies().Count >= Wanted)
            {
                GD.Print($"  crowd found on seed {seed}");
                break;
            }
        }

        Rebuild();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var bodies = Enemies().Count;
        var row = _enemyRow;
        var rowWidth = row is not null && IsInstanceValid(row) ? row.Size.X : -1;
        var rowRight = row is not null && IsInstanceValid(row) ? row.GlobalPosition.X + rowWidth : -1;
        var screen = GetViewportRect().Size.X;

        GD.Print($"smoke-crowd: enemies={bodies} (widest reached {best}) row={rowWidth:0} "
            + $"right={rowRight:0}/{screen:0} offscreen={(rowRight > screen + 1 ? "YES" : "no")} "
            + $"error={Session?.Error ?? Play?.Error ?? "none"}");
        GD.Print($"  facing: {Facing()}");

        ReportArena();

        if (bodies < Wanted)
            GD.Print($"  NOTE no fight of {Wanted}+ bodies was reached inside the budget");

        ReportTooltips("crowd");
        await CaptureThenQuit("smoke-crowd.png");
    }

    // The eyes-on pass the presentation work is judged by: stand in a named act's BOSS fight and capture it.
    // A boss is the only place the phase banner, the dial and a five-body row can all be wrong at once, and
    // walking there is the only way to see them — the fight cannot report its own layout.
    private async System.Threading.Tasks.Task SmokeBoss(int act)
    {
        var wanted = BossNameArgument();

        // A KNOWN SEED SKIPS THE SEARCH. Finding a named god costs one whole five-act walk per seed tried,
        // so the search below is minutes of walking to reach a fight somebody already knows where to find.
        // `--seed <n>` is the answer written down: nanna_sin is on 1, inanna on 5.
        if (BossSeedArgument() is { } pinned)
            GameHost.Instance.StartNewRun(pinned, health: ProbeBody, mapGenerator: WalkedGenerator());

        bool Found() => Session is { } s && s.Run.ActNumber >= act
            && Play?.Seat?.Current is not null && AtABoss()
            && (wanted.Length == 0 || Enemies().Any(e =>
                e.DefinitionId.value.Contains(wanted, StringComparison.OrdinalIgnoreCase)));

        // ⚠⚠ A BUDGET IS A MEASUREMENT OF A MAP, AND THE MAP WAS REBUILT UNDER IT. 9000 steps carried this
        // probe to an Act V god when D6 measured it; after the map rework (S1-S15) the same 9000 stop in Act
        // IV — the acts are longer now (Act IV alone lays out 36 rows, `--smoke-generators`) — and a walk that
        // runs out prints `boss=NO ... error=none`, a sentence that reads like nothing is wrong. The eyes-on
        // probe the whole visual arc is judged by had quietly stopped looking at the thing it is for.
        await WalkUntil(stop: Found, prefer: node => node.HasTag(MapNodeTags.Boss), budget: 25000);

        // A NAMED boss may not be in this run at all: Act V fields THREE OF SIX gods, in an order the seed
        // picks, so asking for one god and walking one run is asking for a one-in-two chance. The crowd probe
        // learnt this first — one seed is not a search — and a god is the sharper case, because the whole
        // point of aiming the probe is to look at a fight that is not the one the default seed happens to
        // hold.
        if (!Found() && wanted.Length > 0 && BossSeedArgument() is null)
            foreach (var seed in new[] { 5, 7, 1, 2, 3, 4, 6, 8, 9, 11 })
            {
                GameHost.Instance.StartNewRun(seed, health: ProbeBody, mapGenerator: WalkedGenerator());
                await WalkUntil(stop: Found, prefer: node => node.HasTag(MapNodeTags.Boss), budget: 25000);
                if (Found())
                {
                    GD.Print($"  '{wanted}' found on seed {seed}");
                    break;
                }
            }

        // Pass the requested rounds WITHOUT attacking: the probe is unkillable, so ending the turn is the one
        // way to let the fight develop without also ending it.
        //
        // …unless the fight's state is a consequence of what the PLAYER does, which `--plays N` is for.
        // Inanna claims a card whether or not anybody moves, so watching her needed nothing; Nanna-Sin counts
        // the Nth card played in a turn, and a probe that never plays a card counts nothing and reports an
        // empty hand — which would read as "the stamp never reaches the screen" when the truth is that the
        // probe never gave it anything to stamp.
        for (var round = 0; round < BossRoundsArgument() && Play?.Seat?.Current is { } waiting; round++)
        {
            if (waiting.IsHeroTurn)
            {
                for (var played = 0; played < BossPlaysArgument(); played++)
                {
                    if (Play?.Seat is not { } driver || driver.Current is not { } fight
                        || !fight.IsHeroTurn)
                        break;
                    // A card that asks a question parks the whole fight until it is answered — and an
                    // unanswered question refuses every End Turn after it, so a probe that plays without
                    // answering passes one round and reports six.
                    if (driver.PendingOptionChoice is { } options)
                    {
                        driver.SupplyOptionChoice(
                            [.. Enumerable.Range(0, Math.Min(driver.PendingOptionChoiceCount, options.Count))]);
                        continue;
                    }
                    if (driver.PendingCardChoice is { } cards)
                    {
                        driver.SupplyCardChoice([.. cards.Take(driver.PendingCardChoiceCount).Select(c => c.Id)]);
                        continue;
                    }
                    var hand = fight.State.GetCombatant(fight.HeroId);
                    var playable = fight.Hand.FirstOrDefault(c =>
                        !c.DefinitionId.value.Contains("red_tape")
                        && !c.DefinitionId.value.Contains("unsigned_form")
                        && CanAfford(c));
                    if (playable is null)
                        break;
                    driver.PlayCard(playable.Id, fight.State.Combatants
                        .FirstOrDefault(c => c.Id != fight.HeroId && c.IsAlive
                            && c.TeamId == StandardCombatIds.EnemyTeam)?.Id);
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                }

                if (Play?.Seat is { Current: { IsHeroTurn: true } }
                    && Play.Seat.PendingOptionChoice is null
                    && Play.Seat.PendingCardChoice is null)
                    Play.Seat.EndTurn();
            }
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        Rebuild();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var combat = Play?.Seat?.Current;
        GD.Print($"smoke-boss {act}: act={Session?.Run.ActNumber} boss={(AtABoss() ? "yes" : "NO")} "
            + $"round={combat?.Round} ended={_walkEnded} error={Session?.Error ?? Play?.Error ?? "none"}");
        GD.Print($"  facing: {Facing()}");
        GD.Print($"  measures: {MeasureReport()}");
        ReportArena();   // an Act V arena is the shortest in the game — its rule band costs it 104 points
        // The Divine Rule Area, read back out of the tree it was built into: a headless probe cannot take a
        // screenshot, so this is the only way to say that the one UI surface Act V's design REQUIRES is
        // actually on the screen and not merely a method that returned without throwing.
        GD.Print($"  divine rule area: {DivineRuleOnScreen() ?? "none"}");
        // …and the same question for the stamp a fight puts on the CARDS. Inanna's whole decision is "which
        // of these is hers", and a mark the engine can see and the player cannot is not a decision.
        GD.Print($"  card stamps: {StampsOnScreen()}");
        // …and how far into a boss's future the screen is actually showing. Nanshe's tablet promises three
        // days at once, and until this step the screen drew one whatever the player had been granted.
        GD.Print($"  forecast: {ForecastOnScreen()}");
        // What the worn relics have DONE this fight, as the engine counted it — what the grid lights up by.
        if (Play?.Seat?.Current is { } fought)
            GD.Print($"  relic activity: {string.Join(", ", _relicTiles.Keys.Select(relic => $"{relic}={fought.State.TriggerActivity.Where(t => t.Key.value.StartsWith(relic, StringComparison.Ordinal)).Sum(t => t.Value)}"))}"
                + $" · flares so far {_flares}");
        if (combat is not null)
            foreach (var body in combat.State.Combatants)
                GD.Print($"  [{Name(body, combat)}] {StatusLine(combat, body)}");

        ReportTooltips($"boss{act}");
        // ⚠⚠ NOT ARRIVING IS A FAILURE, NOT A REPORT. This probe spent weeks printing `act=4 boss=NO` and
        // exiting 0 — a sentence that reads like a note beside a success. It is aimed at ONE fight, so
        // standing anywhere else is the only way it can fail, and that is what its exit code now says. The
        // picture is still taken: it is the evidence of where the walk ended up instead.
        var arrivedAtTheBoss = Session is { } at && at.Run.ActNumber >= act && AtABoss();
        if (!arrivedAtTheBoss)
            GD.Print($"!! PROBLEM smoke-boss {act}: the walk never stood in an act-{act} boss fight — "
                + $"it ended in act {Session?.Run.ActNumber.ToString() ?? "—"}, {_walkEnded}");
        await CaptureThenQuit($"smoke-boss{act}.png", arrivedAtTheBoss ? 0 : 1);
    }

    // Which stamps are on the hand as DRAWN — the labels themselves, not the marks the state carries. A card
    // the engine has marked and the screen has not is exactly the failure this reports.
    private string StampsOnScreen()
    {
        var labels = new List<string>();
        void Collect(Godot.Node node)
        {
            if (node is Label label && CardMarks.Values.Any(m => m.Label == label.Text))
                labels.Add(label.Text);
            foreach (var child in node.GetChildren())
                Collect(child);
        }
        if (_combatRoot is not null)
            Collect(_combatRoot);

        var marked = Play?.Seat?.Current is { } fight
            ? fight.Hand.Count(c => c.Marks.Any(m => CardMarks.ContainsKey(m.value)))
            : 0;
        return labels.Count == 0 && marked == 0
            ? "none in hand"
            : $"{labels.Count} shown of {marked} marked — {string.Join(", ", labels.Distinct())}";
    }

    // How many of an enemy's coming actions are ON THE SCREEN, against how many the engine is willing to
    // project. The two numbers disagreeing is the whole failure: a sight the player was granted and the
    // screen never drew.
    private string ForecastOnScreen()
    {
        if (Play?.Seat?.Current is not { } fight)
            return "no fight";

        var enemy = fight.State.Combatants.FirstOrDefault(c => c.Id != fight.HeroId && c.IsAlive);
        if (enemy is null)
            return "no body";

        var projected = fight.UpcomingIntentsFor(enemy.Id);
        var labels = new List<string>();
        void Collect(Godot.Node node)
        {
            if (node is Label label && projected.Any(i => label.Text.EndsWith(i.Label, StringComparison.Ordinal)))
                labels.Add(label.Text.Replace("\n", " / "));
            foreach (var child in node.GetChildren())
                Collect(child);
        }
        if (_combatRoot is not null)
            Collect(_combatRoot);

        return $"{labels.Count} shown of {projected.Count} projected — {string.Join(" · ", labels)}";
    }

    // What the Divine Rule Area currently says, read out of the LIVE labels rather than out of the document,
    // so a panel that was never added to the tree reads as "none".
    private string? DivineRuleOnScreen()
    {
        var lines = new List<string>();
        void Collect(Godot.Node node)
        {
            if (node is Label label && !string.IsNullOrWhiteSpace(label.Text))
                lines.Add(label.Text);
            foreach (var child in node.GetChildren())
                Collect(child);
        }
        Collect(_combatRoot);

        var titles = GameHost.Instance.Blueprint.Presentation.Encounters.Values
            .Select(e => e.Extra.GetValueOrDefault("divineRuleTitle"))
            .Where(title => !string.IsNullOrEmpty(title))
            .ToHashSet();
        var at = lines.FindIndex(titles.Contains!);
        if (at < 0)
            return null;
        return at + 1 < lines.Count ? $"{lines[at]} — {lines[at + 1]}" : lines[at];
    }

    // `--smoke-boss 3` — the act to walk to, defaulting to the first.
    private static int BossActArgument()
    {
        var args = OS.GetCmdlineUserArgs();
        var at = Array.IndexOf(args, "--smoke-boss");
        return at >= 0 && at + 1 < args.Length && int.TryParse(args[at + 1], out var act) ? act : 1;
    }

    // WHICH boss, when the act has several. Act V is three of six gods in an order the seed picks, so
    // "--smoke-boss 5" always lands on whichever came first and the other two are unreachable — which is no
    // use to a probe that exists to look at ONE fight's screen. `--boss <fragment>` walks past the gods it
    // does not want (the probe is unkillable, so walking past means winning) until it is standing in front
    // of the one it does. Empty = the first boss of the act, as before.
    private static string BossNameArgument()
    {
        var args = OS.GetCmdlineUserArgs();
        var at = Array.IndexOf(args, "--boss");
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : "";
    }

    // HOW LONG TO STAND THERE before the screen is read. A boss's opening round shows none of what makes it a
    // boss: Inanna has claimed nothing yet, Nisaba's tablet is at its first counts, and a probe reporting
    // round 1 is reporting the least interesting screen the fight has. `--rounds N` passes N turns first.
    private static int BossRoundsArgument()
    {
        var args = OS.GetCmdlineUserArgs();
        var at = Array.IndexOf(args, "--rounds");
        return at >= 0 && at + 1 < args.Length && int.TryParse(args[at + 1], out var rounds) ? rounds : 0;
    }

    // WHICH SEED to walk, when the caller already knows where the fight is. Without it a named boss costs a
    // full game walk per seed until one holds them; with it, one walk.
    private static int? BossSeedArgument()
    {
        var args = OS.GetCmdlineUserArgs();
        var at = Array.IndexOf(args, "--seed");
        return at >= 0 && at + 1 < args.Length && int.TryParse(args[at + 1], out var seed) ? seed : null;
    }

    // HOW MANY CARDS TO PLAY on each of those rounds, default none. See the walk above: some fights only
    // put anything on the screen once the player has done something.
    private static int BossPlaysArgument()
    {
        var args = OS.GetCmdlineUserArgs();
        var at = Array.IndexOf(args, "--plays");
        return at >= 0 && at + 1 < args.Length && int.TryParse(args[at + 1], out var plays) ? plays : 0;
    }

    private bool AtABoss() =>
        Session?.Run.CurrentNodeId?.Value is { } id
        && Session.Run.Map.Nodes.FirstOrDefault(n => n.Id.Value == id) is { } node
        && node.HasTag(MapNodeTags.Boss);

    private IReadOnlyList<CombatantState> Enemies() =>
        Play?.Seat?.Current is { } fight
            ? [.. fight.State.Combatants.Where(c => c.Id != fight.HeroId && c.TeamId == StandardCombatIds.EnemyTeam)]
            : [];

    private string Facing() =>
        Play?.Seat?.Current is { } fight
            ? string.Join(", ", Enemies().Select(c => Name(c, fight)))
            : "-";

    // ── `--smoke-screens`: EVERY KIND OF SCREEN, BUILT ON PURPOSE, ACT BY ACT ────────────────────────────
    //
    // The systematic half of the frontend check. It does not walk a run for its CONTENT — what the fights do,
    // what the doors cost, whether the act is beatable; that is the balance runner's question and it is
    // answered without drawing anything since R2a. This walks a run for its SCREEN STATES: at every distinct
    // (state, act) it meets, it builds the screen and writes down whether it built.
    //
    // ⚠⚠ A STATE THE WALK NEVER REACHED IS REPORTED AS *unreached*, NEVER AS *ok*. That is the D7 lesson
    // turned into a probe: three screenshots that were all the same defeat screen reported success three
    // times, because nothing in the battery could tell "I looked and it was fine" from "I never looked". The
    // table below has three values and only one of them is good news.
    //
    // TWO WALKS, because one body cannot see everything. An immortal walk reaches all five acts, every kind
    // of fight and the victory screen, and can never see a defeat; a mortal one dies in Act I and is the only
    // road to the defeat screen. Both walk v0.0.1, both name their seed.
    //
    // The walk STEERS: at a fork it prefers a room whose screen this act has not shown yet. A fork answered
    // at random walks past the shop three acts running and then reports the shop as unreached — a finding
    // about the walker, dressed as a finding about the screen.
    // Who a probe that starts its own runs plays: `--character=<id>`, the roster's first otherwise.
    private static string? ProbedCharacter =>
        OS.GetCmdlineUserArgs().FirstOrDefault(a => a.StartsWith("--character=", StringComparison.Ordinal))?["--character=".Length..];

    private async System.Threading.Tasks.Task SmokeScreens()
    {
        var immortalSeed = SimArg("--seed", 7);
        var mortalSeed = SimArg("--mortal-seed", 101);

        GameHost.Instance.StartNewRun(immortalSeed, ProbedCharacter, health: ProbeBody, mapGenerator: WalkedGenerator());
        await WalkUntil(stop: () => false, prefer: ShowsSomethingNew, budget: 30000, observe: NoteScreen);
        NoteScreen();   // the run ENDED on the last answer; its final screen is a state like any other
        var immortalEnded = _walkEnded;

        // The defeat screen. On the game's own health the greedy walker dies in Act I, which is the whole
        // reason this second walk is short.
        GameHost.Instance.StartNewRun(mortalSeed, ProbedCharacter, health: 400, mapGenerator: WalkedGenerator());
        await WalkUntil(stop: () => false, prefer: ShowsSomethingNew, budget: 4000, observe: NoteScreen);
        NoteScreen();
        var mortalEnded = _walkEnded;

        GD.Print($"smoke-screens: immortal seed {immortalSeed} — {immortalEnded}");
        GD.Print($"               mortal   seed {mortalSeed} — {mortalEnded}");
        GD.Print("");
        GD.Print("  ok = built · FAILED = threw while building · unreached = the walk never got there, "
            + "so nothing is claimed");
        GD.Print("  no room = this act's map holds no such room · n/a = cannot happen in this act");
        GD.Print("");
        GD.Print($"  {"screen state",-22}{string.Concat(Enumerable.Range(1, LastAct).Select(a => $"act {a}".PadRight(11)))}");
        var built = 0;
        var failed = 0;
        var unreached = 0;
        var emptyRows = new List<string>();
        foreach (var state in ScreenStates)
        {
            var cells = new List<string>();
            var reachedAnywhere = false;
            for (var act = 1; act <= LastAct; act++)
            {
                if (!_screensSeen.TryGetValue((state, act), out var verdict))
                {
                    if (NotInThisAct(state, act) is { } why)
                    {
                        cells.Add(why);
                        continue;
                    }
                    cells.Add("unreached");
                    unreached++;
                    continue;
                }
                reachedAnywhere = true;
                if (verdict == "ok")
                    built++;
                else
                    failed++;
                cells.Add(verdict);
            }
            // A row of nothing but "no room" is not a hole — it is a row about something this game does not
            // have. Only a row that could have been walked and was not gets named below.
            if (!reachedAnywhere && cells.Any(c => c == "unreached"))
                emptyRows.Add(state);
            GD.Print($"  {state,-22}{string.Concat(cells.Select(c => c.PadRight(11)))}");
        }

        GD.Print("");
        foreach (var (key, note) in _screenNotes.OrderBy(kv => kv.Key.State).ThenBy(kv => kv.Key.Act))
            GD.Print($"  {key.State} (act {key.Act}): {note}");
        // A whole row of "unreached" is a hole in the WALK, and it is named out loud rather than left for
        // somebody to notice in a grid of fourteen rows. It is not a failure — the walk may simply have
        // gone another way — but it is the one thing about this table nobody should have to spot.
        foreach (var row in emptyRows)
            GD.Print($"  NOTE '{row}' was never reached in any act — this walk says nothing about it.");

        GD.Print("");
        GD.Print($"smoke-screens: {built} built, {failed} FAILED, {unreached} unreached, "
            + $"{ScreenStates.Length * LastAct - built - failed - unreached} not in that act "
            + $"(of {ScreenStates.Length * LastAct} state x act)");
        GetTree().Quit(failed == 0 ? 0 : 1);
    }

    // The five acts the table has a column for. (`LastAct` is the game's, not the probe's: an act added to
    // the game must widen this table by itself or the new act would be invisible here.)
    private static int LastAct => 5;

    // The rows of the table, in the order a run meets them. Every one of them is a different BRANCH of
    // RebuildScreen() or of the combat screen's bottom band — this list is that dispatch, read out loud.
    private static readonly string[] ScreenStates =
    [
        "node fork", "door", "shop", "rest", "reward pick", "entity pick", "interlude",
        "combat", "combat: ambush", "combat: elite", "combat: boss",
        "combat: card choice", "combat: option choice",
        "victory", "defeat",
    ];

    private readonly Dictionary<(string State, int Act), string> _screensSeen = [];
    private readonly Dictionary<(string State, int Act), string> _screenNotes = [];

    // WHICH ROOMS EACH WALKED ACT ACTUALLY HOLDS. Without this, Act V — a gauntlet of gods, with no shop, no
    // campfire, no door and no ordinary fight in it — reads as NINE holes in the table, and nine false holes
    // hide a true one as thoroughly as silence does. A cell for a room the act does not contain says so;
    // 'unreached' is then reserved for the thing it means: the walk could have gone there and did not.
    private readonly Dictionary<int, HashSet<string>> _rolesInAct = [];

    // Which generator a probe walks. The same contract Boot keeps for `--sim` and for the session probes:
    // the DESIGN's maps unless `--legacy` says otherwise. ⚠ It has to be said again here, because
    // StartNewRun's default falls through to `RunPreferences.MapGenerator` — a file on this machine — and a
    // probe that re-rolls a run without naming its generator silently changes the map it is reporting about.
    private static string WalkedGenerator() =>
        OS.GetCmdlineUserArgs().Contains("--legacy") ? MapGenerators.RuleBased : MapGenerators.Strategic;

    // What the screen is showing right now, in the names the table uses — or null where there is no screen
    // to speak of (an error, a state between two answers).
    private string? ScreenState()
    {
        var session = Session;
        var play = Play;
        if (session is null || play is null || play.Error is not null || session.Error is not null)
            return null;
        if (session.IsComplete)
            return session.Run.Result switch
            {
                RunResult.Victory => "victory",
                RunResult.Defeat => "defeat",
                _ => null,
            };
        if (play.Seat is { Current: not null } driver)
        {
            if (driver.PendingOptionChoice is not null)
                return "combat: option choice";
            if (driver.PendingCardChoice is not null)
                return "combat: card choice";
            return StateOfRole(HereRole()) ?? "combat";
        }
        if (session.IsAwaitingChoice && session.PendingSituation is not null)
            return HereRole() switch
            {
                MapNodeTags.Shop => "shop",
                MapNodeTags.Rest or MapNodeTags.Workbench => "rest",
                _ => "door",
            };
        if (session.IsAwaitingEntities && session.PendingEntities is { } entities)
            // A reward names itself ("reward", "reward-card", "reward-relic", "spoils"); everything else that
            // asks you to pick a THING — the campfire's deck, a card to recover — is the same renderer with a
            // different question, and the difference is worth a row of its own.
            return entities.Purpose.StartsWith("reward", StringComparison.Ordinal)
                || entities.Purpose == "spoils"
                ? "reward pick"
                : "entity pick";
        if (session.IsAwaitingNodeChoice)
            return "node fork";
        if (session.IsAwaitingInterlude)
            return "interlude";
        return null;
    }

    // The role of the room the run is standing in, in MapView's words.
    private string HereRole() =>
        Session?.Run.CurrentNodeId?.Value is { } id
        && Session.Run.Map.Nodes.FirstOrDefault(n => n.Id.Value == id) is { } node
            ? MapView.Role(node)
            : "—";

    // A room's role → the screen state standing in it is drawn as. Null where the role does not decide the
    // screen (a treasure is a reward pick only once its fight, if any, is over).
    private static string? StateOfRole(string role) => role switch
    {
        MapNodeTags.Boss => "combat: boss",
        MapNodeTags.Elite => "combat: elite",
        MapNodeTags.MultiCombat => "combat: ambush",
        MapNodeTags.Combat => "combat",
        MapNodeTags.Shop => "shop",
        MapNodeTags.Rest or MapNodeTags.Workbench => "rest",
        MapNodeTags.Event => "door",
        _ => null,
    };

    // Is this cell empty because the act HAS no such room? Answered from the map the walk actually walked,
    // never from a belief about the design — a row of rooms is a fact the run is carrying around with it.
    // Two of these are structural rather than cartographic: a run can only be WON in the last act, and there
    // is nothing to draw between rooms any more, so an act nobody walked has no interlude either.
    private string? NotInThisAct(string state, int act)
    {
        if (state == "victory")
            return act == LastAct ? null : "n/a";
        if (RolesOfState(state) is not { Length: > 0 } roles)
            return null;
        return _rolesInAct.TryGetValue(act, out var walked) && !roles.Any(walked.Contains)
            ? "no room"
            : null;
    }

    // The table's rows, back to the room roles they can stand in — the inverse of StateOfRole, for the rows
    // that have one. (A reward pick, a card choice, a defeat and a fork can stand anywhere.)
    private static string[]? RolesOfState(string state) => state switch
    {
        "combat: boss" => [MapNodeTags.Boss],
        "combat: elite" => [MapNodeTags.Elite],
        "combat: ambush" => [MapNodeTags.MultiCombat],
        "combat" => [MapNodeTags.Combat],
        "shop" => [MapNodeTags.Shop],
        "rest" => [MapNodeTags.Rest, MapNodeTags.Workbench],
        "door" => [MapNodeTags.Event],
        _ => null,
    };

    // At a fork: does this room show the act something it has not shown yet?
    private bool ShowsSomethingNew(RogueDeck.Run.Node node) =>
        StateOfRole(MapView.Role(node)) is { } state
        && !_screensSeen.ContainsKey((state, Session?.Run.ActNumber ?? 0));

    // Build the screen for whatever state is standing, once per (state, act), and write down what happened.
    //
    // The screen has already been drawn by the state change that got us here — every `--smoke*` probe draws.
    // Rebuilding it again costs one redraw and buys the one thing the automatic draw cannot give: certainty
    // about WHICH state the fault belongs to. `Rebuild()` counts its own throws (R2a), so the verdict is the
    // difference in that count and nothing has to be caught twice.
    private void NoteScreen()
    {
        if (ScreenState() is not { } state)
            return;
        var act = Session?.Run.ActNumber ?? 0;
        if (act < 1)
            return;
        if (!_rolesInAct.ContainsKey(act) && Session is { } census)
            _rolesInAct[act] = [.. census.Run.Map.Nodes.Select(MapView.Role)];
        if (_screensSeen.ContainsKey((state, act)))
            return;

        var faultsBefore = _screenFaults;
        Rebuild();
        _screensSeen[(state, act)] = _screenFaults > faultsBefore ? "FAILED" : "ok";
        if (state == "interlude")
            _screenNotes[(state, act)] =
                "there is no between-rooms screen any more — Rebuild walks it through (see its note); "
                + "'ok' here means it walked through without throwing, not that a screen was drawn";
        else if (Session is { } session)
            _screenNotes[(state, act)] = Where(session);
    }

    // ONE greedy walker for three probes now: `stop` is what this probe came to look at, `prefer` steers the
    // map at a fork, and `observe` is called once per step with the state as the player would find it.
    // Returns the widest fight it met on the way.
    //
    // Under the replay model every answer re-runs the whole run, so a walk is quadratic in its own length and
    // the budget is a real cost, not a formality. The three guards below are the marathon's, learned the hard
    // way: a play the engine REFUSED must not be retried, a play that moved nothing on the table must not be
    // repeated (a card may put a fresh copy of itself in your hand, and a greedy player will then play it for
    // ever), and a turn needs a ceiling.
    private string _walkEnded = "-";

    private async System.Threading.Tasks.Task<int> WalkUntil(
        Func<bool> stop, Func<RogueDeck.Run.Node, bool> prefer, int budget, Action? observe = null)
    {
        _walkEnded = "the budget ran out";
        var enteredRoomAt = 0;
        string? lastFight = null;
        var session = Session;
        var play = Play;
        var best = 0;
        var playsThisTurn = 0;
        var refused = new HashSet<CardInstanceId>();
        var barren = new HashSet<string>(StringComparer.Ordinal);
        var timesPlayed = new Dictionary<string, int>(StringComparer.Ordinal);
        string? lastPlayed = null;
        string? lastRoom = null;
        var tableBeforeThePlay = "";
        void NewTurn()
        {
            playsThisTurn = 0;
            lastPlayed = null;
            refused.Clear();
            barren.Clear();
            timesPlayed.Clear();
        }

        for (var step = 0; step < budget && session is not null && play is not null && !session.IsComplete; step++)
        {
            if (session.Error is not null || play.Error is not null)
                break;
            // Let the engine breathe. Every answer redraws this screen, and a redraw queues deferred layout
            // work; a walk that never yields fills Godot's message queue and takes the process down with
            // "Message queue out of memory" somewhere in the second act. One frame every twenty answers is
            // cheap and is the difference between a probe that reaches Act III and one that dies on the way.
            if (step % 20 == 19)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            best = Math.Max(best, Enemies().Count);
            // `observe` sees the state BEFORE it is answered — which is the only moment an in-fight card or
            // option prompt exists, since the branches below answer both in the same step they meet them.
            observe?.Invoke();
            // Who was on the table last. A run that ends names the fight it ended in — without this, a defeat
            // reports a room code and leaves the next reader to walk there again to find out who was standing
            // in it.
            if (play.Seat?.Current is not null && Facing() is { Length: > 0 } facing && facing != "-")
                lastFight = facing;
            if (session.Run.CurrentNodeId?.Value is { } here && here != lastRoom)
            {
                lastRoom = here;
                enteredRoomAt = step;
                var node = session.Run.Map.Nodes.FirstOrDefault(n => n.Id.Value == here);
                GD.Print($"  [{step,5}] act {session.Run.ActNumber} {here} "
                    + $"{(node is null ? "?" : MapView.Role(node))}");
            }

            // ⚠⚠ "THE BUDGET RAN OUT" IS NOT A DIAGNOSIS, IT IS A CLOCK. This probe answered twenty-two
            // thousand questions inside ONE room of Act IV and then reported the budget, which reads like a
            // walk that was merely too long and is in fact a walk that was going nowhere. A room that will
            // not end is a different animal from a map that is big, and the only way to tell them apart
            // afterwards is to name the state the answers were being poured into.
            if (step % 500 == 499)
                GD.Print($"  [{step,5}] heartbeat: act {session.Run.ActNumber} node {session.Run.CurrentNodeId?.Value ?? "-"} "
                    + $"(entered at {enteredRoomAt}, last {lastRoom ?? "-"}) awaiting {Awaiting(session, play)}");

            if (step - enteredRoomAt > StepsNoRoomTakes)
            {
                _walkEnded = $"stuck in {lastRoom} for {StepsNoRoomTakes} steps, awaiting {Awaiting(session, play)}";
                GD.Print($"  [{step,5}] STUCK — {_walkEnded}");
                break;
            }

            if (play.Seat is { Current: not null } driver)
            {
                // Stop only with the turn in the player's hands and nothing half-answered, or the screen the
                // probe captures is a screen no player ever sees.
                if (driver.PendingOptionChoice is null && driver.PendingCardChoice is null
                    && driver.Current!.IsHeroTurn && stop())
                {
                    _walkEnded = "it found what it came for";
                    break;
                }

                if (driver.PendingOptionChoice is { } options)
                    driver.SupplyOptionChoice(
                        [.. Enumerable.Range(0, Math.Min(driver.PendingOptionChoiceCount, options.Count))]);
                else if (driver.PendingCardChoice is { } cards)
                    driver.SupplyCardChoice([.. cards.Take(driver.PendingCardChoiceCount).Select(c => c.Id)]);
                else if (driver.Current!.IsHeroTurn)
                {
                    var combat = driver.Current;
                    if (lastPlayed is { } finished)
                    {
                        if (TableState(combat) == tableBeforeThePlay)
                            barren.Add(finished);
                        lastPlayed = null;
                    }

                    var hero = combat.State.GetCombatant(combat.HeroId);
                    // How much Energy this turn may still spend: everything, unless a measure is standing.
                    var measure = Measure(hero);
                    var room = measure > 0 ? measure - Spent(combat) : int.MaxValue;
                    if (measure > 0)
                        MeasureSeen(measure, Energy(hero) + Spent(combat));

                    // ⚠⚠ NOT OVERSHOOTING IS NOT THE SAME AS LANDING. "Spend exactly X" asks for a SUBSET of
                    // the hand that sums to X, and a walker that simply takes the first card still fitting
                    // stops at 2 of 3 whenever no 1-cost card comes after it — it missed by one, every time,
                    // and the act reads the distance. Measured before this line existed: 47 measures stood in
                    // front of it and it still died to the Reader. So the order of preference is: the card
                    // that FINISHES the measure exactly, then the cheapest (which leaves the most reachable
                    // remainder). Subset-sum, at the only scale this game ever asks for it.
                    var card = combat.Hand
                        .Where(c =>
                            !c.DefinitionId.value.Contains("red_tape")
                            && !c.DefinitionId.value.Contains("unsigned_form")
                            && !refused.Contains(c.Id) && !barren.Contains(c.DefinitionId.value)
                            && CanAfford(c)
                            && EffectiveCost(hero, c.DefinitionId.value) <= room)
                        .OrderBy(c => measure > 0 && EffectiveCost(hero, c.DefinitionId.value) == room ? 0 : 1)
                        .ThenBy(c => measure > 0 ? EffectiveCost(hero, c.DefinitionId.value) : 0)
                        .FirstOrDefault();
                    var target = combat.State.Combatants
                        .FirstOrDefault(c => c.Id != combat.HeroId && c.IsAlive
                            && c.TeamId == StandardCombatIds.EnemyTeam)?.Id;
                    if (card is not null)
                    {
                        var stepsBefore = combat.Steps.Count;
                        tableBeforeThePlay = TableState(combat);
                        lastPlayed = card.DefinitionId.value;
                        driver.PlayCard(card.Id, target);
                        if (Refused(driver.Current, stepsBefore))
                            refused.Add(card.Id);
                        // A fourth guard the marathon's three do not cover: Act III's Make Amends puts a fresh
                        // COPY of itself in your hand, so every play moves the table and none of them is
                        // barren — a greedy player plays it fifty times and the walk dies in the elite before
                        // the boss. Nobody plays one card six times in a turn.
                        timesPlayed[card.DefinitionId.value] = timesPlayed.GetValueOrDefault(card.DefinitionId.value) + 1;
                        if (timesPlayed[card.DefinitionId.value] >= 6)
                            barren.Add(card.DefinitionId.value);
                        // A turn that long is a greedy player, not a stuck one: by Act III a deck that makes
                        // its own cards really can play fifty times. The marathon STOPS there because a walk
                        // that never ends a turn is what it is looking for; this probe is trying to get
                        // somewhere, so it ends the turn and carries on. The budget is still the ceiling.
                        if (++playsThisTurn >= PlaysInATurnNobodyMakes)
                        {
                            driver.EndTurn();
                            NewTurn();
                        }
                    }
                    else
                    {
                        if (measure > 0)
                            MeasureTaken(measure, Spent(combat));
                        driver.EndTurn();
                        NewTurn();
                    }
                }
                else
                {
                    _walkEnded = "the fight parked on the enemy's turn";
                    break;   // nothing this probe can answer
                }
            }
            else if (session.IsAwaitingNodeChoice)
            {
                var wanted = session.PendingNodeChoices.FirstOrDefault(prefer)
                    ?? session.PendingNodeChoices[^1];
                session.PickNode(wanted.Id.Value);
                NewTurn();
            }
            else if (session.IsAwaitingEntities && session.PendingEntities is { } entities)
                session.PickEntities([.. Enumerable.Range(0, Math.Min(entities.Count, entities.Displays.Count))]);
            else if (session.IsAwaitingChoice)
                session.Pick(session.PendingChoices[^1].Id);   // the last option is the way OUT of a room
            else if (session.IsAwaitingInterlude)
                session.Continue();
            else
            {
                _walkEnded = "nothing was awaiting an answer";
                break;
            }
        }
        // ⚠⚠ A CLOCK IS NOT A DIAGNOSIS, AND THE LOOP HAS FOUR WAYS OUT. Three of them used to leave the
        // opening line in place — "the budget ran out" — which is why this probe spent four runs looking like
        // a walk that was merely too slow. A run that ENDED is the loudest of them and said nothing at all.
        if (session?.IsComplete == true)
            _walkEnded = $"the run ended: {session.Run.Result}"
                + $" (hero at {session.Run.Health.Current}/{session.Run.Health.Max}"
                + $", in {lastRoom ?? "-"} against {lastFight ?? "nobody"})";
        else if (session is null || play is null)
            _walkEnded = "the session went away under the walk";
        if (session?.Error is not null || play?.Error is not null)
            _walkEnded = "an error was raised";
        return best;
    }

    // No room in this game takes a thousand answers. A fight is bounded by the turn ceiling above it, and a
    // screen between rooms is answered in one.
    private const int StepsNoRoomTakes = 1000;

    // The name of whatever is holding the walk, in the same words the walk's own branches are written in —
    // so a stuck report says which branch was firing instead of leaving the next reader to re-derive it.
    private static string Awaiting(InteractiveRunSession session, RunPlayback play) =>
        play.Seat switch
        {
            { PendingOptionChoice: not null } => "an option choice in a fight",
            { PendingCardChoice: not null } => "a card choice in a fight",
            { Current: { IsHeroTurn: true } } => "the hero's turn in a fight",
            { Current: not null } => "the enemy's turn in a fight",
            _ => session.IsAwaitingNodeChoice ? "a node choice"
                : session.IsAwaitingEntities ? $"an entity pick ({session.PendingEntities?.Displays.Count} offered, "
                    + $"{session.PendingEntities?.Count} to take)"
                : session.IsAwaitingChoice ? $"a room choice ({session.PendingChoices.Count} options)"
                : session.IsAwaitingInterlude ? "an interlude"
                : "nothing at all",
        };

    // Walk toward the nearest room of one KIND and screenshot it as the player would meet it. The rooms that
    // are not fights — shop, campfire, a door — are the ones nothing else in the smoke suite ever looks at.
    //
    // `andThen` takes ONE more step once the room is reached: the branch whose words contain it. The campfire's
    // amendment is behind such a branch, and what is behind it is the DECK pick — a different kind of candidate
    // from a reward's (the cards you already own, upgrade levels and all), on the same screen. Nothing else in
    // the battery ever reaches it.
    private async System.Threading.Tasks.Task SmokeRoom(string role, string file, string? andThen = null)
    {
        var session = Session;
        var play = Play;
        for (var step = 0; step < 600 && session is not null && play is not null; step++)
        {
            var here = session.Run.CurrentNodeId is { } id
                ? session.Run.Map.Nodes.FirstOrDefault(n => n.Id.Value == id.Value)
                : null;
            // Parked at a room of the wanted kind, with something on screen to look at.
            if (here is not null && here.HasTag(role)
                && (session.IsAwaitingChoice || session.IsAwaitingEntities || play.Seat?.Current is not null))
                break;

            if (play.Seat is { Current: not null } driver)
            {
                // ⚠⚠ A CARD THAT ASKS A QUESTION PARKS THE WALK. The marathon and the simulator both answer
                // these two before anything else; this loop did not, so the first card that asked something
                // stopped the walker mid-resolution — with `IsHeroTurn` false — and it broke out and
                // photographed whatever room it was in. It was invisible for as long as the walker DIED
                // first: on the game's own health the run ended in act I, the screen said so, and the picture
                // was of a defeat rather than of a shop. Give it enough hitpoints to walk and the real block
                // steps forward. Answer the question, then play.
                if (driver.PendingOptionChoice is { } options)
                {
                    driver.SupplyOptionChoice(
                        [.. Enumerable.Range(0, Math.Min(driver.PendingOptionChoiceCount, options.Count))]);
                    continue;
                }
                if (driver.PendingCardChoice is { } cards)
                {
                    driver.SupplyCardChoice([.. cards.Take(driver.PendingCardChoiceCount).Select(c => c.Id)]);
                    continue;
                }
                var combat = driver.Current!;
                if (!combat.IsHeroTurn)
                    break;
                var hero = combat.State.GetCombatant(combat.HeroId);
                var card = combat.Hand.FirstOrDefault(c =>
                    !c.DefinitionId.value.Contains("red_tape") && CanAfford(c));
                var target = combat.State.Combatants
                    .FirstOrDefault(c => c.Id != combat.HeroId && c.IsAlive && c.TeamId == StandardCombatIds.EnemyTeam)?.Id;
                if (card is not null)
                    driver.PlayCard(card.Id, target);
                else
                    driver.EndTurn();
            }
            else if (session.IsAwaitingNodeChoice)
            {
                // ⚠⚠ STEERING ONE STEP AHEAD IS NOT STEERING. This used to take a room of the wanted kind
                // only when one happened to be the very next field, and otherwise `PendingNodeChoices[0]` —
                // so `--smoke-shop` walked past both of act I's shops to the BOSS and photographed that. A
                // map is a graph; ask it which way the room lies. Nearest first, and only when no branch
                // leads to one at all does the old tie-break stand.
                var wanted = session.PendingNodeChoices
                    .Select(n => (Node: n, Away: StepsToRole(session.Run.Map, n, role)))
                    .Where(x => x.Away is not null)
                    .OrderBy(x => x.Away!.Value)
                    .Select(x => x.Node)
                    .FirstOrDefault()
                    ?? session.PendingNodeChoices[0];
                session.PickNode(wanted.Id.Value);
            }
            else if (session.IsAwaitingInterlude)
                session.Continue();
            else if (session.IsAwaitingEntities)
                session.PickEntities([0]);
            else if (session.IsAwaitingChoice)
                session.Pick(session.PendingChoices[^1].Id);
            else
                break;
        }
        if (andThen is not null && session is { IsAwaitingChoice: true })
        {
            var branch = session.PendingChoices
                .FirstOrDefault(c => Say(c.TextKey ?? c.Id).Contains(andThen, StringComparison.OrdinalIgnoreCase));
            if (branch is not null)
            {
                session.Pick(branch.Id);
                // An improvement pick is photographed with a card chosen, so the before-and-after is in the
                // picture — the thing that screen is for.
                if (session is { IsAwaitingEntities: true, PendingEntities: { } pick } && IsImprovement(pick))
                {
                    _selectedEntities.Clear();
                    _selectedEntities.Add(0);
                    GD.Print($"smoke-room {role}: improvement pick \"{pick.Purpose}\" — card 0 chosen for the preview");
                }
            }
            else
                GD.Print($"smoke-room {role}: no branch named \"{andThen}\" — "
                    + string.Join(" | ", session.PendingChoices.Select(c => Say(c.TextKey ?? c.Id))));
        }

        Rebuild();
        // ⚠⚠ A SCREENSHOT PROBE MUST SAY WHICH ROOM IT PHOTOGRAPHED. This line used to report `choice` and
        // `entities` and an error — three things that are all perfectly true on the screen that says the run
        // is over. So when the greedy walker died on the way (which it did, on the game's own health, for
        // shop, event and elite alike), the probe took a picture of the DEFEAT SCREEN, printed a calm line,
        // exited 0, and three of the gate's screenshots were the same wrong picture. Measure the outcome, not
        // the intent: name the room reached, and fail when it is not the room asked for.
        var landed = session?.Run.CurrentNodeId is { } at
            ? session.Run.Map.Nodes.FirstOrDefault(n => n.Id.Value == at.Value)
            : null;
        var arrived = landed is not null && landed.HasTag(role) && session?.Run.Result == RunResult.Ongoing;
        GD.Print($"smoke-room {role}: {(arrived ? "STANDING IN IT" : "NEVER GOT THERE")}"
            + $" — room {landed?.Id.Value ?? "—"} [{string.Join(" ", landed?.Tags ?? [])}]"
            + $" run={session?.Run.Result} choice={session?.IsAwaitingChoice} entities={session?.IsAwaitingEntities} "
            + $"error={session?.Error ?? Play?.Error ?? "none"}");
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        // `--back`: call the improvement off — the campfire must ask again, with "amend" still on offer.
        if (OS.GetCmdlineUserArgs().Contains("--back") && session is { IsAwaitingEntities: true, PendingEntities: { } offered }
            && IsImprovement(offered))
        {
            session.PickEntities([]);
            var again = session.IsAwaitingChoice && session.PendingChoices.Any(c => c.Id == "amend");
            GD.Print($"smoke-back: called off ⇒ campfire asks again={again} "
                + $"[{string.Join(" | ", session.PendingChoices.Select(c => c.Id))}] {(again ? "PASS" : "FAIL")}");
            Rebuild();
        }
        // `--scroll`: scroll the page down, pick another card the way a click does (a redraw of the same screen),
        // and the page must still stand where it was read (playtest feedback 2, B3).
        if (OS.GetCmdlineUserArgs().Contains("--scroll") && session is { IsAwaitingEntities: true, PendingEntities: { } list })
        {
            for (var frame = 0; frame < 3; frame++)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            _mainScroll.ScrollVertical = 300;
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            var read = _mainScroll.ScrollVertical;
            _selectedEntities.Clear();
            _selectedEntities.Add(list.Displays.Count - 1);
            Rebuild();
            for (var frame = 0; frame < 3; frame++)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            GD.Print($"smoke-scroll: read at {read}, after the pick {_mainScroll.ScrollVertical} "
                + $"{(read > 0 && _mainScroll.ScrollVertical == read ? "PASS" : "FAIL")}");
            // …and a right-click flip of the last card on the page.
            if (_cardFlips.Keys.Where(c => IsInstanceValid(c) && _main.IsAncestorOf(c)).LastOrDefault() is { } face
                && face.GetParent() is { } parent)
            {
                var flipped = _cardFlips[face]();
                _cardFlips.Remove(face);
                parent.AddChild(flipped);
                parent.MoveChild(flipped, face.GetIndex());
                face.QueueFree();
                for (var frame = 0; frame < 3; frame++)
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                GD.Print($"smoke-scroll: after a flip {_mainScroll.ScrollVertical} "
                    + $"{(_mainScroll.ScrollVertical == read ? "PASS" : "FAIL")}");
            }
        }
        ReportPictures(role);
        ReportTooltips(role);
        // `--tip`: hold the pointer over the control with the LONGEST hover text on the screen — the case the
        // wrapped tooltip exists for — so the picture shows whether it stays readable and inside the window.
        if (OS.GetCmdlineUserArgs().Contains("--tip") && LongestTip(this) is { } tipped)
        {
            GD.Print($"smoke-tip: {tipped.TooltipText.Length} chars on a {tipped.GetClass()} ⟨{tipped.TooltipText.Replace("\n", " ⏎ ")[..Math.Min(90, tipped.TooltipText.Length)]}…⟩");
            await PointAt(tipped.GetGlobalRect().GetCenter());
        }
        await CaptureThenQuit(file, arrived ? 0 : 1);
    }

    private static Control? LongestTip(Godot.Node root)
    {
        Control? best = null;
        foreach (var child in root.GetChildren())
        {
            if (child is Control { Visible: true } control && control.IsVisibleInTree()
                && control.TooltipText.Length > (best?.TooltipText.Length ?? 0))
                best = control;
            if (LongestTip(child) is { } deeper && deeper.TooltipText.Length > (best?.TooltipText.Length ?? 0))
                best = deeper;
        }
        return best;
    }

    // How many rooms from `from` — itself included — until one tagged `role`, or null if this branch never
    // reaches one. A breadth-first walk of the act's own edges, which is the only thing that knows where a
    // shop is: the map is a DAG per act, so this terminates and the first hit is the nearest.
    private static int? StepsToRole(RunMap map, RogueDeck.Run.Node from, string role)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { from.Id.Value };
        var frontier = new List<RogueDeck.Run.Node> { from };
        for (var away = 0; frontier.Count > 0; away++)
        {
            if (frontier.Any(n => n.HasTag(role)))
                return away;
            frontier = [.. frontier
                .SelectMany(n => map.Edges.Where(e => e.From.Value == n.Id.Value))
                .Select(e => map.Nodes.FirstOrDefault(n => n.Id.Value == e.To.Value))
                .OfType<RogueDeck.Run.Node>()
                .Where(n => seen.Add(n.Id.Value))];
        }
        return null;
    }

    // WHAT A RUN ACTUALLY TEACHES THE ARCHIVE. The other half of `--smoke-archive`: that one asks the
    // document what there is to find and the disk whether a find survives being written down, and neither of
    // those touches the one thing between them — the recorder that sits in the run screen's redraw.
    //
    // ⚠ THE STOP CONDITION IS THE ARCHIVE'S OWN STATE, on purpose. A walk that ends because the archive has
    // met an enemy, an elite and a relic can only end if the recording happened DURING the walk; a walk that
    // ended on a step count and then counted the archive afterwards would pass just as well with the
    // recorder wired to the wrong event.
    private async System.Threading.Tasks.Task SmokeArchiveRun()
    {
        Archive.Build(GameHost.Instance.Blueprint);
        // A machine that has played before must not answer for this walk (and _Ready has already redrawn
        // once by the time this runs, so there is something to clear).
        Archive.StartClean();
        var before = Godot.FileAccess.FileExists("user://archive.json")
            ? Godot.FileAccess.GetFileAsString("user://archive.json")
            : null;

        await WalkUntil(
            stop: () => Archive.FoundIn(ArchiveKind.Enemies).Count > 0
                && Archive.FoundIn(ArchiveKind.Elites).Count > 0
                && Archive.FoundIn(ArchiveKind.Relics).Count > 0
                && Archive.FoundIn(ArchiveKind.Cards).Count > 0,
            prefer: node => MapView.Role(node) == MapNodeTags.Elite,
            budget: 900);
        GD.Print($"smoke-archive-run: the walk ended because {_walkEnded}");

        var total = 0;
        foreach (var kind in Archive.Kinds)
        {
            var found = Archive.FoundIn(kind);
            total += found.Count;
            GD.Print($"smoke-archive-run: {Archive.Title(kind),-8} {found.Count,3} met"
                + (found.Count == 0
                    ? ""
                    : $" · {string.Join(", ", found.Take(6).Select(e => e.Name))}"
                        + (found.Count > 6 ? $" … +{found.Count - 6}" : "")));
        }

        // AND THE CLAIM THE OTHER PROBES DEPEND ON: a robot does not fill the player's archive. Every probe
        // in this battery walks through the same recorder, and `tools/simulate.sh` runs a hundred of them —
        // if that wrote the file, a player would open the archive to find it already finished.
        var after = Godot.FileAccess.FileExists("user://archive.json")
            ? Godot.FileAccess.GetFileAsString("user://archive.json")
            : null;
        GD.Print("smoke-archive-run: the fund book on disk was "
            + (before == after ? "LEFT ALONE, as a probe's must be" : "WRITTEN TO — a probe must not"));

        // AND THEN THE WRITE ITSELF, on a file of its own — see Archive.ProveWrite for why this is here and
        // not left to the other probe.
        var (wrote, read) = Archive.ProveWrite("user://archive-probe.json");
        GD.Print($"smoke-archive-run: wrote the walk's {wrote} finds and read {read} back off the disk"
            + $" — {(wrote == read ? "what a run records is what a save holds" : "THE SAVE LOST SOME")}");

        var reachable = await ArchiveFromEscMenu();
        GetTree().Quit(total > 0 && before == after && wrote == read && reachable ? 0 : 1);
    }

    // ★ THE ROUTE IN FROM INSIDE A RUN, walked the way the player walks it: press Esc, find the button by its
    // WORDS, press that. Nothing here calls `OpenArchive` — a probe that opens a window itself has checked
    // that the window opens and not that anybody can get to it, which is the whole question about a menu item.
    //
    // It also checks the one thing that must NOT be on this screen in a run: "Reset progress". `RunPlayback`
    // rewrites the meta profile at the finish line from the copy it loaded at the start, so a reset here
    // would be undone at the end of the run and the player would have been told it happened.
    private async System.Threading.Tasks.Task<bool> ArchiveFromEscMenu()
    {
        try
        {
            return await PressEscThenArchive();
        }
        catch (System.Exception ex)
        {
            // ⚠ AN UNOBSERVED TASK DIES IN SILENCE. Godot discards the exception of a `_ = SomeAsync()` call,
            // and the first draft of this probe simply printed nothing at all — which reads exactly like a
            // probe that was never reached.
            GD.Print($"smoke-archive-run: the Esc route threw {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            return false;
        }
    }

    private async System.Threading.Tasks.Task<bool> PressEscThenArchive()
    {
        _UnhandledInput(new InputEventKey { Keycode = Key.Escape, Pressed = true });
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        if (GetNodeOrNull("SettingsOverlay") is not { } menu)
        {
            GD.Print("smoke-archive-run: Esc did not open the menu at all");
            return false;
        }
        // ⚠ THE BUTTON IS LOOKED FOR INSIDE THE MENU, not on the screen. Two reasons, and the second one
        // cost a run: it is the Esc MENU that is supposed to offer this, so finding a button of that name
        // anywhere else would answer the wrong question — and a walk over the whole screen touches the
        // fight's own nodes, which `Rebuild` has queued for deletion, and reading `.Text` off one of those
        // throws ObjectDisposedException. That is what this probe did on its first run.
        if (FindButton(menu, "Archive") is not { } item)
        {
            GD.Print("smoke-archive-run: the Esc menu opened with NO \"Archive\" BUTTON IN IT");
            return false;
        }
        // ⚠ THE LABEL IS READ BEFORE THE PRESS. Pressing it makes the settings window step aside, which frees
        // the button — and reading `.Text` off it afterwards throws ObjectDisposedException. The probe was
        // quoting a label its own click had destroyed.
        var label = item.Text;
        item.EmitSignal(BaseButton.SignalName.Pressed);
        for (var frame = 0; frame < 3; frame++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var overlay = GetNodeOrNull(ArchivePanel.OverlayName);
        var panel = overlay?.FindChild(nameof(ArchivePanel), recursive: true, owned: false) as ArchivePanel;
        var reset = FindButton(overlay, "Reset progress") is not null;
        GD.Print($"smoke-archive-run: Esc → \"{label}\" → "
            + $"{(panel is null ? "NOTHING OPENED" : $"the archive, showing {panel.Photographed}")}"
            + $" · settings stepped aside={GetNodeOrNull("SettingsOverlay") is null}"
            + $" · \"Reset progress\" offered={reset} (must be False in a run)");
        if (!DisplayServer.GetName().Contains("headless"))
        {
            GetViewport().GetTexture().GetImage().SavePng("user://smoke-archive-inrun.png");
            GD.Print("smoke-archive-run: screenshot user://smoke-archive-inrun.png");
        }
        return panel is not null && !reset;
    }

    // ★ THE CARD UNDER THE POINTER, MEASURED. The hand closes up as it grows and a card in a big hand shows
    // less than two thirds of itself; the cure is that pointing at one pulls it out square and half again as
    // large. Three numbers say whether that happened — the scale, the tilt, and whether it is in front — and
    // a picture says whether it reads.
    //
    // ⚠ IT HOVERS THROUGH THE REAL POINTER, not by calling the handler. What broke the first version of this
    // gesture was exactly the thing a direct call cannot see: the face's own `MouseEntered` never fires,
    // because the click overlay on top of the card is what the pointer actually lands on.
    private async System.Threading.Tasks.Task SmokeHover()
    {
        var fight = WalkToFirstFight();
        // ⚠ AND THEN LET THE SCREEN CATCH UP. `_handFaces` is filled by BuildHand, which runs on a REDRAW —
        // walking the session forward without yielding a frame leaves the list empty, which reads exactly
        // like a fight that was never reached. (It is how this probe first reported `faces=0`.)
        for (var frame = 0; frame < 4; frame++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        if (fight is null || _handFaces.Count == 0)
        {
            GD.Print($"smoke-hover: no hand reached (fight={fight is not null} faces={_handFaces.Count})");
            GetTree().Quit(1);
            return;
        }
        if (DisplayServer.GetName().Contains("headless"))
        {
            GD.Print($"smoke-hover: {_handFaces.Count} cards in hand; a pointer needs a window");
            GetTree().Quit();
            return;
        }

        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        // ⚠ THE MOST TILTED CARD, not the middle one. The fan only leans past five cards, and the middle card
        // is the one card that is never tilted at all — so measuring it would make "it straightened" pass on
        // a hand where nothing had to straighten. Whether the fan leaned AT ALL is reported below, so a
        // trivially-true pass cannot be mistaken for a measurement.
        var card = _handFaces.OrderByDescending(f => Math.Abs(f.RotationDegrees)).First();
        var resting = (Scale: card.Scale.X, Tilt: card.RotationDegrees, Z: card.ZIndex);

        await PointAt(card.GetGlobalRect().GetCenter());
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        var lifted = (Scale: card.Scale.X, Tilt: card.RotationDegrees, Z: card.ZIndex);
        GetViewport().GetTexture().GetImage().SavePng("user://smoke-hover.png");

        // …and off again, because a lift that does not put the card back is a hand that slowly falls apart.
        await PointAt(new Vector2(20, 20));
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        var back = (Scale: card.Scale.X, Tilt: card.RotationDegrees, Z: card.ZIndex);

        GD.Print($"smoke-hover: {_handFaces.Count} cards · resting scale={resting.Scale:0.00}"
            + $" tilt={resting.Tilt:0.0} z={resting.Z}"
            + $" → hovered scale={lifted.Scale:0.00} tilt={lifted.Tilt:0.0} z={lifted.Z}"
            + $" → released scale={back.Scale:0.00} tilt={back.Tilt:0.0} z={back.Z}");
        GD.Print("smoke-hover: screenshot user://smoke-hover.png");

        var grew = lifted.Scale > resting.Scale + 0.2f;
        var leaned = Math.Abs(resting.Tilt) > 0.01f;
        var straightened = Math.Abs(lifted.Tilt) < 0.01f;
        var inFront = lifted.Z > resting.Z;
        var restored = Math.Abs(back.Scale - resting.Scale) < 0.01f
            && Math.Abs(back.Tilt - resting.Tilt) < 0.01f && back.Z == resting.Z;
        GD.Print($"smoke-hover: grew={grew} inFront={inFront} restored={restored}"
            + $" · straightened={straightened}"
            + (leaned
                ? " (from a real lean)"
                : $" — ⚠ NOT EXERCISED: the fan is flat at {_handFaces.Count} cards, it leans past five"));
        GetTree().Quit(grew && straightened && inFront && restored ? 0 : 1);
    }

    // M IN THE MIDDLE OF A FIGHT: walk into the first fight, press M the way a player does, photograph it.
    private async System.Threading.Tasks.Task MapKeyShot()
    {
        var session = Session;
        var play = Play;
        for (var step = 0; step < 60 && session is not null && play is not null; step++)
        {
            if (play.Seat?.Current is not null) break;
            if (session.IsAwaitingNodeChoice) session.PickNode(session.PendingNodeChoices[0].Id.Value);
            else if (session.IsAwaitingInterlude) session.Continue();
            else if (session.IsAwaitingEntities) session.PickEntities([0]);
            else if (session.IsAwaitingChoice) session.Pick(session.PendingChoices[0].Id);
            else break;
        }
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        // Through _Input, where the shortcuts are read, and on whatever key the map is bound to.
        _Input(new InputEventKey { Keycode = Controls.KeyOf(Controls.Map), Pressed = true });
        GD.Print($"smoke-mapkey: overlay open={GetNodeOrNull(MapOverlayName) is not null}"
            + $" · in a fight={play?.Seat?.Current is not null}");
        await CaptureThenQuit("smoke-mapkey.png");
    }

    private async System.Threading.Tasks.Task MapShot()
    {
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        ReportTooltips("map");
        await HoverRoom("ends the act", "boss", "user://smoke-map-boss.png");
        // ★ AND THE ELITE. The one room on an ordinary path worth planning around, and until now the only
        // named fight on the map that would not say its name.
        await HoverRoom("A hard fight", "elite", "user://smoke-map-elite.png");
        await CaptureThenQuit("smoke-map.png");
    }

    // THE SAME GAME AT THREE WINDOW SIZES. The whole point of a design canvas is that nothing in the frontend
    // knows how big the window is: the regions, the cards and the pile are laid out in canvas units and the
    // engine scales the page. This resizes the real window under a real fight and reports the pane in CANVAS
    // units — at 16:9 every number must be identical whatever the window is, and at another aspect the pane
    // may only get WIDER (that is what `expand` buys). A frontend that measured pixels would drift here.
    private async System.Threading.Tasks.Task SmokeWindow()
    {
        var session = Session;
        var play = Play;
        for (var step = 0; step < 60 && session is not null && play is not null; step++)
        {
            if (play.Seat?.Current is not null) break;
            if (session.IsAwaitingNodeChoice) session.PickNode(session.PendingNodeChoices[0].Id.Value);
            else if (session.IsAwaitingInterlude) session.Continue();
            else if (session.IsAwaitingEntities) session.PickEntities([0]);
            else if (session.IsAwaitingChoice) session.Pick(session.PendingChoices[^1].Id);
            else break;
        }
        if (Play?.Seat?.Current is null || DisplayServer.GetName().Contains("headless"))
        {
            GD.Print("smoke-window: needs a window and a fight");
            GetTree().Quit();
            return;
        }

        foreach (var (w, h) in new[] { (1280, 720), (1920, 1080), (1600, 1000) })
        {
            DisplayServer.WindowSetSize(new Vector2I(w, h));
            for (var i = 0; i < 4; i++)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            Rebuild();
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            var canvas = GetViewportRect().Size;
            var arena = _regionArena?.GetGlobalRect() ?? new Rect2();
            var hand = _regionHand?.GetGlobalRect() ?? new Rect2();
            var deck = _deckHolder?.GetGlobalRect() ?? new Rect2();
            // The CARDS against the pile, not the band against the pile: the band is the whole width of the
            // pane and is meant to lie over the corner; what may not touch the pile is the leftmost card.
            var first = _handFaces.Count > 0 ? _handFaces[0].GetGlobalRect() : new Rect2();
            var overlap = _handFaces.Count > 0 && deck.Intersects(first) ? "OVERLAP" : "clear";
            GD.Print($"smoke-window: window={w}x{h} canvas={canvas.X:0}x{canvas.Y:0} "
                + $"arena={arena.Size.X:0}x{arena.Size.Y:0}@{arena.Position.Y:0} "
                + $"hand={hand.Size.X:0}x{hand.Size.Y:0} cards@{first.Position.X:0} deck→{deck.End.X:0} {overlap}");
            GetViewport().GetTexture().GetImage().SavePng($"user://smoke-window-{w}x{h}.png");
        }
        DisplayServer.WindowSetSize(new Vector2I(1280, 720));
        GetTree().Quit();
    }

    // Put the pointer somewhere the way the window manager would: a real motion event through the GUI, not a
    // warp. ⚠ `Input.WarpMouse` moves the cursor but delivers no motion to an unfocused window, so a probe
    // that warps and then asks who is hovered always hears "nobody" — which says nothing about the control.
    private async System.Threading.Tasks.Task PointAt(Vector2 at)
    {
        Input.WarpMouse(at);
        Input.ParseInputEvent(new InputEventMouseMotion { Position = at, GlobalPosition = at });
        await ToSignal(GetTree().CreateTimer(1.2), SceneTreeTimer.SignalName.Timeout);
    }

    // Park the pointer on the boss room and hold it there long enough for the tooltip to open, then say what
    // it says. ⚠ THE BOSS ROOM IS A DISABLED BUTTON — it is not on the fork, so it cannot be clicked, and
    // "the tooltip text was set" is not the same claim as "a player hovering it reads the name". So
    // `smoke-map-boss.png` is taken with the pointer still on the room: the popup is IN the picture or it is
    // not, and the line printed below says which control the GUI thinks is under the mouse.
    // WHO STANDS IN A ROOM, MEASURED FROM WHERE THE PLAYER STANDS. `marker` is a phrase out of the room's own
    // kind-tooltip, so the probe finds the room the same way the map labels it; what is being read is the part
    // the CONTENT put in front of it — the name. Two rooms are asked, because two rooms carry a name: the boss
    // has since the map rework, and the elite since the player asked for it.
    private async System.Threading.Tasks.Task HoverRoom(string marker, string what, string file)
    {
        if (DisplayServer.GetName().Contains("headless"))
            return;
        Button? boss = null;
        void Walk(Godot.Node n)
        {
            if (n is Button b && b.TooltipText.Contains(marker, StringComparison.Ordinal))
                boss ??= b;
            foreach (var c in n.GetChildren()) Walk(c);
        }
        Walk(this);
        if (boss is null)
        {
            GD.Print($"smoke-map: no {what} room on this map");
            return;
        }
        // The room may be at the FOOT of an act that is taller than the window, so it has to be scrolled to
        // before a pointer can be put on it.
        _mainScroll.ScrollVertical = Math.Max(0, (int)(boss.GlobalPosition.Y - _mainScroll.GlobalPosition.Y
            + _mainScroll.ScrollVertical - _mainScroll.Size.Y / 2));
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await PointAt(boss.GetGlobalRect().GetCenter());
        var onBoss = GetViewport().GuiGetHoveredControl() == boss;
        GetViewport().GetTexture().GetImage().SavePng(file);

        // The control test: an ENABLED room, hovered the same way. If this one registers and the boss does
        // not, the pointer is fine and being disabled is what costs the room its tooltip.
        Button? open = null;
        void Reachable(Godot.Node n)
        {
            if (n is Button b && !b.Disabled && b.TooltipText.Length > 0) open ??= b;
            foreach (var c in n.GetChildren()) Reachable(c);
        }
        Reachable(this);
        var onOpen = false;
        if (open is not null)
        {
            _mainScroll.ScrollVertical = 0;
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await PointAt(open.GetGlobalRect().GetCenter());
            onOpen = GetViewport().GuiGetHoveredControl() == open;
        }
        GD.Print($"smoke-map: {what} hover = \"{boss.TooltipText}\" disabled={boss.Disabled} "
            + $"hovered={(onBoss ? "yes" : "no")} · control(enabled room) hovered={(onOpen ? "yes" : "no")}");
    }

    // Auto-play greedily until the first reward/entity pick, then screenshot it (verifies reward
    // readability). Windowed only.
    private async System.Threading.Tasks.Task SmokeReward()
    {
        var session = Session;
        var play = Play;
        // Advance to a MEANINGFUL entity pick — one with real ability descriptions (the card reward),
        // auto-taking the bundled 1-option "spoils" pick along the way.
        bool AtCardPick() => session!.IsAwaitingEntities
            && session.PendingEntities!.Descriptions.Any(d => !string.IsNullOrWhiteSpace(d));
        for (var step = 0; step < 300 && session is not null && play is not null && !AtCardPick(); step++)
        {
            if (session.IsAwaitingEntities)
            {
                session.PickEntities([0]); // the bundled spoils (no descriptions) — take it and move on
                continue;
            }
            if (play.Seat?.Current is { } combat)
            {
                if (combat.IsHeroTurn)
                {
                    var hero = combat.State.GetCombatant(combat.HeroId);
                    var card = combat.Hand.FirstOrDefault(c =>
                        !c.DefinitionId.value.Contains("red_tape") && CanAfford(c));
                    var target = combat.State.Combatants
                        .FirstOrDefault(c => c.Id != combat.HeroId && c.IsAlive && c.TeamId == StandardCombatIds.EnemyTeam)?.Id;
                    if (card is not null)
                        play.Seat.PlayCard(card.Id, target);
                    else
                        play.Seat.EndTurn();
                }
                else
                    break;
            }
            else if (session.IsAwaitingNodeChoice)
                session.PickNode(session.PendingNodeChoices[0].Id.Value);
            else if (session.IsAwaitingInterlude)
                session.Continue();
            else if (session.IsAwaitingChoice)
                session.Pick(session.PendingChoices[^1].Id);
            else
                break;
        }
        Rebuild();
        GD.Print($"smoke-reward: awaiting={session?.IsAwaitingEntities} "
            + $"displays={(session?.PendingEntities is { } e ? string.Join(" | ", e.Displays) : "-")}");
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        ReportPictures("reward");
        ReportTooltips("reward");
        // `--flip`: right-click the first card the way a player does, and say what it turned into.
        if (OS.GetCmdlineUserArgs().Contains("--flip") && _cardFlips.Keys.FirstOrDefault(IsInstanceValid) is { } flipCard)
        {
            await PointAt(flipCard.GetGlobalRect().GetCenter());
            Input.ParseInputEvent(new InputEventMouseButton
            {
                ButtonIndex = MouseButton.Right, Pressed = true, Position = flipCard.GetGlobalRect().GetCenter(),
            });
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            GD.Print($"smoke-flip: the right-clicked card was {(IsInstanceValid(flipCard) && !flipCard.IsQueuedForDeletion() ? "NOT replaced" : "replaced by its improved face")}");
        }
        await CaptureThenQuit(OS.GetCmdlineUserArgs().Contains("--flip") ? "smoke-flip.png" : "smoke-reward.png");
    }

    // Measure per-action latency (a card play under the replay model re-executes the whole run — is that
    // fast enough for a human clicking cards?). Reach the first fight, then time 2 actions — the number
    // is the FLOOR, because the replay grows with the run and this is the shortest run there is.
    private void SmokeTiming()
    {
        var session = Session;
        var play = Play;
        var reachWatch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 8 && play?.Seat?.Current is null && session is not null; i++)
        {
            if (session.IsAwaitingNodeChoice)
                session.PickNode(session.PendingNodeChoices[0].Id.Value);
            else if (session.IsAwaitingInterlude)
                session.Continue();
            else
                break;
        }
        var combat = play?.Seat?.Current;
        if (combat is null || play is null)
        {
            GD.Print("smoke-timing: no fight reached");
            GetTree().Quit();
            return;
        }
        GD.Print($"smoke-timing: reached fight in {reachWatch.ElapsedMilliseconds} ms");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var actions = 0;
        for (; actions < 2 && play.Seat!.Current is { } live && !live.IsOver; actions++)
        {
            var before = watch.ElapsedMilliseconds;
            var hero = live.State.GetCombatant(live.HeroId);
            var card = live.Hand.FirstOrDefault(c =>
                !c.DefinitionId.value.Contains("red_tape") && CanAfford(c));
            if (card is not null && live.IsHeroTurn)
            {
                var target = live.State.Combatants
                    .FirstOrDefault(c => c.Id != live.HeroId && c.IsAlive && c.TeamId == StandardCombatIds.EnemyTeam)?.Id;
                play.Seat.PlayCard(card.Id, target);
            }
            else
            {
                play.Seat.EndTurn();
            }
            GD.Print($"smoke-timing: action {actions} took {watch.ElapsedMilliseconds - before} ms");
        }
        GD.Print($"smoke-timing: {actions} actions in {watch.ElapsedMilliseconds} ms "
            + $"({(actions > 0 ? watch.ElapsedMilliseconds / actions : 0)} ms/action avg)");
        GetTree().Quit();
    }

    // Auto-play the FIRST FEW nodes through the same input methods the UI calls — proves the multi-node
    // loop holds up (combat → interlude → fork → event/shop → next fight) without the full-act cost (the
    // replay model re-executes the whole run per input, so a whole act is far too slow headless; the
    // fast full-act check is bnb-content's direct-driver C3 test). Greedy in combat, forward-biased at
    // choices; stops after NodeBudget rooms.
    private const int NodeBudget = 2;

    private void SmokeFull()
    {
        var session = Session;
        var play = Play;
        var fights = 0;
        for (var step = 0; step < 4000 && session is not null && play is not null && !session.IsComplete; step++)
        {
            if (session.Error is not null || play.Error is not null)
                break;
            if (session.Run.VisitedNodes.Count >= NodeBudget && play.Seat?.Current is null
                && !session.IsAwaitingChoice && !session.IsAwaitingEntities)
                break; // budget reached at a clean boundary

            if (play.Seat?.Current is { } combat)
            {
                if (play.Seat.PendingOptionChoice is { } options)
                {
                    play.Seat.SupplyOptionChoice(
                        Enumerable.Range(0, Math.Min(play.Seat.PendingOptionChoiceCount, options.Count)).ToList());
                }
                else if (play.Seat.PendingCardChoice is { } candidates)
                {
                    play.Seat.SupplyCardChoice(
                        candidates.Take(play.Seat.PendingCardChoiceCount).Select(c => c.Id).ToList());
                }
                else if (combat.IsHeroTurn)
                {
                    var hero = combat.State.GetCombatant(combat.HeroId);
                    var playable = combat.Hand.FirstOrDefault(c =>
                        !c.DefinitionId.value.Contains("red_tape") && !c.DefinitionId.value.Contains("unsigned_form")
                        && CanAfford(c));
                    if (playable is not null)
                    {
                        var target = combat.State.Combatants
                            .FirstOrDefault(c => c.Id != combat.HeroId && c.IsAlive && c.TeamId == StandardCombatIds.EnemyTeam)?.Id;
                        play.Seat.PlayCard(playable.Id, target);
                    }
                    else
                    {
                        fights++;
                        play.Seat.EndTurn();
                    }
                }
                else
                {
                    break; // enemy turn resolves synchronously under replay — never parks here
                }
            }
            else if (session.IsAwaitingChoice)
            {
                // Forward-biased: prefer a leave/continue/decline choice so shops and events terminate.
                var choices = session.PendingChoices;
                var choice = choices.FirstOrDefault(c =>
                    c.Id is "leave" or "continue" or "skip" or "decline") ?? choices[^1];
                session.Pick(choice.Id);
            }
            else if (session.IsAwaitingEntities && session.PendingEntities is { } entities)
            {
                session.PickEntities(Enumerable.Range(0, entities.Count).ToList());
            }
            else if (session.IsAwaitingNodeChoice)
            {
                session.PickNode(session.PendingNodeChoices[0].Id.Value);
            }
            else if (session.IsAwaitingInterlude)
            {
                session.Continue();
            }
            else
            {
                break;
            }
        }

        GD.Print("smoke-full: "
            + $"result={session?.Run.Result} "
            + $"visited={session?.Run.VisitedNodes.Count}/{session?.Run.Map.Nodes.Count} "
            + $"hp={session?.Run.Health.Current}/{session?.Run.Health.Max} "
            + $"gold={session?.Run.GetResource(StandardRunIds.Gold)} "
            + $"deck={session?.Run.Deck.Count} relics={session?.Run.Relics.Count} "
            + $"turns={fights} error={session?.Error ?? play?.Error ?? "none"}");
        GetTree().Quit();
    }

    // Headless proof that carried state READS: every status the game defines must show the name it was
    // authored with, not the id it is filed under. Walks into the first fight (which supplies a live
    // definition registry), then renders a sample of statuses from across the game — the plain ones, the
    // Act-II boss state that whole fights are built on — exactly as a chip in the fight would.
    private void SmokeStatuses()
    {
        var combat = WalkToFirstFight();
        if (combat is null)
        {
            GD.Print("smoke-statuses: no fight reached");
            GetTree().Quit();
            return;
        }

        var registry = combat.State.DefinitionRegistry;
        if (registry is null)
        {
            GD.Print("smoke-statuses: FAIL the fight carries no definition registry");
            GetTree().Quit();
            return;
        }

        // Let the fight put something ON the table first: two turns of the Notary's wax is Paperwork stacking
        // on the hero, which is what a chip with a magnitude has to look like.
        for (var turn = 0; turn < 2 && Play?.Seat?.Current is not null; turn++)
            Play.Seat.EndTurn();
        combat = Play?.Seat?.Current ?? combat;

        // Statuses the Act-II bosses put on the table, plus two ordinary ones for contrast.
        string[] sample =
        [
            "paperwork", "strength",
            "scheduled_the_collapse", "final_entry", "catalogue_authority",
            "warden_custody", "supporting_documentation", "office_hours",
        ];

        var unnamed = 0;
        var lines = new List<string>();
        foreach (var id in sample)
        {
            if (!registry.TryGetStatus(new StatusDefinitionId(id), out var definition) || definition is null)
                continue;
            var named = !string.IsNullOrWhiteSpace(definition.DisplayNameKey)
                && !string.Equals(definition.DisplayNameKey, id, StringComparison.Ordinal);
            if (!named)
                unnamed++;
            lines.Add($"{id} -> \"{definition.DisplayNameKey}\""
                + (string.IsNullOrWhiteSpace(definition.DescriptionKey) ? " (no rules text)" : ""));
        }

        GD.Print($"smoke-statuses: resolved={lines.Count}/{sample.Length} unnamed={unnamed}");
        foreach (var line in lines)
            GD.Print($"  {line}");
        // …and what the fight itself is currently carrying, rendered as the chips render it.
        foreach (var combatant in combat.State.Combatants)
            GD.Print($"  [{Name(combatant, combat)}] {StatusLine(combat, combatant)}");

        // Windowed: the chips are a layout as well as a lookup — capture the fight so they can be eyeballed.
        if (!DisplayServer.GetName().Contains("headless"))
            _ = CaptureThenQuit("smoke-statuses.png");
        else
            GetTree().Quit();
    }

    // The first fight of a fresh run, reached through the same session calls the buttons make.
    private ICombatView? WalkToFirstFight()
    {
        var session = Session;
        for (var guard = 0; guard < 20 && session is not null && Play?.Seat?.Current is null; guard++)
        {
            if (session.IsAwaitingNodeChoice)
            {
                var combatNode = session.PendingNodeChoices
                    .FirstOrDefault(n => n.Type == StandardRunIds.CombatNode) ?? session.PendingNodeChoices[0];
                session.PickNode(combatNode.Id.Value);
            }
            else if (session.IsAwaitingChoice)
                session.Pick(session.PendingSituation!.Choices[0].Id);
            else if (session.IsAwaitingEntities)
                session.PickEntities([0]);
            else if (session.IsAwaitingInterlude)
                session.Continue();
            else
                break;
        }
        return Play?.Seat?.Current;
    }

    // Headless proof of the whole Godot-side loop: walk to the first fight THROUGH the same methods the
    // buttons call, play one affordable card at the default target, and report the resulting state.
    private void SmokeRun()
    {
        var session = Session;
        if (session is null)
        {
            GD.Print("smoke-run: NO SESSION");
            GetTree().Quit();
            return;
        }

        for (var guard = 0; guard < 10 && Play?.Seat?.Current is null; guard++)
        {
            if (session.IsAwaitingNodeChoice)
                session.PickNode(session.PendingNodeChoices[0].Id.Value);
            else if (session.IsAwaitingInterlude)
                session.Continue();
            else
                break;
        }

        var combat = Play?.Seat?.Current;
        if (combat is null)
        {
            GD.Print($"smoke-run: no fight reached (error={session.Error ?? Play?.Error ?? "none"})");
            GetTree().Quit();
            return;
        }

        var hero = combat.State.GetCombatant(combat.HeroId);
        var enemy = combat.State.Combatants.First(c => c.Id != combat.HeroId);
        var hpBefore = enemy.Health.Current;
        _armedCard = combat.Hand.FirstOrDefault(c => CanAfford(c))?.Id;
        if (_armedCard is not null)
            PlayArmedCardAt(null);

        var after = Play?.Seat?.Current;
        var enemyAfter = after?.State.Combatants.First(c => c.Id != after.HeroId);
        GD.Print("smoke-run: "
            + $"fight={combat.State.Combatants.Count(c => c.Id != combat.HeroId)}v1 "
            + $"hand={combat.Hand.Count}→{after?.Hand.Count ?? -1} "
            + $"enemyHp={hpBefore}→{enemyAfter?.Health.Current ?? -1} "
            + $"intent={combat.UpcomingIntentFor(enemy.Id)?.Label ?? "-"} "
            + $"error={session.Error ?? Play?.Error ?? "none"}");

        // Windowed run only: let the freshly-built UI render a few frames, capture the combat screen so
        // the look can be eyeballed, then quit. Headless has no framebuffer to read, so just quit.
        if (DisplayServer.GetName().Contains("headless"))
        {
            GetTree().Quit();
            return;
        }
        _ = CaptureThenQuit("smoke-combat.png");
    }

    private async System.Threading.Tasks.Task CaptureThenQuit(string file, int code = 0)
    {
        if (DisplayServer.GetName().Contains("headless"))
        {
            GetTree().Quit(code);
            return;
        }
        // Let animations (the draw fly-in) settle before the still capture.
        await ToSignal(GetTree().CreateTimer(1.6), SceneTreeTimer.SignalName.Timeout);
        var image = GetViewport().GetTexture().GetImage();
        image.SavePng($"user://{file}");
        GD.Print($"smoke: screenshot user://{file} ({image.GetWidth()}x{image.GetHeight()})");
        // ⚠ THE PICTURE IS STILL TAKEN when the probe did not arrive — it is the evidence of where it ended
        // up instead, and a batch that deletes that picture is a batch that cannot be read afterwards. What
        // carries the verdict is the EXIT CODE, which is the one thing a runner cannot mistake for a room.
        GetTree().Quit(code);
    }

    public override void _ExitTree()
    {
        GameHost.Instance.StateChanged -= Rebuild;
        NetSession.Instance.LobbyChanged -= Rebuild;
    }

    // ── the dispatcher ───────────────────────────────────────────────────────────

    // Esc opens the settings, anywhere in a run — the window is most often found wanting during a fight, not
    // on a menu. The overlay is a child of the SCREEN, not of anything Rebuild() clears, so a state change
    // underneath it (an enemy acting while it is open) redraws the game behind the dialog and leaves it alone.
    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event is null || !@event.IsActionPressed("ui_cancel"))
            return;
        // Esc closes the topmost thing first. The report window is opened FROM the settings window, so it is
        // the one on top; without this, Esc out of a half-typed report would reopen the settings behind it.
        if (CloseEndTurnAsk())
        {
        }
        else if (CardViewerOpen is { } viewer)
        {
            viewer.QueueFree();
        }
        else if (GetNodeOrNull(MapOverlayName) is { } looking)
        {
            looking.QueueFree();
        }
        else if (GetNodeOrNull(BugReportPanel.OverlayName) is { } reporting)
        {
            reporting.QueueFree();
        }
        else if (GetNodeOrNull(ArchivePanel.OverlayName) is { } archive)
        {
            archive.QueueFree();
        }
        else if (GetNodeOrNull(CompendiumPanel.OverlayName) is { } compendium)
        {
            compendium.QueueFree();
        }
        else if (GetNodeOrNull("SettingsOverlay") is { } open)
        {
            open.QueueFree();
            Rebuild(); // a Gameplay switch changed underneath shows at once, not after the next card
        }
        else if (_armedCard is not null)
        {
            // A picked card is put back before anything opens: Esc is the first key a player reaches for when
            // they picked the wrong card, and a menu in answer to that is a second mistake on top of the first.
            PutArmedCardBack();
        }
        else
        {
            // ⚠ THE SCREEN IS CAPTURED HERE, one line before the veil exists. A player presses Esc because
            // something on screen is wrong; one step later that something is behind a dimmed sheet and a
            // dialog, and a screenshot taken then is a picture of the menu. See BugReport.Remember.
            BugReport.Remember(GetViewport());
            var overlay = SettingsPanel.Overlay(
                () =>
                {
                    GetNodeOrNull("SettingsOverlay")?.QueueFree();
                    Rebuild();
                },
                OpenBugReport,
                SaveAndQuitToTitle,
                () => OpenArchive(),
                () =>
                {
                    GetNodeOrNull("SettingsOverlay")?.QueueFree();
                    CompendiumPanel.Open(this);
                },
                Session?.Run.RandomSeed);
            overlay.Name = "SettingsOverlay";
            AddChild(overlay);
        }
        GetViewport().SetInputAsHandled();
    }

    // M SHOWS THE MAP, from anywhere in a run — in a fight, in a shop, in front of an event — so a player can
    // look at where the act is going without having to reach a fork first. Only to look at: the rooms are not
    // buttons (MapView without an onPick). It is not offered on top of a menu (settings, report, archive):
    // those are the "menus" a player is in, and a map over a half-typed bug report is a key press lost. Like
    // the settings overlay it hangs off the SCREEN, so the enemy acting underneath redraws the game and leaves
    // the map standing.
    private const string MapOverlayName = "MapOverlay";

    private void ToggleMapOverlay()
    {
        if (GetNodeOrNull(MapOverlayName) is { } open)
        {
            open.QueueFree();
            GetViewport().SetInputAsHandled();
            return;
        }
        if (Session is not { Run.Map.Nodes.Count: > 0 } session
            || GetNodeOrNull("SettingsOverlay") is not null
            || GetNodeOrNull(BugReportPanel.OverlayName) is not null
            || GetNodeOrNull(ArchivePanel.OverlayName) is not null
            || GetNodeOrNull(CompendiumPanel.OverlayName) is not null)
            return;

        GetNodeOrNull(PileOverlayName)?.QueueFree();
        CloseInventory();
        // Its own canvas layer, above everything the fight draws — part of the table sits on layers of its own,
        // and a map drawn beneath them had the fight showing through it.
        var layer = new CanvasLayer { Name = MapOverlayName, Layer = 50 };
        // A canvas layer breaks the theme's inheritance, so the veil is handed the screen's own.
        var veil = new Control { MouseFilter = MouseFilterEnum.Stop, Theme = Theme };
        veil.SetAnchorsPreset(LayoutPreset.FullRect);
        layer.AddChild(veil);
        // Opaque: the map is what is being looked at, and a fight showing through it is two pictures.
        var dim = new ColorRect { Color = MoonvineTheme.Bg };
        dim.SetAnchorsPreset(LayoutPreset.FullRect);
        veil.AddChild(dim);

        var column = new VBoxContainer();
        column.SetAnchorsPreset(LayoutPreset.FullRect);
        column.OffsetLeft = column.OffsetRight = 0;
        column.AddThemeConstantOverride("separation", 8);
        veil.AddChild(column);

        var head = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ShrinkCenter };
        head.AddThemeConstantOverride("separation", 16);
        var title = new Label { Text = $"Act {session.Run.ActNumber} — the map" };
        title.AddThemeFontSizeOverride("font_size", 20);
        head.AddChild(title);
        var close = new Button { Text = "Close (M)" };
        close.Pressed += () => GetNodeOrNull(MapOverlayName)?.QueueFree();
        head.AddChild(close);
        column.AddChild(head);

        var scroll = new ScrollContainer
        {
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Auto,
        };
        var map = new MapView(session.Run.Map, session.Run) { SizeFlagsHorizontal = SizeFlags.ShrinkCenter };
        // no surround, as on the map screen: the drawn plan has an edge of its own
        var centre = new CenterContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        centre.AddChild(map);
        scroll.AddChild(centre);
        column.AddChild(scroll);
        column.AddChild(MapLegend());

        AddChild(layer);
        CallDeferred(nameof(ScrollOverlayToCurrentRoom), scroll, map);
        GetViewport().SetInputAsHandled();
    }

    private void ScrollOverlayToCurrentRoom(ScrollContainer scroll, MapView map)
    {
        if (!IsInstanceValid(map) || !IsInstanceValid(scroll) || map.CurrentRoomPosition == Vector2.Zero)
            return;
        var target = (int)(map.GlobalPosition.Y - scroll.GlobalPosition.Y + map.CurrentRoomPosition.Y
            - scroll.Size.Y / 2);
        scroll.ScrollVertical = Math.Max(0, target);
    }

    // LEAVING A RUN, ON PURPOSE. The game already autosaves at every point the player has settled something,
    // so this is rarely the save that matters — but "rarely" is not what somebody wants to be told about the
    // hour they just played, so the run is written here and now, and the title screen is only reached if that
    // worked. A failed save keeps the player exactly where they are and says why: walking away from a run
    // because a dialog said nothing is how an evening gets lost.
    private void SaveAndQuitToTitle()
    {
        if (GameHost.Instance.SaveRun() is { } problem)
        {
            // The overlay goes first: a toast hangs off the bottom of the SCREEN, and behind a dimmed sheet it
            // is a message the player is told and cannot read.
            GetNodeOrNull("SettingsOverlay")?.QueueFree();
            Toast($"Not saved, so not leaving: {problem}");
            return;
        }
        // A table's run is not this machine's to save: leaving it is getting up from the table. The host keeps
        // the seat, and the player can join again and take it back.
        if (AtTable)
        {
            NetSession.Instance.Leave();
            GameHost.Instance.AbandonRunInMemory();
        }
        GetTree().ChangeSceneToFile("res://scenes/Boot.tscn");
    }

    // The settings window steps aside for the report window — two stacked dialogs over a fight is one too many,
    // and Esc is ambiguous with both open.
    private void OpenBugReport()
    {
        GetNodeOrNull("SettingsOverlay")?.QueueFree();
        BugReportPanel.Open(this);
    }

    // …and for the archive, for the same reason. ⚠ The overlay is a child of the SCREEN, not of anything
    // Rebuild() clears, so the enemy taking its turn behind the archive redraws the game and leaves the
    // window standing — the same arrangement the settings window relies on.
    private ArchivePanel? OpenArchive()
    {
        GetNodeOrNull("SettingsOverlay")?.QueueFree();
        return ArchivePanel.Open(this);
    }

    // THE BACKDROP OF A ROOM: a picture and the veil over it, built as ONE THING because they are one
    // thing. `--smoke-materials` builds this same pair away from a run, so the question "is a background
    // ever shown bare" is answered by the code that shows it and not by a copy of it.
    //
    // ⚠⚠ THE SCRIM LIVES IN THE SLOT, NOT IN THE PICTURE. The card face, the telegraph plate and the chips
    // are legible because they are light objects on a near-black ground, and D6 spent a whole pass getting
    // a god's telegraph above the fold. A picture therefore never reaches the screen bare: it is always
    // under this veil, at a fixed strength nothing downstream may soften. That is what makes it safe to
    // drop a background in months from now without looking at what it does to a fight — the worst a loud
    // picture can do is look loud UNDER a veil.
    //
    // ⚠ ORDER IS THE WHOLE POINT. The picture is added first and the veil second: in Godot a later sibling
    // draws on top, so the two AddChild calls below are the sentence "never bare", and swapping them would
    // hang the veil behind the picture while every visibility check still passed.
    internal const float ActScrimAlpha = 0.60f;

    internal static (TextureRect Picture, ColorRect Scrim) BuildActBackdrop(Control holder)
    {
        var picture = new TextureRect
        {
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
            TextureFilter = CanvasItem.TextureFilterEnum.LinearWithMipmaps,
            // A picture does not decide how big it is drawn — the fifth doorway into D1's container lesson,
            // and this one would have handed a 1280-wide minimum to a pane that has to work far narrower.
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            MouseFilter = MouseFilterEnum.Ignore,
            Visible = false,
        };
        picture.SetAnchorsPreset(LayoutPreset.FullRect);
        holder.AddChild(picture);

        var scrim = new ColorRect
        {
            Color = new Color(MoonvineTheme.Bg, ActScrimAlpha),
            MouseFilter = MouseFilterEnum.Ignore,
            Visible = false,
        };
        scrim.SetAnchorsPreset(LayoutPreset.FullRect);
        holder.AddChild(scrim);

        return (picture, scrim);
    }

    // The room a fight happens in. Only in a FIGHT: between rooms the player is reading lists and a map, and a
    // picture behind those is decoration competing with the one thing the screen is for. Nothing is loaded
    // twice — a rebuild happens on every single answer, and this runs on every rebuild.
    private void ShowActPicture(InteractiveRunSession? session, bool inCombat)
    {
        if (_actPicture is null || _actScrim is null)
            return;

        var wanted = inCombat && session is not null ? PictureForRoom(session) : null;
        if (wanted != _pictureShown)
        {
            _pictureShown = wanted;
            _actPicture.Texture = wanted is null ? null
                : ResourceLoader.Exists($"res://assets/art/{wanted}")
                    ? GD.Load<Texture2D>($"res://assets/art/{wanted}")
                    : null;
        }
        _actPicture.Visible = _actScrim.Visible = _actPicture.Texture is not null;
    }

    // What THIS room declares it is a picture of. Per encounter, because that is what the contract carries —
    // the converter happens to fill it per act today, and the day one boss gets a room of its own this reads
    // it without changing.
    private static string? PictureForRoom(InteractiveRunSession session)
    {
        // A trial walks a fixed line of rooms and stands on no map node: there the room is the walk's position.
        var nodes = session.Run.Map.Nodes;
        var here = session.Run.CurrentNodeId?.Value;
        var node = here is not null ? nodes.FirstOrDefault(n => n.Id.Value == here)
            : session.Run.Position >= 0 && session.Run.Position < nodes.Count ? nodes[session.Run.Position]
            : null;
        return node?.Payload is EncounterRef fight
            ? GameHost.Instance.Blueprint.Presentation.Encounters.GetValueOrDefault(fight.Id.Value)?.Art
            : null;
    }

    // ⚠⚠ A SCREEN THAT THROWS MUST NOT BE SILENT. Rebuild() is reached from GameHost.StateChanged, which
    // Godot raises through a DEFERRED call: an exception thrown in here lands on stderr and nowhere else.
    // Measured (runner plan §1.1b): a Rebuild() made to throw on every one of 378 redraws in a whole run
    // still printed `problems=0 error=none` and exited 0 — the ÷3.3 the runner paid for drawing bought no
    // detection at all. So every redraw is wrapped: the fault is counted, named with the state it happened
    // in, and folded into the run's `problems`, which is what makes the run exit non-zero.
    //
    // Catching is right here for a HUMAN too: a half-drawn screen with a toast beats the game vanishing,
    // and the next state change draws it again from scratch.
    private string _screenKey = "";
    private string _scrollRoom = "";
    private readonly Dictionary<string, int> _scrollByScreen = new(StringComparer.Ordinal);

    // Which page of the room this is, by what it asks — not by how many things it offers, which a purchase changes.
    private static string ScreenKind(InteractiveRunSession session) =>
        session.IsAwaitingEntities ? $"pick:{session.PendingEntities?.Purpose}"
        : session.PendingShopShelf is not null ? "shop"
        : session.IsAwaitingChoice ? "choice"
        : session.IsAwaitingNodeChoice ? "map"
        : "";

    private static readonly bool RebuildClock = System.Environment.GetEnvironmentVariable("BNB_REBUILD_MS") is { Length: > 0 };

    private static int CountNodes(Godot.Node node)
    {
        var count = 1;
        foreach (var child in node.GetChildren())
            count += CountNodes(child);
        return count;
    }

    private void Rebuild()
    {
        if (!_drawing || HoldForDeathBeat())
            return;
        // THE PAGE STAYS WHERE IT WAS READ (playtest feedback 2, B3). Every click on a screen that is not a fight
        // redraws the page — and a screen left for a moment (the shop's card strike, a card looked at, an upgrade
        // considered) came back at its top. Each screen of the room keeps its own offset and gets it back when it
        // is drawn again; a new room starts every page at its own beginning.
        var room = Session?.Run.CurrentNodeId?.Value ?? "";
        if (room != _scrollRoom)
        {
            _scrollRoom = room;
            _scrollByScreen.Clear();
        }
        if (_mainScroll.Visible && _screenKey.Length > 0)
            _scrollByScreen[_screenKey] = _mainScroll.ScrollVertical;
        var key = Session is { } s ? ScreenKind(s) : "";
        int? keep = _scrollByScreen.TryGetValue(key, out var kept) ? kept : null;
        _screenKey = key;
        // AT A TABLE THE SCREEN IS DRAWN AS THIS MACHINE'S MEMBER: the run's single-hero accessors — health, gold,
        // deck, relics, consumables — answer for that member while the page is built, so the HUD, the inventory and
        // the relics over the hero are this player's own and not the first seat's. Only reading happens here; the
        // run every answer replays is a fresh one, untouched by the scope.
        var scope = MyMemberScope(Session);
        try
        {
            // The act's map picture is baked while the player is anywhere in the act, not when the map opens.
            if (Session is { } walking)
                MapView.Prewarm(walking.Run.Map, walking.Run, this);
            // dev: BNB_REBUILD_MS=1 prints how long every redraw of the screen takes to build (not to draw).
            var clock = RebuildClock ? System.Diagnostics.Stopwatch.StartNew() : null;
            RebuildScreen();
            if (clock is not null)
                GD.Print($"rebuild {key}: {clock.Elapsed.TotalMilliseconds:0.0} ms, {CountNodes(this)} nodes");
            if (keep is { } offset && offset > 0)
            {
                Callable.From(() => _mainScroll.ScrollVertical = offset).CallDeferred();
                GetTree().ProcessFrame += RestoreOnce;
                void RestoreOnce()
                {
                    GetTree().ProcessFrame -= RestoreOnce;
                    if (IsInstanceValid(_mainScroll))
                        _mainScroll.ScrollVertical = offset;
                }
            }
        }
        catch (Exception ex)
        {
            _screenFaults++;
            var where = Session is null ? "\u2014" : Where(Session);
            GD.Print($"    !! PROBLEM screen at {where}: {ex.GetType().Name}: {ex.Message}");
            GD.PushError($"screen at {where}: {ex}");
            if (!IsSimulating)
                Toast($"The screen could not be drawn: {ex.Message}");
        }
        finally
        {
            scope?.Dispose();
        }
    }

    private void RebuildScreen()
    {
        var session = Session;
        // Combat gets the graphical scene (_combatRoot); everything else the ordinary list (_mainScroll).
        var inCombat = session is not null && Play?.Error is null && session.Error is null
            && !session.IsAwaitingChoice && !session.IsAwaitingEntities && !session.IsAwaitingNodeChoice
            && !session.IsAwaitingInterlude && Play?.Seat?.Current is not null;

        ShowActPicture(session, inCombat);

        foreach (var child in _main.GetChildren())
            child.QueueFree();
        // The faces just freed were drawn in the page; the pile overlay's are not, and stay flippable.
        foreach (var gone in _cardFlips.Keys.Where(c => !IsInstanceValid(c) || _main.IsAncestorOf(c)).ToList())
            _cardFlips.Remove(gone);
        foreach (var child in _combatRoot.GetChildren())
        {
            // The piles are built ONCE per fight and updated in place; they are freed when the fight is. (They
            // had to be while the deck's back was a video, which restarted at 0.00 whenever it was rebuilt; a
            // still back does not care, but a pile that is not rebuilt on every click is still the cheaper one.)
            if (inCombat && (child == _deckHolder || child == _discardHolder || child == _exhaustHolder))
                continue;
            child.QueueFree();
        }
        foreach (var child in _hud.GetChildren())
            child.QueueFree();

        if (!inCombat && _deckHolder is { } stale)
        {
            stale.QueueFree();
            _deckHolder = null;
            _deckStills.Clear();
            _deckCount = null;
        }
        if (!inCombat)
            ForgetRightPiles();
        _combatRoot.Visible = inCombat;
        _mainScroll.Visible = !inCombat;
        if (!inCombat)
            _deckTopNode = null;
        _enemyRow = null;
        _healthBars.Clear();
        _bodies.Clear();
        _regionArena = null;
        _regionHand = null;
        if (!inCombat)
        {
            _shownHandIds.Clear(); // a fresh fight re-deals; its opening hand animates in
            _chipsSeen.Clear();    // …and its statuses are all new, none of them has acted yet
            _chipsSeenAny = false;
            _relicFired.Clear();
        }

        if (Play is null || session is null)
        {
            Title("No run active.");
            return;
        }

        FaceMySeat(session);
        Draws++;
        if (Play.Error is { } hostError)
            Title($"Error: {hostError}", MoonvineTheme.Harm);
        else if (session.Error is { } runError)
            Title($"Run error: {runError}", MoonvineTheme.Harm);
        else if (session.IsAwaitingChoice && session.PendingSituation is { } situation)
            RenderChoices(session, situation);
        else if (session.IsAwaitingEntities && session.PendingEntities is { } entities)
            RenderEntityPick(session, entities);
        else if (session.IsWaitingOnOthers)
            RenderWaitingOnOthers(session);
        else if (session.IsAwaitingNodeChoice)
            RenderNodeFork(session);
        else if (session.IsAwaitingInterlude)
        {
            // NO BETWEEN-ROOMS SCREEN ANY MORE. It existed to give the run a moment it could be saved at, and
            // the run now saves itself; all it did besides was make the player press Continue to be allowed to
            // look at the map. So it is walked straight through, and what it offered — consumables, and the
            // map itself — is on the room-choice screen the player lands on instead.
            AnswerContinue(session);
            GameHost.Instance.AutoSave();
            if (!AtTable)
                return;
            Title("Waiting for the party …");
        }
        else if (Play.Seat?.Current is { } combat)
        {
            if (combat is PartyCombatSeatView)
                PartyFightsDrawn++;
            RenderCombatGraphical(session, combat);
            ShowCombatChanges(session, combat);
            // What the chips said this time is what the next drawing compares against.
            (_chipsSeen, _chipsNow) = (_chipsNow, _chipsSeen);
            _chipsNow.Clear();
            _chipsSeenAny = true;
        }
        else if (session.IsComplete)
            RenderComplete(session);
        else
            Title("…");

        RenderHud(session);
        _log.Text = LogText(session);
        AnnounceAct(session);
        SetMusic(session);
        // WHAT THIS RUN HAS SHOWN THE PLAYER, written down where it outlives the run. Asked on every redraw
        // for the same reason the music is: a transition is a thing somebody has to remember to report and a
        // redraw is not — every fight, every shelf, every reward passes through here, including the ones
        // added next year. It walks a deck and a shelf and adds to a set; the FILE is only touched when the
        // set actually grew (Archive.Observe), which over a whole run is a few dozen times.
        Archive.Observe(session, Play);
        // …and the Recipe Book: a Hidden Recipe brewed for the first time is news (RecipeBook.Observe).
        if (RecipeBook.Observe(Play, GameHost.Instance.Blueprint) is { } recipe)
            Toast($"NEW RECIPE DISCOVERED — {recipe}");
        AnnounceAspect(session);
        CoachAfterDraw(session);
    }

    // Wê's Aspects arrive as relics his Reclaimed Blood grants after a fight, with no reward screen to show them: a new
    // one is news. The first look at a session only learns what is already there (a resumed run announces nothing).
    private InteractiveRunSession? _aspectSession;
    private readonly HashSet<string> _aspectsSeen = [];

    private void AnnounceAspect(InteractiveRunSession session)
    {
        var aspects = session.Run.Relics.Where(r => r.Id.Value.StartsWith("we_aspect_", StringComparison.Ordinal)).ToList();
        var fresh = !ReferenceEquals(_aspectSession, session);
        if (fresh)
        {
            _aspectSession = session;
            _aspectsSeen.Clear();
        }
        foreach (var aspect in aspects)
            if (_aspectsSeen.Add(aspect.Id.Value) && !fresh)
                Toast($"NEW ASPECT — {aspect.Definition.DisplayName}. "
                    + Glossary.Explain(GameHost.Instance.Blueprint.Presentation.Relics.GetValueOrDefault(aspect.Id.Value)?.FlavorText));
    }

    // WHERE THE PLAYER IS, told to the music. Asked on every redraw and not on transitions, because a
    // transition is a thing somebody has to remember to report and a redraw is not: every route into a shop,
    // a campfire, a fight or the next act passes through here, including the ones added next year.
    // MusicDirector.Want is idempotent, so the hundreds of redraws a fight causes cost one comparison each.
    private void SetMusic(InteractiveRunSession session)
    {
        // ⚠ NO PROBE GUARD HERE. Working out what should be playing is a dictionary lookup and a few tag
        // tests, and a whole-game probe is the ONLY thing that ever asks the policy every question in the
        // order a player would. The expensive half — starting and crossfading streams — is what the probe
        // skips, and the director skips it itself (MusicDirector.Silent), so this path is walked in full.
        var node = session.Run.CurrentNodeId?.Value is { } id
            ? session.Run.Map.Nodes.FirstOrDefault(n => n.Id.Value == id)
            : null;
        // ⚠ A BOSS ROOM IS NOT A BOSS FIGHT. The player stands on the boss node before the fight starts and
        // again after it is won, collecting the reward — and the document asks for the act's theme at both,
        // with the boss theme only for the fight itself. So the tags say WHICH battle music, and the combat
        // driver says WHETHER there is a battle.
        var inCombat = Play?.Seat?.Current is not null;
        MusicDirector.Instance?.Want(MusicDirector.Cue(
            actNumber: session.Run.ActNumber,
            inCombat: inCombat,
            boss: node?.HasTag(MapNodeTags.Boss) ?? false,
            elite: node?.HasTag(MapNodeTags.Elite) ?? false,
            shop: node?.HasTag(MapNodeTags.Shop) ?? false,
            rest: node?.HasTag(MapNodeTags.Rest) ?? false));
    }

    // Crossing into the next act is the biggest thing that happens outside a fight, and the engine does it by
    // itself: the map simply becomes a different map. Say it out loud, once, the first time the run renders
    // inside an act it was not in before.
    private void AnnounceAct(InteractiveRunSession session)
    {
        var act = session.Run.ActNumber;
        if (act == _announcedAct)
            return;
        _announcedAct = act;
        if (act <= 1)
            return; // the first act needs no announcement — the run just started in it

        var acts = GameHost.Instance.Blueprint.Acts;
        var name = acts is not null && session.Run.ActIndex < acts.Count
            ? acts[session.Run.ActIndex].NameKey ?? acts[session.Run.ActIndex].Id
            : $"Act {act}";
        // A GAUNTLET SAYS WHO IS COMING, and the title card is where "from the beginning of the act" actually
        // is: Act V draws three gods of six, and the design requires the three and their order to be visible
        // before the first of them is fought, not after.
        Banner(act, name, RollCall(session.Run) is { Count: > 1 } gods ? string.Join("  ▸  ", gods) : null);
    }

    // A title card that fades away by itself: the whole screen dimmed, the act's name across it, and under it
    // — QUIETER — whoever the act is bringing. They used to be one label at one size, so the roll call shouted
    // as loudly as the act's own name and the card had no first thing to read. A subtitle is a subtitle.
    private void Banner(int act, string text, string? under = null)
    {
        if (!IsInsideTree())
            return; // a headless probe can redraw on its way out of the tree; there is nobody to show it to

        // ⚠ NOT OVER A PROBE. Every boss screenshot in the battery is taken in the first seconds of an act, so
        // the card was standing over the one screen the shot was for — six reviews of a dimmed veil. A title
        // card is for a human watching the game start; a probe is not watching.
        if (_fastForward)
            return;

        var veil = new ColorRect { Color = new Color(MoonvineTheme.Bg, 0.82f), MouseFilter = MouseFilterEnum.Ignore };
        veil.SetAnchorsPreset(LayoutPreset.FullRect);

        var column = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        column.AddThemeConstantOverride("separation", 14);
        column.SetAnchorsPreset(LayoutPreset.FullRect);
        column.Alignment = BoxContainer.AlignmentMode.Center;

        // ★ THE CARD IS A DOORWAY NOW. Crossing into an act is walking through one, and the object that says
        // so is the same one the way-screen carries at the top of every room — one lintel, two sizes, so the
        // place a player has just entered is named in the same voice from the card to the map to the room.
        var doorway = Lintel.Make(act, text, under, grand: true);
        doorway.SizeFlagsHorizontal = SizeFlags.ShrinkCenter;
        doorway.CustomMinimumSize = new Vector2(620, 0);
        if (under is not null)
            // A title card can name a rule — Act V's gods are called after the things they do — and the
            // seconds it is up are seconds a player may reach for one of those names.
            doorway.TooltipText = Glossary.Explain(null, under);
        column.AddChild(doorway);

        veil.AddChild(column);
        AddChild(veil);

        var fade = CreateTween();
        fade.TweenInterval(2.2);
        fade.TweenProperty(veil, "modulate:a", 0.0f, 0.8);
        fade.TweenCallback(Callable.From(veil.QueueFree));
    }

    // ── run-level states ─────────────────────────────────────────────────────────

    private void RenderChoices(InteractiveRunSession session, EventSituation situation)
    {
        // A shop is an event situation like any other, but its choices are only the AFFORDABLE ones — so a
        // player with no gold saw an empty room. It gets its own screen, drawn off the live shelf.
        if (session.PendingShopShelf is { } shelf)
        {
            RenderShop(session, shelf);
            return;
        }

        var prose = Say(situation.TextKey ?? situation.Id);
        // A TREASURE ROOM IS NOT AN EVENT. It is built as one (a chest with an Open and a Leave), and it looked like
        // one: the player read "events often just give a relic, with no risk" (playtest 3, E2). It says what it is.
        // The prose's terms are tinted and explained under the pointer (Keywords) — no longer listed beneath it.
        if (InTreasureRoom(session))
        {
            Title("Treasure", MoonvineTheme.Signal);
            _main.AddChild(Keywords.Text(prose, 16, MoonvineTheme.TextMuted));
        }
        else
            _main.AddChild(Keywords.Text(prose, 22, MoonvineTheme.Text));

        // AN EVENT THAT HANDS SOMETHING OVER SHOWS IT. A door that offers a card or a relic was asking the
        // player to take a sentence on trust — and an event's choices are authored with their effects right
        // there, so what a branch GIVES is knowable without the engine being asked anything new. The branch is
        // still a button (its words are the offer, and most branches give nothing a picture can hold); the
        // thing it gives stands under it.
        var offeredIds = session.PendingChoices.Select(c => c.Id).ToHashSet();
        foreach (var choice in situation.Choices)
        {
            // A choice the resolver did not offer is normally not drawn at all. One that carries a reason is: it
            // stands where it always stands, greyed, and pressing it says why ("There's nothing to improve.")
            // instead of the door silently not being there.
            if (!offeredIds.Contains(choice.Id))
            {
                if (choice.ShownDisabledReason(session.Run) is { } reason)
                {
                    var shut = new Button { Text = Say(choice.TextKey ?? choice.Id), TooltipText = reason };
                    shut.Modulate = new Color(1, 1, 1, 0.45f);
                    shut.Pressed += () => Toast(reason);
                    _main.AddChild(shut);
                }
                continue;
            }
            var id = choice.Id;
            var text = Say(choice.TextKey ?? id);
            var offer = RunEntityLabeler.ArtForGrant(choice.Effects);

            // ⚠ THE OFFER MUST BELONG TO ITS BRANCH. Three buttons and one picture loose beneath them is a
            // picture that belongs to whichever door the eye happens to be nearest — so the branch and what it
            // hands over are ONE block, tight, and the next branch starts a new one.
            // …AND SAYS WHAT IT DOES. The button keeps the game's voice; under it, in plain words, what taking it
            // changes — read off the branch's own effects (EffectSummary), so it cannot drift from what happens.
            var plain = EffectSummary.Of(choice, Play, EffectSummary.EventAt(session.Run), situation);
            var block = offer is null && plain.Length == 0 ? null : new VBoxContainer();
            block?.AddThemeConstantOverride("separation", 2);

            var button = new Button { Text = text, TooltipText = Glossary.Explain(null, text) };
            button.Pressed += () => { AnswerChoice(session, id); GameHost.Instance.AutoSave(); };
            (block ?? (Container)_main).AddChild(button);
            if (block is null)
                continue;
            if (plain.Length > 0)
            {
                block.AddChild(Keywords.Text(plain, 13, MoonvineTheme.AccentLight, center: true));
            }
            if (offer is null)
            {
                _main.AddChild(block);
                continue;
            }

            switch (offer)
            {
                // Not clickable: the BUTTON is the choice. A card drawn here is being shown, not offered —
                // two ways to take the same branch is two chances to take it by accident.
                case EntityArt { Kind: EntityArt.Card } card:
                    var faces = Gallery();
                    faces.AddChild(CardPick(card.Id, card.UpgradeLevel, selected: false, caption: null, onClick: null));
                    block.AddChild(faces);
                    break;
                case EntityArt { Kind: EntityArt.Relic } relic:
                    var offered = Shelf();
                    offered.AddChild(RelicIcon(relic.Id));
                    block.AddChild(offered);
                    break;
            }
            _main.AddChild(block);
        }
    }

    // The shop, as a shopkeeper would lay it out: everything standing on the shelf with its price, whether or
    // not the purse can reach it. What is affordable is a button; what is not is greyed and still readable —
    // knowing what you cannot yet buy is most of what a shop is for.
    private void RenderShop(InteractiveRunSession session, ShopShelf shelf)
    {
        var run = session.Run;
        var gold = run.GetResource(StandardRunIds.Gold);
        var affordable = session.PendingChoices.ToDictionary(c => c.Id, c => c, StringComparer.Ordinal);

        Title("The shop");
        Muted($"Gold: {gold}");

        // TWO COLUMNS, NO SCROLL (playtest 2026-09-26: "viele probleme mit der vertikalen"). The shop was one stack
        // — two card shelves, four relic rows, the services — twice the height of the window. The cards stand on
        // the left, where they compare side by side; the relics and the services on the right.
        var columns = new HBoxContainer { CustomMinimumSize = new Vector2(ShopWidth, 0) };
        columns.AddThemeConstantOverride("separation", 28);
        var left = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsStretchRatio = 1.25f };
        var right = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        left.AddThemeConstantOverride("separation", 6);
        right.AddThemeConstantOverride("separation", 6);
        columns.AddChild(left);
        columns.AddChild(right);
        _main.AddChild(columns);

        // THE STOCK, AS OBJECTS ON A SHELF. A shop is the one screen in the game that is nothing but a choice,
        // and the thing it was asking the player to choose between was a stack of labelled buttons. Every slot
        // knows what it grants (its payload), so every slot can be drawn as the thing it grants: a card as a
        // card with its price under it, a relic as the tile it will wear on the shelf. Only what is NOT an
        // object — the card-removal service, the restock — stays a row, because it is a service and not a thing.
        foreach (var group in shelf.Slots.GroupBy(slot => slot.GroupId))
        {
            var cards = group.All(slot => RunEntityLabeler.ArtForGrant(slot.Entry.Payload) is { Kind: EntityArt.Card });
            Into(cards ? left : right, () =>
            {
                _main.AddChild(MutedLabel(group.Key == "cards-character" ? HeroCardsHeading() : Say(group.Key)));
                HFlowContainer? gallery = null;
                foreach (var slot in group)
                {
                    var entry = slot.Entry;
                    var name = Say(entry.TextKey ?? entry.Id);
                    switch (RunEntityLabeler.ArtForGrant(entry.Payload))
                    {
                        case EntityArt { Kind: EntityArt.Card } card:
                            gallery ??= AddGallery();
                            gallery.AddChild(ShopCard(session, affordable, entry.Id, card.Id, slot.Price));
                            break;
                        case EntityArt { Kind: EntityArt.Relic } relic:
                            AddShopRow(session, affordable, entry.Id, name, slot.Price,
                                WhatItDoes(entry.Payload), RelicIcon(relic.Id, ShopRelicSize));
                            break;
                        default:
                            AddShopRow(session, affordable, entry.Id, name, slot.Price, WhatItDoes(entry.Payload));
                            break;
                    }
                }
            });
        }

        Into(right, () =>
        {
            _main.AddChild(MutedLabel("Services"));
            foreach (var service in shelf.Services.Where(s => !shelf.IsServiceUsed(s)))
                AddShopRow(session, affordable, service.Id, Say(service.TextKey ?? service.Id), shelf.PriceOf(service));

            if (ShopHere() is { Reroll: { } reroll })
                AddShopRow(session, affordable, ShopNodeResolver.RerollChoiceId, "Restock the shelves", shelf.PriceOf(reroll));

            AddButton("Leave", () => AnswerChoice(session, ShopNodeResolver.LeaveChoiceId));
        });
    }

    private const int ShopWidth = 1180;
    private const int ShopRelicSize = 48;

    // Build into another column: every Add* helper writes to `_main`, so the column stands in for it meanwhile.
    private void Into(VBoxContainer column, Action build)
    {
        var page = _main;
        _main = column;
        try
        {
            build();
        }
        finally
        {
            _main = page;
        }
    }

    // The shop definition the run is standing in, read off the map node it entered (for the prices of things
    // the player cannot afford — those never reach the choice list).
    private static ShopDefinition? ShopHere()
    {
        if (Session is not { } session || session.Run.CurrentNodeId is not { } id)
            return null;
        var node = session.Run.Map.Nodes.FirstOrDefault(n => n.Id.Value == id.Value);
        return node?.Payload is ShopRef shop
            ? GameHost.Instance.Blueprint.Shops.GetValueOrDefault(shop.Id.Value)
            : null;
    }

    // A CARD ON THE SHELF. The same face the hand will hold, with the price under it, dimmed as one object when
    // the purse cannot reach it — which is what a shop is half for: knowing what you cannot yet afford. Dimming
    // also takes the click away (the face disables its own overlay), so an unaffordable card cannot be bought
    // by a player who did not read the number.
    private Control ShopCard(
        InteractiveRunSession session, IReadOnlyDictionary<string, EventChoice> affordable,
        string choiceId, string definitionId, int price)
    {
        var canBuy = affordable.ContainsKey(choiceId);
        return CardPick(
            definitionId, upgradeLevel: 0, selected: false,
            caption: canBuy ? $"{price} gold" : $"{price} gold — too dear",
            onClick: canBuy ? () => AnswerChoice(session, choiceId) : null,
            dimmed: !canBuy);
    }

    private void AddShopRow(
        InteractiveRunSession session, IReadOnlyDictionary<string, EventChoice> affordable,
        string choiceId, string name, int price, string description = "", Control? icon = null)
    {
        var canBuy = affordable.ContainsKey(choiceId);
        // The row's hover is only what the row cannot say itself; the rules line explains its own terms, each
        // under the pointer (Keywords).
        var hover = canBuy ? "" : "Not enough gold.";
        var column = new VBoxContainer { TooltipText = hover, MouseFilter = MouseFilterEnum.Pass };
        column.AddThemeConstantOverride("separation", 0);
        var button = new Button { Text = $"{name}   —   {price} gold", Disabled = !canBuy };
        button.Pressed += () => AnswerChoice(session, choiceId);
        button.TooltipText = hover;
        if (!canBuy)
            button.AddThemeColorOverride("font_disabled_color", MoonvineTheme.TextMuted);
        column.AddChild(button);
        if (!string.IsNullOrWhiteSpace(description))
        {
            column.AddChild(Keywords.Text(description, 12, MoonvineTheme.TextMuted, center: true));
        }

        // With a picture the row becomes tile-then-words; without one it is the column it always was.
        if (icon is null)
        {
            _main.AddChild(column);
        }
        else
        {
            var withIcon = new HBoxContainer { TooltipText = hover, MouseFilter = MouseFilterEnum.Pass };
            withIcon.AddThemeConstantOverride("separation", 8);
            if (!canBuy)
                icon.Modulate = new Color(1, 1, 1, 0.45f); // out of reach, and the object says so as one object
            icon.SizeFlagsVertical = SizeFlags.ShrinkCenter; // a square, not stretched to the row's height
            withIcon.AddChild(icon);
            column.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            withIcon.AddChild(column);
            _main.AddChild(withIcon);
        }
    }

    // What a purchase actually gives you, read off the effects behind it rather than off its id — the shelf
    // labels a slot with a name and a price, and the rules text lives with the card or relic it grants.
    private static string WhatItDoes(IReadOnlyList<IRunEffectRequest> payload)
    {
        var presentation = GameHost.Instance.Blueprint.Presentation;
        foreach (var effect in payload)
            switch (effect)
            {
                case AddCardToDeckRunEffect card
                    when presentation.Cards.GetValueOrDefault(card.Card.value)?.FlavorText is { } cardText:
                    return cardText;
                case AddRelicByIdRunEffect relic
                    when presentation.Relics.GetValueOrDefault(relic.Relic.Value)?.FlavorText is { } relicText:
                    return relicText;
            }
        return "";
    }

    // The engine's own situation/choice keys are ids, not sentences ("event.shop.leave"). Give the handful the
    // player can meet a voice; anything else falls back to a readable form of the key itself, so a content gap
    // shows up as words rather than as a dotted id.
    private static bool InTreasureRoom(InteractiveRunSession session) =>
        session.Run.CurrentNodeId is { } id
        && session.Run.Map.Nodes.FirstOrDefault(n => n.Id.Value == id.Value) is { } node
        && MapView.Role(node) == MapNodeTags.Treasure;

    internal static string Say(string key) => key switch
    {
        "event.shop" => "The shop",
        "event.shop.leave" => "Leave",
        "event.shop.reroll" => "Restock the shelves",
        "event.shop.remove-card" => "Have a card struck from your deck",
        "event.shop.lantern-remove-card" => "Inventory Lantern Glass: strike a card from your deck",
        // The shop's four shelves (BnB_Run_Systems_Master §4.1). Each is named for what stands on it, because
        // "3 General cards and 4 Character cards" is a promise the player can only see kept if the headings
        // say which is which.
        "cards-general" => "Cards",
        "relics-shop" => "Shop relics",
        "relics-normal" => "Relics",
        "stock" => "For sale",
        "reward" => "Your reward",
        // A reward that knows what it is asks under its own name. The boss's relic used to arrive on the same
        // screen, under the same word, as the card pick that came before it — the one thing the fight was for,
        // with nothing to say so.
        "reward-card" => "Your reward",
        "reward-relic" => "The relic you won",
        "reward-consumable" => "What you carry away",
        "spoils" => "The spoils",
        // ⚠ ONLY A KEY IS HUMANIZED, and a key has no spaces. Prose has full stops and hyphens too, and every
        // event text lost its full stops to this ("wax  Nobody has claimed it", playtest 3).
        _ => !key.Contains(' ') && (key.Contains('.') || key.Contains('-') || key.Contains('_')) ? Humanized(key) : key,
    };

    // The character shelf is named for whoever is shopping: it said "Bureaucrat cards" over the Hedge Witch's own
    // cards (playtest 2026-10-09). "The Hedge Witch" reads as "Hedge Witch cards" — the article is the hero's
    // name, not the kind of card.
    private string HeroCardsHeading()
    {
        var hero = Play?.HeroName is { Length: > 0 } named ? named : "Character";
        if (hero.StartsWith("The ", StringComparison.Ordinal))
            hero = hero[4..];
        return $"{hero} cards";
    }

    // THE REWARD SCREEN. Everything a fight, a chest or an event hands over comes through here — a card pick, a
    // relic, a deck card to be struck out — and until D5 all of it was a column of sentences. The pick now says
    // what each option is a picture OF (EntityArt, which exists for exactly this), so a card is drawn as a card
    // and a relic wears its shelf tile. An option that is a picture of nothing — gold, a door to a further
    // reward the run has not rolled yet — keeps the words, because there is nothing to draw.
    private void RenderEntityPick(InteractiveRunSession session, EntitySelectionRequest entities)
    {
        Title(Say(entities.Purpose));
        // ONE CLICK TAKES THE CARD. A card reward was: click a card, then Confirm, with Skip under it — three
        // controls for one decision (playtest 2026-09-26: "man bekommt direkt das gold und kann eine von 3
        // karten waehlen oder skip"). A reward that keeps ONE card now takes the card that is clicked. A pick
        // that strikes, improves or changes a card you already own keeps its Confirm: that one should not be
        // one slip of the mouse away.
        var oneClick = entities.Count == 1 && entities.Intent == RunChoiceIntent.Keep && !IsImprovement(entities)
            && entities.Purpose.StartsWith("reward", StringComparison.Ordinal)
            // …and a relic the same way (playtest feedback 2, C2): a boss's three are a pick like its cards.
            && Enumerable.Range(0, entities.Displays.Count).All(i => entities.ArtAt(i) is { Kind: EntityArt.Card or EntityArt.Relic }
                // …and a sealed envelope or a "draw anew" (run modifiers Sealed Envelopes, Second Opinion), which
                // are a card pick too, only one without a face.
                || entities.Displays[i] is RunEntityLabeler.FaceDownName or RunEntityLabeler.RedrawName);
        var relics = oneClick && entities.ArtAt(0) is { Kind: EntityArt.Relic };
        if (oneClick && GoldJustWon(session.Run) is { } gold && gold > 0)
        {
            var won = new Label { Text = $"+{gold} gold", HorizontalAlignment = HorizontalAlignment.Center };
            won.AddThemeColorOverride("font_color", MoonvineTheme.Signal);
            won.AddThemeFontSizeOverride("font_size", 18);
            _main.AddChild(won);
        }
        Muted(relics ? "Choose one relic — or skip."
            : oneClick ? "Choose one card for your deck — or skip."
            : entities.Displays.Count <= entities.Count ? "Yours:" : $"Pick {entities.Count}");
        HFlowContainer? gallery = null;
        for (var i = 0; i < entities.Displays.Count; i++)
        {
            var index = i;
            var description = index < entities.Descriptions.Count ? entities.Descriptions[index] : "";
            var selected = _selectedEntities.Contains(index);
            void Toggle()
            {
                if (oneClick)
                {
                    _selectedEntities.Clear();
                    AnswerEntities(session, [index]);
                    return;
                }
                if (!_selectedEntities.Remove(index))
                {
                    if (entities.Count == 1)
                        _selectedEntities.Clear();
                    if (_selectedEntities.Count < entities.Count)
                        _selectedEntities.Add(index);
                }
                Rebuild();
            }

            switch (entities.ArtAt(index))
            {
                // Cards go side by side in one wrapping row: a card pick is a COMPARISON, and three faces in a
                // column cannot be compared without scrolling past the one you were looking at.
                case EntityArt { Kind: EntityArt.Card } card:
                    gallery ??= AddGallery();
                    gallery.AddChild(CardPick(card.Id, card.UpgradeLevel, selected, caption: null, Toggle));
                    break;
                // A relic keeps its row — its rules are prose, and prose does not fit in a square — but the row
                // now begins with the object itself.
                case EntityArt { Kind: EntityArt.Relic } relic:
                    _main.AddChild(EntityOption(
                        entities.Displays[index], description, selected, Toggle, RelicIcon(relic.Id)));
                    break;
                default:
                    _main.AddChild(EntityOption(entities.Displays[index], description, selected, Toggle));
                    break;
            }
        }
        if (IsImprovement(entities))
            AddImprovementPreview(entities);
        if (!oneClick)
        {
            var confirm = AddButton("Confirm", () =>
            {
                var picks = _selectedEntities.ToList();
                _selectedEntities.Clear();
                AnswerEntities(session, picks);
            });
            confirm.Disabled = _selectedEntities.Count != entities.Count;
        }

        // A declinable pick: a reward the player may take nothing of, or a removal the player may call off
        // (the shop's — which is then not charged and stays on offer).
        if (entities.AllowSkip)
            AddButton(entities.Intent == RunChoiceIntent.Remove ? "Cancel — keep my deck"
                : IsImprovement(entities) ? "◂ Back — improve nothing" : "Skip — take none", () =>
            {
                _selectedEntities.Clear();
                AnswerEntities(session, []);
            });
    }

    // The gold this room just paid, read back out of the run's own log: every gain since the run last entered
    // a room ("gold 0 -> 37 (+37)"). The spoils are taken without a question, so this is the only place the
    // player is told what they were.
    private static int? GoldJustWon(RunState run)
    {
        var total = 0;
        foreach (var entry in run.Log.Reverse())
        {
            if (entry.Message.StartsWith("Entered node", StringComparison.Ordinal))
                break;
            var m = System.Text.RegularExpressions.Regex.Match(entry.Message, @"^gold \d+ -> \d+ \(\+(\d+)\)");
            if (m.Success)
                total += int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        }
        return total;
    }

    // ── D5: A CHOICE YOU CAN SEE ─────────────────────────────────────────────────
    // Wherever the player picks something, the thing is DRAWN and not merely described. The hand has shown
    // real cards since D4a and the shelf real relics since D3; everything else the player chooses from — the
    // reward after a fight, the shop's stock, an event that hands something over — was still a list of
    // sentences, and a game whose cards have faces cannot ask you to choose between two paragraphs.
    //
    // Three widgets serve all of it, because all of it is the same two things: a card, or a relic.

    // A ROW OF PICTURES THAT WRAPS. Three cards after a fight, seven objects on a shelf: an HFlowContainer is
    // the one container that fills a row and then starts another, so a wide shelf grows downwards rather than
    // off the side of the pane. Centred, because a reward is the thing you are looking at.
    //
    // ⚠ NOT inside a CenterContainer — that hands its child the child's MINIMUM, and a flow container's
    // minimum width is one card, which would stack the whole shelf into a single column. The same trap the
    // sidebar's shelf documents; only the container's own alignment can centre a row that wraps.
    private static HFlowContainer Gallery()
    {
        var row = new HFlowContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = FlowContainer.AlignmentMode.Center,
        };
        row.AddThemeConstantOverride("h_separation", 10);
        row.AddThemeConstantOverride("v_separation", 10);
        return row;
    }

    private HFlowContainer AddGallery()
    {
        var row = Gallery();
        _main.AddChild(row);
        return row;
    }

    // ONE CARD, OUTSIDE A FIGHT. CardBlockButton cannot serve here: it asks the combat what the hero can pay
    // for and what a rule forbids, and a reward screen has no combat — what a card you are being GIVEN costs
    // is not a question anyone is asking. Everything else is the very same face the hand draws, which is the
    // whole point: the card you are offered has to be recognisable as the card you will later hold.
    //
    // `caption` is a SHORT line under the card (a price). It is short on purpose — a column is as wide as its
    // widest child, so a sentence here would push the cards apart; what a card does belongs in its plaque and
    // its hover, where the hand already puts it.
    // RIGHT-CLICK SHOWS THE IMPROVED CARD (playtest 2026-09-26). In a shop, on a reward and in every deck or pile
    // view, a card that has a "+" form turns into it on a right-click and back on the next; a card that is
    // already improved does nothing. Every one of those screens draws its cards through CardPick, so the flip is
    // wired here once: each face remembers how to draw itself the other way round.
    private readonly Dictionary<Control, Func<Control>> _cardFlips = [];

    // RIGHT-CLICK ON A CARD IN HAND (playtest feedback 2, B1). A hand card is not swapped for its "+" face — it
    // is lifted, aimed and played, and a face that changed under the pointer would be a play waiting to go
    // wrong — so the improved card is held up above it instead, and the next right-click puts it away.
    private readonly Dictionary<Control, string> _handFaceDefinitions = [];
    private Control? _plusPeek;

    private void ClosePlusPeek()
    {
        if (_plusPeek is { } peek && IsInstanceValid(peek))
            peek.QueueFree();
        _plusPeek = null;
    }

    private bool PeekHoveredHandCard()
    {
        if (_plusPeek is not null)
        {
            ClosePlusPeek();
            return true;
        }
        for (Godot.Node? node = GetViewport().GuiGetHoveredControl(); node is Control control; node = control.GetParent())
        {
            if (!_handFaceDefinitions.TryGetValue(control, out var definition))
                continue;
            var plus = ShownDefinition(definition, 1);
            if (plus == definition)
                return false;
            var face = DrawCardPick(definition, 1, selected: false, caption: "upgraded", onClick: null);
            face.MouseFilter = MouseFilterEnum.Ignore;
            face.Scale = new Vector2(1.25f, 1.25f);
            var at = control.GetGlobalRect();
            var size = new Vector2(CardVisuals.CardW, CardVisuals.CardH) * 1.25f;
            face.Position = new Vector2(
                Mathf.Clamp(at.GetCenter().X - size.X / 2, 8, GetViewportRect().Size.X - size.X - 8),
                Mathf.Max(8, at.Position.Y - size.Y - 16));
            face.ZIndex = 50;
            _plusPeek = face;
            AddChild(face);
            return true;
        }
        return false;
    }

    private bool FlipHoveredCard()
    {
        if (PeekHoveredHandCard())
            return true;
        for (Godot.Node? node = GetViewport().GuiGetHoveredControl(); node is Control control; node = control.GetParent())
        {
            if (!_cardFlips.TryGetValue(control, out var other))
                continue;
            _cardFlips.Remove(control);
            if (!IsInstanceValid(control) || control.GetParent() is not { } parent)
                return false;
            var index = control.GetIndex();
            var flipped = other();
            parent.AddChild(flipped);
            parent.MoveChild(flipped, index);
            control.QueueFree();
            return true;
        }
        return false;
    }

    private Control CardPick(
        string definitionId, int upgradeLevel, bool selected, string? caption, Action? onClick, bool dimmed = false)
    {
        var drawn = DrawCardPick(definitionId, upgradeLevel, selected, caption, onClick, dimmed);
        // Only a card that is not improved yet, and has an improved form to show.
        if (upgradeLevel == 0 && ShownDefinition(definitionId, 1) != definitionId)
            Flippable(drawn, definitionId, selected, caption, onClick, dimmed, showingPlus: false);
        return drawn;
    }

    private void Flippable(
        Control drawn, string definitionId, bool selected, string? caption, Action? onClick, bool dimmed, bool showingPlus)
    {
        _cardFlips[drawn] = () =>
        {
            var other = DrawCardPick(definitionId, showingPlus ? 0 : 1, selected, caption, onClick, dimmed);
            Flippable(other, definitionId, selected, caption, onClick, dimmed, !showingPlus);
            return other;
        };
    }

    private Control DrawCardPick(
        string definitionId, int upgradeLevel, bool selected, string? caption, Action? onClick, bool dimmed = false)
    {
        // ⚠ AN IMPROVED COPY SAYS WHAT THE IMPROVED CARD SAYS. It fights as "<id>+" (RunDeckMappers.UpgradeSuffix),
        // and until now it was drawn as the BASE card with a "+" on its name — "Paper Cut+ · Deal 6 damage" in the
        // deck, while the fight dealt 8. The face is the "+" definition's whenever the document has one.
        var shown = ShownDefinition(definitionId, upgradeLevel);
        var plusInName = shown != definitionId ? Math.Max(0, upgradeLevel - 1) : upgradeLevel;
        definitionId = shown;
        upgradeLevel = plusInName;
        var presentation = GameHost.Instance.Blueprint.Presentation.Cards.GetValueOrDefault(definitionId);
        var rules = RulesFor(definitionId, presentation);
        var face = CardVisuals.Face(
            new CardVisuals.CardFace(
                Id: definitionId,
                // An improvement prints its "+" on the NAME and draws the same picture — no art slot in this
                // game has a "+" in it, and a card that was upgraded is still a picture of that card.
                Title: CardName(definitionId) + new string('+', upgradeLevel),
                Cost: CostBadge(definitionId),
                Rules: rules,
                Rarity: presentation?.Rarity,
                CostTip: CostLabel(definitionId),
                Dimmed: dimmed,
                Armed: selected,
                Badge: FamilyBadge(definitionId)),
            onClick);
        if (string.IsNullOrWhiteSpace(caption))
            return face;

        var column = new VBoxContainer();
        column.AddThemeConstantOverride("separation", 2);
        column.AddChild(face);
        var label = MutedLabel(caption);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        label.CustomMinimumSize = new Vector2(CardVisuals.CardW, 0);
        label.AddThemeFontSizeOverride("font_size", 12);
        if (dimmed)
            label.AddThemeColorOverride("font_color", new Color(MoonvineTheme.TextMuted, 0.6f));
        column.AddChild(label);
        return column;
    }

    // ── BEFORE AND AFTER ─────────────────────────────────────────────────────────
    // A pick that improves a card says so only in its purpose ("upgrade a card", "improve one card,
    // permanently" — the document's own words), so that is what is read. When one is open and a card is chosen,
    // the card is shown twice under the gallery: as it is, and as it will be.
    private static bool IsImprovement(EntitySelectionRequest entities) =>
        entities.Intent == RunChoiceIntent.Keep
        && (entities.Purpose.Contains("upgrade", StringComparison.OrdinalIgnoreCase)
            || entities.Purpose.Contains("improve", StringComparison.OrdinalIgnoreCase));

    private void AddImprovementPreview(EntitySelectionRequest entities)
    {
        var chosen = _selectedEntities
            .Select(index => entities.ArtAt(index))
            .OfType<EntityArt>()
            .Where(art => art.Kind == EntityArt.Card)
            .ToList();
        if (chosen.Count == 0)
        {
            Muted("Pick a card to see what improving it does.");
            return;
        }
        foreach (var card in chosen)
        {
            var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
            row.AddThemeConstantOverride("separation", 18);
            row.AddChild(CardPick(card.Id, card.UpgradeLevel, selected: false, caption: "now", onClick: null));
            var arrow = new Label { Text = "→", VerticalAlignment = VerticalAlignment.Center };
            arrow.AddThemeFontSizeOverride("font_size", 36);
            arrow.AddThemeColorOverride("font_color", MoonvineTheme.Accent);
            row.AddChild(arrow);
            var same = ShownDefinition(card.Id, card.UpgradeLevel) == ShownDefinition(card.Id, card.UpgradeLevel + 1);
            row.AddChild(CardPick(card.Id, card.UpgradeLevel + 1, selected: true,
                caption: same ? "no stronger form" : "improved", onClick: null));
            _main.AddChild(row);
        }
    }

    // The definition a run card copy fights as: "<id>+" once improved, when the document has that card.
    private static string ShownDefinition(string definitionId, int upgradeLevel) =>
        upgradeLevel > 0 && GameHost.Instance.Blueprint.Presentation.Cards.ContainsKey(definitionId + "+")
            ? definitionId + "+"
            : definitionId;

    // A relic, on the same tile the shelf wears it on — its pool frame included, so what RANK of relic this is
    // gets answered before its name is read. Bigger than the shelf's 50 px: on a reward or a shop shelf the
    // relic is the thing being looked at, not a thing being glanced past.
    private const int RelicPickSize = 64;

    // A consumable is worn on the same tile and spent rather than kept — and on the way-screen it is a THING
    // the player chooses to use, which is the whole of D5's rule. It was offered there as its raw id.
    private Control ConsumableIcon(string definitionId, float size = RelicPickSize)
    {
        var look = GameHost.Instance.Blueprint.Presentation.Consumables.GetValueOrDefault(definitionId);
        var name = ConsumableName(definitionId);
        return CardVisuals.Tile(new CardVisuals.RelicFace(
            Id: definitionId,
            Title: name,
            Pool: look?.Frame,
            Tooltip: $"{name}\n{Glossary.Explain(look?.FlavorText)}",
            Off: false), size);
    }

    private Control RelicIcon(string relicId, float size = RelicPickSize)
    {
        var look = GameHost.Instance.Blueprint.Presentation.Relics.GetValueOrDefault(relicId);
        var name = Play?.RelicNames.GetValueOrDefault(relicId) ?? Humanized(relicId);
        return CardVisuals.Tile(new CardVisuals.RelicFace(
            Id: relicId,
            Title: name,
            Pool: look?.Frame,
            Tooltip: $"{name}\n{Glossary.Explain(look?.FlavorText)}",
            Off: false), size);
    }

    // A pickable option showing the name on top and its ability/rules text beneath — so a card reward
    // pick shows WHAT each card does. The whole panel is clickable via a transparent overlay button.
    //
    // `icon` puts a picture at the head of the row: a relic is an OBJECT and reads as one, but unlike a card it
    // carries its rules in prose too long for a 64 px square, so it gets the picture AND the words rather than
    // one instead of the other. An option that is a picture of nothing passes none and is the row it always was.
    private static Control EntityOption(
        string name, string description, bool selected, Action onPressed, Control? icon = null)
    {
        // ⚠ NO HOVER ON THE ROW (2026-11-25): the row prints the name and the rules; the terms in the rules are
        // tinted and explain themselves under the pointer. The click overlay is laid FIRST, under the words, so
        // the rules label can see which word the pointer is on — and passes a click on to the row.
        var panel = new PanelContainer { CustomMinimumSize = new Vector2(0, 0) };
        panel.AddThemeStyleboxOverride("panel", MoonvineTheme.WoodPanel(rim: selected));

        var overlay = new Button { Flat = true };
        overlay.SetAnchorsPreset(LayoutPreset.FullRect);
        overlay.Pressed += () => onPressed();
        panel.AddChild(overlay);

        var column = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        column.AddThemeConstantOverride("separation", 2);
        var title = new Label { Text = (selected ? "✓ " : "") + name };
        title.AddThemeColorOverride("font_color", MoonvineTheme.Text);
        column.AddChild(title);
        if (!string.IsNullOrWhiteSpace(description))
            column.AddChild(Keywords.Text(description, 13, MoonvineTheme.TextMuted, onPressed));
        if (icon is null)
        {
            panel.AddChild(column);
        }
        else
        {
            var row = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            row.AddThemeConstantOverride("separation", 8);
            // The tile is a picture here: the row's words say what the tile's hover would.
            icon.MouseFilter = MouseFilterEnum.Ignore;
            row.AddChild(icon);
            row.AddChild(column);
            panel.AddChild(row);
        }
        return panel;
    }

    private void RenderNodeFork(InteractiveRunSession session)
    {
        Gauntlet(session);
        // The map says which act this is in its own title cartouche; the screen says only what to do, once and
        // large, over the middle of the map (the user's call, 2026-11-22: no lintel, no room count, no hint line).
        var heading = new Label { Text = "Choose your path", HorizontalAlignment = HorizontalAlignment.Center };
        heading.AddThemeFontSizeOverride("font_size", 30);
        _main.AddChild(heading);
        // What the between-rooms screen used to offer, now that there is no between-rooms screen — and shown as
        // the object it is, on the same tile the sidebar wears it on. "Use standard.scheduled_the_collapse" was
        // the last raw id left anywhere the player is asked to choose something.
        foreach (var consumable in session.Run.Consumables.Where(c => c.UseEffects.Count > 0))
        {
            var id = consumable.Id;
            var definition = consumable.DefinitionId.Value;
            _main.AddChild(EntityOption(
                $"Use {ConsumableName(definition)}",
                GameHost.Instance.Blueprint.Presentation.Consumables.GetValueOrDefault(definition)?.FlavorText ?? "",
                selected: false,
                () => AnswerConsumable(session, id),
                ConsumableIcon(definition)));
        }
        if (AtTable && NetSession.Instance.IsOnline)
            Muted("The party goes where most of you vote; a tie goes the host's way.");
        AddMap(session.PendingNodeChoices.Select(n => n.Id.Value),
            node => { AnswerNode(session, node); GameHost.Instance.AutoSave(); });
    }

    private void RenderInterlude(InteractiveRunSession session)
    {
        Gauntlet(session);
        Title("Between rooms");
        foreach (var consumable in session.Run.Consumables.Where(c => c.UseEffects.Count > 0))
        {
            var id = consumable.Id;
            var definition = consumable.DefinitionId.Value;
            _main.AddChild(EntityOption(
                $"Use {ConsumableName(definition)}",
                GameHost.Instance.Blueprint.Presentation.Consumables.GetValueOrDefault(definition)?.FlavorText ?? "",
                selected: false,
                () => AnswerConsumable(session, id),
                ConsumableIcon(definition)));
        }
        AddButton("Continue ▸", () => AnswerContinue(session));
        AddButton("Save run", () => Toast(GameHost.Instance.SaveRun() ?? "Saved."));
        AddMap(null, null);
    }

    private void Gauntlet(InteractiveRunSession session)
    {
        // A GAUNTLET SAYS WHO IS COMING. Act V draws three gods of six and the design requires that the three
        // and their order are visible from the beginning of the act — an act with no rooms to read ahead has
        // nothing else to tell the player what it is going to be.
        if (RollCall(session.Run) is { Count: > 1 } gods)
            Muted($"{gods.Count} bosses, in this order: {string.Join("  ▸  ", gods)}");
    }

    // The named fights of an act whose map is nothing but bosses, in the order the run will meet them. Empty
    // for an ordinary act, whose one boss is not announced in advance.
    private static IReadOnlyList<string> RollCall(RunState run)
    {
        var bosses = run.Map.Nodes.Where(n => n.HasTag(MapNodeTags.Boss)).ToList();
        if (bosses.Count <= 1)
            return [];
        var presentation = GameHost.Instance.Blueprint.Presentation;
        return
        [
            .. bosses
                .Select(n => n.Payload is EncounterRef fight
                    ? presentation.Encounters.GetValueOrDefault(fight.Id.Value)?.FlavorText ?? fight.Id.Value
                    : MapView.Label(MapNodeTags.Boss)),
        ];
    }

    // Drop the map graph into the main column: reachable ids are the clickable rooms (a fork), or null
    // for a read-only "you are here" overview (an interlude).
    //
    // The map is the RUN's (RunState.Map = the act being walked), never the blueprint's: in a generated game
    // the blueprint carries map RULES and its own Map is empty, so drawing that drew nothing at all.
    private void AddMap(IEnumerable<string>? reachable, Action<string>? onPick)
    {
        if (Session is not { } session)
            return;
        var map = new MapView(session.Run.Map, session.Run, reachable, onPick,
            AtTable && NetSession.Instance.IsOnline ? VotesByNode() : null);
        // The map is drawn as large as the column allows (up to MapMaxScale), with no surround: the drawn plan
        // has an edge of its own. Scale is a transform, so the holder carries the scaled height for the layout.
        var mount = new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Pass };
        mount.AddChild(map);
        void Fit()
        {
            var natural = map.GetCombinedMinimumSize();
            if (natural.X <= 0 || mount.Size.X <= 0)
                return;
            var scale = Math.Min(MapMaxScale, mount.Size.X / natural.X);
            map.Size = natural;
            map.Scale = new Vector2(scale, scale);
            map.Position = new Vector2(Mathf.Round((mount.Size.X - natural.X * scale) / 2), 0);
            mount.CustomMinimumSize = new Vector2(0, Mathf.Ceil(natural.Y * scale));
        }
        mount.Resized += Fit;
        map.MinimumSizeChanged += Fit;
        // The legend stands ABOVE the map: it is what the symbols mean, read before the map is, and under an
        // act's map it sat below the fold where nobody scrolled to it (playtest 2026-09-26).
        _main.AddChild(MapLegend());
        _main.AddChild(mount);
        // Keep the room the run stands in on screen — an act's map is taller than the window.
        CallDeferred(nameof(ScrollToCurrentRoom), map);
    }

    private void ScrollToCurrentRoom(MapView map)
    {
        // Nothing walked yet (the run is at its entry fork) ⇒ the top of the map IS where to look. Scrolling to
        // a room that does not exist used to drop the player into the middle of the act.
        if (!IsInstanceValid(map) || map.CurrentRoomPosition == Vector2.Zero || _mainScroll.Size.Y <= 0)
            return;
        var mount = map.GetParent<Control>();
        var target = (int)(mount.Position.Y + map.Position.Y + map.CurrentRoomPosition.Y * map.Scale.Y - _mainScroll.Size.Y / 2);
        _mainScroll.ScrollVertical = Math.Max(0, target);
    }

    private const float MapMaxScale = 1.6f;

    private static Control MapLegend()
    {
        var row = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ShrinkCenter };
        row.AddThemeConstantOverride("separation", 12);
        foreach (var role in new[]
                 {
                     MapNodeTags.Combat, MapNodeTags.MultiCombat, MapNodeTags.Elite, MapNodeTags.Event,
                     MapNodeTags.Rest, MapNodeTags.Treasure, MapNodeTags.Shop, MapNodeTags.Boss,
                 })
        {
            // the rooms carry no words any more, so the legend is where a token is put to its word
            var entry = new HBoxContainer();
            entry.AddThemeConstantOverride("separation", 3);
            if (MapView.Token(role) is { } token)
                entry.AddChild(new TextureRect
                {
                    Texture = token,
                    CustomMinimumSize = new Vector2(22, 22),
                    ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                    StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                });
            var label = new Label { Text = MapView.Label(role), VerticalAlignment = VerticalAlignment.Center };
            label.AddThemeFontSizeOverride("font_size", 11);
            label.AddThemeColorOverride("font_color", MapView.RoleColor(role));
            entry.AddChild(label);
            row.AddChild(entry);
        }
        return row;
    }

    // ── combat (graphical: hero left, enemies right, hand bottom-center) ──────────

    // THE COMBAT PANE IS FIXED REGIONS, NOT A STACK OF BOXES. Every part of a fight has a place of its own —
    // the heading at the top, the divine rule under it when a god is running the room, the arena between, the
    // hand along the bottom and the draw pile in the corner beside it — and each of them keeps that place
    // whatever the fight contains. It used to be one VBoxContainer, which hands out its children's MINIMUM
    // heights first and the leftovers afterwards: a boss fight with a rule panel and a dozen statuses ate the
    // arena's share, and the hero's own health bar was cut in half at the bottom of its column (measured on
    // `smoke-boss5.png`, Act V). Regions cannot do that to each other: what overflows one scrolls INSIDE it.
    //
    // The numbers are design units on a 1280 × 720 canvas. The window is not 1280 × 720 — the stretch mode
    // scales this whole canvas to whatever the player set (see DisplaySettings) — so these are the only
    // coordinates in the file that need to be true, and they are true at every resolution.
    private const int PaneInset = 20;
    private const int HeadlineBand = 30;   // "Round N"
    // Act V's rule area — the same spot in every one of its fights.
    //
    // ⚠ IT WAS 104 AND THAT PUT THE PRIORITY BACKWARDS. A god's decree is read ONCE, on entering the room; the
    // telegraph under it is read every single turn — and at 104 the band left the arena 222 points, which is
    // not enough for a column to show what the god is about to do. The design requires the rule to sit in the
    // same PLACE in every Act V fight, which it still does; it never required it to be tall enough for its
    // longest decree, and it has had a scroll of its own and a hover since the day it was built.
    private const int DivineBand = 80;
    private const int DivineLiveLine = 18;
    private const int HintBand = 22;       // "click an enemy to play it"
    // THE HAND IS THE BIGGEST THING ON THE TABLE (playtest 3, B1–B3): its cards are drawn a quarter larger than
    // a card anywhere else, and the two piles shrink to a token in the very corners to give it the room.
    private const float HandScale = 1.25f;
    private static float HandW => Mathf.Round(CardVisuals.CardW * HandScale);
    private static float HandH => Mathf.Round(CardVisuals.CardH * HandScale);
    private const float PileScale = 0.6f;
    private static float PileW => Mathf.Round(CardVisuals.CardW * PileScale);
    private static float PileH => Mathf.Round(CardVisuals.CardH * PileScale);
    private const int PileCorner = 8;      // how far a pile sits from its corner

    private const int HandBand = 262;      // a hand card plus the fan's lean
    private const int ControlBand = 44;    // End turn, consumables
    private const int DeckBand = 112;      // the pile's corner: 8 in + an 92-wide leaning stack + air
    private int BottomBand => HintBand + HandBand + ControlBand + 12;

    // The three shapes a region can have. All plain Controls on purpose — a container would report its
    // children's combined minimum upward and the region would stop being fixed.
    private Control TopRegion(int top, int height, int left = PaneInset, int right = PaneInset)
        => Region(0f, 0f, top, top + height, left, right);

    private Control MiddleRegion(int top, int bottom, int left = PaneInset, int right = PaneInset)
        => Region(0f, 1f, top, -bottom, left, right);

    private Control BottomRegion(int above, int height, int left = PaneInset, int right = PaneInset)
        => Region(1f, 1f, -(above + height), -above, left, right);

    private Control Region(float anchorTop, float anchorBottom, int offsetTop, int offsetBottom, int left, int right)
    {
        var region = new Control
        {
            AnchorLeft = 0f, AnchorRight = 1f, AnchorTop = anchorTop, AnchorBottom = anchorBottom,
            OffsetLeft = left, OffsetRight = -right, OffsetTop = offsetTop, OffsetBottom = offsetBottom,
            MouseFilter = MouseFilterEnum.Pass,
        };
        _combatRoot.AddChild(region);
        return region;
    }

    // What a region is worth in width right now — last frame's pane, which does not change between rounds.
    // The pane's own size, not the window's: the top bar takes a strip off the height. Last frame's measurement
    // when there is one (the pane does not resize between rounds), else the window less the bar.
    private float PaneWidth => _combatRoot is { } root && root.Size.X > 100
        ? root.Size.X
        : GetViewportRect().Size.X - 2;

    private float PaneHeight => _combatRoot is { } root && root.Size.Y > 100
        ? root.Size.Y
        : GetViewportRect().Size.Y - 2;

    private void RenderCombatGraphical(InteractiveRunSession session, ICombatView combat)
    {
        var play = Play!;
        var hero = combat.State.GetCombatant(combat.HeroId);
        var enemies = combat.State.Combatants
            .Where(c => c.Id != combat.HeroId && c.TeamId == StandardCombatIds.EnemyTeam).ToList();
        DecideRules(combat, hero, enemies);

        // THE HEADING, in its own band at the top.
        var head = TopRegion(PaneInset, HeadlineBand);
        var round = new Label { Text = $"Round {combat.Round}", HorizontalAlignment = HorizontalAlignment.Center };
        round.AddThemeFontSizeOverride("font_size", 18);
        round.SetAnchorsPreset(LayoutPreset.FullRect);
        head.AddChild(round);

        // THE DIVINE RULE AREA, if this fight has one. Directly under the round and over the arena: the same
        // place in every one of Act V's fights, which is the whole of the design's shared rule for the act —
        // the player must be able to look at one spot and read what reality currently means here. It is a band
        // of its OWN, so a long decree scrolls inside its own panel instead of eating the arena's height.
        var arenaTop = PaneInset + HeadlineBand + 8;

        // THE RELICS STAND OVER THE HERO, in ONE row of tiles (user, 2026-11-22: "100% groesser … keine 2te reihe …
        // sondern scrollen … die mit dem leuchtenden rahmen als erstes ganz links"). They used to be a shelf in the
        // sidebar and, in a fight, a list of rules under the hero's body; the player asked for the pictures, together,
        // where a relic that fires can be SEEN firing (playtest 2026-09-26). The row ends just over the arena and
        // takes its height from the margin above it, so the arena never moves; what does not fit scrolls sideways
        // (mouse wheel over the row). The relics always in effect — the steadily glowing frames — stand first.
        _relicTiles.Clear();
        if (session.Run.Relics.Count > 0)
        {
            var height = CombatRelicTile + 2;
            var top = Math.Max(2, arenaTop - 4 - height);
            // From the pane's left edge to just short of the round's heading in the middle.
            var band = TopRegion(top, height, right: Math.Max(PaneInset, (int)(PaneWidth / 2f) + 60));
            var row = new HBoxContainer { Name = RelicGridName, MouseFilter = MouseFilterEnum.Pass };
            row.AddThemeConstantOverride("separation", 3);
            var steady = session.Run.Relics.Where(relic => AlwaysInEffect(relic.Id.Value, hero)).ToList();
            foreach (var relic in steady.Concat(session.Run.Relics.Except(steady)))
            {
                var tile = RelicTile(relic, CombatRelicTile);
                // Pass, not Stop: the hover still shows its rules, and the wheel reaches the row to scroll it.
                tile.MouseFilter = MouseFilterEnum.Pass;
                _relicTiles[relic.Id.Value] = tile;
                row.AddChild(tile);
            }
            var scroll = SideScroll(row, CombatRelicTile + 3, ScrollContainer.ScrollMode.ShowNever);
            scroll.SetAnchorsPreset(LayoutPreset.FullRect);
            band.AddChild(scroll);
            arenaTop = Math.Max(arenaTop, top + height + 4);
            LightRelics(combat, hero);
        }

        if (DivineRuleArea() is { } divine)
        {
            // a god with a live line (the decree, the moon) gets the one line more it needs
            var band = LiveRuleLine() is null ? DivineBand : DivineBand + DivineLiveLine;
            var rule = TopRegion(arenaTop, band);
            var ruleView = new ScrollContainer { HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
            ruleView.SetAnchorsPreset(LayoutPreset.FullRect);
            divine.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            ruleView.AddChild(divine);
            rule.AddChild(ruleView);
            arenaTop += band + 8;
        }

        // Arena: hero far left, enemies far right, a stretchy gap between.
        var arena = new HBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        var column = EnemyColumn(enemies.Count);
        // The rest of a party stands in the arena too, in narrower columns, and their names wrap like any other.
        var party = combat is PartyCombatSeatView
            ? combat.State.Combatants.Where(c => c.Id != combat.HeroId && c.TeamId == StandardCombatIds.PlayerTeam).ToList()
            : [];
        var nameBand = NameBandFor(
            enemies.Select(e => (Name(e, combat), column)).Append((Name(hero, combat), HeroColumn))
                .Concat(party.Select(a => (Name(a, combat), AllyColumn))));
        // The arena is what is left of the canvas between the bands above it and the hand below.
        var arenaHeight = PaneHeight - arenaTop - BottomBand - PaneInset;
        var bodyHeight = BodyHeightFor(arenaHeight, nameBand);

        // A hero carrying a staff or a pot gives its figure's height to them: the tool is what she plays with, and the
        // arena has no more height to give since the hand grew (playtest 3).
        var tools = (combat.State.GetWand(combat.HeroId) is not null ? StaffHeight + 4 : 0)
            + (combat.Actions.Any(a => a.value == CauldronAction) ? PotHeight + 22 : 0);
        var heroBox = CombatantBox(combat, hero, isHero: true, HeroColumn, nameBand,
            Math.Max(40, bodyHeight - tools), arenaHeight);
        // ⚠ THE COLUMNS HANG FROM A COMMON TOP, they are not each centred in the row. Centred, a body carrying
        // three status chips sits higher than one carrying none, and what the arena runs out of room for is a
        // different part of every column. Hung, the row reads as a row and the overflow is in one place.
        heroBox.SizeFlagsVertical = SizeFlags.ShrinkBegin;
        arena.AddChild(heroBox);
        // HIS BROOMS stand beside him as small figures (SessionBrooms), their feet level with his.
        if (BroomLine(combat, BroomColumn) is { } brooms)
        {
            var stand = new MarginContainer { SizeFlagsVertical = SizeFlags.ShrinkBegin, MouseFilter = MouseFilterEnum.Pass };
            stand.AddThemeConstantOverride("margin_top", nameBand + Math.Max(0, bodyHeight - BroomFigureHeight));
            stand.AddThemeConstantOverride("margin_left", 6);
            stand.AddChild(brooms);
            arena.AddChild(stand);
        }
        // HIS DESK lies beside him (SessionDesk): today's form, tomorrow's, the form deck and the Queue.
        if (DeskPanel(combat, DeskColumn) is { } desk)
        {
            var stand = new MarginContainer { SizeFlagsVertical = SizeFlags.ShrinkBegin, MouseFilter = MouseFilterEnum.Pass };
            stand.AddThemeConstantOverride("margin_top", nameBand);
            stand.AddThemeConstantOverride("margin_left", 6);
            stand.AddChild(desk);
            arena.AddChild(stand);
        }
        // THE REST OF THE PARTY stands behind this machine's hero, a size smaller: their health, their guard,
        // their energy, and whether they have ended their turn — what a player needs to know of the others to
        // play beside them. A solo fight has nobody here.
        foreach (var ally in party)
        {
            var allyBox = CombatantBox(combat, ally, isHero: false, AllyColumn, nameBand, bodyHeight * 3 / 4, arenaHeight);
            allyBox.SizeFlagsVertical = SizeFlags.ShrinkBegin;
            arena.AddChild(allyBox);
        }
        // The enemies take the rest of the room and stand at the far end of it. A FLOW row, not a fixed one:
        // the widest fight in the game is four bodies beside the hero, and five 200-wide columns with their
        // gaps do not fit across 1280 — a fixed row does not shrink, it simply walks off the right edge and
        // takes a boss's intent with it. Wrapping costs the ordinary two-body fight nothing (a single line,
        // right-aligned, exactly as before) and keeps the crowded one on the screen.
        var enemyRow = new HFlowContainer
        {
            Alignment = FlowContainer.AlignmentMode.End,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkBegin,
        };
        enemyRow.AddThemeConstantOverride("h_separation", enemies.Count <= 2 ? ColumnGap : CrowdGap);
        enemyRow.AddThemeConstantOverride("v_separation", CrowdGap);
        foreach (var enemy in enemies)
            enemyRow.AddChild(CombatantBox(combat, enemy, isHero: false, column, nameBand, bodyHeight, arenaHeight));
        arena.AddChild(enemyRow);
        _enemyRow = enemyRow;

        // The arena SCROLLS if it has to. A column is as tall as what the body is carrying, and by an Act-II
        // boss the player can be wearing a dozen statuses: the column then grows past its share, and a
        // VBoxContainer hands out minimum heights before it hands out the leftovers — so the hand, the deck
        // and the End-turn button were pushed off the bottom of the screen by the very state this pass is
        // about making readable. A scroll view has a small minimum of its own, so the hand keeps its place and
        // nothing is hidden: what does not fit is reachable rather than gone.
        var arenaView = new ScrollContainer { HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        arenaView.SetAnchorsPreset(LayoutPreset.FullRect);
        arena.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        arenaView.AddChild(arena);
        var arenaBand = MiddleRegion(arenaTop, BottomBand + PaneInset);
        arenaBand.AddChild(arenaView);
        _regionArena = arenaBand;

        // THE BOTTOM BAND: whatever the fight is asking of the player right now — a prompt raised by a card,
        // the note that the enemies are moving, or the hand and its controls.
        var bottom = BottomRegion(PaneInset, BottomBand, left: PaneInset, right: PaneInset);
        var bottomBox = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        bottomBox.SetAnchorsPreset(LayoutPreset.FullRect);
        // ⚠ THE BAND IS FURNITURE, NOT A SURFACE. It spans the whole width, over the two piles in its corners, and a
        // container that stops the mouse ate every click on the draw pile (2026-09-28). Only what is IN it — the
        // cards, the buttons — takes a click; the band itself lets it through.
        bottom.MouseFilter = MouseFilterEnum.Ignore;
        bottomBox.MouseFilter = MouseFilterEnum.Ignore;
        bottomBox.AddThemeConstantOverride("separation", 8);
        bottom.AddChild(bottomBox);

        // Bottom: a prompt the played card raised, the "resolving" note, or the hand + controls.
        //
        // An OPTION prompt comes first: a card parked on one is mid-resolution, so nothing else is playable
        // until it is answered. Picking is by position — one option supplies at once, several toggle into an
        // ordered set, and the order they are picked is the order they resolve.
        // A question one of the OTHER heroes' cards asked is theirs to answer; this player waits for it.
        if (play.PartyCombatDriver?.PendingChooser is { } chooser && chooser != combat.HeroId
            && combat.State.TryGetCombatant(chooser, out var asked) && asked is not null)
        {
            bottomBox.AddChild(new Label
            {
                Text = $"Waiting for {Name(asked, combat)} to choose …",
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            return;
        }
        if (play.Seat!.PendingOptionChoice is { } optionChoice)
        {
            var box = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
            box.AddChild(new Label
            {
                Text = $"{play.Seat.PendingOptionChoicePurpose}  (pick {play.Seat.PendingOptionChoiceCount})",
                HorizontalAlignment = HorizontalAlignment.Center,
            });

            // ★ A LONG QUESTION WRAPS (Act V, 2026-11-05): Inanna's gate names every regalium she still wears and
            // what it does — up to seven options of a sentence each. Those flow onto rows of wrapped buttons; the
            // short questions keep their one row.
            var wordy = optionChoice.Count > 3 || optionChoice.Any(o => o.Length > 40);
            Container row = wordy
                ? new HFlowContainer { Alignment = FlowContainer.AlignmentMode.Center }
                : new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
            row.AddThemeConstantOverride("separation", 10);
            row.AddThemeConstantOverride("h_separation", 10);
            row.AddThemeConstantOverride("v_separation", 6);
            for (var i = 0; i < optionChoice.Count; i++)
            {
                var index = i;
                var order = _selectedOptions.IndexOf(index);
                var button = new Button
                {
                    AutowrapMode = wordy ? TextServer.AutowrapMode.WordSmart : TextServer.AutowrapMode.Off,
                    Text = order >= 0 && play.Seat.PendingOptionChoiceCount > 1
                        ? $"{order + 1}. {optionChoice[index]}"
                        : optionChoice[index],
                    CustomMinimumSize = new Vector2(wordy ? 290 : 180, 48),
                    // ⚠ AN OPTION IS A NAME LIKE ANY OTHER. These three buttons are the only place in a fight
                    // where the game asks a question in words of its own, and they were the one place that did
                    // not go through the glossary — so Utu's oaths arrived named and unexplained while every
                    // label around them explained itself. The event choice a screen away has always done this.
                    TooltipText = Glossary.Explain(null, optionChoice[index]),
                };
                button.AddThemeColorOverride("font_color",
                    order >= 0 ? MoonvineTheme.Accent : MoonvineTheme.Text);
                button.Pressed += () => OnOptionChoiceClicked(play, index);
                row.AddChild(button);
            }
            box.AddChild(row);

            if (play.Seat.PendingOptionChoiceCount > 1)
            {
                var confirm = new Button { Text = "Confirm" };
                confirm.Disabled = _selectedOptions.Count != play.Seat.PendingOptionChoiceCount;
                confirm.Pressed += () =>
                {
                    var picks = _selectedOptions.ToList();
                    _selectedOptions.Clear();
                    play.Seat.SupplyOptionChoice(picks);
                };
                box.AddChild(confirm);
            }

            bottomBox.AddChild(box);
            return;
        }

        if (play.Seat!.PendingCardChoice is { } cardChoice)
        {
            var choiceBox = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
            var title = new Label
            {
                Text = $"{play.Seat.PendingCardChoicePurpose}  (pick {play.Seat.PendingCardChoiceCount})",
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            choiceBox.AddChild(title);
            // ⚠ A PICK FROM A FULL PILE IS WIDER THAN THE SCREEN (playtest, 2026-11-25): twenty discarded cards side
            // by side ran off both edges, and the ones out there could neither be seen nor clicked. The row
            // scrolls sideways like the relic row over the hero — the wheel over it, or its bar.
            var choiceRow = new HBoxContainer
            {
                Alignment = BoxContainer.AlignmentMode.Center,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                MouseFilter = MouseFilterEnum.Pass,
            };
            choiceRow.AddThemeConstantOverride("separation", 10);
            foreach (var candidate in cardChoice)
            {
                var id = candidate.Id;
                var selected = _selectedCards.Contains(id.value);
                var block = CardBlockButton(combat, hero, candidate, selected, () => OnCardChoiceClicked(play, cardChoice, id),
                    chosenNotPlayed: true);
                block.Name = $"Choice_{id.value}";
                choiceRow.AddChild(block);
            }
            choiceBox.AddChild(SideScroll(choiceRow, CardVisuals.CardW + 10, ScrollContainer.ScrollMode.Auto));
            if (play.Seat.PendingCardChoiceCount > 1)
            {
                var confirm = new Button { Text = "Confirm" };
                confirm.Disabled = _selectedCards.Count != play.Seat.PendingCardChoiceCount;
                confirm.Pressed += () =>
                {
                    var picks = cardChoice.Where(c => _selectedCards.Contains(c.Id.value)).Select(c => c.Id).ToList();
                    _selectedCards.Clear();
                    play.Seat.SupplyCardChoice(picks);
                };
                choiceBox.AddChild(confirm);
            }
            bottomBox.AddChild(choiceBox);
            return;
        }

        if (!combat.IsHeroTurn)
        {
            // In a party fight a hero who has ended waits for the others; the enemies only move once all have.
            var waiting = combat is PartyCombatSeatView seat && seat.Combat.ActiveMembers() is { Count: > 0 } still
                ? "Waiting for " + string.Join(", ", still.Select(m => Name(combat.State.GetCombatant(m), combat))) + " …"
                : "Resolving enemy actions…";
            bottomBox.AddChild(new Label { Text = waiting, HorizontalAlignment = HorizontalAlignment.Center });
            return;
        }

        var hint = new Label
        {
            Text = _armedCard is not null
                ? $"Click an enemy to play it — or aim with {Controls.KeyName(Controls.TargetPrevious)} "
                    + $"{Controls.KeyName(Controls.TargetNext)} and press {Controls.KeyName(Controls.Confirm)}. "
                    + "Esc or right-click puts it back."
                : " ",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        hint.AddThemeColorOverride("font_color", MoonvineTheme.TextMuted);
        hint.CustomMinimumSize = new Vector2(0, HintBand);
        bottomBox.AddChild(hint);

        // The deck pile sits in the bottom-left corner; build it first so its top card is the fly-in origin.
        // ⚠ THE HAND DOES NOT REACH INTO THE PILE'S CORNER. They are two regions, and the hand's is the one
        // that starts where the pile's ends — the fan used to be centred on the whole pane and a big hand
        // simply lay across the deck it was dealt from.
        BuildDeckPile(combat);
        var handRegion = new Control
        {
            MouseFilter = MouseFilterEnum.Ignore,
            CustomMinimumSize = new Vector2(0, HandBand),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        bottomBox.AddChild(handRegion);
        _regionHand = handRegion;
        BuildHand(handRegion, combat, hero);
        RestorePreview();

        var controls = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center, MouseFilter = MouseFilterEnum.Ignore };
        controls.CustomMinimumSize = new Vector2(0, ControlBand);
        controls.AddThemeConstantOverride("separation", 10);
        // LOG · INVENTORY · END TURN (user, 2026-09-28) — End turn last, at the right, where the hand ends. The pile buttons that stood here are the piles
        // themselves now — the draw pile in the left corner, the discard pile in the right — and the log moved
        // down from the top bar that is gone.
        var log = new Button { Text = "Log", TooltipText = $"What has happened this run. ({Controls.KeyName(Controls.Log)})" };
        log.Pressed += ToggleLog;
        controls.AddChild(log);
        var inventory = new Button
        {
            Text = "Inventory",
            TooltipText = $"Relics, cards and consumables. ({Controls.KeyName(Controls.Inventory)})",
        };
        inventory.Pressed += ToggleInventory;
        controls.AddChild(inventory);
        var endTurn = new Button { Text = "End turn ▸", Name = "EndTurnButton" };
        endTurn.TooltipText = $"End your turn ({Controls.KeyName(Controls.EndTurn)})";
        endTurn.Pressed += RequestEndTurn;
        controls.AddChild(endTurn);
        BuildDiscardPile(combat);
        foreach (var consumable in session.Run.Consumables.Where(c => c.CombatUse is not null))
        {
            var id = consumable.Id;
            var use = new Button { Text = $"Use {consumable.DefinitionId.Value}" };
            use.Pressed += () =>
            {
                if (AtTable)
                    NetSession.Instance.Submit(new CombatConsumableEntry(id));
                else
                    play.UseConsumableInCombat(id);
            };
            controls.AddChild(use);
        }
        // The hero's own actions and, for a hero with a cauldron, the pot itself (SessionCauldron).
        BuildHeroActions(controls, combat);
        controls.MoveChild(endTurn, -1); // End turn stays the last, rightmost button whatever else is offered
        bottomBox.AddChild(controls);
    }

    private void EndTurnNow()
    {
        if (Play?.Seat is not { } driver)
            return;
        _armedCard = null;
        driver.EndTurn();
        SurfaceNewProblems();
        GameHost.Instance.AutoSave();
    }

    // The draw pile in the bottom-left corner: a few offset card backs, plus a count.
    //
    // Built once per fight and UPDATED afterwards (see the note in Rebuild()): the nodes here are made on the
    // first render of a fight and only their visibility, their position and the count change from then on.
    private void BuildDeckPile(ICombatView combat)
    {
        var drawCount = combat.State.GetCardZones(combat.HeroId).GetCardsInZone(CardZone.DrawPile).Count;

        const int lift = 3;      // how far up and to the right each card in the stack sits on the one below
        const int caption = 22;  // the count's own band, under the ink
        const int lean = 4 * lift; // the FULL stack's slant, held fixed so a thinning pile does not move house

        // ⚠ A PILE'S FOOTPRINT IS ITS INK, NOT ONE CARD. The stack leans up and to the right, so it stands
        // taller and wider than a single back by the whole lean, and the count needs a band of its own below
        // it. Measured as one card the caption has nowhere to go: `BottomWide` was being applied to a Label
        // that had not been laid out yet, so its anchor rect was zero-high and its minimum height pushed it
        // straight out of the bottom of the holder and onto the pane's own hairline. It had been printing
        // 2 px off the edge of the window since the pile was built; D2 made it gold, and a gold thing sitting
        // on the border is not something you can keep not seeing.
        var footprint = new Vector2(PileW + lean, PileH + lean + caption);

        if (_deckHolder is null || !IsInstanceValid(_deckHolder))
        {
            var holder = new Control { CustomMinimumSize = footprint, Size = footprint };
            holder.SetAnchorsPreset(LayoutPreset.BottomLeft);
            holder.Position = new Vector2(PileCorner, -footprint.Y - PileCorner);
            _combatRoot.AddChild(holder);
            _deckHolder = holder;

            // Backs for depth, laid from the BOTTOM of the lean upward.
            _deckStills.Clear();
            for (var i = 0; i < 3; i++)
            {
                var still = CardVisuals.Back(PileScale);
                holder.AddChild(still);
                _deckStills.Add(still);
            }
            var top = CardVisuals.Back(PileScale);
            holder.AddChild(top);
            _deckTopNode = top;

            // ⚠ THE GOLD IN THIS CORNER IS THE COUNT, NOT A FRAME. The plan asked for a gold frame around the
            // pile so the back would not read as a second accent — but a gold ring drawn around a sheet of
            // paper is not an accent, it is a picture in the wrong frame. The count is the only chrome the pile actually owns, so it
            // is the thing that goes gold: the corner still answers to the rest of the screen, and the
            // artwork is left to be artwork.
            _deckCount = new Label
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                AnchorLeft = 0f, AnchorRight = 1f, AnchorTop = 1f, AnchorBottom = 1f,
                OffsetLeft = 0f, OffsetRight = 0f, OffsetTop = -caption, OffsetBottom = 0f,
            };
            _deckCount.AddThemeColorOverride("font_color", MoonvineTheme.Accent);
            holder.AddChild(_deckCount);
            MakeDeckPileClickable(holder);
        }

        // The pile draws FIRST, on every render including the one that made it: a card flying out of the deck
        // has to pass over the deck, and the regions it flies into are added after this. (The regions are
        // transparent Controls, so "first" costs the pile nothing else.)
        _combatRoot.MoveChild(_deckHolder, 0);

        // What the count says, and how thick the stack looks, is all that changes from render to render. The
        // pile thins from its top card downward, which is where a dealt card comes off a real one.
        var backing = Math.Min(drawCount > 0 ? drawCount - 1 : 0, 3);
        for (var i = 0; i < _deckStills.Count; i++)
        {
            _deckStills[i].Visible = i < backing;
            _deckStills[i].Position = new Vector2(i * lift, lean - i * lift);
        }
        if (_deckTopNode is not null && IsInstanceValid(_deckTopNode))
        {
            _deckTopNode.Visible = drawCount > 0;
            _deckTopNode.Position = new Vector2(backing * lift, lean - backing * lift);
        }
        if (_deckCount is not null && IsInstanceValid(_deckCount))
            _deckCount.Text = $"Draw {drawCount}";
    }

    // The hand as manually-placed card faces (a centered row), so newly-drawn cards can fly in from the deck.
    // It is laid inside the hand REGION — the bottom band minus the draw pile's corner — and centred in that.
    private void BuildHand(Control region, ICombatView combat, CombatantState hero)
    {
        var cards = combat.Hand.ToList();

        // A HAND IS HELD, NOT SHELVED, AND IT IS LAID OUT ON A STEP RATHER THAN A FIXED GAP. Up to five cards
        // it is a plain row at a full gap; past that the step closes up and the cards overlap left-under-right
        // and the row leans into a shallow fan — which is what makes an overlap read as a hand of cards rather
        // than as a layout that ran out of room, and what keeps a big hand of big cards from walking off both
        // edges. The room it has is its REGION: the bottom band minus the draw pile's corner.
        // ⚠ THE FAN OVERLAPS FROM THE FOURTH CARD ON (playtest 3, B2): a card shows three quarters of itself, which
        // is the name, the cost and most of its text — enough to find it, and the pointer lifts the one you
        // read. The row spreads wider before it closes up further, and leans more, so a big hand of big cards
        // still reads as a hand.
        const int gap = 10;
        const int fanned = 3; // beyond this many, the row starts closing up
        var regionWidth = PaneWidth - PaneInset * 2;
        // The draw pile's corner on the left, the discard and exhaust stacks on the right.
        var pileClear = DeckBand - PaneInset;
        var rightClear = RightPileBand - PaneInset;
        var available = Math.Max(HandW, regionWidth - pileClear - rightClear);
        var step = HandW + gap;
        if (cards.Count > fanned)
            step = Math.Min(HandW * 0.78f, Math.Max(40f, (available - HandW) / (cards.Count - 1)));
        var totalWidth = (Math.Max(cards.Count, 1) - 1) * step + HandW;

        // The tilt is a fixed SPREAD shared out, not a fixed angle per card, so a hand of twelve leans no
        // further than a hand of four — it just leans in smaller increments.
        var middle = (cards.Count - 1) / 2f;
        var tilt = cards.Count > 1 ? Math.Min(3f, 16f / (cards.Count - 1)) : 0f;
        const float arc = 4f; // how much lower each step from the middle of the fan sits

        // The row is placed in its region by hand — anchored to the region's bottom-left and pushed right by
        // the pile's corner plus half the room left over. A plain Control governed by anchors, so nothing the
        // cards do can push it around and the fan sits exactly where the arithmetic says.
        // ⚠ A FLYING CARD COMES OUT FROM OVER THE PILE, so the band it lands in has to draw in front of the
        // pile: the pile is moved to the front of the combat root's children on every render and every region
        // is added after it.
        var inner = new Control
        {
            AnchorTop = 1f, AnchorBottom = 1f, AnchorLeft = 0f, AnchorRight = 0f,
            OffsetTop = -(HandH + 8 + arc * middle + 12),
            OffsetBottom = 0f,
            // Centred on the pane while it fits; a wide hand is held clear of both corners.
            OffsetLeft = Math.Max(pileClear, Math.Min((regionWidth - totalWidth) / 2f, regionWidth - rightClear - totalWidth)),
        };
        inner.OffsetRight = inner.OffsetLeft + Math.Max(totalWidth, 1);
        region.AddChild(inner);

        _cardsToAnimate.Clear();
        _handFaces.Clear();
        _handFaceDefinitions.Clear();
        ClosePlusPeek();
        for (var i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            var cardId = card.Id;
            var armed = _armedCard is { } a && a.value == cardId.value;
            var face = CardBlockButton(combat, hero, card, armed, () => OnCardClicked(cardId), scale: HandScale);
            var fromMiddle = i - middle;
            face.Position = new Vector2(i * step, Math.Abs(fromMiddle) * arc);
            face.Size = new Vector2(HandW, HandH);
            // Pivot at the card's centre — the same point AnimateDraws flips a freshly-drawn card around, so
            // the fan and the deal do not fight over where the card turns.
            face.PivotOffset = new Vector2(HandW / 2f, HandH / 2f);
            face.RotationDegrees = fromMiddle * tilt;
            // The key over the card sits BESIDE it in the row, not on it: a face clips what it holds.
            if (i < Controls.CardKeys && GameplaySettings.KeyHints)
                inner.AddChild(CardKeyCap(i, face.Position));
            inner.AddChild(face);
            LiftOnHover(face, face.Position, face.RotationDegrees);
            PreviewOnHover(face, cardId);
            if (combat.State.GetWand(combat.HeroId) is not null || combat.Actions.Any(a => a.value == CauldronAction))
                LetWandTake(face, cardId);
            _handFaces.Add(face);
            _handFaceDefinitions[face] = card.DefinitionId.value;
            if (!_shownHandIds.Contains(cardId.value))
                _cardsToAnimate.Add(face); // newly drawn → fly it in
        }
        _shownHandIds.Clear();
        foreach (var card in cards)
            _shownHandIds.Add(card.Id.value);

        // …unless a probe is fast-forwarding. A walk to Act III rebuilds this screen a few thousand times, and
        // every rebuild would queue a tween onto card nodes the NEXT rebuild frees: Godot fills the log with
        // "object was deleted while awaiting a callback" and then segfaults. The flourish is worth nothing to
        // a probe, and the frame it finally captures is a settled hand rather than one mid-flight.
        if (_cardsToAnimate.Count > 0 && !_fastForward)
            CallDeferred(nameof(AnimateDraws));
        else
            _cardsToAnimate.Clear();
    }

    // ★ THE CARD UNDER THE POINTER IS THE CARD YOU ARE READING. The hand closes up as it grows — that is
    // what makes a big hand read as a hand of cards rather than as a row that ran out of room — but at seven
    // cards a face shows 76 of its 134 px and the names clip. Overlapping is fine; not being able to READ the
    // one you are pointing at is not. So the pointer does what a thumb does: it pulls that card out of the
    // fan, square and half again as large, and lets it cover whatever is behind it.
    //
    // Three things in one gesture, and each is needed:
    //   · SCALE — a card that only lifted would still be the size the fan squeezed it to.
    //   · STRAIGHTEN — the fan's tilt is what makes a row of cards a hand, and it is also what makes one card
    //     hard to read. It goes to 0 for as long as the pointer is on it.
    //   · FRONT — `ZIndex`, not a reordering of children. Moving the node to the end of its parent would
    //     leave the fan's left-under-right order permanently changed unless the old index were restored, and
    //     a hand that quietly reshuffles itself as the pointer crosses it is worse than one that clips.
    //
    // ⚠ THE PIVOT IS LEFT ALONE. It is the card's centre because that is the point AnimateDraws flips a
    // freshly-dealt card around, and two rules fighting over one pivot is a flip that lands crooked. Centre
    // scaling grows the card in both directions, so the card is ALSO moved up by half the growth — which
    // keeps its bottom edge exactly where the fan put it and sends all the extra size upward, over the arena.
    // (Nothing in this band clips, which is what makes covering the arena possible at all.)
    // ⚠⚠ AND THE SIGNAL IS TAKEN FROM THE BUTTON, NOT FROM THE FACE. A card face carries a full-rect Button
    // over the whole of itself (CardVisuals.Face's click overlay), and that Button is the topmost control
    // under the pointer — so the FACE's own `MouseEntered` never fires and wiring it there is a gesture that
    // silently does nothing. The transform is still applied to the face; only the listening happens on the
    // thing the pointer actually lands on. A card with no overlay (nothing to click) listens for itself.
    private void LiftOnHover(Control face, Vector2 home, float homeRotation)
    {
        const float grown = 1.3f;
        var rise = face.Size.Y * (grown - 1f) / 2f;

        var listener = face.GetChildren().OfType<Button>().LastOrDefault() as Control ?? face;

        listener.MouseEntered += () =>
        {
            if (!IsInstanceValid(face))
                return;
            face.ZIndex = 20;
            face.Scale = new Vector2(grown, grown);
            face.RotationDegrees = 0f;
            face.Position = home - new Vector2(0, rise);
        };
        listener.MouseExited += () =>
        {
            if (!IsInstanceValid(face))
                return;
            face.ZIndex = 0;
            face.Scale = Vector2.One;
            face.RotationDegrees = homeRotation;
            face.Position = home;
        };
    }

    // Fly each freshly-drawn card from the deck to its hand slot with a mid-flight flip (back → face).
    // Deferred so the layout has settled and the slots' real positions are known.
    private void AnimateDraws()
    {
        var deckGlobal = _deckTopNode is { } deck && IsInstanceValid(deck)
            ? deck.GlobalPosition
            : new Vector2(40, GetViewportRect().Size.Y - 120);

        for (var i = 0; i < _cardsToAnimate.Count; i++)
        {
            var card = _cardsToAnimate[i];
            if (!IsInstanceValid(card) || card.GetParent() is not Control parent)
                continue;

            var target = card.Position;
            var startLocal = parent.GetGlobalTransform().AffineInverse() * deckGlobal;
            var mid = startLocal.Lerp(target, 0.5f);
            card.PivotOffset = card.Size / 2f;
            card.Position = startLocal;

            // A still back covers the face until the flip's midpoint.
            var back = CardVisuals.Back();
            back.SetAnchorsPreset(LayoutPreset.FullRect);
            card.AddChild(back);

            var tween = CreateTween();
            tween.TweenInterval(i * 0.12);
            tween.TweenProperty(card, "scale:x", 0.0f, 0.15f).SetTrans(Tween.TransitionType.Sine);
            tween.Parallel().TweenProperty(card, "position", mid, 0.15f).SetTrans(Tween.TransitionType.Cubic);
            tween.TweenCallback(Callable.From(() => { if (IsInstanceValid(back)) back.QueueFree(); }));
            tween.TweenProperty(card, "scale:x", 1.0f, 0.15f).SetTrans(Tween.TransitionType.Sine);
            tween.Parallel().TweenProperty(card, "position", target, 0.15f).SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.Out);
        }
        _cardsToAnimate.Clear();
    }

    private const int HeroColumn = 200;
    private const int AllyColumn = 150;
    // HOW BIG A RELIC STANDS OVER THE HERO: twice the old 24 (user, 2026-11-22: "die relikte sollten schon 100% groesser
    // sein"). `--relic-scale S` tries another size against the old 24.
    private static readonly float RelicScale =
        OS.GetCmdlineUserArgs().SkipWhile(a => a != "--relic-scale").Skip(1).FirstOrDefault() is { } given
        && float.TryParse(given, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var scale)
            ? Math.Clamp(scale, 0.5f, 3f) : 2f;
    private static readonly int CombatRelicTile = (int)Math.Round(24 * RelicScale);
    // The relic tiles of the fight on screen, by relic id — what a relic that fires lights up.
    private readonly Dictionary<string, Control> _relicTiles = new(StringComparer.Ordinal);
    private const int NarrowestColumn = 110;
    private const int ColumnGap = 24;
    private const int CrowdGap = 12;   // a crowd spends its room on the columns, not on the air between them
    private const int BodyHeight = 150; // the most room a body may stand in, whatever it is a picture of
    private const int ShortBody = 70;   // …and the least, when the arena has to buy back room — see BodyHeightFor

    // What the fixed parts of a column cost, so the chips at its foot can be told what is left. Estimates, and
    // named as such: a Label's height is not knowable before it is laid out. They are checked by measurement
    // rather than by arithmetic — `--smoke-crowd` and `--smoke-boss` print the arena's viewport against the
    // tallest column, and that number is what says whether these are still true.
    private const int HealthBarHeight = 22;
    private const int PhaseLine = 22;      // one phase, at 15 pt
    private const int PromisePlate = 62;   // the first telegraph: the move's name, its effect chips, its margins
    private const int ForecastPlate = 50;  // a later day, quieter and usually one line
    private const int NameSize = 16;    // the name over a body

    // How wide ONE enemy column may be, given how many of them there are.
    //
    // Five bodies at the hero's width do not fit across the combat pane, and a row of fixed columns does not
    // shrink — it walks off the right edge and takes a boss's health bar and intent with it. So the crowd
    // shares out the room it actually has: two bodies look exactly as they always did, and four make four
    // narrower columns rather than four off-screen ones. The floor is what a name and an intent still read in;
    // below it the flow row wraps instead, which is ugly but on the screen.
    private int EnemyColumn(int count)
    {
        if (count <= 2)
            return HeroColumn;
        // The pane's own width, not the window's: the sidebar takes a third of the screen. It is last frame's
        // measurement, which is stable — the pane does not resize between rounds.
        var pane = PaneWidth;
        var room = pane - 48 - (HeroColumn + 32) - ColumnGap;   // margins, the hero's column, the gap after it
        var each = (room - ((count - 1) * CrowdGap)) / count - 32;   // 32 = the panel's own border and padding
        return (int)Math.Clamp(each, NarrowestColumn, HeroColumn);
    }

    // A combatant's column: name, a stick-figure placeholder, an HP bar, energy (hero) or intent (enemy),
    // and its status chips. When a card is armed, an enemy box becomes a clickable target.
    // HOW TALL A BODY MAY STAND. It was a constant, and at an Act V boss the constant was wrong: the divine
    // rule takes a fixed 104-point band out of the arena, and name + figure + health bar alone then fill
    // everything that is left — so NISABA'S TELEGRAPH WAS BELOW THE FOLD AT ROUND ONE. A player who cannot see
    // what a god is about to do is not playing the fight, and no amount of scrolling is a substitute for a
    // telegraph being where the eye already is.
    //
    // So the figure yields. It is the least informative part of the column — a picture of the thing, next to
    // the three facts that decide the turn — and it is the only part with any give in it. What must be legible
    // without scrolling is reserved first; the body takes what is left, down to a floor of 90 points, and an
    // ordinary fight with room to spare is untouched at the full 150.
    private static int BodyHeightFor(float arenaHeight, int nameBand)
    {
        // The health bar, one telegraph plate, one row of chips, the separations between all of them — and the
        // column's own panel padding, which this sum used to leave out: at 1280 × 720 with the top bar in, it was
        // exactly the difference between an enemy's statuses showing and being cut off at the arena's floor.
        const int MustBeLegible = HealthBarHeight + PromisePlate + 30 + 24 + 20;
        return Mathf.Clamp(
            Mathf.FloorToInt(arenaHeight - nameBand - MustBeLegible), ShortBody, BodyHeight);
    }

    // ONE BAND FOR THE WHOLE ARENA, as tall as the longest name in THIS fight. A name that wraps used to make
    // its own column taller and push its health bar a line below its neighbours' — three bars at three heights
    // in the one row whose entire job is to be compared across. A fixed two-line band fixed that and charged
    // 25 points to every fight whose names all fit on one line, which the arena (already 44 short of its
    // tallest column) cannot afford. So it is measured: the tallest name decides, and a fight of short names
    // pays nothing.
    //
    // ⚠ MEASURED WITH THE LINE SPACING THE LABEL WILL DRAW WITH. GetMultilineStringSize asks the FONT how tall
    // the block is; a Label then adds the theme's line_spacing between every line. The same trap the card's
    // plaque documents — a band measured to fit exactly loses its last line to the clip.
    private static int NameBandFor(IEnumerable<(string Name, int Width)> columns)
    {
        var face = MoonvineTheme.Font ?? ThemeDB.Singleton.FallbackFont;
        var one = face.GetHeight(NameSize);
        var tallest = 0f;
        foreach (var (name, width) in columns)
        {
            var block = face.GetMultilineStringSize(name, HorizontalAlignment.Center, width, NameSize).Y;
            var lines = Mathf.Max(1, Mathf.RoundToInt(block / one));
            tallest = Mathf.Max(tallest, lines * one + (lines - 1) * 3);
        }
        return Mathf.CeilToInt(tallest) + 2;
    }

    private Control CombatantBox(
        ICombatView combat, CombatantState combatant, bool isHero, int width, int nameBand,
        int bodyHeight, float arenaHeight)
    {
        var box = new VBoxContainer { CustomMinimumSize = new Vector2(width, 0) };
        box.AddThemeConstantOverride("separation", 4);
        // WHAT THIS COLUMN HAS SPENT SO FAR, so the chips at the foot of it can be told what is left. Every
        // other part of a column is a fixed size and MUST be legible without scrolling — a telegraph the
        // player has to go looking for is not a telegraph — and the chips are the one part that grows without
        // limit. So the chips are the part that is bounded, and they are bounded by the room, not by a count.
        var spent = 4;

        // The name WRAPS. Without that it is the widest thing in the column and its full length becomes the
        // column's floor, which quietly defeats every attempt to make a crowd fit: "Lower Appellate Step" is
        // 190 px of minimum width that no share-out can argue with.
        // A body's NAME can itself be a rule — Act V's gods are named for the thing they do, and "Nisaba,
        // Keeper of the First Tablet" says "the First Tablet" to a player who has never seen one. So the name
        // carries the glossary hover for whatever it names, and nothing at all when it names nothing.
        var named = Name(combatant, combat);
        var name = new Label
        {
            Text = named,
            TooltipText = Glossary.Explain(null, named),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            // ⚠ EVERY NAME IN THE ARENA GETS THE SAME BAND — see NameBandFor. Free to be its own height, a
            // name that wraps drops its own health bar a line below its neighbours'.
            CustomMinimumSize = new Vector2(width, nameBand),
            ClipText = true,
        };
        name.AddThemeFontSizeOverride("font_size", NameSize);
        box.AddChild(name);
        spent += nameBand + 4;

        // The body: its picture if the file is there, the stick figure until it is. A hero has a character
        // slot rather than an enemy one, so it keeps the figure for now.
        var friend = isHero || combatant.TeamId == StandardCombatIds.PlayerTeam;
        var figure = CardVisuals.Body(
            friend ? null : combatant.DefinitionId.value,
            friend ? MoonvineTheme.Accent : MoonvineTheme.Harm,
            facing: friend ? 1 : -1,
            dead: !combatant.IsAlive,
            width: width - 20,
            height: bodyHeight);
        box.AddChild(figure);
        spent += bodyHeight + 4;

        var bar = RegisterHealthBar(combatant, HealthBar(combatant, width - 30));
        box.AddChild(bar);
        spent += HealthBarHeight + 4;

        // The phase goes directly above what the body is about to do, because that is the line it corrects.
        if (PhaseBanner(combat, combatant) is { } phase)
        {
            box.AddChild(phase);
            spent += PhaseLine * PhaseCount(combatant) + 4;
        }

        if (isHero)
        {
            var energy = new Label
            {
                Name = "EnergyLine",
                Text = ResourcePoolsLine(combatant),
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            energy.AddThemeColorOverride("font_color", MoonvineTheme.Signal);
            // The wand's two meters stand beside the Energy: they are hers as much as it is (SessionWand).
            if (WandMeters(combat) is { } meters)
            {
                var pools = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
                pools.AddThemeConstantOverride("separation", 10);
                pools.AddChild(energy);
                pools.AddChild(meters);
                box.AddChild(pools);
            }
            else
                box.AddChild(energy);
            spent += 24 + 4;

            // WHAT IS COMING IN, summed, against what is standing in the way. Every enemy's telegraph says its
            // own number; the question a player actually asks is "how much of that gets through". The engine
            // plays the enemies' turn out on a fork (Foresee), so it is the real answer with block, strength
            // and every end-of-turn effect already in it.
            if (IncomingLine(combat, combatant) is { } incoming)
            {
                incoming.Name = "Incoming";
                box.AddChild(incoming);
                spent += 24 + 4;
            }
        }
        else if (friend)
        {
            // Another hero of the party: what they have to spend, and whether they are still choosing.
            var energy = new Label { Text = ResourcePoolsLine(combatant), HorizontalAlignment = HorizontalAlignment.Center };
            energy.AddThemeColorOverride("font_color", MoonvineTheme.Signal);
            box.AddChild(energy);
            var ended = combat is PartyCombatSeatView seat && seat.Combat.HasEnded(combatant.Id);
            var turn = new Label
            {
                Text = !combatant.IsAlive ? "down" : ended ? "turn ended" : "choosing…",
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            turn.AddThemeColorOverride("font_color", ended || !combatant.IsAlive ? MoonvineTheme.TextMuted : MoonvineTheme.Text);
            box.AddChild(turn);
            spent += 2 * (24 + 4);
        }
        else if (combatant.IsAlive)
        {
            // WHAT IT IS ABOUT TO DO, AND AS FAR PAST THAT AS THE PLAYER CAN SEE. The engine has always been
            // able to project an enemy's next several actions for a hero who has been granted the sight
            // (the Article of Full Disclosure; Nanshe's Ration Tablet, which shows all three days of a
            // Distribution before the first of them) — and this screen only ever drew the first one, so a
            // faculty the player had been given reached nothing. The extra days are drawn dimmer and
            // numbered, because they are a forecast and the first line is the promise.
            var days = combat.UpcomingIntentsFor(combatant.Id);
            // A Jinxed enemy (the Hedge Witch's Misfortune landed) takes its next action for nothing: the promise
            // is drawn faded, and says so.
            var jinxed = combatant.Statuses.Any(s => s.DefinitionId.value == "jinxed");
            for (var ahead = 0; ahead < days.Count; ahead++)
            {
                var plate = IntentPlate(days[ahead], ahead, width, ahead == 0 ? ForeseenBlow(combat, combatant.Id) : null);
                if (ahead == 0 && jinxed)
                    plate.Modulate = new Color(1, 1, 1, 0.4f);
                box.AddChild(plate);
                spent += (ahead == 0 ? PromisePlate : ForecastPlate) + 4;
            }
            if (jinxed && days.Count > 0)
            {
                var fails = new Label
                {
                    Name = "Jinxed",
                    Text = "✗ Jinxed: this action fails",
                    HorizontalAlignment = HorizontalAlignment.Center,
                    CustomMinimumSize = new Vector2(width, 0),
                    TooltipText = "Jinxed: its next action is taken and does nothing.",
                    MouseFilter = MouseFilterEnum.Pass,
                };
                fails.AddThemeColorOverride("font_color", MoonvineTheme.Signal);
                fails.AddThemeFontSizeOverride("font_size", 11);
                box.AddChild(fails);
                spent += 18 + 4;
            }
            // In a party fight the promise says WHOM: the hero this enemy picked for the round.
            if (combat is PartyCombatSeatView && days.Count > 0
                && combat.IntendedTarget(combatant.Id) is { } aim
                && combat.State.TryGetCombatant(aim, out var victim) && victim is not null)
            {
                var atWhom = new Label
                {
                    Name = "IntentTarget",
                    Text = aim == combat.HeroId ? "→ you" : $"→ {Name(victim, combat)}",
                    HorizontalAlignment = HorizontalAlignment.Center,
                    AutowrapMode = TextServer.AutowrapMode.WordSmart,
                    CustomMinimumSize = new Vector2(width, 0),
                };
                atWhom.AddThemeColorOverride("font_color", aim == combat.HeroId ? MoonvineTheme.Harm : MoonvineTheme.TextSoft);
                box.AddChild(atWhom);
                spent += 24 + 4;
            }
        }

        // The staff, over her effects (SessionWand).
        if (isHero && WandStaff(combat, width - 20) is { } staff)
        {
            var holder = new CenterContainer();
            holder.AddChild(staff);
            box.AddChild(holder);
            spent += StaffHeight + 4;
        }

        // …and the pot, over hers (SessionCauldron).
        if (isHero && CauldronPot(combat, width - 20) is { } cauldron)
        {
            var holder = new CenterContainer();
            holder.AddChild(cauldron);
            box.AddChild(holder);
            spent += PotHeight + 18 + 4;
        }


        if (StatusChips(combat, combatant) is { } chips)
            box.AddChild(Bounded(chips, combatant, width, Mathf.FloorToInt(arenaHeight) - spent));

        // A framed panel around the column; enemies highlight + become clickable when a card is armed.
        var panel = new PanelContainer();
        var targetable = !friend && combatant.IsAlive && (_armedCard is not null || _armedCast);
        // The body the keys are aiming at wears the signal colour; the others the ordinary "can be targeted".
        var aimed = targetable && AimedEnemy(combat)?.value == combatant.Id.value;
        panel.AddThemeStyleboxOverride("panel", MoonvineTheme.Panel(
            friend ? MoonvineTheme.BgControl : MoonvineTheme.BgPanel,
            aimed ? MoonvineTheme.Signal : targetable ? MoonvineTheme.AccentLight : null));
        panel.AddChild(box);
        RegisterBody(combatant, panel, figure, bar);

        if (targetable)
        {
            var overlay = new Button { Flat = true };
            overlay.SetAnchorsPreset(LayoutPreset.FullRect);
            var targetId = combatant.Id;
            overlay.Pressed += () =>
            {
                if (_armedCast)
                    CastAt(targetId);
                else
                    PlayArmedCardAt(targetId);
            };
            overlay.MouseEntered += () =>
            {
                if (_armedCast)
                    ShowCastPreview(combat, targetId);
                else if (_armedCard is { } armed)
                    ShowPreview(combat, armed, targetId);
            };
            overlay.MouseExited += RestorePreview;
            panel.AddChild(overlay);
        }
        return panel;
    }

    // ONE FORESIGHT PER DRAWN TABLE. The "Incoming" line and every enemy's intent chips read the same forecast;
    // forking the enemy turn once per enemy would be the same answer bought several times over.
    private (ICombatView Combat, int Steps, Foresight? Sight)? _foresightCache;

    private Foresight? ForeseenNow(ICombatView combat)
    {
        if (!GameplaySettings.DamageCalculator || !combat.IsHeroTurn)
            return null;
        if (_foresightCache is { } cached && ReferenceEquals(cached.Combat, combat) && cached.Steps == combat.Steps.Count)
            return cached.Sight;
        var sight = combat.Foresee();
        _foresightCache = (combat, combat.Steps.Count, sight);
        return sight;
    }

    // What this enemy's next turn will actually take off the hero (health + block), played out on the fork —
    // null when the calculator is off, or when the hero would fall before the enemy acts and the blow is cut short.
    private int? ForeseenBlow(ICombatView combat, CombatantId enemy) =>
        ForeseenNow(combat) is { HeroDies: false } sight
            ? sight.Blows.Where(b => b.Enemy == enemy).Sum(b => b.Amount)
            : null;

    private Label? IncomingLine(ICombatView combat, CombatantState hero)
    {
        if (ForeseenNow(combat) is not { } foresight)
            return null;
        var loss = Math.Max(0, hero.Health.Current - foresight.HeroHealthAfter);
        var text = foresight.HeroDies ? $"Incoming {foresight.Amount} · lethal"
            : loss > 0 && loss < foresight.Amount ? $"Incoming {foresight.Amount} → −{loss} ❤"
            : loss > 0 ? $"Incoming −{loss} ❤"
            : foresight.Amount > 0 ? $"Incoming {foresight.Amount} · all blocked"
            : "Nothing incoming";
        var line = new Label
        {
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = MouseFilterEnum.Stop,
            TooltipText = foresight.Blows.Count == 0
                ? "No enemy is about to hurt you this turn."
                : "What ending the turn now would cost, after your block:\n" + string.Join("\n",
                    foresight.Blows.Where(b => b.Amount > 0).Select(b =>
                        $"{b.Intent?.Label ?? "a blow"}: {b.Amount}" + (b.Guard > 0 ? $" ({b.Guard} blocked)" : ""))),
        };
        line.AddThemeColorOverride("font_color", foresight.HeroDies || loss > 0 ? MoonvineTheme.Harm : MoonvineTheme.TextMuted);
        return line;
    }

    // The run's health, on the SAME bar a fight draws. It was a line of text out here and a filled track in
    // there, for one number — and this is the one the player reads between rooms, deciding whether to take
    // the elite. A magnitude drawn as a magnitude in one place and spelled out in the other is two facts as
    // far as the eye is concerned.
    private static Control RunHealthBar(RunState run, int width) =>
        Track(run.Health.Current, run.Health.Max, block: 0, width);

    private static Control HealthBar(CombatantState combatant, int width) =>
        Track(combatant.Health.Current, combatant.Health.Max, Block(combatant), width, Segments(combatant));

    // Segmented health (Wê's bats, Core HealthSegments): the stacks of every status the document tags
    // health_segments. Read off the blueprint, since a bar is drawn from the combatant alone.
    private static HashSet<string>? _segmentStatuses;

    private static int Segments(CombatantState combatant)
    {
        _segmentStatuses ??= [.. GameHost.Instance.Blueprint.Statuses
            .Where(st => st.Tags.Contains(StandardCombatIds.HealthSegmentsTag.value)).Select(st => st.Id)];
        return combatant.Statuses.Where(st => _segmentStatuses.Contains(st.DefinitionId.value)).Sum(st => st.Stacks);
    }

    private static Control Track(int current, int max, int block, int width, int segments = 0)
    {
        var holder = new Control { CustomMinimumSize = new Vector2(width, 22) };
        // A health bar is a MAGNITUDE, not an alert, so it is allowed the red the warnings gave up: blood
        // on an empty track, and the same bar for hero and enemy because health is health.
        var bg = new ColorRect { Color = MoonvineTheme.BgRaised };
        bg.SetAnchorsPreset(LayoutPreset.FullRect);
        holder.AddChild(bg);
        var ratio = max > 0 ? Mathf.Clamp((float)current / max, 0, 1) : 0;
        var fill = new ColorRect { Color = MoonvineTheme.Harm, Name = "Fill" };
        fill.SetAnchorsPreset(LayoutPreset.FullRect);
        fill.AnchorRight = ratio;
        fill.OffsetRight = 0;
        holder.AddChild(fill);
        // Block as a steel plate over the end of the health it guards (user, 2026-11-11): a blow chips it first.
        if (block > 0 && max > 0)
        {
            var plate = new ColorRect { Color = new Color("6f8fa8", 0.85f), Name = "Plate", MouseFilter = MouseFilterEnum.Ignore };
            plate.SetAnchorsPreset(LayoutPreset.FullRect);
            plate.AnchorLeft = Mathf.Max(0, ratio - (float)block / max);
            plate.AnchorRight = Mathf.Max(ratio, Mathf.Min(1, (float)block / max));
            plate.OffsetLeft = plate.OffsetRight = 0;
            plate.OffsetTop = 3;
            plate.OffsetBottom = -3;
            holder.AddChild(plate);
            var edge = new ColorRect { Color = new Color("c9dae6"), MouseFilter = MouseFilterEnum.Ignore };
            edge.SetAnchorsPreset(LayoutPreset.TopWide);
            edge.OffsetBottom = 1;   // one pixel tall; the anchors give the width (a Size here only warned)
            plate.AddChild(edge);
        }
        // The bats: a thin line at every bound between two of them, so the front bat and what one hit can take
        // are read straight off the bar.
        if (segments > 1 && max > 0)
            for (var k = 1; k < segments; k++)
            {
                var divider = new ColorRect { Color = MoonvineTheme.Bg, MouseFilter = MouseFilterEnum.Ignore };
                divider.SetAnchorsPreset(LayoutPreset.LeftWide);
                divider.AnchorLeft = divider.AnchorRight = (float)HealthSegments.Bound(k, max, segments) / max;
                divider.OffsetLeft = -1;
                divider.OffsetRight = 1;
                holder.AddChild(divider);
            }
        var bats = segments > 0 ? $"   {HealthSegments.Living(current, max, segments)}/{segments} bats" : "";
        var label = new Label
        {
            Text = $"{current}/{max}" + bats + (block > 0 ? $"   Block {block}" : ""),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.SetAnchorsPreset(LayoutPreset.FullRect);
        holder.AddChild(label);
        return holder;
    }

    // A hand/choice card as a black block: name, cost, and its ability text. `onClick` arms/plays it.
    // The marks a card may wear on its face. Content places marks freely and most of them are plumbing; these
    // are the ones a fight asks the player to act on.
    // The marks of one copy, as the words a pile view writes under its face.
    private static string? MarkCaption(CardInstance card) =>
        card.Marks.Where(mark => CardMarks.ContainsKey(mark.value)).Select(mark => CardMarks[mark.value].Label)
            .Distinct().ToList() is { Count: > 0 } labels ? string.Join(" · ", labels) : null;

    private static readonly Dictionary<string, (string Label, string Explanation)> CardMarks =
        new(StringComparer.Ordinal)
        {
            // The content review of 2026-11-08: the reworked enemies' marks.
            ["wrapped_in_red_tape"] = ("RED TAPE",
                "The Red Tape Golem has wrapped this card: it costs 1 more. Play a Working to cut it free."),
            ["called_by_the_crier"] = ("CALLED",
                "The Queue-Crier called this cost: as your first card this turn it costs 0. Play another cost first "
                + "and you gain 1 Panic."),
            ["returned_by_slip"] = ("FORWARDED",
                "Returned through the Dead-Letter Ouroboros: it costs 1 more the next time you play it."),
            ["under_a_cup"] = ("UNDER A CUP",
                "The Roadside Witchling put a cup over this card. One cup hides a hex that hurts you when played. "
                + "Leave all three cups unplayed and her law is broken."),
            ["eyed_by_the_frog"] = ("THE FROG'S FARE",
                "The Great Toll Frog wants this card. Pay its fare, or at the end of your turn it swallows it."),
            ["in_the_frogs_belly"] = ("SWALLOWED",
                "Swallowed by the Great Toll Frog. Deal it 25 in one turn and it spits this card back."),
            // The Seizure Procession's wax seal: play the card this turn, or the Lock Cart takes it.
            ["inventoried"] = ("WAX SEAL",
                "The Seizure Procession has sealed this card. Play it this turn, or the Lock Cart locks it away "
                + "for the fight."),
            // The Drawer of Infinite Returns wants this card: play it and it is fed to the drawer.
            ["drawer_demand"] = ("DEMANDED",
                "The Drawer demands this card. Play it and it goes into the drawer, which opens to double damage. "
                + "Keep it and you owe the Drawer 1 Overdue."),
            // Act II's one card mark (user, 2026-11-03: the act's marks were not visible): the next play does half.
            ["redacted"] = ("REDACTED",
                "Blacked out by the archive. Its next play does only half, then the mark is gone."),
            // The Catalogue of Unwise Names: an entry holds until the card is played.
            ["named_cheaper"] = ("NAMED: CHEAPER",
                "The Catalogue entered this card cheaper: it costs 1 less and Exhausts when played."),
            ["named_dearer"] = ("NAMED: DEARER",
                "The Catalogue entered this card dearer: it costs 1 more and stays in your hand until you play it."),
            // The archive's other marks (user, 2026-11-03: "mach erst die Markierungen sichtbar").
            ["misfiled"] = ("MISFILED",
                "Filed in the wrong place. When you draw it, it goes straight to your discard pile and you draw another card."),
            ["misfiled_sideways"] = ("SHELVED SIDEWAYS",
                "When you draw it, it goes back under your draw pile and you draw another card."),
            ["wrong_edition"] = ("WRONG EDITION",
                "It works as usual, but once played it becomes Misfiled."),
            ["referenced_certificate"] = ("CITED",
                "The Blank Death Certificate cited this card. Play it this turn, or you owe it 1 Overdue."),
            ["referenced_entry"] = ("CITED",
                "The Second-Person Entry cited this card from your discard pile. Its Requisition Slip brings it back "
                + "for 1 Energy; otherwise it is exhausted at the end of your turn."),
            ["referenced_alphabet"] = ("CITED",
                "The Fanged Alphabet cited this card. Play it this turn, or you owe it 1 Overdue."),
            ["referenced_citation"] = ("CITED",
                "The Orphan Citation cited this card. Play it, or a card of the same cost and type, this turn — or you owe it 1 Overdue."),
            ["remembered_volume"] = ("REMEMBERED",
                "The Mnemonic Chain remembers this card. When it comes back into your hand it is cited and costs 1 more."),
            ["referenced_chain"] = ("CITED BY THE CHAIN",
                "It costs 1 more. Play it and the Chain takes 8 damage; leave it unplayed and you owe the Chain 1 Overdue."),
            ["in_the_drawer"] = ("IN THE DRAWER",
                "Fed to the Drawer. It comes back to your hand when the Drawer dies."),
            ["sealed_by_the_warden"] = ("SEALED",
                "The Warden holds this card. Deal the Warden 20 damage in one turn and every sealed card comes back to your hand."),
            ["registered_elsewhere"] = ("REGISTERED ELSEWHERE",
                "It cannot be played until you have played another card this turn. Left unplayed, it becomes Misfiled."),
            ["borrowers_keeping"] = ("LENT OUT",
                "Lent away at the start of this fight. It comes back to your hand in round 2."),
            ["reservation"] = ("RESERVED",
                "Held in a reservation at the start of this fight. It comes back to your hand in round 3."),
            ["reserve_ingredient"] = ("IN RESERVE",
                "In the False-Bottom Pot, but not part of the recipe."),
            ["behind_the_desk"] = ("BEHIND THE DESK",
                "The Checkout Codex is holding this card. Your first card played hands it back."),
            ["eanna_claim"] = ("PROPERTY OF EANNA",
                "Inanna has entered this copy in the Eanna Ledger. Its first play each turn costs 1 Energy "
                + "less, and every use of it writes 1 Temple Due. Dedicating it settles 4."),
            // The Embalmer's linen: free to play, but it buries you a little.
            ["linen_wrapped"] = ("WRAPPED",
                "The Embalmer wrapped this card in linen. It costs 0, but playing it gives you 1 Entombed. "
                + "It stays wrapped until it is played."),
            // The Granary Thief's sack: the card is gone until the thief dies.
            ["in_the_sack"] = ("IN THE SACK",
                "The Granary Thief stole this card. Kill the thief and it comes back to your hand."),
            // Nanna-Sin's two stamps. The whole decision his fight asks — which action should return when the
            // count comes again — is made on the cards, so both of them have to be legible ON the card.
            ["moon_counted"] = ("COUNTED",
                "Nanna-Sin counted this copy. When the Lunar Count that took it comes round again, a free "
                + "copy of it is in your hand for that turn."),
            ["lunar_echo"] = ("LUNAR ECHO",
                "A copy the moon returned. It costs nothing this turn and is gone at the end of it — and "
                + "under the Full Moon it happens a second time at half strength. It cannot itself be "
                + "counted, and playing it does not take the count from a card that can."),
        };

    // A THIN CALLER. Everything about how a card LOOKS lives in CardVisuals.Face; this decides only what is
    // true of this card right now — what it is called, what it costs, whether it can be paid for, what has
    // been done to this copy — and hands that over.
    private Control CardBlockButton(ICombatView combat, CombatantState hero, CardInstance card, bool highlighted, Action onClick,
        bool chosenNotPlayed = false, float scale = 1f)
    {
        var definition = card.DefinitionId.value;
        // TWO SEPARATE REASONS A CARD CANNOT BE PLAYED, and the card face has to show both. The purse is one
        // the screen can work out for itself; a RULE that forbids the play is not — a decree that caps the
        // turn at four cards, or forbids a kind following its own kind, makes the fifth card genuinely
        // unavailable, and a card refused only when it is clicked is a rule the player was never shown.
        //
        // A card offered by a PROMPT ("which card goes into the pot?", "discard a card") is not being played, so
        // neither reason applies — and a dimmed face also loses its click. Player report 2026-10-04: at 0 Energy
        // the free first ingredient could not be chosen, because every card in hand was dimmed as unaffordable.
        // A price written on THIS copy (the Overseer's linen, Inanna's claim) is not in the definition the
        // purse is checked against; the engine's own play check already prices the copy, so it is trusted.
        // The engine prices the copy itself (CanAfford): a price written on it, Burdened, a False Signature's
        // discount, Held Energy — everything the printed cost leaves out (user, 2026-11-22).
        var delta = card.GetMarkCounter(RogueDeck.Core.Combat.StandardCombatIds.CardCostDeltaCounter);
        var affordable = chosenNotPlayed || (combat.CanAfford(card.Id) && combat.CanPlay(card.Id));
        var presentation = GameHost.Instance.Blueprint.Presentation.Cards.GetValueOrDefault(definition);
        var rules = RulesFor(definition, presentation);

        // WHAT HAS BEEN DONE TO THIS COPY, and not what kind of card it is. A per-instance mark is content's
        // way of making one copy of a card special — Inanna's claim is the first that the PLAYER is asked to
        // plan around, and a stamp that only the engine can see is a rule nobody was told. Anything not named
        // in CardMarks is a mark the player was never meant to read, and stays invisible.
        var marks = card.Marks
            .Where(mark => CardMarks.ContainsKey(mark.value))
            .Select(mark => CardMarks[mark.value])
            .ToList();

        // The stamp's hover carries the PRICE: the ring on the frame has room for a number and nothing else, so
        // what the number is denominated in is said there.
        var hidden = card.HasMark(new TagId("queried_by_the_oracle"));

        return CardVisuals.Face(
            new CardVisuals.CardFace(
                Id: definition,
                Title: CardName(definition),
                // A cost the Oracle has blacked out is the question itself; a price written on this copy is the
                // price the card is played at.
                Cost: hidden ? "?"
                    : delta != 0
                    ? string.Join("\u00b7", FullCosts(definition).DefaultIfEmpty(null).Select(c => System.Math.Max(0, (c?.Amount ?? 0) + delta).ToString()))
                    : CostBadge(definition),
                Rules: rules,
                Rarity: presentation?.Rarity,
                CostTip: hidden ? "" : CostLabel(definition),
                Dimmed: !affordable,
                Armed: highlighted,
                Marks: marks,
                Badge: FamilyBadge(definition),
                // The Bureaucrat: this card stamps today's next box if it is played now.
                Fits: !chosenNotPlayed && FitsNextBox(combat, definition)),
            onClick, scale);
    }

    private void OnCardChoiceClicked(RunPlayback play, IReadOnlyList<CardInstance> candidates, CardInstanceId id)
    {
        var driver = play.Seat!;
        if (driver.PendingCardChoiceCount == 1)
        {
            _selectedCards.Clear();
            driver.SupplyCardChoice([id]);
            return;
        }
        if (!_selectedCards.Remove(id.value) && _selectedCards.Count < driver.PendingCardChoiceCount)
            _selectedCards.Add(id.value);
        Rebuild();
    }

    private void OnOptionChoiceClicked(RunPlayback play, int index)
    {
        var driver = play.Seat!;
        if (driver.PendingOptionChoiceCount == 1)
        {
            _selectedOptions.Clear();
            driver.SupplyOptionChoice([index]);
            return;
        }
        if (!_selectedOptions.Remove(index) && _selectedOptions.Count < driver.PendingOptionChoiceCount)
            _selectedOptions.Add(index);
        Rebuild();
    }

    // Capture the opening draw MID-FLIGHT (cards fanning out of the deck), to eyeball the animation.
    private async System.Threading.Tasks.Task SmokeDraw()
    {
        var session = Session;
        for (var i = 0; i < 8 && Play?.Seat?.Current is null && session is not null; i++)
        {
            if (session.IsAwaitingNodeChoice) session.PickNode(session.PendingNodeChoices[0].Id.Value);
            else if (session.IsAwaitingInterlude) session.Continue();
            else break;
        }
        if (Play?.Seat?.Current is null || DisplayServer.GetName().Contains("headless"))
        {
            GetTree().Quit();
            return;
        }
        await ToSignal(GetTree().CreateTimer(0.34), SceneTreeTimer.SignalName.Timeout);
        GetViewport().GetTexture().GetImage().SavePng("user://smoke-draw.png");
        GD.Print("smoke: screenshot user://smoke-draw.png (mid-draw)");
        GetTree().Quit();
    }

    // Verify the targeting rule through the real click handler: a block card plays on click (no arm),
    // a damage card arms (waits for an enemy click).
    private void SmokeTarget()
    {
        var session = Session;
        for (var i = 0; i < 8 && Play?.Seat?.Current is null && session is not null; i++)
        {
            if (session.IsAwaitingNodeChoice)
                session.PickNode(session.PendingNodeChoices[0].Id.Value);
            else if (session.IsAwaitingInterlude)
                session.Continue();
            else
                break;
        }
        var combat = Play?.Seat?.Current;
        if (combat is null)
        {
            GD.Print("smoke-target: no fight reached");
            GetTree().Quit();
            return;
        }

        var block = combat.Hand.FirstOrDefault(c => c.DefinitionId.value.Contains("cower"));   // gain block → self
        var attack = combat.Hand.FirstOrDefault(c => c.DefinitionId.value.Contains("paper_cut")); // deal damage → target
        var handBefore = combat.Hand.Count;

        if (block is not null)
            OnCardClicked(block.Id); // should PLAY immediately (no arm)
        var afterBlock = Play?.Seat?.Current;
        GD.Print($"smoke-target: block played={afterBlock?.Hand.Count < handBefore} armed={_armedCard is not null}");

        if (attack is not null)
            OnCardClicked(attack.Id); // should ARM (wait for enemy)
        GD.Print($"smoke-target: attack armed={_armedCard is not null} played={Play?.Seat?.Current?.Hand.Count < (afterBlock?.Hand.Count ?? 0)}");
        GetTree().Quit();
    }

    // ⚠ THE FORMAT BUG, MEASURED RATHER THAN ASSUMED. The complaint was that a card in the hand changes
    // shape when it is clicked. A face is HANDED a size, but Godot clamps a Control's size UP to its combined
    // minimum — so any child that reports a minimum of its own (a wrapping Label is the classic one) can push
    // the card out of the frame it was given, and how far it pushes depends on the width it happened to be
    // measured at. Clicking calls Rebuild(), which measures everything again from scratch: same card, new
    // shape.
    //
    // This probe arms and disarms its way through a hand ten times and reports, per slot, the smallest and
    // largest that slot ever was. It arms the card DIRECTLY instead of going through OnCardClicked, because a
    // self-only card would be spent by a real click and the hand would change under the measurement — the
    // state on screen (armed → rebuilt → cancelled → rebuilt) is exactly the one a click produces. PASS is
    // one size per slot, ten clicks apart.
    // THE SHELF AT A HOSTILE COUNT. Four relics prove nothing: a strip that wraps is only tested by a run
    // that has won enough to fill it, and the Boss pool alone holds 69 — a five-act run really can wear that
    // many. So the probe puts them on rather than walking for them, because what is being measured is the
    // LAYOUT and not the drop rate, and a layout does not care how a relic was earned.
    //
    // It asks three things a screenshot cannot: does every tile sit inside the panel, does the shelf wrap
    // into rows instead of one column, and does the sidebar carry the overflow by scrolling rather than by
    // pushing the log off the screen.
    // THE REPORT AS A PLAYER ACTUALLY MAKES ONE: mid-fight, Esc, the button in the menu. The title-screen probe
    // (--smoke-bug) covers the window; this covers the two things only a run can prove — that Esc captures the
    // fight BEFORE the menu covers it, and that the diagnostics block knows which room, seed and fight this was.
    // Those act/seed/health lines are never executed by the title-screen path.
    private async System.Threading.Tasks.Task SmokeBugInRun()
    {
        var session = Session;
        var play = Play;
        for (var step = 0; step < 300 && session is not null && play is not null; step++)
        {
            if (play.Seat?.Current is { IsHeroTurn: true })
                break;
            if (session.IsAwaitingNodeChoice)
                session.PickNode((session.PendingNodeChoices.FirstOrDefault(n => n.HasTag(MapNodeTags.Combat))
                    ?? session.PendingNodeChoices[0]).Id.Value);
            else if (session.IsAwaitingInterlude)
                session.Continue();
            else if (session.IsAwaitingEntities)
                session.PickEntities([0]);
            else if (session.IsAwaitingChoice)
                session.Pick(session.PendingChoices[^1].Id);
            else if (play.Seat?.Current is { } combat)
                play.Seat.EndTurn();
            else
                break;
        }
        for (var i = 0; i < 4; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        // Esc through the REAL handler, so the capture happens where a player's keystroke makes it happen.
        var escape = new InputEventAction { Action = "ui_cancel", Pressed = true };
        _UnhandledInput(escape);
        for (var i = 0; i < 3; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GD.Print($"smoke-bug-run: menu open={GetNodeOrNull("SettingsOverlay") is not null}"
            + $" · screen remembered={BugReport.LastScreen is not null}");

        if (FindButton(GetNodeOrNull("SettingsOverlay"), "Report a bug") is not { } button)
        {
            GD.Print("smoke-bug-run: THE MENU HAS NO REPORT BUTTON");
            GetTree().Quit();
            return;
        }
        button.EmitSignal(BaseButton.SignalName.Pressed);
        for (var i = 0; i < 3; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        if (GetNodeOrNull(BugReportPanel.OverlayName)
                ?.FindChild(nameof(BugReportPanel), recursive: true, owned: false) is not BugReportPanel panel)
        {
            GD.Print("smoke-bug-run: the window did not open");
            GetTree().Quit();
            return;
        }
        panel.Fill("--smoke-bug-run probe: not a real report. (Sent from inside a fight to prove that "
            + "Esc captures the fight and that the diagnostics know the room.)");
        for (var i = 0; i < 3; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GetViewport().GetTexture().GetImage().SavePng("user://smoke-bug-run.png");
        await panel.Submit();
        GD.Print("smoke: screenshot user://smoke-bug-run.png");
        GetTree().Quit();
    }

    private static Button? FindButton(Godot.Node? root, string text)
    {
        if (root is null)
            return null;
        if (root is Button button && button.Text.Contains(text, StringComparison.Ordinal))
            return button;
        foreach (var child in root.GetChildren())
            if (FindButton(child, text) is { } found)
                return found;
        return null;
    }

    // LEAVING A RUN AND FINDING IT AGAIN. The button is one line of UI and the promise behind it is the whole
    // point: what is on disk when the player lands back on the title has to be the room they were standing in,
    // and the title has to offer it back.
    //
    // IT LEAVES MID-FIGHT, on purpose. That is when somebody actually has to stop playing, it is the case the
    // old save model could not take at all, and a save written between rooms is the easy half of the promise.
    // So this walks until a fight is under way and the hero is holding cards, and goes from there.
    //
    // This half presses the button and STOPS. The other half is Boot's: the probe is finished by the screen the
    // button leads to, which is the only way to check the landing without reporting from a node the scene
    // change has already freed.
    public static string? SmokeQuitLeftAt { get; private set; }
    public static int SmokeQuitVisited { get; private set; }
    public static bool SmokeQuitLeftMidFight { get; private set; }

    private async System.Threading.Tasks.Task SmokeSaveAndQuit()
    {
        for (var step = 0; step < 400; step++)
        {
            var session = Session;
            var play = Play;
            if (session is null || play is null)
                break;
            if (play.Seat?.Current is { IsHeroTurn: true })
                break;
            if (session.IsAwaitingNodeChoice)
                session.PickNode(session.PendingNodeChoices[0].Id.Value);
            else if (session.IsAwaitingInterlude)
                session.Continue();
            else if (session.IsAwaitingEntities)
                session.PickEntities([0]);
            else if (session.IsAwaitingChoice)
                session.Pick(session.PendingChoices[^1].Id);
            else if (play.Seat?.Current is not null)
                play.Seat.EndTurn();
            // Nothing pending is not the same as nothing happening: the session settles between frames, so a
            // loop that broke here walked exactly one room and called it a walk.
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        for (var i = 0; i < 4; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        // Esc through the REAL handler, so the menu is the one a keystroke builds.
        _UnhandledInput(new InputEventAction { Action = "ui_cancel", Pressed = true });
        for (var i = 0; i < 3; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        if (FindButton(GetNodeOrNull("SettingsOverlay"), "Save and quit") is not { } button)
        {
            GD.Print("smoke-quit: THE ESCAPE MENU HAS NO SAVE-AND-QUIT BUTTON");
            GetTree().Quit(1);
            return;
        }

        // A picture of the menu the player actually sees, when there is a window to take it from. What this
        // button has to get right is not arithmetic — it is whether the wording reads as safe.
        if (!DisplayServer.GetName().Contains("headless"))
            GetViewport().GetTexture()?.GetImage()?.SavePng("user://smoke-quit.png");

        SmokeQuitLeftAt = Session?.Run.CurrentNodeId?.Value ?? "—";
        SmokeQuitVisited = Session?.Run.VisitedNodes.Count ?? 0;
        var fighting = Play?.Seat?.Current;
        SmokeQuitLeftMidFight = fighting is not null;
        GD.Print($"smoke-quit: leaving act {Session?.Run.ActNumber} at {SmokeQuitLeftAt} after "
            + $"{SmokeQuitVisited} room(s), "
            + (fighting is null ? "between rooms" : $"mid-fight on round {fighting.Round}"));
        button.EmitSignal(BaseButton.SignalName.Pressed);
    }

    // ★ THE THIRD HALF, and the one the player is standing in. Save-and-quit was proved by a save on disk, a
    // button offered and a room id that matched — three facts about the LEAVING, none about the coming back.
    // What the player does next is press Continue and look at the screen, so that is what this does: it reads
    // the room out of the RESUMED session and says which of `Rebuild`'s branches drew it, because "no error"
    // and "a screen worth looking at" are not the same sentence. The dead end is `Title("…")`: no error, no
    // question, no fight, not complete — a run that came back as nothing at all.
    private async System.Threading.Tasks.Task SmokeResumeLanding()
    {
        for (var i = 0; i < 6; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var session = Session;
        var play = Play;
        var here = session?.Run.CurrentNodeId?.Value;
        var node = here is null ? null : session!.Run.Map.Nodes.FirstOrDefault(n => n.Id.Value == here);
        var drew =
            play is null || session is null ? "no run active"
            : play.Error is { } hostError ? $"ERROR: {hostError}"
            : session.Error is { } runError ? $"RUN ERROR: {runError}"
            : session.IsAwaitingChoice ? "a question"
            : session.IsAwaitingEntities ? "an entity pick"
            : session.IsAwaitingNodeChoice ? "the room fork"
            : session.IsAwaitingInterlude ? "an interlude"
            : play.Seat?.Current is not null ? "the fight"
            : session.IsComplete ? "the end of the run"
            : "NOTHING — the bare \u201c\u2026\u201d screen";

        GD.Print($"smoke-quit: the resumed screen drew {drew}"
            + $" · room {here ?? "\u2014"} [{string.Join(" ", node?.Tags ?? [])}]"
            + $" · left mid-fight={SmokeQuitLeftMidFight}");
        if (!DisplayServer.GetName().Contains("headless"))
            GetViewport().GetTexture()?.GetImage()?.SavePng("user://smoke-quit-resumed.png");

        var landed = play?.Error is null && session?.Error is null
            && (session?.IsAwaitingChoice == true || session?.IsAwaitingEntities == true
                || session?.IsAwaitingNodeChoice == true || play?.Seat?.Current is not null
                || session?.IsComplete == true);
        GD.Print(landed && Boot.ResumeVerdict
            ? "smoke-quit: save, quit, and carry on — the run came back to a screen that can be played"
            : "smoke-quit: FAILED — the run did not come back to a screen that can be played");
        GetTree().Quit(landed && Boot.ResumeVerdict ? 0 : 1);
    }

    // `--smoke-relicsize [--shelf N] [--relic-scale S]`: the first fight with N relics worn over the hero, photographed,
    // to judge a relic tile size (and that the arena under it did not move).
    private async System.Threading.Tasks.Task SmokeRelicSize()
    {
        var combat = WalkToFirstFight();
        if (combat is null || Session is not { } session)
        {
            GD.Print("smoke-relicsize: no fight reached");
            GetTree().Quit(1);
            return;
        }
        var wanted = SimArg("--shelf", 12);
        // `--relic-ids a,b,c` names them; otherwise the document's first ones.
        var named = OS.GetCmdlineUserArgs().SkipWhile(a => a != "--relic-ids").Skip(1).FirstOrDefault()?.Split(',') ?? [];
        var pool = named.Length > 0 ? named : GameHost.Instance.Blueprint.Relics.Select(r => r.Id).ToArray();
        foreach (var id in pool.Where(id => session.Run.Relics.All(w => w.Id.Value != id)).Take(Math.Max(0, wanted - session.Run.Relics.Count)))
            session.Run.AddRelic(new RogueDeck.Run.RelicInstance(session.Run.Content.GetRelic(new RogueDeck.Run.RelicId(id))));
        Rebuild();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GD.Print($"smoke-relicsize: worn={session.Run.Relics.Count} tile={CombatRelicTile} steady first={_relicTiles.Keys.FirstOrDefault()}");
        await CaptureThenQuit($"smoke-relics-{RelicScale:0.0}.png");
    }

    private async System.Threading.Tasks.Task SmokeShelf()
    {
        var wanted = SimArg("--shelf", 69);
        var session = Session;
        if (session is null)
        {
            GD.Print("smoke-shelf: no session");
            GetTree().Quit();
            return;
        }

        // One from every pool before a second from any of them, so all six frames are on the shelf however
        // small the count is — a probe that filled the strip with 69 boss relics would look right and prove
        // only that one frame works.
        var presentation = GameHost.Instance.Blueprint.Presentation.Relics;
        var byPool = GameHost.Instance.Blueprint.Relics
            .GroupBy(r => presentation.GetValueOrDefault(r.Id)?.Frame ?? "normal", StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.ToList())
            .ToList();
        var worn = new List<string>();
        for (var round = 0; worn.Count < wanted; round++)
        {
            var got = false;
            foreach (var pool in byPool.Where(pool => round < pool.Count))
            {
                if (worn.Count >= wanted) break;
                worn.Add(pool[round].Id);
                got = true;
            }
            if (!got) break;   // the document has fewer relics than the count asked for
        }
        foreach (var id in worn)
            session.Run.AddRelic(new RogueDeck.Run.RelicInstance(
                session.Run.Content.GetRelic(new RogueDeck.Run.RelicId(id))));
        // A relic can be switched off mid-run, and "(off)" has to survive the move from a list to a shelf.
        var off = 0;
        for (var i = 6; i < session.Run.Relics.Count; i += 7, off++)
            session.Run.Relics[i].SetEnabled(false);

        Rebuild();
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        var shelf = FindShelf(this);
        var tiles = shelf is null ? [] : shelf.GetChildren().OfType<Control>().ToList();
        var rows = tiles.Select(t => Mathf.RoundToInt(t.Position.Y)).Distinct().Count();
        var perRow = rows > 0 ? tiles.Count / rows : 0;
        var panel = shelf?.GetParent() as Control;
        var right = tiles.Count > 0 ? tiles.Max(t => t.GlobalPosition.X + t.Size.X) : -1;
        var limit = panel is not null ? panel.GlobalPosition.X + panel.Size.X : GetViewportRect().Size.X;
        var scroll = FindScroll(this);
        var viewport = scroll?.Size.Y ?? 0;
        var content = scroll?.GetVScrollBar()?.MaxValue ?? 0;

        GD.Print($"smoke-shelf: worn={session.Run.Relics.Count} (asked {wanted}, {off} switched off) "
            + $"tiles={tiles.Count} rows={rows} ~{perRow}/row "
            + $"right={right:0}/{limit:0} outside={(right > limit + 1 ? "YES" : "no")} "
            + $"content={content:0} viewport={viewport:0} scrolls={(content > viewport + 1 ? "yes" : "no")} "
            + $"error={Session?.Error ?? "none"}");
        if (tiles.Count > 0)
            GD.Print($"  tile={tiles[0].Size.X:0}x{tiles[0].Size.Y:0} pools=" + string.Join(" ", byPool
                .Select(pool => $"{presentation.GetValueOrDefault(pool[0].Id)?.Frame}:{pool.Count}")));
        // WHAT THE HOVER ACTUALLY SAYS, read back out of the live tree. A headless run cannot hover, and
        // "the tooltip was set" is not "the tooltip says the name and the rules" — so one is printed whole.
        if (tiles.FirstOrDefault(t => !string.IsNullOrEmpty(t.TooltipText)) is { } sample)
            GD.Print($"  hover ⟨{sample.TooltipText.Replace("\n", " ⏎ ")}⟩");
        var columns = (shelf as GridContainer)?.Columns ?? 0;
        if (rows <= 1 && columns > 0 && tiles.Count > columns)
            GD.Print("  ⚠ ONE ROW — the shelf is not wrapping");
        if (perRow <= 1 && tiles.Count > 1)
            GD.Print("  ⚠ ONE COLUMN — the shelf was handed its minimum width, not the panel's");

        ReportTooltips("shelf");
        // `--inventory`: the same relics in the inventory's relic tab, where they are rows with their rules.
        if (OS.GetCmdlineUserArgs().Contains("--inventory"))
        {
            OpenInventory(InventoryTab.Relics);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await CaptureThenQuit("smoke-inventory.png");
            return;
        }
        await CaptureThenQuit("smoke-shelf.png");
    }

    private static Container? FindShelf(Godot.Node node)
    {
        if (node is GridContainer { Name: var name } grid && name == RelicGridName) return grid;
        foreach (var child in node.GetChildren())
            if (FindShelf(child) is { } found)
                return found;
        return null;
    }

    private static ScrollContainer? FindScroll(Godot.Node node)
    {
        if (node is ScrollContainer scroll && FindShelf(scroll) is not null) return scroll;
        foreach (var child in node.GetChildren())
            if (FindScroll(child) is { } found) return found;
        return null;
    }

    private async System.Threading.Tasks.Task SmokeFormat()
    {
        var session = Session;
        for (var i = 0; i < 8 && Play?.Seat?.Current is null && session is not null; i++)
        {
            if (session.IsAwaitingNodeChoice) session.PickNode(session.PendingNodeChoices[0].Id.Value);
            else if (session.IsAwaitingInterlude) session.Continue();
            else break;
        }
        if (Play?.Seat?.Current is not { } combat)
        {
            GD.Print("smoke-format: no fight reached");
            GetTree().Quit();
            return;
        }

        var names = combat.Hand.Select(c => CardName(c.DefinitionId.value)).ToList();
        var low = new List<Vector2>();
        var high = new List<Vector2>();

        async System.Threading.Tasks.Task Settle()
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        void Measure()
        {
            for (var i = 0; i < _handFaces.Count; i++)
            {
                var size = _handFaces[i].Size;
                while (low.Count <= i) { low.Add(size); high.Add(size); }
                low[i] = new Vector2(Math.Min(low[i].X, size.X), Math.Min(low[i].Y, size.Y));
                high[i] = new Vector2(Math.Max(high[i].X, size.X), Math.Max(high[i].Y, size.Y));
            }
        }

        await Settle();
        Measure();
        for (var click = 0; click < 10 && _handFaces.Count > 0; click++)
        {
            var hand = Play?.Seat?.Current?.Hand.ToList() ?? [];
            if (hand.Count == 0) break;
            _armedCard = hand[click % hand.Count].Id;
            Rebuild();
            await Settle();
            Measure();
            _armedCard = null;
            Rebuild();
            await Settle();
            Measure();
        }

        // TWO separate ways a card can be the wrong shape, and the first one is the loud one: a slot that is
        // never the size it was handed. A card 24 px wider than its slot overlaps the neighbour it was placed
        // 12 px clear of, and a card whose title wraps to two lines is taller than the card beside it and
        // hangs out of the hand row into whatever is under it. Drift across clicks is the second.
        var asked = new Vector2(HandW, HandH); // the hand is drawn at HandScale since 2026-10-26
        var wrong = 0;
        for (var i = 0; i < low.Count; i++)
        {
            var steady = low[i].IsEqualApprox(high[i]);
            var right = steady && low[i].IsEqualApprox(asked);
            if (!right) wrong++;
            GD.Print($"smoke-format: slot {i} \"{(i < names.Count ? names[i] : "?")}\" "
                + $"w {low[i].X:0.#}-{high[i].X:0.#} h {low[i].Y:0.#}-{high[i].Y:0.#} "
                + (right ? "ok" : steady ? "WRONG SIZE" : "DRIFTS"));
        }
        GD.Print($"smoke-format: {low.Count} slots, asked for {asked.X:0}x{asked.Y:0}, "
            + $"{wrong} off over 10 clicks — {(wrong == 0 ? "PASS" : "FAIL")}");
        await CaptureThenQuit("smoke-format.png");
    }

    // Click a card. A self-only card (gain block, draw, self-buff) plays immediately — no enemy target
    // needed. A card that aims at an enemy arms for a target click (click an enemy to play, or the card
    // again to cancel).
    private void OnCardClicked(CardInstanceId cardId)
    {
        var combat = Play?.Seat?.Current;
        var definition = combat?.Hand.FirstOrDefault(c => c.Id.value == cardId.value)?.DefinitionId.value;

        if (definition is not null && !NeedsTarget(definition))
        {
            _armedCard = cardId;
            PlayArmedCardAt(null); // source/self card: the engine ignores the (default) target
            return;
        }
        if (_armedCard is { } armed && armed.value == cardId.value)
        {
            _armedCard = null; // clicking the armed card again cancels
            Rebuild();
            return;
        }
        _armedCard = cardId;
        Rebuild();
    }

    // Does the card require the player to choose an enemy? (Only cards that aim at "eventTarget".) Unknown
    // (e.g. a composed card) defaults to needing one, so a damage card is never silently misfired.
    private bool NeedsTarget(string definitionId) =>
        Play is { } play && play.CardNeedsTarget.TryGetValue(definitionId, out var needs) ? needs : true;

    private void PlayArmedCardAt(CombatantId? target)
    {
        var driver = Play?.Seat;
        var combat = driver?.Current;
        if (driver is null || combat is null || _armedCard is not { } armed)
            return;
        _armedCard = null;
        target ??= combat.State.Combatants
            .FirstOrDefault(c => c.Id != combat.HeroId && c.IsAlive && c.TeamId == StandardCombatIds.EnemyTeam)?.Id;
        driver.PlayCard(armed, target);
        SurfaceNewProblems();
    }

    // Rejected plays are recorded as step problems, not thrown — surface newly-appeared ones as a toast.
    private void SurfaceNewProblems()
    {
        var steps = Play?.Seat?.Current?.Steps;
        if (steps is null)
        {
            _seenProblems = 0;
            return;
        }
        var problems = steps.Where(s => s.HasProblems).SelectMany(s => s.Problems).ToList();
        if (problems.Count > _seenProblems)
            Toast(problems[^1]);
        _seenProblems = problems.Count;
    }

    // ── sidebar + widgets ────────────────────────────────────────────────────────

    // THE HUD (user, 2026-09-28). The full-width bar across the top said everything twice — health beside the
    // hero, the deck beside the piles, the seed nobody needs mid-fight — and cost the arena its height. What is
    // left is what has no other home: the gold, the health BETWEEN rooms (there is no hero on the map to wear
    // it), and the way into the inventory. Relics stand over the hero in a fight and in the inventory outside
    // one; the seed is in the pause menu; the log is under the hand.
    private void RenderHud(InteractiveRunSession session)
    {
        var run = session.Run;
        var inFight = _combatRoot.Visible;

        if (!inFight)
        {
            var health = new CenterContainer();
            health.AddChild(RunHealthBar(run, 150));
            _hud.AddChild(health);
        }

        foreach (var (resource, amount) in run.Resources.OrderBy(r => r.Key.Value, StringComparer.Ordinal))
            _hud.AddChild(new Label
            {
                Text = $"{Play?.ResourceNames.GetValueOrDefault(resource.Value) ?? Humanized(resource.Value)}: {amount}",
                VerticalAlignment = VerticalAlignment.Center,
            });

        if (ReclaimedBloodLine(run) is { } blood)
            _hud.AddChild(blood);

        // In a fight the inventory is a button under the hand; between rooms there is no hand, so it is here.
        if (inFight)
            return;
        var inventory = new Button
        {
            Text = "Inventory",
            Flat = true,
            TooltipText = $"Relics, cards and consumables. ({Controls.KeyName(Controls.Inventory)})",
        };
        inventory.Pressed += ToggleInventory;
        _hud.AddChild(inventory);
    }

    // Wê's Reclaimed Blood (bnb-content We/WeRelics): the Surplus his fights banked, 10 drops to one, and the
    // threshold of the next Aspect, both run counters the content keeps. Shown only while he holds the relic.
    private static Label? ReclaimedBloodLine(RunState run)
    {
        if (!run.Relics.Any(r => r.Id.Value == "we_relic_reclaimed_blood"))
            return null;
        string Blood(int drops) => $"{drops / 10}.{drops % 10}";
        var drops = run.GetCounter(new RunCounterId("we_blood_drops"));
        var next = run.GetCounter(new RunCounterId("we_next_aspect"));
        var aspects = run.GetCounter(new RunCounterId("we_aspect"));
        return new Label
        {
            Text = $"Reclaimed Blood: {Blood(drops)}" + (next > 0 ? $" / {Blood(next)}" : ""),
            VerticalAlignment = VerticalAlignment.Center,
            TooltipText = next > 0
                ? $"Surplus left after a fight is banked here (10 Surplus = 1). At {Blood(next)} you take your next Aspect."
                : aspects >= 3 ? "All three Aspects taken." : "Surplus left after a fight is banked here (10 Surplus = 1).",
        };
    }

    private const int BarTileSize = 24;
    private const string RelicGridName = "RelicGrid";

    private static CenterContainer Centered(Control child)
    {
        var holder = new CenterContainer();
        holder.AddChild(child);
        return holder;
    }

    private void ToggleLog() => _logPanel.Visible = !_logPanel.Visible;

    // THE RELICS AS A GRID OF SMALL TILES, `perRow` to a row and then the next — the same tile the archive and
    // the shop draw, at whatever size the place asks for. Hover is the relic's rules through the glossary.
    private static GridContainer RelicStrip(RunState run, float size, int perRow)
    {
        var grid = new GridContainer { Name = RelicGridName, Columns = Math.Max(1, Math.Min(perRow, run.Relics.Count)) };
        grid.AddThemeConstantOverride("h_separation", 3);
        grid.AddThemeConstantOverride("v_separation", 3);
        foreach (var relic in run.Relics)
            grid.AddChild(RelicTile(relic, size));
        return grid;
    }

    private static Control RelicTile(RelicInstance relic, float size)
    {
        var look = GameHost.Instance.Blueprint.Presentation.Relics.GetValueOrDefault(relic.Id.Value);
        return CardVisuals.Tile(new CardVisuals.RelicFace(
            Id: relic.Id.Value,
            Title: relic.Definition.DisplayName,
            // The pool the relic was won from: the visual canon gives every pool its own frame, so the shelf is
            // read by rank before a single object on it is recognised.
            Pool: look?.Frame,
            Tooltip: $"{relic.Definition.DisplayName}{(relic.Enabled ? "" : " (off)")}\n"
                + Glossary.Explain(look?.FlavorText),
            Off: !relic.Enabled), size);
    }

    private void Title(string text, Color? color = null)
    {
        var label = new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart };
        label.AddThemeFontSizeOverride("font_size", 22);
        if (color is { } c)
            label.AddThemeColorOverride("font_color", c);
        _main.AddChild(label);
    }

    private void Muted(string text) => _main.AddChild(MutedLabel(text));

    // THE SHELF ITSELF. An HFlowContainer is the one container that fills a row and then starts another, so
    // the strip grows downwards as relics are won and never sideways off the panel — and the sidebar already
    // scrolls, so sixty-nine of them cost a scroll and not a layout.
    //
    // ⚠ A SCROLLCONTAINER HANDS ITS CHILD A MINIMUM, NOT A WIDTH — and a wrapping container's minimum width
    // is ONE tile, so inside a scroll that may scroll sideways this shelf would have come out as a single
    // column sixty-nine squares tall. The sidebar's horizontal scrolling is switched off where it is built,
    // which is what makes the ScrollContainer stretch the shelf to the panel and lets it wrap. Third door
    // into the same trap as D1's card minimum and D3's one-letter-per-line relic name: only a container's
    // own rules decide what its children get.
    private static HFlowContainer Shelf()
    {
        var shelf = new HFlowContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        shelf.AddThemeConstantOverride("h_separation", 4);
        shelf.AddThemeConstantOverride("v_separation", 4);
        return shelf;
    }

    private static Label MutedLabel(string text)
    {
        var label = new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart };
        label.AddThemeColorOverride("font_color", MoonvineTheme.TextMuted);
        return label;
    }

    private Button AddButton(string text, Action onPressed)
    {
        var button = new Button { Text = text };
        button.Pressed += () => onPressed();
        _main.AddChild(button);
        return button;
    }

    // A passing word — a run saved, a rule that refused a play. It was a bare line of amber text laid straight
    // over whatever happened to be beneath it, which on a hand of cards is a sentence written across a card.
    // It gets a ground of its own, and it fades out rather than vanishing: a message that disappears between
    // two frames is one the player is never sure they saw.
    private void Toast(string message)
    {
        var plate = new PanelContainer { MouseFilter = MouseFilterEnum.Ignore };
        plate.AddThemeStyleboxOverride("panel", MoonvineTheme.Panel(MoonvineTheme.BgRaised, MoonvineTheme.Signal));
        var label = new Label { Text = message, HorizontalAlignment = HorizontalAlignment.Center };
        label.AddThemeColorOverride("font_color", MoonvineTheme.Signal);
        plate.AddChild(label);

        // CenterBottom anchors a control by its top-left to the middle of the bottom edge, so a plate as wide
        // as its words hangs off to the right of centre unless it is pulled back by half of itself. The bare
        // Label had the same fault and nobody saw it, because a line of text with no ground has no edge to be
        // wrong about.
        plate.SetAnchorsPreset(LayoutPreset.CenterBottom);
        AddChild(plate);
        // ⚠ ASK FOR THE MINIMUM, NOT THE SIZE. A control added this frame has not been laid out yet and its
        // Size is still zero, so a plate centred on Size.X is not centred at all — it is exactly where the
        // un-centred bare Label used to be, and the bug would have looked like the fix.
        plate.Position -= new Vector2(plate.GetCombinedMinimumSize().X / 2, 56);

        var fade = CreateTween();
        fade.TweenInterval(2.2);
        fade.TweenProperty(plate, "modulate:a", 0.0f, 0.6);
        fade.TweenCallback(Callable.From(plate.QueueFree));
    }

    // ── ported display helpers (RunSessionView.razor) ────────────────────────────

    private string Name(CombatantState combatant, ICombatView combat) =>
        combat is PartyCombatSeatView && combatant.TeamId == StandardCombatIds.PlayerTeam
            ? HeroAtTheTable(combatant)
            : combatant.Id == combat.HeroId
            ? Play?.HeroName ?? "You"
            : Play!.EnemyNames.TryGetValue(combatant.Id.value, out var name) ? name
            // A body summoned mid-fight is in no roster: it is named after what it is (a False Door, a
            // Stone-Hauler), never after its engine id.
            : SummonedName(combatant);

    private static string SummonedName(CombatantState combatant)
    {
        var key = combatant.DisplayNameKey;
        if (!string.IsNullOrWhiteSpace(key) && !key.StartsWith("combatant.", StringComparison.Ordinal))
            return key;
        var id = combatant.DefinitionId.value;
        if (string.IsNullOrWhiteSpace(id))
            return combatant.Id.value;
        var words = id.Split('_', StringSplitOptions.RemoveEmptyEntries)
            .Select((w, i) => i > 0 && w is "of" or "the" or "a" ? w : char.ToUpperInvariant(w[0]) + w[1..]);
        return string.Join(' ', words);
    }

    // A hero of a party fight, as the table knows them: the player's name and the character they play.
    private string HeroAtTheTable(CombatantState hero)
    {
        var seat = hero.Id.value == "hero" ? 0
            : hero.Id.value.StartsWith("member#", StringComparison.Ordinal)
              && int.TryParse(hero.Id.value["member#".Length..], out var at) ? at : -1;
        var character = seat == 0 ? Play?.HeroName ?? "Hero" : hero.DisplayNameKey;
        var net = NetSession.Instance;
        return net.IsOnline && seat >= 0 && seat < net.Seats.Count
            ? $"{net.Seats[seat].Name} · {character}"
            : character;
    }


    private string CardName(string definitionId)
    {
        var play = Play!;
        if (play.CardNames.TryGetValue(definitionId, out var name))
            return name;
        if (definitionId.StartsWith("shred:", StringComparison.Ordinal))
            return string.Join(" + ", definitionId["shred:".Length..].Split('+')
                .Select(part => play.ShredNames.TryGetValue(part, out var partName) ? partName : part));
        return definitionId;
    }

    // What a card really costs, all pools counted. One definition, in the bot (R4).
    private IReadOnlyList<ResourceCost> FullCosts(string definitionId) => RunBot.FullCosts(Play!, definitionId);

    private string ResourceLabel(ResourceId id) =>
        id == StandardCombatIds.EnergyResource ? "⚡"
        : Play!.ResourceNames.TryGetValue(id.value, out var name) ? name + " "
        : id.value + " ";

    private string CostLabel(string definitionId)
    {
        var costs = FullCosts(definitionId);
        return costs.Count == 0
            ? "⚡0"
            : string.Join(" · ", costs.Select(c => $"{ResourceLabel(c.ResourceId)}{c.Amount}"));
    }

    // What goes IN THE RING on the card frame: the amount, and only the amount. The hole is 6.8 % of the
    // card's width — a glyph and a number do not both fit — so the ring says how much and the hover says of
    // what. Every card in the game is priced in energy today; if one ever is not, the amounts still line up
    // and the hover is where the difference is legible.
    private string CostBadge(string definitionId)
    {
        var costs = FullCosts(definitionId);
        return costs.Count == 0 ? "0" : string.Join("\u00b7", costs.Select(c => c.Amount.ToString()));
    }

    // ── what Act IV asks for ─────────────────────────────────────────────────────
    // ⚠⚠ ACT IV ASKS FOR A NUMBER, NOT FOR EFFORT. `Weighed X` means "spend EXACTLY X Energy this turn", and
    // the act's bodies punish by the DISTANCE from it. A greedy walker plays until the energy is gone, so it
    // misses every measure of every turn — the Flood-Mark Reader answers each miss with 1 Entombed, five of
    // those cost a whole turn, and the fight therefore could not be won by this probe at ANY health: 9999 HP
    // only made it die more slowly. That is not a balance fault; it is the act working exactly as designed
    // against a player who ignores it. So both walkers learn the one rule the act is built on, and no more.
    //
    // ★ AND IT IS A FILTER, NOT A BRANCH. Expressed as "end the turn when the measure is met" it would have
    // needed its own copy of each loop's end-of-turn bookkeeping — the turn counter, the fifty-play stop. As
    // "a card may only be played if its cost still fits inside the measure" it is one clause, and when
    // nothing fits any more the loops' own `card is null` path ends the turn exactly as it always did.
    private const string WeighedStatus = "weighed";

    // A record of every measure a walker stood in front of, so that "the walker learned the rule" is a number
    // and not a hope: what the turn was asked for, and what was in the pool to pay it with.
    private static readonly Dictionary<string, int> MeasureLog = new(StringComparer.Ordinal);

    private static void MeasureSeen(int required, int pool) =>
        MeasureLog[$"need {required} of {pool}"] = MeasureLog.GetValueOrDefault($"need {required} of {pool}") + 1;

    // What the measure actually came to when the turn ended. This is the number that says whether the walker
    // learned anything: "met" is an exact measure, anything else is the distance the act is about to read.
    private static void MeasureTaken(int required, int spent)
    {
        var key = spent == required ? "MET" : $"missed by {System.Math.Abs(spent - required)}";
        MeasureLog[key] = MeasureLog.GetValueOrDefault(key) + 1;
    }

    private static string MeasureReport() => MeasureLog.Count == 0
        ? "no measure was ever taken"
        : string.Join(" · ", MeasureLog.OrderByDescending(e => e.Value).Take(6).Select(e => $"{e.Key} x{e.Value}"));

    private static int Energy(CombatantState hero) =>
        hero.Resources.TryGetValue(StandardCombatIds.EnergyResource, out var pool) ? pool.Current : 0;

    // ⚠⚠ THE ENGINE ALREADY KNOWS WHAT THE TURN HAS SPENT, AND A PROBE THAT RE-DERIVES IT IS A SECOND TRUTH.
    // The first attempt tracked "energy at the start of the turn, minus energy now" in the walker itself, and
    // it was wrong whenever a turn ended without the walker ending it — a card that ends your turn, a stun
    // from Entombed — because then the mark was never refreshed and the distance was measured from a turn
    // that was already over. Measured: 8 turns "missed by 2" against a filter that CANNOT overshoot, which is
    // how a bookkeeping error announces itself. `Weighed` reads this same counter, so the walker reads it too.
    private static int Spent(ICombatView combat) =>
        combat.State.GetCardPlayTurnStats(combat.HeroId).ResourceSpentThisTurn;

    private static int Measure(CombatantState hero) =>
        hero.Statuses.Where(s => s.DefinitionId.value == WeighedStatus).Sum(s => s.Stacks);

    // ⚠ THE TAX IS PART OF THE MEASURE, AND THE ACT SAYS SO IN SO MANY WORDS. `Burdened X` makes every card
    // cost 1 more Energy, and the canon's own note reads: "the tax changes what the turn actually cost, so
    // paying it and hitting the measure are one decision, not two." A walker budgeting by the PRINTED cost
    // therefore overshoots by exactly one per card played — which is how a filter that cannot overshoot came
    // to report turns that missed by three.
    private const string BurdenedStatus = "burdened";

    private int EffectiveCost(CombatantState hero, string definitionId) =>
        EnergyCost(definitionId)
        + (hero.Statuses.Any(st => st.DefinitionId.value == BurdenedStatus) ? 1 : 0);

    private int EnergyCost(string definitionId) =>
        FullCosts(definitionId)
            .Where(cost => cost.ResourceId == StandardCombatIds.EnergyResource)
            .Sum(cost => cost.Amount);

    // Whether this copy can be paid for now: its live price (discounts, surcharges, a price on the copy) against
    // Energy and Held Energy — the engine's own answer, so the hand never greys out a card the engine would take.
    private bool CanAfford(CardInstance card) => Play?.Seat?.Current?.CanAfford(card.Id) ?? false;

    private string ResourcePoolsLine(CombatantState combatant)
    {
        var pools = combatant.Resources
            .OrderBy(p => p.Key == StandardCombatIds.EnergyResource ? 0 : 1)
            .ThenBy(p => p.Key.value, StringComparer.Ordinal)
            .Select(p => $"{ResourceLabel(p.Key).TrimEnd()} {p.Value.Current}{(p.Value.Max is { } max ? $"/{max}" : "")}");
        var line = string.Join(" · ", pools);
        return line.Length == 0 ? "—" : line;
    }

    private static int Block(CombatantState combatant) =>
        combatant.DefensivePools.TryGetValue(StandardCombatIds.BlockDefensivePool, out var pool) ? pool.Current : 0;

    // A long chip list gets its own scroll instead of making the whole column taller.
    //
    // By an Act-III boss the player can be wearing two dozen statuses, and a column as tall as its chip list
    // pushes everything below the arena off the screen — or, once the arena itself scrolls, pushes the ENEMY's
    // health bar and intent below the fold at round one, which is the same fault wearing a different hat.
    //
    // ⚠ IT USED TO BOUND BY A COUNT, AND A COUNT IS THE WRONG QUESTION. Eight chips was the trigger, and at
    // Nisaba — an Act V arena, 104 points of it spent on the divine rule — a body wearing FOUR was enough to
    // push the boss's telegraph 149 points below the fold. What matters is not how many chips there are but
    // how much room is left after the things that must be legible, so that is what is asked. Under two rows'
    // worth, the chips scroll in two rows: a column whose fixed parts do not fit is a fight the arena cannot
    // show, and the scroll is the honest way to say so.
    private static Control Bounded(Control chips, CombatantState combatant, int width, int room)
    {
        const int ChipRow = 26;
        const int Floor = ChipRow * 2;
        var rows = combatant.Statuses.Count(s => s.Visibility == StatusVisibility.Visible && !IsPhase(s));
        if (rows * ChipRow <= room)
            return chips;   // it fits in the room this column has; nothing to bound

        // ⚠ THE SCROLLBAR'S WIDTH IS ALWAYS KEPT (Reserve). Shown only when needed, it took its 8 points out of the
        // flow the moment the chips ran a row too tall; three chips that fit two rows across 200 needed three across
        // 192, the bar stayed, the flow got its width back, fit in two, the bar went — and Godot sorted that pair of
        // layouts until its message queue ran out (a Warrant Bailiff over an Apprentice, whose wand row is what made
        // the room short; --smoke-screens, 2026-10-20).
        var view = new ScrollContainer
        {
            CustomMinimumSize = new Vector2(width, Mathf.Max(Floor, room)),
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Reserve,
        };
        chips.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        view.AddChild(chips);
        return view;
    }

    private static int PhaseCount(CombatantState combatant) =>
        combatant.Statuses.Count(s => s.Visibility == StatusVisibility.Visible && IsPhase(s));

    // ACT V'S ONE SHARED RULE, and it is a UI rule (boss master §Act V §4): each god owns a prominent area
    // that always sits in the same place and says what reality currently means in its fight. Its words come
    // from the fight's own presentation (ActFive: `divineRuleTitle` + `divineRule`), so a frontend needs no
    // table of gods and an act that has none — every fight in Acts I–IV — simply shows no panel.
    private static Control? DivineRuleArea()
    {
        if (Session is not { } session || session.Run.CurrentNodeId is not { } id)
            return null;
        var node = session.Run.Map.Nodes.FirstOrDefault(n => n.Id.Value == id.Value);
        if (node?.Payload is not EncounterRef fight)
            return null;
        var extra = GameHost.Instance.Blueprint.Presentation.Encounters
            .GetValueOrDefault(fight.Id.Value)?.Extra;
        if (extra is null || extra.GetValueOrDefault("divineRule") is not { Length: > 0 } rule)
            return null;

        var title = extra.GetValueOrDefault("divineRuleTitle") ?? "The divine rule";

        // The panel carries the rule as its HOVER as well as in its body. A Label lets the pointer through,
        // so the heading is hovered as whatever is beneath it — this panel — and a player who reaches for the
        // title of the area gets the same sentence rather than nothing at all.
        var panel = new PanelContainer { TooltipText = $"{title} — {rule}" };
        // ★ A DECREE IS READ OFF STONE. This is the one band in a fight that is read ONCE, on entering the
        // room, and never changes while the fight runs — which is exactly what a plaque is for, and what
        // separates it from the telegraph under it that changes every turn.
        // ⚠ THE PLAQUE PAYS WHAT THE PANEL PAID, NOT A PIXEL MORE. D6 spent a whole pass winning back arena
        // height and left this band at 80 points; a material that quietly adds 4 to it is a material that
        // costs layout, which is the one thing D8 may not do. Same content margins as the panel it replaced.
        panel.AddThemeStyleboxOverride("panel", MoonvineTheme.JasperField(padH: 12, padV: 8));
        var pad = new MarginContainer();
        foreach (var side in new[] { "margin_left", "margin_right", "margin_top", "margin_bottom" })
            pad.AddThemeConstantOverride(side, 10);
        panel.AddChild(pad);

        var column = new VBoxContainer();
        column.AddThemeConstantOverride("separation", 2);
        pad.AddChild(column);

        var heading = new Label
        {
            Text = title,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        heading.AddThemeFontSizeOverride("font_size", 16);
        heading.AddThemeColorOverride("font_color", MoonvineTheme.AccentLight);
        column.AddChild(heading);

        var body = new Label
        {
            Text = rule,
            HorizontalAlignment = HorizontalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        body.AddThemeFontSizeOverride("font_size", 13);
        column.AddChild(body);

        // ★ THE LIVE LINE (Act V rework, 2026-11-05): what the rule says NOW, read off the god's own body — the
        // decree in force and the one announced, the moon's phase and the next. The document tags those statuses
        // `divine_now`; a god that carries none (most of them) shows the plaque alone.
        if (LiveRuleLine() is { Length: > 0 } live)
        {
            var now = new Label
            {
                Name = "DivineRuleNow",
                Text = live,
                HorizontalAlignment = HorizontalAlignment.Center,
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
            };
            now.AddThemeFontSizeOverride("font_size", 13);
            now.AddThemeColorOverride("font_color", MoonvineTheme.AccentLight);
            column.AddChild(now);
            panel.TooltipText += $"\n{live}";
        }
        return panel;
    }

    // "Now: No Wall Shall Rise Above Twenty · Next: The Fourth Work Shall Be the Last" — the names of the statuses
    // tagged `divine_now` on the enemies standing, in the order they are worn; null when there are none.
    private static string? LiveRuleLine()
    {
        if (Play?.Seat?.Current is not { } combat)
            return null;
        var looks = GameHost.Instance.Blueprint.Presentation.Statuses;
        var names = combat.State.Combatants
            .Where(c => c.Id != combat.HeroId && c.IsAlive)
            .SelectMany(c => c.Statuses)
            .Where(s => looks.GetValueOrDefault(s.DefinitionId.value)?.Tags.Contains("divine_now") == true)
            .Select(s => combat.Registry.TryGetStatus(s.DefinitionId, out var definition) && definition is not null
                && !string.IsNullOrWhiteSpace(definition.DisplayNameKey)
                    ? definition.DisplayNameKey
                    : Humanized(s.DefinitionId.value))
            .Distinct()
            .ToList();
        return names.Count == 0 ? null : string.Join("  ·  ", names);
    }

    // WHICH BOSS THIS IS NOW, over the top of what it is about to do.
    //
    // A phased boss rotates ONE intent list, so a slot keeps its Phase-I name for the whole fight: the Warden
    // still telegraphs "Inspect the Claim" while that slot means the Phase-II thing now. Read against a chip
    // filed after the stacks and the countdowns, that looks like a wrong label; read against a banner sitting
    // on the intent, it looks like the boss changing, which is what it is.
    //
    // WHICH statuses are phases is the document's word, not this frontend's guess: the presentation manifest
    // tags them. A game that tags none loses nothing — every status simply stays a chip, as before.
    // WHAT IT IS ABOUT TO DO — the one line on this screen a player reads every single turn, and until D6 it
    // was set in the same weight as the four lines around it. It is a PLATE now: a ground of its own and a
    // rail down its leading edge in the intent's colour, so what kind of turn is coming can be read from the
    // colour of a band before a word of it is read. That is the whole point of a telegraph.
    //
    // ⚠ THE RAIL IS ON THE LEFT AND NOTHING ELSE IS. A box outlined all the way round is a panel, and the
    // column is already made of panels; one edge reads as an accent instead of as another container.
    // `foreseen` is what the blow will really take (playtest feedback 2, A3): the telegraph's own number is the
    // AUTHORED one, and a measured 41 % of chips disagreed with the hit that followed — weakened, strengthened,
    // a "+2 per Complaint" rider already counted, or a move whose words name no damage at all. The plate prints
    // the played-out number and keeps the written one in the hover.
    private static Control IntentPlate(
        RogueDeck.Scenario.Authoring.ActionIntent intent, int ahead, int width, int? foreseen = null)
    {
        // AS FAR PAST THE FIRST AS THE PLAYER CAN SEE. The engine projects an enemy's next several actions for
        // a hero who has been granted the sight (the Article of Full Disclosure; Nanshe's Ration Tablet, which
        // shows all three days of a Distribution before the first). The extra days are a FORECAST and are
        // drawn as one — quiet ground, quiet rail, numbered — because the first line is the promise.
        var promise = ahead == 0;
        var colour = promise ? MoonvineTheme.IntentColor(intent.Kind) : MoonvineTheme.TextMuted;

        var plate = new PanelContainer
        {
            Name = "IntentPlate",
            MouseFilter = MouseFilterEnum.Pass, // the targeting overlay keeps the click
            // What it is about to do names things; hovering says what they are.
            TooltipText = Glossary.Explain(null, intent.Label),
        };
        var box = MoonvineTheme.Panel(
            promise ? MoonvineTheme.BgRaised : MoonvineTheme.BgPanelStrong, colour, radius: 4);
        box.BorderWidthTop = box.BorderWidthBottom = box.BorderWidthRight = 0;
        box.BorderWidthLeft = promise ? 3 : 2;
        box.ContentMarginLeft = 8;
        box.ContentMarginRight = box.ContentMarginTop = box.ContentMarginBottom = 5;
        plate.AddThemeStyleboxOverride("panel", box);

        var column = new VBoxContainer { MouseFilter = MouseFilterEnum.Pass };
        column.AddThemeConstantOverride("separation", 1);

        // TWO LINES, TWO JOBS (playtest 2026-09-26: "es sollte klar angeordnet sein, was der attack name ist und
        // was die attack wirkung"). The document writes every telegraph as "Name · effect, effect" — 1 027 of
        // them, all in that one shape. The NAME is the enemy's own words and says what kind of move it is; the
        // EFFECTS are the numbers that decide the turn, so they are drawn as chips the eye can count.
        var dot = intent.Label.IndexOf(" · ", StringComparison.Ordinal);
        var name = dot > 0 ? intent.Label[..dot] : intent.Label;
        var effects = dot > 0 ? intent.Label[(dot + 3)..] : "";

        var head = new Label
        {
            Text = promise ? name : $"then {new string('I', ahead + 1)} · {name}",
            HorizontalAlignment = HorizontalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            // ⚠ The plate is inside a column of a FIXED width and a Label's minimum is its longest word; without
            // a ceiling a body whose intent says "Reconsideration" widens every column in the arena.
            CustomMinimumSize = new Vector2(width - 34, 0),
        };
        head.AddThemeFontSizeOverride("font_size", promise ? 13 : 11);
        head.AddThemeColorOverride("font_color", promise ? MoonvineTheme.TextSoft : MoonvineTheme.TextMuted);
        column.AddChild(head);

        var chips = new HFlowContainer { Alignment = FlowContainer.AlignmentMode.Center, MouseFilter = MouseFilterEnum.Pass };
        chips.AddThemeConstantOverride("h_separation", 6);
        chips.AddThemeConstantOverride("v_separation", 2);
        var parts = effects.Length == 0 ? new List<string>() : effects.Split(", ").Select(e => e.Trim()).ToList();
        if (foreseen is { } blow)
        {
            var written = parts.FirstOrDefault(p => System.Text.RegularExpressions.Regex.IsMatch(p, @"^\d+ dmg"));
            parts.RemoveAll(p => System.Text.RegularExpressions.Regex.IsMatch(p, @"^\d+ dmg"));
            if (blow > 0)
            {
                chips.AddChild(IntentChip($"⚔ {blow}", MoonvineTheme.Harm, promise,
                    $"Will hit you for {blow}, everything counted."
                        + (written is not null && !written.StartsWith($"{blow} dmg", StringComparison.Ordinal)
                            ? $" (Written: {written}.)" : ""),
                    bigNumber: true));
            }
            // A written blow that will not land (Act III trial 2026-11-07: the Queen Under the Hill sits out the
            // action after three kept turns, and her plate said only "Attack"): say so, with the written number.
            else if (written is not null)
                chips.AddChild(IntentChip("⚔ 0", MoonvineTheme.TextMuted, promise,
                    $"Will not hit you this turn, everything counted. (Written: {written}.)", bigNumber: true));
            var chipped = blow > 0 || written is not null;
            if (parts.Count == 0 && chipped)
                effects = "";
            else
                effects = string.Join(", ", parts);
            if (effects.Length == 0 && chipped)
            {
                column.AddChild(chips);
                plate.AddChild(column);
                return plate;
            }
        }
        if (effects.Length == 0)
            chips.AddChild(IntentChip(
                $"{RogueDeck.Scenario.Authoring.IntentDisplay.Glyph(intent.Kind)} "
                    + RogueDeck.Scenario.Authoring.IntentDisplay.KindWord(intent.Kind),
                colour, promise, null));
        else
            foreach (var effect in effects.Split(", "))
                chips.AddChild(EffectChip(effect.Trim(), promise ? null : MoonvineTheme.TextMuted, promise));
        column.AddChild(chips);

        plate.AddChild(column);
        return plate;
    }

    // One effect of a telegraph as a chip: "11 dmg" → ⚔ 11, "8 block" → Block 8, "heal 5" → ✚ 5, "Doubt +1" → Doubt +1.
    // A scaling rider ("+2 per Doubt (max +6)") stays in words after the number, smaller. Anything else is shown
    // as written — the chip never invents a meaning the document did not give it.
    private static Control EffectChip(string effect, Color? forecast, bool promise)
    {
        var m = System.Text.RegularExpressions.Regex.Match(effect, @"^(\d+) (dmg|block)(.*)$");
        if (m.Success)
        {
            var attack = m.Groups[2].Value == "dmg";
            var text = $"{(attack ? "⚔" : "Block")} {m.Groups[1].Value}";
            var rider = m.Groups[3].Value.Trim();
            return IntentChip(rider.Length > 0 ? $"{text}  {rider}" : text,
                forecast ?? (attack ? MoonvineTheme.Harm : MoonvineTheme.Steel), promise,
                attack ? $"Attacks for {m.Groups[1].Value} damage{(rider.Length > 0 ? $" ({rider})" : "")}."
                       : $"Gains {m.Groups[1].Value} Block{(rider.Length > 0 ? $" ({rider})" : "")}.",
                bigNumber: rider.Length == 0);
        }
        var heal = System.Text.RegularExpressions.Regex.Match(effect, @"^heal (\d+)$");
        if (heal.Success)
            return IntentChip($"✚ {heal.Groups[1].Value}", forecast ?? MoonvineTheme.Steel, promise,
                $"Heals {heal.Groups[1].Value} HP.", bigNumber: true);
        return IntentChip(effect, forecast ?? MoonvineTheme.Arcane, promise, Glossary.Explain(null, effect));
    }

    private static Control IntentChip(string text, Color colour, bool promise, string? tooltip, bool bigNumber = false)
    {
        var label = new Label
        {
            Text = text,
            MouseFilter = MouseFilterEnum.Pass,
            TooltipText = tooltip ?? "",
        };
        label.AddThemeFontSizeOverride("font_size", promise ? (bigNumber ? 19 : 14) : 12);
        label.AddThemeColorOverride("font_color", colour);
        return label;
    }

    private static Control? PhaseBanner(ICombatView combat, CombatantState combatant)
    {
        var registry = combat.State.DefinitionRegistry;
        var phases = combatant.Statuses
            .Where(status => status.Visibility == StatusVisibility.Visible && IsPhase(status))
            .ToList();
        if (phases.Count == 0)
            return null;

        var column = new VBoxContainer();
        column.AddThemeConstantOverride("separation", 2);
        foreach (var status in phases)
        {
            StatusDefinition? definition = null;
            registry?.TryGetStatus(status.DefinitionId, out definition);
            var label = new Label
            {
                Text = $"▸ {StatusText(status, definition)}",
                HorizontalAlignment = HorizontalAlignment.Center,
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                MouseFilter = Control.MouseFilterEnum.Pass, // the targeting overlay keeps the click
                TooltipText = Glossary.Explain(StatusTooltip(status, definition), definition?.DescriptionKey),
            };
            label.AddThemeFontSizeOverride("font_size", 15);
            label.AddThemeColorOverride("font_color", MoonvineTheme.AccentLight);
            column.AddChild(label);
        }
        return column;
    }

    // The document's word on whether a status is a phase. Unknown ids are not phases — a status with no
    // presentation entry is an ordinary chip, which is what every status was before this existed.
    private static bool IsPhase(StatusInstance status) =>
        GameHost.Instance.Blueprint.Presentation.Statuses
            .GetValueOrDefault(status.DefinitionId.value)?.Tags.Contains("phase") == true;

    // What a combatant is CARRYING, one chip per status. Everything a fight in this game turns on lives here —
    // an Act-II boss is built out of visible state (Authority, Custody, the seals, the filed hours), so a chip
    // says the status's authored NAME, not the id it is stored under, and its rules text on hover.
    //
    // The definitions come from the live fight's registry, which knows the engine's own statuses as well as the
    // game's. A status the registry cannot resolve falls back to a readable form of its id rather than to
    // nothing: an unnamed status is a content gap, not a reason to hide state from the player.
    // WHICH STATUSES ARE A FIGHT'S OWN RULES. A status an elite or a boss carries is its mechanic when the game
    // nowhere else speaks of it: no card names it and the compendium does not explain it as a common term. Doubt,
    // Strength and Paperwork are the vocabulary of every fight; "The Keys" is this one's.
    private static HashSet<string>? _commonStatuses;

    // A character's standing tag or the engine's bookkeeping (the content's `log_only` tag): the fight's log tells
    // what it did, and no body carries a chip for it (playtest 3, B4/B5).
    private static bool IsLogOnly(string status) =>
        GameHost.Instance.Blueprint.Presentation.Statuses.GetValueOrDefault(status)?.Tags.Contains("log_only") == true;

    // WHAT AN EVENT LEFT ON YOU (user, 2026-11-20: "viele event effekte die auf dem charakter liegen gehen total
    // unter"). The content tags them (`event_marker`); they are drawn as one block of their own under the hero, one
    // line each with its plain one-line rule on hover, instead of as chips lost among the fight's own. (The rule
    // written out under each name did not fit the hero's column: two markers already ran out of it.)
    private static bool IsEventMarker(string status) =>
        GameHost.Instance.Blueprint.Presentation.Statuses.GetValueOrDefault(status)?.Tags.Contains("event_marker") == true;

    private Control EventBlock(ICombatView combat, CombatantState owner, IReadOnlyList<StatusInstance> markers)
    {
        var registry = combat.State.DefinitionRegistry;
        var plate = new PanelContainer { MouseFilter = MouseFilterEnum.Pass, Name = "EventMarkers" };
        var box = MoonvineTheme.Panel(MoonvineTheme.BgRaised, MoonvineTheme.Accent, radius: 5);
        box.BorderWidthTop = box.BorderWidthBottom = box.BorderWidthRight = 1;
        box.BorderWidthLeft = 4;
        box.ContentMarginLeft = 8;
        box.ContentMarginRight = 6;
        box.ContentMarginTop = box.ContentMarginBottom = 3;
        plate.AddThemeStyleboxOverride("panel", box);
        var lines = new VBoxContainer { MouseFilter = MouseFilterEnum.Pass };
        lines.AddThemeConstantOverride("separation", 2);
        var head = new Label { Text = "FROM EVENTS", MouseFilter = MouseFilterEnum.Pass };
        head.AddThemeFontSizeOverride("font_size", 9);
        head.AddThemeColorOverride("font_color", MoonvineTheme.Accent);
        lines.AddChild(head);
        foreach (var status in markers)
        {
            StatusDefinition? definition = null;
            registry?.TryGetStatus(status.DefinitionId, out definition);
            var hover = Glossary.Explain(StatusTooltip(status, definition), definition?.DescriptionKey);
            var (name, magnitude) = StatusParts(status, definition, owner);
            var title = new Label
            {
                Text = magnitude.Length > 0 && magnitude != "1" ? $"{name} {magnitude}" : name,
                MouseFilter = MouseFilterEnum.Pass,
                TooltipText = hover,
            };
            title.AddThemeFontSizeOverride("font_size", 12);
            title.AddThemeColorOverride("font_color", MoonvineTheme.Text);
            title.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            lines.AddChild(title);
            var key = $"{owner.Id.value}/{status.DefinitionId.value}";
            var now = StatusText(status, definition);
            if (_chipsSeen.TryGetValue(key, out var before) ? before != now : _chipsSeenAny)
                Flare(plate);
            _chipsNow[key] = now;
        }
        plate.AddChild(lines);
        return plate;
    }

    private static bool IsMechanic(StatusInstance status, StatusDefinition? definition)
    {
        if (_commonStatuses is null)
        {
            var blueprint = GameHost.Instance.Blueprint;
            var cardText = string.Join(" ", blueprint.Presentation.Cards.Values.Select(c => c.FlavorText ?? ""));
            var extra = blueprint.Presentation.Game?.Extra ?? new Dictionary<string, string>();
            _commonStatuses = blueprint.Statuses
                .Where(s => extra.ContainsKey($"compendium:{s.Id}")
                    || (s.NameKey is { Length: > 0 } name
                        && System.Text.RegularExpressions.Regex.IsMatch(cardText, $@"\b{System.Text.RegularExpressions.Regex.Escape(name)}\b")))
                .Select(s => s.Id)
                .ToHashSet(StringComparer.Ordinal);
        }
        return status.Visibility == StatusVisibility.Visible && !IsPhase(status)
            && !_commonStatuses.Contains(status.DefinitionId.value)
            && !string.IsNullOrWhiteSpace(definition?.DescriptionKey);
    }

    private static bool IsEliteOrBoss(CombatantState combatant) =>
        GameHost.Instance.Blueprint.Presentation.Enemies.GetValueOrDefault(combatant.DefinitionId.value)?.Frame
            is "elite" or "boss";

    // What gets a plate in the middle of the room, decided ONCE per drawing, before any column is built — so a
    // status on a plate is never also a chip under a body. The enemies' mechanics (an elite's or a boss's), and
    // the hero's own when an elite or a boss put them there: "Order: Pay the Fee" is the demand the whole turn
    // is about. Only when there is a middle to put them in (two enemies or fewer).
    private readonly List<(CombatantState Owner, StatusInstance Status, StatusDefinition Definition)> _ruled = [];
    private static HashSet<string>? _everyFightStatuses;

    // WHICH STATUSES ARE THIS FIGHT'S RULES: an elite's or a boss's own mechanics. They used to stand as a wall of
    // text in the middle of the room, with whatever the hero was carrying beside them — which pushed a two-body
    // elite into a column and read as a rulebook (playtest 3, B6). Now each is a badge on the body it belongs to,
    // its name and count on the badge and its rule on hover; a hero's own effects are never a fight's rule.
    private void DecideRules(ICombatView combat, CombatantState hero, IReadOnlyList<CombatantState> enemies)
    {
        _ruled.Clear();
        var worn = Session?.Run.Relics.Select(r => r.Id.Value).ToHashSet(StringComparer.Ordinal) ?? [];
        var registry = combat.State.DefinitionRegistry;
        foreach (var owner in enemies.Where(e => e.IsAlive && IsEliteOrBoss(e)))
            foreach (var status in owner.Statuses)
            {
                StatusDefinition? definition = null;
                registry?.TryGetStatus(status.DefinitionId, out definition);
                if (!IsMechanic(status, definition) || OfAWornRelic(status.DefinitionId.value, worn)
                    || IsLogOnly(status.DefinitionId.value))
                    continue;
                _ruled.Add((owner, status, definition!));
            }
    }

    private bool OnAPlate(CombatantState owner, StatusInstance status) =>
        _ruled.Any(r => r.Owner.Id == owner.Id && r.Status.DefinitionId == status.DefinitionId);

    private Control RuleBadge(ICombatView combat, CombatantState owner, StatusInstance status, StatusDefinition definition)
    {
        var plate = new PanelContainer
        {
            MouseFilter = MouseFilterEnum.Pass,
            TooltipText = Glossary.Explain(definition.DescriptionKey),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        var box = MoonvineTheme.Panel(MoonvineTheme.BgRaised, MoonvineTheme.Arcane, radius: 5);
        box.BorderWidthTop = box.BorderWidthBottom = box.BorderWidthRight = 1;
        box.BorderWidthLeft = 4;
        box.ContentMarginLeft = 8;
        box.ContentMarginRight = 6;
        box.ContentMarginTop = box.ContentMarginBottom = 2;
        plate.AddThemeStyleboxOverride("panel", box);

        var row = new HBoxContainer { MouseFilter = MouseFilterEnum.Pass };
        row.AddThemeConstantOverride("separation", 6);
        var tag = new Label { Text = "RULE", MouseFilter = MouseFilterEnum.Pass, VerticalAlignment = VerticalAlignment.Center };
        tag.AddThemeFontSizeOverride("font_size", 9);
        tag.AddThemeColorOverride("font_color", MoonvineTheme.Signal);
        row.AddChild(tag);
        var (name, magnitude) = StatusParts(status, definition);
        var title = new Label
        {
            Text = name,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Pass,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        title.AddThemeFontSizeOverride("font_size", 13);
        title.AddThemeColorOverride("font_color", MoonvineTheme.Arcane);
        row.AddChild(title);
        if (magnitude.Length > 0)
        {
            var count = new Label { Text = magnitude, MouseFilter = MouseFilterEnum.Pass };
            count.AddThemeFontSizeOverride("font_size", 16);
            count.AddThemeColorOverride("font_color", MoonvineTheme.Text);
            row.AddChild(count);
        }
        plate.AddChild(row);

        // It flares when its count moved (the chip memory) or one of its triggers paid out.
        var key = $"rule/{owner.Id.value}/{status.DefinitionId.value}";
        var fired = combat.State.TriggerActivity
            .Where(t => t.Key.value.StartsWith(status.DefinitionId.value + "_trigger", StringComparison.Ordinal))
            .Sum(t => t.Value);
        var now = $"{StatusText(status, definition)}#{fired}";
        if (_chipsSeen.TryGetValue(key, out var before) ? before != now : false)
            Flare(plate);
        _chipsNow[key] = now;
        return plate;
    }

    private Control? StatusChips(ICombatView combat, CombatantState combatant)
    {
        var registry = combat.State.DefinitionRegistry;
        // …minus the phase, which is not one fact among the others: it says what all of them are FOR, and it
        // is drawn above the intent instead — and minus a worn RELIC's own status. A relic carries its combat
        // rule as a status of the same id, and those used to stand here as a list of rules under the hero, one
        // per relic; the relic is now a picture over the hero (the grid), so its status says nothing new.
        var worn = Session?.Run.Relics.Select(r => r.Id.Value).ToHashSet(StringComparer.Ordinal) ?? [];
        var shown = combatant.Statuses
            .Where(s => s.Visibility == StatusVisibility.Visible && !IsPhase(s) && !OfAWornRelic(s.DefinitionId.value, worn)
                && !IsLogOnly(s.DefinitionId.value))
            // A rule of the fight has its own badge above the chips.
            .Where(s => !OnAPlate(combatant, s))
            .ToList();
        // What an event left has its own block (EventBlock).
        var markers = shown.Where(s => IsEventMarker(s.DefinitionId.value)).ToList();
        shown = shown.Where(s => !IsEventMarker(s.DefinitionId.value)).ToList();
        var rules = _ruled.Where(r => r.Owner.Id == combatant.Id).ToList();
        if (shown.Count == 0 && rules.Count == 0 && markers.Count == 0)
            return null;

        var flow = new HFlowContainer { Alignment = FlowContainer.AlignmentMode.Center, Name = "StatusChips" };
        flow.AddThemeConstantOverride("h_separation", 4);
        flow.AddThemeConstantOverride("v_separation", 4);
        Control result = flow;
        if (rules.Count > 0 || markers.Count > 0)
        {
            var stack = new VBoxContainer { MouseFilter = MouseFilterEnum.Pass };
            stack.AddThemeConstantOverride("separation", 3);
            foreach (var (owner, status, definition) in rules)
            {
                var badge = RuleBadge(combat, owner, status, definition);
                if (stack.GetChildCount() == 0)
                    badge.Name = "FightRules";   // the tutorial points here
                stack.AddChild(badge);
            }
            if (markers.Count > 0)
                stack.AddChild(EventBlock(combat, combatant, markers));
            if (shown.Count > 0)
                stack.AddChild(flow);
            result = stack;
        }

        foreach (var status in shown)
        {
            StatusDefinition? definition = null;
            registry?.TryGetStatus(status.DefinitionId, out definition);
            var colour = status.Polarity switch
            {
                StatusPolarity.Buff => MoonvineTheme.Accent,
                StatusPolarity.Debuff => MoonvineTheme.Harm,
                _ => MoonvineTheme.TextMuted,
            };
            var hover = Glossary.Explain(StatusTooltip(status, definition), definition?.DescriptionKey);

            // ⚠ A CHIP HAS TO BE AN OBJECT. These were coloured text in a row, and four of them under a body
            // read as a sentence about it rather than as four things it is carrying — which is the one
            // question the row exists to answer: how MANY, and are they mine or against me. A ground and a
            // hairline make them countable at a glance; the polarity keeps the colour it had.
            var chip = new PanelContainer
            {
                MouseFilter = Control.MouseFilterEnum.Pass, // let the targeting overlay keep the click
                TooltipText = hover,
            };
            // A mechanic that has no plate of its own (a crowded fight) at least looks like one: the rules' colour,
            // a heavier rim.
            var mechanic = IsEliteOrBoss(combatant) && IsMechanic(status, definition);
            if (mechanic)
                colour = MoonvineTheme.Arcane;
            var box = MoonvineTheme.Panel(MoonvineTheme.BgRaised, new Color(colour, mechanic ? 1f : 0.45f), radius: 4);
            if (mechanic)
                box.BorderWidthTop = box.BorderWidthBottom = box.BorderWidthLeft = box.BorderWidthRight = 2;
            box.ContentMarginLeft = box.ContentMarginRight = 6;
            box.ContentMarginTop = box.ContentMarginBottom = 2;
            chip.AddThemeStyleboxOverride("panel", box);

            // THE NUMBER IS THE CHIP. "Paperwork ×3 (in 1)" was a phrase; a player counting what a body carries
            // wants the count, so the name is set small and the magnitude large beside it.
            var row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Pass };
            row.AddThemeConstantOverride("separation", 4);
            var (label, magnitude) = StatusParts(status, definition, combatant);
            var text = new Label { Text = label, MouseFilter = Control.MouseFilterEnum.Pass, TooltipText = hover };
            text.AddThemeFontSizeOverride("font_size", 11);
            text.AddThemeColorOverride("font_color", colour);
            text.VerticalAlignment = VerticalAlignment.Center;
            row.AddChild(text);
            if (magnitude.Length > 0)
            {
                var number = new Label { Text = magnitude, MouseFilter = Control.MouseFilterEnum.Pass, TooltipText = hover };
                number.AddThemeFontSizeOverride("font_size", 15);
                number.AddThemeColorOverride("font_color", MoonvineTheme.Text);
                row.AddChild(number);
            }
            chip.AddChild(row);
            flow.AddChild(chip);

            // A STATUS THAT JUST DID SOMETHING LIGHTS UP. What a player can see of a status acting is its number
            // moving — a poison ticking down, a stack added, a fresh one arriving — so a chip whose magnitude
            // is not what it was on the last drawing flares and settles (playtest 2026-09-26: "aktivierung durch
            // leuchten").
            var key = $"{combatant.Id.value}/{status.DefinitionId.value}";
            var now = StatusText(status, definition);
            if (_chipsSeen.TryGetValue(key, out var before) ? before != now : _chipsSeenAny)
                Flare(chip);
            _chipsNow[key] = now;
        }
        return result;
    }

    // A RELIC THAT ACTS IS SEEN ACTING (playtest 2026-09-26: "wenn ein relic triggert, sollte der rahmen kurz
    // aufleuchten … wenn es permanent wirkt sollte der rahmen permanent aufleuchten").
    //   • FIRES: every trigger its status owns ("<status>_trigger<n>") is counted by the engine each time it runs
    //     AND pays (CombatState.TriggerActivity). A tile whose count rose since the last drawing flares.
    //   • ALWAYS ON: a relic whose status only bends numbers (a passive modifier, no trigger) is acting the whole
    //     fight; its frame glows steadily.
    // The count is not in a snapshot, so a state rebuilt from a checkpoint starts again from nothing; a count
    // that went DOWN is a fresh baseline, not a firing.
    private readonly Dictionary<string, int> _relicFired = new(StringComparer.Ordinal);

    private void LightRelics(ICombatView combat, CombatantState hero)
    {
        var worn = _relicTiles.Keys.ToHashSet(StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (trigger, times) in combat.State.TriggerActivity)
        {
            var at = trigger.value.LastIndexOf("_trigger", StringComparison.Ordinal);
            if (at <= 0)
                continue;
            var status = trigger.value[..at];
            if (worn.FirstOrDefault(relic => status == relic || status.StartsWith(relic + "_", StringComparison.Ordinal))
                is { } owner)
                counts[owner] = counts.GetValueOrDefault(owner) + times;
        }

        foreach (var (relic, tile) in _relicTiles)
        {
            var now = counts.GetValueOrDefault(relic);
            if (_relicFired.TryGetValue(relic, out var before) && now > before)
                Flare(tile);
            _relicFired[relic] = now;

            if (AlwaysInEffect(relic, hero))
                Glow(tile);
        }
    }

    // A relic whose status only bends numbers (a passive modifier, no trigger) is acting the whole fight: its frame
    // glows steadily, and it stands first in the row.
    private static bool AlwaysInEffect(string relic, CombatantState hero)
    {
        var carried = hero.Statuses.Select(s => s.DefinitionId.value).ToHashSet(StringComparer.Ordinal);
        var own = GameHost.Instance.Blueprint.Statuses.Where(s => (s.Id == relic || s.Id.StartsWith(relic + "_", StringComparison.Ordinal))
            && carried.Contains(s.Id)).ToList();
        return own.Count > 0 && own.All(s => s.Triggers.Count == 0) && own.Any(s => s.PassiveModifiers.Count > 0);
    }

    private static void Glow(Control tile)
    {
        var ring = new Panel { MouseFilter = MouseFilterEnum.Ignore };
        var box = MoonvineTheme.Panel(new Color(0, 0, 0, 0), MoonvineTheme.Signal, radius: 3);
        box.BorderWidthTop = box.BorderWidthBottom = box.BorderWidthLeft = box.BorderWidthRight = 2;
        box.ShadowColor = new Color(MoonvineTheme.Signal, 0.55f);
        box.ShadowSize = 5;
        ring.AddThemeStyleboxOverride("panel", box);
        ring.SetAnchorsPreset(LayoutPreset.FullRect);
        tile.AddChild(ring);
        tile.TooltipText = $"{tile.TooltipText}\n(always in effect)";
    }

    // A relic's status is named after it: the relic's own id, or that id plus a suffix ("_rule", "_boon", "_spent").
    private static bool OfAWornRelic(string status, HashSet<string> worn) =>
        worn.Contains(status) || worn.Any(relic => status.StartsWith(relic + "_", StringComparison.Ordinal));

    // What each chip said on the last drawing, so a change can be seen; `_chipsSeenAny` is false for the first
    // drawing of a fight, when every chip is "new" and none of them has done anything yet.
    private Dictionary<string, string> _chipsSeen = new(StringComparer.Ordinal);
    private Dictionary<string, string> _chipsNow = new(StringComparer.Ordinal);
    private bool _chipsSeenAny;

    private int _flares;

    private void Flare(Control target)
    {
        _flares++;
        if (_fastForward)
            return;
        target.PivotOffset = target.Size / 2;
        target.Modulate = new Color(1.9f, 1.7f, 1.1f);
        target.Scale = new Vector2(1.18f, 1.18f);
        var tween = target.CreateTween().SetParallel();
        tween.TweenProperty(target, "modulate", Colors.White, 0.7).SetTrans(Tween.TransitionType.Sine);
        tween.TweenProperty(target, "scale", Vector2.One, 0.45).SetTrans(Tween.TransitionType.Back);
    }

    private static (string Label, string Magnitude) StatusParts(
        StatusInstance status, StatusDefinition? definition, CombatantState? bearer = null)
    {
        var name = definition is not null && !string.IsNullOrWhiteSpace(definition.DisplayNameKey)
            ? Glossary.Readable(definition.DisplayNameKey)
            : Humanized(status.DefinitionId.value);
        // THE HEDGE WITCH'S COUNTS (v2): Hexed is what it bursts for at the next boil; Misfortune is the chance it is
        // rolled at (at most 60 %), never more than the roll can give.
        if (status.DefinitionId.value == "hexed")
            return (name, $"{status.Stacks}");
        if (status.DefinitionId.value == "misfortune")
            return (name, $"{Math.Min(status.Stacks, 60)}%");
        // A RULE THAT COUNTS IN A COUNTER (audit 2026-12-08: "counters for effects are not visible"): the status
        // names the bearer's counter its badge shows — "the damage of this turn so far", "how far the line moved".
        if (bearer is not null && ShownCounterOf(status.DefinitionId.value) is { } shown)
        {
            var count = bearer.GetCounter(new CounterId(shown));
            return ($"{name}{(status.PendingTurns > 0 ? $" (in {status.PendingTurns})" : "")}", count > 0 ? $"{count}" : "");
        }
        var magnitude = status.Stacks > 0 && (definition?.UsesStacks ?? true) ? $"{status.Stacks}"
            : status.DurationTurns > 0 && (definition?.UsesDuration ?? true) ? $"{status.DurationTurns}t"
            : status.Charges > 0 && (definition?.UsesCharges ?? true) ? $"{status.Charges}c" : "";
        var pending = status.PendingTurns > 0 ? $" (in {status.PendingTurns})" : "";
        return ($"{name}{pending}", magnitude);
    }

    // Which statuses show a counter of their bearer instead of their own stacks, from the game document (the engine's
    // status definitions do not carry it: it is presentation only).
    private static Dictionary<string, string>? _shownCounters;

    private static string? ShownCounterOf(string statusId)
    {
        _shownCounters ??= GameHost.Instance.Blueprint.Statuses
            .Where(s => !string.IsNullOrEmpty(s.ShownCounter))
            .ToDictionary(s => s.Id, s => s.ShownCounter!, StringComparer.Ordinal);
        return _shownCounters.GetValueOrDefault(statusId);
    }

    // The chips as one line of text — what the headless checks read, and what a log line would say.
    private static string StatusLine(ICombatView combat, CombatantState combatant)
    {
        var registry = combat.State.DefinitionRegistry;
        return combatant.Statuses.Count == 0
            ? "-"
            : string.Join("  ", combatant.Statuses.Select(status =>
            {
                StatusDefinition? definition = null;
                registry?.TryGetStatus(status.DefinitionId, out definition);
                return StatusText(status, definition);
            }));
    }

    // "Scheduled: The Collapse 2t" — the name, then whatever the status is counting.
    //
    // The magnitude comes from the INSTANCE, not from the definition's ShowStacksInUi/…InUi flags: a blueprint
    // does not carry those, so the engine leaves them false for every authored status, and honouring them here
    // would hide every number in the game. What the instance holds is what the player is owed.
    private static string StatusText(StatusInstance status, StatusDefinition? definition)
    {
        var name = definition is not null && !string.IsNullOrWhiteSpace(definition.DisplayNameKey)
            ? Glossary.Readable(definition.DisplayNameKey)
            : Humanized(status.DefinitionId.value);

        // …filtered by what the status is DECLARED to count (the blueprint does carry that), so a plain marker
        // does not read "Paper Seals Wax ×1" while a stacking debuff still counts up.
        var magnitude = status.Stacks > 0 && (definition?.UsesStacks ?? true) ? $" ×{status.Stacks}"
            : status.DurationTurns > 0 && (definition?.UsesDuration ?? true) ? $" {status.DurationTurns}t"
            : status.Charges > 0 && (definition?.UsesCharges ?? true) ? $" {status.Charges}c" : "";
        // A status that has not taken effect yet is state the player can still answer — say so.
        var pending = status.PendingTurns > 0 ? $" (in {status.PendingTurns})" : "";
        return $"{name}{magnitude}{pending}";
    }

    private static string StatusTooltip(StatusInstance status, StatusDefinition? definition)
    {
        var description = Glossary.Readable(definition?.DescriptionKey);
        return string.IsNullOrWhiteSpace(description)
            ? StatusText(status, definition)
            : $"{StatusText(status, definition)}\n{description}";
    }

    // "scheduled_the_collapse" → "Scheduled the collapse". Only ever seen when content forgot a name.
    // A consumable's authored name, falling back to a readable form of its id.
    private static string ConsumableName(string definition) =>
        GameHost.Instance.Blueprint.Consumables.FirstOrDefault(c => c.Id == definition)?.DisplayName
            is { Length: > 0 } name
            ? name
            : Humanized(definition);

    private static string Humanized(string id)
    {
        var text = id.Replace("standard.", "", StringComparison.Ordinal)
            .Replace("event.", "", StringComparison.Ordinal)
            .Replace('.', ' ').Replace('-', ' ').Replace('_', ' ');
        return text.Length == 0 ? id : char.ToUpperInvariant(text[0]) + text[1..];
    }
}
