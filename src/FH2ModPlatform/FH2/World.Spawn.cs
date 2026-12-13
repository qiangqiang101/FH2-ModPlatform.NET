using System.Numerics;
using System.Runtime.InteropServices;
using FH2ModPlatform;

namespace FH2;

/// <summary>What <see cref="World.SpawnCar"/> puts in the world.</summary>
public enum SpawnStyle
{
    /// <summary>The car on its own: the model with its physics and nobody driving (the game's "dummy car").</summary>
    Parked,

    /// <summary>A traffic car: the game's traffic AI drives it, and may take it away again as it does its own traffic.</summary>
    Traffic,
}

/// <summary>Where a <see cref="SpawnedCar"/> is up to.</summary>
public enum SpawnedCarState
{
    /// <summary>Waiting for the car spawner's next update (free roam).</summary>
    Waiting,

    /// <summary>The game is loading the car's model.</summary>
    Loading,

    /// <summary>Loaded; it's being put down.</summary>
    Placing,

    /// <summary>In the world.</summary>
    Spawned,

    /// <summary>It couldn't be spawned: <see cref="SpawnedCar.Error"/> says why.</summary>
    Failed,

    /// <summary>Gone: you removed it, or the game did (the world was unloaded, or the traffic took it away).</summary>
    Removed,
}

/// <summary>A car <see cref="World.SpawnCar"/> asked for. Its state moves on at the car spawner's updates.</summary>
public sealed unsafe class SpawnedCar
{
    internal SpawnedCar(int carId, Vector3 position, Vector3 forward, SpawnStyle style)
    {
        CarId = carId;
        Position = position;
        Forward = forward;
        Style = style;
    }

    /// <summary>The car's Data_Car id.</summary>
    public int CarId { get; }

    /// <summary>Where it was asked for.</summary>
    public Vector3 Position { get; }

    /// <summary>Which way it was asked to point.</summary>
    public Vector3 Forward { get; }

    public SpawnStyle Style { get; }

    public SpawnedCarState State { get; internal set; }

    /// <summary>Why it <see cref="SpawnedCarState.Failed"/>; null otherwise.</summary>
    public string? Error { get; internal set; }

    /// <summary>
    /// The car, while it's in the world (null before, and after it's gone). Game thread only; as any
    /// <see cref="FH2.Vehicle"/>, only for the frame you got it in.
    /// </summary>
    public Vehicle? Vehicle
    {
        get
        {
            Game.RequireGameThread("SpawnedCar.Vehicle");
            return State == SpawnedCarState.Spawned && World.SpawnedEntity(this) != 0 ? new Vehicle(Car) : null;
        }
    }

    /// <summary>Takes the car out of the world (or stops it loading). Any thread; done at the spawner's next update.</summary>
    public void Remove() => RemoveAsked = true;

    internal volatile bool RemoveAsked;
    internal bool ClearedTraffic;
    internal nint Init, Request, Car, InWorld;
    internal long Started;
    internal int Tries;
}

public static unsafe partial class World
{
    private static readonly List<SpawnedCar> s_spawned = new();
    private static bool s_spawnChecked, s_spawnOff;
    private static float* s_spawnPos, s_spawnRot;
    private static byte* s_spawnReason;

    /// <summary>
    /// Puts car <paramref name="carId"/> (a Data_Car id, as <see cref="CarCatalog"/> has them) into the world at
    /// <paramref name="position"/>, pointing along <paramref name="forward"/>: the game loads its model, makes it the
    /// entity its kind of car has, and puts it down, as it does its own traffic. Any thread; it starts at the car
    /// spawner's next update (free roam) and takes a moment as the model loads. Watch <see cref="SpawnedCar.State"/>.
    /// </summary>
    /// <remarks>
    /// The game has 32 places for loaded cars, shared with your car, the Drivatars and the traffic, which stay loaded even
    /// when they're off the roads; in free roam they're usually all taken. Then the traffic's loaded cars are unloaded, as
    /// the game does, to make room (the traffic about may thin out for a moment), and it fails ("no free car slot") if
    /// none comes free within 15 s. A car that isn't installed fails too.
    /// The game removes spawned cars itself when it unloads the world (the garage, travelling to the other map).
    /// </remarks>
    public static SpawnedCar SpawnCar(int carId, Vector3 position, Vector3 forward, SpawnStyle style = SpawnStyle.Parked)
    {
        var flat = new Vector3(forward.X, 0, forward.Z);
        if (!float.IsFinite(position.X + position.Y + position.Z) || flat.LengthSquared() < 1e-6f)
            throw new ArgumentException("SpawnCar needs a finite position and a forward that isn't straight up or down.");
        var car = new SpawnedCar(carId, position, Vector3.Normalize(forward), style);
        lock (s_spawned) s_spawned.Add(car);
        InstallTraffic();
        return car;
    }

