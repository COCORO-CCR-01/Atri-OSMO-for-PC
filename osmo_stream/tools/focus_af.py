"""Good exposure at f/2.8, then AF tests (region + trigger) with sharpness."""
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


def stats(sec=1.0):
    lum, shp = [], []
    end = time.time() + sec
    while time.time() < end:
        try:
            f = q.get(timeout=0.1)
        except queue.Empty:
            continue
        g = cv2.cvtColor(f, cv2.COLOR_BGR2GRAY)
        lum.append(g.mean())
        shp.append(cv2.Laplacian(g, cv2.CV_64F).var())
    return (sum(lum) / len(lum) if lum else float('nan'),
            sum(shp) / len(shp) if shp else float('nan'))


send(0x10, bytes([1]))
send(0x1E, bytes([3]))                       # M
send(0x26, struct.pack('<H', 28))            # f/2.8
send(0x2A, bytes([8]))                       # ISO 3200
send(0x28, bytes([11]))                      # slow shutter
ctl.set_bitrate(2999998)
time.sleep(1.6)
print('exposure check luma/sharpness: %.1f / %.1f' % stats(1.2))

send(0x24, bytes([1]))                       # AF
time.sleep(1.0)
print('AF mode, sharpness %.1f' % stats(1.0)[1])

for label, cmd, data in [('region center', 0x30, bytes([50, 50, 0, 0])),
                         ('vkey 0x03', 0x05, bytes([3])),
                         ('vkey 0x04', 0x05, bytes([4])),
                         ('vkey 0x02', 0x05, bytes([2]))]:
    send(cmd, data)
    t0 = time.time()
    vals = []
    while time.time() - t0 < 3.0:
        try:
            f = q.get(timeout=0.1)
        except queue.Empty:
            continue
        g = cv2.cvtColor(f, cv2.COLOR_BGR2GRAY)
        vals.append(cv2.Laplacian(g, cv2.CV_64F).var())
    if vals:
        print('%-14s sharpness min %.1f max %.1f avg %.1f' % (label, min(vals), max(vals), sum(vals) / len(vals)))
    time.sleep(0.5)

try:
    frm = q.get(timeout=1.0)
    cv2.imwrite(r'C:\Users\Atri\Desktop\osmo\scene_focus.png', frm)
except Exception:
    pass
d.stop()
rx.stop()
bus.close()
