using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace FH2ModPlatform;

/// <summary>How a native's argument or result travels.</summary>
public enum NativeType : byte
{
    Void,
    /// <summary>An integer, an enum or a bool, in an integer register.</summary>
    Int,
    Float,
    Double,
    /// <summary>A pointer: <c>nint</c>, a <c>Vehicle</c>'s handle, a <c>byte[]</c> or a <c>Vector3</c> (pointed to), or null.</summary>
    Pointer,
    /// <summary>A <c>char*</c>: a .NET string goes as UTF-8, for the call.</summary>
    String,
    /// <summary>A <c>wchar_t*</c>: a .NET string goes as UTF-16, for the call.</summary>
    WideString,
}

/// <summary>Which thread a native has to be called from.</summary>
public enum NativeThread : byte
{
    /// <summary>Any thread.</summary>
    Any,
    /// <summary>The game's (Game.Tick, Game.Run, an ANNA entry): GameCode.Call checks.</summary>
    Game,
    /// <summary>The UI's (Menus.RunOnUiThread, a page's callbacks): not checked.</summary>
    Ui,
    /// <summary>The thread the game draws from (a camera hook): not checked.</summary>
    Render,
}

/// <summary>One of the game's functions in the native table (natives/natives.json).</summary>
public sealed record NativeInfo(uint Hash, string Name, int Fh2Offset, string Fh2Bytes, NativeType Returns, NativeType[] Params, NativeThread Thread)
{
    /// <summary>The running game's offset: FH2's, or Fast &amp; Furious's (0 if it hasn't this function).</summary>
    public int Offset => global::FH2.Port.CodeOffset(Fh2Offset);
    /// <summary>The bytes the function starts with in the running game.</summary>
    public string Bytes => global::FH2.Port.CodeBytes(Fh2Offset, Fh2Bytes);
}

/// <summary>
/// Calling the game's own functions ("natives"): by hash, from
/// the SDK's table of the game functions it knows (each one's arguments known from code that uses it), or by address.
/// </summary>
/// <remarks>
/// <para>
/// A native call is a call into the game's C++: arguments it doesn't expect, an object that's gone, the wrong thread, and
/// the game ends (.NET can't catch it). By hash, the SDK checks what it can: the number and kinds of the arguments, the
/// thread for natives of the game's thread, and that the code is the game build's. By address, nothing.
/// </para>
/// <para>
/// The table, with every native's arguments and notes, is on the wiki's Natives pages. The
/// <c>Natives</c> class has each one's hash (<c>Natives.Garage.IsFull</c>).
/// </para>
/// </remarks>
public static unsafe partial class GameCode
{
    // ---- Hashes -------------------------------------------------------------------------------

    /// <summary>A native's hash from its name ("GARAGE::IS_FULL"): Jenkins one-at-a-time of the name in lower case.</summary>
    public static uint Hash(string name)
    {
        uint h = 0;
        foreach (char c in name.ToLowerInvariant())
        {
            h += (byte)c;
            h += h << 10;
            h ^= h >> 6;
        }
        h += h << 3;
        h ^= h >> 11;
        h += h << 15;
        return h;
    }

    /// <summary>The native with <paramref name="hash"/>, or null.</summary>
    public static NativeInfo? FindNative(uint hash) => NativeTable.ByHash.TryGetValue(hash, out var n) ? n : null;

    /// <summary>The native called <paramref name="name"/> ("GARAGE::IS_FULL"), or null.</summary>
    public static NativeInfo? FindNative(string name) => FindNative(Hash(name));

    /// <summary>Every native in the table.</summary>
    public static IReadOnlyList<NativeInfo> Natives => NativeTable.All;

    // ---- Calls by hash ------------------------------------------------------------------------

    /// <summary>
    /// Calls the native with <paramref name="hash"/> (a <c>Natives</c> constant, or <see cref="Hash"/> of its name) and gives
    /// back what it returns in its integer register (0 for one that returns nothing).
    /// </summary>
    /// <exception cref="ArgumentException">No such native, or the arguments don't fit it.</exception>
    /// <exception cref="InvalidOperationException">Not on the thread it needs, or its code isn't the game build's.</exception>
    public static nint Call(uint hash, params object?[] args) => Call<nint>(hash, args);

