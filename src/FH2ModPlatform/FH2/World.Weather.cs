using System.Xml.Linq;
using FH2ModPlatform;

namespace FH2;

/// <summary>One of the game's weather presets (media\weather\Presets.xml): its name and how bad it is.</summary>
/// <param name="Name">"Clear", "CloudyA", "ThreateningStormACloudyA", "StormBCloudyA"...</param>
/// <param name="Severity">"Clear", "Cloudy", "Threatening", "Stormy"...</param>
public sealed record WeatherPreset(string Name, string Severity);

// The weather, forced and let go, as the game's own SetWeatherControl state does it (FH2 EventLab's findings).
public static unsafe partial class World
{
    private static IReadOnlyList<WeatherPreset>? s_presets;
    private static bool s_weatherForced;

    /// <summary>
    /// The game's weather presets, in its own order, from media\weather\Presets.xml: the names <see cref="SetWeather"/>
    /// takes. Empty if the file couldn't be read. Any thread.
    /// </summary>
    public static IReadOnlyList<WeatherPreset> WeatherPresets => s_presets ??= ReadPresets("Presets.xml");

    private static IReadOnlyList<WeatherPreset> ReadPresets(string file)
    {
        try
        {
            var path = Path.Combine(ModPlatform.GameDir, "media", "weather", file);
            return XDocument.Load(path).Root!.Elements("Preset")
                .Select(e => new WeatherPreset((string?)e.Attribute("name") ?? "", (string?)e.Attribute("severity") ?? ""))
                .Where(p => p.Name.Length > 0).ToList();
        }
        catch
        {
            return [];
        }
    }

    private static nint WeatherManager()
    {
        var b = Game.Base;
        if (Game.Mismatch(b, Addresses.Weather) is { } bad)
        {
            if (!s_toldWeather) Game.Log(ModPlatform.GameOwner, $"World weather off: the game's code isn't as expected at {bad}");
            s_toldWeather = true;
            return 0;
        }
        if (!GameCode.TryRead<nint>(b + Addresses.PlayerManagerGlobal, out var pm) || pm == 0) return 0;
        var player = ((delegate* unmanaged<nint, int, nint>)(b + Addresses.LocalPlayer.Offset))(pm, 1);
        return player == 0 ? 0 : ((delegate* unmanaged<nint, nint>)(b + Addresses.WeatherOf.Offset))(player);
    }

    private static bool s_toldWeather;

    internal static nint WeatherManagerObject => WeatherManager();

    /// <summary>
    /// The weather preset in force now (one of <see cref="WeatherPresets"/>), or null if it isn't known. On Storm Island
    /// the game has presets of its own (Presets_Island.xml), so the name may not match there. Game thread only.
    /// </summary>
    public static string? Weather
    {
        get
        {
            Game.RequireGameThread("World.Weather");
            var w = WeatherManager();
            if (w == 0 || !GameCode.TryRead<int>(w + Addresses.WeatherPresetField, out var i)) return null;
            var list = WeatherPresets;
            return i >= 0 && i < list.Count ? list[i].Name : null;
        }
    }

    /// <summary>
    /// Forces the weather to <paramref name="preset"/> (a name from <see cref="WeatherPresets"/>, "StormBCloudyA" say), as
    /// an event's weather does. It holds until you call <see cref="ReleaseWeather"/>. False for a name the game hasn't
    /// got, or while there's no world (the title screen, loading). Game thread only.
    /// </summary>
    public static bool SetWeather(string preset)
    {
        Game.RequireGameThread("World.SetWeather");
        var list = WeatherPresets;
        // The game's lookup gives 0 for a name it hasn't got, the same as for its first preset: check the name first.
        if (list.Count > 0 && !list.Any(p => p.Name.Equals(preset, StringComparison.Ordinal))) return false;
        var w = WeatherManager();
        if (w == 0) return false;
        var b = Game.Base;
        var name = s_presetNames.GetOrAdd(preset, GameCode.NewStdString);
        int index = ((delegate* unmanaged<nint, nint, int>)(b + Addresses.FindWeatherPreset.Offset))(w, name);
        byte* control = stackalloc byte[0x40];
        new Span<byte>(control, 0x40).Clear();
        control[0] = 1;
        *(int*)(control + 4) = index;
        control[0x32] = 1;
        *(float*)(control + 0x34) = 1.0f;
        control[0x38] = 1;
        ((delegate* unmanaged<nint, byte*, void>)(b + Addresses.SetWeatherControl.Offset))(w, control);
        s_weatherForced = true;
        return true;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, nint> s_presetNames = new();

    /// <summary>
    /// Lets the weather go its own way again. It changes from what you forced as the game's weather does, which can take
    /// minutes; force the preset that was there before first for a quicker change back. Game thread only.
    /// </summary>
    public static void ReleaseWeather()
    {
        Game.RequireGameThread("World.ReleaseWeather");
        var w = WeatherManager();
        if (w != 0) ((delegate* unmanaged<nint, void>)(Game.Base + Addresses.ReleaseWeatherCode.Offset))(w);
        s_weatherForced = false;
    }

    /// <summary>A hosted mod went: weather it forced goes back to the game.</summary>
    internal static void ForgetWeather()
    {
        if (!s_weatherForced) return;
        s_weatherForced = false;
        Game.Run(() =>
        {
            var w = WeatherManager();
            if (w != 0) ((delegate* unmanaged<nint, void>)(Game.Base + Addresses.ReleaseWeatherCode.Offset))(w);
        });
    }
}