    private static int s_reserved;

    /// <summary>
    /// Keeps <paramref name="count"/> of the game's car places free for <see cref="SpawnCar"/>, by lowering how many
    /// traffic cars the game keeps loaded (18 as it ships, in EntityModel/AI/CarLoadingSettings.xml): so many fewer
    /// traffic cars about, and spawned cars go straight in. From OnInit only (the game reads the file as it starts).
    /// Called by several mods, the largest count wins. False if the file couldn't be read or replaced.
    /// </summary>
    public static bool ReserveCarSlots(int count)
    {
        count = Math.Clamp(count, 0, MaxTrafficAsShipped);
        lock (s_spawned)
        {
            if (count <= s_reserved) return true;
            var owner = ModPlatform.GameOwner;
            if (owner is null || !ModPlatform.IsAttached) return false;
            var data = ModPlatform.ReadGameFile("EntityModel.zip/AI/CarLoadingSettings.xml");
            if (data is null)
            {
                Game.Log(owner, "World.ReserveCarSlots: couldn't read the game's EntityModel/AI/CarLoadingSettings.xml");
                return false;
            }
            var xml = System.Text.Encoding.UTF8.GetString(data);
            var max = System.Text.RegularExpressions.Regex.Match(xml, "MaxActiveTraffic=\"(\\d+)\"");
            if (!max.Success)
            {
                Game.Log(owner, "World.ReserveCarSlots: the game's CarLoadingSettings.xml has no MaxActiveTraffic");
                return false;
            }
            int traffic = Math.Max(0, int.Parse(max.Groups[1].Value) - count);
            xml = xml.Remove(max.Groups[1].Index, max.Groups[1].Length).Insert(max.Groups[1].Index, traffic.ToString());
            // The traffic's first cars can't be more than it may have.
            xml = System.Text.RegularExpressions.Regex.Replace(xml, "InitialNumTraffic=\"(\\d+)\"",
                m => $"InitialNumTraffic=\"{Math.Min(int.Parse(m.Groups[1].Value), traffic)}\"");
            var bytes = System.Text.Encoding.UTF8.GetBytes(xml);
            using var u = new FH2ModPlatform.Interop.Utf8Scope();
            bool ok;
            fixed (byte* d = bytes) ok = ModPlatform.Api->SetFile(owner, u.Str("EntityModel/AI/CarLoadingSettings.xml"), d, (nuint)bytes.Length) != 0;
            if (ok) s_reserved = count;
            Game.Log(owner, ok
                ? $"World.ReserveCarSlots: {count} car places kept for spawned cars (the traffic keeps {traffic} cars loaded)"
                : "World.ReserveCarSlots: the platform didn't take CarLoadingSettings.xml");
            return ok;
        }
    }

    private const int MaxTrafficAsShipped = 18;

    /// <summary>The cars <see cref="SpawnCar"/> asked for that aren't gone yet. Any thread.</summary>
    public static IReadOnlyList<SpawnedCar> SpawnedCars
    {
        get { lock (s_spawned) return s_spawned.Where(c => c.State is not (SpawnedCarState.Failed or SpawnedCarState.Removed)).ToList(); }
    }

