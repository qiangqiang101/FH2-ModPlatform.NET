using System.Numerics;
using FH2ModPlatform;

namespace FH2;

/// <summary>Where a <see cref="Place"/> stands for the player.</summary>
public enum PlaceState
{
    /// <summary>The SDK couldn't tell.</summary>
    Unknown,
    /// <summary>Not found or not unlocked yet: an undiscovered bonus board or bucket list, a locked event, a hidden barn find.</summary>
    Hidden,
    /// <summary>There to drive to: an unlocked event, a found bonus board, a barn find's rumour.</summary>
    Available,
    /// <summary>Done with: a smashed bonus board, a collected barn find.</summary>
    Done,
}

/// <summary>One event, bucket list, road trip stop, bonus board or barn find in the world.</summary>
/// <param name="Kind">What it is.</param>
/// <param name="Name">The game's own name for its entity ("barn_find_03"), not a display name.</param>
/// <param name="Position">Where it is in the world.</param>
/// <param name="Id">The event's id, the bucket list challenge's, the road trip location's, the barn find car's model id;
/// -1 for a bonus board or when there's none.</param>
/// <param name="State">Whether it's there for the player.</param>
public sealed record Place(Destination Kind, string Name, Vector3 Position, int Id, PlaceState State);

// Every place of a kind (found for the SDK: the game's "nearest" searches walk the same queries), read from the loaded
// world's entities: the kind's query, its std::map of entities, and each entity's component.
public static unsafe partial class World
{
    private const int BucketPosition = 0x720;

    /// <summary>
    /// Every <paramref name="kind"/> in the loaded world (on the map you're on), in no set order: events, bucket lists,
    /// road trip stops, bonus boards or barn finds, with where each is and whether it's there for the player. Use it
    /// with <c>FastTravel</c> or <see cref="Player.TeleportTo"/>. Call <see cref="PrepareRoutes"/> from OnInit first (it
    /// reaches the world through the same navigation module). Empty if there's no world yet or the game's code isn't as
    /// expected. Game thread only.
    /// </summary>
    public static IReadOnlyList<Place> Places(Destination kind)
    {
        Game.RequireGameThread("World.Places");
        var list = new List<Place>();
        var nav = s_nav;
        if (s_navState != 1 || nav == 0)
        {
            if (!s_toldPrepare)
            {
                s_toldPrepare = true;
                Game.Log(ModPlatform.GameOwner, "World.Places: call World.PrepareRoutes() from OnInit first");
            }
            return list;
        }
        var b = Game.Base;
        if (Game.Mismatch(b, Addresses.Places) is { } bad)
        {
            if (!s_toldPlaces) Game.Log(ModPlatform.GameOwner, $"World.Places off: the game's code isn't as expected at {bad}");
            s_toldPlaces = true;
            return list;
        }
        nint* world = stackalloc nint[2], query = stackalloc nint[2];
        world[0] = world[1] = query[0] = query[1] = 0;
        ((delegate* unmanaged<nint, nint*, nint*>)(b + Addresses.LockWeakWorld.Offset))(nav + 8, world);
        if (world[0] == 0) return list;
        try
        {
            var q = kind switch
            {
                Destination.Event => Addresses.PlaceQueryEvent,
                Destination.BucketList => Addresses.PlaceQueryBucket,
                Destination.RoadTrip => Addresses.PlaceQueryRoadTrip,
                Destination.BonusBoard => Addresses.PlaceQueryBoard,
                _ => Addresses.PlaceQueryBarn,
            };
            ((delegate* unmanaged<nint, nint*, nint*>)(b + q.Offset))(world[0], query);
            if (query[0] == 0) return list;
            try
            {
                if (!GameCode.TryRead<nint>(query[0] + Addresses.QueryEntities, out var head) || head == 0) return list;
                var node = *(nint*)(head + Addresses.TreeLeft);
                for (int guard = 0; node != head && node != 0 && guard < 10000; guard++)
                {
                    var entity = *(nint*)(node + Addresses.TreeEntity);
                    if (entity != 0)
                    {
                        try
                        {
                            if (ReadPlace(b, kind, entity) is { } place) list.Add(place);
                        }
                        catch (Exception e)
                        {
                            Game.Log(ModPlatform.GameOwner, "World.Places: " + e.Message);
                        }
                    }
                    node = NextNode(node);
                }
            }
            finally { ReleaseShared(query[1]); }
        }
        finally { ReleaseShared(world[1]); }
        return list;
    }

