"""Which exposure mode actually honours the aperture command?"""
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


def luma(sec=1.0):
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
for mode, name in ((3, 'A(3)'), (1, 'M(1)'), (2, 'S(2)')):
    send(0x1E, bytes([mode]))
    send(0x2A, bytes([6]))          # ISO 800
    time.sleep(1.2)
    base = luma(0.8)
    send(0x26, struct.pack('<H', 280))   # f/2.8
    time.sleep(1.4)
    wide = luma(0.8)
    send(0x26, struct.pack('<H', 1600))  # f/16
    time.sleep(1.4)
    narrow = luma(0.8)
    print('mode %-5s base %.1f  f/2.8 %.1f  f/16 %.1f  ratio %.2f' % (
        name, base, wide, narrow, (wide / narrow) if narrow else 0))

d.stop()
rx.stop()
bus.close()
