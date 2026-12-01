"""Silent, off-monitor side-by-side Visual QA helper (Win32 PrintWindow PW_RENDERFULLCONTENT).

Supports both local 2-instance capture and Host PC <-> Hyper-V VM (Session 1) capture.
Never minimizes the game (SW_MINIMIZE pauses DWM); parks restored windows off-monitor at (4800, 2800)
with SW_SHOWNOACTIVATE so they never pop up or steal OS focus.
"""
import argparse
import base64
import ctypes
import ctypes.wintypes as wt
import os
import subprocess
import sys
import time
from PIL import Image, ImageDraw

SW_SHOWNOACTIVATE = 4
SWP_NOSIZE = 0x0001
SWP_NOZORDER = 0x0004
SWP_NOACTIVATE = 0x0010
PW_RENDERFULLCONTENT = 2


def find_hwnd_by_pid(pid: int) -> int:
    user32 = ctypes.windll.user32
    found = []

    @ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
    def cb(hwnd, _):
        p = wt.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(p))
        if p.value == pid and user32.IsWindowVisible(hwnd):
            r = wt.RECT()
            user32.GetClientRect(hwnd, ctypes.byref(r))
            if r.right > 200 and r.bottom > 150:
                found.append(hwnd)
        return True

    user32.EnumWindows(cb, 0)
    return found[0] if found else 0


def park_off_monitor(hwnd: int, x: int = 4800, y: int = 2800) -> None:
    user32 = ctypes.windll.user32
    user32.ShowWindow(hwnd, SW_SHOWNOACTIVATE)
    user32.SetWindowPos(hwnd, 0, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE)


def capture_hwnd(hwnd: int) -> Image.Image:
    user32, gdi32 = ctypes.windll.user32, ctypes.windll.gdi32
    r = wt.RECT()
    user32.GetWindowRect(hwnd, ctypes.byref(r))
    w, h = r.right - r.left, r.bottom - r.top
    if w <= 0 or h <= 0:
        raise RuntimeError(f"Invalid window rect {w}x{h} for hwnd={hwnd}")
    hdc_win = user32.GetWindowDC(hwnd)
    hdc_mem = gdi32.CreateCompatibleDC(hdc_win)
    hbmp = gdi32.CreateCompatibleBitmap(hdc_win, w, h)
    gdi32.SelectObject(hdc_mem, hbmp)
    user32.PrintWindow(hwnd, hdc_mem, PW_RENDERFULLCONTENT)

    class BMIH(ctypes.Structure):
        _fields_ = [
            ("biSize", wt.DWORD), ("biWidth", wt.LONG), ("biHeight", wt.LONG),
            ("biPlanes", wt.WORD), ("biBitCount", wt.WORD), ("biCompression", wt.DWORD),
            ("biSizeImage", wt.DWORD), ("biXPelsPerMeter", wt.LONG), ("biYPelsPerMeter", wt.LONG),
            ("biClrUsed", wt.DWORD), ("biClrImportant", wt.DWORD),
        ]

    bmi = BMIH(biSize=ctypes.sizeof(BMIH), biWidth=w, biHeight=-h, biPlanes=1, biBitCount=32)
    buf = (ctypes.c_ubyte * (w * h * 4))()
    gdi32.GetDIBits(hdc_mem, hbmp, 0, h, buf, ctypes.byref(bmi), 0)
    im = Image.frombuffer("RGBA", (w, h), bytes(buf), "raw", "BGRA", 0, 1).convert("RGB")
    gdi32.DeleteObject(hbmp)
    gdi32.DeleteDC(hdc_mem)
    user32.ReleaseDC(hwnd, hdc_win)
    return im


def save_side_by_side(
    im_host: Image.Image,
    im_client: Image.Image,
    label_host: str,
    label_client: str,
    out_path: str,
) -> None:
    os.makedirs(os.path.dirname(os.path.abspath(out_path)), exist_ok=True)
    sbs = Image.new("RGB", (1920, 576), (10, 12, 18))
    sbs.paste(im_host.resize((960, 540), Image.Resampling.LANCZOS), (0, 36))
    sbs.paste(im_client.resize((960, 540), Image.Resampling.LANCZOS), (960, 36))
    dr = ImageDraw.Draw(sbs)
    dr.text((12, 10), label_host, fill=(102, 235, 168))
    dr.text((972, 10), label_client, fill=(125, 211, 252))
    sbs.save(out_path)