    /// <summary>The same, with the result as <typeparamref name="T"/>: an integer type, <c>bool</c>, <c>float</c>, <c>double</c>, <c>nint</c> or <c>string</c> (a <c>char*</c> read as UTF-8).</summary>
    public static T Call<T>(uint hash, params object?[] args)
    {
        var n = FindNative(hash) ?? throw new ArgumentException($"no native with the hash 0x{hash:X8}", nameof(hash));
        if (args.Length != n.Params.Length)
            throw new ArgumentException($"{n.Name} takes {n.Params.Length} argument(s), not {args.Length}");
        for (int i = 0; i < args.Length; i++)
            if (!Fits(n.Params[i], args[i]))
                throw new ArgumentException($"{n.Name}: argument {i + 1} is a {args[i]?.GetType().Name ?? "null"}, and it takes a {n.Params[i]}");
        if (n.Thread == NativeThread.Game && !FH2.Game.IsGameThread)
            throw new InvalidOperationException($"{n.Name} has to be called on the game's thread: from Game.Tick, or inside Game.Run(...)");
        var b = ModPlatform.GameBase;
        if (b == 0) throw new InvalidOperationException("The game's code isn't there yet");
        if (n.Offset == 0)
            throw new NotSupportedException($"{n.Name} isn't in Fast & Furious (its code there isn't Forza Horizon 2's)");
        if (!s_checked.GetOrAdd(n.Hash, _ => MatchesBuild(b + n.Offset, Hex(n.Bytes))))
            throw new InvalidOperationException($"{n.Name}: the code at game+0x{n.Offset:X} isn't the game build's (another game build, or a mod changed it)");
        return Invoke<T>(b + n.Offset, args, n.Params);
    }

    private static readonly ConcurrentDictionary<uint, bool> s_checked = new();

    // ---- Calls by address ---------------------------------------------------------------------

    /// <summary>
    /// Calls the game function at <paramref name="address"/> (<c>ModPlatform.GameBase + 0x4825B0</c>) with nothing checked
    /// but that it's in the game's code: each argument goes as its .NET type says (see <see cref="NativeType"/>).
    /// </summary>
    public static nint CallAddress(nint address, params object?[] args) => CallAddress<nint>(address, args);

    /// <summary>The same, with the result as <typeparamref name="T"/>.</summary>
    public static T CallAddress<T>(nint address, params object?[] args)
    {
        var b = ModPlatform.GameBase;
        int end = global::FH2.Port.CodeEnd;
        if (b == 0 || address < b + 0x1000 || address >= b + end)
            throw new ArgumentException($"0x{address:X} isn't in the game's code (game+0x1000 to game+0x{end:X})", nameof(address));
        return Invoke<T>(address, args, null);
    }

    /// <summary>
    /// Calls any native function pointer (one of another DLL's, or one you got from the game), nothing checked at all,
    /// with the arguments as for <see cref="CallAddress{T}"/>.
    /// </summary>
    public static T CallFunction<T>(nint function, params object?[] args)
    {
        if (function == 0) throw new ArgumentException("a null function pointer", nameof(function));
        return Invoke<T>(function, args, null);
    }

    // ---- Arguments ----------------------------------------------------------------------------

    private static bool Fits(NativeType type, object? a) => type switch
    {
        NativeType.Int => a is bool or sbyte or byte or short or ushort or int or uint or long or ulong or char or nint or nuint || a is Enum,
        NativeType.Float or NativeType.Double => a is float or double or int or long,
        NativeType.Pointer => a is null or nint or nuint or long or ulong or byte[] or Vector3 or FH2.Vehicle,
        NativeType.String or NativeType.WideString => a is null or string or nint,
        _ => false,
    };

    private static T Invoke<T>(nint function, object?[] args, NativeType[]? types)
    {
        var thunk = Thunk();
        int count = Math.Max(args.Length, 4);
        ulong* slots = stackalloc ulong[count];
        for (int i = 0; i < count; i++) slots[i] = 0;
        var pins = new List<GCHandle>();
        var temps = new List<nint>();
        var aligned = new List<nint>();
        try
        {
            for (int i = 0; i < args.Length; i++)
                slots[i] = Slot(args[i], types?[i], pins, temps, aligned);
            double xmm0 = 0;
            ulong rax = thunk(function, slots, (ulong)args.Length, &xmm0);
            return Result<T>(rax, xmm0);
        }
        finally
        {
            foreach (var p in pins) p.Free();
            foreach (var t in temps) NativeMemory.Free((void*)t);
            foreach (var t in aligned) NativeMemory.AlignedFree((void*)t);
        }
    }

