"""Dump the 0x80/0x81/0x82/0x87 pushes with byte indices."""
import socket
import sys
import time
import threading

sys.path.insert(0, r'C:\Users\Atri\Desktop\osmo\osmo_stream')
import duml

HOST, PORT, CAM = '192.168.1.2', 5678, 0x01
LOCAL = '192.168.1.20'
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
                    pushes[p['cmdid']] = p['data']


threading.Thread(target=reader, daemon=True).start()
time.sleep(2.0)
with lock:
    snap = dict(pushes)

for cmd in sorted(snap):
    data = snap[cmd]
    print('0x%02x  len=%d' % (cmd, len(data)))
    for i in range(0, len(data), 16):
        chunk = data[i:i + 16]
        print('  %3d: %s' % (i, ' '.join('%02x' % b for b in chunk)))
bus.close()
