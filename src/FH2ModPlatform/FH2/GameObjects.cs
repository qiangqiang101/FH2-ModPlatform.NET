using FH2ModPlatform;

namespace FH2;

/// <summary>
/// The game's own objects that natives take (<c>GameCode.Call(Natives.Garage.IsFull, GameObjects.Garage)</c>): each is
/// 0 when the game hasn't got it now (the title screen, loading, no race). Game thread only.
/// </summary>
/// <remarks>
/// These are the objects the FH2 classes use themselves, found the same way and checked the same way. An object can go
/// at any time the game moves on (an event ends, you go to the garage): get it again each frame rather than keeping it.
/// </remarks>
public static unsafe class GameObjects
{
    /// <summary>The profile's garage (GARAGE natives).</summary>
    public static nint Garage { get { Game.RequireGameThread("GameObjects.Garage"); return Profile.Garage; } }

    /// <summary>The player manager (GAME::LOCAL_PLAYER's first argument).</summary>
    public static nint PlayerManager
    {
        get
        {
            Game.RequireGameThread("GameObjects.PlayerManager");
            return GameCode.TryRead<nint>(Game.Base + Addresses.PlayerManagerGlobal, out var pm) ? pm : 0;
        }
    }

    /// <summary>The weather manager (WEATHER natives).</summary>
    public static nint WeatherManager { get { Game.RequireGameThread("GameObjects.WeatherManager"); return World.WeatherManagerObject; } }

    /// <summary>The camera director (CAMERA::DIRECTOR_* natives).</summary>
    public static nint CameraDirector { get { Game.RequireGameThread("GameObjects.CameraDirector"); return Camera.DirectorObject; } }

    /// <summary>The radio system (RADIO::SET_STATION).</summary>
    public static nint RadioSystem
    {
        get
        {
            Game.RequireGameThread("GameObjects.RadioSystem");
            var b = Game.Base;
            return GameCode.TryRead<nint>(b + Addresses.RadioSystemGlobal, out var r) && r != 0 &&
                   GameCode.TryRead<nint>(r, out var vt) && vt == b + Addresses.RadioSystemVtable ? r : 0;
        }
    }

    /// <summary>The career's navigation module (NAVIGATION natives); 0 unless a mod called World.PrepareRoutes in OnInit.</summary>
    public static nint CareerNavigation { get { Game.RequireGameThread("GameObjects.CareerNavigation"); return World.NavigationObject; } }

    /// <summary>The race's participant list (RACE::SORT_STANDINGS); 0 outside a race, or before a mod used Race.</summary>
    public static nint RaceParticipants { get { Game.RequireGameThread("GameObjects.RaceParticipants"); return Race.IsRunning ? Race.ListObject : 0; } }

    /// <summary>The race's options, CGameOptions (RACE::ROUTE_ID and the counts).</summary>
    public static nint RaceOptions { get { Game.RequireGameThread("GameObjects.RaceOptions"); return Race.OptionsObject; } }

    /// <summary>The car spawner (TRAFFIC natives); 0 until a mod first set World.TrafficEnabled or FreeRoamDrivatarsEnabled.</summary>
    public static nint CarSpawner { get { Game.RequireGameThread("GameObjects.CarSpawner"); return World.CarSpawnerObject; } }
}
