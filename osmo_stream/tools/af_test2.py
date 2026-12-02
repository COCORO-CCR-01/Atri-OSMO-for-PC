"""Verify AF: does a focus trigger change sharpness?"""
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
bus = socket.create_connection((HOST, PORT), timeout=4, source_address=(LOCAL, 0))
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


def sharp(sec=1.0, gain=4.0):
    vals = []
    end = time.time() + sec
    while time.time() < end:
        try:
            f = q.get(timeout=0.1)
        except queue.Empty:
            continue
        g = cv2.cvtColor(f, cv2.COLOR_BGR2GRAY)
        g = cv2.convertScaleAbs(g, alpha=gain)
        vals.append(cv2.Laplacian(g, cv2.CV_64F).var())
    return (min(vals), max(vals), sum(vals) / len(vals)) if vals else (0, 0, 0)


send(0x10, bytes([1]))
send(0x1E, bytes([3]))
send(0x26, struct.pack('<H', 170))   # f/1.7
send(0x2A, bytes([8]))               # ISO 3200
send(0x24, bytes([1]))               # AF
time.sleep(2.0)
print('baseline sharpness min/max/avg %.1f/%.1f/%.1f' % sharp(1.5))

for label, cmd, payload in [('af vkey 0x03', 0x05, bytes([3])),
                            ('focus region', 0x30, bytes([50, 50, 0, 0])),
                            ('af vkey 0x03 again', 0x05, bytes([3])),
                            ('mf then af', 0x24, bytes([0]))]:
    send(cmd, payload)
    time.sleep(0.3)
    lo, hi, avg = sharp(2.5)
    print('%-18s min %.1f max %.1f avg %.1f' % (label, lo, hi, avg))
    if label == 'mf then af':
        send(0x24, bytes([1]))

d.stop()
rx.stop()
bus.close()
