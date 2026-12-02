#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""DJI Osmo (first generation, Zenmuse X3/X5) live view for Windows.

How it works
------------
The camera (usually 192.168.1.3, the Osmo handle is .2) runs a small Linux
system and speaks two protocols on the Wi-Fi network:

    TCP 2001   DUML command channel   (see duml.py)
    UDP 9000   UDT video server       raw H.264 Annex-B, ~2-3 Mbit/s

The UDT server authenticates every client: it looks up the client IP in its ARP
table and compares the MAC with the MAC that was registered over the DUML
channel (``arp -a | grep <ip> | grep <mac>``).  So the startup sequence is:

    1. TCP 2001  -> "set remote MAC"   (cmdset 0x07, cmdid 0x11)
    2. UDP 9000  -> UDT connect, receive H.264
    3. TCP 2001  -> "set bitrate"      (cmdset 0x08, cmdid 0x11)

Step 3 is not about the bitrate: changing the value makes the encoder
reconfigure and emit an IDR frame.  The live stream otherwise runs with an
"infinite GOP" (no key frames), which no decoder can start on.

Controls
--------
    q / ESC   quit
    s         snapshot (snapshots/*.png)
    r         start / stop recording (recordings/*.h264 + *.mp4)
    f         fullscreen

Examples
--------
    py -3.12 osmo_view.py
    py -3.12 osmo_view.py --record
    py -3.12 osmo_view.py --no-window --duration 30 --out clip.h264
"""

import argparse
import json
import os
import queue
import socket
import struct
import subprocess
import sys
import threading
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import cv2
import numpy as np
import psutil

try:
    import av
except Exception as exc:  # pragma: no cover
    print("PyAV is required:  py -3.12 -m pip install av", exc)
    raise

import duml
from gimbal import OsmoGimbal

# --------------------------------------------------------------------------
# constants discovered from the camera firmware
# --------------------------------------------------------------------------
DEFAULT_CAM_IP = "192.168.1.3"      # camera module (the Osmo handle is .2)
CTRL_PORT = 2001                    # DUML command channel
VIDEO_PORT = 9000                   # UDT video server
APP_ADDR = 0x02                     # DUML address of the mobile app
DM368_ADDR = 0x08                   # DUML address of the encoder

CMD_SET_REMOTE_MAC = (0x07, 0x11)
CMD_SET_BITRATE = (0x08, 0x11)

DEFAULT_BITRATE = 3000000
KICK_BITRATES = (2999999, 3000000)  # only a *changed* value forces an IDR frame


# --------------------------------------------------------------------------
# helpers
# --------------------------------------------------------------------------
def local_ip_towards(ip, port=CTRL_PORT):
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        s.connect((ip, port))
        return s.getsockname()[0]
    finally:
        s.close()


def pick_local_ip(cam_ip, port=CTRL_PORT):
    """Return the local address that really reaches the camera.

    A VPN/TUN adapter may own the default route and make a plain UDP
    connect() pick something like 198.18.0.1; in that case fall back to the
    interface that has an address in the camera's /24.
    """
    ip = local_ip_towards(cam_ip, port)
    if ip.rsplit(".", 1)[0] == cam_ip.rsplit(".", 1)[0]:
        return ip
    want = cam_ip.rsplit(".", 1)[0] + "."
    candidates = []
    for name, addrs in psutil.net_if_addrs().items():
        for a in addrs:
            if a.family == socket.AF_INET and a.address.startswith(want):
                candidates.append((0 if "wl" in name.lower() or "wi-fi" in name.lower() else 1, a.address))
    if candidates:
        candidates.sort()
        return candidates[0][1]
    return ip


def mac_for_ip(ip):
    """Return the MAC (aa:bb:cc:dd:ee:ff) of the interface owning *ip*."""
    for _name, addrs in psutil.net_if_addrs().items():
        if not any(a.family == socket.AF_INET and a.address == ip for a in addrs):
            continue
        for a in addrs:
            if a.family == psutil.AF_LINK:
                mac = a.address.replace("-", ":").lower()
                if len(mac.split(":")) == 6:
                    return mac
    return None


def ue_bits(data, bitpos):
    """Read an unsigned Exp-Golomb value, returns (value, next_bitpos)."""
    nbits = len(data) * 8
    zeros = 0
    while bitpos < nbits:
        bit = (data[bitpos >> 3] >> (7 - (bitpos & 7))) & 1
        if bit:
            break
        zeros += 1
        bitpos += 1
    bitpos += 1
    value = (1 << zeros) - 1
    for _ in range(zeros):
        if bitpos >= nbits:
            break
        bit = (data[bitpos >> 3] >> (7 - (bitpos & 7))) & 1
        value = (value << 1) | bit
        bitpos += 1
    return value, bitpos


def first_mb_in_slice(body):
    try:
        value, _ = ue_bits(body, 8)   # skip the 1 byte NAL header
        return value
    except Exception:
        return -1


# --------------------------------------------------------------------------
# camera control (DUML over TCP 2001)
# --------------------------------------------------------------------------
class CameraControl:
    def __init__(self, ip, port=CTRL_PORT, timeout=2.0, source_ip=None):
        self.ip = ip
        self.port = port
        self.timeout = timeout
        self.source_ip = source_ip
        self._seq = 0

    def _connect(self):
        if self.source_ip:
            return socket.create_connection((self.ip, self.port), timeout=self.timeout,
                                            source_address=(self.source_ip, 0))
        return socket.create_connection((self.ip, self.port), timeout=self.timeout)

    def alive(self):
        try:
            with self._connect():
                return True
        except OSError:
            return False

    def rpc(self, cmdset, cmdid, data=b""):
        pkt = duml.build(APP_ADDR, DM368_ADDR, cmdset, cmdid, data, seq=self._seq)
        self._seq = (self._seq + 1) & 0xFFFF
        with self._connect() as s:
            s.sendall(pkt)
            # the reply is normally forwarded over the camera's serial bridge;
            # a short blocking read keeps the socket open until the packet is
            # handled instead of resetting it right away
            s.settimeout(0.35)
            try:
                s.recv(256)
            except OSError:
                pass

    def set_remote_mac(self, mac):
        raw = bytes(int(x, 16) for x in mac.split(":"))
        if len(raw) != 6:
            raise ValueError(f"bad MAC {mac!r}")
        self.rpc(*CMD_SET_REMOTE_MAC, raw)

    def set_bitrate(self, bps):
        self.rpc(*CMD_SET_BITRATE, struct.pack("<I", int(bps)))


# --------------------------------------------------------------------------
def state_path():
    base = Path(os.environ.get("LOCALAPPDATA", Path.home())) / "osmo_stream"
    base.mkdir(parents=True, exist_ok=True)
    return base / "state.json"


def load_state():
    try:
        return json.loads(state_path().read_text(encoding="utf-8"))
    except Exception:
        return {}


def save_state(state):
    try:
        state_path().write_text(json.dumps(state), encoding="utf-8")
    except Exception:
        pass


# --------------------------------------------------------------------------
# H.264 Annex-B helpers
# --------------------------------------------------------------------------
class AnnexBParser:
    """Incremental splitter for Annex-B byte streams."""

    def __init__(self):
        self.buf = bytearray()

    def feed(self, data):
        self.buf.extend(data)
        nals = []
        pos = 0
        while True:
            i = self.buf.find(b"\x00\x00\x01", pos)
            if i < 0:
                break
            j = self.buf.find(b"\x00\x00\x01", i + 3)
            if j < 0:
                break
            body = bytes(self.buf[i + 3:j]).rstrip(b"\x00")
            pos = j
            if body:
                nals.append(body)
        if pos:
            del self.buf[:pos]
        if len(self.buf) > 4 * 1024 * 1024:   # runaway garbage guard
            del self.buf[:-1024]
        return nals


def nal_type(body):
    return body[0] & 0x1F if body else -1


# --------------------------------------------------------------------------
# recording
# --------------------------------------------------------------------------
class Recorder:
    def __init__(self, directory="recordings"):
        self.dir = HERE / directory
        self.fh = None
        self.path = None
        self.started = 0.0
        self.bytes = 0

    @property
    def active(self):
        return self.fh is not None

    def start(self, path=None):
        if self.active:
            return self.path
        self.dir.mkdir(parents=True, exist_ok=True)
        self.path = Path(path) if path else self.dir / time.strftime("osmo_%Y%m%d_%H%M%S.h264")
        self.path.parent.mkdir(parents=True, exist_ok=True)
        self.fh = open(self.path, "wb")
        self.started = time.time()
        self.bytes = 0
        return self.path

    def write(self, data):
        if self.fh is not None:
            try:
                self.fh.write(data)
                self.bytes += len(data)
            except Exception:
                pass

    def stop(self, make_mp4=True):
        if self.fh is None:
            return None
        self.fh.close()
        self.fh = None
        raw = self.path
        if make_mp4:
            mp4 = self.remux(raw)
            if mp4:
                return mp4
        return raw

    @staticmethod
    def remux(raw):
        try:
            import imageio_ffmpeg

            ffmpeg = imageio_ffmpeg.get_ffmpeg_exe()
            out = raw.with_suffix(".mp4")
            cmd = [ffmpeg, "-hide_banner", "-loglevel", "error", "-y",
                   "-fflags", "+genpts", "-r", "30", "-f", "h264", "-i", str(raw),
                   "-c", "copy", str(out)]
            subprocess.run(cmd, check=True, timeout=300)
            return out
        except Exception:
            return None


# --------------------------------------------------------------------------
# UDT receiver process + H.264 decoder
# --------------------------------------------------------------------------
class UdtReceiver:
    """Owns bin/udt_cam.exe and the loopback relay socket."""

    def __init__(self, exe, ip, port, relay_port=0, bind_ip=None):
        self.exe = str(exe)
        self.ip = ip
        self.port = port
        self.relay_port = relay_port
        self.bind_ip = bind_ip
        self.proc = None
        self.sock = None
        self.connected = threading.Event()
        self.lines = []

    def start(self):
        self.proc = subprocess.Popen(
            [self.exe, self.ip, str(self.port), str(self.relay_port), self.bind_ip or ""],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.PIPE,
            bufsize=0,
            stdin=subprocess.DEVNULL,
        )
        threading.Thread(target=self._read_stderr, daemon=True).start()
        return self.proc

    def _read_stderr(self):
        try:
            for raw in iter(self.proc.stderr.readline, b""):
                line = raw.decode("utf-8", "replace").strip()
                if not line:
                    continue
                self.lines.append(line)
                if line.startswith("LISTEN ") and self.sock is None:
                    port = int(line.split()[1])
                    try:
                        s = socket.create_connection(("127.0.0.1", port), timeout=5)
                        s.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                        self.sock = s
                    except OSError:
                        pass
                elif line.startswith("CONNECTED"):
                    self.connected.set()
        except Exception:
            pass

    def wait_connected(self, timeout=6.0):
        deadline = time.time() + timeout
        while time.time() < deadline:
            if self.connected.is_set() and self.sock is not None:
                return True
            time.sleep(0.02)
        return False

    def alive(self):
        return self.proc is not None and self.proc.poll() is None

    def stop(self):
        sock = self.sock
        self.sock = None
        if sock is not None:
            try:
                sock.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            try:
                sock.close()
            except OSError:
                pass
        proc = self.proc
        if proc is not None and proc.poll() is None:
            try:
                proc.kill()
            except Exception:
                pass


class Decoder(threading.Thread):
    """Reads the H.264 byte stream, groups NALs into access units, decodes."""

    def __init__(self, sock, frames, on_nal=None):
        super().__init__(daemon=True)
        self.sock = sock
        self.frames = frames
        self.on_nal = on_nal
        self.finished = threading.Event()
        self.error = None
        self.bytes = 0
        self.errors = 0
        self.frames_decoded = 0
        self.last_frame_at = 0.0
        self.saw_sps = False

    def _emit(self, img):
        self.frames_decoded += 1
        self.last_frame_at = time.time()
        try:
            self.frames.put_nowait(img)
        except queue.Full:
            try:
                self.frames.get_nowait()
            except queue.Empty:
                pass
            try:
                self.frames.put_nowait(img)
            except queue.Full:
                pass

    def run(self):
        parser = AnnexBParser()
        codec = av.CodecContext.create("h264", "r")
        codec.thread_type = "AUTO"
        au = []
        au_has_vcl = [False]

        def decode_au():
            if not au:
                return
            data = b"".join(b"\x00\x00\x00\x01" + n for n in au)
            au.clear()
            au_has_vcl[0] = False
            try:
                for frame in codec.decode(av.Packet(data)):
                    self._emit(frame.to_ndarray(format="bgr24"))
            except Exception:
                self.errors += 1

        try:
            while not self.finished.is_set():
                chunk = self.sock.recv(65536)
                if not chunk:
                    break
                self.bytes += len(chunk)
                for body in parser.feed(chunk):
                    t = nal_type(body)
                    if self.on_nal is not None:
                        try:
                            self.on_nal(body)
                        except Exception:
                            pass
                    if t == 7:
                        decode_au()
                        self.saw_sps = True
                        au.append(body)
                        continue
                    if t == 8:
                        au.append(body)
                        continue
                    if t in (1, 5):
                        if not self.saw_sps:
                            continue
                        if first_mb_in_slice(body) == 0 and au_has_vcl[0]:
                            decode_au()
                        au.append(body)
                        au_has_vcl[0] = True
                        continue
                    au.append(body)
            decode_au()
        except Exception as exc:  # noqa: BLE001
            self.error = exc
        finally:
            self.finished.set()

    def stop(self):
        self.finished.set()


# --------------------------------------------------------------------------
# application
# --------------------------------------------------------------------------
class OsmoView:
    def __init__(self, args):
        self.args = args
        self.cam_ip = args.camera
        self.control = CameraControl(self.cam_ip, args.ctrl_port)
        self.exe = HERE / "bin" / "udt_cam.exe"
        self.frames = queue.Queue(maxsize=4)
        self.recorder = Recorder()
        self.stop_evt = threading.Event()
        self.state = load_state()
        self.mac = None
        self.local_ip = None
        self.bitrate_kbps = 0.0
        self.fps = 0.0
        self._fps_count = 0
        self._fps_t0 = time.time()
        self._byte_count = 0
        self._byte_t0 = time.time()
        self._rec_gate = False
        self.status = "starting"
        self.fullscreen = False
        self.deadline = None
        self.gimbal = None
        self.window = ("DJI Osmo Live  |  q quit   s snapshot   r record   f fullscreen"
                       "   arrows: gimbal   c: center")

    # -- setup ---------------------------------------------------------
    def prepare(self):
        if not self.exe.exists():
            raise SystemExit(f"missing {self.exe} - build it with build.ps1")
        self.local_ip = pick_local_ip(self.cam_ip, self.args.ctrl_port)
        self.control = CameraControl(self.cam_ip, self.args.ctrl_port, self.args.ctrl_port and 2.0,
                                     source_ip=self.local_ip)
        self.mac = self.args.mac or mac_for_ip(self.local_ip)
        if not self.mac:
            raise SystemExit(f"cannot determine the MAC address of {self.local_ip}")
        print(f"[i] camera {self.cam_ip}   local {self.local_ip}   MAC {self.mac}")

        if not self.args.no_gimbal:
            self.gimbal = OsmoGimbal(self.args.handle, self.args.gimbal_port)
            if self.gimbal.connect():
                print(f"[i] gimbal bus {self.args.handle}:{self.args.gimbal_port} connected")
            else:
                print(f"[!] gimbal bus {self.args.handle}:{self.args.gimbal_port} unreachable "
                      f"(video still works)")
                self.gimbal = None

        if not self.control.alive():
            raise SystemExit(
                f"[!] cannot reach {self.cam_ip}:{self.args.ctrl_port}\n"
                f"    * is the PC connected to the OSMO_xxxx Wi-Fi?\n"
                f"    * the camera module is usually 192.168.1.3 (handle: 192.168.1.2)"
            )

    # -- one streaming session ------------------------------------------
    def session(self):
        self.status = "register MAC"
        self._rec_gate = False
        self.control.set_remote_mac(self.mac)

        rx = UdtReceiver(self.exe, self.cam_ip, self.args.video_port, self.args.relay_port,
                         bind_ip=self.local_ip)
        rx.start()
        decoder = None
        try:
            if not rx.wait_connected(5.0):
                self.status = "UDT connect failed"
                print("[!] UDT connection failed:", rx.lines[-1:] or "timeout")
                return False

            decoder = Decoder(rx.sock, self.frames, self._on_nal)
            decoder.start()
            self.status = "waiting for key frame"

            # The encoder only emits an IDR when the bitrate *changes*; try both
            # values so this works no matter what the camera currently holds.
            last = self.state.get("last_bitrate", DEFAULT_BITRATE)
            order = [v for v in KICK_BITRATES if v != last] + [v for v in KICK_BITRATES if v == last]
            for idx, value in enumerate(order):
                try:
                    self.control.set_bitrate(value)
                    self.state["last_bitrate"] = value
                    save_state(self.state)
                except OSError as exc:
                    print("[!] bitrate kick failed:", exc)
                t_end = time.time() + 3.0
                while time.time() < t_end:
                    if decoder.frames_decoded > 0 or self.stop_evt.is_set():
                        break
                    time.sleep(0.05)
                if decoder.frames_decoded > 0:
                    break
                if idx == 0:
                    self.status = "no key frame, retrying"

            self._byte_t0 = time.time()
            self._fps_t0 = time.time()
            self._byte_count = 0
            self._fps_count = 0
            last_frames = decoder.frames_decoded
            last_bytes = decoder.bytes
            stream_t0 = time.time()

            while not self.stop_evt.is_set() and rx.alive():
                frame = None
                try:
                    frame = self.frames.get(timeout=0.03)
                except queue.Empty:
                    pass

                if frame is not None:
                    self._render(frame)

                now = time.time()
                if self.deadline and now > self.deadline:
                    self.stop_evt.set()
                    break

                if now - self._fps_t0 >= 1.0:
                    elapsed = now - self._fps_t0
                    self.fps = (decoder.frames_decoded - last_frames) / elapsed
                    self.bitrate_kbps = (decoder.bytes - last_bytes) / 1024.0 / elapsed
                    last_frames = decoder.frames_decoded
                    last_bytes = decoder.bytes
                    self._fps_t0 = now

                if decoder.finished.is_set() and self.frames.empty():
                    print("[i] stream ended:", decoder.error or "eof")
                    break
                if decoder.frames_decoded == 0 and now - stream_t0 > 12:
                    print("[i] no video from camera")
                    break
                if decoder.frames_decoded > 0 and now - decoder.last_frame_at > 5:
                    print("[i] video stalled, reconnecting")
                    break
            return True
        finally:
            if decoder is not None:
                decoder.stop()
            rx.stop()

    # -- callbacks -----------------------------------------------------
    def _on_nal(self, body):
        self._byte_count += len(body) + 4
        t = nal_type(body)
        if t == 7:
            self._rec_gate = True
        if self._rec_gate:
            self.recorder.write(b"\x00\x00\x00\x01" + body)

    def _render(self, frame):
        self._fps_count += 1
        self.status = "live"
        if self.args.no_window:
            if self.args.verbose and self._fps_count % 30 == 1:
                print(f"[i] {frame.shape[1]}x{frame.shape[0]}  {self.fps:.1f} fps  "
                      f"{self.bitrate_kbps:.0f} KB/s")
            return
        self._show(frame)

    def _show(self, frame):
        h, w = frame.shape[:2]
        overlay = frame.copy()
        cv2.rectangle(overlay, (0, 0), (w, 44), (0, 0, 0), -1)
        cv2.addWeighted(overlay, 0.45, frame, 0.55, 0, frame)

        cv2.putText(frame, f"{w}x{h}   {self.fps:5.1f} fps   {self.bitrate_kbps:6.0f} KB/s",
                    (12, 28), cv2.FONT_HERSHEY_SIMPLEX, 0.62, (240, 240, 240), 1, cv2.LINE_AA)

        if self.gimbal is not None:
            a = self.gimbal.attitude()
            if a["pitch"] is not None:
                t = self.gimbal.target()
                txt = f"GIMBAL  yaw {a['yaw'] / 10:+.1f}  pitch {a['pitch'] / 10:+.1f}"
                if (t["yaw"], t["pitch"]) != (a["yaw"], a["pitch"]):
                    txt += f"  -> {t['yaw'] / 10:+.1f}/{t['pitch'] / 10:+.1f}"
                tw = cv2.getTextSize(txt, cv2.FONT_HERSHEY_SIMPLEX, 0.55, 1)[0][0]
                cv2.putText(frame, txt, (w - tw - 12, 28), cv2.FONT_HERSHEY_SIMPLEX,
                            0.55, (150, 230, 255), 1, cv2.LINE_AA)

        if self.recorder.active:
            elapsed = int(time.time() - self.recorder.started)
            if (time.time() % 1.0) < 0.6:
                cv2.circle(frame, (w - 96, 22), 8, (40, 40, 220), -1)
            cv2.putText(frame, f"REC {elapsed // 60:02d}:{elapsed % 60:02d}",
                        (w - 80, 29), cv2.FONT_HERSHEY_SIMPLEX, 0.6, (240, 240, 240), 1, cv2.LINE_AA)

        if self.status != "live":
            cv2.putText(frame, self.status, (12, h - 16), cv2.FONT_HERSHEY_SIMPLEX,
                        0.6, (60, 200, 255), 1, cv2.LINE_AA)

        cv2.imshow(self.window, frame)
        key = cv2.waitKeyEx(1)
        code = key & 0xFF
        if key != -1 and self.args.verbose:
            print(f"[key] {key:#x}")
        if code in (ord("q"), 27):
            self.stop_evt.set()
        elif code == ord("s"):
            self.snapshot(frame)
        elif code == ord("r"):
            self.toggle_record()
        elif code == ord("f"):
            self.fullscreen = not self.fullscreen
            prop = cv2.WINDOW_FULLSCREEN if self.fullscreen else cv2.WINDOW_NORMAL
            cv2.setWindowProperty(self.window, cv2.WND_PROP_FULLSCREEN, prop)
        elif code in (ord("c"), ord("C"), 32):
            if self.gimbal is not None:
                self.gimbal.center()
        elif key in (0x260000, 0x280000, 0x250000, 0x270000):
            self._gimbal_key(key)

    # -- gimbal --------------------------------------------------------
    def _gimbal_key(self, key):
        if self.gimbal is None:
            return
        step = self.args.gimbal_step * 10  # degrees -> 0.1 degree units
        if key == 0x260000:      # up
            self.gimbal.nudge(dpitch=+step)
        elif key == 0x280000:    # down
            self.gimbal.nudge(dpitch=-step)
        elif key == 0x250000:    # left
            self.gimbal.nudge(dyaw=-step)
        elif key == 0x270000:    # right
            self.gimbal.nudge(dyaw=+step)

    # -- actions -------------------------------------------------------
    def snapshot(self, frame):
        out_dir = HERE / "snapshots"
        out_dir.mkdir(exist_ok=True)
        path = out_dir / time.strftime("osmo_%Y%m%d_%H%M%S.png")
        cv2.imwrite(str(path), frame)
        print("[i] snapshot", path)

    def toggle_record(self):
        if self.recorder.active:
            print("[i] recording saved:", self.recorder.stop(make_mp4=not self.args.no_mp4))
        else:
            print("[i] recording to", self.recorder.start())

    # -- main loop ------------------------------------------------------
    def run(self):
        self.prepare()

        if self.args.record or self.args.out:
            print("[i] recording to", self.recorder.start(self.args.out))

        self.deadline = time.time() + self.args.duration if self.args.duration else None
        failures = 0

        while not self.stop_evt.is_set():
            if self.deadline and time.time() > self.deadline:
                break
            try:
                ok = self.session()
                failures = 0 if ok else failures + 1
            except Exception as exc:  # noqa: BLE001
                print("[!]", exc)
                failures += 1

            if self.stop_evt.is_set():
                break
            if failures >= 3:
                print("[!] giving up after repeated failures")
                break
            time.sleep(0.5)

        if self.recorder.active:
            print("[i] recording saved:", self.recorder.stop(make_mp4=not self.args.no_mp4))
        if not self.args.no_window:
            cv2.destroyAllWindows()
        if self.gimbal is not None:
            self.gimbal.close()
        try:
            if self.state.get("last_bitrate") != DEFAULT_BITRATE:
                self.control.set_bitrate(DEFAULT_BITRATE)
                self.state["last_bitrate"] = DEFAULT_BITRATE
                save_state(self.state)
        except Exception:
            pass


def parse_args(argv=None):
    p = argparse.ArgumentParser(description="DJI Osmo live view (Wi-Fi / UDT)")
    p.add_argument("--camera", default=DEFAULT_CAM_IP, help="camera IP (default 192.168.1.3)")
    p.add_argument("--ctrl-port", type=int, default=CTRL_PORT, help="DUML control port")
    p.add_argument("--video-port", type=int, default=VIDEO_PORT, help="UDT video port")
    p.add_argument("--relay-port", type=int, default=0,
                   help="also expose the raw H.264 stream on 127.0.0.1:<N> (tcp://)")
    p.add_argument("--mac", default=None, help="override the MAC registered with the camera")
    p.add_argument("--record", action="store_true", help="start recording immediately")
    p.add_argument("--out", default=None, help="record to this file (implies --record)")
    p.add_argument("--no-window", action="store_true", help="headless mode (record only)")
    p.add_argument("--duration", type=float, default=0, help="stop after N seconds")
    p.add_argument("--no-mp4", action="store_true", help="do not remux recordings to mp4")
    p.add_argument("--handle", default="192.168.1.2", help="Osmo handle IP (DUML bus, gimbal)")
    p.add_argument("--gimbal-port", type=int, default=5678, help="handle DUML port")
    p.add_argument("--gimbal-step", type=float, default=5.0, help="arrow key step in degrees")
    p.add_argument("--no-gimbal", action="store_true", help="do not talk to the gimbal")
    p.add_argument("--verbose", action="store_true")
    return p.parse_args(argv)


def main(argv=None):
    args = parse_args(argv)
    av.logging.set_level(av.logging.PANIC)
    app = OsmoView(args)
    try:
        app.run()
    except KeyboardInterrupt:
        app.stop_evt.set()
    return 0


if __name__ == "__main__":
    sys.exit(main())
