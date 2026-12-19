"""Makes src/FH2ModPlatform/FH2/Port.FF.g.cs: where the FH2 classes' game code is in Forza Horizon 2 Presents Fast & Furious.

    python tools/port_ff.py <fh2 exe> <ff exe> <map.json> <fh2-mod-platform checkout> [--report report.txt]

Every Addresses.Code (name, FH2 offset, the bytes it starts with) and every native in Natives.g.cs is looked up in
Fast & Furious with the platform's tools/port/resolve.py (map.json is made by its match_exes.py), and taken only if
Fast & Furious's instructions there are FH2's: the same mnemonics and operands, the addresses aside (rip-relative
operands, branch targets, 64-bit immediates). Their bytes there, as long as FH2's, go in the table, which the SDK
checks as it checks FH2's. An entry whose instructions use another struct offset is left out and reported: that's a
field Fast & Furious lays out differently, for a person to look at. Needs capstone (pip install capstone).
"""
import re, sys, glob, struct, subprocess, os
import capstone
from capstone import x86

fh2_exe, ff_exe, map_json, platform = sys.argv[1:5]
report_path = sys.argv[sys.argv.index('--report') + 1] if '--report' in sys.argv else None
root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
src = os.path.join(root, 'src', 'FH2ModPlatform')

# ---- what the SDK checks: (name, FH2 offset, bytes) ----
entries = {}
for f in glob.glob(os.path.join(src, '**', '*.cs'), recursive=True):
    if f.endswith('Port.FF.g.cs'): continue
    text = open(f, encoding='utf-8').read()
    for m in re.finditer(r'new\(\s*"([^"]+)",\s*(0x[0-9A-Fa-f]+(?:\s*[+*]\s*(?:0x[0-9A-Fa-f]+|\d+))*),\s*"([0-9A-Fa-f ]+)"', text):  # Addresses.Code
        entries.setdefault(eval(m.group(2)), (m.group(1), m.group(3)))   # an offset can be vtable + slot * 8
    for m in re.finditer(r'new\(0x[0-9A-Fa-f]+u?, "([^"]+)", (0x[0-9A-Fa-f]+), "([0-9A-Fa-f ]+)"', text):  # NativeInfo
        entries.setdefault(int(m.group(2), 16), (m.group(1), m.group(3)))

# ---- the other addresses: Port.Rva(...) literals, the camera views' vtables, the skills' vtables and loaders ----
data = set()
for f in glob.glob(os.path.join(src, '**', '*.cs'), recursive=True):
    if f.endswith('Port.FF.g.cs'): continue
    text = open(f, encoding='utf-8').read()
    for m in re.finditer(r'Port\.Rva\(\s*(0x[0-9A-Fa-f]+(?:\s*\+\s*0x[0-9A-Fa-f]+)*)\s*\)', text):
        data.add(sum(int(x, 16) for x in m.group(1).split('+')))
    for m in re.finditer(r'Port\.Rvas\(([0-9A-Fa-fx, ]+)\)', text): data.update(int(x, 16) for x in m.group(1).split(','))
    for m in re.finditer(r'\[(0x[0-9A-Fa-f]+)\] = CameraKind\.', text): data.add(int(m.group(1), 16))
    for m in re.finditer(r'\((0x[0-9A-Fa-f]+), (0x[0-9A-Fa-f]+), "', text): data.update((int(m.group(1), 16), int(m.group(2), 16)))

# ---- the exes ----
def load(path):
    d = open(path, 'rb').read()
    pe = struct.unpack_from('<I', d, 0x3C)[0]
    n = struct.unpack_from('<H', d, pe + 6)[0]
    opt = struct.unpack_from('<H', d, pe + 20)[0]
    secs = []
    for i in range(n):
        o = pe + 24 + opt + i * 40
        vs, va, rs, rp = struct.unpack_from('<IIII', d, o + 8)
        secs.append((va, max(vs, rs), rp))
    def read(rva, k):
        for va, size, rp in secs:
            if va <= rva < va + size: return d[rp + rva - va: rp + rva - va + k]
        return b''
    return read
read_fh2, read_ff = load(fh2_exe), load(ff_exe)

# ---- Fast & Furious's counterparts ----
out = subprocess.run([sys.executable, '-I', os.path.join(platform, 'tools', 'port', 'resolve.py'), fh2_exe, ff_exe, map_json] +
                     [hex(o) for o in sorted(set(entries) | data)], capture_output=True, text=True).stdout
ff_of = {}
for line in out.splitlines():
    m = re.match(r'([0-9A-F]{8}) ([0-9A-F]{8}) ', line)
    if m: ff_of[int(m.group(1), 16)] = int(m.group(2), 16)
# Found by hand (resolve.py has no pair for these): FH2 offset -> Fast & Furious offset.
for line in open(os.path.join(root, 'tools', 'port_ff_manual.txt'), encoding='utf-8') if os.path.exists(os.path.join(root, 'tools', 'port_ff_manual.txt')) else []:
    m = re.match(r'\s*(0x[0-9A-Fa-f]+)\s+(0x[0-9A-Fa-f]+)', line)
    if m: ff_of[int(m.group(1), 16)] = int(m.group(2), 16)

md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
md.detail = True

