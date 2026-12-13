using System.Runtime.InteropServices;
using FH2ModPlatform.Interop;
using FH2ModPlatform.Native;

namespace FH2ModPlatform;

/// <summary>The parts of a HUD layer (fh2mod_hud.h's FH2_HUD_PART_).</summary>
[Flags]
public enum HudParts : uint
{
    None = 0,
    /// <summary>The bar along the bottom: tabs, status lines, prompts. (Its contents aren't bound by Platform.NET yet.)</summary>
    Bar = 0x01,
    Chips = 0x02,
    Tip = 0x04,
    Panel = 0x08,
    Countdown = 0x10,
    /// <summary>The shared feed: lines of text above the minimap (<see cref="HudLayer.PostFeed"/>).</summary>
    Feed = 0x20,
    /// <summary>Your own drawing, as XAML (<see cref="HudLayer.AddCanvas"/>).</summary>
    Canvas = 0x40,
    /// <summary>With <see cref="HudLayer.Show"/>: parts going out go at once instead of fading.</summary>
    Instant = 0x80000000,
}

/// <summary>A HUD layer's status bits (FH2_HUD_).</summary>
[Flags]
public enum HudStatus : uint
{
    None = 0,
    /// <summary>The layer is in this session's HUD page and its hooks are on.</summary>
    Available = 0x001,
    /// <summary>Some of your parts are shown and the screen is yours.</summary>
    Shown = 0x002,
    /// <summary>The free-roam HUD page is on screen, so a shown layer is seen.</summary>
    OnScreen = 0x004,
    /// <summary>Nothing of the HUD layer was drawn for 3 frames.</summary>
    Clean = 0x008,
    /// <summary>Prompts show key caps.</summary>
    Keyboard = 0x010,
    /// <summary>The game's own HUD is held hidden, by any mod.</summary>
    GameHidden = 0x020,
    /// <summary>Another mod's layer took the screen: show yours again to take it back.</summary>
    Taken = 0x040,
    DeviceForced = 0x080,
    /// <summary>Your lease ran out: the layer was hidden and your hold let go.</summary>
    Lapsed = 0x100,
}

/// <summary>A feed line's colour.</summary>
public enum HudFeedStyle : uint { Plain = 0, Green = 1, Orange = 2, Yellow = 3 }

/// <summary>
/// Your mod's HUD layer (the platform's "FH2Platform.HudLayer" interface, a preview from platform 2.9.0): drawing in
/// the game's free-roam HUD page, in its own look and fonts. Platform.NET binds the canvas (your own XAML, with numbers,
/// texts and switches you set), the feed, showing and hiding, holding the game's HUD hidden, and the shutter. Get it
/// from <see cref="Mod.HudLayer"/>; add the layer and the canvas from OnInit.
/// </summary>
/// <remarks>
/// The interface is a preview: never make it the only way your mod works. platform\include\fh2mod_hud.h and the
/// platform's docs/hud-layer-preview.md say what the canvas XAML may hold. Every layer has a lease: when none of your
/// calls (<see cref="Status"/> included) comes for its length while the layer is shown or the game's HUD held, the
/// platform hides it.
/// </remarks>
public sealed unsafe class HudLayer
{
    public const string InterfaceName = "FH2Platform.HudLayer";
    /// <summary>The canvas's limits on interface version 4 (platform 2.9.3).</summary>
    public const int MaxNumbers = 512, MaxTexts = 96, MaxSwitches = 32, MaxBindings = 1024;

    private static FH2HudInterface* s_hud;
    private static bool s_looked;
    private readonly Mod _mod;
    private string?[] _texts = [];
    private uint _canvasNumbers;

    internal HudLayer(Mod mod) => _mod = mod;

    private static FH2HudInterface* Interface
    {
        get
        {
            if (s_looked) return s_hud;
            if (!ModPlatform.IsAttached || !ModPlatform.Supports(ApiLevel.Files)) return null;
            var p = ModPlatform.GetInterface<FH2HudInterface>(InterfaceName, 2);
            s_hud = p;
            s_looked = true;
            return s_hud;
        }
    }