def capture_vm_shot(local_out_png: str, vm_host: str, vm_key: str, vm_user: str) -> Image.Image:
    """Trigger Session-1 PrintWindow capture on a remote Hyper-V VM and pull PNG back."""
    if not vm_host or not vm_key:
        raise RuntimeError("VM capture requires --vm-host/--vm-key or SOSO_VM_HOST/SOSO_VM_KEY env vars")
    ps = (
        "Remove-Item C:\\Temp\\vm_shot.png -Force -EA SilentlyContinue; "
        f"schtasks /Create /TN CaptureSOSVm /SC ONCE /ST 00:00 /RU {vm_user} /IT "
        "/TR \"python C:\\Temp\\vm_capture.py C:\\Temp\\vm_shot.png\" /F | Out-Null; "
        "schtasks /Run /TN CaptureSOSVm | Out-Null; "
        "for ($i=0; $i -lt 20; $i++) { if (Test-Path C:\\Temp\\vm_shot.png) { break }; Start-Sleep -Milliseconds 300 }; "
        "if (Test-Path C:\\Temp\\vm_shot.png) { Write-Output 'OK' } else { Write-Output 'MISS' }"
    )
    b64 = base64.b64encode(ps.encode("utf-16-le")).decode("ascii")
    res = subprocess.run(
        ["ssh", "-i", vm_key, "-o", "StrictHostKeyChecking=no", vm_host,
         f"powershell -NoProfile -EncodedCommand {b64}"],
        capture_output=True, text=True, check=True,
    )
    if "OK" not in res.stdout:
        raise RuntimeError(f"VM capture did not produce C:\\Temp\\vm_shot.png: {res.stdout} {res.stderr}")
    subprocess.run(
        ["scp", "-O", "-i", vm_key, "-o", "StrictHostKeyChecking=no",
         f"{vm_host}:C:/Temp/vm_shot.png", local_out_png],
        check=True, capture_output=True,
    )
    return Image.open(local_out_png).convert("RGB")


def main() -> int:
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)

    p_park = sub.add_parser("park")
    p_park.add_argument("--pid", type=int, required=True)
    p_park.add_argument("--x", type=int, default=4800)
    p_park.add_argument("--y", type=int, default=2800)
    p_park.add_argument("--wait", type=float, default=15.0)

    p_launch = sub.add_parser("launch")
    p_launch.add_argument("--exe", required=True)
    p_launch.add_argument("--cwd", required=True)
    p_launch.add_argument("--x", type=int, default=4800)
    p_launch.add_argument("--y", type=int, default=2800)
    p_launch.add_argument("--width", type=int, default=1024)
    p_launch.add_argument("--height", type=int, default=576)

    p_sbs = sub.add_parser("sbs")
    p_sbs.add_argument("--host-pid", type=int, required=True)
    p_sbs.add_argument("--guest-pid", type=int, default=0)
    p_sbs.add_argument("--vm-guest", action="store_true")
    p_sbs.add_argument("--vm-host", default=os.environ.get("SOSO_VM_HOST", ""))
    p_sbs.add_argument("--vm-key", default=os.environ.get("SOSO_VM_KEY", ""))
    p_sbs.add_argument("--vm-user", default=os.environ.get("SOSO_VM_USER", "coop"))
    p_sbs.add_argument("--label-host", required=True)
    p_sbs.add_argument("--label-guest", required=True)
    p_sbs.add_argument("--out", required=True)

    args = ap.parse_args()

    if args.cmd == "launch":
        si = subprocess.STARTUPINFO()
        si.dwFlags |= subprocess.STARTF_USESHOWWINDOW | 0x00000004  # STARTF_USEPOSITION
        si.wShowWindow = SW_SHOWNOACTIVATE
        si.dwX = args.x
        si.dwY = args.y
        game_args = [
            "-screen-fullscreen", "0",
            "-screen-width", str(args.width),
            "-screen-height", str(args.height),
        ]
        proc = subprocess.Popen([args.exe] + game_args, cwd=args.cwd, startupinfo=si)
        # Also actively park as soon as Unity creates its main HWND
        deadline = time.time() + 15.0
        while time.time() < deadline:
            hwnd = find_hwnd_by_pid(proc.pid)
            if hwnd:
                park_off_monitor(hwnd, args.x, args.y)
                break
            time.sleep(0.1)
        print(proc.pid)
        return 0

    if args.cmd == "park":
        deadline = time.time() + args.wait
        hwnd = 0
        while time.time() < deadline:
            hwnd = find_hwnd_by_pid(args.pid)
            if hwnd:
                park_off_monitor(hwnd, args.x, args.y)
                print(f"PARKED pid={args.pid} hwnd={hwnd} pos=({args.x},{args.y})")
                return 0
            time.sleep(0.25)
        print(f"WARN: no window found for pid={args.pid}", file=sys.stderr)
        return 1

    if args.cmd == "sbs":
        h_hwnd = find_hwnd_by_pid(args.host_pid)
        if not h_hwnd:
            raise RuntimeError(f"Host window not found for pid={args.host_pid}")
        im_host = capture_hwnd(h_hwnd)
        if args.vm_guest:
            tmp = args.out + ".vm.png"
            im_guest = capture_vm_shot(tmp, args.vm_host, args.vm_key, args.vm_user)
            try:
                os.remove(tmp)
            except OSError:
                pass
        else:
            g_hwnd = find_hwnd_by_pid(args.guest_pid)
            if not g_hwnd:
                raise RuntimeError(f"Guest window not found for pid={args.guest_pid}")
            im_guest = capture_hwnd(g_hwnd)
        save_side_by_side(im_host, im_guest, args.label_host, args.label_guest, args.out)
        print(f"SAVED {args.out}")
        return 0

    return 0


if __name__ == "__main__":
    sys.exit(main())
