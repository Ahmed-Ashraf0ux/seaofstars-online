"""Builds a 1.44 MB FAT12 floppy image containing autounattend.xml (Windows Setup scans floppies).

usage: python make-floppy.py <autounattend.xml> <out.vfd>
"""
import struct
import sys

SECTOR = 512
SPT = 18
HEADS = 2
TOTAL = 2880
RESERVED = 1
FATS = 2
FAT_SECTORS = 9
ROOT_SECTORS = 14
ROOT_ENTRIES = ROOT_SECTORS * SECTOR // 32
ROOT_START = RESERVED + FATS * FAT_SECTORS
DATA_START = ROOT_START + ROOT_SECTORS


def set_fat12(fat: bytearray, cluster: int, value: int) -> None:
    offset = (cluster * 3) // 2
    if cluster % 2 == 0:
        fat[offset] = value & 0xFF
        fat[offset + 1] = (fat[offset + 1] & 0xF0) | ((value >> 8) & 0x0F)
    else:
        fat[offset] = (fat[offset] & 0x0F) | ((value << 4) & 0xF0)
        fat[offset + 1] = (value >> 4) & 0xFF


def build(xml_bytes: bytes) -> bytearray:
    image = bytearray(TOTAL * SECTOR)

    bs = bytearray(SECTOR)
    bs[0:3] = b"\xEB\x3C\x90"
    bs[3:11] = b"MSWIN4.1"
    struct.pack_into("<H", bs, 11, SECTOR)
    bs[13] = 1
    struct.pack_into("<H", bs, 14, RESERVED)
    bs[16] = FATS
    struct.pack_into("<H", bs, 17, ROOT_ENTRIES)
    struct.pack_into("<H", bs, 19, TOTAL)
    bs[21] = 0xF0
    struct.pack_into("<H", bs, 22, FAT_SECTORS)
    struct.pack_into("<H", bs, 24, SPT)
    struct.pack_into("<H", bs, 26, HEADS)
    bs[38] = 0x29
    struct.pack_into("<I", bs, 39, 0x12345678)
    bs[43:54] = b"ANSWER     "
    bs[54:62] = b"FAT12   "
    bs[510] = 0x55
    bs[511] = 0xAA
    image[0:SECTOR] = bs

    clusters = max(1, (len(xml_bytes) + SECTOR - 1) // SECTOR)
    if clusters + 2 > 2847:
        raise ValueError("answer file too large for a floppy")

    fat = bytearray(FAT_SECTORS * SECTOR)
    set_fat12(fat, 0, 0xFF0)
    set_fat12(fat, 1, 0xFFF)
    for i in range(clusters):
        current = 2 + i
        set_fat12(fat, current, 0xFFF if i == clusters - 1 else current + 1)

    for index in range(FATS):
        start = (RESERVED + index * FAT_SECTORS) * SECTOR
        image[start:start + len(fat)] = fat

    root = ROOT_START * SECTOR
    entry = bytearray(32)
    entry[0:11] = b"AUTOUNATXML"
    entry[11] = 0x20
    struct.pack_into("<H", entry, 26, 2)
    struct.pack_into("<I", entry, 28, len(xml_bytes))
    image[root:root + 32] = entry

    data_start = DATA_START * SECTOR
    image[data_start:data_start + len(xml_bytes)] = xml_bytes
    return image


def self_check(image: bytearray, xml_bytes: bytes) -> None:
    root = ROOT_START * SECTOR
    entry = image[root:root + 32]
    assert entry[0:11] == b"AUTOUNATXML", "root entry name"
    size = struct.unpack_from("<I", entry, 28)[0]
    first = struct.unpack_from("<H", entry, 26)[0]
    assert size == len(xml_bytes), "size mismatch"
    assert first == 2, "first cluster"
    fat = image[RESERVED * SECTOR:(RESERVED + FAT_SECTORS) * SECTOR]

    def next_cluster(cluster: int) -> int:
        offset = (cluster * 3) // 2
        if cluster % 2 == 0:
            return fat[offset] | ((fat[offset + 1] & 0x0F) << 8)
        return (fat[offset] >> 4) | (fat[offset + 1] << 4)

    chain = [first]
    while True:
        nxt = next_cluster(chain[-1])
        if nxt == 0xFFF:
            break
        assert 2 <= nxt < 2848, f"bad FAT link {nxt:#x}"
        chain.append(nxt)
        assert len(chain) < 1000, "FAT loop"

    data = bytearray()
    for cluster in chain:
        offset = (DATA_START + (cluster - 2)) * SECTOR
        data += image[offset:offset + SECTOR]
    assert len(data) >= size, "chain shorter than the file"
    assert bytes(data[:size]) == xml_bytes, "payload mismatch"


def main() -> int:
    if len(sys.argv) != 3:
        print(__doc__)
        return 2
    with open(sys.argv[1], "rb") as source:
        xml = source.read()
    image = build(xml)
    self_check(image, xml)
    with open(sys.argv[2], "wb") as out:
        out.write(image)
    print(f"wrote {sys.argv[2]} ({len(xml)} byte answer file, self-check ok)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
