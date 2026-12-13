// Uses most of the SDK, for tests/run_host_test.sh and fake_platform.exe.
using FH2ModPlatform;

namespace TestMod;

public sealed class TestMod : Mod
{
    // Native calls (GameCode.CallFunction): seven arguments, mixed integers and floats, three of them on the stack.
    private delegate double MixFn(long a, float b, nint c, double d, int e, float f, long g);
    private delegate float HalfFn(float x);
    private static readonly MixFn s_mix = (a, b, c, d, e, f, g) => a + b + c + d + e + f + g;
    private static readonly HalfFn s_half = x => x / 2;

    // Each reload is a new assembly (statics start over), in a load context named TestMod#2, #3...
    private readonly string _copy = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(TestMod).Assembly)?.Name ?? "?";

    public override ModInfo Info => new("TestMod.NET", "0.1.0") { Description = "SDK test mod" };

    protected override void OnUnload() => Log($"OnUnload (copy {_copy})");

    protected override void OnInit()
    {
        Log($"OnInit (copy {_copy}, reload: {IsReload})");
        Console.WriteLine($"Console.WriteLine from copy {_copy}");
        System.Diagnostics.Trace.WriteLine("Trace.WriteLine works too");
        Log($"load context: {System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(GetType().Assembly)?.Name}");
        Log(TestModHelper.Greeter.Greet("the platform"));
        FH2.UI.Notify("Test pop-up", "from TestMod");   // the platform's pop-ups (API 10)

        // API 10: translations, the player's language, and the UI templates.
        Log($"translations: {AddTranslations()} entries; language {ModPlatform.Language}, game {ModPlatform.GameLanguage}");
        Log($"tr: {Tr("row.Volume.label", "Volume")} / {TrPlural("cars", "{n} car", "{n} cars", 3)} / " +
            $"{ModPlatform.FormatNumber(1234.5, 1)} / {ModPlatform.FormatDate(new DateOnly(2026, 10, 24))}");
        DeclareUi(UiUses.Popups | UiUses.Tips);
        ShowPopup(new PopupOptions("Own pop-up") { Text = "with an icon", Icon = PopupIcon.Trophy, Sound = UiSound.Notify, Key = "own", Urgent = true });
        ClearPopup("own");
        ShowTip(new TipOptions("tip_reload", "Press {button} to reload") { Button = Prompt.Pad(PadGlyph.Y, "Reload", 0x52), DelaySeconds = 5 });
        Log($"tip seen: {TipSeen("tip_reload")}");
        SetTipSeen("tip_reload");
        PlaySound(UiSound.Select);
        Log($"ui status: {UiStatus}");
        SetStringTr("Main.str", 0x1234, "str.hello", "Hello");
        SetDescription(Tr("mod.description", "SDK test mod"));
        ShowMessageBox(new MessageBoxOptions("confirm", "Reset?", ["Keep", "Reset"])
        {
            Message = "Sure?",
            Focus = 1,
            Chosen = c => Log($"box chose {c}"),
        });
        ShowMessageBox(new MessageBoxOptions("note", "Saved", ["OK"]) { NoBack = true });

        // The HUD layer: a canvas, its texts and numbers, the feed.
        HudLayer.StatusChanged += st => Log($"hud status: {st}");
        Log($"hud: offered {HudLayer.IsOffered}, version {HudLayer.Version}, " +
            $"layer {HudLayer.Add(HudParts.Canvas | HudParts.Feed, 3000)}, " +
            $"canvas {HudLayer.AddCanvas("<TextBlock Text=\"{Binding T0}\" Opacity=\"{Binding N0}\" />", 1, 1, xamlAgain: () => null)}");
        HudLayer.SetText(0, "hello");
        HudLayer.SetText(0, "hello");   // unchanged: not sent again
        HudLayer.SetNumbers([0.5f]);
        HudLayer.Show(HudParts.Canvas);
        HudLayer.HoldGameHud(true);
        HudLayer.PostFeed("TestMod", "feed line", HudFeedStyle.Orange);
        Log($"hud now: {HudLayer.Status}");

        // Native calls: the thunk, the hashes, and Call's checks.
        var mix = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(s_mix);
        var half = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(s_half);
        Log(System.FormattableString.Invariant($"native call: {GameCode.CallFunction<double>(mix, 1L, 2.5f, (nint)3, 4.25, 5, 6.5f, 7L)}, {GameCode.CallFunction<float>(half, 3f)}, hash {GameCode.Hash("GARAGE::IS_FULL") == Natives.Garage.IsFull}, {GameCode.Natives.Count} natives"));
        try { GameCode.Call(Natives.Garage.IsFull); } catch (ArgumentException e) { Log("native check: " + e.Message); }
        try { GameCode.Call(Natives.Garage.IsFull, (nint)0); } catch (InvalidOperationException e) { Log("native check: " + e.Message); }

        // API 11 and 12.
        AddPageText("TestMod_Tag", page => $"tag for 0x{page:X}");
        PageTextChanged("TestMod_Tag");
        SetPageTileIcon("Stats", "/ForzaUI;component/Textures/Anthem/Icons/PauseMenu/RoadTripProgress.png");
        Log($"close {CloseMenus()}, map {OpenMap()}, travel {FastTravel(new System.Numerics.Vector3(1, 2, 3))}");
        Log($"session {ModPlatform.SessionId}, online {ModPlatform.PlayingOnline}, mods dir {ModPlatform.ModsDir}");

        ReplaceString("Main.str", "Ünïcødé", "テキスト ✓");
        AddSql("UPDATE Data_Car SET Year = Year WHERE 0;");
        SetFile("UI/test.xml", "<x/>"u8);

        AddSetting(new SliderSetting("Volume", Tr("row.Volume.label", "Volume"), 0.25f, 0, 1)
        {
            Decimals = 2,
            Changed = v => Log($"slider -> {v} (copy {_copy})"),
        });
        AddSetting(new ChoiceSetting("Button", "Button", ["LB", "RB", "A"], 0)
        {
            Changed = i => Log($"choice -> {i}"),
        });
        AddSetting(new ToggleSetting("Boom", "Throws", true)
        {
            Changed = _ => throw new InvalidOperationException("thrown from a setting callback"),
        });
        AddSetting(new LinkSetting("Docs", "Docs", "https://example.com"));

        AddPage(new PageOptions("Stats", "Stats") { Opened = () => Log("page opened") });
        SetPageHelp("Stats", Prompt.Pad(PadGlyph.X, "Refresh"), new Prompt { Glyph = PadGlyph.Y, Word = UiWord.Toggle }, Prompt.ForHotkey("Test", "Test"));
        SetPageHints("Stats", "First hint", "Second hint");
        ShowPageHint("Stats", 1, HintKind.Attention);
        SetSettingText("Button", "Button (changed)", null, ["L", "R", "A"]);
        SetPageRows("Stats",
        [
            PageRow.Heading("Heading"),
            new PageRow("Distance", "12 km"),
            new PageRow("Locked") { Style = RowStyle.Dim },
        ]);

        AddTitleEntry(new TitleEntryOptions("Go", "Start somewhere") { Pressed = () => TitleResult.Start });
        AddHotkey(new HotkeyOptions("Mark", "Mark spot", new(0x78, KeyModifiers.None, PadChord.LB | PadChord.RB | PadChord.Y))
        {
            Pressed = () => Log($"hotkey pressed (copy {_copy})"),
        });

        // ANNA lists by name: hers, another mod's (ScriptDemo starts before TestMod), and none.
        FH2.ANNA.Items("Car > Lights").Add("Test light", () => Log("test light"));
        FH2.ANNA.Items("ScriptDemo").Add("From TestMod", () => Log("from TestMod"));
        FH2.ANNA.Items("No Such List").Add("Lost", () => { });

        AddCommand("echo", "echoes", args => $"echo {args} " + new string('x', 100));
        AddCommand("fail", "throws", _ => throw new Exception("command blew up"));
    }
}
