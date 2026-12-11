#!/usr/bin/env python3
"""
Interactive Block II Apollo DSKY GUI launcher and HTTP-to-Renode bridge.

Zero external dependencies (Python 3 standard library only). Spawns Renode
running the Block II AGC model in real-time (1x wall-clock) mode, bridges the
DSKY loopback TCP channel to a local HTTP/JSON endpoint, and opens the
photorealistic Apollo DSKY web interface.
"""

import argparse
import functools
import json
import os
import shutil
import signal
import socket
import subprocess
import sys
import threading
import time
import urllib.parse
import webbrowser
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


REPO_ROOT = Path(__file__).resolve().parent.parent
GUI_HTML_PATH = Path(__file__).resolve().parent / "index.html"


def find_renode_binary(explicit: str | None) -> str:
    candidates = []
    if explicit:
        candidates.append(explicit)
    if os.environ.get("RENODE_BIN"):
        candidates.append(os.environ["RENODE_BIN"])
    which_renode = shutil.which("renode")
    if which_renode:
        candidates.append(which_renode)
    candidates.extend([
        str(Path.home() / ".local" / "opt" / "renode" / "renode"),
        "/opt/renode/renode",
        "/usr/local/bin/renode",
    ])
    for candidate in candidates:
        if candidate and Path(candidate).is_file() and os.access(candidate, os.X_OK):
            return str(Path(candidate).resolve())
    raise FileNotFoundError(
        "Could not locate Renode binary. Pass --renode /path/to/renode or set RENODE_BIN."
    )


def pick_free_port(preferred: int) -> int:
    for port in range(preferred, preferred + 50):
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            try:
                sock.bind(("127.0.0.1", port))
                return port
            except OSError:
                continue
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def is_wsl() -> bool:
    if os.environ.get("WSL_DISTRO_NAME") or os.environ.get("WSL_INTEROP"):
        return True
    try:
        return "microsoft" in Path("/proc/version").read_text(errors="ignore").lower()
    except OSError:
        return False


def open_browser(url: str) -> None:
    if is_wsl():
        cmd_exe = shutil.which("cmd.exe") or "/mnt/c/WINDOWS/system32/cmd.exe"
        if Path(cmd_exe).is_file():
            try:
                subprocess.Popen(
                    [cmd_exe, "/c", "start", "", url],
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                )
                return
            except OSError:
                pass
    try:
        webbrowser.open(url, new=2)
    except Exception:
        pass


class RenodeDskyBridge:
    """Thread-safe persistent line-protocol client for Renode DSKY remote server."""

    def __init__(self, host: str, port: int) -> None:
        self.host = host
        self.port = port
        self._lock = threading.Lock()
        self._sock: socket.socket | None = None
        self._file = None

    def close(self) -> None:
        with self._lock:
            self._close_locked()

    def _close_locked(self) -> None:
        if self._file is not None:
            try:
                self._file.close()
            except OSError:
                pass
            self._file = None
        if self._sock is not None:
            try:
                self._sock.close()
            except OSError:
                pass
            self._sock = None

    def _ensure_connected_locked(self) -> None:
        if self._sock is not None and self._file is not None:
            return
        sock = socket.create_connection((self.host, self.port), timeout=6.0)
        sock.settimeout(6.0)
        self._sock = sock
        self._file = sock.makefile("r", encoding="utf-8", errors="replace")

    def request(self, line: str) -> str:
        payload = (line.strip() + "\n").encode("utf-8")
        with self._lock:
            last_err: Exception | None = None
            for _ in range(2):
                try:
                    self._ensure_connected_locked()
                    assert self._sock is not None and self._file is not None
                    self._sock.sendall(payload)
                    resp = self._file.readline()
                    if not resp:
                        raise ConnectionResetError("EOF from Renode DSKY bridge")
                    return resp.rstrip("\r\n")
                except (OSError, ConnectionError) as exc:
                    last_err = exc
                    self._close_locked()
            raise ConnectionError(f"Failed communicating with Renode DSKY bridge: {last_err}")


