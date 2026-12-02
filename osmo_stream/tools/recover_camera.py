"""Try to bring the camera's network interface back: wake, then reboot."""
import subprocess
import sys
import time
sys.path.insert(0, r'C:\Users\Atri\Desktop\osmo\osmo_stream')
import duml

HOST, PORT = '192.168.1.2', 5678
CAM = 0x01


def ping(ip, src='192.168.1.20'):
    r = subprocess.run(['ping', '-n', '1', '-w', '400', '-S', src, ip],
                       capture_output=True, text=True, errors='replace')
    return 'TTL=' in r.stdout


def send(sock, dst, cmdset, cmdid, data=b''):
    sock.sendall(duml.build(0x02, dst, cmdset, cmdid, data, seq=1))


def wait_online(seconds=40):
    end = time.time() + seconds
    while time.time() < end:
        if ping('192.168.1.3'):
            return True
        time.sleep(2)
    return False


s = __import__('socket').create_connection((HOST, PORT), timeout=4,
                                          source_address=('192.168.1.20', 0))
print('bus connected, camera ping before:', ping('192.168.1.3'))

# 1) wake
for cmd in (0x47, 0x48):
    send(s, CAM, 0x00, cmd)
    time.sleep(0.4)
print('wake sent')
if wait_online(10):
    print('camera is back after wake')
    s.close()
    raise SystemExit(0)

# 2) reboot the camera
print('wake did not help, sending reboot (0x00/0x0B)')
send(s, CAM, 0x00, 0x0B)
time.sleep(1.0)
s.close()

if wait_online(60):
    print('camera came back after reboot')
else:
    print('camera still offline')
