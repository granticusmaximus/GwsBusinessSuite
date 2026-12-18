#!/usr/bin/env python3
"""
On-demand gate for Ollama on macOS (04-12-26, Grant: models spun up only when called, never left
running to drain the battery).

Listens on 127.0.0.1:11435 (exposed to the GWS server through Tailscale Serve as :11434) and on
127.0.0.1:11434 (the Mac app's own SentinelGPT, Camera Watch and agent relay). When a request
arrives and no Ollama is running, it starts `ollama serve` on 127.0.0.1:11436, waits until it
answers, and forwards the request; after IDLE_SECONDS (3 minutes) with no requests it stops
that server again, and models unload after OLLAMA_KEEP_ALIVE (2 minutes). Short on purpose:
Camera Watch calls the vision model every 10 minutes, so Ollama stops between its rounds. It never stops a server it didn't start: if
the Ollama app already serves on 11434, that one is used.

Low Power Mode turns the server's requests (port 11435) away with HTTP 503, so GwsBusinessSuite
fails over to the AI droplet; the Mac's own apps are always served. Battery alone doesn't pause it.
"""

from __future__ import annotations

import base64
import http.client
import http.server
import json
import os
import random
import shutil
import subprocess
import tempfile
import threading
import time

LISTEN_HOST = os.environ.get("OLLAMA_GATE_HOST", "127.0.0.1")
LISTEN_PORT = int(os.environ.get("OLLAMA_GATE_PORT", "11435"))
LOCAL_PORT = int(os.environ.get("OLLAMA_LOCAL_PORT", "11434"))
MANAGED_PORT = int(os.environ.get("OLLAMA_MANAGED_PORT", "11436"))
IDLE_SECONDS = int(os.environ.get("OLLAMA_IDLE_SECONDS", "180"))
KEEP_ALIVE = os.environ.get("OLLAMA_KEEP_ALIVE", "2m")
OLLAMA_BIN = next((p for p in ("/usr/local/bin/ollama", "/opt/homebrew/bin/ollama",
                               "/Applications/Ollama.app/Contents/Resources/ollama") if os.path.exists(p)), "ollama")
POWER_CACHE_SECONDS = 5.0

_power_lock = threading.Lock()
_last_check = 0.0
_allow_serving = True
_reason = "Serving"


def check_power_state() -> tuple[bool, str]:
    global _last_check, _allow_serving, _reason
    now = time.monotonic()
    with _power_lock:
        if now - _last_check < POWER_CACHE_SECONDS:
            return _allow_serving, _reason

    # 04-12-26 (Grant): battery doesn't pause the Mac any more; only Low Power Mode does, on
    # either power source, since that's the Mac's own "save power" switch.
    allow = True
    reason = "Serving"
    try:
        pm = subprocess.check_output(["pmset", "-g"], text=True, timeout=2)
        for line in pm.splitlines():
            if "lowpowermode" in line and line.strip().endswith("1"):
                allow = False
                reason = "Low Power Mode"
                break
    except Exception:
        allow = True
        reason = "Unknown (fail-open)"

    with _power_lock:
        _last_check = now
        _allow_serving = allow
        _reason = reason
    return allow, reason


GATE_LOG = os.path.expanduser("~/Library/Logs/GWS Business Suite/ollama-gate.log")


def gate_log(message: str):
    """When Ollama starts and stops, and what woke it (restarts past 256 KB)."""
    try:
        os.makedirs(os.path.dirname(GATE_LOG), exist_ok=True)
        if os.path.exists(GATE_LOG) and os.path.getsize(GATE_LOG) > 256 * 1024:
            os.remove(GATE_LOG)
        with open(GATE_LOG, "a") as out:
            out.write(time.strftime("%d-%m-%y %H:%M:%S ") + message + "\n")
    except OSError:
        pass


_server_lock = threading.Lock()
_mflux_lock = threading.Lock()
_managed: subprocess.Popen | None = None
_local_bound = False
_inflight = 0
_last_activity = time.monotonic()

