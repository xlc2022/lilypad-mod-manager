"""Generate minimal PE32+ resource fixtures; no game code or files are included."""
from pathlib import Path
from struct import pack, pack_into


def image(patch, file_revision):
    pe = bytearray(0x400)
    pe[:2] = b"MZ"
    pack_into("<I", pe, 0x3C, 0x80)
    pe[0x80:0x84] = b"PE\0\0"
    pack_into("<HHIIIHH", pe, 0x84, 0x8664, 1, 0, 0, 0, 0xF0, 0x22)
    opt = 0x98
    pack_into("<H", pe, opt, 0x20B)
    pack_into("<QII", pe, opt + 24, 0x140000000, 0x1000, 0x200)
    pack_into("<II", pe, opt + 56, 0x2000, 0x200)
    pack_into("<I", pe, opt + 108, 16)
    pack_into("<II", pe, opt + 112 + 2 * 8, 0x1000, 0x200)
    pack_into("<8sIIIIIIHHI", pe, opt + 0xF0, b".rsrc", 0x200, 0x1000, 0x200,
              0x200, 0, 0, 0, 0, 0x40000040)

    # RT_VERSION / 1 / en-US, followed by the fixed PE version info.
    for offset, key, next_entry in [(0, 16, 0x80000018), (24, 1, 0x80000030), (48, 1033, 72)]:
        pack_into("<HHII", pe, 0x200 + offset + 12, 0, 1, key, next_entry)
    version = pack("<HHH", 92, 52, 0) + "VS_VERSION_INFO\0".encode("utf-16le") + b"\0\0"
    version += pack("<13I", 0xFEEF04BD, 0x10000, 3 << 16, (88 << 16) | file_revision,
                    (2 << 16) | 5, patch << 16, 0x3F, 0, 0x40004, 1, 0, 0, 0)
    pack_into("<IIII", pe, 0x248, 0x1060, len(version), 0, 0)
    pe[0x260:0x260 + len(version)] = version
    return pe


for name, patch, revision in [("pe_product_version_250.bin", 0, 46235), ("pe_product_version_251.bin", 1, 65183)]:
    Path(__file__).with_name(name).write_bytes(image(patch, revision))
