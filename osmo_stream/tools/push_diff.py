"""Snapshot camera pushes; diff against the previous snapshot.

Usage:
  python push_diff.py save     # before inserting the card
  python push_diff.py diff     # after inserting the card
"""
import json
import socket
import sys
import time
import threading

sys.path.insert(0, r'C:\Users\Atri\Desktop\osmo\osmo_stream')
import duml

HOST, PORT, CAM = '192.168.1.2', 5678, 0x01
LOCAL = '192.168.1.20'
STORE = r'C:\Users\Atri\Desktop\osmo\osmo_stream\tools\push_snapshot.json'


def capture(sec=2.5):
    bus = socket.create_connection((HOST, PORT), timeout=4, source_address=(LOCAL, 0))
    bus.settimeout(0.2)
    pushes = {}
    lock = threading.Lock()

    def reader():
        buf = bytearray()
        while True:
            try:
                d = bus.recv(65536)
            except socket.timeout:
                continue
            except OSError:
                return
            if not d:
                return
            buf.extend(d)
            pos = 0
            while True:
                i = buf.find(b'\x55', pos)
                if i < 0:
                    break
                ln = buf[i + 1] | ((buf[i + 2] & 3) << 8) if i + 3 < len(buf) else 0
                if ln < 13 or i + ln > len(buf):
                    pos = i + 1
                    continue
                p = duml.parse(bytes(buf[i:i + ln]))
                pos = i + ln
                if p and p['src'] == CAM and p['cmdset'] == 0x02 and not (p['flags'] & 0x80):
                    with lock:
                        pushes[p['cmdid']] = p['data'].hex()

    threading.Thread(target=reader, daemon=True).start()
    time.sleep(sec)
    bus.close()
    return pushes


def main():
    mode = sys.argv[1] if len(sys.argv) > 1 else 'save'
    snap = capture()
    if mode == 'save':
        json.dump(snap, open(STORE, 'w', encoding='utf-8'), indent=1)
        print('saved', {hex(k): len(v) // 2 for k, v in snap.items()})
        return
    old = json.load(open(STORE, encoding='utf-8'))
    old = {int(k): bytes.fromhex(v) for k, v in old.items()}
    for cmd in sorted(set(old) | set(snap)):
        a = old.get(cmd, b'')
        b = bytes.fromhex(snap.get(cmd, ''))
        if a == b:
            print('0x%02x: same' % cmd)
            continue
        n = min(len(a), len(b))
        diffs = [(i, a[i], b[i]) for i in range(n) if a[i] != b[i]]
        print('0x%02x: len %d -> %d, changed bytes: %s' % (
            cmd, len(a), len(b), ', '.join('[%d]%02x->%02x' % d for d in diffs[:20])))


if __name__ == '__main__':
    main()
