using FH2ModPlatform.Interop;
using FH2ModPlatform.Native;

namespace FH2ModPlatform;

/// <summary>
/// The platform itself: what's the same for every mod in the process. Valid
/// once the platform has called in (inside and after <see cref="Mod.OnInit"/>).
/// </summary>
public static unsafe class ModPlatform
{
    /// <summary>The platform version this SDK was built against (the platform submodule's), passed in <see cref="ModInfo.PlatformVersion"/> by default.</summary>
    public const string BuiltAgainstVersion = "2.8.0";

    /// <summary>The <c>FH2MOD_API_VERSION</c> this SDK was built against.</summary>
    public const ApiLevel BuiltAgainstApi = ApiLevel.TitleEntries;

    private static FH2ModApi* s_api;

    /// <summary>The raw function table, for anything the wrapper doesn't cover.</summary>
    public static FH2ModApi* Api => s_api is not null ? s_api : throw new InvalidOperationException("The FH2 Mod Platform hasn't called in yet.");

    /// <summary>True once the platform has passed in its API.</summary>
    public static bool IsAttached => s_api is not null;

    /// <summary>True when loaded through FH2DotNet.dll (a shared runtime), false when compiled to a NativeAOT DLL of its own.</summary>
    public static bool IsHosted { get; internal set; }

    private static FH2Mod* s_gameOwner;

    /// <summary>
    /// Whose name the FH2 classes' own hooks and log lines go under: the host (Platform.NET) for
    /// hosted mods, which share them, or the mod itself when it's a NativeAOT DLL.
    /// </summary>
    internal static FH2Mod* GameOwner
    {
        get => s_gameOwner;
        set { if (s_gameOwner is null) s_gameOwner = value; }
    }

    internal static void Attach(FH2ModApi* api)
    {
        if (api is null) throw new ArgumentNullException(nameof(api));
        s_api = api;
    }

    /// <summary>The platform's <c>api_version</c>.</summary>
    public static ApiLevel ApiVersion => (ApiLevel)Api->ApiVersion;

    /// <summary>True if the running platform offers <paramref name="level"/>'s functions.</summary>
    public static bool Supports(ApiLevel level) => Api->ApiVersion >= (uint)level;

    internal static void Require(ApiLevel level, string what)
    {
        if (!Supports(level))
            throw new NotSupportedException(
                $"{what} needs FH2 Mod Platform API {(uint)level}, but the installed platform ({PlatformVersion}) has API {Api->ApiVersion}.");
    }

    /// <summary>The running platform's version, like "2.8.0".</summary>
    public static string PlatformVersion => NativeString.FromUtf8(Api->PlatformVersion) ?? "";

    // ---- The game's own files ---------------------------------------------------------------------