    private static bool s_toldPlaces;

    // The in-order successor in an MSVC std::map's tree.
    private static nint NextNode(nint node)
    {
        static bool Nil(nint n) => *(byte*)(n + Addresses.TreeIsNil) != 0;
        var r = *(nint*)(node + Addresses.TreeRight);
        if (!Nil(r))
        {
            node = r;
            for (var l = *(nint*)(node + Addresses.TreeLeft); !Nil(l); l = *(nint*)(node + Addresses.TreeLeft)) node = l;
            return node;
        }
        var p = *(nint*)(node + Addresses.TreeParent);
        while (!Nil(p) && node == *(nint*)(p + Addresses.TreeRight))
        {
            node = p;
            p = *(nint*)(p + Addresses.TreeParent);
        }
        return p;
    }

    // A component of the entity (a strong reference, let go after `use`), or nothing.
    private static T WithComponent<T>(nint b, Addresses.Code getter, nint entity, Func<nint, T> use, T none)
    {
        nint* c = stackalloc nint[2];
        c[0] = c[1] = 0;
        ((delegate* unmanaged<nint, nint*, nint*>)(b + getter.Offset))(entity, c);
        try { return c[0] == 0 ? none : use(c[0]); }
        finally { ReleaseShared(c[1]); }
    }

    private static Vector3? Vec(float* v) =>
        float.IsFinite(v[0]) && float.IsFinite(v[1]) && float.IsFinite(v[2]) && (v[0] != 0 || v[2] != 0) ? new Vector3(v[0], v[1], v[2]) : null;