    private static ulong Slot(object? a, NativeType? type, List<GCHandle> pins, List<nint> temps, List<nint> aligned)
    {
        switch (a)
        {
            case null: return 0;
            case bool v: return v ? 1UL : 0;
            case float f when type is NativeType.Double: return (ulong)BitConverter.DoubleToInt64Bits(f);
            case float f: return BitConverter.SingleToUInt32Bits(f);
            case double d when type is NativeType.Float: return BitConverter.SingleToUInt32Bits((float)d);
            case double d: return (ulong)BitConverter.DoubleToInt64Bits(d);
            case int v when type is NativeType.Float: return BitConverter.SingleToUInt32Bits(v);
            case int v when type is NativeType.Double: return (ulong)BitConverter.DoubleToInt64Bits(v);
            case long v when type is NativeType.Float: return BitConverter.SingleToUInt32Bits(v);
            case long v when type is NativeType.Double: return (ulong)BitConverter.DoubleToInt64Bits(v);
            case sbyte v: return (ulong)(long)v;
            case short v: return (ulong)(long)v;
            case int v: return (ulong)(long)v;
            case long v: return (ulong)v;
            case byte v: return v;
            case ushort v: return v;
            case char v: return v;
            case uint v: return v;
            case ulong v: return v;
            case nint v: return (ulong)v;
            case nuint v: return v;
            case Enum e: return Type.GetTypeCode(Enum.GetUnderlyingType(e.GetType())) == TypeCode.UInt64 ? Convert.ToUInt64(e) : unchecked((ulong)Convert.ToInt64(e));
            case FH2.Vehicle car: return (ulong)car.Handle;
            case string s when type is NativeType.WideString:
            {
                var p = (char*)NativeMemory.Alloc((nuint)(s.Length + 1) * 2);
                s.AsSpan().CopyTo(new Span<char>(p, s.Length));
                p[s.Length] = '\0';
                temps.Add((nint)p);
                return (ulong)p;
            }
            case string s:
            {
                int n = Encoding.UTF8.GetByteCount(s);
                var p = (byte*)NativeMemory.Alloc((nuint)n + 1);
                Encoding.UTF8.GetBytes(s, new Span<byte>(p, n));
                p[n] = 0;
                temps.Add((nint)p);
                return (ulong)p;
            }
            case Vector3 v:
            {
                var p = (float*)NativeMemory.AlignedAlloc(16, 16);
                p[0] = v.X; p[1] = v.Y; p[2] = v.Z; p[3] = 0;
                aligned.Add((nint)p);   // 16-byte aligned: SSE code reads them so
                return (ulong)p;
            }
            case byte[] buffer:
            {
                var h = GCHandle.Alloc(buffer, GCHandleType.Pinned);   // the game can write into it
                pins.Add(h);
                return (ulong)h.AddrOfPinnedObject();
            }
        }
        throw new ArgumentException($"a {a.GetType().Name} can't be passed to the game (an integer, float, double, bool, nint, string, Vector3, byte[] or Vehicle can)");
    }

    private static T Result<T>(ulong rax, double xmm0)
    {
        object r = typeof(T) switch
        {
            var t when t == typeof(float) => BitConverter.UInt32BitsToSingle((uint)BitConverter.DoubleToUInt64Bits(xmm0)),
            var t when t == typeof(double) => xmm0,
            var t when t == typeof(bool) => (byte)rax != 0,
            var t when t == typeof(byte) => (byte)rax,
            var t when t == typeof(sbyte) => (sbyte)rax,
            var t when t == typeof(short) => (short)rax,
            var t when t == typeof(ushort) => (ushort)rax,
            var t when t == typeof(int) => (int)rax,
            var t when t == typeof(uint) => (uint)rax,
            var t when t == typeof(long) => (long)rax,
            var t when t == typeof(ulong) => rax,
            var t when t == typeof(nint) => (nint)rax,
            var t when t == typeof(nuint) => (nuint)rax,
            var t when t == typeof(string) => rax == 0 ? "" : Marshal.PtrToStringUTF8((nint)rax) ?? "",
            var t when t == typeof(object) => (nint)rax,
            _ => throw new ArgumentException($"a native's result can't be read as {typeof(T).Name}"),
        };
        return (T)r;
    }

    // ---- The thunk ----------------------------------------------------------------------------
    // x64 code (tools/natives/thunk.s, assembled with clang): ulong thunk(fn, ulong* slots, ulong count, double* xmm0Out).
    // Slots 0..3 go into both their integer register (rcx, rdx, r8, r9) and their float one (xmm0..3), so the callee
    // finds each where it looks; the rest go on the stack. Gives back rax, and xmm0 into *xmm0Out.

