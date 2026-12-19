using System.Runtime.InteropServices;
using FH2ModPlatform;
using FH2ModPlatform.Interop;

namespace FH2;

// Traffic and the free-roam Drivatars, off and back on, as the game clears the roads for an event (FH2 EventLab's way).
public static unsafe partial class World
{
    private static volatile bool s_trafficOn = true, s_drivatarsOn = true;
    private static int s_trafficHooks;   // 0 not yet, 1 in, -1 off
    private static void** s_spawnSlot, s_drivatarSlot;
    // The game thread's: what the spawner was last told, and each Drivatar pool's own limits while ours are 0.
    private static bool s_trafficCleared, s_drivatarsCleared;
    private static nint s_spawner;
    internal static nint CarSpawnerObject => s_spawner;
    private static readonly Dictionary<nint, (int Min, int Max, byte Force)> s_pools = new();

    /// <summary>
    /// Road traffic. Set it false and the traffic cars about go at once and no more come, as when the game clears the roads
    /// for an event; true brings them back. Any thread; it takes effect at the spawner's next update.
    /// </summary>
    /// <remarks>The game's own events set the traffic too: while it's on here, they do as they always do.</remarks>
    public static bool TrafficEnabled
    {
        get => s_trafficOn;
        set { s_trafficOn = value; if (!value) InstallTraffic(); }
    }

    /// <summary>
    /// The free-roam Drivatars (other players' Drivatars driving about). Set it false and they go at once and none come;
    /// true brings them back. Any thread.
    /// </summary>
    public static bool FreeRoamDrivatarsEnabled
    {
        get => s_drivatarsOn;
        set { s_drivatarsOn = value; if (!value) InstallTraffic(); }
    }

    private static void InstallTraffic()
    {
        if (Interlocked.CompareExchange(ref s_trafficHooks, 1, 0) != 0) return;
        new Thread(() =>
        {
            var owner = ModPlatform.GameOwner;
            var b = ModPlatform.WaitForCode();
            if (b == 0) return;
            if (Game.Mismatch(b, Addresses.Traffic) is { } bad)
            {
                s_trafficHooks = -1;
                Game.Log(owner, $"World.TrafficEnabled / FreeRoamDrivatarsEnabled off: the game's code isn't as expected at {bad}");
                return;
            }
            s_spawnSlot = (void**)NativeMemory.AllocZeroed((nuint)sizeof(void*));
            s_drivatarSlot = (void**)NativeMemory.AllocZeroed((nuint)sizeof(void*));
            using var u = new Utf8Scope();
            var api = ModPlatform.Api;
            var spawn = api->HookFunction(owner, u.Str("FH2 car spawner (World.TrafficEnabled)"), (void*)(b + Addresses.CarSpawnUpdate.Offset),
                (delegate* unmanaged<nint, float, void>)&OnSpawnUpdate, s_spawnSlot);
            bool ok = spawn is not null && api->EnableHooks(owner, spawn) != 0;
            if (Game.Mismatch(b, [Addresses.FreeroamDrivatarUpdate]) is { } noPool)
                Game.Log(owner, $"World.FreeRoamDrivatarsEnabled: the Drivatar pool isn't as expected at {noPool}; off only stops new ones coming");
            else
            {
                var pool = api->HookFunction(owner, u.Str("FH2 free-roam Drivatars (World.FreeRoamDrivatarsEnabled)"),
                    (void*)(b + Addresses.FreeroamDrivatarUpdate.Offset), (delegate* unmanaged<nint, float, void>)&OnDrivatarUpdate, s_drivatarSlot);
                ok &= pool is not null && api->EnableHooks(owner, pool) != 0;
            }
            if (!ok) Game.Log(owner, "World.TrafficEnabled / FreeRoamDrivatarsEnabled: couldn't hook the car spawner");
        }) { IsBackground = true, Name = "FH2 traffic" }.Start();
    }

