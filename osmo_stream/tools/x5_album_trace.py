"""Summarize a local PCAP of Osmo traffic, without displaying or extracting photos."""
import argparse
from collections import Counter, defaultdict
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import duml
from scapy.all import PcapReader, TCP, UDP, IP

TARGETS = {"192.168.1.2", "192.168.1.3"}


def tcp_runs(parts):
    """Flatten ordered TCP payloads, ignoring overlap and preserving gaps."""
    run = bytearray()
    end = None
    for seq, data in sorted(parts, key=lambda x: x[0]):
        if end is None or seq > end:
            if run:
                yield bytes(run)
            run.clear()
            end = seq
        overlap = end - seq
        if overlap < len(data):
            run.extend(data[overlap:])
            end = seq + len(data)
    if run:
        yield bytes(run)


def duml_frames(buf):
    i = 0
    while (pos := buf.find(b"\x55", i)) != -1 and pos + 4 <= len(buf):
        i = pos + 1
        length = buf[pos + 1] | ((buf[pos + 2] & 3) << 8)
        if length < 13 or pos + length > len(buf) or duml.crc8(0x77, buf[pos:pos + 3]) != buf[pos + 3]:
            continue
        frame = buf[pos:pos + length]
        if duml.crc16(0x3692, frame[:-2]) != int.from_bytes(frame[-2:], "little"):
            continue
        yield duml.parse(frame)
        i = pos + length


def summarize(pcap):
    flows = Counter()
    segments = defaultdict(list)
    commands = Counter()
    album = Counter()
    with PcapReader(str(pcap)) as reader:
        for p in reader:
            if IP not in p or not ({p[IP].src, p[IP].dst} & TARGETS):
                continue
            ip = p[IP]
            t = p[TCP] if TCP in p else p[UDP] if UDP in p else None
            if t is None:
                continue
            key = (t.name, ip.src, t.sport, ip.dst, t.dport)
            data = bytes(t.payload)
            flows[key] += len(data)
            if TCP in p and data:
                segments[key].append((t.seq, data))
    for flow, parts in segments.items():
        for buf in tcp_runs(parts):
            for frame in duml_frames(buf):
                if not frame:
                    continue
                cmd = frame['cmdset'], frame['cmdid']
                commands[cmd] += 1
                data = frame['data']
                if cmd[0] == 0 and cmd[1] in (0x26, 0x27) and len(data) >= 10:
                    album[(cmd[1], data[1] >> 5, data[1] & 31, len(data))] += 1
    for (proto, src, sport, dst, dport), size in flows.most_common():
        print(f"{proto} {src}:{sport} -> {dst}:{dport}: {size} observed payload bytes")
    for (cs, cid), count in sorted(commands.items()):
        print(f"DUML {cs:02X}/{cid:02X} x{count}")
    for (cmd, kind, subtype, size), count in sorted(album.items()):
        print(f"Album 00/{cmd:02X} id={kind} type={subtype} len={size} x{count}")
    if not flows:
        print("No traffic to either Osmo endpoint")


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("pcap", type=Path)
    summarize(cli.parse_args().pcap)