    // The car spawner's update (World.Traffic.cs), on the game thread: each car moves on a step.
    private static void SpawnTick(nint module)
    {
        SpawnedCar[] cars;
        lock (s_spawned)
        {
            if (s_spawned.Count == 0) return;
            s_spawned.RemoveAll(c => c.State is SpawnedCarState.Failed or SpawnedCarState.Removed);
            cars = s_spawned.ToArray();
        }
        var b = Game.Base;
        if (!s_spawnChecked)
        {
            s_spawnChecked = true;
            if (Game.Mismatch(b, Addresses.SpawnCar) is { } bad)
            {
                s_spawnOff = true;
                Game.Log(ModPlatform.GameOwner, $"World.SpawnCar off: the game's code isn't as expected at {bad}");
            }
            else
            {
                s_spawnPos = (float*)NativeMemory.AlignedAlloc(16, 16);
                s_spawnRot = (float*)NativeMemory.AlignedAlloc(48, 16);
                s_spawnReason = (byte*)NativeMemory.AllocZeroed(32);
            }
        }
        if (s_spawnOff)
        {
            foreach (var c in cars) Fail(c, "the game's code isn't as expected (see platform.log)");
            return;
        }

        nint* world = stackalloc nint[2], cm = stackalloc nint[2];
        world[0] = world[1] = cm[0] = cm[1] = 0;
        ((delegate* unmanaged<nint, nint*, nint*>)(b + Addresses.LockWeakWorld.Offset))(module + 8, world);
        try
        {
            if (world[0] != 0) ((delegate* unmanaged<nint, nint*, nint*>)(b + Addresses.GetCarModule.Offset))(world[0], cm);
            try
            {
                foreach (var c in cars)
                {
                    try { Step(b, c, world[0], cm[0]); }
                    catch (Exception e) { Fail(c, e.Message); }
                }
            }
            finally { ReleaseShared(cm[1]); }
        }
        finally { ReleaseShared(world[1]); }
    }

    private static void Step(nint b, SpawnedCar c, nint world, nint cm)
    {
        if (c.InWorld != 0 && c.InWorld != world)
        {
            // The world it was in is gone, and the game took the car with it.
            Release(c.Request);
            c.Request = 0;
            c.State = SpawnedCarState.Removed;
            return;
        }
        if (c.RemoveAsked)
        {
            if (c.Request != 0 && cm != 0 && FindCar(cm, c.Car) != 0) Unload(b, c.Car);
            Release(c.Request);
            c.Request = 0;
            c.State = SpawnedCarState.Removed;
            Game.Log(ModPlatform.GameOwner, $"World.SpawnCar: car {c.CarId} removed");
            return;
        }
        if (world == 0 || cm == 0) return;
        var age = Environment.TickCount64 - c.Started;
        switch (c.State)
        {
            case SpawnedCarState.Waiting:
            {
                // A free place first: none, and the traffic's resident cars are unloaded (once), then it waits for one.
                var slot = PickSlot(b, c.Style);
                if (slot == Addresses.NoCarSlot)
                {
                    if (!c.ClearedTraffic)
                    {
                        c.ClearedTraffic = true;
                        c.Started = Environment.TickCount64;
                        bool cleared = ClearTraffic(b, world);
                        Game.Log(ModPlatform.GameOwner, cleared
                            ? $"World.SpawnCar: no free car slot for car {c.CarId}; unloading the traffic's cars to make room"
                            : $"World.SpawnCar: no free car slot for car {c.CarId}, and the traffic's loader wasn't found");
                    }
                    else if (age > 15_000) Fail(c, "no free car slot: the game's own cars have them all");
                    return;
                }
                // The ForzaCar keeps a pointer to its CarInit for as long as it lives: this one is never freed.
                var init = (nint)NativeMemory.AlignedAlloc(Addresses.CarInitSize, 16);
                NativeMemory.Clear((void*)init, Addresses.CarInitSize);
                ((delegate* unmanaged<nint, nint>)(b + Addresses.CarInitCtor.Offset))(init);
                NativeMemory.Clear((void*)(init + 0x550), 0x34);
                *(nint*)(init + Addresses.CarInitLock + 0x28) = 0;
                var initLock = *(delegate* unmanaged<nint, uint, int>*)(b + Addresses.InitCriticalSectionImport);
                initLock(init + Addresses.CarInitLock, Addresses.CarInitLockSpin);
                int id = c.CarId;
                if (((delegate* unmanaged<nint, int*, byte>)(b + Addresses.CarInitFromModel.Offset))(init, &id) == 0)
                {
                    Fail(c, $"car {c.CarId} isn't in the game's database, or isn't installed");
                    return;
                }
                *(int*)(init + Addresses.CarInitKind) = c.Style == SpawnStyle.Traffic ? 2 : 8;
                *(ushort*)(init + Addresses.CarInitSlot) = slot;
                c.Init = init;
                nint req = 0;
                ((delegate* unmanaged<nint, nint*, nint, int, int, byte*, nint*>)(b + Addresses.RequestCar.Offset))(cm, &req, init, 1, 0, Reason());
                if (req == 0)
                {
                    Fail(c, "the game didn't take the request");
                    return;
                }
                c.Request = req;
                c.Car = *(nint*)(req + Addresses.LoadRequestCar);
                c.InWorld = world;
                c.Started = Environment.TickCount64;
                c.State = SpawnedCarState.Loading;
                Game.Log(ModPlatform.GameOwner, $"World.SpawnCar: loading car {c.CarId} ({c.Style}), a free slot: {slot}");
                return;
            }
            case SpawnedCarState.Loading:
            {
                if (*(int*)(c.Request + Addresses.LoadRequestState) == Addresses.LoadRequestNoSlot)
                {
                    FailLoaded(b, c, cm, "the game gave its free car slot to a car of its own first");
                    return;
                }
                if (((delegate* unmanaged<nint, byte>)(b + Addresses.CarLoadFinished.Offset))(c.Request) != 0)
                {
                    c.Car = *(nint*)(c.Request + Addresses.LoadRequestCar);
                    c.State = SpawnedCarState.Placing;
                    c.Started = Environment.TickCount64;
                }
                else if (age > 30_000) FailLoaded(b, c, cm, "the model didn't load in 30 s");
                return;
            }
            case SpawnedCarState.Placing:
            {
                var entity = c.Car == 0 ? 0 : FindCar(cm, c.Car);
                if (entity == 0)
                {
                    if (age > 10_000) FailLoaded(b, c, cm, "the game made no entity for the car");
                    return;
                }
                if (Place(b, c, entity))
                {
                    c.State = SpawnedCarState.Spawned;
                    Game.Log(ModPlatform.GameOwner, $"World.SpawnCar: car {c.CarId} in the world at {c.Position}");
                }
                else if (++c.Tries > 30) FailLoaded(b, c, cm, "the car's AI wouldn't put it down");
                return;
            }
            case SpawnedCarState.Spawned:
                if (FindCar(cm, c.Car) == 0)
                {
                    // The game took it (the traffic does, as it does its own cars).
                    Release(c.Request);
                    c.Request = 0;
                    c.State = SpawnedCarState.Removed;
                }
                return;
        }
    }

