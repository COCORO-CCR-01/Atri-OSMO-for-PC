import socket, sys, time, collections
sys.path.insert(0, r'C:\Users\Atri\Desktop\osmo\osmo_stream')
import duml

HOST, PORT = '192.168.1.2', 5678

try:
    s = socket.create_connection((HOST, PORT), timeout=4)
    print('connected')
except OSError as exc:
    print('connect failed:', exc)
    raise SystemExit(1)

s.settimeout(0.3)
buf = bytearray()
counts = collections.Counter()
att = {}


def pump(sec):
    end = time.time() + sec
    while time.time() < end:
        try:
            d = s.recv(65536)
        except socket.timeout:
            continue
        except OSError as exc:
            print('recv error', exc)
            return 0
        if not d:
            return 0
        buf.extend(d)
    n = 0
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
        if not p:
            continue
        n += 1
        counts[(p['src'], p['cmdset'], p['cmdid'])] += 1
        if p['src'] == 0x04 and p['cmdid'] == 0x05 and len(p['data']) >= 6:
            import struct
            att['pitch'], att['roll'], att['yaw'] = struct.unpack('<hhh', p['data'][:6])
    if pos:
        del buf[:pos]
    return n


print('idle packets in 2s:', pump(2.0), 'attitude:', att)
s.sendall(duml.build(0x02, 0x04, 0x04, 0x0D, bytes([0xB5, 0x2A])))
print('resume sent, packets in 2s:', pump(2.0), 'attitude:', att)
print('top packets:')
for k, v in counts.most_common(10):
    print('   src=0x%02x set=0x%02x cmd=0x%02x x%d' % (k[0], k[1], k[2], v))

# try a small gimbal move
s.sendall(duml.build(0x02, 0x04, 0x04, 0x0A, __import__('struct').pack('<hhhhBB', 0, 0, 100, 0, 1, 0)))
print('move sent, packets in 2s:', pump(2.0), 'attitude:', att)
s.close()