    /// <summary>The platform offers the HUD layer (2.9.0 or later).</summary>
    public static bool IsOffered => Interface is not null;
    /// <summary>The interface version: 2 (2.9.0, the feed), 3 (2.9.1, the canvas), 4 (2.9.3, the canvas's larger limits); 0 for none.</summary>
    public static int Version => Interface is null ? 0 : (int)Interface->Version;
    /// <summary>The platform has the canvas (interface version 3 or later).</summary>
    public static bool HasCanvas => Version >= 3 && Interface->Size >= (uint)sizeof(FH2HudInterface);

    private FH2Mod* H => _mod.Handle;
    private bool Ready => Interface is not null && H is not null;

    /// <summary>Raised on the game's UI thread when the status bits change. Keep it short, and don't call into the game from it.</summary>
    public event Action<HudStatus>? StatusChanged;

    /// <summary>
    /// Adds your layer, with the parts you'll use (add <see cref="HudParts.Canvas"/> for <see cref="AddCanvas"/>). From
    /// OnInit only, once. <paramref name="leaseMs"/>: 250 to 60000, or 0 for 5000. False if it wasn't added (the
    /// platform's log says why); check <see cref="Status"/> for <see cref="HudStatus.Available"/> before relying on it.
    /// A reloaded copy of the mod gets the layer the first copy added (true if its parts are the same).
    /// </summary>
    public bool Add(HudParts parts, int leaseMs = 0)
    {
        if (!Ready) return false;
        parts &= ~HudParts.Instant;
        var user = _mod.Bind("hud", "status", (Action<uint>)(s => StatusChanged?.Invoke((HudStatus)s)), out bool rebound);
        if (rebound) return _mod.Slot.HudParts == (uint)parts;
        var layer = new FH2HudLayer
        {
            Size = (uint)sizeof(FH2HudLayer),
            Parts = (uint)parts,
            LeaseMs = (uint)Math.Max(0, leaseMs),
            OnStatus = &Callbacks.HudStatus,
            User = user,
        };
        if (Interface->AddHudLayer(H, &layer) == 0) return false;
        _mod.Slot.HudParts = (uint)parts;
        return true;
    }

    /// <summary>
    /// Gives your layer's canvas its XAML: the content of a Grid covering the HUD page, 1920 x 1080, binding
    /// <c>{Binding N0}</c>.. numbers, <c>{Binding T0}</c>.. texts and <c>{Binding B0}</c>.. switches. From OnInit only,
    /// after <see cref="Add"/> with <see cref="HudParts.Canvas"/>. <paramref name="xamlAgain"/> (platform 2.9.3) makes
    /// it again when the game picked another language. The XAML is checked when the page is written: a refused one is
    /// in the platform's log, and the canvas shows nothing. A reloaded copy keeps the first copy's canvas (true if its
    /// XAML is the same; a changed canvas needs the game restarted).
    /// </summary>
    public bool AddCanvas(string xaml, int numbers, int texts, int switches = 0, Func<string?>? xamlAgain = null)
    {
        if (!Ready || !HasCanvas) return false;
        ArgumentNullException.ThrowIfNull(xaml);
        _canvasNumbers = (uint)Math.Clamp(numbers, 0, MaxNumbers);
        _texts = new string?[Math.Clamp(texts, 0, MaxTexts)];
        var user = _mod.Bind("hud", "canvas", (Func<string?>)(() => xamlAgain?.Invoke()), out bool rebound);
        if (rebound)
        {
            if (_mod.Slot.HudCanvasXaml == xaml) return true;
            _mod.Log("HUD canvas: a reloaded copy can't change the canvas's XAML; the game keeps the first until it restarts");
            return false;
        }
        using var u = new Utf8Scope();
        var canvas = new FH2HudCanvas
        {
            Size = (uint)sizeof(FH2HudCanvas),
            Xaml = u.Str(xaml),
            Numbers = (uint)numbers,
            Texts = (uint)texts,
            Switches = (uint)switches,
            XamlAgain = &Callbacks.HudXamlAgain,
            User = user,
        };
        if (Interface->AddHudCanvas(H, &canvas) == 0) return false;
        _mod.Slot.HudCanvasXaml = xaml;
        return true;
    }