    // A free place in the car loader, where the game would put this kind of car: 0-29 a dummy car, 12-29 traffic.
    private static ushort PickSlot(nint b, SpawnStyle style)
    {
        var manager = *(nint*)(b + Addresses.CarLoadManagerGlobal);
        var sim = ((delegate* unmanaged<nint, nint>)(b + Addresses.SimulationOf.Offset))(0);
        if (manager == 0 || sim == 0) return Addresses.NoCarSlot;
        var pick = (delegate* unmanaged<nint, ushort, ushort, nint, ushort>)(b + Addresses.PickCarSlot.Offset);
        return pick(manager, (ushort)(style == SpawnStyle.Traffic ? 12 : 0), 29, sim);
    }

    // The AICarLoadingModule unloads its traffic cars, freeing their places (it loads more as it needs them).
    private static bool ClearTraffic(nint b, nint world)
    {
        nint* module = stackalloc nint[2];
        module[0] = module[1] = 0;
        var typeId = ((delegate* unmanaged<nint>)(b + Addresses.AICarLoadingTypeId.Offset))();
        ((delegate* unmanaged<nint, nint*, nint, nint*>)(b + Addresses.FindModule.Offset))(world + Addresses.WorldModules, module, typeId);
        try
        {
            if (module[0] == 0) return false;
            ((delegate* unmanaged<nint, void>)(b + Addresses.UnloadAllTraffic.Offset))(module[0]);
            return true;
        }
        finally { ReleaseShared(module[1]); }
    }