    private static Place? ReadPlace(nint b, Destination kind, nint entity)
    {
        var name = GameCode.TryRead<nint>(entity + Addresses.EntityName, out var s) && s != 0 ? GameCode.ReadStdString(s) ?? "" : "";
        float* v = stackalloc float[8];
        v = (float*)(((nint)v + 15) & ~(nint)15);   // 16-byte aligned: written with vmovaps
        v[0] = v[1] = v[2] = v[3] = 0;
        var vp = (nint)v;
        switch (kind)
        {
            case Destination.Event:
            {
                var (id, unlockId) = WithComponent(b, Addresses.EventComponent, entity,
                    c => (*(int*)(c + Addresses.EventIdField), *(int*)(c + Addresses.EventUnlockId)), (-1, -1));
                if (id < 0 || !GameCode.TryRead<nint>(b + Addresses.EventRecordsGlobal, out var records) || records == 0) return null;
                var rec = ((delegate* unmanaged<nint, int, nint>)(b + Addresses.EventRecord.Offset))(records, id);
                if (rec == 0 || ((delegate* unmanaged<nint, byte>)(b + Addresses.EventRecordValid.Offset))(rec) == 0) return null;
                bool hasPos = WithComponent(b, Addresses.PromptComponent, entity, a => PromptPos(b, a, vp), false) ||
                              WithComponent(b, Addresses.DestinationComponent, entity, a => PromptPos(b, a, vp), false);
                if (!hasPos || Vec(v) is not { } at) return null;
                return new Place(kind, name, at, id, EventUnlocked(b, unlockId));
            }
            case Destination.BucketList:
                return WithComponent<Place?>(b, Addresses.BucketComponent, entity, c =>
                {
                    if (((delegate* unmanaged<nint, byte>)(b + Addresses.BucketSkipped.Offset))(c) != 0) return null;
                    if (Vec((float*)(c + BucketPosition)) is not { } at) return null;
                    bool found = ((delegate* unmanaged<nint, byte>)(b + Addresses.BucketDiscovered.Offset))(c) != 0;
                    var ch = ((delegate* unmanaged<nint, nint>)(b + Addresses.BucketChallenge.Offset))(c);
                    int id = ch != 0 && GameCode.TryRead<int>(ch + Addresses.BucketChallengeId, out var i) ? i : -1;
                    return new Place(kind, name, at, id, found ? PlaceState.Available : PlaceState.Hidden);
                }, null);
            case Destination.RoadTrip:
                return WithComponent<Place?>(b, Addresses.DestinationComponent, entity, c =>
                {
                    if (!PromptPos(b, c, vp) || Vec((float*)vp) is not { } at) return null;
                    bool visible = *(byte*)(c + Addresses.DestinationVisible) != 0;
                    return new Place(kind, name, at, *(int*)(c + Addresses.DestinationLocationId), visible ? PlaceState.Available : PlaceState.Hidden);
                }, null);
            case Destination.BonusBoard:
            {
                int state = WithComponent(b, Addresses.BoardComponent, entity, c => *(int*)(c + Addresses.BoardState), -1);
                if (state < 0) return null;
                if (!WithComponent(b, Addresses.BoardObjectComponent, entity, o =>
                    {
                        ((delegate* unmanaged<nint, float*, nint>)(b + Addresses.BoardPosition.Offset))(o, (float*)vp);
                        return true;
                    }, false) || Vec(v) is not { } at) return null;
                return new Place(kind, name, at, -1, state switch { 0 => PlaceState.Hidden, 1 => PlaceState.Available, 2 => PlaceState.Done, _ => PlaceState.Unknown });
            }
            default:
                return WithComponent<Place?>(b, Addresses.BarnComponent, entity, c =>
                {
                    var pos = (delegate* unmanaged<nint, float*, int, byte>)(b + Addresses.BarnPosition.Offset);
                    // 1: where the game sends the GPS; 0: the barn itself
                    if ((pos(c, (float*)vp, 1) == 0 || Vec((float*)vp) is null) && pos(c, (float*)vp, 0) == 0) return null;
                    if (Vec((float*)vp) is not { } at) return null;
                    int state = *(int*)(c + Addresses.BarnState);
                    return new Place(kind, name, at, *(int*)(c + Addresses.BarnModelId),
                        state switch { 0 => PlaceState.Hidden, 1 or 2 or 3 => PlaceState.Available, 4 => PlaceState.Done, _ => PlaceState.Unknown });
                }, null);
        }
    }

    // ActivationPromptComponentBase::GetPreNavigatePositionPrecise: leaves the vector alone when it has none.
    private static bool PromptPos(nint b, nint component, nint into)
    {
        ((delegate* unmanaged<nint, float*, nint>)(b + Addresses.PromptPosition.Offset))(component, (float*)into);
        return true;
    }

    // As the game's event search: the career's unlock state for the event's unlock id, 1 when it's open.
    private static PlaceState EventUnlocked(nint b, int unlockId)
    {
        if (unlockId < 0 || !GameCode.TryRead<nint>(b + Addresses.PlayerManagerGlobal, out var pm) || pm == 0 ||
            !GameCode.TryRead<nint>(pm + Addresses.PlayerCareerField, out var q) || q == 0) return PlaceState.Unknown;
        var career = ((delegate* unmanaged<nint, nint>)(b + Addresses.CareerOf.Offset))(q);
        if (career == 0 || !GameCode.TryRead<nint>(career + Addresses.CareerUnlocks, out var unlocks) || unlocks == 0) return PlaceState.Unknown;
        return ((delegate* unmanaged<nint, int, int>)(b + Addresses.EventUnlockState.Offset))(unlocks, unlockId) == 1 ? PlaceState.Available : PlaceState.Hidden;
    }
}