    /// <summary>
    /// A file of the game's, as it shipped: <paramref name="mediaPath"/> is under its media folder, and a part ending in
    /// .zip is read into ("Physics/SurfaceTypes.xml", "_library/Shaders.zip/carpaint.durango.vso",
    /// "Stripped/StringTables/EN.zip/Data_Car.str"). Null if it isn't there. Any thread.
    /// </summary>
    /// <remarks>
    /// The game's files, not what mods replace them with (SetFile): to change one, read it here and hand your copy to
    /// SetFile.
    /// </remarks>
    public static byte[]? ReadGameFile(string mediaPath)
    {
        var parts = mediaPath.Replace('\\', '/').Trim('/').Split('/');
        var path = Path.Combine(GameDir, "media");
        for (int i = 0; i < parts.Length; i++)
        {
            path = Path.Combine(path, parts[i]);
            if (!parts[i].EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || i == parts.Length - 1) continue;
            // Into the zip: the rest of the path is an entry in it (matched without regard to case, as the game does).
            var entryName = string.Join('/', parts, i + 1, parts.Length - i - 1);
            try
            {
                using var zip = System.IO.Compression.ZipFile.OpenRead(path);
                var entry = zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').Equals(entryName, StringComparison.OrdinalIgnoreCase));
                if (entry is null) return null;
                using var s = entry.Open();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                return ms.ToArray();
            }
            catch (IOException) { return null; }
            catch (InvalidDataException) { return null; }
        }
        try { return File.Exists(path) ? File.ReadAllBytes(path) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    // ---- The player's language (API 10, platform 2.9.0) ----------------------------------------

    private static bool HasLanguage => IsAttached && Supports(ApiLevel.UiTemplates);

    /// <summary>
    /// The game's text language, as its string tables are named: "EN", "GB", "DE", "FR", "ES", "MX", "IT",
    /// "BR", "NL", "PL", "RU", "JP", "KO", "CHT", "CZ", "HU". Null until the game has picked it (a few
    /// seconds after it starts), and on platforms before 2.9.0. Cheap enough to ask every frame.
    /// </summary>
    public static string? GameLanguage
    {
        get
        {
            if (!HasLanguage) return null;
            byte* code = stackalloc byte[16];
            return Api->GameLanguage(code, 16) != 0 ? NativeString.FromUtf8(code) : null;
        }
    }

    /// <summary>
    /// The language text is translated into, as a BCP-47 tag ("en", "pl", "pt-BR", "zh-Hant"...): the
    /// game's, once it has one; before that, the one it had last time. "en" on platforms before 2.9.0.
    /// </summary>
    public static string Language => HasLanguage ? NativeString.FromUtf8(Api->Language()) ?? "en" : "en";

    /// <summary>
    /// <paramref name="value"/> with <paramref name="decimals"/> digits after the point (0 to 6), the way
    /// the player's language writes numbers: 1,234.5 in English, 1.234,5 in German.
    /// </summary>
    public static string FormatNumber(double value, int decimals = 0)
    {
        decimals = Math.Clamp(decimals, 0, 6);
        if (HasLanguage)
        {
            byte* buf = stackalloc byte[64];
            if (Api->FormatNumber(value, decimals, buf, 64) > 0) return NativeString.FromUtf8(buf) ?? "";
        }
        return value.ToString("N" + decimals, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>A date the way the player's language writes it: 24.10.2026 in German, 2026-10-24 in English.</summary>
    public static string FormatDate(DateOnly date)
    {
        if (HasLanguage)
        {
            byte* buf = stackalloc byte[32];
            if (Api->FormatDate(date.Year, date.Month, date.Day, buf, 32) > 0) return NativeString.FromUtf8(buf) ?? "";
        }
        return date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The folder with azimuth.exe, no trailing slash.</summary>
    public static string AzimuthDir => NativeString.FromUtf16(Api->AzimuthDir) ?? "";

    /// <summary>The game's mods folder: fh2-mods, or fh2ff-mods in Fast &amp; Furious.</summary>
    public static string ModsDir => Path.Combine(AzimuthDir, IsFastAndFurious ? "fh2ff-mods" : "fh2-mods");

    /// <summary>The hosted .NET mods' folder: fh2-mods-dotnet, or fh2ff-mods-dotnet in Fast &amp; Furious.</summary>
    public static string DotNetModsDir => Path.Combine(AzimuthDir, IsFastAndFurious ? "fh2ff-mods-dotnet" : "fh2-mods-dotnet");

    private static int s_game;   // 0 not read yet, else a GameKind

    /// <summary>
    /// The game the platform runs for: Forza Horizon 2, or Forza Horizon 2 Presents Fast &amp; Furious (API 14; before it,
    /// always Forza Horizon 2). Reading it here doesn't mark your mod: read <see cref="Mod.RunningGame"/> for that.
    /// </summary>
    public static GameKind Game
    {
        get
        {
            if (s_game == 0) s_game = (int)(Supports(ApiLevel.FastAndFurious) ? (GameKind)Api->Game() : GameKind.ForzaHorizon2);
            return (GameKind)s_game;
        }
    }

    /// <summary>True when the game is Forza Horizon 2 Presents Fast &amp; Furious.</summary>
    public static bool IsFastAndFurious => Game == GameKind.FastAndFurious;

    /// <summary>
    /// The running game's offset for one of Forza Horizon 2's (FH2's own in FH2): Fast &amp; Furious's counterpart, or
    /// 0 when the platform doesn't know it (it knows the offsets it uses and fh2game.h's). API 14; before it, the
    /// offset itself.
    /// </summary>
    public static nint GameOffset(nint fh2Offset) =>
        Supports(ApiLevel.FastAndFurious) ? (nint)Api->GameOffset((nuint)fh2Offset) : fh2Offset;

    /// <summary>The game's image size: the 24 Nov 2015 FH2 exe's, or Fast &amp; Furious's 27 Jul 2015 exe's.</summary>
    internal static uint GameImageSize => IsFastAndFurious ? 0x3A89000u : 0x3A18000u;

    /// <summary>True if <paramref name="at"/> is in the game's image.</summary>
    internal static bool InGame(nint at)
    {
        nint b = GameBase;
        return b != 0 && at >= b && at < b + (nint)GameImageSize;
    }

    /// <summary>The game's Mount folder (game:\), or "" if not found.</summary>
    public static string GameDir => NativeString.FromUtf16(Api->GameDir) ?? "";

    /// <summary>Base address of the mapped game, or 0 if it isn't mapped yet.</summary>
    public static nint GameBase => (nint)Api->GameBase();

    /// <summary>Waits until the game is mapped (or the timeout passes) and returns its base, or 0. Don't call it from <see cref="Mod.OnInit"/>.</summary>
    public static nint WaitForGame(TimeSpan? timeout = null) => (nint)Api->WaitForGame(Ms(timeout));

    /// <summary>
    /// Waits until the game is mapped and Extra Options has finished patching it: then
    /// it's safe to hook game code. Returns the game's base, or 0 on timeout. Call it from your own thread.
    /// </summary>
    public static nint WaitForCode(TimeSpan? timeout = null)
    {
        Require(ApiLevel.Hooks, nameof(WaitForCode));
        return (nint)Api->WaitForCode(Ms(timeout));
    }

    /// <summary>Waits until every mod's fh2mod_init has returned. False on timeout, and straight away from inside OnInit.</summary>
    public static bool WaitForMods(TimeSpan? timeout = null)
    {
        Require(ApiLevel.Files, nameof(WaitForMods));
        return Api->WaitForMods(Ms(timeout)) != 0;
    }

    /// <summary>The interface another mod published as <paramref name="name"/>, if at least <paramref name="minVersion"/>; otherwise 0.</summary>
    public static nint GetInterface(string name, uint minVersion)
    {
        Require(ApiLevel.Files, nameof(GetInterface));
        using var u = new Utf8Scope();
        return (nint)Api->GetInterface(u.Str(name), minVersion);
    }

    /// <summary>The published interface as a struct of function pointers, or null.</summary>
    public static T* GetInterface<T>(string name, uint minVersion) where T : unmanaged => (T*)GetInterface(name, minVersion);

    /// <summary>The version of the registered mod called <paramref name="name"/>, or null if it isn't installed.</summary>
    public static string? ModVersion(string name)
    {
        Require(ApiLevel.Files, nameof(ModVersion));
        using var u = new Utf8Scope();
        return NativeString.FromUtf8(Api->ModVersion(u.Str(name)));
    }

    /// <summary>True when the game was started from the FH2MP launcher. False on platforms before 2.8.0.</summary>
    public static bool PlayingOnline => Supports(ApiLevel.TitleEntries) && Api->PlayingOnline() != 0;

    /// <summary>This run of the game's id, like "20261021-203224-1234".</summary>
    public static string SessionId
    {
        get
        {
            Require(ApiLevel.TitleEntries, nameof(SessionId));
            return NativeString.FromUtf8(Api->SessionId()) ?? "";
        }
    }

    internal static uint Ms(TimeSpan? t) =>
        t is not { } v || v == Timeout.InfiniteTimeSpan ? 0xFFFFFFFFu
        : (uint)Math.Clamp(v.TotalMilliseconds, 0, 0xFFFFFFFEu);
}
