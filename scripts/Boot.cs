using Godot;
using RogueDeck.Run;
using RogueDeck.Sandbox.Composition;

namespace BnbGodot;

// The title screen: shows the loaded game's identity, a character roster read from Blueprint.Characters
// (unlock-gated by the meta profile), and New Run / Continue / Quit. Generic — everything comes from the
// blueprint + presentation manifest, so any game.roguedeck.json gets a title screen. With
// `--headless -- --smoke` it prints the load line and quits (the CI boot check); the other --smoke-*
// variants boot straight into a seeded run (routed here).
public partial class Boot : Control
{
    // Every main-menu button is this wide, so the column reads as one block.
    private const float MenuButtonWidth = 260;

    private static bool _resumeVerdict;
    public static bool ResumeVerdict => _resumeVerdict;

    public override void _Ready()
    {
        Theme = MoonvineTheme.Build();
        var background = new ColorRect { Color = MoonvineTheme.Bg };
        background.SetAnchorsPreset(LayoutPreset.FullRect);
        AddChild(background);
        MoveChild(background, 0); // behind the scene's Title/Stats labels

        var host = GameHost.Instance;
        GetNode<Label>("Title").Text = host.HostError ?? host.GameTitle;
        if (host.HostError is not null)
            return;

        var blueprint = host.Blueprint;
        // The game's size is for the log, not the title (user, 2026-10-23).
        GetNode<Label>("Stats").Visible = false;
        GD.Print($"loaded: {host.GameTitle} ({blueprint.Cards.Count} cards, {blueprint.Map.Nodes.Count} map nodes)");

        var userArgs = OS.GetCmdlineUserArgs();
        // THE PLAYER'S COMMAND: open the whole archive (tools/reveal-archive.sh). Headless it only writes the fund
        // book and quits; with a window the game then starts as usual, every shelf already filled.
        // …and the same as a file: the archive's export, headless (tools/export-archive.sh).
        if (userArgs.Contains("--export-archive"))
        {
            var page = ArchiveExport.Write(blueprint);
            GD.Print($"export-archive: {page}");
            if (DisplayServer.GetName().Contains("headless"))
            {
                GetTree().Quit();
                return;
            }
        }
        if (userArgs.Contains("--reveal-archive"))
        {
            Archive.Build(blueprint);
            var added = Archive.RevealAll();
            GD.Print($"reveal-archive: {added} new entries — the whole archive is open "
                + $"({string.Join(", ", Archive.Kinds.Select(k => $"{Archive.Title(k)} {Archive.Entries(k).Count}"))})");
            if (DisplayServer.GetName().Contains("headless"))
            {
                GetTree().Quit();
                return;
            }
        }
        // THE SECOND HALF OF --smoke-quit: this is the title screen the button led back to. Reported from here
        // rather than from the session, because by the time the scene change has happened the node that pressed
        // the button no longer exists — and what is being checked is exactly what this screen knows.
        if (userArgs.Contains("--smoke-quit") && SessionScreen.SmokeQuitLeftAt is { } leftAt)
        {
            BuildTitle(host);
            var save = host.HasSave
                ? RunSaveJson.FromJson(Godot.FileAccess.GetFileAsString("user://run-save.json"))
                : null;
            var offered = FindButton(this, "Continue run") is not null;
            var sameRoom = save?.CurrentNodeId == leftAt;
            GD.Print($"smoke-quit: back on the title · save on disk={host.HasSave}"
                + $" · \"Continue run\" offered={offered}"
                + $" · saved room={save?.CurrentNodeId ?? "—"}"
                + $" {(sameRoom ? "(the room it was left in)" : $"— LEFT AT {leftAt}")}");

            // ⚠⚠ AND THEN PRESS IT. This probe used to stop at the sentence above — the save is on disk, the
            // button is offered, the room is right — and call that "save and quit works". None of those three
            // is the thing the player does next. The player presses Continue, and what THAT does was never
            // measured by anything: `ResumeRun` returning false makes the button do nothing at all, silently.
            // So the probe does what the player does.
            var resumed = host.ResumeRun();
            var play = host.Play;
            GD.Print($"smoke-quit: pressed \"Continue run\" → {(resumed ? "the run came back" : "IT DID NOT COME BACK")}"
                + $" · error={play?.Error ?? "none"}"
                + $" · room={play?.Session?.Run.CurrentNodeId?.Value ?? "—"}"
                + $" · result={play?.Session?.Run.Result.ToString() ?? "—"}"
                + $" · in a fight={play?.Seat?.Current is not null}");
            GD.Print($"smoke-quit: what the resumed session is waiting for — "
                + $"choice={play?.Session?.IsAwaitingChoice} entities={play?.Session?.IsAwaitingEntities} "
                + $"node={play?.Session?.IsAwaitingNodeChoice} interlude={play?.Session?.IsAwaitingInterlude} "
                + $"sessionError={play?.Session?.Error ?? "none"}");
            // AND THEN THE SCREEN. The error the player reports is on the RUN SCREEN, not on the title — so
            // the probe goes there, exactly as pressing the button does, and says what that screen found.
            _resumeVerdict = host.HasSave && offered && sameRoom && resumed && play?.Error is null;
            CallDeferred(nameof(GoToSession));
            return;
        }
        if (userArgs.Contains("--smoke"))
        {
            GetTree().Quit();
            return;
        }
        // A player at a multiplayer table, headless (tools/smoke-mp.sh): one process hosts, the others join.
        if (userArgs.Contains("--smoke-mp-host") || userArgs.Contains("--smoke-mp-join"))
        {
            var hosting = userArgs.Contains("--smoke-mp-host");
            var port = SessionScreen.SimArg(hosting ? "--smoke-mp-host" : "--smoke-mp-join", NetSession.DefaultPort);
            var character = userArgs.SkipWhile(a => a != "--mp-character").Skip(1).FirstOrDefault()
                ?? (hosting ? "bureaucrat" : "hedge_witch");
            // On the root, not on this screen: with --mp-screen the run screen replaces the title, and the player
            // must outlive the scene change.
            GetTree().Root.CallDeferred(Godot.Node.MethodName.AddChild, new MpSmoke(hosting, port,
                SessionScreen.SimArg("--mp-seed", 1), SessionScreen.SimArg("--mp-answers", 300), character,
                SessionScreen.SimArg("--mp-seats", 2), userArgs.Contains("--mp-screen"),
                SessionScreen.SimArg("--mp-drop-at", -1), userArgs.Contains("--mp-resume"),
                userArgs.SkipWhile(a => a != "--mp-id").Skip(1).FirstOrDefault()));
            return;
        }
        // THE ART CENSUS. Which pictures the document asks for and which of them exist — a question about the
        // document and the folder, not about a screen, so it is answered before one is built. The same list
        // with the design canon's brief beside every relic is bnb-content/ART_SLOTS.md.
        if (userArgs.Contains("--smoke-art"))
        {
            ReportArt(blueprint);
            GetTree().Quit();
            return;
        }
        // THE MATERIAL CENSUS (D8). The same "is it actually there" question the art census answers for the
        // 714 pictures, asked of the surfaces: the tiles the theme reaches for by name, the room each ACT
        // declares, and the one rule that keeps a background safe — it is never shown bare. About the
        // document, the folder and the theme, so again: no screen is built to answer it.
        if (userArgs.Contains("--smoke-materials"))
        {
            ReportMaterials(blueprint);
            return;
        }
        // THE ARCHIVE, BOTH HALVES. The catalogue is a question about the DOCUMENT (what is there to find, and
        // does every slot have a picture), so it is answered before a screen exists; the fund book is a
        // question about the DISK, and it is asked THROUGH THE FILE — an in-memory round trip proves nothing
        // about a save (see the ValueTuple that ate a combat snapshot). The picture comes last, and it is
        // taken with the gods still unmet on purpose: "???" is the state the player starts in.
        if (userArgs.Contains("--smoke-ranking"))
        {
            BuildTitle(host);
            _ = SmokeRanking();
            return;
        }
        if (userArgs.Contains("--smoke-history"))
        {
            BuildTitle(host);
            _ = SmokeHistory();
            return;
        }
        if (userArgs.Contains("--smoke-recipe-book"))
        {
            BuildTitle(host);
            _ = SmokeRecipeBook();
            return;
        }
        // The archive's card shelves, opened the way a player opens them (`--smoke-archive-cards`).
        if (userArgs.Contains("--smoke-archive-cards") && !DisplayServer.GetName().Contains("headless"))
        {
            BuildTitle(host);
            OpenArchive();
            var cardsTab = FindChildren("*", nameof(Button), recursive: true, owned: false).OfType<Button>()
                .FirstOrDefault(b => b.Text.StartsWith("Cards", StringComparison.Ordinal));
            cardsTab?.CallDeferred(Button.MethodName.EmitSignal, BaseButton.SignalName.Pressed);
            _ = CaptureThenQuit("user://smoke-archive-cards.png");
            return;
        }
        // The Recipe Book as the archive's last tab, opened the way a player opens it.
        if (userArgs.Contains("--smoke-archive-recipes") && !DisplayServer.GetName().Contains("headless"))
        {
            BuildTitle(host);
            OpenArchive();
            FindChild("RecipeBookTab", recursive: true, owned: false)?.CallDeferred(Button.MethodName.EmitSignal, BaseButton.SignalName.Pressed);
            _ = CaptureThenQuit("user://smoke-archive-recipes.png");
            return;
        }
        if (userArgs.Contains("--smoke-archive"))
        {
            ReportArchive(blueprint);
            if (DisplayServer.GetName().Contains("headless"))
            {
                GetTree().Quit();
                return;
            }
            BuildTitle(host);
            _ = SmokeArchiveShots();
            return;
        }
        // BOTH GENERATORS, SIDE BY SIDE, on the same seed (map rework S15). A question about the DOCUMENT and
        // the engine rather than about a screen, so it is answered before one is built — and the point of it is
        // that the two columns differ: same acts, same lengths, different maps.
        if (userArgs.Contains("--smoke-generators"))
        {
            ReportGenerators(blueprint);
            GetTree().Quit();
            return;
        }
        // THE MUSIC, WITHOUT A SPEAKER. Two questions, neither of which needs a screen or an ear: are the ten
        // files there and will each of them LOOP (an .ogg that ships without the flag plays once and leaves
        // the game silent — invisible until somebody sits still for four minutes), and does the priority in
        // the design document survive contact with the code. The second is a table because that is what it
        // is: a state goes in, exactly one track comes out.
        if (userArgs.Contains("--smoke-music"))
        {
            _ = SmokeMusic();
            return;
        }
        // Any session smoke boots straight into a seeded run; SessionScreen runs the matching probe + quits.
        // The run simulator: a seeded random walk over the real screens, one run per process.
        if (userArgs.Contains("--sim"))
        {
            var seed = SessionScreen.SimArg("--sim-seed", 1);
            var roster = host.AvailableCharacters;
            // `--sim-character <id>` names who walks; otherwise the seed rolls one off the roster.
            var named = userArgs.SkipWhile(a => a != "--sim-character").Skip(1).FirstOrDefault();
            var character = named ?? (roster.Count > 0 ? roster[new Random(seed).Next(roster.Count)].Id : null);
            SessionScreen.SimCharacter = character;
            host.StartNewRun(seed, character,
                health: userArgs.Contains("--sim-immortal") ? 9999
                    : SessionScreen.SimArg("--sim-health", 0) is > 0 and var hp ? hp : null,
                // ⚠ A RUNNER MUST NAME ITS OWN MAP. This used to fall through to the player's remembered
                // preference — `user://settings.cfg`, a file outside the repository — so which act a batch of
                // runs had walked depended on the machine it ran on, and two reports could disagree without
                // either of them being wrong. The runner walks the DESIGN, which since the map rework is
                // v0.0.1, and `--legacy` walks the old maps instead: the same contract the smoke probes below
                // already keep.
                mapGenerator: userArgs.Contains("--legacy") ? MapGenerators.RuleBased : MapGenerators.Strategic);
            CallDeferred(nameof(GoToSession));
            return;
        }
        // One named fight, photographed (SessionScreen.SmokeEncounter).
        if (userArgs.FirstOrDefault(a => a.StartsWith("--smoke-encounter=", StringComparison.Ordinal)) is { } fight)
        {
            host.StartSingleFight(fight["--smoke-encounter=".Length..]);
            CallDeferred(nameof(GoToSession));
            return;
        }
        // One fight of a trial on its own, walked by its probe (SessionTrial.SmokeTrialEncounter): the act's first
        // stage-2 normal fight unless `--trial-encounter=<id>` names one.
        if (userArgs.Contains("--smoke-trial-encounter"))
        {
            var act = int.TryParse(userArgs.FirstOrDefault(a => a.StartsWith("--trial-act=", StringComparison.Ordinal))?["--trial-act=".Length..], out var trialAct) ? trialAct : 1;
            var encounter = userArgs.FirstOrDefault(a => a.StartsWith("--trial-encounter=", StringComparison.Ordinal))?["--trial-encounter=".Length..]
                ?? host.TrialSingles(act).FirstOrDefault(s => s.Stage == 2 && s.Kind == "normal")?.Encounter
                // an act without stages (Act V, the gauntlet): its first fight, a god
                ?? (host.TrialSingles(act).All(s => s.Kind == "boss") ? host.TrialSingles(act).FirstOrDefault()?.Encounter : null);
            if (encounter is null)
            {
                GD.PrintErr($"smoke-trial-encounter: act {act} has no stage-2 normal fight · FAIL");
                GetTree().Quit(1);
                return;
            }
            host.StartTrial(act, encounter);
            CallDeferred(nameof(GoToSession));
            return;
        }
        // `--smoke-trial-random [--trial-act=N]`: the full trial with its starting rewards drawn at random. It
        // passes when every stop before the first fight is answered and the walk waits in front of that fight,
        // the deck and the relics grown past the Lieutenant's own start.
        if (userArgs.Contains("--smoke-trial-random"))
        {
            var act = int.TryParse(userArgs.FirstOrDefault(a => a.StartsWith("--trial-act=", StringComparison.Ordinal))?["--trial-act=".Length..], out var a) ? a : 2;
            host.StartTrial(act);
            var startDeck = host.Play?.Session?.Run.Deck.Count ?? 0;
            var startRelics = host.Play?.Session?.Run.Relics.Count ?? 0;
            host.StartTrial(act, randomStart: true);
            var session = host.Play?.Session;
            var nodes = session?.Run.Map.Nodes ?? [];
            var stops = nodes.TakeWhile(n => n.Payload is EventRef).Count();
            var deck = session?.Run.Deck.Count ?? 0;
            var relics = session?.Run.Relics.Count ?? 0;
            var waiting = session is { IsComplete: false, Error: null } && host.Play?.CombatDriver?.Current is null
                && (session.IsAwaitingInterlude || session.IsAwaitingNodeChoice) && session.Run.Position == stops - 1;
            var ok = waiting && deck > startDeck && relics > startRelics;
            GD.Print($"smoke-trial-random: act {act}, {stops} stops before the first fight, stands at {session?.Run.Position}, "
                + $"interlude={session?.IsAwaitingInterlude}, error={session?.Error ?? host.Play?.Error ?? "none"} · deck {startDeck} → {deck}, "
                + $"relics {startRelics} → {relics} · {(ok ? "PASS" : "FAIL")}");
            GetTree().Quit(ok ? 0 : 1);
            return;
        }
        // The encounter trial, walked by its probe (SessionTrial.SmokeTrial).
        if (userArgs.Contains("--smoke-trial"))
        {
            host.StartTrial(int.TryParse(userArgs.FirstOrDefault(a => a.StartsWith("--trial-act=", StringComparison.Ordinal))?["--trial-act=".Length..], out var trialAct) ? trialAct : 1);
            CallDeferred(nameof(GoToSession));
            return;
        }
        // The tutorial, walked by its probe the way a player starts it.
        if (userArgs.Contains("--smoke-tutorial"))
        {
            host.StartTutorial(userArgs.FirstOrDefault(a => a.StartsWith("--character=", StringComparison.Ordinal))?["--character=".Length..]);
            CallDeferred(nameof(GoToSession));
            return;
        }
        if (userArgs.Any(a => a is "--smoke-run" or "--smoke-cauldron" or "--smoke-wand" or "--smoke-brooms" or "--smoke-desk" or "--smoke-map" or "--smoke-full" or "--smoke-timing" or "--smoke-reward" or "--smoke-target" or "--smoke-draw" or "--smoke-effects" or "--smoke-statuses" or "--smoke-shop" or "--smoke-event" or "--smoke-rest" or "--smoke-upgrade" or "--smoke-marathon" or "--smoke-screens" or "--smoke-ambush" or "--smoke-elite" or "--smoke-crowd" or "--smoke-boss" or "--smoke-tooltips" or "--smoke-format" or "--smoke-shelf" or "--smoke-window" or "--smoke-bug-run" or "--smoke-quit" or "--smoke-archive-run" or "--smoke-hover" or "--smoke-mapkey" or "--smoke-piles" or "--smoke-keywords" or "--smoke-relicsize" or "--smoke-keys" or "--smoke-preview" or "--smoke-intents" or "--smoke-peek" or "--smoke-report" or "--smoke-summaries" or "--smoke-tip-flip" or "--smoke-log" or "--smoke-treasure"))
        {
            host.StartNewRun(seed: 7,
                // Who walks it: `--character=<id>` (the roster's first otherwise) — a probe of the Hedge
                // Witch's screens is the same probe with her name on it.
                characterId: userArgs.FirstOrDefault(a => a.StartsWith("--character=", StringComparison.Ordinal))?["--character=".Length..],
                // ⚠ A PROBE THAT HAS TO WALK SOMEWHERE MUST SURVIVE THE WALK. The greedy walker plays badly on
                // purpose, and on the game's own health it dies in act I — which is how `--smoke-shop`,
                // `--smoke-event` and `--smoke-elite` all came to photograph the same DEFEAT SCREEN and call it
                // a shop, a door and an elite. Every probe that names a room it must reach gets the body the
                // marathon and the bosses have always had; the probes that stay where the run starts do not.
                // ⚠ That body is `SessionScreen.ProbeBody`, not 9999 — see the note there: 9999 was called
                // immortal for months and the greedy walker died on it in Act IV.
                health: userArgs.Any(a => a is "--smoke-marathon" or "--smoke-crowd" or "--smoke-boss"
                    or "--smoke-screens"
                    or "--smoke-shop" or "--smoke-event" or "--smoke-treasure" or "--smoke-rest" or "--smoke-upgrade"
                    or "--smoke-ambush" or "--smoke-elite" or "--smoke-reward"
                    or "--smoke-archive-run") ? SessionScreen.ProbeBody
                    : userArgs.Contains("--smoke-report") ? 3 : null,
                // Every session probe walks the DESIGN, which since the map rework is v0.0.1 — and `--legacy`
                // walks the same probe over the old maps instead. A probe that cannot name its generator is a
                // probe that cannot say whether what it found is about the map or about the game.
                mapGenerator: userArgs.Contains("--legacy") ? MapGenerators.RuleBased : MapGenerators.Strategic);
            CallDeferred(nameof(GoToSession));
            return;
        }

        BuildTitle(host);

        // ★ THE OPENING, AND ONLY FOR A PLAYER. Every probe above has already returned; what is left here is
        // either a human starting the game or one of the screenshot probes that photograph THIS screen — and
        // a fade standing over one of those is six reviews of a dimmed veil, which D6 already paid for once.
        // So the opening runs when nobody passed an argument at all, and never otherwise.
        var watching = userArgs.Contains("--smoke-splash");
        // The first start on a machine asks who is playing. Only a player is asked — a probe passes arguments —
        // and the question stands UNDER the opening, so the fade lifts onto it.
        if ((userArgs.Count() == 0 && !PlayerIdentity.HasName || userArgs.Contains("--smoke-name"))
            && !DisplayServer.GetName().Contains("headless"))
        {
            OpenNamePrompt();
            if (userArgs.Contains("--smoke-name"))
                _ = CaptureThenQuit("user://smoke-name.png");
        }
        if ((userArgs.Count() == 0 || watching) && !DisplayServer.GetName().Contains("headless"))
        {
            Splash.Play(this, () => { });
            if (watching)
                _ = CaptureOpening();
        }

        if (userArgs.Contains("--smoke-title") && !DisplayServer.GetName().Contains("headless"))
            _ = CaptureTitleThenQuit();
        // The one question "New run ▸" asks, opened the way a player opens it. A picture, because what this
        // window has to get right is not arithmetic — it is whether two sentences make the choice clear.
        if (userArgs.Contains("--smoke-newrun") && !DisplayServer.GetName().Contains("headless"))
        {
            NewRunPanel.Open(this, (_, _) => { });
            _ = CaptureThenQuit("user://smoke-newrun.png");
        }
        // THE TRIALS ENTRY (`--smoke-trials`): the menu with its one "Trials" button, the sheet it opens, and the sheet
        // after another act's tab is pressed. Pictures, plus a line saying which tabs there are and that a tab
        // really changes the act listed.
        if (userArgs.Contains("--smoke-trials") && !DisplayServer.GetName().Contains("headless"))
            _ = SmokeTrials(host);
        // THE SHELLS (`--smoke-shells`): the payout rule, the first win opening the box, a streak and its end, the
        // box and the modifier tab, on a profile put back as it was afterwards.
        if (userArgs.Contains("--smoke-shells") && !DisplayServer.GetName().Contains("headless"))
            _ = SmokeShells(host);
        // THE CARD PROGRESSION (`--smoke-progression`): XP and levels, a booster opened, a normal run held to the
        // cards owned while a trial plays the full pool, and the drawers — on a profile put back afterwards.
        if (userArgs.Contains("--smoke-progression") && !DisplayServer.GetName().Contains("headless"))
            _ = SmokeProgression(host);
        // The character screen "New run ▸" opens, and — with `--ask` — the tutorial question it puts the first time a
        // character is taken. Pictures: what this screen has to get right is that a locked card says how it opens.
        if (userArgs.Contains("--smoke-characters") && !DisplayServer.GetName().Contains("headless"))
        {
            CharacterSelectPanel.Open(this, host, _ => { }, _ => { });
            if (userArgs.Contains("--ask"))
                FindChild("BeginRun", recursive: true, owned: false)?.CallDeferred(Button.MethodName.EmitSignal, BaseButton.SignalName.Pressed);
            _ = CaptureThenQuit(userArgs.Contains("--ask") ? "user://smoke-characters-ask.png" : "user://smoke-characters.png");
        }
        // Seeds: typed, hashed and daily ones are stable, the same seed lays out the same act, and the daily
        // button fills the field in the open dialog. The run is started and dropped here and never saved.
        if (userArgs.Contains("--smoke-seed"))
        {
            SmokeSeed(host);
            return;
        }
        // The compendium, opened from its title-screen button the way a player opens it, on Paperwork.
        // THE PAPER CARD, ONE OF EACH KIND (`--smoke-paper`): a starter and its improvement, a common, an uncommon
        // and a rare, a long name, a wand card, junk, a fight card, and the back — photographed side by side, at
        // hand size and at twice that. Touches no file but the picture.
        if (userArgs.Contains("--smoke-paper") && !DisplayServer.GetName().Contains("headless"))
        {
            _ = PaperProbe(blueprint, "smoke-paper",
                [
                    ["lt_watch_cut", "lt_watch_cut+", "waxing_authority", "black_ledger", "red_ink_doctrine+"],
                    ["smouldering_correspondence", "stolen_hour", "red_tape", "summons_to_appear", "heavy_pie"],
                ],
                ["lt_watch_cut+", "black_ledger", "summons_to_appear", "smouldering_correspondence"]);
            return;
        }
        // THE LONGEST NAMES (`--smoke-titles`): the names a clerk has to write on two lines, sealed and unsealed,
        // on the office's form and on the notice. Touches no file but the picture.
        if (userArgs.Contains("--smoke-titles") && !DisplayServer.GetName().Contains("headless"))
        {
            _ = PaperProbe(blueprint, "smoke-titles",
                [
                    ["smouldering_correspondence", "smouldering_correspondence+", "ask_for_expedited_service", "the_black_cat_sat_down+", "protective_adjournment+"],
                    ["ap_bell_book+", "threefold_injunction", "clerical_discretion+", "swear_by_the_sun_40", "summons_to_appear"],
                ],
                ["smouldering_correspondence+", "the_black_cat_sat_down+", "ask_for_expedited_service", "summons_to_appear"]);
            return;
        }
        // The archive's shelves, read as a player reads them: the cards tab, scrolled well down, one card picked.
        // Says whether the shelf stayed where it was read, and photographs it. Touches no file but the picture.
        if (userArgs.Contains("--smoke-archive-shelf") && !DisplayServer.GetName().Contains("headless"))
        {
            _ = ArchiveShelfProbe();
            return;
        }
        if (userArgs.Contains("--smoke-compendium"))
        {
            var button = FindChildren("*", nameof(Button), recursive: true, owned: false).OfType<Button>()
                .FirstOrDefault(b => b.Text == "Compendium");
            button?.EmitSignal(BaseButton.SignalName.Pressed);
            var panel = Descendants(this).OfType<CompendiumPanel>().FirstOrDefault();
            if (panel is not null)
            {
                var (entries, explained, concepts) = panel.Census();
                panel.Pick("paperwork");
                GD.Print($"smoke-compendium: button={(button is not null)} entries={entries} "
                    + $"with plain words={explained} basics={concepts}");
            }
            else
                GD.Print($"smoke-compendium: button={(button is not null)} — THE COMPENDIUM DID NOT OPEN");
            _ = CaptureThenQuit("user://smoke-compendium.png");
            return;
        }
        // Settings ▸ Gameplay, reached the way a player reaches it.
        if (userArgs.Contains("--smoke-gameplay") && !DisplayServer.GetName().Contains("headless"))
        {
            OpenSettings();
            var page = FindChildren("*", nameof(Button), recursive: true, owned: false).OfType<Button>()
                .FirstOrDefault(b => b.Text.Contains("Gameplay"));
            page?.EmitSignal(BaseButton.SignalName.Pressed);
            GD.Print($"smoke-gameplay: page button={(page is not null)} "
                + $"open={Descendants(this).OfType<GameplayPanel>().Any()}");
            _ = CaptureThenQuit("user://smoke-gameplay.png");
        }
        // SETTINGS ▸ VOLUME: master, music, effects, reached the way a player reaches them.
        if (userArgs.Contains("--smoke-volume") && !DisplayServer.GetName().Contains("headless"))
        {
            OpenSettings();
            var page = FindChildren("*", nameof(Button), recursive: true, owned: false).OfType<Button>()
                .FirstOrDefault(b => b.Text.Contains("Volume settings"));
            page?.EmitSignal(BaseButton.SignalName.Pressed);
            GD.Print($"smoke-volume: page button={(page is not null)} "
                + $"open={Descendants(this).OfType<VolumePanel>().Any()}");
            _ = CaptureThenQuit("user://smoke-volume.png");
        }
        // The settings dialog, opened the way a player opens it, with a picture of what they get.
        if (userArgs.Contains("--smoke-settings") && !DisplayServer.GetName().Contains("headless"))
        {
            OpenSettings();
            _ = CaptureThenQuit("user://smoke-settings.png");
        }
        // The credits, which are a LEGAL OBLIGATION and not decoration — nine of the ten tracks are CC BY.
        // A picture, because what this screen has to get right is whether ten attributions and their links
        // are readable at once, which no assertion can answer.
        if (userArgs.Contains("--smoke-credits") && !DisplayServer.GetName().Contains("headless"))
        {
            OpenCredits();
            _ = CaptureThenQuit("user://smoke-credits.png");
        }
        // THE REPORT, SENT. The one screen whose whole job is to leave the machine, so the probe does not stop
        // at a picture of the form: it fills the box in, presses Send, and then says what actually landed in the
        // folder — four files or it is not a report. Point BNB_BUGREPORT_WEBHOOK at a listener and the same run
        // exercises the upload for real.
        if (userArgs.Contains("--smoke-bug") && !DisplayServer.GetName().Contains("headless"))
            _ = SmokeBugReport();
    }

