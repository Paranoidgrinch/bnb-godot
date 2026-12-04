using Godot;
using RogueDeck.Core.Combat;
using RogueDeck.Scenario.Scripting;

namespace BnbGodot;

// THE BUREAUCRAT'S DESK on the fight screen (bnb-content bureaucrat_master.md §8, BUREAUCRAT_PLAN §3). Beside him lies
// today's form as a slip of paper — its name, its boxes in order (a stamped box inked with a red stamp, the next one
// framed), and what it gives when it is Approved — and tomorrow's form smaller under it (or face down, under Clerk's
// Bonus). Hovering a form lifts it up larger, so it can be read properly (user, 2026-12-04). Under them: how many forms
// are left in the form deck and how many are filed, and the Queue — the cards paid for and waiting, oldest first.
public partial class SessionScreen
{
    private const int DeskColumn = 200;
    private const float DeskHoverScale = 1.7f;

    // How often the desk was drawn — a smoke probe can read it.
    public static int DesksDrawn { get; private set; }

    private static readonly Color FormPaper = new("e9dfc4");
    private static readonly Color FormInk = new("3a3026");
    private static readonly Color StampInk = new("a3311f");
    private static readonly Color FitsInk = new("3f7d4e");

    private static string BoxName(FormBox box) => box.Kind switch
    {
        FormBoxKind.Played when box.Tag?.value == "deed" => "Deed",
        FormBoxKind.Played => "Working",
        FormBoxKind.Exhausted => "Archive",
        FormBoxKind.OpponentStatus => "Seal",
        _ => "Any",
    };

    private static string BoxHint(FormBox box) => box.Kind switch
    {
        FormBoxKind.Played when box.Tag?.value == "deed" => "play a Deed",
        FormBoxKind.Played => "play a Working",
        FormBoxKind.Exhausted => "Archive a card (an effect sends it to your Exhaust pile)",
        FormBoxKind.OpponentStatus => "stamped at once while any enemy has Ratified",
        _ => "play any card",
    };

    // Does this card stamp today's next box if it is played now? (What the hand marks.)
    private static bool FitsNextBox(ICombatView combat, string definitionId)
    {
        if (DeskView.NextBox(combat.State, combat.Registry, combat.HeroId) is not { } box
            || !combat.Registry.CardDefinitions.TryGetValue(new CardDefinitionId(definitionId), out var card)
            || card.QueueOnPlay)
            return false;
        return box.Kind == FormBoxKind.Any || (box.Kind == FormBoxKind.Played && box.Tag is { } tag && card.Tags.Contains(tag));
    }