KNOWN_ROM_METADATA = {
    "Luminary099.bin": ("Apollo 11 LM — Luminary 099", "Flight Software"),
    "Validation.bin": ("VirtualAGC Block II ISA Self-Check", "Validation"),
    "math_and_banking.bin": ("Unit Test: Math & Banking", "Unit Tests"),
    "timers_and_rupts.bin": ("Unit Test: Timers & Interrupts", "Unit Tests"),
    "loop_smoke.bin": ("Unit Test: Loop Smoke", "Unit Tests"),
}


def build_rom_catalog(initial_rom_path: Path | None) -> tuple[list[dict], dict[str, Path], str, str]:
    catalog: list[dict] = []
    paths: dict[str, Path] = {}
    seen_resolved: dict[Path, str] = {}

    def register(rom_id: str, path: Path, label: str, category: str) -> str:
        resolved = path.resolve()
        if resolved in seen_resolved:
            return seen_resolved[resolved]
        unique_id = rom_id
        suffix = 2
        while unique_id in paths:
            unique_id = f"{rom_id}#{suffix}"
            suffix += 1
        catalog.append({
            "id": unique_id,
            "name": resolved.name,
            "label": label,
            "category": category,
        })
        paths[unique_id] = resolved
        seen_resolved[resolved] = unique_id
        return unique_id

    for name in ("Luminary099.bin", "Validation.bin"):
        candidate = REPO_ROOT / "roms" / name
        if candidate.is_file():
            label, category = KNOWN_ROM_METADATA[name]
            register(name, candidate, label, category)

    roms_dir = REPO_ROOT / "roms"
    if roms_dir.is_dir():
        for candidate in sorted(roms_dir.glob("*.bin")):
            label, category = KNOWN_ROM_METADATA.get(
                candidate.name, (f"Core Rope: {candidate.stem}", "Flight Software")
            )
            register(candidate.name, candidate, label, category)

    asm_dir = REPO_ROOT / "tests" / "asm"
    if asm_dir.is_dir():
        for candidate in sorted(asm_dir.glob("*.bin")):
            label, category = KNOWN_ROM_METADATA.get(
                candidate.name, (f"Unit Test: {candidate.stem}", "Unit Tests")
            )
            register(f"asm/{candidate.name}", candidate, label, category)

    if initial_rom_path is not None:
        resolved_initial = initial_rom_path.resolve()
        active_id = seen_resolved.get(resolved_initial)
        if active_id is None:
            active_id = register(resolved_initial.name, resolved_initial, resolved_initial.name, "Custom")
        active_name = resolved_initial.name
    else:
        active_id = ""
        active_name = ""

    return catalog, paths, active_id, active_name


class BridgeState:
    """Thread-safe active ROM and whitelisted core-rope catalog state."""

    def __init__(
        self,
        catalog: list[dict],
        paths: dict[str, Path],
        active_rom_id: str,
        active_rom_name: str,
        can_switch_rom: bool,
    ) -> None:
        self._lock = threading.Lock()
        self._catalog = catalog
        self._paths = paths
        self._active_rom_id = active_rom_id
        self._active_rom_name = active_rom_name
        self.can_switch_rom = can_switch_rom

    def info_dict(self) -> dict:
        with self._lock:
            return {
                "rom": self._active_rom_name,
                "romId": self._active_rom_id,
                "canSwitchRom": self.can_switch_rom,
                "roms": list(self._catalog),
            }

    def resolve_rom(self, rom_id: str) -> tuple[dict, Path] | None:
        if not rom_id:
            return None
        with self._lock:
            if rom_id in self._paths:
                for entry in self._catalog:
                    if entry["id"] == rom_id:
                        return entry, self._paths[rom_id]
            matches = [entry for entry in self._catalog if entry["name"] == rom_id]
            if len(matches) == 1:
                entry = matches[0]
                return entry, self._paths[entry["id"]]
            return None

    def set_active(self, rom_id: str, rom_name: str) -> None:
        with self._lock:
            self._active_rom_id = rom_id
            self._active_rom_name = rom_name


