// Forza Horizon 2 Presents Fast & Furious (the 27 Jul 2015 exe) is a build of the same game, four months before
// FH2's: the FH2 classes' code is there too, at other offsets. The sources keep FH2's; these give the running game's.
// Port.FF.g.cs (tools/port_ff.py) has Fast & Furious's for every checked piece of code (Addresses.Code, the natives)
// and every other address the classes use (Rva). Struct fields Fast & Furious lays out differently are picked with Ff.
using FH2ModPlatform;

namespace FH2;

internal static partial class Port
{
    // Bytes no code starts with: what an entry Fast & Furious hasn't is "expected" to start with, so it never matches.
    internal const string NotThere = "FF FF FF FF FF FF FF FF";

    internal static bool IsFF => ModPlatform.IsAttached && ModPlatform.IsFastAndFurious;

    /// <summary>The running game's offset for a checked piece of FH2's code, or 0 if Fast &amp; Furious hasn't it.</summary>
    internal static int CodeOffset(int fh2) => !IsFF ? fh2 : s_ffCode.TryGetValue(fh2, out var e) ? e.Offset : 0;

    /// <summary>The bytes it starts with there (as many as FH2's are checked); <see cref="NotThere"/> if it isn't.</summary>
    internal static string CodeBytes(int fh2, string fh2Bytes) => !IsFF ? fh2Bytes : s_ffCode.TryGetValue(fh2, out var e) ? e.Bytes : NotThere;

    /// <summary>
    /// The running game's offset for one of FH2's addresses that isn't checked code (a global, a vtable, a function
    /// called by address): FH2's in FH2, Fast &amp; Furious's there, or 0 if it hasn't one.
    /// </summary>
    internal static int Rva(int fh2) => !IsFF ? fh2 : s_ffData.TryGetValue(fh2, out var v) ? v : 0;

    /// <summary>The running game's offsets for several of FH2's (<see cref="Rva"/> each), for a list kept once known.</summary>
    internal static int[] Rvas(params int[] fh2) => Array.ConvertAll(fh2, Rva);

    /// <summary>A struct field (or size) that Fast &amp; Furious lays out differently: FH2's, or Fast &amp; Furious's.</summary>
    internal static int Ff(int fh2, int ff) => IsFF ? ff : fh2;

    /// <summary>Where the game's code ends (FH2's .text runs to 0x1DB400F, Fast &amp; Furious's to 0x1DDB34F).</summary>
    internal static int CodeEnd => IsFF ? 0x1DDC000 : 0x1DB4000;
}
