using Godot;
using RogueDeck.Core.Combat;
using RogueDeck.Scenario.Scripting;

namespace BnbGodot;

// THE SORCERER'S APPRENTICE'S BROOMS on the fight screen (bnb-content zauberlehrling_master.md §2, ZAUBERLEHRLING_PLAN
// §3). Beside him, between him and the enemies, stands the line of brooms as small figures, front first: each broom with its Momentum under it, each bucket
// with the water it holds, the Old Broom with the red string round its handle, a Restless broom with its motion
// lines, a Soaked one dripping. Under the line, his Puddles as a gauge of ten. Nothing here is pressed: the brooms do
// what the cards and the end of the turn tell them, and the hover says what each one will do.
public partial class SessionScreen
{
    private const int BroomFigureHeight = 62;
    private const int BroomGaugeHeight = 10;
    // Beside him in the arena: room for five small figures.
    private const int BroomColumn = 200;

    // How often the broom line was drawn — a smoke probe can read it.
    public static int BroomLinesDrawn { get; private set; }

    private static readonly Color BroomWood = new("8a5a32");
    private static readonly Color BroomStraw = new("c9a227");
    private static readonly Color BucketWood = new("6b4a2e");
    private static readonly Color BucketIron = new("5a5a66");
    private static readonly Color Water = new("4f86b8");

    private Control? BroomLine(ICombatView combat, int width)
    {
        if (combat.State.GetBroomLine(combat.HeroId) is not { } line || combat.Registry.Brooms is not { } rules)
            return null;
        BroomLinesDrawn++;
        var figures = line.Figures.ToList();
        var puddles = line.Puddles;
        // The rules as his rites and relics bend them (Rain Barrel: 15 / 15; Sleepless Brooms: all Restless).
        var hero = combat.HeroId;
        var overflowAt = Math.Max(1, BroomView.OverflowAt(combat.State, combat.Registry, hero));
        var overflowDamage = BroomView.OverflowDamage(combat.State, combat.Registry, hero);
        var restless = figures.Select(f => BroomView.IsRestless(combat.State, combat.Registry, hero, f)).ToList();

        var column = new VBoxContainer { Name = "Brooms", MouseFilter = MouseFilterEnum.Stop };
        column.AddThemeConstantOverride("separation", 2);

        var row = new Control { CustomMinimumSize = new Vector2(width, BroomFigureHeight), MouseFilter = MouseFilterEnum.Pass };
        row.Draw += () =>
        {
            var font = ThemeDB.FallbackFont;
            var w = row.Size.X;
            var slots = Math.Max(rules.MaxBrooms, figures.Count);
            var slot = Math.Min(46f, (w - 4) / slots);
            var start = (w - slot * Math.Max(1, figures.Count)) / 2;
            for (var i = 0; i < figures.Count; i++)
            {
                var f = figures[i];
                var cx = start + slot * i + slot / 2;
                if (f.IsBucket)
                    DrawBucket(row, font, cx, f);
                else
                    DrawBroom(row, cx, f, restless[i]);
                // the number under the figure: its Momentum
                row.DrawString(font, new Vector2(cx - slot / 2, BroomFigureHeight - 2), f.Momentum.ToString(),
                    HorizontalAlignment.Center, slot, 13, f.IsBucket ? MoonvineTheme.TextMuted : MoonvineTheme.Text);
            }
            if (figures.Count == 0)
                row.DrawString(font, new Vector2(0, BroomFigureHeight / 2f), "no broom standing",
                    HorizontalAlignment.Center, w, 11, MoonvineTheme.TextMuted);
        };
        column.AddChild(row);

        // His Puddles: ten cells, filled as the water rises.
        var gauge = new Control { CustomMinimumSize = new Vector2(width, BroomGaugeHeight), MouseFilter = MouseFilterEnum.Pass };
        gauge.Draw += () =>
        {
            var w = gauge.Size.X - 8;
            var cells = overflowAt;
            var cell = w / cells;
            for (var i = 0; i < cells; i++)
                gauge.DrawRect(new Rect2(4 + i * cell + 1, 1, cell - 2, BroomGaugeHeight - 2),
                    i < puddles ? Water : MoonvineTheme.Hairline);
        };
        column.AddChild(gauge);

        var state = new Label
        {
            Text = $"Puddles {puddles}/{overflowAt}",
            HorizontalAlignment = HorizontalAlignment.Center,
            CustomMinimumSize = new Vector2(width, 0),
            MouseFilter = MouseFilterEnum.Pass,
        };
        state.AddThemeFontSizeOverride("font_size", 11);
        state.AddThemeColorOverride("font_color", puddles >= overflowAt - 2 ? MoonvineTheme.Harm : MoonvineTheme.TextSoft);
        column.AddChild(state);

        // A faint ground under the figures, so they read on any arena picture.
        var ground = new PanelContainer { Name = "Brooms", MouseFilter = MouseFilterEnum.Stop };
        ground.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(MoonvineTheme.Bg, 0.55f),
            CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6,
            ContentMarginLeft = 4, ContentMarginRight = 4, ContentMarginTop = 4, ContentMarginBottom = 2,
        });
        column.Name = "BroomLine";
        column.MouseFilter = MouseFilterEnum.Pass;
        ground.AddChild(column);
        ground.TooltipText = string.Join("\n", figures.Select((f, i) => FigureText(f, i, rules, restless[i])).Append(
            $"\nPuddles {puddles}/{overflowAt}: at {overflowAt} the Overflow deals {overflowDamage} damage " +
            "to every enemy and to you, past Block, and the Puddles go back to 0."));
        return ground;
    }

    private static string FigureText(BroomFigure f, int index, BroomRules rules, bool restless)
    {
        var name = f.IsOld ? "The Old Broom" : index == 0 ? "Front broom" : $"Broom {index + 1}";
        var marks = (restless ? " Restless: it also sweeps at the start of your turn." : "")
            + (f.Soaked ? " Soaked: its next strike deals double." : "");
        return f.IsBucket
            ? $"{name}, standing still as a bucket: holds {f.Water} water (your Block). A hit bigger than that breaks it." +
              (f.IsOld ? " The Old Broom stands up again next turn." : "") + marks
            : $"{name}, Momentum {f.Momentum}: at the end of your turn it strikes the front enemy for {f.Momentum}, " +
              $"adds {rules.SweepPuddles} Puddle and gains {rules.SweepMomentum} Momentum." + marks;
    }

    private static void DrawBroom(Control on, float cx, BroomFigure f, bool restless)
    {
        // the handle, the bristles, the binding
        on.DrawLine(new Vector2(cx + 4, 3), new Vector2(cx, 30), BroomWood, 3f, antialiased: true);
        on.DrawColoredPolygon(
            [new Vector2(cx - 3, 29), new Vector2(cx + 3, 29), new Vector2(cx + 11, 44), new Vector2(cx - 11, 44)],
            f.Soaked ? Water.Lerp(BroomStraw, 0.4f) : BroomStraw);
        on.DrawLine(new Vector2(cx - 4, 31), new Vector2(cx + 4, 31), BroomWood, 2f);
        if (f.IsOld)
            on.DrawLine(new Vector2(cx + 2, 12), new Vector2(cx + 4, 16), MoonvineTheme.Harm, 3f, antialiased: true);
        if (restless)
            for (var k = 0; k < 2; k++)
                on.DrawLine(new Vector2(cx - 18, 30 + k * 6), new Vector2(cx - 13, 30 + k * 6), MoonvineTheme.TextSoft, 1.5f);
        if (f.Soaked)
            for (var k = 0; k < 3; k++)
                on.DrawCircle(new Vector2(cx - 6 + k * 6, 47 + (k % 2) * 2), 1.5f, Water);
    }

    private static void DrawBucket(Control on, Font font, float cx, BroomFigure f)
    {
        Vector2[] pail = [new(cx - 13, 16), new(cx + 13, 16), new(cx + 10, 44), new(cx - 10, 44)];
        on.DrawColoredPolygon(pail, BucketWood);
        if (f.Water > 0)
            on.DrawColoredPolygon(
                [new Vector2(cx - 12, 22), new Vector2(cx + 12, 22), new Vector2(cx + 10, 43), new Vector2(cx - 10, 43)],
                new Color(Water, 0.75f));
        on.DrawPolyline([.. pail, pail[0]], BucketIron, 1.5f, antialiased: true);
        on.DrawLine(new Vector2(cx - 12, 24), new Vector2(cx + 12, 24), BucketIron, 1.5f);
        on.DrawLine(new Vector2(cx - 11, 37), new Vector2(cx + 11, 37), BucketIron, 1.5f);
        // the handle, and the red string if this is the Old Broom standing still
        on.DrawArc(new Vector2(cx, 16), 11, Mathf.Pi, Mathf.Tau, 12, BucketIron, 1.5f, antialiased: true);
        if (f.IsOld)
            on.DrawLine(new Vector2(cx - 2, 5), new Vector2(cx + 2, 5), MoonvineTheme.Harm, 3f);
        on.DrawString(font, new Vector2(cx - 13, 36), f.Water.ToString(), HorizontalAlignment.Center, 26, 13, MoonvineTheme.Text);
    }
}

