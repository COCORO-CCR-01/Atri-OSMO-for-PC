#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Osmo gimbal control over the handle's DUML bus.

The Osmo handle (192.168.1.2) exposes a DUML-over-TCP service on port 5678.
It continuously pushes telemetry, including cmdset 0x04 / cmdid 0x05 which
carries the gimbal attitude:

    int16 pitch, int16 roll, int16 yaw   (0.1 degree units)

Control uses cmdset 0x04 / cmdid 0x0A ("Gimbal Ext Ctrl Degree"):

    int16 yaw, int16 roll, int16 pitch, int16 unknown, u8 flags, u8 unknown

The values are absolute angles in 0.1 degree steps; flags=0x01 seems to be the
"apply" marker.  Pitch is limited by the gimbal itself (about -90..+47 deg).
"""

import socket
import struct
import threading
import time

import duml

GIMBAL_ADDR = 0x04
APP_ADDR = 0x02

CMD_PUSH_ATTITUDE = (0x04, 0x05)
CMD_SET_DEGREE = (0x04, 0x0A)
CMD_SET_ABS = (0x04, 0x14)

PITCH_MIN, PITCH_MAX = -900, 470      # 0.1 deg, matches the gimbal limits
YAW_LIMIT = 1700                      # keep it sane, +/-170 deg


class OsmoGimbal:
    def __init__(self, host="192.168.1.2", port=5678, timeout=2.0):
        self.host = host
        self.port = port
        self.timeout = timeout
        self.sock = None
        self._stop = threading.Event()
        self._lock = threading.Lock()
        self._state = {"pitch": None, "roll": None, "yaw": None, "at": 0.0}
        self._target = {"pitch": 0, "roll": 0, "yaw": 0}
        self._thread = None
        self.online = False

    # -- connection ----------------------------------------------------
    def connect(self):
        try:
            s = socket.create_connection((self.host, self.port), timeout=self.timeout)
            s.settimeout(1.0)
        except OSError:
            self.online = False
            return False
        self.sock = s
        self.online = True
        self._stop.clear()
        self._thread = threading.Thread(target=self._read_loop, daemon=True)
        self._thread.start()
        return True

    def close(self):
        self._stop.set()
        if self.sock is not None:
            try:
                self.sock.close()
            except OSError:
                pass
            self.sock = None
        self.online = False

    # -- telemetry -----------------------------------------------------
    def _read_loop(self):
        buf = bytearray()
        while not self._stop.is_set():
            try:
                data = self.sock.recv(4096)
            except socket.timeout:
                continue
            except OSError:
                break
            if not data:
                break
            buf.extend(data)
            pos = 0
            while True:
                i = buf.find(b"\x55", pos)
                if i < 0:
                    break
                if i + 4 > len(buf):
                    break
                ln = buf[i + 1] | ((buf[i + 2] & 3) << 8)
                if ln < 13 or i + ln > len(buf):
                    break
                pkt = bytes(buf[i:i + ln])
                pos = i + ln
                p = duml.parse(pkt)
                if not p:
                    continue
                if (p["cmdset"], p["cmdid"]) == CMD_PUSH_ATTITUDE and len(p["data"]) >= 6:
                    pitch, roll, yaw = struct.unpack("<hhh", p["data"][:6])
                    with self._lock:
                        self._state.update(pitch=pitch, roll=roll, yaw=yaw, at=time.time())
            if pos:
                del buf[:pos]
        self.online = False

    # -- state ---------------------------------------------------------
    def attitude(self):
        with self._lock:
            return dict(self._state)

    def target(self):
        with self._lock:
            return dict(self._target)

    def fresh(self, max_age=2.0):
        with self._lock:
            return self._state["at"] and (time.time() - self._state["at"]) < max_age

    # -- control -------------------------------------------------------
    def _send(self, cmdset, cmdid, data):
        if self.sock is None:
            return False
        try:
            self.sock.sendall(duml.build(APP_ADDR, GIMBAL_ADDR, cmdset, cmdid, data))
            return True
        except OSError:
            return False

    def move_to(self, yaw=None, roll=None, pitch=None):
        """Set absolute angles in 0.1 degree units."""
        with self._lock:
            if yaw is not None:
                self._target["yaw"] = max(-YAW_LIMIT, min(YAW_LIMIT, int(yaw)))
            if roll is not None:
                self._target["roll"] = max(-450, min(450, int(roll)))
            if pitch is not None:
                self._target["pitch"] = max(PITCH_MIN, min(PITCH_MAX, int(pitch)))
            t = dict(self._target)
        data = struct.pack("<hhhhBB", t["yaw"], t["roll"], t["pitch"], 0, 0x01, 0)
        return self._send(*CMD_SET_DEGREE, data)

    def nudge(self, dyaw=0, dpitch=0, droll=0):
        t = self.target()
        return self.move_to(yaw=t["yaw"] + dyaw,
                            pitch=t["pitch"] + dpitch,
                            roll=t["roll"] + droll)

    def center(self):
        return self.move_to(yaw=0, pitch=0, roll=0)


if __name__ == "__main__":
    g = OsmoGimbal()
    if not g.connect():
        print("cannot connect to the handle at", g.host, g.port)
        raise SystemExit(1)
    time.sleep(1.5)
    print("attitude:", g.attitude())
    g.move_to(pitch=150)
    time.sleep(1.2)
    print("after pitch +15:", g.attitude())
    g.center()
    time.sleep(1.2)
    print("after center:", g.attitude())
    g.close()