def shape(code, at, length):
    """The instructions covering [at, at+length): (mnemonic, operands with addresses masked, struct displacements)."""
    res = []
    for ins in md.disasm(code, at):
        if ins.address >= at + length: break
        ops, disps = [], []
        for op in ins.operands:
            if op.type == x86.X86_OP_MEM:
                if op.mem.base == x86.X86_REG_RIP: ops.append('[rip]')
                else:
                    ops.append('[%d %d %d %d]' % (op.mem.base, op.mem.index, op.mem.scale, op.mem.segment))
                    if op.mem.base not in (x86.X86_REG_RSP, x86.X86_REG_RBP):   # the stack frame isn't a struct field
                        disps.append(op.mem.disp)
            elif op.type == x86.X86_OP_IMM:
                big = ins.group(x86.X86_GRP_JUMP) or ins.group(x86.X86_GRP_CALL) or abs(op.imm) >= 0x100000
                ops.append('addr' if big else 'imm%d' % op.imm)
            else: ops.append('reg%d' % op.reg)
        res.append((ins.mnemonic, tuple(ops), tuple(disps)))
    return res

FH2_RDATA = 0x1DB5000   # FH2's .rdata: an entry there is a vtable slot (an 8-byte function pointer), not code
fn_pairs = {}
import json
for a, b in json.load(open(map_json))['functions']: fn_pairs[a] = b

def norm(read, at):
    out = []
    for ins in md.disasm(read(at, 96), at):
        out.append(re.sub(r'0x[0-9a-f]{5,}', 'A', ins.mnemonic + ' ' + ins.op_str))
        if len(out) >= 12 or ins.mnemonic in ('ret', 'jmp'): break
    return out

def same_function(f, g):
    """FH2's function f and F&F's g are twins: paired in map.json, or the same instructions (addresses aside)."""
    return fn_pairs.get(f) == g if f in fn_pairs else norm(read_fh2, f) == norm(read_ff, g)

table, report = {}, []
for fh2, (name, hexbytes) in sorted(entries.items()):
    want = bytes.fromhex(hexbytes.replace(' ', ''))
    if read_fh2(fh2, len(want)) != want:
        report.append('%-48s 0x%07X: FH2 exe has other bytes than the SDK says' % (name, fh2)); continue
    ff = ff_of.get(fh2)
    if not ff:
        report.append('%-48s 0x%07X: no Fast & Furious counterpart (add it to tools/port_ff_manual.txt)' % (name, fh2)); continue
    if fh2 >= FH2_RDATA:   # a vtable entry: F&F's slot has to hold the twin of FH2's function
        f = struct.unpack('<Q', want)[0] - 0x140000000; g = struct.unpack('<Q', read_ff(ff, 8))[0] - 0x140000000
        if not same_function(f, g):
            report.append('%-48s 0x%07X -> 0x%07X: the vtable slot holds another function there' % (name, fh2, ff)); continue
        table[fh2] = (ff, ' '.join('%02X' % c for c in read_ff(ff, len(want)))); continue
    a = shape(read_fh2(fh2, len(want) + 16), fh2, len(want))
    b = shape(read_ff(ff, len(want) + 16), ff, len(want))
    if [(x[0], x[1]) for x in a] != [(x[0], x[1]) for x in b]:
        report.append('%-48s 0x%07X -> 0x%07X: other instructions' % (name, fh2, ff)); continue
    moved = [(p, q) for x, y in zip(a, b) for p, q in zip(x[2], y[2]) if p != q]
    if moved:
        report.append('%-48s 0x%07X -> 0x%07X: struct offsets differ: %s' % (name, fh2, ff, ', '.join('0x%X->0x%X' % m for m in moved)))
        continue
    table[fh2] = (ff, ' '.join('%02X' % c for c in read_ff(ff, len(want))))

lines = ['// <auto-generated> by tools/port_ff.py: where the FH2 classes\' game code is in Forza Horizon 2 Presents Fast & Furious',
         '// (the 27 Jul 2015 exe). FH2 offset -> (its offset there, its bytes there, as many as FH2\'s are checked). Each is',
         '// FH2\'s instructions with other addresses in them; what isn\'t here is off in Fast & Furious. </auto-generated>',
         'namespace FH2;', '', 'internal static partial class Port', '{',
         '    private static readonly System.Collections.Generic.Dictionary<int, (int Offset, string Bytes)> s_ffCode = new()', '    {']
for fh2, (ff, bs) in sorted(table.items()):
    lines.append('        [0x%X] = (0x%X, "%s"),   // %s' % (fh2, ff, bs, entries[fh2][0]))
lines += ['    };', '',
          '    private static readonly System.Collections.Generic.Dictionary<int, int> s_ffData = new()', '    {']
missing = []
for fh2 in sorted(data):
    if fh2 in ff_of: lines.append('        [0x%X] = 0x%X,' % (fh2, ff_of[fh2]))
    else: missing.append(fh2)
lines += ['    };', '}', '']
if missing:
    sys.exit('no Fast & Furious counterpart for these addresses (add them to tools/port_ff_manual.txt): ' +
             ', '.join('0x%X' % m for m in missing))
open(os.path.join(src, 'FH2', 'Port.FF.g.cs'), 'w', encoding='utf-8', newline='\n').write('\n'.join(lines))
print('%d of %d entries ported; %d left out' % (len(table), len(entries), len(report)))
text = '\n'.join(report) + '\n'
if report_path: open(report_path, 'w', encoding='utf-8').write(text)
else: print(text)
