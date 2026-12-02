"""Probe X5 aperture control and SD-card info over the DUML bus."""
import socket, struct, sys, time, threading, queue
sys.path.insert(0, r'C:\Users\Atri\Desktop\osmo\osmo_stream')
import cv2
import av
from osmo_view import CameraControl, UdtReceiver, Decoder
import duml

av.logging.set_level(av.logging.PANIC)

HOST, PORT = '192.168.1.2', 5678
CAM = 0x01

bus = socket.create_connection((HOST, PORT), timeout=4)
bus.settimeout(0.2)
pushes = {}
replies = []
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
            if not p or p['src'] != CAM or p['cmdset'] != 0x02:
                continue
            with lock:
                if p['flags'] & 0x80:
                    replies.append(p)
                else:
                    pushes[p['cmdid']] = p['data']


threading.Thread(target=reader, daemon=True).start()
bus.sendall(duml.build(0x02, 0x04, 0x04, 0x0D, bytes([0xB5, 0x2A])))


def cam(cmd, data=b'', seq=1):
    bus.sendall(duml.build(0x02, CAM, 0x02, cmd, data, seq=seq))


# --- SD card info -------------------------------------------------------
with lock:
    replies.clear()
cam(0x71)
time.sleep(1.2)
with lock:
    r = list(replies)
print('SD info replies:', len(r))
for p in r:
    print('   cmd=0x%02x data=%s' % (p['cmdid'], p['data'].hex()))

# --- aperture scan with video luma -------------------------------------
rx = UdtReceiver(r'C:\Users\Atri\Desktop\osmo\osmo_stream\bin\udt_cam.exe', '192.168.1.3', 9000)
rx.start()
print('udt', rx.wait_connected(6))
q = queue.Queue(maxsize=4)
d = Decoder(rx.sock, q, None)
d.start()
ctl = CameraControl('192.168.1.3')
ctl.set_remote_mac('6c:29:95:ed:54:5e')
for v in (2999999, 3000000):
    ctl.set_bitrate(v)
    time.sleep(1.0)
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


cam(0x1E, bytes([1]))   # manual
cam(0x2A, bytes([6]))   # ISO 800
cam(0x28, bytes([4]))   # 1/60
time.sleep(0.8)

before = {k: v for k, v in pushes.items()}
print('aperture scan (code -> luma, state diffs):')
for code in (17, 20, 22, 28, 35, 40, 56, 80):
    cam(0x26, bytes([code]))
    time.sleep(1.2)
    m = luma()
    with lock:
        now = dict(pushes)
    diffs = []
    for k in sorted(now):
        a, b = before.get(k, b''), now[k]
        n = min(len(a), len(b))
        ch = [(i, a[i], b[i]) for i in range(n) if a[i] != b[i]]
        if ch:
            diffs.append('0x%02x:' % k + ','.join('[%d]%02x->%02x' % c for c in ch))
    print('  code=%3d luma=%5.1f  %s' % (code, m, '; '.join(diffs)))
    before = now

cam(0x26, bytes([28]))
cam(0x1E, bytes([0]))
d.stop()
rx.stop()
bus.close()
