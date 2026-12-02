#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Osmo handle DUML bus: camera settings + gimbal, over 192.168.1.2:5678.

The handle exposes the whole DUML bus on this TCP port.  Every device (camera
0x01, gimbal 0x04, wifi 0x07, ...) pushes its state there and accepts commands.

Camera command set is 0x02.  Verified on the Osmo (X3, firmware 2.14.9.42):

    0x01 capture photo          0x02 record start/stop (1/0)
    0x10 work mode              0x1E/0x1F exposure mode (0 auto, 1 manual)
    0x22 AE metering            0x24 focus mode
    0x26 aperture (fixed on X3) 0x28 shutter speed index
    0x2A ISO code               0x2C white balance
    0x2E EV bias                0x38/0x3A/0x3C sharpness / contrast / saturation

Gimbal command set is 0x04, see gimbal.py for the payload details.
"""

import socket
import struct
import threading
import time

import duml

APP = 0x02
CAMERA = 0x01
GIMBAL = 0x04
DM368 = 0x08

ISO_CODES = {0: "AUTO", 3: 100, 4: 200, 5: 400, 6: 800, 7: 1600, 8: 3200}
ISO_BY_VALUE = {v: k for k, v in ISO_CODES.items() if isinstance(v, int)}

# DJI shutter enum used by the P3/Osmo camera (index -> label)
SHUTTERS = [
    "1/1000", "1/500", "1/250", "1/125", "1/60", "1/30",
    "1/15", "1/8", "1/4", "1/2", "1s", "2s",
]

WB_MODES = ["自动", "晴天", "阴天", "白炽灯", "荧光灯", "自定义"]
METERING = ["平均测光", "中央重点", "点测光"]
WORK_MODES = {"拍照": 0, "录像": 1, "回放": 2}
PHOTO_FORMATS = ["RAW", "JPEG", "RAW+JPEG"]
VIDEO_QUALITIES = ["低", "中", "高"]

# common X5 lens apertures (f-number); the camera takes the value * 10
# values from DJI SDK SettingsDefinitions$Aperture (encoded as f * 100)
# only the values the DJI 15mm f/1.7 lens actually supports
APERTURES = ["1.7", "1.8", "2", "2.2", "2.5", "2.8", "3.2", "3.5", "4",
             "4.5", "5", "5.6", "6.3", "7.1", "8", "9", "10", "11", "13",
             "14", "16"]

APERTURE_CODES = {}
for _a in APERTURES:
    APERTURE_CODES[_a] = int(round(float(_a) * 100))

SD_STATES = {
    0x00: "正常", 0x01: "无卡", 0x02: "卡无效", 0x03: "写保护", 0x04: "未格式化",
    0x05: "格式化中", 0x06: "卡错误", 0x07: "忙", 0x08: "已满", 0x09: "慢卡",
    0x0A: "未知", 0x0C: "初始化中", 0x0E: "尝试恢复文件", 0x0F: "卡变慢",
    0x63: "USB 已连接",
}

PITCH_MIN, PITCH_MAX = -900, 470
YAW_LIMIT = 1700


class OsmoBus:
    def __init__(self, host="192.168.1.2", port=5678, timeout=2.0, source_ip=None):
        self.host = host
        self.port = port
        self.timeout = timeout
        self.source_ip = source_ip
        self.sock = None
        self._seq = 0
        self._lock = threading.Lock()
        self._stop = threading.Event()
        self._state_lock = threading.Lock()
        self._attitude = {"pitch": None, "roll": None, "yaw": None, "at": 0.0}
        self._pushes = {}
        self._replies = {}
        self.last_error = ""
        self.online = False
        self._last_keepalive = 0.0

    # -- connection ----------------------------------------------------
    def connect(self):
        try:
            if self.source_ip:
                s = socket.create_connection((self.host, self.port), timeout=self.timeout,
                                             source_address=(self.source_ip, 0))
            else:
                s = socket.create_connection((self.host, self.port), timeout=self.timeout)
            s.settimeout(0.2)
            s.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            # keep the session healthy so the handle can detect a dead peer
            s.setsockopt(socket.SOL_SOCKET, socket.SO_KEEPALIVE, 1)
            try:  # Windows: 10s idle, 3s interval
                s.ioctl(socket.SIO_KEEPALIVE_VALS, (1, 10000, 3000))
            except (AttributeError, OSError):
                pass
        except OSError as exc:
            self.last_error = str(exc)
            self.online = False
            return False
        # The handle answers illegal/busy clients with a DUML packet carrying an
        # ASCII message and closes the connection; detect it early.
        try:
            s.settimeout(0.5)
            probe = s.recv(256)
            if probe and b"illegal" in probe:
                s.close()
                self.last_error = ("handle refused: illegal connection / app server busy "
                                   "(MAC not registered or another app is connected)")
                self.online = False
                return False
        except socket.timeout:
            pass
        except OSError:
            pass

        self.sock = s
        self.online = True
        self._stop.clear()
        threading.Thread(target=self._read_loop, daemon=True).start()
        # NOTE: deliberately no automatic command here.  The gimbal suspend/
        # resume command (0x04/0x0D) is easy to get wrong and leaves the gimbal
        # limp; it is only sent when the user explicitly asks for it.
        return True

    def close(self):
        self._stop.set()
        if self.sock:
            try:
                # send RST instead of a lingering FIN: the handle only keeps one
                # DUML client and a TIME_WAIT socket blocks the next connection
                self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER,
                                     struct.pack("ii", 1, 0))
            except OSError:
                pass
            try:
                self.sock.close()
            except OSError:
                pass
            self.sock = None
        self.online = False

    def _read_loop(self):
        buf = bytearray()
        while not self._stop.is_set():
            try:
                data = self.sock.recv(65536)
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
                    pos = i + 1
                    continue
                pkt = bytes(buf[i:i + ln])
                pos = i + ln
                p = duml.parse(pkt)
                if not p:
                    continue
                if p["src"] == GIMBAL and p["cmdset"] == 0x04 and p["cmdid"] == 0x05:
                    if len(p["data"]) >= 6:
                        pitch, roll, yaw = struct.unpack("<hhh", p["data"][:6])
                        with self._state_lock:
                            self._attitude.update(pitch=pitch, roll=roll, yaw=yaw, at=time.time())
                elif p["src"] == CAMERA and p["cmdset"] == 0x02:
                    with self._state_lock:
                        if p["flags"] & 0x80:
                            self._replies[p["cmdid"]] = p["data"]
                        else:
                            self._pushes[p["cmdid"]] = p["data"]
            if pos:
                del buf[:pos]
        self.online = False

    # -- raw send ------------------------------------------------------
    def send(self, dst, cmdset, cmdid, data=b""):
        if self.sock is None:
            return None
        with self._lock:
            seq = self._seq
            self._seq = (self._seq + 1) & 0xFFFF
        try:
            self.sock.sendall(duml.build(APP, dst, cmdset, cmdid, data, seq=seq))
            return seq
        except OSError as exc:
            self.last_error = str(exc)
            self.online = False
            return None

    # -- telemetry -----------------------------------------------------
    def attitude(self):
        with self._state_lock:
            return dict(self._attitude)

    def camera_push(self, cmdid):
        with self._state_lock:
            return self._pushes.get(cmdid, b"")

    def camera_state(self):
        """Best effort decode of the 0x02/0x81 push."""
        d = self.camera_push(0x81)
        out = {}
        if len(d) >= 30:
            out["iso_code"] = d[5]
            out["sharpness"] = d[27]
            out["contrast"] = d[28]
            out["saturation"] = d[29]
        if len(d) >= 46:
            out["iso_actual"] = struct.unpack("<H", d[43:45])[0]
        return out

    def camera_reply(self, cmdid):
        with self._state_lock:
            return self._replies.get(cmdid, b"")

    def sdcard_info(self):
        """Ask the camera for SD-card info (cmd 0x71) and return the raw reply."""
        self._cam(0x71)
        for _ in range(12):
            time.sleep(0.1)
            data = self.camera_reply(0x71)
            if data:
                return data
        return b""

    def camera_raw(self):
        with self._state_lock:
            return {k: bytes(v) for k, v in self._pushes.items()}

    # -- keepalive / gimbal wake --------------------------------------
    def resume(self):
        return self.send(GIMBAL, 0x04, 0x0D, bytes([0xB5, 0x2A]))

    def tick(self):
        # nothing automatic: the bus only carries what the user asks for
        return

    # -- gimbal --------------------------------------------------------
    def gimbal_move(self, yaw=None, roll=None, pitch=None):
        cur = self._gimbal_target
        if yaw is not None:
            cur["yaw"] = max(-YAW_LIMIT, min(YAW_LIMIT, int(yaw)))
        if roll is not None:
            cur["roll"] = max(-450, min(450, int(roll)))
        if pitch is not None:
            cur["pitch"] = max(PITCH_MIN, min(PITCH_MAX, int(pitch)))
        data = struct.pack("<hhhhBB", cur["yaw"], cur["roll"], cur["pitch"], 0, 0x01, 0)
        return self.send(GIMBAL, 0x04, 0x0A, data)

    _gimbal_target = {"yaw": 0, "roll": 0, "pitch": 0}

    def gimbal_target(self):
        return dict(self._gimbal_target)

    def gimbal_nudge(self, dyaw=0, dpitch=0):
        t = self._gimbal_target
        return self.gimbal_move(yaw=t["yaw"] + dyaw, pitch=t["pitch"] + dpitch)

    def gimbal_center(self):
        return self.gimbal_move(yaw=0, roll=0, pitch=0)

    # -- camera --------------------------------------------------------
    def _cam(self, cmdid, data=b""):
        return self.send(CAMERA, 0x02, cmdid, data)

    def capture_photo(self):
        return self._cam(0x01, b"\x01")

    def record(self, on):
        return self._cam(0x02, b"\x01" if on else b"\x00")

    def set_work_mode(self, mode):
        return self._cam(0x10, bytes([mode & 0xFF]))

    def set_photo_format(self, idx):
        return self._cam(0x12, bytes([idx]))

    def set_photo_quality(self, idx):
        return self._cam(0x14, bytes([idx]))

    def set_video_format(self, idx):
        return self._cam(0x18, bytes([idx]))

    def set_video_quality(self, idx):
        return self._cam(0x1A, bytes([idx]))

    def set_exposure_mode(self, mode):
        # 0=AUTO 1=M 2=S 3=A on this firmware
        return self._cam(0x1E, bytes([int(mode) & 0xFF]))

    def set_metering(self, idx):
        return self._cam(0x22, bytes([idx]))

    def set_focus_mode(self, idx):
        return self._cam(0x24, bytes([idx]))

    def set_aperture(self, code):
        return self._cam(0x26, bytes([code & 0xFF]))

    def set_aperture_f(self, f_number):
        # verified on the X5: 4-byte little-endian uint32 = f * 100
        code = int(round(float(f_number) * 100))
        return self._cam(0x26, struct.pack("<I", code))

    def ensure_manual(self):
        """M mode is the only one where ISO, aperture and shutter all apply."""
        return self.set_exposure_mode(1)

    def set_shutter(self, idx):
        # legacy 1-byte form (inert on this firmware)
        return self._cam(0x28, bytes([idx & 0xFF]))

    def set_shutter_recip(self, denominator):
        """1/denominator; payload captured from DJI GO: 01 <den> 80 00."""
        den = max(1, min(255, int(denominator)))
        return self._cam(0x28, bytes([0x01, den, 0x80, 0x00]))

    def set_focus_point(self, u, v):
        """Normalised focus point; DJI GO sends two floats."""
        return self._cam(0x30, struct.pack('<ff', float(u), float(v)))

    def set_iso(self, code):
        return self._cam(0x2A, bytes([code & 0xFF]))

    def set_white_balance(self, idx):
        return self._cam(0x2C, bytes([idx & 0xFF]))

    def set_ev(self, value_01ev):
        return self._cam(0x2E, bytes([value_01ev & 0xFF]))

    def set_sharpness(self, v):
        return self._cam(0x38, bytes([v & 0xFF]))

    def set_contrast(self, v):
        return self._cam(0x3A, bytes([v & 0xFF]))

    def set_saturation(self, v):
        return self._cam(0x3C, bytes([v & 0xFF]))

    def set_hue(self, v):
        return self._cam(0x3E, bytes([v & 0xFF]))

    def set_anti_flicker(self, v):
        return self._cam(0x46, bytes([v & 0xFF]))
