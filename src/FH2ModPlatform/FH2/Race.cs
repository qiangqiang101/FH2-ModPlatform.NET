using System.Numerics;
using System.Runtime.InteropServices;
using FH2ModPlatform;
using FH2ModPlatform.Interop;

namespace FH2;

/// <summary>Where a car is in a race (<see cref="RaceParticipant.State"/>).</summary>
public enum RaceState
{
    Racing,
    Finished,
    /// <summary>Out of the race (did not finish).</summary>
    Out,
}

/// <summary>One car in the race, as the game's standings have it this frame.</summary>
public sealed unsafe class RaceParticipant
{
    internal RaceParticipant(nint handle) => Handle = handle;

    /// <summary>The game's participant, for code of your own.</summary>
    public nint Handle { get; }

    /// <summary>The car, or null if it isn't in the world now.</summary>
    public Vehicle? Car
    {
        get
        {
            var car = *(nint*)(Handle + Addresses.PartCar);
            return car == 0 ? null : Vehicle.FromHandle(car);
        }
    }

    /// <summary>True for your car.</summary>
    public bool IsPlayer
    {
        get
        {
            var car = *(nint*)(Handle + Addresses.PartCar);
            return car != 0 && GameCode.TryRead<int>(car + Addresses.CarKindField, out var kind) && kind == 0;
        }
    }

    /// <summary>Its place, from 1.</summary>
    public int Place => *(byte*)(Handle + Addresses.PartPlace);

    /// <summary>How far along the route it is, as the game ranks it: lower is further ahead, -1 at the finish.</summary>
    public double Progress => *(double*)(Handle + Addresses.PartProgress);

    /// <summary>Its race time so far (its finishing time once finished).</summary>
    public TimeSpan Time => TimeSpan.FromSeconds(*(double*)(Handle + Addresses.PartTime));

    /// <summary>How many checkpoints the game has counted for it.</summary>
    public int Checkpoints => *(int*)(Handle + Addresses.PartGates);

    public RaceState State => *(byte*)(Handle + Addresses.PartState) switch
    {
        0 => RaceState.Racing,
        1 => RaceState.Finished,
        _ => RaceState.Out,
    };

    public override bool Equals(object? obj) => obj is RaceParticipant p && p.Handle == Handle;
    public override int GetHashCode() => Handle.GetHashCode();
    public override string ToString() => $"P{Place} {Car?.Model?.ShortName ?? "car"} ({State})";
}

/// <summary>A checkpoint gate of the race.</summary>
/// <param name="Position">The middle of the gate's line.</param>
/// <param name="Facing">The way through it.</param>
/// <param name="HalfWidth">Half its width, in metres.</param>
public readonly record struct RaceCheckpoint(Vector3 Position, Vector3 Facing, float HalfWidth);

/// <summary>
/// The race being driven: who's in it and where, its checkpoints, and when checkpoints are passed and cars finish (FH2
/// CheckpointCop's and FH2 EventLab's findings). Game thread only, except the events' subscriptions.
/// </summary>
/// <remarks>
/// The game hands the race's standings over each frame as it sorts them: the SDK keeps them from there, so they're known
/// from the race's first frame. Its hooks go in the first time a mod uses Race.
/// </remarks>
public static unsafe class Race
{
    private static nint s_list, s_gates;
    internal static nint ListObject => s_list;
    internal static nint OptionsObject => Options();
    private static int s_nextGate = -1;
    private static long s_lastSort;
    private static int s_state;   // 0 not yet, 1 in, -1 off
    private static void** s_sortSlot, s_countSlot, s_stateSlot, s_gateSlot;
    private static readonly object s_lock = new();
    private static readonly List<Action> s_started = new();
    private static readonly List<Action<RaceParticipant>> s_passed = new(), s_finished = new();

    /// <summary>True during a race: the game sorted its standings within the last second.</summary>
    public static bool IsRunning
    {
        get
        {
            Start();
            return s_list != 0 && Environment.TickCount64 - Interlocked.Read(ref s_lastSort) < 1000;
        }
    }

    /// <summary>Every car in the race, by place. Empty when there's no race. Game thread only.</summary>
    public static IReadOnlyList<RaceParticipant> Participants
    {
        get
        {
            Game.RequireGameThread("Race.Participants");
            var list = new List<RaceParticipant>();
            if (!IsRunning) return list;
            if (!GameCode.TryRead<nint>(s_list + Addresses.ParticipantsBegin, out var b) ||
                !GameCode.TryRead<nint>(s_list + Addresses.ParticipantsEnd, out var e) || b == 0 || e < b || (e - b) / 8 > 64)
                return list;
            for (nint p = b; p < e; p += 8)
                if (GameCode.TryRead<nint>(p, out var part) && part != 0 && GameCode.IsReadable(part + Addresses.PartState, 1))
                    list.Add(new RaceParticipant(part));
            list.Sort((x, y) => x.Place.CompareTo(y.Place));
            return list;
        }
    }

