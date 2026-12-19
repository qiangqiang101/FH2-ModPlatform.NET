using System.Runtime.InteropServices;
using FH2ModPlatform;
using FH2ModPlatform.Interop;

namespace FH2;

/// <summary>The game's two maps, by their track ids.</summary>
public enum GameMap
{
    /// <summary>No world loaded, or one the SDK doesn't know.</summary>
    Unknown = 0,
    /// <summary>Southern Europe (track 542, "Anthem").</summary>
    Mainland = 542,
    /// <summary>The Storm Island expansion (track 549, "Test03").</summary>
    StormIsland = 549,
}

// The game's own trip between the maps (FH2 EventLab's findings, travel.cpp): its track_swap state stops the car, fades,
// shows the loading screen, swaps the map and drives on. The state is started by an entity group of the SDK's own,
// loaded from inside free roam's pause flow update (the only place the state flow's context is there).
public static unsafe partial class World
{
    private const string TravelGroupPrefix = "entities_fh2dotnet_";
    private static bool s_travelPrepared;
    private static bool s_travelHooked;
    private static readonly object s_travelLock = new();
    private static void** s_waitUpdateOriginal;
    private static int s_travelWant;             // the map asked for (its track id), 0 for none
    private static long s_travelWantUntil;       // given up after this (Environment.TickCount64)
    private static nint s_travelReceipt;         // the last trip's group (a Shared, 16 bytes), let go at the next

    /// <summary>The map you're on now; <see cref="GameMap.Unknown"/> without a world (the title screen). Any thread.</summary>
    public static GameMap Map
    {
        get
        {
            var b = Game.Base;
            if (b == 0 || !GameCode.TryRead<nint>(b + Addresses.WorldTrackGlobal, out var w) || w == 0 ||
                !GameCode.TryRead<int>(w + Addresses.WorldTrackId, out var id)) return GameMap.Unknown;
            return id is (int)GameMap.Mainland or (int)GameMap.StormIsland ? (GameMap)id : GameMap.Unknown;
        }
    }

    /// <summary>
    /// Gives the game the two small entity groups <see cref="TravelTo"/> starts its trips with. From OnInit only (they're
    /// files, which the game reads as it starts). Hosted mods and scripts don't need it: Platform.NET does it for them.
    /// </summary>
    public static bool PrepareMapTravel()
    {
        lock (s_travelLock)
        {
            if (s_travelPrepared) return true;
            var owner = ModPlatform.GameOwner;
            if (owner is null || !ModPlatform.IsAttached) return false;
            bool ok = true;
            foreach (var (map, state) in new[] { (GameMap.StormIsland, "track_swap.root_island"), (GameMap.Mainland, "track_swap.root_mainland"),
                                                 (CarReload, "car_reload.root") })
            {
                if (Port.IsFF && map != CarReload) continue;   // Fast & Furious has one map; its car_reload flow is FH2's
                var xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<entity_group id=\"fh2dotnet_travel\">\r\n  <entity id=\"fh2dotnet_travel\">\r\n" +
                          "    <component type=\"GameStateMachineComponent\" id=\"fh2dotnet_travel_flow\">\r\n" +
                          $"      <property id=\"TargetFlow\" value=\"{state}\" />\r\n      <property id=\"Autostart\" value=\"true\" />\r\n" +
                          "    </component>\r\n  </entity>\r\n</entity_group>\r\n";
                var data = System.Text.Encoding.UTF8.GetBytes(xml);
                using var u = new Utf8Scope();
                fixed (byte* d = data)
                    ok &= ModPlatform.Api->SetFile(owner, u.Str($"EntityModel/{GroupName(map)}.xml"), d, (nuint)data.Length) != 0;
            }
            s_travelPrepared = ok;
            if (!ok) Game.Log(owner, "World.TravelTo off: the platform didn't take its entity groups");
            return ok;
        }
    }

    private static string GroupName(GameMap map) =>
        TravelGroupPrefix + (map == CarReload ? "carreload" : map == GameMap.StormIsland ? "island" : "mainland");

    // Not a map: the game's car_reload flow (store the car's place, fade, unload and load the player's car, put it back),
    // started the same way: Player.DriveCar.
    internal const GameMap CarReload = (GameMap)1;

    /// <summary>Queues the car_reload flow for free roam's next update. False if it can't be started.</summary>
    internal static bool QueueCarReload()
    {
        var b = Game.RequireBase("Player.DriveCar");
        if (!s_travelPrepared || !HookTravel(b)) return false;
        Volatile.Write(ref s_travelWantUntil, Environment.TickCount64 + 30_000);
        Volatile.Write(ref s_travelWant, (int)CarReload);
        return true;
    }

    /// <summary>
    /// Takes the player to <paramref name="map"/> with the game's own trip: the car stops, the screen fades, the loading
    /// screen shows, and you drive on there (on Storm Island, at its arrival point). It starts at free roam's next
    /// update, so only while driving in free roam (it's dropped after 30 s otherwise). False if the trip can't be made:
    /// no entity groups (see <see cref="PrepareMapTravel"/>), the game's code isn't as expected, you're on that map
    /// already, or Storm Island isn't installed (the game then does nothing). Any thread.
    /// </summary>
    public static bool TravelTo(GameMap map)
    {
        if (map is not (GameMap.Mainland or GameMap.StormIsland)) throw new ArgumentOutOfRangeException(nameof(map));
        if (Port.IsFF) return false;   // Fast & Furious has one map
        var b = Game.RequireBase("World.TravelTo");
        if (!s_travelPrepared || Map == map || !HookTravel(b)) return false;
        Volatile.Write(ref s_travelWantUntil, Environment.TickCount64 + 30_000);
        Volatile.Write(ref s_travelWant, (int)map);
        return true;
    }