# Local Apple Silicon MLX image generation (mflux, MIT license, zero idle RAM).
# Only Apache 2.0 commercial-safe models are exposed by default so every generated blog hero is
# cleared for commercial publication on grantwatson.dev.
MFLUX_SEARCH_DIRS = [
    os.environ.get("MFLUX_BIN_DIR", ""),
    os.path.expanduser("~/.local/share/gws-mflux/venv/bin"),
    os.path.expanduser("~/.local/bin"),
    "/opt/homebrew/bin",
    "/usr/local/bin",
]

MFLUX_MODELS: dict[str, dict[str, object]] = {
    "mflux/flux2-klein-4b": {
        "binary": "mflux-generate-flux2",
        "model_arg": "flux2-klein-4b",
        "default_steps": 4,
        "size_bytes": 4_400_000_000,
        "family": "flux2-klein",
    },
    "mflux/z-image-turbo": {
        "binary": "mflux-generate-z-image-turbo",
        "model_arg": None,
        "default_steps": 8,
        "size_bytes": 5_800_000_000,
        "family": "z-image-turbo",
    },
    "mflux/flux-schnell": {
        "binary": "mflux-generate",
        "model_arg": "schnell",
        "default_steps": 4,
        "size_bytes": 6_900_000_000,
        "family": "flux-schnell",
    },
}


def _find_mflux_binary(binary_name: str) -> str | None:
    for directory in MFLUX_SEARCH_DIRS:
        if not directory:
            continue
        candidate = os.path.join(directory, binary_name)
        if os.path.isfile(candidate) and os.access(candidate, os.X_OK):
            return candidate
    return shutil.which(binary_name)


def available_mflux_models() -> list[dict[str, object]]:
    found: list[dict[str, object]] = []
    for name, spec in MFLUX_MODELS.items():
        binary = _find_mflux_binary(str(spec["binary"]))
        if binary:
            found.append({"name": name, "binary": binary, **spec})
    return found


def _default_mflux_quantize() -> int:
    override = os.environ.get("MFLUX_QUANTIZE", "").strip()
    if override in ("4", "6", "8"):
        return int(override)
    try:
        mem_bytes = int(subprocess.check_output(["sysctl", "-n", "hw.memsize"], text=True, timeout=2).strip())
        # 24 GB+ unified memory Macs comfortably handle 8-bit FLUX.2 Klein (~4.4 GB) with higher fidelity.
        if mem_bytes >= 24 * 1024 * 1024 * 1024:
            return 8
    except Exception:
        pass
    return 4