    // WHAT THE PLAYER IS ACTUALLY CHOOSING BETWEEN, in numbers, for both answers the dialog offers. Every act
    // of a whole run is laid out twice from one seed and its rooms are counted, because "the maps are different"
    // is the claim the dialog makes on the title screen and this is the only place it is checked from the side
    // the player stands on — through the shipped document, the way Godot loads it.
    //
    // It reports rather than asserts, with one exception: an act that comes out EMPTY is a run nobody can play,
    // and the exit code says so. Everything else is for reading.
    // The first button under `root` whose text contains `text`. Depth-first, because a dialog puts its buttons
    // inside a margin inside a column and a probe should not have to know that.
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

    private static readonly HashSet<string> RoleTags = new(StringComparer.Ordinal)
    {
        MapNodeTags.Combat, MapNodeTags.MultiCombat, MapNodeTags.Elite, MapNodeTags.Boss, MapNodeTags.Mimic,
        MapNodeTags.Shop, MapNodeTags.Rest, MapNodeTags.Event, MapNodeTags.Treasure, MapNodeTags.Workbench,
    };

    // ⚠ THIS PROBE REWRITES `user://archive.json`. It is the only one that does — every other probe records
    // in memory and leaves the file alone (Archive.Robot) — and it has to, because what it is checking is
    // whether a discovery survives the process that made it.
    private static void ReportArchive(RunBlueprint blueprint)
    {
        Archive.Build(blueprint);
        GD.Print("smoke-archive: ⚠ this probe rewrites user://archive.json");
        Archive.Reset();

        foreach (var kind in Archive.Kinds)
        {
            var all = Archive.Entries(kind);
            // "Wie sehen sie aus" is half of what an archive is for, so the census counts the PICTURES too:
            // a shelf of entries with no art is a shelf of names.
            var painted = all.Count(e => Pictured(e));
            GD.Print($"smoke-archive: {Archive.Title(kind),-8} {all.Count,4} entries · {painted,4} painted"
                + $" · e.g. {string.Join(", ", all.Take(3).Select(e => e.Name))}");
        }

        // THE GODS' SHELF IS THE ONE RULE THE PLAYER NAMED, so it is measured in both states rather than
        // described in one. Found, then thrown away again — the picture below wants the starting state.
        var god = Archive.Entries(ArchiveKind.Gods).FirstOrDefault();
        GD.Print($"smoke-archive: gods shelf unmet ⇒ \"???\" = {Archive.SeenCount(ArchiveKind.Gods) == 0}");
        if (god is not null)
        {
            Archive.Discover(god);
            GD.Print($"smoke-archive: met {god.Name} ⇒ shelf opens = {Archive.SeenCount(ArchiveKind.Gods) == 1}");
        }
        Archive.Reset();

        // AND THEN THROUGH THE FILE. Written, forgotten, read back off the disk — which is the only reading
        // that says anything about a save. Eight per shelf so the picture shows a shelf part-filled, which is
        // what an archive actually looks like.
        var marked = Archive.Kinds
            .Where(k => k != ArchiveKind.Gods)
            .SelectMany(k => Archive.Entries(k).Take(8))
            .ToList();
        foreach (var entry in marked)
            Archive.Discover(entry);
        Archive.Forget();
        var back = marked.Count(Archive.Seen);
        GD.Print($"smoke-archive: wrote {marked.Count} finds, read {back} back OUT OF THE FILE"
            + $" — {(back == marked.Count ? "the fund book survives the process" : "IT DID NOT")}");
        foreach (var kind in Archive.Kinds)
            GD.Print($"smoke-archive: {Archive.Title(kind),-8} found {Archive.SeenCount(kind)}"
                + $"/{Archive.Entries(kind).Count}");
    }

