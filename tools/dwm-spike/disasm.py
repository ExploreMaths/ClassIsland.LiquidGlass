import struct, sys
try:
    import capstone
except ImportError:
    import subprocess
    subprocess.check_call([sys.executable, '-m', 'pip', 'install', '-q', 'capstone'])
    import capstone

path = r'C:\Windows\System32\dwmcore.dll'
data = open(path, 'rb').read()
pe = struct.unpack_from('<I', data, 0x3C)[0]
nsec = struct.unpack_from('<H', data, pe + 6)[0]
opt_size = struct.unpack_from('<H', data, pe + 20)[0]
sec_off = pe + 24 + opt_size
secs = []
for i in range(nsec):
    o = sec_off + i * 40
    name = data[o:o+8].rstrip(b'\0').decode('latin1')
    vsize, va, raw_size, raw_ptr = struct.unpack_from('<IIII', data, o + 8)
    secs.append((name, va, vsize, raw_ptr, raw_size))
    print('SEC', name, hex(va), hex(vsize), hex(raw_ptr), hex(raw_size))

def rva2off(rva):
    for name, va, vsize, raw_ptr, raw_size in secs:
        if va <= rva < va + max(vsize, raw_size):
            return raw_ptr + (rva - va)
    return None

md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
targets = {
    'CLegacyRenderTarget::RenderAndPresent': 0xCF9E0,
    'CLegacyRenderTarget::PresentNeeded': 0xCECD8,
    'CLegacyRenderTarget::Render': 0x13B5C0,
    'CComposition::ProcessComposition': 0xAA7A0,
    'CComposition::PostRender': 0x111C3C,
}
want = sys.argv[1:] or list(targets)
for name in want:
    rva = targets[name]
    off = rva2off(rva)
    print('=====', name, hex(rva), 'off', hex(off) if off else None)
    if off is None: continue
    code = data[off:off+0x600]
    n = 0
    for ins in md.disasm(code, rva):
        line = '%08X  %-8s %s' % (ins.address, ins.mnemonic, ins.op_str)
        print(line)
        n += 1
        if ins.mnemonic in ('ret', 'int3') and n > 4:
            if data[off+n:off+n+1] == b'\xCC' or True:
                # 一段 ret 后继续看一点，最多到 0x180 再停
                if ins.address - rva > 0x180: break
        if n > 260: break
