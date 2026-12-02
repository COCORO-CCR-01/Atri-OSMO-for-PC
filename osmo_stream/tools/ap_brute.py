"""Brute-force aperture payload forms with fixed ISO/shutter in M mode."""
import socket
import struct
import sys
import time
import queue

sys.path.insert(0, r'C:\Users\Atri\Desktop\osmo\osmo_stream')
import cv2
import av
from osmo_view import CameraControl, UdtReceiver, Decoder, pick_local_ip, mac_for_ip
import duml

av.logging.set_level(av.logging.PANIC)

HOST, PORT, CAM = '192.168.1.2', 5678, 0x01
LOCAL = pick_local_ip('192.168.1.3')
print('local', LOCAL)
bus = socket.create_connection((HOST, PORT), timeout=5, source_address=(LOCAL, 0))
bus.settimeout(0.2)
seq = 1


def send(cmd, data=b''):
    global seq
    bus.sendall(duml.build(0x02, CAM, 0x02, cmd, data, seq=seq))
    seq += 1


ctl = CameraControl('192.168.1.3', source_ip=LOCAL)
ctl.set_remote_mac(mac_for_ip(LOCAL))
rx = UdtReceiver(r'C:\Users\Atri\Desktop\osmo\osmo_stream\bin\udt_cam.exe',
                 '192.168.1.3', 9000, bind_ip=LOCAL)
rx.start()
print('udt', rx.wait_connected(6))
q = queue.Queue(maxsize=4)
d = Decoder(rx.sock, q, None)
d.start()
for v in (2999999, 3000000):
    ctl.set_bitrate(v)
    time.sleep(1.2)
    if d.frames_decoded:
        break


def luma(sec=0.9):
    vals = []
    end = time.time() + sec
    while time.time() < end:
        try:
            f = q.get(timeout=0.1)
        except queue.Empty:
            continue
        vals.append(cv2.cvtColor(f, cv2.COLOR_BGR2GRAY).mean())
    return sum(vals) / len(vals) if vals else float('nan')


send(0x10, bytes([1]))
send(0x1E, bytes([1]))                        # M
send(0x2A, bytes([3]))                        # ISO 100
send(0x28, bytes([0x01, 0x64, 0x80, 0x00]))   # 1/100
time.sleep(1.5)
print('baseline', round(luma(), 1))

variants = [
    ('4B 00 lo hi 00', lambda v: bytes([0x00, v & 0xFF, (v >> 8) & 0xFF, 0x00])),
    ('4B 00 hi lo 00', lambda v: bytes([0x00, (v >> 8) & 0xFF, v & 0xFF, 0x00])),
    ('4B LE u32', lambda v: struct.pack('<I', v)),
    ('4B BE u32', lambda v: struct.pack('>I', v)),
    ('4B 01 lo hi 00', lambda v: bytes([0x01, v & 0xFF, (v >> 8) & 0xFF, 0x00])),
    ('2B BE', lambda v: bytes([(v >> 8) & 0xFF, v & 0xFF])),
]

for label, fn in variants:
    send(0x26, fn(280))     # f/2.8
    time.sleep(1.4)
    a = luma()
    send(0x26, fn(1600))    # f/16
    time.sleep(1.4)
    b = luma()
    print('%-16s f/2.8 %6.1f   f/16 %6.1f   ratio %5.2f' % (label, a, b, (a / b) if b else 0))

d.stop()
rx.stop()
bus.close()