public partial class SessionScreen
{
    // THE BROOMS, WALKED (`--smoke-brooms --character=sorcerers_apprentice`): into the first fight, a broom woken if
    // Walle! Walle! is in hand, the Old Broom stood still as a bucket, the turn ended so the others sweep, and the
    // next turn's line photographed with a bucket standing again — then what the line holds, in numbers.
    private async System.Threading.Tasks.Task SmokeBrooms()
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
        if (Play?.Seat is not { Current: { } } driver || driver.Current!.State.GetBroomLine(driver.Current.HeroId) is null)
        {
            GD.Print("smoke-brooms: no fight with brooms reached");
            GetTree().Quit(1);
            return;
        }
        void PlayFirst(string id)
        {
            var now = driver.Current;
            if (now?.Hand.FirstOrDefault(c => c.DefinitionId.value.TrimEnd('+') == id && now.CanPlay(c.Id)) is { } card
                && FirstLivingEnemy(now) is { } foe)
                driver.PlayCard(card.Id, foe);
        }
        for (var turn = 0; turn < 2; turn++)
        {
            await Frames(2);
            PlayFirst("zl_walle_walle");
            PlayFirst("zl_shoo");
            PlayFirst("zl_hold_the_pail");
            Rebuild();
            await Frames(4);
            if (turn == 0)
            {
                driver.EndTurn();
                await Frames(4);
            }
        }
        var combat = driver.Current!;
        var line = combat.State.GetBroomLine(combat.HeroId)!;
        GD.Print($"smoke-brooms: brooms={line.Count} buckets={line.Figures.Count(f => f.IsBucket)} "
            + $"momentum=[{string.Join(",", line.Figures.Select(f => f.Momentum))}] puddles={line.Puddles} drawn={BroomLinesDrawn}");
        if (!DisplayServer.GetName().Contains("headless"))
        {
            GetViewport().GetTexture().GetImage().SavePng("user://smoke-brooms.png");
            GD.Print("smoke: screenshot user://smoke-brooms.png");
        }
        GetTree().Quit();
    }
}