    private Control? DeskPanel(ICombatView combat, int width)
    {
        var hero = combat.HeroId;
        if (combat.State.GetDesk(hero) is not { } desk)
            return null;
        DesksDrawn++;
        var zones = combat.State.GetCardZones(hero);

        var column = new VBoxContainer { Name = "Desk", MouseFilter = MouseFilterEnum.Pass };
        column.AddThemeConstantOverride("separation", 4);

        column.AddChild(desk.TodayId is { } today && zones.ContainsCard(today)
            ? FormSlip(combat, zones.GetCard(today).DefinitionId, desk.PendingApproval ? int.MaxValue : desk.Stamps, width, "Today")
            : DeskNote("No form today", width, "Today's form is Approved (or there was none to draw). Tomorrow's comes up at the start of your next turn."));

        if (desk.TomorrowId is { } tomorrow && zones.ContainsCard(tomorrow))
        {
            if (DeskView.HideTomorrow(combat.State, combat.Registry, hero))
                column.AddChild(DeskNote("Tomorrow: face down", width, "Clerk's Bonus: you can't see tomorrow's form."));
            else
                column.AddChild(FormSlip(combat, zones.GetCard(tomorrow).DefinitionId, 0, (int)(width * 0.82f), "Tomorrow"));
        }

        var counts = new Label
        {
            Text = $"Form deck {zones.FormPile.Count} · Filed {zones.FiledForms.Count}",
            HorizontalAlignment = HorizontalAlignment.Center,
            CustomMinimumSize = new Vector2(width, 0),
            MouseFilter = MouseFilterEnum.Stop,
            TooltipText = "Forms still to come, shuffled; forms Approved this fight (each is Approved once per fight).",
        };
        counts.AddThemeFontSizeOverride("font_size", 11);
        counts.AddThemeColorOverride("font_color", MoonvineTheme.TextSoft);
        column.AddChild(counts);

        // THE QUEUE: what is paid for and waits, oldest first. It plays at the start of the next turn, before the draw.
        if (zones.Queue.Count > 0)
        {
            var queue = new HFlowContainer { CustomMinimumSize = new Vector2(width, 0), MouseFilter = MouseFilterEnum.Pass };
            queue.AddThemeConstantOverride("h_separation", 3);
            queue.AddThemeConstantOverride("v_separation", 3);
            var head = new Label { Text = "Queue:", MouseFilter = MouseFilterEnum.Pass };
            head.AddThemeFontSizeOverride("font_size", 11);
            head.AddThemeColorOverride("font_color", MoonvineTheme.TextSoft);
            queue.AddChild(head);
            foreach (var (card, i) in zones.Queue.Select((c, i) => (c, i)))
            {
                var name = CardName(card.DefinitionId.value);
                var presentation = GameHost.Instance.Blueprint.Presentation.Cards.GetValueOrDefault(card.DefinitionId.value);
                var chip = new Label
                {
                    Text = $"{i + 1}. {name}",
                    MouseFilter = MouseFilterEnum.Stop,
                    TooltipText = $"{name} — waiting in the Queue ({(i == 0 ? "oldest" : $"#{i + 1}")}). It resolves at the start " +
                        $"of your next turn, before you draw, and stamps a box then.\n{RulesFor(card.DefinitionId.value, presentation)}",
                };
                chip.AddThemeFontSizeOverride("font_size", 11);
                chip.AddThemeColorOverride("font_color", MoonvineTheme.Text);
                queue.AddChild(chip);
            }
            column.AddChild(queue);
        }

        var ground = new PanelContainer { Name = "Desk", MouseFilter = MouseFilterEnum.Pass };
        ground.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(MoonvineTheme.Bg, 0.55f),
            CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6,
            ContentMarginLeft = 4, ContentMarginRight = 4, ContentMarginTop = 4, ContentMarginBottom = 4,
        });
        ground.AddChild(column);
        return ground;
    }

    private static Control DeskNote(string text, int width, string tip)
    {
        var label = new Label
        {
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
            CustomMinimumSize = new Vector2(width, 22),
            MouseFilter = MouseFilterEnum.Stop,
            TooltipText = tip,
        };
        label.AddThemeFontSizeOverride("font_size", 12);
        label.AddThemeColorOverride("font_color", MoonvineTheme.TextMuted);
        return label;
    }

    // One form as a slip of paper: its name, its boxes in order (stamped ones inked; the next one framed), and its
    // reward. Hovering it lifts it up larger.
    private Control FormSlip(ICombatView combat, CardDefinitionId form, int stamps, int width, string when)
    {
        var boxes = DeskView.Boxes(combat.State, combat.Registry, combat.HeroId, form);
        var name = CardName(form.value);
        var presentation = GameHost.Instance.Blueprint.Presentation.Cards.GetValueOrDefault(form.value);
        var rules = RulesFor(form.value, presentation);
        var reward = rules.Contains("Approved:", StringComparison.Ordinal)
            ? rules[(rules.IndexOf("Approved:", StringComparison.Ordinal) + "Approved:".Length)..].Trim()
            : rules;
        const int boxSize = 26;
        var titleSize = when == "Today" ? 14 : 12;
        // The reward is measured as it will wrap, so the slip is as tall as its text.
        var rewardHeight = ThemeDB.FallbackFont.GetMultilineStringSize($"Approved: {reward}", HorizontalAlignment.Left,
            width - 12, 11).Y;
        var height = (int)Mathf.Ceil(22 + boxSize + 8 + rewardHeight + 8);

        var slip = new Control
        {
            CustomMinimumSize = new Vector2(width, height),
            MouseFilter = MouseFilterEnum.Stop,
            TooltipText = $"{when}'s form: {name}\n{string.Join(" → ", boxes.Select(BoxName))}\n" +
                string.Join("\n", boxes.Select((b, i) => $"{i + 1}. {BoxName(b)}: {BoxHint(b)}{(i < stamps ? " (stamped)" : "")}")) +
                $"\nApproved: every enemy loses HP equal to its Paperwork, then {reward}",
        };
        slip.Draw += () =>
        {
            var font = ThemeDB.FallbackFont;
            var w = slip.Size.X;
            slip.DrawRect(new Rect2(0, 0, w, slip.Size.Y), FormPaper);
            slip.DrawRect(new Rect2(0, 0, w, slip.Size.Y), FormInk, filled: false, width: 1f);
            slip.DrawString(font, new Vector2(6, 16), $"{when}: {name}", HorizontalAlignment.Left, w - 12, titleSize, FormInk);
            var gap = 4f;
            var size = Math.Min(boxSize, (w - 12 - gap * (boxes.Count - 1)) / Math.Max(1, boxes.Count));
            var x0 = (w - (size * boxes.Count + gap * (boxes.Count - 1))) / 2;
            for (var i = 0; i < boxes.Count; i++)
            {
                var rect = new Rect2(x0 + i * (size + gap), 22, size, size);
                var stamped = i < stamps;
                var next = i == stamps;
                slip.DrawRect(rect, new Color(1, 1, 1, 0.35f));
                slip.DrawRect(rect, next ? FitsInk : FormInk, filled: false, width: next ? 2.5f : 1f);
                var label = BoxName(boxes[i]);
                slip.DrawString(font, new Vector2(rect.Position.X, rect.Position.Y + size / 2 + 4), label.Length > 4 ? label[..4] : label,
                    HorizontalAlignment.Center, size, 10, FormInk);
                if (stamped)
                {
                    // the office's red stamp across the box
                    slip.DrawArc(rect.GetCenter(), size / 2 - 2, 0, Mathf.Tau, 20, StampInk, 2.5f, antialiased: true);
                    slip.DrawLine(rect.Position + new Vector2(4, size - 4), rect.Position + new Vector2(size - 4, 4), StampInk, 2.5f, antialiased: true);
                }
            }
            slip.DrawMultilineString(font, new Vector2(6, 22 + boxSize + 18), $"Approved: {reward}", HorizontalAlignment.Left,
                w - 12, 11, -1, FormInk);
        };
        // Lifted up larger while the pointer is on it, so the boxes and the reward can be read.
        slip.MouseEntered += () =>
        {
            slip.PivotOffset = new Vector2(0, 0);
            slip.Scale = new Vector2(DeskHoverScale, DeskHoverScale);
            slip.ZIndex = 50;
        };
        slip.MouseExited += () =>
        {
            slip.Scale = Vector2.One;
            slip.ZIndex = 0;
        };
        return slip;
    }
}