    private static readonly byte[] s_thunkCode =
    [
        0x55, 0x53, 0x56, 0x57, 0x48, 0x89, 0xE5, 0x49, 0x89, 0xCA, 0x48, 0x89, 0xD6, 0x4C, 0x89, 0xC7,
        0x4C, 0x89, 0xCB, 0x48, 0x89, 0xF9, 0x48, 0x83, 0xF9, 0x04, 0x73, 0x07, 0x48, 0xC7, 0xC1, 0x04,
        0x00, 0x00, 0x00, 0x48, 0x8D, 0x0C, 0xCD, 0x0F, 0x00, 0x00, 0x00, 0x48, 0x83, 0xE1, 0xF0, 0x48,
        0x29, 0xCC, 0x48, 0x83, 0xE4, 0xF0, 0x48, 0xC7, 0xC1, 0x04, 0x00, 0x00, 0x00, 0x48, 0x39, 0xF9,
        0x73, 0x0D, 0x48, 0x8B, 0x04, 0xCE, 0x48, 0x89, 0x04, 0xCC, 0x48, 0xFF, 0xC1, 0xEB, 0xEE, 0x48,
        0x8B, 0x0E, 0x48, 0x8B, 0x56, 0x08, 0x4C, 0x8B, 0x46, 0x10, 0x4C, 0x8B, 0x4E, 0x18, 0xF3, 0x0F,
        0x7E, 0x06, 0xF3, 0x0F, 0x7E, 0x4E, 0x08, 0xF3, 0x0F, 0x7E, 0x56, 0x10, 0xF3, 0x0F, 0x7E, 0x5E,
        0x18, 0x41, 0xFF, 0xD2, 0xF2, 0x0F, 0x11, 0x03, 0x48, 0x89, 0xEC, 0x5F, 0x5E, 0x5B, 0x5D, 0xC3
    ];

    private static delegate* unmanaged<nint, ulong*, ulong, double*, ulong> s_thunk;
    private static readonly object s_thunkLock = new();

    private static delegate* unmanaged<nint, ulong*, ulong, double*, ulong> Thunk()
    {
        if (s_thunk is not null) return s_thunk;
        lock (s_thunkLock)
        {
            if (s_thunk is not null) return s_thunk;
            // One page: the code at +0, its unwind info at +0x100, its RUNTIME_FUNCTION at +0x140, so a debugger or a
            // crash dump can walk through it.
            var page = (byte*)VirtualAlloc(null, 0x1000, 0x3000 /* MEM_COMMIT | MEM_RESERVE */, 0x04 /* PAGE_READWRITE */);
            if (page is null) throw new OutOfMemoryException("couldn't allocate the native call thunk");
            s_thunkCode.CopyTo(new Span<byte>(page, s_thunkCode.Length));
            // UNWIND_INFO: version 1; prolog 7 bytes; 5 codes; frame register rbp, offset 0. Codes, last first:
            // SET_FPREG at 7, PUSH rdi at 4, rsi at 3, rbx at 2, rbp at 1.
            ReadOnlySpan<byte> unwind = [0x01, 0x07, 0x05, 0x05, 7, 0x03, 4, 0x70, 3, 0x60, 2, 0x30, 1, 0x50, 0, 0];
            unwind.CopyTo(new Span<byte>(page + 0x100, unwind.Length));
            var rf = (uint*)(page + 0x140);
            rf[0] = 0; rf[1] = (uint)s_thunkCode.Length; rf[2] = 0x100;
            uint old;
            VirtualProtect(page, 0x1000, 0x20 /* PAGE_EXECUTE_READ */, &old);
            FlushInstructionCache(GetCurrentProcess(), page, 0x1000);
            RtlAddFunctionTable(rf, 1, (ulong)page);
            s_thunk = (delegate* unmanaged<nint, ulong*, ulong, double*, ulong>)page;
            return s_thunk;
        }
    }

    [DllImport("kernel32.dll")] private static extern void* VirtualAlloc(void* address, nuint size, uint type, uint protect);
    [DllImport("kernel32.dll")] private static extern int VirtualProtect(void* address, nuint size, uint protect, uint* old);
    [DllImport("kernel32.dll")] private static extern int FlushInstructionCache(nint process, void* address, nuint size);
    [DllImport("kernel32.dll")] private static extern byte RtlAddFunctionTable(uint* functionTable, uint entryCount, ulong baseAddress);
}

/// <summary>The native table: <c>All</c> is generated (Natives.g.cs) from natives/natives.json by tools/natives.py.</summary>
internal static partial class NativeTable
{
    private static Dictionary<uint, NativeInfo>? s_byHash;
    internal static Dictionary<uint, NativeInfo> ByHash => s_byHash ??= All.ToDictionary(n => n.Hash);
}
