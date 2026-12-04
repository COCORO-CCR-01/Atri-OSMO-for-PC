"""Osmo Pro regression, not a command scanner. Default: passive/read-only.
Use --reversible to test a small allowlist of settings and restore after each.
Only run with other camera clients closed. Does not capture images or format media.
"""
import argparse
import json
import re
import socket
import time
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import duml

READ = {0x11: 'work mode', 0x19: 'video format', 0x1f: 'exposure mode',
        0x23: 'metering', 0x25: 'focus mode', 0x27: 'aperture', 0x29: 'shutter',
        0x2b: 'ISO', 0x2d: 'white balance', 0x2f: 'EV', 0x31: 'focus point',
        0x69: 'AE lock', 0x70: 'system state', 0x71: 'microSD',
        0x33: 'metering area', 0x4d: 'video output', 0x4f: 'quick playback',
        0x5f: 'AEB parameters', 0x63: 'video subtitles', 0x6b: 'photo capture mode',
        0x99: 'lens shot info', 0x9c: 'video contrast enhance', 0xa0: 'audio parameters',
        0xac: 'video encoder', 0xba: 'image rotation', 0xf9: 'infinity focus',
        0x06: 'USB state', 0x13: 'image size', 0x9e: 'white balance area',
        0xae: 'temporal noise reduction', 0xb2: 'record fan', 0xb7: 'forearm LED',
        0xc5: 'tap zoom', 0xc9: 'defog'}

class Session:
    def __init__(self, sock):
        self.sock = sock
        self.buf = bytearray()
        self.pushes = {}
        self.counts = {}
        self.seq = 0x4600
        self.replies = {}

    def pump(self, seconds):
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            try:
                raw = self.sock.recv(8192)
            except TimeoutError:
                continue
            if not raw:
                raise ConnectionError('Osmo closed the control connection')
            self.buf.extend(raw)
            while len(self.buf) >= 4:
                n = self.buf[1] | ((self.buf[2] & 3) << 8)
                if self.buf[0] != 0x55 or n < 13 or self.buf[3] != duml.crc8(0x77, self.buf[:3]):
                    del self.buf[0]
                    continue
                if len(self.buf) < n:
                    break
                frame = bytes(self.buf[:n]); del self.buf[:n]
                if duml.crc16(0x3692, frame[:-2]) != int.from_bytes(frame[-2:], 'little'):
                    continue
                p = duml.parse(frame)
                key = (p['src'], p['cmdset'], p['cmdid'])
                if p['flags'] & 0x80 and p['dst'] == 2:
                    self.replies[key + (p['seq'],)] = p['data'].hex()
                elif not p['flags'] & 0x80:
                    self.counts[key] = self.counts.get(key, 0) + 1
                    self.pushes[key] = p['data']

    def call(self, cmd, payload=b'', seconds=.45):
        seq = self.seq; self.seq += 1
        self.sock.sendall(duml.build(2, 1, 2, cmd, payload, seq=seq, flags=0x40))
        self.pump(seconds)
        return self.replies.get((1, 2, cmd, seq))

    def shot(self, start, size):
        return self.pushes.get((1, 2, 0x81), b'')[start:start+size]


