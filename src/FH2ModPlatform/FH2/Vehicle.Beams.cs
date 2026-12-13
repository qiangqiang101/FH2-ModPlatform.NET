using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using FH2ModPlatform;
using FH2ModPlatform.Interop;

namespace FH2;

// Headlight beams in daylight (FH2 ANNA's way). A car's "headlights on" turns its lights up, but each light preset has a
// daylight threshold: many cars' beams and glows only show in the dark. While the renderer uploads the lights (the beams
// UploadBeams(system, graphics), the glows UploadGlows), the held cars' headlight presets (amount types 13, and 17 for
// high beams) get a threshold of 0, put back after.
//
// The car's renderer: car +0x4D38 -> +8 (vtable 0x2EC1450 or 0x2EC2B70); its context +0x10 -> +0x380 the light
// manager, whose +8 (beams) or +0x18 (glows) is the system being uploaded; its asset +0x1278 -> +0x4BE0 .. +0x4BE8 the
// light instances (u16 type at +4, mapping index at +0x50); the manager's mappings +0x28 (24 each; +0 the beam's index,
// +4 the glow's), the system's lights (+0 / +0x678, 64 each; the preset at +0x30 / +0xC (low 16 bits)), its presets
// (+0x38 / +0x6B0, 0xC0 / 0x120 each; the threshold at +0x9C / +0x44, two floats). The beams' system caches its presets
// for the GPU: +0x100 set makes it upload them again (when ours change).
public sealed unsafe partial class Vehicle
{
    private static readonly ConcurrentDictionary<nint, bool> s_beamRenderers = new();   // renderers whose beams show by day
    private static int s_beamHooks;
    private static void** s_beamSlot, s_glowSlot;
    private static nint s_lastBeamSystem;
    private static int s_lastBeamCount = -1;

    /// <summary>
    /// The headlights' beams and glows show in daylight too, while the headlights are on (many cars' only show in the
    /// dark), as FH2 ANNA's autodrive does. Game thread only.
    /// </summary>
    public bool HeadlightBeamsInDaylight
    {
        get
        {
            Game.RequireGameThread("Vehicle.HeadlightBeamsInDaylight");
            var r = Renderer;
            return r != 0 && s_beamRenderers.ContainsKey(r);
        }
        set
        {
            Game.RequireGameThread("Vehicle.HeadlightBeamsInDaylight");
            var r = Renderer;
            if (r == 0) return;
            if (value)
            {
                s_beamRenderers[r] = true;
                InstallBeams();
            }
            else s_beamRenderers.TryRemove(r, out _);
        }
    }

    private nint Renderer
    {
        get
        {
            var b = Game.Base;
            if (!GameCode.TryRead<nint>(Handle + Addresses.CarPresentationField, out var proxy) || proxy == 0) return 0;
            if (!GameCode.TryRead<nint>(proxy + 8, out var actual) || actual == 0 || !GameCode.TryRead<nint>(actual, out var vt)) return 0;
            return vt == b + Addresses.RendererVtableA || vt == b + Addresses.RendererVtableB ? actual : 0;
        }
    }

    private static void InstallBeams()
    {
        if (Interlocked.CompareExchange(ref s_beamHooks, 1, 0) != 0) return;
        var owner = ModPlatform.GameOwner;
        var b = Game.Base;
        if (Game.Mismatch(b, [Addresses.UploadBeams, Addresses.UploadGlows]) is { } bad)
        {
            s_beamHooks = -1;
            Game.Log(owner, $"Vehicle.HeadlightBeamsInDaylight off: the game's code isn't as expected at {bad}");
            return;
        }
        s_beamSlot = (void**)NativeMemory.AllocZeroed((nuint)sizeof(void*));
        s_glowSlot = (void**)NativeMemory.AllocZeroed((nuint)sizeof(void*));
        using var u = new Utf8Scope();
        var api = ModPlatform.Api;
        var h1 = api->HookFunction(owner, u.Str("FH2 headlight beams upload (daylight)"), (void*)(b + Addresses.UploadBeams.Offset),
            (delegate* unmanaged<nint, nint, void>)&OnUploadBeams, s_beamSlot);
        var h2 = api->HookFunction(owner, u.Str("FH2 headlight glows upload (daylight)"), (void*)(b + Addresses.UploadGlows.Offset),
            (delegate* unmanaged<nint, nint, void>)&OnUploadGlows, s_glowSlot);
        if (h1 is null || h2 is null || api->EnableHooks(owner, h1) == 0 || api->EnableHooks(owner, h2) == 0)
            Game.Log(owner, "Vehicle.HeadlightBeamsInDaylight: couldn't hook the lights' upload");
    }

