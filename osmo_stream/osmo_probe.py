#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Command line self-test for the Osmo video chain.

Registers this PC with the camera, forces a key frame, receives a few seconds
of video and prints what it got.  Useful when the GUI does not start.

    py -3.12 osmo_probe.py
    py -3.12 osmo_probe.py --camera 192.168.1.2 --seconds 10
"""

import argparse
import collections
import queue
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import av

from osmo_view import (DEFAULT_BITRATE, DEFAULT_CAM_IP, CTRL_PORT, VIDEO_PORT,
                       CameraControl, Decoder, UdtReceiver, pick_local_ip,
                       mac_for_ip, save_state, state_path)

av.logging.set_level(av.logging.PANIC)


def main(argv=None):
    p = argparse.ArgumentParser(description="Osmo video chain self-test")
    p.add_argument("--camera", default=DEFAULT_CAM_IP)
    p.add_argument("--ctrl-port", type=int, default=CTRL_PORT)
    p.add_argument("--video-port", type=int, default=VIDEO_PORT)
    p.add_argument("--seconds", type=float, default=6.0)
    p.add_argument("--mac", default=None)
    args = p.parse_args(argv)

    ip = pick_local_ip(args.camera, args.ctrl_port)
    mac = args.mac or mac_for_ip(ip)
    print(f"[1] local interface {ip}  MAC {mac}")

    ctrl = CameraControl(args.camera, args.ctrl_port, source_ip=ip)
    print(f"[2] control port {args.camera}:{args.ctrl_port} -> {'OK' if ctrl.alive() else 'UNREACHABLE'}")
    if not mac:
        return 2

    ctrl.set_remote_mac(mac)
    print("[3] registered MAC with the camera")

    exe = HERE / "bin" / "udt_cam.exe"
    rx = UdtReceiver(exe, args.camera, args.video_port, bind_ip=ip)
    rx.start()
    if not rx.wait_connected(6.0):
        print("[4] UDT connect FAILED:", rx.lines[-3:])
        rx.stop()
        return 3
    print("[4] UDT connected")

    frames = queue.Queue(maxsize=4)
    nal_count = collections.Counter()

    def on_nal(body):
        nal_count[body[0] & 0x1F] += 1

    dec = Decoder(rx.sock, frames, on_nal)
    dec.start()

    state = {"last_bitrate": DEFAULT_BITRATE}
    for value in (2999999, 3000000):
        ctrl.set_bitrate(value)
        state["last_bitrate"] = value
        t_end = time.time() + 3.0
        while time.time() < t_end and dec.frames_decoded == 0:
            time.sleep(0.05)
        if dec.frames_decoded:
            break
    print(f"[5] bitrate kick sent, decoded {dec.frames_decoded} frames")

    t0 = time.time()
    base_frames = dec.frames_decoded
    base_bytes = dec.bytes
    first_size = None
    while time.time() - t0 < args.seconds:
        try:
            img = frames.get(timeout=0.1)
        except queue.Empty:
            continue
        if first_size is None:
            first_size = (img.shape[1], img.shape[0])
    elapsed = time.time() - t0
    fps = (dec.frames_decoded - base_frames) / elapsed if elapsed else 0
    kbps = (dec.bytes - base_bytes) / 1024.0 / elapsed if elapsed else 0

    print(f"[6] {elapsed:.1f}s -> {dec.frames_decoded - base_frames} frames, "
          f"{fps:.1f} fps, {kbps:.0f} KB/s")
    print(f"    resolution: {first_size}")
    names = {1: "P-slice", 5: "IDR", 6: "SEI", 7: "SPS", 8: "PPS", 9: "AUD"}
    print("    NAL units:", ", ".join(f"{names.get(k, k)}={v}" for k, v in sorted(nal_count.items())))
    print(f"    decode errors: {dec.errors}")

    dec.stop()
    rx.stop()
    try:
        ctrl.set_bitrate(DEFAULT_BITRATE)
    except Exception:
        pass
    save_state({"last_bitrate": DEFAULT_BITRATE})
    print("[7] camera bitrate restored; state file:", state_path())
    return 0 if dec.frames_decoded > 0 else 4


if __name__ == "__main__":
    sys.exit(main())