    private static bool Place(nint b, SpawnedCar c, nint entity)
    {
        nint* ai = stackalloc nint[2];
        ai[0] = ai[1] = 0;
        ((delegate* unmanaged<nint, nint*, nint*>)(b + Addresses.CarAIComponent.Offset))(entity, ai);
        if (ai[0] == 0) return false;
        try
        {
            // The rotation as the game's lane spawn makes it: rows right, up, forward (each a vec4).
            var f = c.Forward;
            var right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, f));
            var up = Vector3.Cross(f, right);
            var r = s_spawnRot;
            r[0] = right.X; r[1] = right.Y; r[2] = right.Z; r[3] = 0;
            r[4] = up.X; r[5] = up.Y; r[6] = up.Z; r[7] = 0;
            r[8] = f.X; r[9] = f.Y; r[10] = f.Z; r[11] = 0;
            var p = s_spawnPos;
            p[0] = c.Position.X; p[1] = c.Position.Y; p[2] = c.Position.Z; p[3] = 0;
            var spawn = (*(delegate* unmanaged<nint, float*, float*, float, byte, byte, byte>**)ai[0])[Addresses.AISpawnSlot];
            return spawn(ai[0], p, r, 0f, 1, 1) != 0;
        }
        finally { ReleaseShared(ai[1]); }
    }

    // The entity the CarModule made for a car: its map, ForzaCar* -> shared_ptr<Entity>.
    private static nint FindCar(nint cm, nint car)
    {
        if (car == 0 || !GameCode.TryRead<nint>(cm + Addresses.CarModuleCars, out var head) || head == 0) return 0;
        var node = *(nint*)(head + Addresses.TreeParent);
        for (int guard = 0; guard < 64 && *(byte*)(node + Addresses.TreeIsNil) == 0; guard++)
        {
            var key = (nuint)(*(nint*)(node + Addresses.CarTreeKey));
            if (key == (nuint)car) return *(nint*)(node + Addresses.CarTreeEntity);
            node = *(nint*)(node + (key < (nuint)car ? Addresses.TreeRight : Addresses.TreeLeft));
        }
        return 0;
    }

    internal static nint SpawnedEntity(SpawnedCar c)
    {
        var module = s_spawner;
        if (module == 0 || c.Car == 0) return 0;
        var b = Game.Base;
        nint* world = stackalloc nint[2], cm = stackalloc nint[2];
        world[0] = world[1] = cm[0] = cm[1] = 0;
        ((delegate* unmanaged<nint, nint*, nint*>)(b + Addresses.LockWeakWorld.Offset))(module + 8, world);
        try
        {
            if (world[0] == 0 || world[0] != c.InWorld) return 0;
            ((delegate* unmanaged<nint, nint*, nint*>)(b + Addresses.GetCarModule.Offset))(world[0], cm);
            try { return cm[0] == 0 ? 0 : FindCar(cm[0], c.Car); }
            finally { ReleaseShared(cm[1]); }
        }
        finally { ReleaseShared(world[1]); }
    }

    private static void FailLoaded(nint b, SpawnedCar c, nint cm, string why)
    {
        if (c.Car != 0 && FindCar(cm, c.Car) != 0) Unload(b, c.Car);
        Release(c.Request);
        c.Request = 0;
        Fail(c, why);
    }

    private static void Fail(SpawnedCar c, string why)
    {
        c.Error = why;
        c.State = SpawnedCarState.Failed;
        Game.Log(ModPlatform.GameOwner, $"World.SpawnCar: car {c.CarId} failed: {why}");
    }

    private static void Unload(nint b, nint car)
    {
        nint req = 0, target = car;
        ((delegate* unmanaged<nint, nint*, nint*, byte*, nint*>)(b + Addresses.RequestUnload.Offset))(0, &req, &target, Reason());
        Release(req);
    }

    // A load or unload request: refcounted, Release at vtable +0x18.
    private static void Release(nint request)
    {
        if (request != 0) (*(delegate* unmanaged<nint, void>**)request)[3](request);
    }

    // The reason the game logs with a request: an MSVC std::string, short enough to sit in its own buffer.
    private static byte* Reason()
    {
        var s = s_spawnReason;
        var text = "Platform.NET"u8;
        NativeMemory.Clear(s, 32);
        text.CopyTo(new Span<byte>(s, 15));
        *(nint*)(s + 0x10) = text.Length;
        *(nint*)(s + 0x18) = 15;
        return s;
    }
}
