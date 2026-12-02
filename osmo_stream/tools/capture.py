"""Find a window by title and save a PrintWindow screenshot."""
import ctypes, sys, time
from ctypes import wintypes
import numpy as np
import cv2

u = ctypes.windll.user32
g = ctypes.windll.gdi32
u.SetProcessDPIAware()


class BIH(ctypes.Structure):
    _fields_ = [("biSize", ctypes.c_uint32), ("biWidth", ctypes.c_int32),
                ("biHeight", ctypes.c_int32), ("biPlanes", ctypes.c_uint16),
                ("biBitCount", ctypes.c_uint16), ("biCompression", ctypes.c_uint32),
                ("biSizeImage", ctypes.c_uint32), ("biXPelsPerMeter", ctypes.c_int32),
                ("biYPelsPerMeter", ctypes.c_int32), ("biClrUsed", ctypes.c_uint32),
                ("biClrImportant", ctypes.c_uint32)]


class BI(ctypes.Structure):
    _fields_ = [("bmiHeader", BIH), ("bmiColors", ctypes.c_uint32 * 3)]


def find(prefix):
    out = []
    EnumProc = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)

    def cb(h, l):
        if u.IsWindowVisible(h):
            n = u.GetWindowTextLengthW(h)
            if n:
                b = ctypes.create_unicode_buffer(n + 1)
                u.GetWindowTextW(h, b, n + 1)
                if prefix.lower() in b.value.lower():
                    out.append(h)
        return True

    u.EnumWindows(EnumProc(cb), 0)
    return out


def capture(hwnd, path):
    r = wintypes.RECT()
    u.GetWindowRect(hwnd, ctypes.byref(r))
    w, h = r.right - r.left, r.bottom - r.top
    dc = u.GetWindowDC(hwnd)
    mdc = g.CreateCompatibleDC(dc)
    bmp = g.CreateCompatibleBitmap(dc, w, h)
    g.SelectObject(mdc, bmp)
    u.PrintWindow(hwnd, mdc, 2)
    bi = BI()
    bi.bmiHeader.biSize = ctypes.sizeof(BIH)
    bi.bmiHeader.biWidth = w
    bi.bmiHeader.biHeight = -h
    bi.bmiHeader.biPlanes = 1
    bi.bmiHeader.biBitCount = 32
    buf = ctypes.create_string_buffer(w * h * 4)
    g.GetDIBits(mdc, bmp, 0, h, buf, ctypes.byref(bi), 0)
    img = np.frombuffer(buf, dtype=np.uint8).reshape(h, w, 4)[:, :, :3].copy()
    g.DeleteObject(bmp)
    g.DeleteDC(mdc)
    u.ReleaseDC(hwnd, dc)
    cv2.imwrite(path, img)
    print('saved', path, img.shape)


if __name__ == '__main__':
    title = sys.argv[2] if len(sys.argv) > 2 else 'Osmo Control'
    deadline = time.time() + 25
    hwnd = None
    while time.time() < deadline:
        ws = find(title)
        if ws:
            hwnd = ws[0]
            break
        time.sleep(0.5)
    if not hwnd:
        print('window not found:', title)
        sys.exit(1)
    u.ShowWindow(hwnd, 9)
    time.sleep(0.6)
    capture(hwnd, sys.argv[1])