    private static bool Pictured(ArchiveEntry entry) => entry.Kind switch
    {
        ArchiveKind.Cards => CardVisuals.CardArt(entry.Id) is not null,
        ArchiveKind.Relics => CardVisuals.RelicArt(entry.Id) is not null,
        _ => CardVisuals.EnemyArt(entry.Id) is not null,
    };

    private void ReportGenerators(RunBlueprint blueprint)
    {
        const int seed = 20260914;
        var broken = 0;
        foreach (var generator in new[] { MapGenerators.RuleBased, MapGenerators.Strategic })
        {
            GD.Print($"smoke-generators: {generator} ({RunPreferences.Title(generator)})");
            IReadOnlyList<RunActPlan> plan;
            try
            {
                plan = blueprint.BuildActPlan(seed, startingLoadout: 0, generator);
            }
            catch (Exception ex)
            {
                GD.Print($"    COULD NOT LAY OUT A RUN: {ex.Message.Split('\n')[0]}");
                broken++;
                continue;
            }

            for (var act = 0; act < plan.Count; act++)
            {
                var map = plan[act].Map;
                var rows = map.Nodes.Count == 0
                    ? 0
                    : map.Nodes.Select(node => node.Id.Value.Split('c')[0]).Distinct().Count();
                // A room's role is a tag on it (MapNodeTags), which is what both generators write and what the
                // map screen reads — so counting those counts what the player will actually walk past.
                var rooms = map.Nodes
                    .SelectMany(node => node.Tags.Where(RoleTags.Contains))
                    .GroupBy(tag => tag)
                    .OrderBy(group => group.Key, StringComparer.Ordinal)
                    .Select(group => $"{group.Key} {group.Count()}");
                GD.Print($"    act {act + 1}: {rows} rows, {map.Nodes.Count} rooms — {string.Join(", ", rooms)}");
                if (map.Nodes.Count == 0)
                    broken++;
            }
        }
        broken += ResumeKeepsItsMap(blueprint);

        GD.Print(broken == 0
            ? "smoke-generators: both generators lay out every act, and a resumed run keeps the map it had"
            : $"smoke-generators: FAILED — {broken} problem(s)");
        if (broken > 0)
            GetTree().Quit(1);
    }

    // THE THING THAT WOULD ACTUALLY RUIN A PLAYER'S EVENING. A BnB map is never stored — it is regenerated from
    // the run's seed — so a generator choice that lived in the menu instead of in the run would hand a resumed
    // run a different map: you close the game standing in front of an elite and come back to a shop. The engine
    // carries the choice in the save (`RunSaveData.MapGenerator`) and this is that promise checked from the
    // side the player stands on, through the shipped document, with no file and no menu in the way.
    private static int ResumeKeepsItsMap(RunBlueprint blueprint)
    {
        var broken = 0;
        foreach (var generator in new[] { MapGenerators.RuleBased, MapGenerators.Strategic })
        {
            using var play = new RunPlayback(() => { });
            play.Start(blueprint, seed: 4711, interactive: true, mapGenerator: generator);
            var before = MapSignature(play);
            var json = play.SaveJson();
            if (json is null)
            {
                GD.Print($"    {generator}: the run would not save — {play.Error}");
                broken++;
                continue;
            }

            using var resumed = new RunPlayback(() => { });
            resumed.Resume(blueprint, RunSaveJson.FromJson(json), interactive: true);
            var after = MapSignature(resumed);
            var same = before == after && before.Length > 0;
            GD.Print($"    {generator}: saved and resumed — the map is "
                + (same ? "the same one" : "A DIFFERENT MAP"));
            if (!same)
                broken++;
        }
        return broken;
    }

    // The map as one string: every room, what stands in it, and every edge. Enough that a map which came back
    // with the same shape but a different fight in room four reads as a different map, because it is one.
    private static string MapSignature(RunPlayback play)
    {
        if (play.Session?.Run.Map is not { } map)
            return "";
        return string.Join("|", map.Nodes.Select(node => $"{node.Id.Value}:{node.Payload}:{string.Join(",", node.Tags)}"))
            + "##" + string.Join("|", map.Edges.Select(edge => $"{edge.From.Value}>{edge.To.Value}"));
    }

    private static int _musicProblems;

    private void ReportMusic()
    {
        var director = MusicDirector.Instance;
        if (director is null)
        {
            GD.Print("smoke-music: the director autoload is not there");
            _musicProblems = 1;
            return;
        }

        var missing = 0;
        var unlooped = 0;
        var total = 0.0;
        GD.Print("smoke-music: the files");
        foreach (var (track, file, present, loops, seconds) in director.Inventory())
        {
            total += seconds;
            if (!present)
                missing++;
            else if (!loops)
                unlooped++;
            GD.Print($"    {track,-9} {(present ? $"{seconds,6:0.0}s" : "  —   ")} "
                + $"{(present ? loops ? "loops" : "DOES NOT LOOP" : "MISSING")}  {file}");
        }

        // The document's priority list, as the cases that distinguish it from any other ordering. Act V is
        // first because it is the exception the whole table exists to state: in the gauntlet there is no
        // separate boss music, and an elite there is still Act V.
        (string Where, MusicDirector.Track Want, int Act, bool Fight, bool Boss, bool Elite, bool Shop, bool Campfire)[] cases =
        [
            ("act I map",            MusicDirector.Track.ActOne,   1, false, false, false, false, false),
            ("act II map",           MusicDirector.Track.ActTwo,   2, false, false, false, false, false),
            ("act III map",          MusicDirector.Track.ActThree, 3, false, false, false, false, false),
            ("act IV map",           MusicDirector.Track.ActFour,  4, false, false, false, false, false),
            ("act I shop",           MusicDirector.Track.Shop,     1, false, false, false, true,  false),
            ("act III campfire",     MusicDirector.Track.Campfire, 3, false, false, false, false, true),
            ("act II elite fight",   MusicDirector.Track.Elite,    2, true,  false, true,  false, false),
            ("act IV boss fight",    MusicDirector.Track.Boss,     4, true,  true,  false, false, false),
            ("standing on the boss", MusicDirector.Track.ActFour,  4, false, true,  false, false, false),
            ("won, still on it",     MusicDirector.Track.ActTwo,   2, false, true,  false, false, false),
            ("act V map",            MusicDirector.Track.ActFive,  5, false, false, false, false, false),
            ("act V final boss",     MusicDirector.Track.ActFive,  5, true,  true,  false, false, false),
            ("act V elite",          MusicDirector.Track.ActFive,  5, true,  false, true,  false, false),
        ];

        var wrong = 0;
        GD.Print("smoke-music: what plays where");
        foreach (var c in cases)
        {
            var got = MusicDirector.Cue(c.Act, c.Fight, c.Boss, c.Elite, c.Shop, c.Campfire);
            var ok = got == c.Want;
            if (!ok)
                wrong++;
            GD.Print($"    {c.Where,-22} → {got,-9} {(ok ? "" : $"EXPECTED {c.Want}")}");
        }

        _musicProblems = missing + unlooped + wrong > 0 ? 1 : 0;
        GD.Print(_musicProblems == 0
            ? $"smoke-music: all 10 tracks present and looping ({total / 60:0.0} minutes of music), "
                + $"and all {cases.Length} states pick the track the design asks for"
            : $"smoke-music: FAILED — {missing} missing, {unlooped} not looping, {wrong} wrong cue(s)");
    }