    /// <summary>Your layer's status now. Cheap, any thread, and it keeps your lease.</summary>
    public HudStatus Status => Ready ? (HudStatus)Interface->HudStatus(H) : HudStatus.None;

    /// <summary>
    /// Shows these of your parts (fading in), and hides the rest; <see cref="HudParts.None"/> hides the layer. Showing
    /// yours hides another mod's layer. Any thread.
    /// </summary>
    public bool Show(HudParts parts) => Ready && Interface->ShowHudLayer(H, (uint)parts) != 0;

    /// <summary>Hides the whole layer; <paramref name="instant"/> without the fade.</summary>
    public bool Hide(bool instant = false) => Show(instant ? HudParts.Instant : HudParts.None);

    /// <summary>
    /// Holds the game's own HUD hidden (its speedometer, map, prompts and notifications) while true; the game's
    /// notifications wait until it's let go. Hold it while your layer is up, and no longer. Any thread.
    /// </summary>
    public bool HoldGameHud(bool hold) => Ready && Interface->HoldGameHud(H, hold ? 1 : 0) != 0;

    /// <summary>A white blink across the picture, while your layer is shown.</summary>
    public bool Shutter() => Ready && Interface->PulseHud(H, 1) != 0;

    /// <summary>
    /// A line in the shared feed, above the minimap: <paramref name="name"/> (24, may be null) in white, then
    /// <paramref name="text"/> (64). It stays <paramref name="ms"/> (2000 to 30000; 0 for 8000) of HUD time. Needs a
    /// layer with <see cref="HudParts.Feed"/>. Any thread.
    /// </summary>
    public bool PostFeed(string? name, string text, HudFeedStyle style = HudFeedStyle.Plain, int ms = 0)
    {
        if (!Ready || Interface->Version < 2) return false;
        using var u = new Utf8Scope();
        var line = new FH2HudFeedLine
        {
            Size = (uint)sizeof(FH2HudFeedLine),
            Name = u.Str(name),
            Text = u.Str(text),
            Style = (uint)style,
            Ms = (uint)Math.Max(0, ms),
        };
        return Interface->PostHudFeed(H, &line) != 0;
    }

    /// <summary>
    /// The canvas's numbers from N0, all at once (any thread, as often as you like). Each one that changed costs the
    /// game's UI about 0.05 ms in its frame: round to what can be seen, and keep the ones changing together to a few
    /// dozen.
    /// </summary>
    public bool SetNumbers(ReadOnlySpan<float> numbers)
    {
        if (!Ready || !HasCanvas || numbers.Length == 0) return false;
        uint n = (uint)numbers.Length;
        if (_canvasNumbers != 0) n = Math.Min(n, _canvasNumbers);
        fixed (float* p = numbers) return Interface->SetHudCanvasNumbers(H, p, n) != 0;
    }

    /// <summary>
    /// The canvas's text T<paramref name="which"/> (256 characters). Unchanged text isn't sent; a text changes on screen
    /// at most 10 times a second. Any thread.
    /// </summary>
    public bool SetText(int which, string? text)
    {
        if (!Ready || !HasCanvas || which < 0) return false;
        text ??= "";
        var cache = _texts;
        if (which < cache.Length)
        {
            if (cache[which] == text) return true;
        }
        using var u = new Utf8Scope();
        if (Interface->SetHudCanvasText(H, (uint)which, u.Str(text)) == 0) return false;
        if (which < cache.Length) cache[which] = text;
        return true;
    }

    /// <summary>The canvas's switches, bit k for B<i>k</i>. Any thread.</summary>
    public bool SetSwitches(uint switches) => Ready && HasCanvas && Interface->SetHudCanvasSwitches(H, switches) != 0;
}

public abstract partial class Mod
{
    private HudLayer? _hudLayer;

    /// <summary>Your mod's HUD layer (a preview of the platform's, from 2.9.0): its canvas, its feed. Not to be confused
    /// with FH2's <c>Hud</c> class, which hides and shows the game's own.</summary>
    public HudLayer HudLayer => _hudLayer ??= new HudLayer(this);
}
