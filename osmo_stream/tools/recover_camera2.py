"""Try a few harmless DUML recovery commands to bring the camera's network back."""
import socket
import subprocess
import sys
import time
sys.path.insert(0, r'C:\Users\Atri\Desktop\osmo\osmo_stream')
import duml

HOST, PORT = '192.168.1.2', 5678


def ping():
    r = subprocess.run(['ping', '-n', '1', '-w', '400', '-S', '192.168.1.20', '192.168.1.3'],
                       capture_output=True, text=True, errors='replace')
    return 'TTL=' in r.stdout


s = socket.create_connection((HOST, PORT), timeout=4, source_address=('192.168.1.20', 0))
print('online before:', ping())

seq = 1


def send(dst, cs, cmd, data=b''):
    global seq
    s.sendall(duml.build(0x02, dst, cs, cmd, data, seq=seq))
    seq += 1


attempts = [
    ('reboot dm368 0x08', lambda: send(0x08, 0x00, 0x0B)),
    ('wifiUSB state 1', lambda: send(0x08, 0x00, 0x50, b'\x01')),
    ('wifiUSB state 0', lambda: send(0x08, 0x00, 0x50, b'\x00')),
    ('camera reboot 0x01', lambda: send(0x01, 0x00, 0x0B)),
]

for label, fn in attempts:
    if ping():
        print('online already')
        break
    print('try', label)
    fn()
    for _ in range(8):
        time.sleep(1.5)
        if ping():
            print('camera back after', label)
            s.close()
            raise SystemExit(0)
    print('  no luck')

s.close()
print('still offline; online=', ping())