def _clamp_dimension(value: object, fallback: int) -> int:
    try:
        n = int(value) if value is not None else fallback
    except (TypeError, ValueError):
        n = fallback
    n = max(256, min(1536, n))
    return max(256, (n // 16) * 16)


def _clamp_steps(value: object, fallback: int) -> int:
    try:
        n = int(value) if value is not None else fallback
    except (TypeError, ValueError):
        n = fallback
    return max(1, min(30, n))


def merge_mflux_tags(raw_tags_body: bytes) -> bytes:
    """Append locally available mflux Apple MLX image models into an Ollama /api/tags payload."""
    installed = available_mflux_models()
    if not installed:
        return raw_tags_body
    try:
        parsed = json.loads(raw_tags_body.decode("utf-8"))
        if not isinstance(parsed, dict):
            parsed = {"models": []}
    except Exception:
        parsed = {"models": []}
    models = parsed.get("models")
    if not isinstance(models, list):
        models = []
        parsed["models"] = models
    existing = {str(m.get("name", "")).lower() for m in models if isinstance(m, dict)}
    quant = _default_mflux_quantize()
    for spec in installed:
        name = str(spec["name"])
        if name.lower() in existing:
            continue
        models.append({
            "name": name,
            "model": name,
            "size": int(spec["size_bytes"]),
            "digest": f"mflux-{spec['family']}-q{quant}",
            "details": {
                "format": "mlx",
                "family": str(spec["family"]),
                "families": [str(spec["family"]), "image"],
                "quantization_level": f"Q{quant}",
            },
        })
    return json.dumps(parsed).encode("utf-8")


def run_mflux_generate(payload: dict) -> tuple[int, bytes]:
    model_name = str(payload.get("model") or "").strip()
    spec = MFLUX_MODELS.get(model_name)
    if spec is None:
        return 404, json.dumps({"error": f"Unknown mflux model '{model_name}'."}).encode("utf-8")
    binary = _find_mflux_binary(str(spec["binary"]))
    if not binary:
        return 404, json.dumps({
            "error": f"'{spec['binary']}' is not installed on this Mac. Install mflux into ~/.local/share/gws-mflux/venv."
        }).encode("utf-8")

    prompt = str(payload.get("prompt") or "").strip()
    if not prompt:
        return 400, json.dumps({"error": "Image generation prompt is required."}).encode("utf-8")

    options = payload.get("options") if isinstance(payload.get("options"), dict) else {}
    width = _clamp_dimension(payload.get("width", options.get("width")), 1344)
    height = _clamp_dimension(payload.get("height", options.get("height")), 768)
    steps = _clamp_steps(payload.get("steps", options.get("steps")), int(spec["default_steps"]))
    raw_seed = payload.get("seed", options.get("seed"))
    try:
        seed = int(raw_seed) if raw_seed is not None else random.randint(1, 2_147_483_647)
    except (TypeError, ValueError):
        seed = random.randint(1, 2_147_483_647)
    quant = _default_mflux_quantize()

    tmp_dir = tempfile.mkdtemp(prefix="gws-mflux-")
    output_path = os.path.join(tmp_dir, "hero.png")
    cmd = [binary]
    if spec.get("model_arg"):
        cmd.extend(["--model", str(spec["model_arg"])])
    cmd.extend([
        "--prompt", prompt,
        "--width", str(width),
        "--height", str(height),
        "--steps", str(steps),
        "--seed", str(seed),
        "--quantize", str(quant),
        "--output", output_path,
    ])

    started = time.monotonic()
    try:
        with _mflux_lock:
            gate_log(f"Running {model_name} ({width}x{height}, {steps} steps, q{quant}, seed={seed}).")
            proc = subprocess.run(
                cmd,
                capture_output=True,
                text=True,
                timeout=600,
                env=dict(os.environ, TOKENIZERS_PARALLELISM="false"),
            )
            if proc.returncode != 0 or not os.path.isfile(output_path):
                detail = (proc.stderr or proc.stdout or "").strip()
                if len(detail) > 600:
                    detail = detail[-600:]
                gate_log(f"mflux failed ({proc.returncode}): {detail}")
                return 500, json.dumps({
                    "error": f"mflux ({model_name}) failed (exit {proc.returncode}): {detail}"
                }).encode("utf-8")
            with open(output_path, "rb") as img_file:
                img_b64 = base64.b64encode(img_file.read()).decode("ascii")
        elapsed_ms = int((time.monotonic() - started) * 1000)
        gate_log(f"Rendered {model_name} ({width}x{height}) in {elapsed_ms} ms.")
        return 200, json.dumps({
            "model": model_name,
            "image": img_b64,
            "done": True,
            "seed": seed,
            "width": width,
            "height": height,
            "steps": steps,
            "total_duration": elapsed_ms * 1_000_000,
        }).encode("utf-8")
    except subprocess.TimeoutExpired:
        gate_log(f"mflux timed out after 600s for {model_name}.")
        return 504, json.dumps({"error": f"mflux ({model_name}) timed out after 10 minutes."}).encode("utf-8")
    except Exception as exc:
        gate_log(f"mflux error for {model_name}: {exc}")
        return 500, json.dumps({"error": f"mflux error: {exc}"}).encode("utf-8")
    finally:
        shutil.rmtree(tmp_dir, ignore_errors=True)


def _answers(port: int) -> bool:
    try:
        conn = http.client.HTTPConnection("127.0.0.1", port, timeout=1.5)
        conn.request("GET", "/api/version")
        ok = conn.getresponse().status == 200
        conn.close()
        return ok
    except Exception:
        return False


# Health checks (the GWS server asks every 5 s for /api/version, every minute for /api/tags) must
# neither start Ollama nor keep it running, or it never stops. While no server runs the gate
# answers them itself, the model list from the last one a running server gave (TAGS_CACHE).
PASSIVE_PATHS = {"/api/version", "/api/tags", "/api/ps", "/"}
TAGS_CACHE = os.path.expanduser("~/.ollama/gws-gate-tags.json")
_cached_version = b'{"version":"0.0.0"}'


def running_port() -> int | None:
    """A running Ollama's port, without starting one."""
    if not _local_bound and _answers(LOCAL_PORT):
        return LOCAL_PORT
    if _managed is not None and _managed.poll() is None and _answers(MANAGED_PORT):
        return MANAGED_PORT
    return None


_waking: str | None = None


def upstream_port() -> int:
    """The port of a running Ollama, starting one on MANAGED_PORT if none is running."""
    global _managed
    # The Ollama app holds 11434 when it runs; then this gate couldn't bind it, and that server is used.
    if not _local_bound and _answers(LOCAL_PORT):
        return LOCAL_PORT
    with _server_lock:
        if _managed is not None and _managed.poll() is None and _answers(MANAGED_PORT):
            return MANAGED_PORT
        if _managed is None or _managed.poll() is not None:
            env = dict(os.environ, OLLAMA_HOST=f"127.0.0.1:{MANAGED_PORT}", OLLAMA_KEEP_ALIVE=KEEP_ALIVE)
            _managed = subprocess.Popen([OLLAMA_BIN, "serve"], env=env,
                                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            gate_log(f"Started Ollama for {_waking or 'a request'}.")
        for _ in range(80):
            if _answers(MANAGED_PORT):
                return MANAGED_PORT
            if _managed.poll() is not None:
                break
            time.sleep(0.5)
    raise ConnectionError("Ollama didn't start")


def gate_status() -> bytes:
    """/gate/status (12-12-26, model upkeep): whether Ollama is already up, whether the Mac is on
    charge and how much disk is free, so the server only re-pulls a changed model while the Mac is
    charging and its Ollama is running anyway. Never starts Ollama."""
    on_charge = False
    try:
        batt = subprocess.check_output(["pmset", "-g", "batt"], text=True, timeout=2)
        on_charge = "AC Power" in batt.splitlines()[0] if batt else False
    except Exception:
        on_charge = False
    try:
        free = shutil.disk_usage(os.path.expanduser("~/.ollama")).free
    except OSError:
        free = 0
    allow, reason = check_power_state()
    mflux_list = [str(m["name"]) for m in available_mflux_models()]
    return json.dumps({"running": running_port() is not None, "onCharge": on_charge,
                       "freeBytes": free, "serving": allow, "reason": reason,
                       "mflux": {"installed": len(mflux_list) > 0, "models": mflux_list,
                                 "quantize": _default_mflux_quantize()}}).encode("utf-8")


def _reap_idle():
    """Stops the server this gate started once nothing has used it for IDLE_SECONDS."""
    global _managed
    while True:
        time.sleep(30)
        with _server_lock:
            if (_managed is not None and _managed.poll() is None and _inflight == 0
                    and time.monotonic() - _last_activity > IDLE_SECONDS):
                gate_log(f"Stopped Ollama after {IDLE_SECONDS // 60} idle minutes.")
                _managed.terminate()
                try:
                    _managed.wait(timeout=15)
                except subprocess.TimeoutExpired:
                    _managed.kill()
                _managed = None


def _read_request_body(rfile, headers) -> bytes | None:
    te = headers.get("Transfer-Encoding", "").lower()
    if "chunked" in te:
        chunks = []
        while True:
            line = rfile.readline().strip()
            if not line:
                break
            chunk_size = int(line.split(b";", 1)[0], 16)
            if chunk_size == 0:
                while True:
                    trailer = rfile.readline()
                    if not trailer or trailer in (b"\r\n", b"\n"):
                        break
                break
            chunks.append(rfile.read(chunk_size))
            rfile.read(2)
        return b"".join(chunks)
    content_length = int(headers.get("Content-Length", "0") or "0")
    return rfile.read(content_length) if content_length > 0 else None


class PowerGateHandler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    # True on the Tailscale-facing port, whose requests Low Power Mode turns away.
    remote = True

    def log_message(self, format, *args):
        # Quiet unless debugging
        pass

    def _cors_origin(self) -> str | None:
        origin = (self.headers.get("Origin") or "").strip()
        if not origin:
            return None
        if origin in ("https://admin.gwsapp.net", "https://gwsapp.net") or origin.startswith(("http://localhost:", "http://127.0.0.1:", "https://localhost:")):
            return origin
        return None

    def _reply(self, status: int, body: bytes):
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        cors = self._cors_origin()
        if cors:
            self.send_header("Access-Control-Allow-Origin", cors)
            self.send_header("Access-Control-Allow-Headers", "Content-Type")
            self.send_header("Access-Control-Allow-Methods", "GET, POST, PUT, DELETE, OPTIONS")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Connection", "close")
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(body)

    def do_OPTIONS(self):
        self.send_response(204)
        cors = self._cors_origin()
        if cors:
            self.send_header("Access-Control-Allow-Origin", cors)
            self.send_header("Access-Control-Allow-Headers", "Content-Type")
            self.send_header("Access-Control-Allow-Methods", "GET, POST, PUT, DELETE, OPTIONS")
        self.send_header("Content-Length", "0")
        self.send_header("Connection", "close")
        self.end_headers()

    def _handle_request(self):
        global _inflight, _last_activity, _cached_version
        path = self.path.split("?", 1)[0]
        if self.command == "GET" and path == "/gate/status":
            return self._reply(200, gate_status())
        passive = self.command in ("GET", "HEAD") and path in PASSIVE_PATHS
        if passive and running_port() is None:
            if path == "/api/tags":
                try:
                    with open(TAGS_CACHE, "rb") as cached:
                        return self._reply(200, merge_mflux_tags(cached.read()))
                except OSError:
                    passive = False  # No list saved yet: start the server once to get one.
            elif path == "/api/ps":
                return self._reply(200, b'{"models":[]}')
            else:
                return self._reply(200, _cached_version if path == "/api/version" else b'"Ollama is running"')
        allow, reason = check_power_state() if self.remote else (True, "Local")
        if not allow:
            body = json.dumps({"error": f"Mac Ollama gate paused ({reason}); failing over to AI droplet."}).encode("utf-8")
            self.send_response(503, "Service Unavailable")
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Connection", "close")
            self.end_headers()
            self.wfile.write(body)
            return

        req_body = _read_request_body(self.rfile, self.headers)

        # Serve virtual mflux/* Apple MLX image models directly without waking Ollama.
        if self.command == "POST" and path in ("/api/generate", "/api/show") and req_body:
            try:
                parsed_req = json.loads(req_body.decode("utf-8"))
            except Exception:
                parsed_req = None
            if isinstance(parsed_req, dict):
                requested_model = str(parsed_req.get("model") or parsed_req.get("name") or "").strip()
                if requested_model.startswith("mflux/"):
                    if path == "/api/show":
                        spec = MFLUX_MODELS.get(requested_model)
                        if spec is None:
                            return self._reply(404, json.dumps({"error": f"Unknown model '{requested_model}'."}).encode("utf-8"))
                        return self._reply(200, json.dumps({
                            "capabilities": ["image"],
                            "details": {"format": "mlx", "family": str(spec["family"]), "quantization_level": f"Q{_default_mflux_quantize()}"},
                        }).encode("utf-8"))
                    status_code, reply_body = run_mflux_generate(parsed_req)
                    return self._reply(status_code, reply_body)

        forward_headers = {}
        for k, v in self.headers.items():
            if k.lower() in ("host", "connection", "keep-alive", "transfer-encoding", "content-length"):
                continue
            forward_headers[k] = v
        if req_body is not None:
            forward_headers["Content-Length"] = str(len(req_body))

        if not passive:
            with _server_lock:
                _inflight += 1
                _last_activity = time.monotonic()
        if not passive:
            global _waking
            # Which door and what for: "server: /api/chat" or "this Mac: /api/generate".
            _waking = f"{'the GWS server' if self.remote else 'this Mac'}: {self.command} {path}"
        conn = None
        # Saved whether or not this request counts as a check (the very first list starts the server).
        captured = [] if self.command == "GET" and path in ("/api/tags", "/api/version") else None
        try:
            conn = http.client.HTTPConnection("127.0.0.1", upstream_port(), timeout=600)
            conn.request(self.command, self.path, body=req_body, headers=forward_headers)
            resp = conn.getresponse()

            if self.command == "GET" and path == "/api/tags" and resp.status == 200:
                raw_tags = resp.read()
                try:
                    with open(TAGS_CACHE + ".tmp", "wb") as out:
                        out.write(raw_tags)
                    os.replace(TAGS_CACHE + ".tmp", TAGS_CACHE)
                except OSError:
                    pass
                merged = merge_mflux_tags(raw_tags)
                self.send_response(resp.status, resp.reason)
                for k, v in resp.getheaders():
                    if k.lower() in ("connection", "keep-alive", "transfer-encoding", "content-length"):
                        continue
                    self.send_header(k, v)
                self.send_header("Content-Length", str(len(merged)))
                self.send_header("Connection", "close")
                self.end_headers()
                self.wfile.write(merged)
                self.wfile.flush()
            else:
                self.send_response(resp.status, resp.reason)
                for k, v in resp.getheaders():
                    kl = k.lower()
                    if kl in ("connection", "keep-alive", "transfer-encoding"):
                        continue
                    self.send_header(k, v)
                self.send_header("Connection", "close")
                self.end_headers()

                while True:
                    chunk = resp.read(8192)
                    if not chunk:
                        break
                    self.wfile.write(chunk)
                    self.wfile.flush()
                    if captured is not None:
                        captured.append(chunk)
                if captured is not None and resp.status == 200 and path == "/api/version":
                    _cached_version = b"".join(captured)
        except Exception as exc:
            err = json.dumps({"error": f"Upstream Ollama unreachable: {exc}"}).encode("utf-8")
            try:
                self.send_response(502, "Bad Gateway")
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(err)))
                self.send_header("Connection", "close")
                self.end_headers()
                self.wfile.write(err)
            except Exception:
                pass
        finally:
            if conn is not None:
                conn.close()
            if not passive:
                with _server_lock:
                    _inflight -= 1
                    _last_activity = time.monotonic()

    def do_GET(self):
        self._handle_request()

    def do_POST(self):
        self._handle_request()

    def do_PUT(self):
        self._handle_request()

    def do_DELETE(self):
        self._handle_request()

    def do_HEAD(self):
        self._handle_request()


class LocalHandler(PowerGateHandler):
    remote = False


def main():
    global _local_bound
    threading.Thread(target=_reap_idle, daemon=True).start()
    try:
        local = http.server.ThreadingHTTPServer(("127.0.0.1", LOCAL_PORT), LocalHandler)
        local.daemon_threads = True
        _local_bound = True
        threading.Thread(target=local.serve_forever, daemon=True).start()
    except OSError:
        # The Ollama app holds 11434; its server is used for everything (see upstream_port).
        _local_bound = False
    server = http.server.ThreadingHTTPServer((LISTEN_HOST, LISTEN_PORT), PowerGateHandler)
    server.daemon_threads = True
    server.serve_forever()


if __name__ == "__main__":
    main()