    [UnmanagedCallersOnly]
    private static void OnSpawnUpdate(nint module, float dt)
    {
        ((delegate* unmanaged<nint, float, void>)*s_spawnSlot)(module, dt);
        if (module == 0) return;
        s_spawner = module;
        try
        {
            var b = Game.Base;
            var mode = (byte*)(module + Addresses.SpawnModeField);
            bool trafficOff = !s_trafficOn, drivatarsOff = !s_drivatarsOn;
            // Off: the spawn mode's bit cleared every frame (the game's own flows set it again), and what's about taken away
            // once. Back on: the bit set again and both brought back, as the game does after an event.
            if (trafficOff)
            {
                if ((*mode & 1) != 0) *mode &= 0xFE;
                if (!s_trafficCleared) ((delegate* unmanaged<nint, byte, void>)(b + Addresses.DespawnTraffic.Offset))(module, 0);
            }
            if (drivatarsOff)
            {
                if ((*mode & 2) != 0) *mode &= 0xFD;
                if (!s_drivatarsCleared) ((delegate* unmanaged<nint, byte, void>)(b + Addresses.DespawnFestival.Offset))(module, 0);
            }
            bool restore = (s_trafficCleared && !trafficOff) || (s_drivatarsCleared && !drivatarsOff);
            if (s_trafficCleared && !trafficOff) *mode |= 1;
            if (s_drivatarsCleared && !drivatarsOff) *mode |= 2;
            s_trafficCleared = trafficOff;
            s_drivatarsCleared = drivatarsOff;
            if (restore) ((delegate* unmanaged<nint, void>)(b + Addresses.RespawnCars.Offset))(module);
        }
        catch (Exception e) { Game.Log(ModPlatform.GameOwner, "World traffic: " + e.Message); }
        try { SpawnTick(module); }
        catch (Exception e) { Game.Log(ModPlatform.GameOwner, "World.SpawnCar: " + e.Message); }
    }

    [UnmanagedCallersOnly]
    private static void OnDrivatarUpdate(nint pool, float dt)
    {
        try
        {
            if (pool != 0) Pool(pool);
        }
        catch (Exception e) { Game.Log(ModPlatform.GameOwner, "World Drivatars: " + e.Message); }
        ((delegate* unmanaged<nint, float, void>)*s_drivatarSlot)(pool, dt);
    }

    // While the Drivatars are off, the pool's limits are 0 and its list empty, so it drains; then its own limits come back,
    // with the refresh timer high so the game fills it again at once.
    private static void Pool(nint p)
    {
        if (!s_drivatarsOn)
        {
            if (!s_pools.ContainsKey(p))
                s_pools[p] = (*(int*)(p + Addresses.DrivatarMin), *(int*)(p + Addresses.DrivatarMax), *(byte*)(p + Addresses.DrivatarForce));
            *(int*)(p + Addresses.DrivatarMin) = 0;
            *(int*)(p + Addresses.DrivatarMax) = 0;
            *(byte*)(p + Addresses.DrivatarForce) = 0;
            *(nint*)(p + Addresses.DrivatarIdsEnd) = *(nint*)(p + Addresses.DrivatarIdsBegin);   // ints: nothing owned
            *(byte*)(p + Addresses.DrivatarReady) = 1;
        }
        else if (s_pools.Remove(p, out var was))
        {
            *(int*)(p + Addresses.DrivatarMin) = was.Min;
            *(int*)(p + Addresses.DrivatarMax) = was.Max;
            *(byte*)(p + Addresses.DrivatarForce) = was.Force;
            *(float*)(p + Addresses.DrivatarRefresh) = 1e30f;
        }
    }

    /// <summary>A hosted mod went: traffic and Drivatars it turned off come back.</summary>
    internal static void ForgetTraffic()
    {
        s_trafficOn = true;
        s_drivatarsOn = true;
    }
}
