import socket, time, sys

IAC, DONT, DO, WONT, WILL = 255, 254, 253, 252, 251

class Cam:
    def __init__(self, host='192.168.1.3', port=20, user='root', pw='123456'):
        self.s = socket.socket(); self.s.settimeout(6); self.s.connect((host, port))
        time.sleep(0.4)
        self._read()
        self.s.sendall(user.encode() + b'\r\n'); time.sleep(0.4); self._read()
        self.s.sendall(pw.encode() + b'\r\n'); time.sleep(1.2); self._read()
        self.s.sendall(b'export PS1="PROMPT>"\r\n'); time.sleep(0.5); self._read()

    def _read(self):
        out = b''
        try:
            while True:
                d = self.s.recv(8192)
                if not d: break
                out += d
                if len(d) < 8192:
                    break
        except socket.timeout:
            pass
        # strip IAC
        res = bytearray(); i = 0
        while i < len(out):
            if out[i] == IAC and i + 1 < len(out):
                cmd = out[i + 1]
                if cmd in (DO, DONT) and i + 2 < len(out):
                    self.s.sendall(bytes([IAC, WONT, out[i + 2]])); i += 3; continue
                if cmd in (WILL, WONT) and i + 2 < len(out):
                    self.s.sendall(bytes([IAC, DONT, out[i + 2]])); i += 3; continue
                i += 2; continue
            res.append(out[i]); i += 1
        return bytes(res)

    def cmd(self, c, wait=1.0):
        self.s.sendall(c.encode() + b'\r\n')
        time.sleep(wait)
        return self._read()

    def close(self):
        try: self.s.close()
        except: pass

if __name__ == '__main__':
    c = Cam()
    for cmd in sys.argv[1:]:
        print('### ' + cmd)
        print(c.cmd(cmd, 1.2).decode('utf-8', 'replace'))
    c.close()