    // The two behaviours that are not visible in a table: a screen that asks for what is already playing
    // must NOT restart it, and an errand into a shop must hand the act theme back AT THE BAR IT WAS ON.
    // Both need time to pass, which is why this is the one probe here that waits for frames.
    private async System.Threading.Tasks.Task SmokeMusic()
    {
        ReportMusic();

        var director = MusicDirector.Instance;
        if (director is null || _musicProblems != 0)
        {
            GetTree().Quit(_musicProblems);
            return;
        }

        async System.Threading.Tasks.Task Beat(int frames = 30)
        {
            for (var i = 0; i < frames; i++)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        GD.Print("smoke-music: what the director does");
        director.Want(MusicDirector.Track.Title);
        GD.Print($"    title screen        → {director.LastAction}");
        await Beat();

        director.Want(MusicDirector.Track.ActOne);
        GD.Print($"    start a run         → {director.LastAction}");
        await Beat(90);

        // The same screen redrawing. The act theme must be left strictly alone.
        director.Want(MusicDirector.Track.ActOne);
        var keptPlaying = director.LastAction.Contains("already playing", StringComparison.Ordinal);
        GD.Print($"    redraw the map      → {director.LastAction} {(keptPlaying ? "" : "— SHOULD NOT HAVE CHANGED")}");

        director.Want(MusicDirector.Track.Shop);
        GD.Print($"    walk into a shop    → {director.LastAction}");
        await Beat(60);

        director.Want(MusicDirector.Track.ActOne);
        var resumed = director.LastAction.Contains("resumed at", StringComparison.Ordinal);
        GD.Print($"    leave the shop      → {director.LastAction}"
            + $" {(resumed ? "" : "— the act theme restarted from the top")}");

        // ⚠ A dummy audio driver may not advance a playback position, so "did not resume" is reported and
        // never failed on: under `--headless` there is no clock behind the sound. The claim this probe can
        // make everywhere is the one above it — that an unchanged state changes nothing.
        var headless = DisplayServer.GetName().Contains("headless");
        if (!keptPlaying)
            _musicProblems = 1;
        GD.Print(_musicProblems == 0
            ? $"smoke-music: the director holds a playing track and {(resumed ? "resumes" : "restarts")}"
                + $" the act theme after an errand{(headless && !resumed ? " (no audio clock under --headless)" : "")}"
            : "smoke-music: FAILED — a redraw restarted the music");
        GetTree().Quit(_musicProblems);
    }

    // An unfilled slot is NORMAL, so this probe cannot fail on a count — it reports one. What it does assert
    // is the rule that keeps the count honest: an upgraded card must ask for its base card's picture, or 413
    // cards would want 413 pictures instead of the 254 the table lists.
    private static void ReportArt(RunBlueprint blueprint)
    {
        var cards = blueprint.Cards.Select(c => c.Id).Where(id => !id.EndsWith('+'))
            .Distinct(StringComparer.Ordinal).ToList();
        var relics = blueprint.Relics.Select(r => r.Id).Distinct(StringComparer.Ordinal).ToList();
        // The bodies come from the manifest rather than from the encounters: it is the manifest that declares
        // a picture, and an enemy nothing offers is not a slot.
        var bodies = blueprint.Presentation.Enemies.Keys.ToList();
        // ⚠ AND THE PLAYER'S OWN. The document declares a picture for every character and this count had three
        // folders in it while the document has four — so the one slot nothing was ever going to notice was the
        // one on the very first screen of the game.
        var heroes = blueprint.Presentation.Characters.Keys.ToList();
        var filledCards = cards.Count(id => CardVisuals.CardArt(id) is not null);
        var filledRelics = relics.Count(id => CardVisuals.RelicArt(id) is not null);
        var filledBodies = bodies.Count(id => CardVisuals.EnemyArt(id) is not null);
        var filledHeroes = heroes.Count(id => CardVisuals.CharacterArt(id) is not null);
        var strays = blueprint.Cards.Select(c => c.Id).Where(id => id.EndsWith('+'))
            .Where(id => CardVisuals.SlotPath("cards", id) != CardVisuals.SlotPath("cards", id.TrimEnd('+')))
            .ToList();

        // The rooms. 294 encounters ask for five pictures, because the converter fills the slot per ACT — so
        // what is counted is the DISTINCT paths declared, the same way the card census counts a picture once
        // however many cards draw it.
        var rooms = blueprint.Presentation.Encounters.Values
            .Select(e => e.Art).Where(a => !string.IsNullOrEmpty(a)).Distinct().ToList();
        var filledRooms = rooms.Count(a => ResourceLoader.Exists($"res://assets/art/{a}"));

        GD.Print($"smoke-art: {cards.Count + relics.Count + bodies.Count + heroes.Count + rooms.Count} slots asked for "
            + $"({cards.Count} cards, {relics.Count} relics, {bodies.Count} bodies, {heroes.Count} characters, "
            + $"{rooms.Count} rooms), "
            + $"{filledCards + filledRelics + filledBodies + filledHeroes + filledRooms} filled, "
            + $"{strays.Count} upgrade(s) asking for a picture of their own");
        foreach (var art in rooms.Where(a => !ResourceLoader.Exists($"res://assets/art/{a}")).Take(2))
            GD.Print($"  waiting: assets/art/{art}");
        foreach (var id in strays.Take(5))
            GD.Print($"  STRAY {id} asks for {CardVisuals.SlotPath("cards", id)}");
        foreach (var id in cards.Where(id => CardVisuals.CardArt(id) is null).Take(2))
            GD.Print($"  waiting: assets/art/{CardVisuals.SlotPath("cards", id)}");
        foreach (var id in relics.Where(id => CardVisuals.RelicArt(id) is null).Take(2))
            GD.Print($"  waiting: assets/art/{CardVisuals.SlotPath("relics", id)}");
        foreach (var id in bodies.Where(id => CardVisuals.EnemyArt(id) is null).Take(2))
            GD.Print($"  waiting: assets/art/{CardVisuals.SlotPath("enemies", id)}");
        foreach (var id in heroes.Where(id => CardVisuals.CharacterArt(id) is null).Take(2))
            GD.Print($"  waiting: assets/art/{CardVisuals.SlotPath("characters", id)}");
    }

    // Three questions, and only the first two can fail on a count.
    //
    // ⚠ A MISSING MATERIAL IS NOT AN ERROR AT RUNTIME — `MoonvineTheme.Surface` falls back to the flat panel
    // it replaced, so a build without the files looks like D0 and never like a crash. That is exactly why it
    // needs a probe: the failure mode of this whole phase is a game that quietly looks like the phase before.
    private void ReportMaterials(RunBlueprint blueprint)
    {
        var problems = 0;

        // 1. The surfaces the theme asks for by name.
        var missing = MoonvineTheme.MaterialNames.Where(n => MoonvineTheme.Material(n) is null).ToList();
        problems += missing.Count;
        // …and the other direction: a file in the folder nothing reaches for. Not a failure — the three raw
        // tiles are the generator's own sources — but a count that drifts is how a renamed material hides.
        var onDisk = Godot.DirAccess.GetFilesAt("res://assets/materials")
            .Where(f => f.EndsWith(".png", StringComparison.Ordinal))
            .Select(f => f[..^4]).OrderBy(f => f, StringComparer.Ordinal).ToList();
        var unasked = onDisk.Except(MoonvineTheme.MaterialNames, StringComparer.Ordinal).ToList();

        GD.Print($"smoke-materials: {MoonvineTheme.MaterialNames.Count - missing.Count}"
            + $"/{MoonvineTheme.MaterialNames.Count} materials resolved"
            + $" · {onDisk.Count} file(s) in the folder, {unasked.Count} nothing asks for"
            + (unasked.Count > 0 ? $" ({string.Join(", ", unasked)})" : ""));
        foreach (var name in missing)
            GD.Print($"  MISSING assets/materials/{name}.png");

        // 2. The room each ACT is fought in — derived from the act's own rooms rather than from a list of
        // paths, because the failure worth catching is act III's fights declaring act II's picture. An act
        // must name exactly ONE background and that file must exist.
        var plan = blueprint.BuildActPlan(seed: 20260916, startingLoadout: 0, MapGenerators.Strategic);
        for (var act = 0; act < plan.Count; act++)
        {
            var declared = plan[act].Map.Nodes
                .Select(node => node.Payload)
                .OfType<EncounterRef>()
                .Select(fight => blueprint.Presentation.Encounters.GetValueOrDefault(fight.Id.Value)?.Art)
                .Where(art => !string.IsNullOrEmpty(art))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var fights = plan[act].Map.Nodes.Count(node => node.Payload is EncounterRef);
            var resolved = declared.Count(art => ResourceLoader.Exists($"res://assets/art/{art}"));
            var ok = declared.Count == 1 && resolved == 1;
            if (!ok)
                problems++;
            GD.Print($"    act {act + 1}: {fights} fight(s) declare {declared.Count} room(s), {resolved} on disk"
                + $" — {(declared.Count == 0 ? "NONE DECLARED" : string.Join(", ", declared))}"
                + (ok ? "" : declared.Count > 1 ? "  ← MORE THAN ONE ROOM FOR ONE ACT" : "  ← MISSING"));
        }

        // 3. Never bare. Built through the fight's own constructor, so what is checked is the code that shows
        // a background and not a restatement of it: the veil exists, it is opaque enough to be a veil, and it
        // is added AFTER the picture — a veil behind its picture passes every visibility check and veils
        // nothing.
        var holder = new Control();
        AddChild(holder);
        var (picture, scrim) = SessionScreen.BuildActBackdrop(holder);
        var over = scrim.GetIndex() > picture.GetIndex();
        var veiled = scrim.Color.A >= 0.5f;
        if (!over || !veiled)
            problems++;
        GD.Print($"    the veil: alpha {scrim.Color.A:0.00}, {(over ? "over" : "UNDER")} the picture"
            + $" — {(over && veiled ? "a picture is never shown bare" : "A PICTURE CAN REACH THE SCREEN BARE")}");
        holder.QueueFree();

        GD.Print(problems == 0
            ? "smoke-materials: every surface the game asks for is there, every act has its room, and the veil is over it"
            : $"smoke-materials: FAILED — {problems} problem(s)");
        GetTree().Quit(problems == 0 ? 0 : 1);
    }

    // THE OPENING, PHOTOGRAPHED AT ITS THREE BEATS. Nothing else in the battery can see it: the splash runs
    // only when nobody passed an argument, which is exactly the one case no probe is in. So this probe is the
    // opening's own, and it waits in WALL-CLOCK time rather than in frames, because what is being checked is
    // a sequence timed in seconds and a frame count says nothing about how long a fade took.
    private async System.Threading.Tasks.Task CaptureOpening()
    {
        // The beats land at 1.5 s (the studio, fully up), 4.0 s (the game's name) and 7.0 s (the title screen,
        // the last veil gone). These are WAITS, not timestamps — a timer waits from now — so they are written
        // as the gaps between the beats and the comment carries the absolute times.
        foreach (var (wait, file) in new (double Wait, string File)[]
        {
            (1.5, "user://smoke-splash-1-studio.png"),
            (2.5, "user://smoke-splash-2-game.png"),
            (3.0, "user://smoke-splash-3-title.png"),
        })
        {
            await ToSignal(GetTree().CreateTimer(wait), SceneTreeTimer.SignalName.Timeout);
            GetViewport().GetTexture().GetImage().SavePng(file);
            GD.Print($"smoke-splash: {file}");
        }
        GetTree().Quit();
    }

    private async System.Threading.Tasks.Task ArchiveShelfProbe()
    {
        var panel = ArchivePanel.Open(this);
        if (panel is null)
        {
            GD.Print("smoke-archive-shelf: THE ARCHIVE DID NOT OPEN");
            GetTree().Quit();
            return;
        }
        async System.Threading.Tasks.Task Frames(int n)
        {
            for (var i = 0; i < n; i++)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        await Frames(3);
        panel.OpenTabForProbe(ArchiveKind.Cards);
        await Frames(4);
        panel.ScrollShelfForProbe(2400);
        await Frames(3);
        var before = panel.ShelfOffset;
        var deep = Archive.Sections(ArchiveKind.Cards).First(s => s.Shelf == "General pool").Entries[3];
        panel.PickForProbe(ArchiveKind.Cards, deep.Id);
        await Frames(4);
        var after = panel.ShelfOffset;
        GD.Print($"smoke-archive-shelf: shelves {string.Join(", ", Archive.Sections(ArchiveKind.Cards).Select(s => $"{s.Shelf} {s.Entries.Count}"))}"
            + $" · scrolled to {before}, picked {deep.Name}, shelf now at {after} {(after == before && before > 0 ? "(STAYED)" : "— MOVED")}");
        GetViewport().GetTexture().GetImage().SavePng("user://smoke-archive-shelf.png");
        GD.Print("smoke: screenshot user://smoke-archive-shelf.png");
        GetTree().Quit();
    }

    private async System.Threading.Tasks.Task PaperProbe(RunBlueprint blueprint, string name, string[][] small, string[] large)
    {
        GetWindow().Size = new Vector2I(1920, 1080);
        var page = new ColorRect { Color = MoonvineTheme.Bg };
        page.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(page);
        var rows = new VBoxContainer { Position = new Vector2(12, 8) };
        rows.AddThemeConstantOverride("separation", 10);
        page.AddChild(rows);
        HBoxContainer Row()
        {
            var row = new HBoxContainer();
            row.AddThemeConstantOverride("separation", 12);
            rows.AddChild(row);
            return row;
        }
        Control Card(string id, float scale)
        {
            var card = blueprint.Cards.FirstOrDefault(c => c.Id == id);
            var look = blueprint.Presentation.Cards.GetValueOrDefault(id);
            return CardVisuals.Face(new CardVisuals.CardFace(
                Id: id,
                Title: card?.NameKey ?? id,
                Cost: card is null || card.Costs.Count == 0 ? "" : string.Join("\u00b7", card.Costs.Select(c => c.Amount)),
                Rules: look?.FlavorText ?? "",
                Rarity: look?.Rarity,
                CostTip: id,
                Dimmed: false,
                Armed: false), scale: scale);
        }
        // Hand size first (the window is 1.5 × the 1280 × 720 the screens are laid out for, as on a 1080p screen),
        // then four of them larger, where the hand's pen strokes can be checked.
        for (var r = 0; r < small.Length; r++)
        {
            var row = Row();
            foreach (var id in small[r])
                row.AddChild(Card(id, 1f));
            if (r == small.Length - 1)
                row.AddChild(CardVisuals.Back());
        }
        var big = Row();
        foreach (var id in large)
            big.AddChild(Card(id, 1.5f));
        for (var i = 0; i < 6; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GetViewport().GetTexture().GetImage().SavePng($"user://{name}.png");
        GD.Print($"{name}: screenshot user://{name}.png");
        GetTree().Quit();
    }

    private async System.Threading.Tasks.Task SmokeShells(GameHost host)
    {
        async System.Threading.Tasks.Task Shot(string file)
        {
            for (var i = 0; i < 4; i++)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            GetViewport().GetTexture().GetImage().SavePng(file);
        }
        string[] files = ["user://metastate.json", "user://shell-statement.json"];
        var backup = files.ToDictionary(f => f, f => Godot.FileAccess.FileExists(f) ? Godot.FileAccess.GetFileAsString(f) : null);
        var lines = new List<string>();
        var ok = true;
        void Check(bool passed, string what)
        {
            lines.Add($"  {(passed ? "ok  " : "FAIL")} {what}");
            ok &= passed;
        }
        try
        {
            var meta = host.Meta;
            foreach (var flag in meta.Flags.Where(f => f.StartsWith("bnb.shells", StringComparison.Ordinal) || f.StartsWith("bnb.mod.", StringComparison.Ordinal)).ToList())
                meta.ClearFlag(flag);
            foreach (var counter in meta.Counters.Keys.Where(c => c.StartsWith("bnb.shells", StringComparison.Ordinal)).ToList())
                meta.SetCounter(counter, 0);
            host.SaveMeta(meta);
            Godot.DirAccess.RemoveAbsolute(ProjectSettings.GlobalizePath("user://shell-statement.json"));

            RunModifier M(string id) => Shells.Find(id)!;
            Check(Shells.Payout([], 0).Total == 1, "a plain win pays 1");
            Check(Shells.Payout([M("overtime"), M("statute_of_limitations"), M("spite_filing"), M("strict_filing"), M("inherited_debt")], 0).Total == 6,
                "all five bad ones: 1 + 6, capped at 6");
            Check(Shells.Payout([M("second_opinion"), M("signing_bonus")], 0).Total == 0, "two good ones: never below 0");
            Check(Shells.Payout([M("overtime")], 2).Total == 5, "third win in a row with Overtime: 1 + 2 + 2 = 5");
            Check(Shells.Payout([M("overtime"), M("statute_of_limitations"), M("spite_filing"), M("strict_filing"), M("inherited_debt")], 3).Total == 9,
                "the streak comes on top of the cap");

            SafeDepositPanel.Tab = "shells";
            SafeDepositPanel.Open(this, host);
            await Shot("user://smoke-shells-sealed.png");
            Check(!Shells.IsOpen(host.Meta) && (FindChild("ShellBalance", true, false) as Label)?.Text == "Sealed", "the box is sealed before the first win");
            GetNodeOrNull(SafeDepositPanel.OverlayName)?.Free();
            NewRunPanel.Open(this, (_, _) => { }, null, host, "lieutenant");
            await Shot("user://smoke-shells-newrun-sealed.png");
            Check(FindChild("ModifierSwitches", true, false) is null, "no modifier switches before the first win");
            GetNodeOrNull(NewRunPanel.OverlayName)?.Free();

            var first = Shells.Book(host, "lieutenant", "The Lieutenant", true, []);
            Check(first?.Total == 1 && Shells.IsOpen(host.Meta) && Shells.Balance(host.Meta) == 1 && Shells.Streak(host.Meta, "lieutenant") == 1,
                "the first win pays 1 shell and opens the box");
            var second = Shells.Book(host, "lieutenant", "The Lieutenant", true, []);
            Check(second?.Total == 2 && Shells.Balance(host.Meta) == 3 && Shells.Streak(host.Meta, "lieutenant") == 2, "the second win in a row pays 2");
            Shells.Book(host, "lieutenant", "The Lieutenant", false, []);
            Check(Shells.Balance(host.Meta) == 3 && Shells.Streak(host.Meta, "lieutenant") == 0, "a loss pays nothing and ends the streak");
            Shells.Book(host, "lieutenant", "The Lieutenant", true, []);
            Check(Shells.Balance(host.Meta) == 4 && Shells.Streak(host.Meta, "lieutenant") == 1, "the next win starts a new streak");

            var ready = Shells.Catalog.Where(m => Shells.IsReady(host.Blueprint, m)).ToList();
            var unready = Shells.Catalog.FirstOrDefault(m => !Shells.IsReady(host.Blueprint, m));
            if (unready is not null)
                Check(!Shells.Buy(host, unready) && Shells.Balance(host.Meta) == 4, $"{unready.Name} is not built and cannot be bought");
            if (ready.FirstOrDefault(m => m.Price <= Shells.Balance(host.Meta)) is { } buyable)
            {
                Check(Shells.Buy(host, buyable) && Shells.Owns(host.Meta, buyable) && Shells.Balance(host.Meta) == 4 - buyable.Price,
                    $"{buyable.Name} bought for {buyable.Price}");
                Shells.Choose(host, buyable, true);
                Shells.Arm(host, daily: false);
                var armed = Shells.ForRun(host.Blueprint, host.Meta);
                Check(armed.Characters.All(c => c.Start.StartingRelics.Contains(buyable.RelicId)), $"an armed run starts with {buyable.RelicId}");
                Shells.Disarm(host);
                Check(ReferenceEquals(Shells.ForRun(host.Blueprint, host.Meta), host.Blueprint), "disarmed, the next run is untouched");
                Shells.Arm(host, daily: true);
                Check(ReferenceEquals(Shells.ForRun(host.Blueprint, host.Meta), host.Blueprint), "today's run plays without modifiers");
                Shells.Disarm(host);
            }
            lines.Add($"  ({ready.Count} of {Shells.Catalog.Count} modifiers built)");

            // A real run with every built modifier switched on: what each does to the start and the first fight.
            meta = host.Meta;
            meta.SetCounter(Shells.BalanceCounter, 100);
            host.SaveMeta(meta);
            foreach (var modifier in ready)
            {
                Shells.Buy(host, modifier);
                Shells.Choose(host, modifier, true);
            }
            Shells.Arm(host, daily: false);
            var plainHealth = host.Blueprint.Characters.First(c => c.Id == "lieutenant").Start.MaxHealth;
            host.StartNewRun(seed: 4242, "lieutenant");
            var run = host.Play?.Session?.Run;
            Check(run is not null && Shells.OfRun(run).Count == ready.Count, $"the run carries its {ready.Count} modifier(s) as run flags");
            Check(!Shells.Chosen(host.Meta, host.Blueprint).Any(m => host.Meta.HasFlag("bnb.mod.run." + m.Id)), "the profile let go of them after the start");
            if (run is not null)
            {
                var relics = run.Relics.Select(r => r.Definition.Id.Value).ToList();
                Check(ready.All(m => relics.Contains(m.RelicId)), $"the run wears {string.Join(", ", ready.Select(m => m.RelicId))}");
                if (ready.Any(m => m.Id == "glass_seal"))
                    Check(run.Health.Max == plainHealth - plainHealth / 2 && run.Health.Current == run.Health.Max,
                        $"Glass Seal: max HP {plainHealth} → {run.Health.Max}");
                if (ready.Any(m => m.Id == "inherited_debt"))
                    Check(run.Deck.Count(c => c.DefinitionId.value == "tomb_curse") == 2, "Inherited Debt: two curses in the deck");
                if (ready.Any(m => m.Id == "signing_bonus"))
                    Check(relics.Count(id => !id.StartsWith("mod_", StringComparison.Ordinal)) > host.Blueprint.Characters.First(c => c.Id == "lieutenant").Start.StartingRelics.Count,
                        $"Signing Bonus: an extra relic ({string.Join(", ", relics.Where(id => !id.StartsWith("mod_", StringComparison.Ordinal)))})");
                if (ready.Any(m => m.Id == "overtime") && host.Play is { } play)
                {
                    var strength = -1;
                    for (var step = 0; step < 400 && strength < 0; step++)
                    {
                        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                        var session = play.Session!;
                        if (play.CombatDriver?.Current is { IsHeroTurn: true } fight)
                            strength = fight.State.Combatants.Where(c => c.Id != fight.HeroId && c.IsAlive)
                                .Select(c => c.Statuses.Where(st => st.DefinitionId.value == "strength").Sum(st => st.Stacks)).DefaultIfEmpty(0).Min();
                        else if (session.IsAwaitingNodeChoice)
                            session.PickNode((session.PendingNodeChoices.FirstOrDefault(n => n.Payload is RogueDeck.Run.EncounterRef) ?? session.PendingNodeChoices[0]).Id.Value);
                        else if (session.IsAwaitingInterlude)
                            session.Continue();
                        else if (session.IsAwaitingChoice)
                            session.Pick(session.PendingChoices[0].Id);
                        else if (session.IsAwaitingEntities)
                            session.PickEntities([0]);
                    }
                    Check(strength == 1, $"Overtime: every enemy of the first Act I fight has 1 Strength (weakest has {strength})");
                }
            }
            host.AbandonRunInMemory();
            await Shot("user://smoke-shells-run.png");

            SafeDepositPanel.Open(this, host);
            await Shot("user://smoke-shells-box.png");
            GetNodeOrNull(SafeDepositPanel.OverlayName)?.Free();
            NewRunPanel.Open(this, (_, _) => { }, null, host, "lieutenant");
            await Shot("user://smoke-shells-newrun.png");
            Check(FindChild("ModifierPayout", true, false) is Label { Text.Length: > 0 } || ready.Count == 0, "the run sheet shows the payout");
            GetNodeOrNull(NewRunPanel.OverlayName)?.Free();
        }
        finally
        {
            foreach (var (file, text) in backup)
            {
                if (text is null)
                    Godot.DirAccess.RemoveAbsolute(ProjectSettings.GlobalizePath(file));
                else
                    using (var f = Godot.FileAccess.Open(file, Godot.FileAccess.ModeFlags.Write))
                        f?.StoreString(text);
            }
        }
        GD.Print("smoke-shells:\n" + string.Join("\n", lines) + $"\nsmoke-shells: {(ok ? "PASS" : "FAIL")}");
        GetTree().Quit(ok ? 0 : 1);
    }

    private async System.Threading.Tasks.Task SmokeProgression(GameHost host)
    {
        async System.Threading.Tasks.Task Shot(string file)
        {
            for (var i = 0; i < 4; i++)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            GetViewport().GetTexture().GetImage().SavePng(file);
        }
        string[] files = ["user://metastate.json", "user://shell-statement.json"];
        var backup = files.ToDictionary(f => f, f => Godot.FileAccess.FileExists(f) ? Godot.FileAccess.GetFileAsString(f) : null);
        var lines = new List<string>();
        var ok = true;
        void Check(bool passed, string what)
        {
            lines.Add($"  {(passed ? "ok  " : "FAIL")} {what}");
            ok &= passed;
        }
        try
        {
            var lt = CardProgression.For(host.Blueprint, "lieutenant");
            Check(lt is { StartCards.Count: 30, Boosters.Count: 12 }, "the game document carries the Lieutenant's progression");
            if (lt is null)
                throw new InvalidOperationException("no progression");
            var meta = host.Meta;
            foreach (var flag in meta.Flags.Where(f => f.StartsWith("bnb.booster.", StringComparison.Ordinal) || f.StartsWith(CardProgression.LockPrefix, StringComparison.Ordinal)).ToList())
                meta.ClearFlag(flag);
            meta.SetCounter("bnb.xp.lieutenant", 0);
            host.SaveMeta(meta);

            Check(CardProgression.LevelOf(lt, 0) == 1 && CardProgression.LevelOf(lt, 29) == 1 && CardProgression.LevelOf(lt, 30) == 2
                && CardProgression.LevelOf(lt, 1350) == 13, "levels: 30 XP for level 2, 1350 for level 13");
            Check(CardProgression.Locked(host.Meta, lt).Count == 50 + 9, "a fresh profile owns the start: 50 cards and 9 relics are locked");

            // A lost Act I run: 14 rooms, 1 elite, no boss.
            var gain = CardProgression.Book(host, "lieutenant", 14, 1, 0, won: false);
            Check(gain is { Total: 17, LevelBefore: 1, LevelAfter: 1 }, $"a lost run pays its progress ({gain?.Total} XP)");
            gain = CardProgression.Book(host, "lieutenant", 16, 2, 1, won: false);
            Check(gain is { Total: 32, LevelAfter: 2 } && CardProgression.Xp(host.Meta, "lieutenant") == 49, "the next run reaches level 2");
            var first = lt.Boosters[0];
            Check(CardProgression.IsEarned(host.Meta, lt, first) && !CardProgression.IsOpened(host.Meta, lt, first)
                && !CardProgression.IsEarned(host.Meta, lt, lt.Boosters[1]), "drawer 2 is earned and still sealed, drawer 3 is not");

            // A normal run is held to the start set while drawer 2 is sealed.
            CardProgression.Arm(host, "lieutenant", daily: false);
            host.StartNewRun(seed: 777, "lieutenant");
            CardProgression.Disarm(host);
            var run = host.Play?.Session?.Run;
            var sealedCard = first.Cards[0];
            var startCard = lt.StartCards[0];
            Check(run is not null && !RogueDeck.Run.CharacterContent.Allows(run, sealedCard) && RogueDeck.Run.CharacterContent.Allows(run, startCard),
                $"the run never offers {sealedCard} and does offer {startCard}");
            Check(!host.Meta.Flags.Any(f => f.StartsWith(CardProgression.LockPrefix, StringComparison.Ordinal)), "the profile let go of the locks after the start");
            host.AbandonRunInMemory();

            // A trial plays the full pool.
            host.StartTrial(1);
            var trial = host.Play?.Session?.Run;
            Check(trial is not null && RogueDeck.Run.CharacterContent.Allows(trial, sealedCard), "a trial offers every card");
            host.AbandonRunInMemory();

            Check(CardProgression.Open(host, lt, first) && CardProgression.OwnedCards(host.Meta, lt).Contains(sealedCard), "breaking the seal of drawer 2 owns its cards");
            Check(!CardProgression.Open(host, lt, lt.Boosters[1]), "drawer 3 cannot be opened before level 3");
            CardProgression.Arm(host, "lieutenant", daily: false);
            host.StartNewRun(seed: 778, "lieutenant");
            CardProgression.Disarm(host);
            run = host.Play?.Session?.Run;
            Check(run is not null && RogueDeck.Run.CharacterContent.Allows(run, sealedCard), $"the next run offers {sealedCard}");
            host.AbandonRunInMemory();
            CardProgression.Arm(host, "lieutenant", daily: true);
            Check(!host.Meta.Flags.Any(f => f.StartsWith(CardProgression.LockPrefix, StringComparison.Ordinal)), "today's run plays the full pool");
            CardProgression.Disarm(host);

            meta = host.Meta;
            meta.SetCounter("bnb.xp.lieutenant", 200);
            host.SaveMeta(meta);
            SafeDepositPanel.Tab = "drawers";
            SafeDepositPanel.Open(this, host);
            await Shot("user://smoke-progression-drawers.png");
            Check(FindChild($"OpenBooster_lieutenant_{lt.Boosters[1].Level}", true, false) is Button, "the box offers to break the next earned seal");

            // BREAKING A SEAL opens the folder on its own screen and turns the cards one by one (BoosterOpening).
            if (FindChild($"OpenBooster_lieutenant_{lt.Boosters[1].Level}", true, false) is Button seal)
            {
                seal.EmitSignal(BaseButton.SignalName.Pressed);
                await ToSignal(GetTree().CreateTimer(1.35), SceneTreeTimer.SignalName.Timeout);
                await Shot("user://smoke-progression-booster-turning.png");
                var opening = GetTree().Root.FindChild(BoosterOpening.OverlayName, true, false);
                Check(opening is not null, "breaking the seal opens the folder on a screen of its own");
                var waited = 0.0;
                while (opening?.FindChild("BoosterDone", true, false) is Button { Disabled: true } && waited < 12)
                {
                    await ToSignal(GetTree().CreateTimer(0.25), SceneTreeTimer.SignalName.Timeout);
                    waited += 0.25;
                }
                await ToSignal(GetTree().CreateTimer(0.5), SceneTreeTimer.SignalName.Timeout);
                await Shot("user://smoke-progression-booster-open.png");
                Check(opening?.FindChild("BoosterDone", true, false) is Button { Disabled: false } done && done.GetParent() is not null,
                    $"every card is turned and the folder can be filed ({waited:0.0} s)");
                (opening?.FindChild("BoosterDone", true, false) as Button)?.EmitSignal(BaseButton.SignalName.Pressed);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                Check(GetTree().Root.FindChild(BoosterOpening.OverlayName, true, false) is null
                    && CardProgression.IsOpened(host.Meta, lt, lt.Boosters[1]), "filing it closes the screen; the drawer stays opened");
            }
            GetNodeOrNull(SafeDepositPanel.OverlayName)?.Free();

            // THE RUN'S XP AS A BAR: 170 XP into the profile, then a run that pays 49 and crosses into level 5.
            meta = host.Meta;
            meta.SetCounter("bnb.xp.lieutenant", 170);
            host.SaveMeta(meta);
            var paid = CardProgression.Book(host, "lieutenant", 20, 3, 2, won: false)!;
            var sheet = new PanelContainer { Name = "XpProbeSheet", CustomMinimumSize = new Vector2(760, 0) };
            sheet.AddThemeStyleboxOverride("panel", MoonvineTheme.WoodPanel(rim: true));
            var pad = new MarginContainer();
            foreach (var side in new[] { "margin_left", "margin_right", "margin_top", "margin_bottom" })
                pad.AddThemeConstantOverride(side, 26);
            sheet.AddChild(pad);
            pad.AddChild(new ExperienceBar(lt, paid, CardProgression.Xp(host.Meta, "lieutenant")));
            var holder = new CenterContainer { Name = "XpProbe" };
            holder.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            holder.AddChild(sheet);
            AddChild(holder);
            await ToSignal(GetTree().CreateTimer(0.5), SceneTreeTimer.SignalName.Timeout);
            await Shot("user://smoke-progression-xp-filling.png");
            await ToSignal(GetTree().CreateTimer(2.0), SceneTreeTimer.SignalName.Timeout);
            await Shot("user://smoke-progression-xp.png");
            var news = holder.FindChild("XpNews", true, false) as Label;
            Check(paid.LevelAfter > paid.LevelBefore && news?.Text.Contains($"Level {paid.LevelAfter}") == true,
                $"the bar crosses level {paid.LevelBefore} → {paid.LevelAfter} and says so ({paid.Total} XP)");
            holder.Free();
        }
        finally
        {
            foreach (var (file, text) in backup)
            {
                if (text is null)
                    Godot.DirAccess.RemoveAbsolute(ProjectSettings.GlobalizePath(file));
                else
                    using (var f = Godot.FileAccess.Open(file, Godot.FileAccess.ModeFlags.Write))
                        f?.StoreString(text);
            }
        }
        GD.Print("smoke-progression:\n" + string.Join("\n", lines) + $"\nsmoke-progression: {(ok ? "PASS" : "FAIL")}");
        GetTree().Quit(ok ? 0 : 1);
    }

    private async System.Threading.Tasks.Task SmokeTrials(GameHost host)
    {
        async System.Threading.Tasks.Task Shot(string file)
        {
            for (var i = 0; i < 4; i++)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            GetViewport().GetTexture().GetImage().SavePng(file);
        }
        await Shot("user://smoke-trials-menu.png");
        var menuTrials = FindChildren("TrialButton*", nameof(Button), owned: false).Count;
        var entry = FindChild("TrialsButton", recursive: true, owned: false) as Button;
        entry?.EmitSignal(BaseButton.SignalName.Pressed);
        await Shot("user://smoke-trials-sheet.png");
        var tabs = FindChildren("TrialAct?", nameof(Button), owned: false).Cast<Button>().ToList();
        string Listed() => string.Join(",", FindChildren("TrialEncounter_*", nameof(Button), owned: false).Take(2).Select(n => n.Name.ToString()));
        var before = Listed();
        var other = tabs.FirstOrDefault(t => !t.ButtonPressed);
        if (other is not null)
            other.ButtonPressed = true;   // as a click does: the group lets the others go
        await Shot("user://smoke-trials-other.png");
        var after = Listed();
        var lit = tabs.Where(t => t.ButtonPressed).Select(t => t.Text).ToList();
        var ok = entry is not null && menuTrials == 0 && tabs.Count == TrialPanel.Acts(host).Count
            && (other is null || (before != after && lit.Count == 1 && lit[0] == other.Text));
        GD.Print($"smoke-trials: one Trials entry={entry is not null}, per-act menu buttons={menuTrials}, "
            + $"tabs={string.Join(" ", tabs.Select(t => t.Text))}, switched to {other?.Text ?? "—"}: {before} → {after} · {(ok ? "ok" : "FAIL")}");
        GetTree().Quit(ok ? 0 : 1);
    }

    private async System.Threading.Tasks.Task CaptureThenQuit(string file)
    {
        for (var i = 0; i < 4; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GetViewport().GetTexture().GetImage().SavePng(file);
        GD.Print($"smoke: screenshot {file}");
        GetTree().Quit();
    }

    private async System.Threading.Tasks.Task SmokeBugReport()
    {
        for (var i = 0; i < 4; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

        OpenBugReport();
        var panel = GetNodeOrNull(BugReportPanel.OverlayName)
            ?.FindChild(nameof(BugReportPanel), recursive: true, owned: false) as BugReportPanel;
        if (panel is null)
        {
            GD.Print("smoke-bug: the window did not open");
            GetTree().Quit();
            return;
        }
        panel.Fill("--smoke-bug probe: not a real report. (Sent to prove the window, the four "
            + "attachments and the upload; a real one says what actually went wrong.)");
        for (var i = 0; i < 3; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GetViewport().GetTexture().GetImage().SavePng("user://smoke-bug.png");

        GD.Print($"smoke-bug: webhook={(BugReport.Webhook() is null ? "none (local only)" : "configured")}");
        await panel.Submit();
        for (var i = 0; i < 3; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GetViewport().GetTexture().GetImage().SavePng("user://smoke-bug-sent.png");

        ReportFolders();
        GD.Print("smoke: screenshot user://smoke-bug.png + user://smoke-bug-sent.png");
        GetTree().Quit();
    }

    // What a report is made of, on disk: the probe's real assertion. A window that looks right and writes an
    // empty folder has reported nothing.
    private static void ReportFolders()
    {
        if (DirAccess.Open(BugReport.Folder) is not { } dir)
        {
            GD.Print($"smoke-bug: NO FOLDER at {BugReport.Folder}");
            return;
        }
        var folders = dir.GetDirectories();
        GD.Print($"smoke-bug: {folders.Length} report(s) kept (at most {BugReport.KeepFolders})");
        foreach (var folder in folders[^System.Math.Min(1, folders.Length)..])
        {
            var path = $"{BugReport.Folder}/{folder}";
            var files = DirAccess.Open(path)?.GetFiles() ?? [];
            var sizes = files.Select(f =>
            {
                using var file = Godot.FileAccess.Open($"{path}/{f}", Godot.FileAccess.ModeFlags.Read);
                return $"{f} {file?.GetLength() ?? 0}B";
            });
            GD.Print($"  {folder}: {files.Length} files — {string.Join(" · ", sizes)}");
        }
    }

    private async System.Threading.Tasks.Task CaptureTitleThenQuit()
    {
        for (var i = 0; i < 3; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        GetViewport().GetTexture().GetImage().SavePng("user://smoke-title.png");
        GD.Print("smoke: screenshot user://smoke-title.png");
        GetTree().Quit();
    }

    private void BuildTitle(GameHost host)
    {
        GetNodeOrNull("TitleBody")?.QueueFree();
        // ⚠ THE MENU HAS TO FIT A 1280 × 720 CANVAS. Hung 90 px below the centre, the quiet row (report a bug,
        // credits) and the player's name lay below the bottom edge, and a sixth main button (History) ran off
        // the right one. So the title and its numbers move up, and the body is as wide as its widest row.
        if (GetNodeOrNull<Label>("Title") is { } heading)
        {
            heading.OffsetTop = -250;
            heading.OffsetBottom = -210;
        }
        if (GetNodeOrNull<Label>("Stats") is { } stats)
        {
            stats.OffsetTop = -196;
            stats.OffsetBottom = -166;
        }
        // THE CLOSED-ALPHA RANKING, in the top-right corner beside the title — beside, not in the way: the menu is
        // what a player came for, the board is what they read on the way.
        GetNodeOrNull("AlphaRanking")?.QueueFree();
        var ranking = new AlphaRanking { Name = "AlphaRanking" };
        ranking.SetAnchorsPreset(LayoutPreset.TopRight);
        ranking.OffsetLeft = -262 - 16;
        ranking.OffsetRight = -16;
        ranking.OffsetTop = 16;
        AddChild(ranking);

        // THE BUILD, bottom-left and quiet: the first thing to ask a tester who reports something is which build
        // they are holding, and the answer should be on the screen they see first.
        GetNodeOrNull("BuildVersion")?.QueueFree();
        var build = new Label
        {
            Name = "BuildVersion",
            Text = $"closed alpha · v{ProjectSettings.GetSetting("application/config/version", "").AsString()}",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        build.SetAnchorsPreset(LayoutPreset.BottomLeft);
        build.OffsetLeft = 16;
        build.OffsetTop = -34;
        build.OffsetBottom = -12;
        build.AddThemeFontSizeOverride("font_size", 13);
        build.AddThemeColorOverride("font_color", MoonvineTheme.TextMuted);
        AddChild(build);

        var root = new VBoxContainer { Name = "TitleBody" };
        root.SetAnchorsPreset(LayoutPreset.Center);
        root.CustomMinimumSize = new Vector2(960, 0);
        root.AddThemeConstantOverride("separation", 16);
        root.Position += new Vector2(-480, -140); // below the scene's Title/Stats labels
        AddChild(root);

        // THE ROSTER IS NOT ON THE TITLE ANY MORE (user, 2026-10-23): "New run" opens the character screen
        // (CharacterSelectPanel), where every character stands and the locked ones say how they are earned.
        var body = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        body.AddThemeConstantOverride("separation", 32);
        root.AddChild(body);

        // A character earned since the menu last spoke: said once, here — above the title, so the menu below keeps
        // its place on a 720-px screen.
        GetNodeOrNull("UnlockNews")?.QueueFree();
        var fresh = CharacterUnlocks.Unannounced(host);
        if (fresh.Count > 0)
        {
            var news = new Label
            {
                Name = "UnlockNews",
                Text = string.Join("\n", fresh.Select(c => $"New character unlocked: {c.Start.HeroName ?? c.Id} can now be chosen.")),
                HorizontalAlignment = HorizontalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            news.SetAnchorsPreset(LayoutPreset.TopWide);
            news.OffsetTop = 48;
            news.AddThemeFontSizeOverride("font_size", 18);
            news.AddThemeColorOverride("font_color", MoonvineTheme.Accent);
            AddChild(news);
            CharacterUnlocks.Announced(host, fresh);
        }

        // ── actions ──────────────────────────────────────────────────────────────
        // ONE COLUMN, NOT ONE ROW (user, 2026-09-28): eight buttons side by side outgrew the 960-px body and cut
        // "Quit" off. A column of equal widths shows every one of them and reads top to bottom in the order a
        // player needs them. The widths below are only minimums; the column sets them all to MenuButtonWidth.
        var actions = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        actions.AddThemeConstantOverride("separation", 6);
        actions.SizeFlagsVertical = SizeFlags.ShrinkBegin;
        actions.CustomMinimumSize = new Vector2(MenuButtonWidth, 0);

        var start = new Button { Text = "New run", Name = "NewRunButton", CustomMinimumSize = new Vector2(160, 44) };
        start.Pressed += () => ChooseCharacter(host);
        actions.AddChild(start);

        // THE TUTORIALS are offered on the character screen — the first time a character is taken, and from its
        // Tutorial button after that — rather than as a menu item of their own.

        // PLAY TOGETHER (multiplayer): host a table or join one; the run begins for everyone at the host's word.
        var together = new Button { Text = "Play together", Name = "PlayTogetherButton", CustomMinimumSize = new Vector2(160, 44) };
        together.TooltipText = "Up to four players, one run, a hero each.";
        together.Pressed += () => LobbyPanel.Open(this, GoToSession, host.AvailableCharacters.FirstOrDefault()?.Id);
        actions.AddChild(together);

        if (host.HasSave)
        {
            var resume = new Button { Text = "Continue run", Name = "ContinueButton", CustomMinimumSize = new Vector2(160, 44) };
            resume.Pressed += () =>
            {
                if (host.ResumeRun())
                    GoToSession();
            };
            actions.AddChild(resume);
        }

        // THE ENCOUNTER TRIALS (GameHost.StartTrial): every fight of an act in turn, the Lieutenant mended after each —
        // a balance instrument played by hand, one save slot per act. A later act opens on the deck an average run
        // would bring to its door. ONE entry for all of them (user, 2026-11-17; one per act made the menu
        // unreadable): TrialPanel carries a tab per act, asks whether to walk the full act or one of its fights on
        // its own, and offers to continue either. An act with a trial in the game document shows up there by itself.
        // ⚠ Trials stand outside the progression: whatever the player owns, they play the full pool.
        // THE SAFE DEPOSIT BOX: the player's own box between runs — shells, statement, run modifiers (Shells).
        var box = new Button { Text = "Safe Deposit Box", Name = "SafeDepositButton", CustomMinimumSize = new Vector2(180, 44) };
        box.TooltipText = Shells.IsOpen(host.Meta)
            ? $"{Shells.Balance(host.Meta)} shell(s). Buy run modifiers with them."
            : "Sealed until your first won run.";
        box.Pressed += () => SafeDepositPanel.Open(this, host);
        actions.AddChild(box);

        if (TrialPanel.Acts(host).Count > 0)
        {
            var trials = new Button { Text = "Trials", Name = "TrialsButton", CustomMinimumSize = new Vector2(160, 44) };
            trials.TooltipText = "The encounter trials, act by act, as the Lieutenant: the full act or one fight on its own. "
                + "Every fight is written down for the balance.";
            trials.Pressed += () => TrialPanel.Open(this, host, GoToSession);
            actions.AddChild(trials);
        }

        // THE ARCHIVE IS A MAIN-MENU ITEM, not a thing inside Settings. It is not a preference — it is the
        // one part of the game that survives a run, and the only reason to open the game without playing it.
        var archive = new Button { Text = "Archive", CustomMinimumSize = new Vector2(140, 44) };
        archive.TooltipText = "Everything you have met, kept between runs.";
        archive.Pressed += () => OpenArchive();
        actions.AddChild(archive);

        // THE RECIPE BOOK is a tab of the archive (user, 2026-10-23), not a menu item of its own.

        // THE COMPENDIUM beside it: the rules of the game, which a new player needs before the first fight.
        var compendium = new Button { Text = "Compendium", CustomMinimumSize = new Vector2(140, 44) };
        compendium.TooltipText = "Every effect and status in the game, in plain words with an example.";
        compendium.Pressed += () => CompendiumPanel.Open(this);
        actions.AddChild(compendium);

        // THE PLAYER'S OWN RUNS, a main-menu item of its own beside the archive: the archive is what the game
        // holds, this is what the player did with it.
        var history = new Button { Text = "History", CustomMinimumSize = new Vector2(140, 44) };
        history.TooltipText = "Every run you have played, and the numbers across them.";
        history.Pressed += () => HistoryPanel.Open(this, seed =>
        {
            GetNodeOrNull(HistoryPanel.OverlayName)?.QueueFree();
            ChooseCharacter(host, seed);
        });
        actions.AddChild(history);

        var settings = new Button { Text = "Settings", CustomMinimumSize = new Vector2(140, 44) };
        settings.Pressed += OpenSettings;
        actions.AddChild(settings);

        var quit = new Button { Text = "Quit", CustomMinimumSize = new Vector2(120, 44) };
        quit.Pressed += () => GetTree().Quit();
        actions.AddChild(quit);
        foreach (var button in actions.GetChildren().OfType<Button>())
            button.CustomMinimumSize = new Vector2(MenuButtonWidth, 40);
        body.AddChild(actions);
        if (PlayerIdentity.Name is { } player)
        {
            var who = MutedLabel($"Playing as {player}");
            who.HorizontalAlignment = HorizontalAlignment.Center;
            root.AddChild(who);
        }

        // THE TITLE SCREEN IS WHERE THE MUSIC STARTS, and the only screen that can put it back once a run
        // has ended. Asked for here rather than in _Ready because the probes above return before this point
        // — a headless census should not start a four-minute orchestral loop it will never hear.
        MusicDirector.Instance?.Want(MusicDirector.Track.Title);

        // A QUIETER SECOND ROW, on purpose. Reporting a bug is not one of the four things anybody came to this
        // screen to do, so it does not get a button the size of "New run" — but it has to be reachable with no
        // run at all, because the bug that stops somebody from starting one can only be reported from here.
        var aside = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        var bug = new Button
        {
            Text = "Report a bug",
            Flat = true,
            CustomMinimumSize = new Vector2(0, 32),
            TooltipText = "Send what went wrong, with your save and a picture of the screen.",
        };
        bug.AddThemeColorOverride("font_color", MoonvineTheme.TextMuted);
        bug.Pressed += OpenBugReport;
        aside.AddChild(bug);

        // CREDITS BELONG ON THE MAIN MENU and nowhere else — every track in the game is used under a licence
        // that asks for attribution, so this button is a condition of shipping the music, not a nicety. It
        // keeps the quiet row for the same reason the bug button does: nobody came here to read it, but it
        // has to be findable without starting a run.
        var credits = new Button
        {
            Text = "Credits",
            Flat = true,
            CustomMinimumSize = new Vector2(0, 32),
            TooltipText = "The music in this game, and who made it.",
        };
        credits.AddThemeColorOverride("font_color", MoonvineTheme.TextMuted);
        credits.Pressed += OpenCredits;
        aside.AddChild(credits);

        // RESET PROFILE (user, 2026-11-19): the whole game back to zero, see ProfileReset. Quiet like the two
        // beside it, and asked twice: nothing brings an erased profile back.
        var reset = new Button
        {
            Text = "Reset profile",
            Name = "ResetProfileButton",
            Flat = true,
            CustomMinimumSize = new Vector2(0, 32),
            TooltipText = "Start the game from zero: unlocks, levels, cards, shells, archive and history.",
        };
        reset.AddThemeColorOverride("font_color", MoonvineTheme.TextMuted);
        reset.Pressed += () => ConfirmProfileReset(host);
        aside.AddChild(reset);
        root.AddChild(aside);
    }

    private void ConfirmProfileReset(GameHost host)
    {
        var dialog = new ConfirmationDialog
        {
            Title = "Reset profile",
            DialogText = "This erases everything you have earned: unlocked characters, levels and sealed folders, "
                + "owned cards and relics, shells and modifiers, the archive, the recipe book, the run history and "
                + "the run in progress.\n\nSettings and your player name stay. It cannot be undone.",
            OkButtonText = "Erase everything",
            CancelButtonText = "Keep it",
            DialogAutowrap = true,
            MinSize = new Vector2I(520, 0),
        };
        dialog.GetOkButton().AddThemeColorOverride("font_color", MoonvineTheme.Harm);
        dialog.Confirmed += () =>
        {
            ProfileReset.EraseAll(host);
            Rebuild();
        };
        dialog.Canceled += dialog.QueueFree;
        dialog.Confirmed += dialog.QueueFree;
        AddChild(dialog);
        dialog.PopupCentered();
    }

    private static Label MutedLabel(string text)
    {
        var label = new Label { Text = text };
        label.AddThemeColorOverride("font_color", MoonvineTheme.TextMuted);
        return label;
    }

    // Redraw after a selection change: BuildTitle frees and rebuilds only the TitleBody container.
    private void Rebuild() => BuildTitle(GameHost.Instance);

    private void OpenSettings()
    {
        if (GetNodeOrNull("SettingsOverlay") is not null)
            return;
        BugReport.Remember(GetViewport());   // before the veil — see BugReport.Remember
        var overlay = SettingsPanel.Overlay(
            () => GetNodeOrNull("SettingsOverlay")?.QueueFree(),
            OpenBugReport);
        overlay.Name = "SettingsOverlay";
        AddChild(overlay);
    }

    private ArchivePanel? OpenArchive() => ArchivePanel.Open(this);

    // "New run ▸", and "Play this seed again" from the history: first who, then the run (with the seed filled in).
    private void ChooseCharacter(GameHost host, int? seed = null) =>
        CharacterSelectPanel.Open(this, host,
            character => OpenNewRun(host, character, seed),
            character =>
            {
                host.StartTutorial(character);
                if (host.Play?.Error is null)
                    GoToSession();
            });

    private void OpenNewRun(GameHost host, string character, int? seed = null) =>
        NewRunPanel.Open(this, (generator, chosen) =>
        {
            host.StartNewRun(seed: chosen ?? RunSeeds.Random(), character, mapGenerator: generator,
                modifiers: true, daily: chosen == RunSeeds.Daily(DateTime.UtcNow));
            GoToSession();
        }, seed, host, character);

    // WHO ARE YOU — asked once per machine (PlayerIdentity). Modal on purpose: the name goes on every run this
    // machine records, and a run started before it was given would be a run nobody played.
    private void OpenNamePrompt()
    {
        if (GetNodeOrNull("NameOverlay") is not null)
            return;
        var veil = new Control { Name = "NameOverlay", MouseFilter = MouseFilterEnum.Stop };
        veil.SetAnchorsPreset(LayoutPreset.FullRect);
        var dim = new ColorRect { Color = new Color(0, 0, 0, 0.8f) };
        dim.SetAnchorsPreset(LayoutPreset.FullRect);
        veil.AddChild(dim);
        var center = new CenterContainer();
        center.SetAnchorsPreset(LayoutPreset.FullRect);
        veil.AddChild(center);

        var panel = new PanelContainer { CustomMinimumSize = new Vector2(420, 0) };
        panel.AddThemeStyleboxOverride("panel", MoonvineTheme.StoneFrame(padH: 24, padV: 20));
        center.AddChild(panel);
        // The frame is only a frame; the question needs a ground of its own, or the title reads through it.
        panel.AddChild(new ColorRect { Color = MoonvineTheme.BgPanel });
        var column = new VBoxContainer();
        column.AddThemeConstantOverride("separation", 12);
        panel.AddChild(column);

        var title = new Label { Text = "Who is playing?", HorizontalAlignment = HorizontalAlignment.Center };
        title.AddThemeFontSizeOverride("font_size", 22);
        column.AddChild(title);
        column.AddChild(MutedLabel("Give yourself a name. You are asked once, on this machine."));

        var field = new LineEdit
        {
            PlaceholderText = "Your name",
            MaxLength = PlayerIdentity.MaxNameLength,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        column.AddChild(field);
        var ok = new Button { Text = "That's me", Disabled = true };
        column.AddChild(ok);

        void Accept()
        {
            if (PlayerIdentity.SetName(field.Text))
            {
                veil.QueueFree();
                Rebuild();
            }
        }
        field.TextChanged += text => ok.Disabled = PlayerIdentity.Clean(text) is null;
        field.TextSubmitted += _ => Accept();
        ok.Pressed += Accept;

        AddChild(veil);
        field.CallDeferred(Control.MethodName.GrabFocus);
    }

    // FOUR PICTURES, because this screen has four faces and only the first of them is the shelf. The plate is
    // where the player reads how much HP a thing has and what it does — the whole request — and each of the
    // three kinds draws it with a different widget (a body, a card face, a framed object), so each of the
    // three is looked at.
    // `--smoke-history`: four made-up runs written through the real file format into a probe file, read back,
    // and shown. What it checks is the one thing that can quietly go wrong — a field that does not survive the
    // disk — and the picture is for the eye.
    private async System.Threading.Tasks.Task SmokeHistory()
    {
        RunHistory.Path = "user://run-history-probe.json";
        DirAccess.RemoveAbsolute(ProjectSettings.GlobalizePath(RunHistory.Path));
        var start = new DateTime(2026, 9, 20, 18, 0, 0, DateTimeKind.Utc);
        string At(int hours) => start.AddHours(hours).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        RunHistory.Append(new RunSummary { StartedUtc = At(0), EndedUtc = At(1), Seed = 11, Character = "Bureaucrat",
            Result = "Defeat", Act = 1, Rooms = 9, Health = 0, MaxHealth = 70, Gold = 41, EndedAt = "Sealed Door Ward",
            Deck = ["Paper Cut", "Paper Cut", "Under the Desk", "Strong Binder+"], Relics = ["Rubber Stamp"] });
        RunHistory.Append(new RunSummary { StartedUtc = At(2), EndedUtc = At(3), Seed = 12, Character = "Bureaucrat",
            Result = "Abandoned", Rooms = 3 });
        RunHistory.Append(new RunSummary { StartedUtc = At(4), EndedUtc = At(6), Seed = 13, Character = "Bureaucrat",
            Result = "Victory", Act = 5, Rooms = 110, Health = 22, MaxHealth = 70, Gold = 310,
            Deck = ["Paper Cut+", "Permit A38", "Strong Binder"], Relics = ["Rubber Stamp", "Red Tape"] });
        RunHistory.Append(new RunSummary { StartedUtc = At(7), EndedUtc = At(8), Seed = 14, Character = "Bureaucrat",
            Result = "Defeat", Act = 2, Rooms = 30, Health = 0, MaxHealth = 70, Gold = 12, EndedAt = "Sealed Door Ward",
            Deck = ["Paper Cut"], Relics = [] });
        var back = RunHistory.Load();
        var kept = back.Count == 4 && back[0].Deck.Count == 4 && back[0].Deck[3] == "Strong Binder+"
            && back[2].Relics.Count == 2 && back[0].EndedAt == "Sealed Door Ward" && back[1].Result == "Abandoned";
        HistoryPanel.Open(this, null);
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        // Open the victory, the way a player clicks a row.
        var panel = FindChild(nameof(HistoryPanel), recursive: true, owned: false);
        var row = panel?.FindChildren("*", nameof(Button), recursive: true, owned: false).OfType<Button>()
            .FirstOrDefault(b => b.Text.Contains("Victory"));
        row?.EmitSignal(BaseButton.SignalName.Pressed);
        GD.Print($"smoke-history: {back.Count} runs read back · fields kept={kept} · panel={panel is not null} "
            + $"· row opened={row is not null} {(kept && panel is not null && row is not null ? "PASS" : "FAIL")}");
        if (!DisplayServer.GetName().Contains("headless"))
        {
            await ToSignal(GetTree().CreateTimer(0.6), SceneTreeTimer.SignalName.Timeout);
            GetViewport().GetTexture().GetImage().SavePng("user://smoke-history.png");
        }
        DirAccess.RemoveAbsolute(ProjectSettings.GlobalizePath(RunHistory.Path));
        GetTree().Quit(kept ? 0 : 1);
    }

    private static IEnumerable<Godot.Node> Descendants(Godot.Node node)
    {
        foreach (var child in node.GetChildren())
        {
            yield return child;
            foreach (var below in Descendants(child))
                yield return below;
        }
    }

    // `--smoke-ranking`: the title screen's board, given ten seconds to fetch from bnb-runs.
    private async System.Threading.Tasks.Task SmokeRanking()
    {
        var board = GetNodeOrNull<AlphaRanking>("AlphaRanking");
        for (var i = 0; i < 40 && board is not null && !board.Status.StartsWith("updated", StringComparison.Ordinal); i++)
            await ToSignal(GetTree().CreateTimer(0.25), SceneTreeTimer.SignalName.Timeout);
        var ok = board is not null && board.Status.StartsWith("updated", StringComparison.Ordinal) && board.Players > 0;
        GD.Print($"smoke-ranking: status=\"{board?.Status}\" players={board?.Players} {(ok ? "PASS" : "FAIL")}");
        if (DisplayServer.GetName().Contains("headless"))
            GetTree().Quit(ok ? 0 : 1);
        else
            _ = CaptureThenQuit("user://smoke-ranking.png");
    }

    private void SmokeSeed(GameHost host)
    {
        var today = new DateTime(2026, 9, 23, 12, 0, 0, DateTimeKind.Utc);
        var parsed = RunSeeds.Parse(" 12345 ") == 12345 && RunSeeds.Parse("") is null
            && RunSeeds.Parse("dragon") is { } word && word == RunSeeds.Parse("dragon") && word != RunSeeds.Parse("Dragon");
        var daily = RunSeeds.Daily(today) == RunSeeds.Daily(today.AddHours(11))
            && RunSeeds.Daily(today) != RunSeeds.Daily(today.AddDays(1));

        string Layout(int seed)
        {
            host.StartNewRun(seed, mapGenerator: MapGenerators.Strategic);
            var map = host.Play?.Session?.Run.Map;
            return map is null ? "none" : string.Join(",", map.Nodes.Select(n => $"{n.Id.Value}:{n.Type}"));
        }
        var first = Layout(4242);
        var same = first != "none" && first == Layout(4242);
        var different = first != Layout(4243);
        host.AbandonRunInMemory();

        NewRunPanel.Open(this, (_, _) => { });
        var panel = FindChild(nameof(NewRunPanel), recursive: true, owned: false);
        var button = panel?.FindChild("DailyButton", recursive: true, owned: false) as Button;
        button?.EmitSignal(BaseButton.SignalName.Pressed);
        var field = panel?.FindChild("SeedField", recursive: true, owned: false) as LineEdit;
        var filled = field?.Text == RunSeeds.Daily(DateTime.UtcNow).ToString(System.Globalization.CultureInfo.InvariantCulture);

        var ok = parsed && daily && same && different && filled;
        GD.Print($"smoke-seed: parse={parsed} daily={daily} same-seed-same-act={same} other-seed-other-act={different} "
            + $"daily-button={filled} {(ok ? "PASS" : "FAIL")}");
        if (DisplayServer.GetName().Contains("headless"))
            GetTree().Quit(ok ? 0 : 1);
        else
            _ = CaptureThenQuit("user://smoke-seed.png");
    }

    // THE RECIPE BOOK, PHOTOGRAPHED (`--smoke-recipe-book`): its three sections from the title screen, with two
    // recipes found in memory (a probe never writes the player's book). One panel asked three times — the archive
    // probe's lesson (a rebuilt overlay is the dying one).
    private async System.Threading.Tasks.Task SmokeRecipeBook()
    {
        var blueprint = GameHost.Instance.Blueprint;
        var family = RecipeBook.Family(blueprint).Count;
        var hidden = RecipeBook.Hidden(blueprint);
        GD.Print($"smoke-recipe-book: {family} family recipes, {hidden.Count} hidden, {hidden.Count(r => r.Clue.Length > 0)} clues");
        foreach (var number in new[] { 1, 10 })
            RecipeBook.Discover(number);
        var panel = RecipeBookPanel.Open(this);
        if (panel is null || family != 35 || hidden.Count != 25)
        {
            GD.Print("smoke-recipe-book: FAILED — the book did not open, or its catalogue is not 35 + 25");
            GetTree().Quit(1);
            return;
        }
        foreach (var (section, file) in new[]
        {
            (RecipeBookPanel.Section.Everyday, "user://smoke-recipes-everyday.png"),
            (RecipeBookPanel.Section.Worked, "user://smoke-recipes-worked.png"),
            (RecipeBookPanel.Section.Margin, "user://smoke-recipes-margin.png"),
        })
        {
            panel.Show(section);
            for (var frame = 0; frame < 4; frame++)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            GetViewport().GetTexture().GetImage().SavePng(file);
            GD.Print($"smoke-recipe-book: screenshot {file} — {panel.Showing}");
        }
        GetTree().Quit();
    }

    private async System.Threading.Tasks.Task SmokeArchiveShots()
    {
        // The god is DISCOVERED here and not by ReportArchive, so the shelf picture keeps its "???" and the
        // plate picture can still show a decree.
        var god = Archive.Entries(ArchiveKind.Gods).FirstOrDefault();
        var shots = new (string File, ArchiveKind? Kind, string? Id)[]
        {
            ("user://smoke-archive.png", null, null),
            ("user://smoke-archive-elite.png", ArchiveKind.Elites, Archive.Entries(ArchiveKind.Elites).FirstOrDefault()?.Id),
            ("user://smoke-archive-card.png", ArchiveKind.Cards, Archive.Entries(ArchiveKind.Cards).FirstOrDefault(e => e.Upgraded is { Length: > 0 })?.Id),
            ("user://smoke-archive-relic.png", ArchiveKind.Relics, Archive.Entries(ArchiveKind.Relics).FirstOrDefault()?.Id),
            ("user://smoke-archive-god.png", ArchiveKind.Gods, god?.Id),
        };

        // ⚠⚠ ONE PANEL, SHOWN FIVE THINGS — not five panels. Tearing the overlay down between shots and
        // building it again produced FIVE BYTE-IDENTICAL FILES: `QueueFree` is deferred, so the freed overlay
        // was still in the tree when the next `OpenArchive` looked for one, found it, and handed back the
        // dying panel. Every line the probe printed was true and every picture was of the same screen. It is
        // the same trap D7 found in `--smoke-shop`, arriving from the other side, and the same two cures:
        // do not rebuild what you can simply ask again, and make the screen SAY what it is showing.
        var panel = OpenArchive();
        if (panel is null)
        {
            GD.Print("smoke-archive: the archive did not open at all");
            GetTree().Quit(1);
            return;
        }

        var wrong = 0;
        foreach (var (file, kind, id) in shots)
        {
            if (kind == ArchiveKind.Gods && god is not null)
                Archive.Discover(god);
            if (kind is { } which && id is { } what)
                panel.Show(which, what);
            for (var frame = 0; frame < 4; frame++)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            GetViewport().GetTexture().GetImage().SavePng(file);
            GD.Print($"smoke-archive: screenshot {file} — {panel.Photographed}");
            if (id is not null && !panel.Photographed.Contains(id, StringComparison.Ordinal))
                wrong++;
            if (kind == ArchiveKind.Cards)
            {
                var flipped = panel.FlipPortraitForProbe();
                for (var frame = 0; frame < 4; frame++)
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                GetViewport().GetTexture().GetImage().SavePng("user://smoke-archive-card-plus.png");
                GD.Print($"smoke-archive: right-click on the card ⇒ {flipped}");
                if (!flipped.Contains('+'))
                    wrong++;
            }
        }
        GetTree().Quit(wrong == 0 ? 0 : 1);
    }

    private void OpenCredits()
    {
        if (GetNodeOrNull("CreditsOverlay") is not null)
            return;
        var overlay = CreditsPanel.Overlay(() => GetNodeOrNull("CreditsOverlay")?.QueueFree());
        overlay.Name = "CreditsOverlay";
        AddChild(overlay);
    }

    // Either the button on the title screen (nothing covers the game, so capture now) or the one inside the
    // settings window (which captured the screen when IT opened, so do not capture this window).
    private void OpenBugReport()
    {
        if (GetNodeOrNull("SettingsOverlay") is { } settings)
            settings.QueueFree();
        else
            BugReport.Remember(GetViewport());
        BugReportPanel.Open(this);
    }

    private void GoToSession() => GetTree().ChangeSceneToFile("res://scenes/Session.tscn");
}
