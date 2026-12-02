"""DUML (DJI Universal Message Layer) packet codec for the Osmo camera.

The camera speaks DUML over TCP port 2001.  CRC tables and the packet layout
were taken from the camera's own ``/opt/dji/lib/libcommon.so`` (``CalCrc8``,
``CalCrc16``, ``DjiCrc8Table``, ``wCRC_Table``) so the checksums match the
firmware exactly.

Wire format (little endian)::

    0x55 | len[9:0] | ver | crc8 | src | dst | seq | flags | cmdset | cmdid | data... | crc16

* ``len``   : total packet length in bytes
* ``ver``   : 1, encoded as bit 2 of the third byte (``(len >> 8) | 0x04``)
* ``crc8``  : CRC8(init=0x77) over the first three bytes
* ``crc16`` : CRC16(init=0x3692) over everything except the trailing CRC
"""

import struct

# DjiCrc8Table from libcommon.so
_CRC8_TABLE_HEX = (
    "005ebce2613fdd83c29c7e20a3fd1f419dc3217ffca2401e5f01e3bd3e6082dc"
    "237d9fc1421cfea0e1bf5d0380de3c62bee0025cdf81633d7c22c09e1d43a1ff"
    "4618faa427799bc584da3866e5bb5907db856739bae406581947a5fb7826c49a"
    "653bd987045ab8e6a7f91b45c6987a24f8a6441a99c7257b3a6486d85b05e7b9"
    "8cd2306eedb3510f4e10f2ac2f7193cd114fadf3702ecc92d38d6f31b2ec0e50"
    "aff1134dce90722c6d33d18f0c52b0ee326c8ed0530defb1f0ae4c1291cf2d73"
    "ca947628abf517490856b4ea6937d58b5709ebb536688ad495cb2977f4aa4816"
    "e9b7550b88d6346a2b7597c94a14f6a8742ac896154ba9f7b6e80a54d7896b35"
)

# wCRC_Table from libcommon.so (256 x uint16, little endian)
_CRC16_TABLE_HEX = (
    "0000891112239b322446ad573665bf74488cc19d5aafd3be6ccae5db7ee9f7f8"
    "8110080193331a22a5562c47b7753e64c99c408ddbbf52aeedda64cbfff976e8"
    "02218b30100299132667af763444bd554aadc3bc588ed19f6eebe7fa7cc8f5d9"
    "83310a2091121803a7772e66b5543c45cbbd42acd99e508feffb66eafdd874c9"
    "04428d5316619f702004a9153227bb364ccec5df5eedd7fc6888e1997aabf3ba"
    "85520c4397711e60a1142805b3373a26cdde44cfdffd56ece9986089fbbb72aa"
    "06638f7214409d512225ab343006b9174eefc7fe5cccd5dd6aa9e3b8788af19b"
    "87730e6295501c41a3352a24b1163807cfff46eedddc54cdebb962a8f99a708b"
    "088481951aa793b62cc2a5d33ee1b7f04008c919522bdb3a644eed5f766dff7c"
    "899400859bb712a6add224c3bff136e0c1184809d33b5a2ae55e6c4ff77d7e6c"
    "0aa583b4188691972ee3a7f23cc0b5d14229cb38500ad91b666fef7e744cfd5d"
    "8bb502a499961087aff326e2bdd034c1c3394a28d11a580be77f6e6ef55c7c4d"
    "0cc685d71ee597f42880a1913aa3b3b2444acd5b5669df78600ce91d722ffb3e"
    "8dd604c79ff516e4a9902081bbb332a2c55a4c4bd7795e68e11c680df33f7a2e"
    "0ee787f61cc495d52aa1a3b03882b193466bcf7a5448dd59622deb3c700ef91f"
    "8ff706e69dd414c5abb122a0b9923083c77b4e6ad5585c49e33d6a2cf11e780f"
)

CRC8_TABLE = bytes.fromhex("".join(_CRC8_TABLE_HEX.split()))
CRC16_TABLE = list(struct.unpack("<256H", bytes.fromhex("".join(_CRC16_TABLE_HEX.split()))))


def crc8(init_crc, data):
    c = init_crc
    for b in data:
        c = CRC8_TABLE[(b ^ c) & 0xff]
    return c


def crc16(init_crc, data):
    c = init_crc
    for b in data:
        c = ((c >> 8) ^ CRC16_TABLE[(c ^ b) & 0xff]) & 0xFFFF
    return c


def build(src, dst, cmdset, cmdid, data=b"", seq=0, flags=0x00):
    """Build one DUML request packet."""
    payload = bytes([src, dst]) + struct.pack("<H", seq) + bytes([flags, cmdset, cmdid]) + bytes(data)
    total = 6 + len(payload)          # 4 byte header + payload + 2 byte crc16
    buf = bytearray(total)
    buf[0] = 0x55
    buf[1] = total & 0xFF
    buf[2] = ((total >> 8) & 0x03) | 0x04
    buf[3] = crc8(0x77, buf[0:3])
    buf[4:4 + len(payload)] = payload
    crc = crc16(0x3692, buf[0:total - 2])
    buf[total - 2:total] = struct.pack("<H", crc)
    return bytes(buf)


def parse(buf):
    """Parse a DUML packet, returns a dict or None."""
    if len(buf) < 13 or buf[0] != 0x55:
        return None
    total = buf[1] | ((buf[2] & 0x03) << 8)
    if total > len(buf):
        return None
    return {
        "len": total,
        "src": buf[4],
        "dst": buf[5],
        "seq": struct.unpack("<H", buf[6:8])[0],
        "flags": buf[8],
        "cmdset": buf[9],
        "cmdid": buf[10],
        "data": bytes(buf[11:total - 2]),
        "crc": bytes(buf[total - 2:total]).hex(),
    }