class DskyHttpHandler(BaseHTTPRequestHandler):
    def __init__(self, *args, bridge: RenodeDskyBridge, state: BridgeState, **kwargs) -> None:
        self.bridge = bridge
        self.state = state
        super().__init__(*args, **kwargs)

    def log_message(self, format: str, *args) -> None:
        # Suppress noisy per-poll HTTP logs at 25 Hz
        pass

    def _send_json(self, status: int, body: bytes | str) -> None:
        data = body.encode("utf-8") if isinstance(body, str) else body
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def _read_json_body(self) -> dict:
        length = int(self.headers.get("Content-Length", "0") or "0")
        if length <= 0:
            return {}
        raw = self.rfile.read(min(length, 4096))
        try:
            return json.loads(raw.decode("utf-8"))
        except json.JSONDecodeError:
            return {}

    def do_GET(self) -> None:
        parsed = urllib.parse.urlparse(self.path)
        if parsed.path in ("/", "/index.html"):
            html = GUI_HTML_PATH.read_bytes()
            self.send_response(HTTPStatus.OK)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Cache-Control", "no-store")
            self.send_header("Content-Length", str(len(html)))
            self.end_headers()
            self.wfile.write(html)
            return

        if parsed.path == "/api/info":
            self._send_json(HTTPStatus.OK, json.dumps(self.state.info_dict()))
            return

        if parsed.path == "/api/state":
            try:
                state_json = self.bridge.request("STATE")
                self._send_json(HTTPStatus.OK, state_json)
            except Exception as exc:
                self._send_json(HTTPStatus.SERVICE_UNAVAILABLE, json.dumps({"error": str(exc)}))
            return

        self.send_error(HTTPStatus.NOT_FOUND)

    def do_POST(self) -> None:
        parsed = urllib.parse.urlparse(self.path)
        if parsed.path == "/api/key":
            body = self._read_json_body()
            key = str(body.get("key", "")).strip()
            if not key or "\n" in key or "\r" in key:
                self._send_json(HTTPStatus.BAD_REQUEST, json.dumps({"error": "Invalid key"}))
                return
            try:
                resp = self.bridge.request(f"KEY {key}")
                if resp.startswith("ERR"):
                    self._send_json(HTTPStatus.BAD_REQUEST, json.dumps({"error": resp}))
                else:
                    self._send_json(HTTPStatus.OK, json.dumps({"ok": True}))
            except Exception as exc:
                self._send_json(HTTPStatus.SERVICE_UNAVAILABLE, json.dumps({"error": str(exc)}))
            return

        if parsed.path == "/api/keys":
            body = self._read_json_body()
            seq = "".join(str(body.get("sequence", "")).split())
            if not seq or "\n" in seq or "\r" in seq or len(seq) > 64:
                self._send_json(HTTPStatus.BAD_REQUEST, json.dumps({"error": "Invalid key sequence"}))
                return
            try:
                resp = self.bridge.request(f"KEYS {seq}")
                if resp.startswith("ERR"):
                    self._send_json(HTTPStatus.BAD_REQUEST, json.dumps({"error": resp}))
                else:
                    self._send_json(HTTPStatus.OK, json.dumps({"ok": True}))
            except Exception as exc:
                self._send_json(HTTPStatus.SERVICE_UNAVAILABLE, json.dumps({"error": str(exc)}))
            return

        if parsed.path == "/api/pro":
            body = self._read_json_body()
            pressed = bool(body.get("pressed", False))
            try:
                resp = self.bridge.request("PRO DOWN" if pressed else "PRO UP")
                self._send_json(HTTPStatus.OK, json.dumps({"ok": resp == "OK"}))
            except Exception as exc:
                self._send_json(HTTPStatus.SERVICE_UNAVAILABLE, json.dumps({"error": str(exc)}))
            return

        if parsed.path == "/api/seu":
            try:
                resp = self.bridge.request("SEU")
                if resp.startswith("ERR"):
                    self._send_json(HTTPStatus.BAD_REQUEST, json.dumps({"error": resp}))
                else:
                    self._send_json(HTTPStatus.OK, json.dumps({"ok": True}))
            except Exception as exc:
                self._send_json(HTTPStatus.SERVICE_UNAVAILABLE, json.dumps({"error": str(exc)}))
            return

        if parsed.path == "/api/speed":
            body = self._read_json_body()
            fast = bool(body.get("fast", False))
            try:
                resp = self.bridge.request("SPEED fast" if fast else "SPEED realtime")
                if resp.startswith("ERR"):
                    self._send_json(HTTPStatus.BAD_REQUEST, json.dumps({"error": resp}))
                else:
                    self._send_json(HTTPStatus.OK, json.dumps({"ok": True, "fast": fast}))
            except Exception as exc:
                self._send_json(HTTPStatus.SERVICE_UNAVAILABLE, json.dumps({"error": str(exc)}))
            return

        if parsed.path == "/api/load-rom":
            if not self.state.can_switch_rom:
                self._send_json(
                    HTTPStatus.BAD_REQUEST,
                    json.dumps({"error": "ROM switching is disabled in --connect mode"}),
                )
                return
            body = self._read_json_body()
            rom_id = str(body.get("rom", "")).strip()
            resolved = self.state.resolve_rom(rom_id)
            if resolved is None:
                self._send_json(
                    HTTPStatus.BAD_REQUEST,
                    json.dumps({"error": f"Unknown or non-whitelisted ROM: {rom_id}"}),
                )
                return
            entry, rom_path = resolved
            try:
                resp = self.bridge.request(f"LOADROM {rom_path}")
                if resp.startswith("ERR"):
                    self._send_json(HTTPStatus.BAD_REQUEST, json.dumps({"error": resp}))
                else:
                    self.state.set_active(entry["id"], entry["name"])
                    self._send_json(
                        HTTPStatus.OK,
                        json.dumps({"ok": True, "rom": entry["name"], "romId": entry["id"]}),
                    )
            except Exception as exc:
                self._send_json(HTTPStatus.SERVICE_UNAVAILABLE, json.dumps({"error": str(exc)}))
            return

        if parsed.path == "/api/reset":
            try:
                resp = self.bridge.request("RESET")
                if resp.startswith("ERR"):
                    self._send_json(HTTPStatus.BAD_REQUEST, json.dumps({"error": resp}))
                else:
                    self._send_json(HTTPStatus.OK, json.dumps({"ok": True}))
            except Exception as exc:
                self._send_json(HTTPStatus.SERVICE_UNAVAILABLE, json.dumps({"error": str(exc)}))
            return

        self.send_error(HTTPStatus.NOT_FOUND)