    [UnmanagedCallersOnly] private static void OnUploadBeams(nint system, nint graphics) => Upload(system, graphics, false);
    [UnmanagedCallersOnly] private static void OnUploadGlows(nint system, nint graphics) => Upload(system, graphics, true);

    private static void Upload(nint system, nint graphics, bool glow)
    {
        var original = (delegate* unmanaged<nint, nint, void>)*(glow ? s_glowSlot : s_beamSlot);
        if (s_beamRenderers.IsEmpty && (glow || s_lastBeamCount <= 0))
        {
            original(system, graphics);
            return;
        }
        Span<nint> at = stackalloc nint[64];
        Span<ulong> saved = stackalloc ulong[64];
        int count = 0;
        try
        {
            foreach (var r in s_beamRenderers.Keys)
                count = Collect(r, system, glow, at, saved, count);
            if (!glow)
            {
                // The beams' presets are cached for the GPU: uploaded again when ours change (on, off, another car).
                if (system != s_lastBeamSystem || count != s_lastBeamCount) *(byte*)(system + 0x100) = 1;
                s_lastBeamSystem = system;
                s_lastBeamCount = count;
            }
            for (int i = 0; i < count; i++) *(ulong*)at[i] = 0;   // both floats 0
        }
        catch { count = 0; }
        original(system, graphics);
        for (int i = 0; i < count; i++) *(ulong*)at[i] = saved[i];
    }

    // This renderer's headlight presets in the system being uploaded: their thresholds' addresses, and what they were.
    private static int Collect(nint car, nint system, bool glow, Span<nint> at, Span<ulong> saved, int count)
    {
        // Still a car's renderer (a car that left the world may have left its memory to something else)?
        var b = Game.Base;
        if (!GameCode.TryRead<nint>(car, out var vt) || (vt != b + Addresses.RendererVtableA && vt != b + Addresses.RendererVtableB))
        {
            s_beamRenderers.TryRemove(car, out _);
            return count;
        }
        if (!GameCode.TryRead<nint>(car + 0x10, out var context) || !GameCode.TryRead<nint>(context + 0x380, out var manager) ||
            !GameCode.TryRead<nint>(manager + (glow ? 0x18 : 8), out var backing) || backing != system ||
            !GameCode.TryRead<nint>(car + 0x1278, out var asset) || !GameCode.TryRead<nint>(asset + 0x4BE0, out var begin) ||
            !GameCode.TryRead<nint>(asset + 0x4BE8, out var end) || begin == 0 || end < begin || (end - begin) / 8 > 512)
            return count;
        for (nint p = begin; p < end && count < at.Length; p += 8)
        {
            if (!GameCode.TryRead<nint>(p, out var instance) || !GameCode.TryRead<ushort>(instance + 4, out var type) ||
                (type != 13 && type != 17) || !GameCode.TryRead<uint>(instance + 0x50, out var map)) continue;
            var mapping = Record(manager, 0x28, map, 24);
            if (mapping == 0 || !GameCode.TryRead<uint>(mapping + (glow ? 4 : 0), out var index)) continue;
            var light = Record(backing, glow ? 0x678 : 0, index, 64);
            if (light == 0 || !GameCode.TryRead<uint>(light + (glow ? 0xC : 0x30), out var preset)) continue;
            if (glow) preset &= 0xFFFF;
            var definition = Record(backing, glow ? 0x6B0 : 0x38, preset, glow ? 0x120 : 0xC0);
            if (definition == 0) continue;
            var threshold = definition + (glow ? 0x44 : 0x9C);
            if (!GameCode.TryRead<ulong>(threshold, out var value)) continue;
            bool seen = false;
            for (int i = 0; i < count; i++) seen |= at[i] == threshold;
            if (seen) continue;
            at[count] = threshold;
            saved[count] = value;
            count++;
        }
        return count;
    }

    // A record of a vector of `stride`-byte records at owner+offset, or 0.
    private static nint Record(nint owner, int offset, uint index, int stride)
    {
        if (!GameCode.TryRead<nint>(owner + offset, out var begin) || !GameCode.TryRead<nint>(owner + offset + 8, out var end) ||
            begin == 0 || end < begin || (end - begin) % stride != 0 || (end - begin) / stride > 100000 || index >= (end - begin) / stride)
            return 0;
        return begin + (nint)index * stride;
    }
}