public partial class SessionScreen
{
    // THE DESK, WALKED (`--smoke-desk --character=bureaucrat`): into the first fight, the cards that fit today's boxes
    // played in order, the turn ended and the next day's desk photographed — then what the desk holds, in numbers.
    private async System.Threading.Tasks.Task SmokeDesk()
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
        if (Play?.Seat is not { Current: { } } driver || driver.Current!.State.GetDesk(driver.Current.HeroId) is null)
        {
            GD.Print("smoke-desk: no fight with a desk reached");
            GetTree().Quit(1);
            return;
        }
        var stamped = 0;
        for (var turn = 0; turn < 2; turn++)
        {
            await Frames(2);
            for (var guard = 0; guard < 6; guard++)
            {
                var now = driver.Current;
                if (now is null || FirstLivingEnemy(now) is not { } foe
                    || now.Hand.FirstOrDefault(c => FitsNextBox(now, c.DefinitionId.value) && now.CanPlay(c.Id) && now.CanAfford(c.Id)) is not { } card)
                    break;
                driver.PlayCard(card.Id, foe);
                if (driver.PendingCardChoice is { Count: > 0 } offered)
                    driver.SupplyCardChoice([offered[0].Id]);
                stamped++;
            }
            Rebuild();
            await Frames(4);
            if (turn == 0)
            {
                driver.EndTurn();
                await Frames(4);
            }
        }
        var combat = driver.Current!;
        var desk = combat.State.GetDesk(combat.HeroId)!;
        var zones = combat.State.GetCardZones(combat.HeroId);
        GD.Print($"smoke-desk: today={(desk.TodayId is { } t ? zones.GetCard(t).DefinitionId.value : "-")} stamps={desk.Stamps} "
            + $"approved={desk.Approved} formpile={zones.FormPile.Count} filed={zones.FiledForms.Count} queue={zones.Queue.Count} "
            + $"played={stamped} drawn={DesksDrawn}");
        if (!DisplayServer.GetName().Contains("headless"))
        {
            GetViewport().GetTexture().GetImage().SavePng("user://smoke-desk.png");
            GD.Print("smoke: screenshot user://smoke-desk.png");
        }
        GetTree().Quit();
    }
}
