using System.Numerics;
using FH2ModPlatform.Interop;

namespace FH2ModPlatform;

// Platform 2.9.1 (API 11) and 2.9.3 (API 12): texts in the game's own pages, leaving the pause menu, a taken-over tile's
// icon, the map, fast travel. On an older platform each does nothing and returns false.
public abstract unsafe partial class Mod
{
    private bool Has(ApiLevel level) => _handle is not null && ModPlatform.IsAttached && ModPlatform.Supports(level);

    /// <summary>
    /// A text of yours in one of the game's own pages: in its XAML (a UI file you replace with SetFile), the binding
    /// <c>{Binding FH2Mod_Text_&lt;name&gt;}</c> shows what <paramref name="get"/> gives back. It's asked for by each page
    /// object that reads it, which it's given: the name tag over each car is one page per car, so each can show its own.
    /// <paramref name="name"/> is 1 to 40 letters, digits or '_', starting with your mod's name ("MyMod_Tag").
    /// From OnInit, before the game loads the page. Runs on the game's UI thread: keep it short.
    /// </summary>
    /// <remarks>
    /// The game keeps every different text for the session: keep to a small set (past 256 for one name, the rest read
    /// as empty). After it changes, call <see cref="PageTextChanged"/> so the pages read it again.
    /// </remarks>
    public bool AddPageText(string name, Func<nint, string> get)
    {
        if (!Has(ApiLevel.PageTexts)) return false;
        var user = Bind("pagetext", name, get, out bool rebound);
        if (rebound) return true;
        using var u = new Utf8Scope();
        return Api->AddPageText(H, u.Str(name), &Callbacks.PageText, user) != 0;
    }

    /// <summary>The same, one text for every page that shows it.</summary>
    public bool AddPageText(string name, Func<string> get) => AddPageText(name, _ => get());

    /// <summary>
    /// The text <paramref name="name"/> changed: the pages showing it read it again, at the game's next tick. Give the
    /// page (as your get function was given it) for that one, or 0 for every page. Any thread.
    /// </summary>
    public void PageTextChanged(string name, nint page = 0)
    {
        if (!Has(ApiLevel.PageTexts)) return;
        using var u = new Utf8Scope();
        Api->PageTextChanged(H, u.Str(name), (void*)page);
    }

    /// <summary>
    /// From a tile page's <see cref="PageOptions.ButtonPressed"/> (or a message box's choice over it): once it returns,
    /// the player leaves the pause menu altogether and is back driving, as the pause menu's own B does. False if it
    /// wasn't from there, or the pause menu couldn't be changed this session.
    /// </summary>
    public bool CloseMenus() => Has(ApiLevel.MapAndTravel) && Api->CloseMenus(H) != 0;

    /// <summary>
    /// The icon on the pause tile your page took over (<see cref="PageOptions.Tile"/>): a texture as the game's XAML
    /// names one ("/ForzaUI;component/Textures/Anthem/Icons/PauseMenu/RoadTripProgress.png"), one of the game's or one
    /// you gave with SetFile; null for the game's. It fills the tile without stretching, so a photo works too. From OnInit.
    /// </summary>
    public bool SetPageTileIcon(string pageKey, string? icon)
    {
        if (!Has(ApiLevel.MapAndTravel)) return false;
        using var u = new Utf8Scope();
        return Api->SetPageTileIcon(H, u.Str(pageKey), u.Str(icon)) != 0;
    }

    /// <summary>
    /// Opens the game's map, as its map button does while driving in free roam: at the game's next free-roam update
    /// (within 5 s, or not at all). Any thread.
    /// </summary>
    public bool OpenMap() => Has(ApiLevel.MapAndTravel) && Api->OpenMap(H) != 0;

    /// <summary>
    /// Your car to the road nearest <paramref name="at"/>, with the game's own fast travel: its loading screen, the
    /// world streamed in there, the car put down on the road. Starts at the game's next free-roam update (within 5 s,
    /// or not at all), so only while driving in free roam. Any thread. (FH2's <c>Player.TeleportTo</c> does it without the
    /// loading screen.)
    /// </summary>
    public bool FastTravel(Vector3 at)
    {
        if (!Has(ApiLevel.MapAndTravel)) return false;
        float* p = stackalloc float[3] { at.X, at.Y, at.Z };
        return Api->FastTravel(H, p) != 0;
    }
}