    /// <summary>You, in the race, or null. Game thread only.</summary>
    public static RaceParticipant? Player => Participants.FirstOrDefault(p => p.IsPlayer);

    /// <summary>The race's checkpoint gates, in order. Empty until the game has shown the first one. Game thread only.</summary>
    public static IReadOnlyList<RaceCheckpoint> Checkpoints
    {
        get
        {
            Game.RequireGameThread("Race.Checkpoints");
            Start();
            var gates = new List<RaceCheckpoint>();
            var c = s_gates;
            if (c == 0 || !GameCode.TryRead<nint>(c + Addresses.GatesBegin, out var b) ||
                !GameCode.TryRead<nint>(c + Addresses.GatesEnd, out var e) || b == 0 || e < b || (e - b) / Addresses.GateSize > 1000)
                return gates;
            for (nint g = b; g + Addresses.GateSize <= e; g += Addresses.GateSize)
            {
                if (!GameCode.IsReadable(g, Addresses.GateSize)) break;
                var f = (float*)(g + Addresses.GateFacing);
                var p = (float*)(g + Addresses.GatePosition);
                gates.Add(new RaceCheckpoint(new Vector3(p[0], p[1], p[2]), new Vector3(f[0], f[1], f[2]), *(float*)(g + Addresses.GateHalfWidth)));
            }
            return gates;
        }
    }

    /// <summary>The index in <see cref="Checkpoints"/> of your next checkpoint, as the game shows it; -1 if not known.</summary>
    public static int NextCheckpoint { get { Start(); return s_nextGate; } }

    // ---- The race's options ---------------------------------------------------------------------

    private static nint Options()
    {
        var b = Game.Base;
        if (!GameCode.TryRead<nint>(b + Addresses.RaceOptionsHolderGlobal, out var holder) || holder == 0) return 0;
        if (!GameCode.TryRead<nint>(holder + Addresses.RaceOptionsField, out var o) || o == 0) return 0;
        // CGameOptions or a class of it: its route id getter is the game's.
        return GameCode.TryRead<nint>(o, out var vt) && GameCode.TryRead<nint>(vt + Addresses.RouteIdSlot * 8, out var getter) &&
               getter == b + Addresses.RouteIdGetter.Offset ? o : 0;
    }

    /// <summary>The route (track) of the race being set up or driven, as the game numbers routes; -1 if not known. Game thread only.</summary>
    public static int RouteId
    {
        get
        {
            Game.RequireGameThread("Race.RouteId");
            var o = Options();
            return o != 0 && GameCode.TryRead<int>(o + Addresses.OptionsRouteId, out var id) ? id : -1;
        }
    }

    /// <summary>How many Drivatars the race has; -1 if not known. Game thread only.</summary>
    public static int DrivatarCount
    {
        get
        {
            Game.RequireGameThread("Race.DrivatarCount");
            var o = Options();
            return o != 0 && GameCode.TryRead<byte>(o + Addresses.OptionsDrivatars, out var n) ? n : -1;
        }
    }

    /// <summary>How many cars the race has, yours included; -1 if not known. Game thread only.</summary>
    public static int CarCount
    {
        get
        {
            Game.RequireGameThread("Race.CarCount");
            var o = Options();
            return o != 0 && GameCode.TryRead<byte>(o + Addresses.OptionsCars, out var n) ? n : -1;
        }
    }

    // ---- Events ---------------------------------------------------------------------------------

    /// <summary>A race started: its standings appeared. On the game's thread.</summary>
    public static event Action Started
    {
        add { Start(); lock (s_lock) s_started.Add(value); }
        remove { lock (s_lock) s_started.Remove(value); }
    }

    /// <summary>The game counted a checkpoint for a car (yours or a Drivatar's). On the game's thread.</summary>
    public static event Action<RaceParticipant> CheckpointPassed
    {
        add { Start(); lock (s_lock) s_passed.Add(value); }
        remove { lock (s_lock) s_passed.Remove(value); }
    }

    /// <summary>A car finished the race (crossed the line, or the race ended for it). On the game's thread.</summary>
    public static event Action<RaceParticipant> Finished
    {
        add { Start(); lock (s_lock) s_finished.Add(value); }
        remove { lock (s_lock) s_finished.Remove(value); }
    }

