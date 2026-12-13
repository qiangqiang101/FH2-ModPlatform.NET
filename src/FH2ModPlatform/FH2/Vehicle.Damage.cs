using System.Numerics;
using FH2ModPlatform;

namespace FH2;

// Visible damage, the body's matrix and the race tracker (FH2 Deform's and FH2 CheckpointCop's findings).
public sealed unsafe partial class Vehicle
{
    /// <summary>
    /// Dents the car at <paramref name="localPoint"/>, a spot in the car's own space (x across, y up, z along: about
    /// (0, 0.45, 2) is the front, (0, 0.45, -2) the back, (±0.85, 0.4, 0) the sides), as a crash there would.
    /// <paramref name="strength"/>: a real crash's first contact is about 14.4. Only what you see: the handling isn't
    /// damaged. False on a car whose presentation the SDK doesn't know. Game thread only.
    /// </summary>
    public bool ApplyDamage(Vector3 localPoint, float strength = 8)
    {
        Game.RequireGameThread("Vehicle.ApplyDamage");
        var b = Game.Base;
        if (!GameCode.TryRead<nint>(Handle + Addresses.CarPresentationField, out var pres) || pres == 0) return false;
        if (!GameCode.TryRead<nint>(pres, out var vt) || Array.IndexOf(Addresses.DeferredPresentationVtables, (int)(vt - b)) < 0) return false;
        var fn = *(nint*)(vt + Addresses.ApplyDamageSlot);
        if (fn != b + Addresses.DeferredApplyDamage.Offset && !GameCode.SlotMatchesBuild(vt + Addresses.ApplyDamageSlot, b + Addresses.DeferredApplyDamage.Offset))
            return false;
        float* where = stackalloc float[8];
        where = (float*)(((nint)where + 15) & ~(nint)15);   // 16-byte aligned: the game reads it with SSE
        where[0] = localPoint.X; where[1] = localPoint.Y; where[2] = localPoint.Z; where[3] = 1;
        var key = *(ulong*)(Handle + Addresses.CarDamageKey);
        strength = Math.Clamp(strength, 0, 100);
        ((delegate* unmanaged<nint, ulong, float*, float, float, float, int, void>)fn)(pres, key, where, 0, strength, strength * 0.5f, 8);
        return true;
    }

    /// <summary>
    /// How far along a race route the car is, in laps (1 at the end of a sprint; a circuit's number of laps at its end),
    /// from the car's route tracker; null when it isn't on a route. Game thread only.
    /// </summary>
    public double? RaceLaps
    {
        get
        {
            Game.RequireGameThread("Vehicle.RaceLaps");
            return GameCode.TryRead<nint>(Handle + Addresses.CarRouteTracker, out var t) && t != 0 &&
                   GameCode.TryRead<double>(t + Addresses.TrackerLaps, out var laps) ? laps : null;
        }
    }

    /// <summary>True once the car's route tracker says it crossed the finish line. Game thread only.</summary>
    public bool CrossedFinish
    {
        get
        {
            Game.RequireGameThread("Vehicle.CrossedFinish");
            return GameCode.TryRead<nint>(Handle + Addresses.CarRouteTracker, out var t) && t != 0 &&
                   GameCode.TryRead<byte>(t + Addresses.TrackerFinished, out var f) && f != 0;
        }
    }
}