def run(s, report, reversible):
    s.pump(1.5)
    report['baseline'] = {f'{a:02X}/{b:02X}/{c:02X}': {'length': len(v), 'count': s.counts[a,b,c], 'hex': v.hex()}
                          for (a,b,c), v in sorted(s.pushes.items()) if a in (1,4) and b in (2,4)}
    storage = s.pushes.get((1,2,0x80), b'')
    if len(storage) < 5 or not s.shot(20,1):
        raise RuntimeError('No matching camera telemetry; check Wi-Fi and close other clients')
    word = int.from_bytes(storage[:4], 'little')
    report['storage'] = {'inserted': bool(word & 0x200), 'status': (word >> 10) & 15, 'work_mode': storage[4]}
    report['reads'] = []
    for cmd, name in READ.items():
        payload = b'\x00' if cmd == 0x71 else b''
        ack = s.call(cmd, payload)
        report['reads'].append({'cmd': f'02/{cmd:02X}', 'name': name, 'payload': payload.hex(), 'reply': ack})
    if not reversible:
        return
    report['writes'] = []
    # Only use settings with a baseline from a well-defined push. Single request per transition.
    def test(cmd, name, start, baseline, target, encode=lambda x:x, compare=None, actual=None):
        compare = compare or (lambda a,b: a == b)
        row = {'cmd': f'02/{cmd:02X}', 'name': name, 'before': baseline.hex(), 'target': target.hex(), 'tx': encode(target).hex()}
        report['writes'].append(row)
        if actual: row['actual_before'] = s.shot(*actual).hex()
        try:
            row['reply'] = s.call(cmd, encode(target), .95)
            after = s.shot(start, len(baseline))
            row['after'] = after.hex()
            if actual: row['actual_after'] = s.shot(*actual).hex()
            row['verified'] = compare(after, target) and not compare(after, baseline)
            if name == 'aperture request' and actual:
                row['verified'] = row['actual_after'] == row['target'] and row['actual_after'] != row['actual_before']
        finally:
            row['restore_reply'] = s.call(cmd, encode(baseline), 1.8)
            row['after_restore'] = s.shot(start, len(baseline)).hex()
            row['restored'] = compare(bytes.fromhex(row['after_restore']), baseline)
        if not row['restored']:
            raise RuntimeError(f'{name}: restore not confirmed, stopped')
        return row['verified']

    # A change in requested parameters is checked separately from applied exposure fields.
    mode = s.shot(20,1)
    if mode and mode[0] <= 4:
        row = {'cmd':'02/1E', 'name':'manual exposure mode', 'before':mode.hex(), 'tx':'0400'}
        report['writes'].append(row)
        try:
            row['reply'] = s.call(0x1e, b'\x04\x00', .95)
            row['after'] = s.shot(20,1).hex()
            row['verified'] = row['after'] == '04'
            if row['verified']:
                iso = s.shot(5,1)
                if iso and iso[0] in range(0,9):
                    test(0x2a, 'ISO', 5, iso, bytes([5 if iso[0] != 5 else 6]), actual=(43,4))
                sh = s.shot(2,3)
                if len(sh) == 3 and (sh == b'\x00'*3 or int.from_bytes(sh[:2],'little') & 0x7fff):
                    target = bytes.fromhex('648000' if sh.hex() != '648000' else '328000')
                    test(0x28, 'shutter', 2, sh, target, lambda x: (b'\x00' if x==b'\x00'*3 else b'\x01')+x, actual=(40,3))
                ap = s.shot(0,2)
                if 170 <= int.from_bytes(ap,'little') <= 1600:
                    target = (400 if ap != b'\x90\x01' else 560).to_bytes(2,'little')
                    test(0x26, 'aperture request', 0, ap, target, lambda x:x+b'\x00\x00', actual=(38,2))
        finally:
            row['restore_reply'] = s.call(0x1e, mode+b'\x00', .95)
            row['restored'] = s.shot(20,1)==mode
        if not row['restored']:
            raise RuntimeError('Exposure mode restoration not confirmed')
    fmt = s.shot(13,5)
    if len(fmt)==5 and fmt[0] in (4,10,16):
        test(0x18, 'internal recording format', 13, fmt, bytes([10 if fmt[0]!=10 else 16])+fmt[1:])
    ae = s.shot(56,1)
    if ae in (b'\x00',b'\x01'):
        test(0x68, 'AE lock', 56, ae, bytes([1-ae[0]]))
    wb = s.shot(23,2)
    if len(wb)==2 and wb[0] in (0,1,2,3,4):
        test(0x2c, 'white balance preset', 23, wb, bytes([1 if wb[0]==0 else 0, wb[1]]),
             compare=lambda a,b: a[:1]==b[:1])
    meter = s.shot(22,1)
    if meter in (b'\x00',b'\x01',b'\x02'):
        test(0x22, 'metering mode', 22, meter, b'\x01' if meter!=b'\x01' else b'\x02')
    for cmd, name, offset in ((0x38, 'sharpness', 27), (0x3a, 'contrast', 28), (0x3c, 'saturation', 29)):
        before = s.shot(offset, 1)
        if before and before[0] <= 6:
            test(cmd, name, offset, before, bytes([before[0] + (1 if before[0] < 6 else -1)]))


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--bind', required=True, help='PC IPv4 on the Osmo Wi-Fi')
    p.add_argument('--reversible', action='store_true')
    p.add_argument('--out', type=Path, required=True)
    args = p.parse_args()
    report = {'reversible': args.reversible}
    try:
        with socket.create_connection(('192.168.1.2',5678),3,source_address=(args.bind,0)) as sock:
            sock.settimeout(.15)
            run(Session(sock), report, args.reversible)
    except (OSError, RuntimeError) as exc:
        report['error'] = str(exc)
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(report,indent=2)+'\n', encoding='utf-8')
    print(json.dumps({k:v for k,v in report.items() if k!='baseline'},indent=2))
    return int('error' in report)

if __name__ == '__main__':
    sys.exit(main())