    // ---- Hooks ------------------------------------------------------------------------------------

    private static void Start()
    {
        if (Interlocked.CompareExchange(ref s_state, 1, 0) != 0) return;
        new Thread(() =>
        {
            var owner = ModPlatform.GameOwner;
            var b = ModPlatform.WaitForCode();
            if (b == 0) return;
            if (Game.Mismatch(b, Addresses.Race) is { } bad)
            {
                s_state = -1;
                Game.Log(owner, $"Race off: the game's code isn't as expected at {bad}");
                return;
            }
            s_sortSlot = Slot(); s_countSlot = Slot(); s_stateSlot = Slot(); s_gateSlot = Slot();
            using var u = new Utf8Scope();
            var api = ModPlatform.Api;
            var h1 = api->HookFunction(owner, u.Str("FH2 race standings (Race)"), (void*)(b + Addresses.SortStandings.Offset),
                (delegate* unmanaged<nint, void>)&OnSort, s_sortSlot);
            var h2 = api->HookFunction(owner, u.Str("FH2 race checkpoint counted (Race)"), (void*)(b + Addresses.CountGate.Offset),
                (delegate* unmanaged<nint, float, void>)&OnCount, s_countSlot);
            var h3 = api->HookFunction(owner, u.Str("FH2 race state (Race)"), (void*)(b + Addresses.SetRaceState.Offset),
                (delegate* unmanaged<nint, byte, void>)&OnState, s_stateSlot);
            var h4 = api->HookFunction(owner, u.Str("FH2 race gate (Race)"), (void*)(b + Addresses.MoveGate.Offset),
                (delegate* unmanaged<nint, int, void>)&OnGate, s_gateSlot);
            bool ok = true;
            foreach (var h in new[] { (nint)h1, (nint)h2, (nint)h3, (nint)h4 })
                ok &= h != 0 && api->EnableHooks(owner, (FH2ModPlatform.Native.FH2Hook*)h) != 0;
            if (!ok) Game.Log(owner, "Race: couldn't hook all of the race's code (some of it may not work)");
        }) { IsBackground = true, Name = "FH2 race" }.Start();
    }

    private static void** Slot() => (void**)NativeMemory.AllocZeroed((nuint)sizeof(void*));

    [UnmanagedCallersOnly]
    private static void OnSort(nint list)
    {
        long now = Environment.TickCount64;
        bool started = list != 0 && (s_list != list || now - Interlocked.Read(ref s_lastSort) > 3000);
        s_list = list;
        Interlocked.Exchange(ref s_lastSort, now);
        ((delegate* unmanaged<nint, void>)*s_sortSlot)(list);
        if (started) Raise(s_started, h => h(), "Race.Started");
    }

    [UnmanagedCallersOnly]
    private static void OnCount(nint participant, float time)
    {
        ((delegate* unmanaged<nint, float, void>)*s_countSlot)(participant, time);
        if (participant != 0) Raise(s_passed, h => h(new RaceParticipant(participant)), "Race.CheckpointPassed");
    }

    [UnmanagedCallersOnly]
    private static void OnState(nint participant, byte state)
    {
        bool was = participant != 0 && GameCode.TryRead<byte>(participant + Addresses.PartState, out var before) && before == 1;
        ((delegate* unmanaged<nint, byte, void>)*s_stateSlot)(participant, state);
        if (participant != 0 && state == 1 && !was) Raise(s_finished, h => h(new RaceParticipant(participant)), "Race.Finished");
    }

    [UnmanagedCallersOnly]
    private static void OnGate(nint component, int index)
    {
        s_gates = component;
        s_nextGate = index;
        ((delegate* unmanaged<nint, int, void>)*s_gateSlot)(component, index);
    }

    private static void Raise<T>(List<T> list, Action<T> call, string what)
    {
        T[] hs;
        lock (s_lock)
        {
            if (list.Count == 0) return;
            hs = list.ToArray();
        }
        foreach (var h in hs)
            try { call(h); }
            catch (Exception e) { Game.Log(ModPlatform.GameOwner, $"{what}: {e.Message}"); }
    }

    internal static void Forget(System.Reflection.Assembly a)
    {
        lock (s_lock)
        {
            s_started.RemoveAll(h => h.Method.DeclaringType?.Assembly == a);
            s_passed.RemoveAll(h => h.Method.DeclaringType?.Assembly == a);
            s_finished.RemoveAll(h => h.Method.DeclaringType?.Assembly == a);
        }
    }
}