    // At the first trip: the slot is hooked late (the platform hooks it too; hook_pointer chains them).
    private static bool HookTravel(nint b)
    {
        lock (s_travelLock)
        {
            if (s_travelHooked) return true;
            var owner = ModPlatform.GameOwner;
            var bad = Game.Mismatch(b, Addresses.MapTravel);
            if (bad is not null ||
                !GameCode.SlotMatchesBuild(b + Addresses.WaitForPauseUpdateSlot, b + Addresses.WaitForPauseUpdate.Offset))
            {
                Game.Log(owner, $"World.TravelTo off: the game's code isn't as expected{(bad is null ? " (the pause flow's update slot)" : " at " + bad)}");
                return false;
            }
            s_waitUpdateOriginal = (void**)NativeMemory.AllocZeroed((nuint)sizeof(void*));
            s_travelReceipt = (nint)NativeMemory.AllocZeroed(16);
            using var u = new Utf8Scope();
            var hook = ModPlatform.Api->HookPointer(owner, u.Str("FH2 map travel (WaitForPause update)"), (void**)(b + Addresses.WaitForPauseUpdateSlot),
                (delegate* unmanaged<nint, void>)&OnWaitForPause, s_waitUpdateOriginal);
            s_travelHooked = hook is not null && ModPlatform.Api->EnableHooks(owner, hook) != 0;
            if (!s_travelHooked) Game.Log(owner, "World.TravelTo off: couldn't hook free roam's pause flow");
            return s_travelHooked;
        }
    }

    [UnmanagedCallersOnly]
    private static void OnWaitForPause(nint self)
    {
        ((delegate* unmanaged<nint, void>)*s_waitUpdateOriginal)(self);
        try
        {
            int want = Volatile.Read(ref s_travelWant);
            if (want == 0) return;
            if (Environment.TickCount64 > Volatile.Read(ref s_travelWantUntil))
            {
                s_travelWant = 0;
                Game.Log(ModPlatform.GameOwner, "World.TravelTo: not driving in free roam in time: no trip");
                return;
            }
            var b = Game.Base;
            if (((delegate* unmanaged<nint, byte>)(b + Addresses.FlowTookTransition.Offset))(self) != 0) return;   // the next update
            want = Interlocked.Exchange(ref s_travelWant, 0);
            if (want != 0) LoadTravelGroup(b, (GameMap)want);
        }
        catch (Exception e)
        {
            Game.Log(ModPlatform.GameOwner, "World.TravelTo: " + e.Message);   // never out of the game's code
        }
    }

    private static void LoadTravelGroup(nint b, GameMap map)
    {
        var owner = ModPlatform.GameOwner;
        var context = ((delegate* unmanaged<nint, nint>)(b + Addresses.FlowContext.Offset))(0);
        if (context == 0)
        {
            Game.Log(owner, "World.TravelTo: no state flow context here: no trip");
            return;
        }
        nint* system = stackalloc nint[2], manager = stackalloc nint[2], parent = stackalloc nint[2];
        system[0] = system[1] = manager[0] = manager[1] = parent[0] = parent[1] = 0;
        ((delegate* unmanaged<nint, nint*, nint*>)(b + Addresses.EntitySystemOf.Offset))(context, system);
        if (system[0] == 0)
        {
            Game.Log(owner, "World.TravelTo: no entity system: no trip");
            return;
        }
        ((delegate* unmanaged<nint, nint*, nint*>)(b + Addresses.EntityGroupManager.Offset))(system[0], manager);
        if (manager[0] != 0)
        {
            ReleaseShared((nint*)s_travelReceipt);   // the last trip's group
            byte* name = stackalloc byte[32];
            new Span<byte>(name, 32).Clear();
            *(ulong*)(name + 24) = 15;
            var text = GroupName(map);
            var ascii = System.Text.Encoding.ASCII.GetBytes(text + "\0");
            fixed (byte* t = ascii)
                ((delegate* unmanaged<byte*, byte*, nuint, nint>)(b + Addresses.StringAssign.Offset))(name, t, (nuint)text.Length);
            // (it takes the name and the parent)
            ((delegate* unmanaged<nint, nint*, byte*, nint*, byte, byte, nint*>)(b + Addresses.LoadEntityGroup.Offset))(
                manager[0], (nint*)s_travelReceipt, name, parent, 1, 0);
            if (*(ulong*)(name + 24) >= 16)
                ((delegate* unmanaged<nint, void>)(b + Addresses.GameDelete.Offset))(*(nint*)name);
            Game.Log(owner, (map == CarReload ? "Player.DriveCar: the game's car reload" :
                             $"World.TravelTo: the game's trip to {(map == GameMap.StormIsland ? "Storm Island" : "the mainland")}") +
                            (((nint*)s_travelReceipt)[1] == 0 ? " (no receipt: refused?)" : ""));
            ReleaseShared(manager);
        }
        else Game.Log(owner, "World.TravelTo: no entity group manager: no trip");
        ReleaseShared(system);
    }

    // A std::shared_ptr let go: its uses, then its weak count.
    private static void ReleaseShared(nint* s)
    {
        var ctrl = s[1];
        if (ctrl != 0 && Interlocked.Decrement(ref *(int*)(ctrl + 8)) == 0)
        {
            var vt = *(nint**)ctrl;
            ((delegate* unmanaged<nint, void>)vt[0])(ctrl);
            if (Interlocked.Decrement(ref *(int*)(ctrl + 0xC)) == 0) ((delegate* unmanaged<nint, void>)vt[1])(ctrl);
        }
        s[0] = s[1] = 0;
    }
}
