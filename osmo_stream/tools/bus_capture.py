"""Capture the DUML bus on the Osmo handle and enumerate packets."""
import socket, sys, time, collections
sys.path.insert(0, r'C:\Users\Atri\Desktop\osmo\osmo_stream')
import duml

HOST, PORT = '192.168.1.2', 5678
SECONDS = float(sys.argv[1]) if len(sys.argv) > 1 else 5.0

s = socket.create_connection((HOST, PORT), timeout=3)
s.settimeout(0.5)
buf = bytearray()
counts = collections.Counter()
samples = {}
t0 = time.time()
while time.time() - t0 < SECONDS:
    try:
        data = s.recv(65536)
    except socket.timeout:
        continue
    if not data:
        break
    buf.extend(data)
    pos = 0
    while True:
        i = buf.find(b'\x55', pos)
        if i < 0:
            break
        if i + 4 > len(buf):
            break
        ln = buf[i + 1] | ((buf[i + 2] & 3) << 8)
        if ln < 13 or i + ln > len(buf):
            break
        p = duml.parse(bytes(buf[i:i + ln]))
        pos = i + ln
        if not p:
            continue
        key = (p['src'], p['dst'], p['cmdset'], p['cmdid'])
        counts[key] += 1
        if key not in samples:
            samples[key] = p['data']
    if pos:
        del buf[:pos]
s.close()

print(f'{len(counts)} unique packets in {SECONDS}s')
for key, n in counts.most_common():
    src, dst, cs, cm = key
    d = samples[key]
    print(f'src=0x{src:02x} dst=0x{dst:02x} set=0x{cs:02x} cmd=0x{cm:02x} x{n:<4} len={len(d):<3} {d[:40].hex()}')