def wait_for_bridge(host: str, port: int, proc: subprocess.Popen | None, timeout_s: float = 25.0) -> None:
    deadline = time.monotonic() + timeout_s
    while time.monotonic() < deadline:
        if proc is not None and proc.poll() is not None:
            raise RuntimeError(f"Renode exited unexpectedly with code {proc.returncode}")
        try:
            with socket.create_connection((host, port), timeout=0.5):
                return
        except OSError:
            time.sleep(0.15)
    raise TimeoutError(f"Timed out waiting for Renode DSKY bridge on {host}:{port}")


def main() -> int:
    parser = argparse.ArgumentParser(description="Interactive Apollo Block II DSKY GUI for Renode")
    parser.add_argument(
        "--rom",
        default=str(REPO_ROOT / "roms" / "Luminary099.bin"),
        help="Core rope .bin image to load (default: roms/Luminary099.bin)",
    )
    parser.add_argument("--port", type=int, default=8080, help="Local HTTP GUI port (default: 8080)")
    parser.add_argument(
        "--dsky-port",
        type=int,
        default=19697,
        help="Renode loopback DSKY TCP bridge port (default: 19697)",
    )
    parser.add_argument("--renode", default=None, help="Path to Renode executable")
    parser.add_argument(
        "--connect",
        default=None,
        help="Connect to an already-running Renode DSKY server as HOST:PORT instead of launching Renode",
    )
    parser.add_argument("--no-browser", action="store_true", help="Do not open a browser window automatically")
    args = parser.parse_args()

    renode_proc: subprocess.Popen | None = None
    if args.connect:
        host, _, port_str = args.connect.partition(":")
        dsky_host = host or "127.0.0.1"
        dsky_port = int(port_str or args.dsky_port)
        rom_label = f"External ({dsky_host}:{dsky_port})"
        catalog, paths, _, _ = build_rom_catalog(None)
        bridge_state = BridgeState(catalog, paths, "", rom_label, can_switch_rom=False)
    else:
        rom_path = Path(args.rom)
        if not rom_path.is_absolute():
            rom_path = (Path.cwd() / rom_path).resolve()
        if not rom_path.is_file():
            print(f"Error: ROM image not found: {rom_path}", file=sys.stderr)
            return 1

        renode_bin = find_renode_binary(args.renode)
        dsky_host = "127.0.0.1"
        dsky_port = pick_free_port(args.dsky_port)
        rom_label = rom_path.name
        catalog, paths, active_id, active_name = build_rom_catalog(rom_path)
        bridge_state = BridgeState(catalog, paths, active_id, active_name, can_switch_rom=True)

        agc_resc = REPO_ROOT / "scripts" / "agc.resc"
        mon_cmd = (
            f"i @{agc_resc}; "
            f"sysbus.cpu LoadCoreRope @{rom_path}; "
            f"sysbus.dsky StartRemoteServer {dsky_port}; "
            f"start"
        )
        print(f"Starting Renode ({rom_label})...")
        renode_proc = subprocess.Popen(
            [renode_bin, "--disable-xwt", "--console", "--plain", "-e", mon_cmd],
            cwd=str(REPO_ROOT),
            stdin=subprocess.PIPE,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )

    try:
        wait_for_bridge(dsky_host, dsky_port, renode_proc)
    except Exception as exc:
        print(f"Error: {exc}", file=sys.stderr)
        if renode_proc is not None and renode_proc.poll() is None:
            renode_proc.terminate()
            renode_proc.wait(timeout=5)
        return 1

    bridge = RenodeDskyBridge(dsky_host, dsky_port)
    http_port = pick_free_port(args.port)
    handler_cls = functools.partial(DskyHttpHandler, bridge=bridge, state=bridge_state)
    httpd = ThreadingHTTPServer(("127.0.0.1", http_port), handler_cls)

    url = f"http://127.0.0.1:{http_port}/"
    print(f"Apollo DSKY GUI ready at: {url}")
    print("Press Ctrl+C to stop.")

    if not args.no_browser:
        open_browser(url)

    stop_event = threading.Event()

    def handle_signal(_signum, _frame) -> None:
        stop_event.set()
        threading.Thread(target=httpd.shutdown, daemon=True).start()

    signal.signal(signal.SIGINT, handle_signal)
    signal.signal(signal.SIGTERM, handle_signal)

    try:
        httpd.serve_forever(poll_interval=0.25)
    finally:
        httpd.server_close()
        bridge.close()
        if renode_proc is not None and renode_proc.poll() is None:
            if renode_proc.stdin is not None:
                try:
                    renode_proc.stdin.write(b"\nq\n")
                    renode_proc.stdin.flush()
                    renode_proc.stdin.close()
                except OSError:
                    pass
            try:
                renode_proc.wait(timeout=3)
            except subprocess.TimeoutExpired:
                renode_proc.terminate()
                try:
                    renode_proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    renode_proc.kill()
                    renode_proc.wait()

    return 0


if __name__ == "__main__":
    sys.exit(main())
