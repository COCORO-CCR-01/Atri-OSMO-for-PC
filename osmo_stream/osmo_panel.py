#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Osmo Control - a DJI-GO-like control panel for the first generation Osmo.

Left side: live 720p view (H.264 over UDT from the camera).
Right side: every camera parameter that the DUML bus exposes, plus gimbal.

Requirements: Python 3.12, `pip install -r requirements.txt`

Run:
    py -3.12 osmo_panel.py
"""

import queue
import struct
import os
import sys
import threading
import time
import tkinter as tk
from tkinter import ttk, messagebox
from pathlib import Path

import cv2
import numpy as np
from PIL import Image, ImageTk

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import av
from camera import (APERTURES, ISO_BY_VALUE, ISO_CODES, METERING, PHOTO_FORMATS,
                    SD_STATES, SHUTTERS, VIDEO_QUALITIES, WB_MODES, WORK_MODES, OsmoBus)
from osmo_view import (CameraControl, Decoder, UdtReceiver, pick_local_ip,
                       mac_for_ip)

av.logging.set_level(av.logging.PANIC)

CAM_IP = "192.168.1.3"
HANDLE_IP = "192.168.1.2"

# (ISO code, shutter index) from dark to bright; used by the software AE
AE_LADDER = [
    (3, 0), (3, 1), (3, 2), (3, 3), (3, 4), (4, 4), (4, 5), (5, 5),
    (5, 6), (6, 6), (6, 7), (7, 7), (7, 8), (8, 8), (8, 9), (8, 10),
]


# --------------------------------------------------------------------------
# video pipeline
# --------------------------------------------------------------------------
class VideoPipeline:
    def __init__(self, cam_ip, mac, on_status=None, bind_ip=None):
        self.cam_ip = cam_ip
        self.mac = mac
        self.bind_ip = bind_ip
        self.on_status = on_status or (lambda msg: None)
        self.frames = queue.Queue(maxsize=3)
        self.rx = None
        self.dec = None
        self.ctl = CameraControl(cam_ip, source_ip=bind_ip)
        self.running = False
        self.fps = 0.0
        self.kbps = 0.0
        self.size = (0, 0)
        self._last = time.time()
        self._count = 0
        self._bytes = 0
        self._stat_t = time.time()
        self._stat_frames = 0
        self._stat_bytes = 0

    def start(self):
        self.running = True
        threading.Thread(target=self._run, daemon=True).start()

    def _run(self):
        while self.running:
            try:
                self.ctl.set_remote_mac(self.mac)
                self.rx = UdtReceiver(HERE / "bin" / "udt_cam.exe", self.cam_ip, 9000,
                                      bind_ip=self.bind_ip)
                self.rx.start()
                if not self.rx.wait_connected(6.0):
                    self.on_status("视频连接失败，重试中…")
                    self.rx.stop()
                    time.sleep(1.5)
                    continue
                self.dec = Decoder(self.rx.sock, self.frames, self._on_nal)
                self.dec.start()
                for v in (2999999, 3000000):
                    self.ctl.set_bitrate(v)
                    t_end = time.time() + 2.5
                    while time.time() < t_end and self.dec.frames_decoded == 0:
                        time.sleep(0.05)
                    if self.dec.frames_decoded:
                        break
                self.on_status("视频已连接")
                while self.running and self.rx.alive():
                    time.sleep(0.3)
                    self.dec.frames_decoded and None
                self.dec.stop()
                self.rx.stop()
            except Exception as exc:  # noqa: BLE001
                self.on_status(f"视频异常: {exc}")
                time.sleep(1.0)
            if not self.running:
                break
            self.on_status("视频断开，重连中…")
            time.sleep(0.8)

    def _on_nal(self, body):
        self._bytes += len(body) + 4

    def stop(self):
        self.running = False
        if self.dec:
            self.dec.stop()
        if self.rx:
            self.rx.stop()


# --------------------------------------------------------------------------
# main window
# --------------------------------------------------------------------------
class App(tk.Tk):
    def __init__(self, start_ae=False):
        super().__init__()
        self.title("Osmo Control")
        self.geometry("1500x900")
        self.minsize(1200, 760)

        self.local_ip = None
        self.bus = None
        self.bus_ok = False
        self.video = None
        self._photo = None
        self._recording = False
        self._last_frame = None
        self._gimbal_step = 5.0
        self._ae_enabled = False
        self._ae_index = 6
        self._ae_last = 0.0
        self._luma = 0.0
        self._drag_last = None
        self._drag_px = 0
        self._focus_mark = None
        self._img_rect = None

        self._build_ui()
        self.after(200, self._connect_bus)
        self.after(200, self._start_video)
        self.after(40, self._tick)
        if start_ae:
            self.after(1500, self._enable_ae)
        self.bind("<Up>", lambda e: self._nudge(0, +1))
        self.bind("<Down>", lambda e: self._nudge(0, -1))
        self.bind("<Left>", lambda e: self._nudge(-1, 0))
        self.bind("<Right>", lambda e: self._nudge(+1, 0))
        self.bind("c", lambda e: self._center())
        self.bind("C", lambda e: self._center())
        self.protocol("WM_DELETE_WINDOW", self._on_close)

    # -- UI ------------------------------------------------------------
    def _build_ui(self):
        style = ttk.Style(self)
        try:
            style.theme_use("clam")
        except tk.TclError:
            pass
        style.configure("Big.TButton", padding=(6, 6))

        outer = ttk.Frame(self, padding=6)
        outer.pack(fill="both", expand=True)

        right = ttk.Frame(outer, width=430)
        right.pack(side="right", fill="y", padx=(8, 0))
        right.pack_propagate(False)

        left = ttk.Frame(outer, width=1040, height=600)
        left.pack(side="left", fill="both", expand=True)
        left.pack_propagate(False)

        self.video_label = tk.Label(left, bg="black", text="waiting for video…",
                                    fg="#888", font=("Segoe UI", 12))
        self.video_label.pack(fill="both", expand=True)
        self.video_label.bind("<ButtonPress-1>", self._mouse_down)
        self.video_label.bind("<B1-Motion>", self._mouse_drag)
        self.video_label.bind("<ButtonRelease-1>", self._mouse_up)

        self.status = tk.StringVar(value="启动中…")
        bar = ttk.Label(left, textvariable=self.status, anchor="w", padding=(4, 4))
        bar.pack(fill="x", pady=(4, 0))

        self.nb = ttk.Notebook(right)
        self.nb.pack(fill="both", expand=True)
        self._tab_exposure()
        self._tab_image()
        self._tab_capture()
        self._tab_gimbal()
        self._tab_focus()
        self._tab_playback()
        self._tab_raw()

        action = ttk.Frame(right, padding=(0, 6))
        action.pack(fill="x")
        ttk.Button(action, text="截图", command=self._snapshot).pack(side="left", expand=True, fill="x")
        ttk.Button(action, text="云台回中", command=self._center).pack(side="left", expand=True, fill="x", padx=4)
        ttk.Button(action, text="刷新状态", command=self._refresh_state).pack(side="left", expand=True, fill="x")

    def _tab_exposure(self):
        f = ttk.Frame(self.nb, padding=10)
        self.nb.add(f, text="曝光")

        row = 0
        ttk.Label(f, text="曝光模式").grid(row=row, column=0, sticky="w", pady=4)
        self.exp_mode = tk.StringVar(value="MANUAL")
        box = ttk.Frame(f)
        box.grid(row=row, column=1, columnspan=2, sticky="w")
        ttk.Radiobutton(box, text="统一手动", value="MANUAL", variable=self.exp_mode,
                        command=self._set_unified).pack(side="left", padx=2)
        ttk.Radiobutton(box, text="AUTO", value="AUTO", variable=self.exp_mode,
                        command=lambda: self._set_exposure_mode(0, "AUTO")).pack(side="left", padx=2)
        row += 1

        ttk.Label(f, text="EV 补偿").grid(row=row, column=0, sticky="w", pady=4)
        self.ev_var = tk.DoubleVar(value=0.0)
        self.ev_label = ttk.Label(f, text="0.0 EV")
        ev_scale = ttk.Scale(f, from_=-3.0, to=3.0, variable=self.ev_var, length=220,
                             command=self._ev_moved)
        ev_scale.grid(row=row, column=1, sticky="w")
        ev_scale.bind("<ButtonRelease-1>", lambda e: self.bus.set_ev(int(round(self.ev_var.get() * 10))))
        self.ev_label.grid(row=row, column=2, sticky="w", padx=6)
        row += 1

        ttk.Label(f, text="ISO").grid(row=row, column=0, sticky="w", pady=4)
        self.iso_var = tk.StringVar(value="AUTO")
        self.iso_box = ttk.Combobox(f, textvariable=self.iso_var, width=10, state="readonly",
                                    values=["AUTO", "100", "200", "400", "800", "1600", "3200"])
        self.iso_box.grid(row=row, column=1, sticky="w")
        self.iso_box.bind("<<ComboboxSelected>>", lambda e: self._set_iso())
        row += 1

        ttk.Label(f, text="快门").grid(row=row, column=0, sticky="w", pady=4)
        self.shutter_var = tk.StringVar(value="100")
        self.shutter_box = ttk.Combobox(f, textvariable=self.shutter_var, width=10,
                                        state="readonly",
                                        values=["2", "4", "8", "15", "30", "50", "60",
                                                "100", "125", "250", "500", "1000", "2000"])
        self.shutter_box.grid(row=row, column=1, sticky="w")
        self.shutter_box.bind("<<ComboboxSelected>>", lambda e: self._set_shutter())
        row += 1

        ttk.Label(f, text="光圈").grid(row=row, column=0, sticky="w", pady=4)
        self.ap_var = tk.StringVar(value="5.6")
        ap_box = ttk.Combobox(f, textvariable=self.ap_var, width=10, state="readonly",
                              values=APERTURES)
        ap_box.grid(row=row, column=1, sticky="w")
        ap_box.bind("<<ComboboxSelected>>", lambda e: self._set_aperture())
        ttk.Label(f, text="f/", foreground="#888").grid(row=row, column=2, sticky="w")
        row += 1
        ttk.Label(f, text="原厂 15mm 有光圈环：必须放在 A 位，否则镜头手动光圈优先、机身控制不了", foreground="#888").grid(
            row=row, column=0, columnspan=3, sticky="w")
        row += 1

        ttk.Label(f, text="测光").grid(row=row, column=0, sticky="w", pady=4)
        self.meter_var = tk.StringVar(value=METERING[0])
        box = ttk.Combobox(f, textvariable=self.meter_var, width=12, state="readonly",
                           values=METERING)
        box.grid(row=row, column=1, sticky="w")
        box.bind("<<ComboboxSelected>>", lambda e: self.bus.set_metering(METERING.index(self.meter_var.get())))
        row += 1

        ttk.Separator(f).grid(row=row, column=0, columnspan=3, sticky="ew", pady=10)
        row += 1
        self.ae_var = tk.BooleanVar(value=False)
        ttk.Checkbutton(f, text="软件自动曝光（相机 AE 失效时用）", variable=self.ae_var,
                        command=self._toggle_ae).grid(row=row, column=0, columnspan=3, sticky="w")
        row += 1
        self.luma_label = ttk.Label(f, text="画面亮度: --", font=("Consolas", 10))
        self.luma_label.grid(row=row, column=0, columnspan=3, sticky="w", pady=(4, 0))
        row += 1
        ttk.Label(f, text="提示：这台机器的相机 AE 在暗光下几乎全黑，\n打开上面的软件 AE 会自动配 ISO/快门。",
                  foreground="#666").grid(row=row, column=0, columnspan=3, sticky="w", pady=(8, 0))
        row += 1

        ttk.Separator(f).grid(row=row, column=0, columnspan=3, sticky="ew", pady=8)
        row += 1
        ttk.Label(f, text="预览增益").grid(row=row, column=0, sticky="w", pady=4)
        self.gain_var = tk.DoubleVar(value=1.0)
        self.gain_label = ttk.Label(f, text="x1.0", width=6)
        self.gain_label.grid(row=row, column=2, sticky="w")
        ttk.Scale(f, from_=1.0, to=8.0, variable=self.gain_var, length=200,
                  command=self._gain_moved).grid(row=row, column=1, sticky="w")
        row += 1
        self.auto_gain_var = tk.BooleanVar(value=True)
        ttk.Checkbutton(f, text="预览自动亮度（仅显示，不改相机/录像）", variable=self.auto_gain_var).grid(
            row=row, column=0, columnspan=3, sticky="w")
        row += 1

    def _tab_image(self):
        f = ttk.Frame(self.nb, padding=10)
        self.nb.add(f, text="图像")

        ttk.Label(f, text="白平衡").grid(row=0, column=0, sticky="w", pady=4)
        self.wb_var = tk.StringVar(value=WB_MODES[0])
        box = ttk.Combobox(f, textvariable=self.wb_var, width=12, state="readonly", values=WB_MODES)
        box.grid(row=0, column=1, sticky="w")
        box.bind("<<ComboboxSelected>>", lambda e: self.bus.set_white_balance(WB_MODES.index(self.wb_var.get())))

        self.sharp_var = tk.IntVar(value=1)
        self.contrast_var = tk.IntVar(value=1)
        self.sat_var = tk.IntVar(value=1)
        self.hue_var = tk.IntVar(value=0)
        row = 1
        for label, var, cmd in (("锐度", self.sharp_var, 0x38),
                                ("对比度", self.contrast_var, 0x3A),
                                ("饱和度", self.sat_var, 0x3C),
                                ("色调", self.hue_var, 0x3E)):
            ttk.Label(f, text=label).grid(row=row, column=0, sticky="w", pady=4)
            scale = ttk.Scale(f, from_=0, to=6, variable=var, length=180)
            scale.grid(row=row, column=1, sticky="w")
            scale.bind("<ButtonRelease-1>",
                       lambda e, c=cmd, v=var: self.bus._cam(c, bytes([int(v.get())])))
            ttk.Label(f, textvariable=var).grid(row=row, column=2, sticky="w", padx=6)
            row += 1

        ttk.Label(f, text="（0 最弱 … 6 最强，默认 1）", foreground="#888").grid(
            row=row, column=0, columnspan=3, sticky="w", pady=(8, 0))
        row += 1

        ttk.Separator(f).grid(row=row, column=0, columnspan=3, sticky="ew", pady=8)
        row += 1
        ttk.Label(f, text="对焦请用「对焦」页", foreground="#888").grid(
            row=row, column=0, columnspan=3, sticky="w", pady=(6, 0))

    def _tab_capture(self):
        f = ttk.Frame(self.nb, padding=10)
        self.nb.add(f, text="拍摄")

        ttk.Label(f, text="工作模式").grid(row=0, column=0, sticky="w", pady=4)
        self.work_var = tk.StringVar(value="录像")
        box = ttk.Combobox(f, textvariable=self.work_var, width=10, state="readonly",
                           values=list(WORK_MODES))
        box.grid(row=0, column=1, sticky="w")
        box.bind("<<ComboboxSelected>>", lambda e: self.bus.set_work_mode(WORK_MODES[self.work_var.get()]))

        ttk.Button(f, text="拍照", command=self._photo_click).grid(row=1, column=0, sticky="we", pady=8)
        self.rec_btn = ttk.Button(f, text="开始录像", command=self._record_click)
        self.rec_btn.grid(row=1, column=1, sticky="we", pady=8)

        ttk.Label(f, text="照片格式").grid(row=2, column=0, sticky="w", pady=4)
        self.photo_fmt = tk.StringVar(value=PHOTO_FORMATS[1])
        box = ttk.Combobox(f, textvariable=self.photo_fmt, width=10, state="readonly",
                           values=PHOTO_FORMATS)
        box.grid(row=2, column=1, sticky="w")
        box.bind("<<ComboboxSelected>>", lambda e: self.bus.set_photo_format(PHOTO_FORMATS.index(self.photo_fmt.get())))

        ttk.Label(f, text="照片质量").grid(row=3, column=0, sticky="w", pady=4)
        self.photo_q = tk.StringVar(value="高")
        box = ttk.Combobox(f, textvariable=self.photo_q, width=10, state="readonly", values=["低", "中", "高"])
        box.grid(row=3, column=1, sticky="w")
        box.bind("<<ComboboxSelected>>", lambda e: self.bus.set_photo_quality(["低", "中", "高"].index(self.photo_q.get())))

        ttk.Label(f, text="视频质量").grid(row=4, column=0, sticky="w", pady=4)
        self.video_q = tk.StringVar(value="高")
        box = ttk.Combobox(f, textvariable=self.video_q, width=10, state="readonly", values=VIDEO_QUALITIES)
        box.grid(row=4, column=1, sticky="w")
        box.bind("<<ComboboxSelected>>", lambda e: self.bus.set_video_quality(VIDEO_QUALITIES.index(self.video_q.get())))

        ttk.Label(f, text="视频格式(索引)").grid(row=5, column=0, sticky="w", pady=4)
        self.video_fmt = tk.StringVar(value="0")
        ttk.Spinbox(f, from_=0, to=15, textvariable=self.video_fmt, width=6,
                    command=lambda: self.bus.set_video_format(int(self.video_fmt.get()))).grid(row=5, column=1, sticky="w")
        ttk.Label(f, text="（分辨率/帧率档位，未验证，谨慎调）", foreground="#888").grid(
            row=6, column=0, columnspan=2, sticky="w")

        ttk.Button(f, text="读 TF 卡状态", command=self._read_sd).grid(
            row=7, column=0, columnspan=2, sticky="we", pady=6)
        self.sd_label = ttk.Label(f, text="TF 卡: 未读取", font=("Consolas", 10))
        self.sd_label.grid(row=8, column=0, columnspan=2, sticky="w")

        ttk.Label(f, text="抗闪烁").grid(row=9, column=0, sticky="w", pady=4)
        self.flicker = tk.StringVar(value="自动")
        box = ttk.Combobox(f, textvariable=self.flicker, width=10, state="readonly", values=["自动", "50Hz", "60Hz"])
        box.grid(row=9, column=1, sticky="w")
        box.bind("<<ComboboxSelected>>", lambda e: self.bus.set_anti_flicker(["自动", "50Hz", "60Hz"].index(self.flicker.get())))

    # -- mouse: drag gimbal / click focus ------------------------------
    def _frame_point(self, x, y):
        rect = self._img_rect
        if not rect:
            return None
        ox, oy, iw, ih = rect
        if not (0 <= x - ox <= iw and 0 <= y - oy <= ih):
            return None
        return (x - ox) / iw, (y - oy) / ih

    def _mouse_down(self, event):
        self._drag_last = (event.x, event.y)
        self._drag_px = 0

    def _mouse_drag(self, event):
        if self._drag_last is None or self.bus is None:
            return
        dx = event.x - self._drag_last[0]
        dy = event.y - self._drag_last[1]
        self._drag_px += abs(dx) + abs(dy)
        self._drag_last = (event.x, event.y)
        if self._drag_px < 4:
            return
        k = 1.8
        self.bus.gimbal_nudge(dyaw=int(dx * k), dpitch=int(-dy * k))

    def _mouse_up(self, event):
        point = self._frame_point(event.x, event.y)
        moved = self._drag_px
        self._drag_last = None
        if point is None or moved > 6 or self.bus is None:
            return
        u, v = point
        x = int(round(u * 100))
        y = int(round(v * 100))
        self.bus.set_focus_point(x / 100.0, y / 100.0)
        self.bus._cam(0x05, bytes([0x03]))
        self._focus_mark = (u, v, time.time())
        self._log(f"点按对焦 ({x},{y})")

    def _tab_gimbal(self):
        f = ttk.Frame(self.nb, padding=10)
        self.nb.add(f, text="云台")

        pad = ttk.Frame(f)
        pad.pack(pady=6)
        ttk.Button(pad, text="▲", width=5, command=lambda: self._nudge(0, +1)).grid(row=0, column=1)
        ttk.Button(pad, text="◀", width=5, command=lambda: self._nudge(-1, 0)).grid(row=1, column=0)
        ttk.Button(pad, text="●", width=5, command=self._center).grid(row=1, column=1)
        ttk.Button(pad, text="▶", width=5, command=lambda: self._nudge(+1, 0)).grid(row=1, column=2)
        ttk.Button(pad, text="▼", width=5, command=lambda: self._nudge(0, -1)).grid(row=2, column=1)

        row = ttk.Frame(f)
        row.pack(fill="x", pady=6)
        ttk.Label(row, text="步长(°)").pack(side="left")
        self.step_var = tk.DoubleVar(value=5.0)
        ttk.Spinbox(row, from_=1, to=45, increment=1, textvariable=self.step_var, width=6).pack(side="left", padx=6)

        self.att_label = ttk.Label(f, text="云台: --", font=("Consolas", 11))
        self.att_label.pack(anchor="w", pady=8)

        ttk.Button(f, text="唤醒云台（仅在云台瘫软时用）", command=self._wake_gimbal).pack(fill="x", pady=4)
        ttk.Label(f, text="注意：不要在正常状态下反复发 0x0D，容易把云台挂起。",
                  foreground="#888").pack(anchor="w")
        ttk.Label(f, text="键盘：方向键转云台，c 回中（视频窗口聚焦时）", foreground="#888").pack(anchor="w")

    def _tab_focus(self):
        f = ttk.Frame(self.nb, padding=10)
        self.nb.add(f, text="对焦")

        ttk.Label(f, text="对焦模式").grid(row=0, column=0, sticky="w", pady=4)
        self.focus_var = tk.StringVar(value="AF")
        box = ttk.Frame(f)
        box.grid(row=0, column=1, sticky="w")
        ttk.Radiobutton(box, text="AF 自动", value="AF", variable=self.focus_var,
                        command=lambda: self._set_focus("AF")).pack(side="left")
        ttk.Radiobutton(box, text="MF 手动", value="MF", variable=self.focus_var,
                        command=lambda: self._set_focus("MF")).pack(side="left", padx=8)

        ttk.Button(f, text="单次对焦（AF 触发）", command=self._af_trigger).grid(
            row=1, column=0, columnspan=2, sticky="we", pady=8)

        ttk.Label(f, text="对焦区域").grid(row=2, column=0, sticky="w", pady=4)
        region = ttk.Frame(f)
        region.grid(row=2, column=1, sticky="w")
        ttk.Button(region, text="中心", width=6, command=lambda: self._focus_region(50, 50)).pack(side="left")
        ttk.Button(region, text="上", width=4, command=lambda: self._focus_region(50, 25)).pack(side="left", padx=2)
        ttk.Button(region, text="下", width=4, command=lambda: self._focus_region(50, 75)).pack(side="left")
        ttk.Button(region, text="左", width=4, command=lambda: self._focus_region(25, 50)).pack(side="left", padx=2)
        ttk.Button(region, text="右", width=4, command=lambda: self._focus_region(75, 50)).pack(side="left")

        ttk.Label(f, text="MF 焦距（实验性）").grid(row=3, column=0, sticky="w", pady=(10, 4))
        self.mf_var = tk.IntVar(value=128)
        ttk.Scale(f, from_=0, to=255, variable=self.mf_var, length=180,
                  command=lambda v: None).grid(row=3, column=1, sticky="w")
        ttk.Button(f, text="应用焦距", command=self._apply_mf).grid(row=4, column=0, columnspan=2,
                                                                  sticky="we", pady=4)

        self.focus_state = ttk.Label(f, text="镜头状态: --", font=("Consolas", 10))
        self.focus_state.grid(row=5, column=0, columnspan=2, sticky="w", pady=(8, 0))
        ttk.Button(f, text="恢复实时画面（切回录像模式）", command=self._restore_view).grid(
            row=7, column=0, columnspan=2, sticky="we", pady=(8, 0))
        ttk.Label(f, text="虚拟键 0x06–0x08 会切换相机模式（可能黑屏），不要乱按。",
                  foreground="#a33").grid(row=8, column=0, columnspan=2, sticky="w", pady=(6, 0))
        ttk.Label(f, text="如果 AF 没反应：把镜头的对焦环推回 AF 档（MFT 镜头有 AF/MF 离合）。\n"
                          "光圈同理：光圈环要放在 A 位，机身才能控制；否则环优先。",
                  foreground="#888").grid(row=6, column=0, columnspan=2, sticky="w", pady=(8, 0))

    def _tab_playback(self):
        f = ttk.Frame(self.nb, padding=10)
        self.nb.add(f, text="回放")

        self.clip_list = tk.Listbox(f, height=14)
        self.clip_list.pack(fill="both", expand=True)
        self.clip_list.bind("<Double-Button-1>", lambda e: self._open_clip())

        row = ttk.Frame(f)
        row.pack(fill="x", pady=6)
        ttk.Button(row, text="刷新", command=self._refresh_clips).pack(side="left")
        ttk.Button(row, text="播放/打开", command=self._open_clip).pack(side="left", padx=6)
        ttk.Button(row, text="打开文件夹", command=self._open_recordings).pack(side="left")

        ttk.Label(f, text="录像是 H.264 → mp4（recordings/），截图在 snapshots/",
                  foreground="#888").pack(anchor="w", pady=(6, 0))
        self._refresh_clips()

    def _refresh_clips(self):
        if not hasattr(self, "clip_list"):
            return
        self.clip_list.delete(0, "end")
        self._clips = []
        for folder in ("recordings", "snapshots"):
            d = HERE / folder
            if not d.exists():
                continue
            for p in sorted(d.glob("*"), key=lambda x: x.stat().st_mtime, reverse=True):
                if p.suffix.lower() in (".mp4", ".h264", ".png", ".jpg"):
                    self._clips.append(p)
                    self.clip_list.insert("end", f"{folder}/{p.name}")

    def _open_clip(self):
        sel = self.clip_list.curselection()
        if not sel or sel[0] >= len(getattr(self, "_clips", [])):
            return
        path = self._clips[sel[0]]
        try:
            os.startfile(str(path))
        except OSError:
            self._log(f"打不开 {path}")

    def _open_recordings(self):
        d = HERE / "recordings"
        d.mkdir(exist_ok=True)
        os.startfile(str(d))

    def _tab_raw(self):
        f = ttk.Frame(self.nb, padding=10)
        self.nb.add(f, text="原始命令")

        row = ttk.Frame(f)
        row.pack(fill="x")
        ttk.Label(row, text="dst").pack(side="left")
        self.raw_dst = tk.StringVar(value="0x01")
        ttk.Entry(row, textvariable=self.raw_dst, width=6).pack(side="left", padx=4)
        ttk.Label(row, text="set").pack(side="left")
        self.raw_set = tk.StringVar(value="0x02")
        ttk.Entry(row, textvariable=self.raw_set, width=6).pack(side="left", padx=4)
        ttk.Label(row, text="cmd").pack(side="left")
        self.raw_cmd = tk.StringVar(value="0x1E")
        ttk.Entry(row, textvariable=self.raw_cmd, width=6).pack(side="left", padx=4)

        row2 = ttk.Frame(f)
        row2.pack(fill="x", pady=6)
        ttk.Label(row2, text="data(hex)").pack(side="left")
        self.raw_data = tk.StringVar(value="01")
        ttk.Entry(row2, textvariable=self.raw_data, width=24).pack(side="left", padx=4)
        ttk.Button(row2, text="发送", command=self._raw_send).pack(side="left")

        self.log = tk.Text(f, height=18, font=("Consolas", 9), wrap="none")
        self.log.pack(fill="both", expand=True, pady=(8, 0))

        ttk.Button(f, text="导出当前状态", command=self._dump_state).pack(fill="x", pady=6)

    # -- helpers -------------------------------------------------------
    def _log(self, msg):
        self.log.insert("end", time.strftime("%H:%M:%S ") + msg + "\n")
        self.log.see("end")

    def _refresh_state(self):
        if self.bus is None:
            self._log("总线尚未初始化")
            return
        st = self.bus.camera_state()
        att = self.bus.attitude()
        if att["pitch"] is not None:
            self.att_label.config(text=f"云台: yaw {att['yaw']/10:+.1f}°  pitch {att['pitch']/10:+.1f}°")
        self._log(f"state {st}")

    def _dump_state(self):
        raw = self.bus.camera_raw()
        for k, v in raw.items():
            self._log(f"push 0x{k:02x}: {v.hex()}")

    # -- bus -----------------------------------------------------------
    def _connect_bus(self):
        if self.local_ip is None:
            self.local_ip = pick_local_ip(CAM_IP)
        # The handle authorises DUML clients by MAC; the registration goes
        # through the camera, so do that first.
        mac = mac_for_ip(self.local_ip)
        if not mac:
            self._log("没找到本机 WLAN MAC（WiFi 没连 OSMO？），跳过注册")
        else:
            try:
                CameraControl(CAM_IP, source_ip=self.local_ip).set_remote_mac(mac)
            except OSError:
                pass
        if self.bus is None:
            self.bus = OsmoBus(HANDLE_IP, source_ip=self.local_ip)
        if self.bus.connect():
            self.bus_ok = True
            self._log(f"DUML 总线已连接 {HANDLE_IP}:5678")
        else:
            self.bus_ok = False
            self._log(f"DUML 总线连接失败: {self.bus.last_error}")
            self.after(3000, self._connect_bus)

    def _start_video(self):
        ip = self.local_ip or pick_local_ip(CAM_IP)
        self.local_ip = ip
        mac = mac_for_ip(ip)
        if not mac:
            self._log("无法获取本机 MAC")
            return
        self.video = VideoPipeline(CAM_IP, mac, on_status=lambda m: self._log(m), bind_ip=ip)
        self.video.start()
        self._log(f"视频: {CAM_IP} MAC {mac}")

    # -- video tick ----------------------------------------------------
    def _tick(self):
        if self.video is not None:
            frame = None
            try:
                frame = self.video.frames.get_nowait()
            except queue.Empty:
                pass
            if frame is not None:
                self._last_frame = frame
                self._show_frame(frame)

            now = time.time()
            if now - self.video._stat_t >= 1.0:
                dec = self.video.dec
                d_frames = (dec.frames_decoded if dec else 0) - self.video._stat_frames
                d_bytes = (dec.bytes if dec else 0) - self.video._stat_bytes
                elapsed = now - self.video._stat_t
                self.video.fps = d_frames / elapsed
                self.video.kbps = d_bytes / 1024.0 / elapsed
                self.video._stat_frames += d_frames
                self.video._stat_bytes += d_bytes
                self.video._stat_t = now
            if self.bus_ok:
                self.bus.tick()
                if self.bus is not None and not self.bus.online:
                    now2 = time.time()
                    if now2 - getattr(self, "_bus_retry_at", 0) > 5.0:
                        self._bus_retry_at = now2
                        self._log("总线断开，重连中…")
                        try:
                            self.bus.close()
                        except Exception:
                            pass
                        self.bus = None
                        self.bus_ok = False
                        self.after(200, self._connect_bus)
            self._ae_tick()
            if self.bus is not None:
                lens = self.bus.camera_push(0x87)
                if len(lens) >= 1:
                    self.focus_state.config(
                        text=f"镜头状态: 0x87[0]=0x{lens[0]:02x}  "
                             f"对焦={'AF' if lens[0] & 1 else 'MF'}")
            st = self.bus.camera_state()
            self.status.set(
                f"{CAM_IP}  {self.video.size[0]}x{self.video.size[1]}  "
                f"{self.video.fps:4.1f} fps  {self.video.kbps:5.0f} KB/s   "
                f"ISO {st.get('iso_actual', '?')}   "
                f"锐度/对比/饱和 {st.get('sharpness')}/{st.get('contrast')}/{st.get('saturation')}"
            )
        self.after(33, self._tick)

    def _show_frame(self, frame):
        h, w = frame.shape[:2]
        self.video.size = (w, h)
        avail_w = max(320, self.video_label.winfo_width())
        avail_h = max(240, self.video_label.winfo_height())
        scale = min(avail_w / w, avail_h / h)
        nw, nh = int(w * scale), int(h * scale)
        ox = (avail_w - nw) // 2
        oy = (avail_h - nh) // 2
        self._img_rect = (ox, oy, nw, nh)
        gain = max(1.0, float(self.gain_var.get()))
        if self.auto_gain_var.get():
            mean = float(cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY).mean())
            auto = 100.0 / mean if mean > 1.0 else 8.0
            auto = max(1.0, min(8.0, auto))
            prev = getattr(self, "_auto_gain", auto)
            self._auto_gain = 0.85 * prev + 0.15 * auto
            gain = max(gain, self._auto_gain)
            self.gain_label.config(text=f"自动 x{gain:.1f}")
        if gain > 1.01:
            frame = cv2.convertScaleAbs(frame, alpha=gain, beta=0)
        small = cv2.resize(frame, (nw, nh), interpolation=cv2.INTER_AREA)
        if self._focus_mark is not None:
            u, v, ts = self._focus_mark
            if time.time() - ts > 1.2:
                self._focus_mark = None
            else:
                cx, cy = int(u * nw), int(v * nh)
                cv2.rectangle(small, (cx - 30, cy - 30), (cx + 30, cy + 30), (0, 255, 0), 2)
        rgb = cv2.cvtColor(small, cv2.COLOR_BGR2RGB)
        img = Image.fromarray(rgb)
        self._photo = ImageTk.PhotoImage(img)
        self.video_label.configure(image=self._photo, text="")

    # -- actions -------------------------------------------------------
    def _enable_ae(self):
        self.ae_var.set(True)
        self._toggle_ae()

    def _toggle_ae(self):
        self._ae_enabled = bool(self.ae_var.get())
        if self._ae_enabled:
            self.bus.set_exposure_mode(True)
            self.exp_mode.set("手动")
            self._ae_index = 6
            self._apply_ae_step()
            self._log("软件自动曝光 开")
        else:
            self.bus.set_exposure_mode(False)
            self.exp_mode.set("自动")
            self._log("软件自动曝光 关（恢复相机自动）")

    def _apply_ae_step(self):
        iso, sh = AE_LADDER[self._ae_index]
        self.bus.set_iso(iso)
        self.bus.set_shutter(sh)
        self.iso_var.set(str(ISO_CODES.get(iso, iso)))
        self.shutter_var.set(SHUTTERS[sh])

    def _ae_tick(self):
        if self._last_frame is None:
            return
        gray = cv2.cvtColor(self._last_frame, cv2.COLOR_BGR2GRAY)
        self._luma = float(gray.mean())
        if self._ae_enabled:
            now = time.time()
            if now - self._ae_last > 0.9:
                self._ae_last = now
                moved = False
                if self._luma < 60 and self._ae_index < len(AE_LADDER) - 1:
                    self._ae_index += 1
                    moved = True
                elif self._luma > 150 and self._ae_index > 0:
                    self._ae_index -= 1
                    moved = True
                if moved:
                    self._apply_ae_step()
        self.luma_label.config(text=f"画面亮度: {self._luma:.1f}  (AE 档位 {self._ae_index})")

    def _set_exposure_mode(self, mode, label=""):
        # DJI enum: 0=AUTO 1=M 2=S 3=A (aperture is only settable in M/A)
        self.bus.set_exposure_mode(mode)
        self._log(f"曝光模式 -> {label or mode}")

    def _ev_moved(self, value):
        self.ev_label.config(text=f"{float(value):+.1f} EV")

    def _set_iso(self):
        self.bus.ensure_manual()
        val = self.iso_var.get()
        code = 0 if val == "AUTO" else ISO_BY_VALUE.get(int(val), 0)
        self.bus.set_iso(code)
        self._log(f"ISO -> {val} (code {code})")

    def _set_focus(self, mode):
        # verified on the X5: 1 = AF (0x87[0].bit0 set), 0 = MF
        self.bus.set_focus_mode(1 if mode == "AF" else 0)
        self._log(f"对焦模式 -> {mode}")

    def _af_trigger(self):
        # 0x05 = Virtual Key; 0x03 was the one that made the lens move
        self.bus._cam(0x05, bytes([0x03]))
        self._log("AF 触发 (0x05/0x03)")

    def _restore_view(self):
        self.bus.set_work_mode(1)
        self._log("切回录像模式，实时画面应恢复")

    def _focus_region(self, x, y):
        self.bus.set_focus_point(x / 100.0, y / 100.0)
        self._log(f"对焦区域 ({x},{y})")

    def _apply_mf(self):
        self.bus._cam(0xA2, bytes([self.mf_var.get() & 0xFF]))
        self._log(f"MF 焦距 {self.mf_var.get()}")

    def _gain_moved(self, value):
        self.gain_label.config(text=f"x{float(value):.1f}")

    def _set_aperture(self):
        self.bus.ensure_manual()
        val = self.ap_var.get()
        self.bus.set_aperture_f(val)
        self._log(f"光圈 -> f/{val}")

    def _read_sd(self):
        if self.bus is None or not self.bus.online:
            self._log("总线未连接，无法读取 TF 卡")
            return
        data = self.bus.sdcard_info()
        if not data:
            self.sd_label.config(text="TF 卡: 相机无回复（离线或不支持 0x71）")
            self._log("SD 0x71 无回复")
            return
        state = data[0]
        name = SD_STATES.get(state, f"未知(0x{state:02x})")
        self.sd_label.config(text=f"TF 卡: {name}")
        self._log(f"SD reply: {data.hex()} -> {name}")

    def _set_shutter(self):
        self.bus.ensure_manual()
        self.bus.set_shutter_recip(int(self.shutter_var.get()))
        self._log(f"快门 -> 1/{self.shutter_var.get()}")

    def _set_unified(self):
        self.bus.ensure_manual()
        self._log("曝光模式 -> 统一手动 (M)")

    def _photo_click(self):
        self.bus.capture_photo()
        self._log("拍照命令已发送")

    def _record_click(self):
        self._recording = not self._recording
        self.bus.record(self._recording)
        self.rec_btn.config(text="停止录像" if self._recording else "开始录像")
        self._log("录像 " + ("开始" if self._recording else "停止"))

    def _nudge(self, dx, dy):
        step = int(self.step_var.get() * 10)
        self.bus.gimbal_nudge(dyaw=dx * step, dpitch=dy * step)

    def _center(self):
        self.bus.gimbal_center()

    def _wake_gimbal(self):
        if self.bus is not None:
            self.bus.resume()
            self._log("已发送云台 Resume (0x04/0x0D)")

    def _snapshot(self):
        if self._last_frame is None:
            return
        out = HERE / "snapshots"
        out.mkdir(exist_ok=True)
        path = out / time.strftime("osmo_%Y%m%d_%H%M%S.png")
        cv2.imwrite(str(path), self._last_frame)
        self._log(f"截图 {path}")

    def _raw_send(self):
        try:
            dst = int(self.raw_dst.get(), 0)
            cs = int(self.raw_set.get(), 0)
            cmd = int(self.raw_cmd.get(), 0)
            data = bytes.fromhex(self.raw_data.get().replace(" ", ""))
        except ValueError as exc:
            self._log(f"参数错误: {exc}")
            return
        seq = self.bus.send(dst, cs, cmd, data)
        self._log(f"TX seq={seq} dst=0x{dst:02x} set=0x{cs:02x} cmd=0x{cmd:02x} data={data.hex()}")

    def _on_close(self):
        try:
            if self.video:
                self.video.stop()
            self.bus.close()
        finally:
            self.destroy()


def main():
    global CAM_IP, HANDLE_IP
    import argparse

    ap = argparse.ArgumentParser(description="Osmo Control panel")
    ap.add_argument("--ae", action="store_true", help="start with software auto exposure")
    ap.add_argument("--camera", default=CAM_IP, help="camera IP")
    ap.add_argument("--handle", default=HANDLE_IP, help="handle IP")
    ap.add_argument("--tab", type=int, default=0, help="initial tab index (0..4)")
    args = ap.parse_args()

    CAM_IP = args.camera
    HANDLE_IP = args.handle
    app = App(start_ae=args.ae)
    if 0 <= args.tab <= 4:
        app.nb.select(args.tab)
    app.mainloop()


if __name__ == "__main__":
    main()
