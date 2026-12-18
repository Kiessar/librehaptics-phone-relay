#!/usr/bin/env python3
"""PC relay + control panel for LibreHaptics Phone Relay.

One script, Python 3 stdlib only, does four jobs:

1. Relay: listens on 127.0.0.1:18233 (the TrueGear Player WebSocket port mods/games talk to)
   and transparently forwards each connection to the phone app, injecting the shared
   access key as the X-LH-Key header.
2. Discovery: listens for the phone's UDP beacon on 19877 - no IP address needs typing.
3. Pairing: asks the phone (TCP 18234) to pair with a fresh 2-digit verification code and a
   Diffie-Hellman key pair. The phone shows the code; accepting it exchanges a new shared
   key on both sides automatically (key derivation mirrors
   src/LibreHaptics.Player.Core/LoomRelayProtocol.cs - change both together).
4. Web UI: http://127.0.0.1:18290 lists discovered phones, runs the pair flow and sends
   TEST vibrations through the live relay chain.

Close TrueGear Player first: it owns port 18233.

Examples:
    python truegear_relay.py                      # discovery + pairing + web UI
    python truegear_relay.py 192.168.1.50 --key 3f9a1c2b7d   # legacy manual target/key
"""
from __future__ import annotations

import argparse
import base64
import collections
import hashlib
import hmac
import http.server
import json
import os
import secrets
import socket
import struct
import sys
import threading
import time
import urllib.parse

TRUEGEAR_WS_PORT = 18233
LH_UDP_ABI_PORT = 19800
DISCOVERY_PORT = 19877
CONTROL_PORT = 18234
UI_PORT = 18290
PROTOCOL = "lhrelay1"
MAX_HTTP_HEADER = 32768
DISCOVERY_FRESH_SECONDS = 8.0

# RFC 3526 group 14 (2048-bit MODP), g = 2. Mirrored in LoomRelayProtocol.PrimeHex.
PRIME_P = int(
    "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD"
    "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED"
    "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F"
    "83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3"
    "BE39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA051"
    "015728E5A8AACAA68FFFFFFFFFFFFFFFF",
    16,
)
GEN = 2


# ----------------------------------------------------------------------------- crypto (lhrelay1)

def dh_keypair() -> tuple[int, str]:
    """Fresh DH key pair: private exponent + 512-char lowercase hex public value."""
    priv = secrets.randbits(256) or 1
    return priv, format(pow(GEN, priv, PRIME_P), "0512x")


def normalize_pub_hex(value: str | None) -> str | None:
    """Canonical 512-char lowercase hex public value, or None when it is not hex."""
    h = (value or "").strip().lower()
    if not h or len(h) > 1024 or not all(c in "0123456789abcdef" for c in h):
        return None
    h = h.lstrip("0") or "0"
    if len(h) > 512:
        return None
    return h.rjust(512, "0")


def dh_shared_hex(priv: int, peer_hex: str) -> str:
    peer = normalize_pub_hex(peer_hex) or peer_hex
    return format(pow(int(peer, 16), priv, PRIME_P), "0512x")


def derive_key_hex(shared_hex: str, code: str, pc_pub_hex: str, phone_pub_hex: str) -> str:
    """16-byte access key (32 hex) from the shared secret, code and both public values."""
    shared = bytes.fromhex(shared_hex.lower().rjust(512, "0"))
    pc = (normalize_pub_hex(pc_pub_hex) or pc_pub_hex.lower()).encode("ascii")
    ph = (normalize_pub_hex(phone_pub_hex) or phone_pub_hex.lower()).encode("ascii")
    msg = (
        b"lhrelay1-key|"
        + shared
        + b"|"
        + code.encode("ascii")
        + b"|"
        + pc
        + b"|"
        + ph
    )
    return hashlib.sha256(msg).digest()[:16].hex()


def phone_proof(key_hex: str) -> str:
    return hmac.new(key_hex.encode("ascii"), b"lhrelay1-phone-accept", hashlib.sha256).hexdigest()


# ----------------------------------------------------------------------------- relay state

class RelayState:
    def __init__(self, store_path: str, listen_port: int, phone_port: int, ui_port: int,
                 discovery_port: int, control_port: int, manual_phone: str | None, manual_key: str | None):
        self.lock = threading.RLock()
        self.store_path = store_path
        self.listen_port = listen_port
        self.phone_port = phone_port
        self.ui_port = ui_port
        self.discovery_port = discovery_port
        self.control_port = control_port
        self.manual_phone = manual_phone
        self.manual_key = manual_key
        self.phones: dict[str, dict] = {}
        self.paired: dict[str, dict] = {}
        self.selected_id: str | None = None
        self.pairing: dict = {"state": "idle"}
        self.logs: collections.deque[str] = collections.deque(maxlen=120)
        self.load_store()

    # ---- persistent pairing store
    def load_store(self) -> None:
        try:
            with open(self.store_path, "r", encoding="utf-8") as fh:
                data = json.load(fh)
            if isinstance(data, dict):
                paired = data.get("paired")
                if isinstance(paired, dict):
                    self.paired = {str(k): {"name": str(v.get("name") or k), "key": str(v.get("key") or ""),
                                            "last_ip": str(v.get("last_ip") or "")}
                                   for k, v in paired.items() if isinstance(v, dict) and v.get("key")}
                sel = data.get("selected")
                self.selected_id = str(sel) if sel else None
                if self.selected_id and self.selected_id not in self.paired:
                    self.selected_id = None
        except FileNotFoundError:
            pass
        except Exception:
            pass

    def save_store_locked(self) -> None:
        data = {"selected": self.selected_id, "paired": self.paired}
        tmp = self.store_path + ".tmp"
        try:
            with open(tmp, "w", encoding="utf-8") as fh:
                json.dump(data, fh, indent=2)
            os.replace(tmp, self.store_path)
        except Exception as exc:
            self.log(f"cannot save pairing store: {exc}")

    def log(self, message: str) -> None:
        line = f"{time.strftime('%H:%M:%S')}  {message}"
        with self.lock:
            self.logs.append(line)
        print(line, flush=True)

    # ---- discovery bookkeeping
    def update_phone(self, info: dict, ip: str) -> bool:
        pid = str(info.get("id") or "").strip().lower()
        if not pid:
            return False
        try:
            port = int(info.get("port") or TRUEGEAR_WS_PORT)
            ctl = int(info.get("ctl") or self.control_port)
        except (TypeError, ValueError):
            port, ctl = TRUEGEAR_WS_PORT, self.control_port
        name = str(info.get("name") or "Android")[:48]
        now = time.time()
        with self.lock:
            old = self.phones.get(pid)
            changed = old is None or old.get("ip") != ip or old.get("name") != name
            self.phones[pid] = {"id": pid, "name": name, "ip": ip, "port": port, "ctl": ctl,
                                "hasKey": bool(info.get("hasKey")), "last_seen": now}
        return changed

    # ---- target resolution used by the TCP relay and the test sender
    def resolve_target(self) -> dict | None:
        now = time.time()
        with self.lock:
            if self.selected_id and self.selected_id in self.paired:
                rec = self.paired[self.selected_id]
                ph = self.phones.get(self.selected_id)
                ip = ph["ip"] if ph and (now - ph["last_seen"] < DISCOVERY_FRESH_SECONDS) else rec.get("last_ip")
                if ip:
                    return {"id": self.selected_id, "ip": ip, "port": self.phone_port,
                            "key": rec["key"], "name": rec.get("name") or ip, "source": "paired"}
            if self.manual_phone:
                return {"id": None, "ip": self.manual_phone, "port": self.phone_port,
                        "key": self.manual_key, "name": self.manual_phone, "source": "manual"}
        return None

    def snapshot(self) -> dict:
        now = time.time()
        with self.lock:
            phones = []
            for pid, p in self.phones.items():
                phones.append({"id": pid, "name": p["name"], "ip": p["ip"], "port": p["port"], "ctl": p["ctl"],
                               "hasKey": p["hasKey"], "online": now - p["last_seen"] < DISCOVERY_FRESH_SECONDS,
                               "paired": pid in self.paired, "selected": pid == self.selected_id,
                               "last_seen_age": round(now - p["last_seen"], 1)})
            for pid, rec in self.paired.items():
                if pid not in self.phones:
                    phones.append({"id": pid, "name": rec.get("name") or pid, "ip": rec.get("last_ip") or "?",
                                   "port": self.phone_port, "ctl": self.control_port, "hasKey": True,
                                   "online": False, "paired": True, "selected": pid == self.selected_id,
                                   "last_seen_age": None})
            phones.sort(key=lambda p: (not p["online"], p["name"].lower()))
            target = self.resolve_target()
            return {
                "protocol": PROTOCOL, "ui_port": self.ui_port, "listen_port": self.listen_port,
                "discovery_port": self.discovery_port, "control_port": self.control_port,
                "phones": phones,
                "target": ({"id": target["id"], "name": target["name"], "ip": target["ip"],
                            "source": target["source"]} if target else None),
                "pairing": dict(self.pairing),
                "logs": list(self.logs),
            }


def discovery_loop(state: RelayState, stop: threading.Event) -> None:
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    try:
        sock.bind(("0.0.0.0", state.discovery_port))
    except OSError as exc:
        print(f"[discovery] cannot bind UDP {state.discovery_port}: {exc} (beacon discovery off)", flush=True)
        return
    sock.settimeout(0.5)
    print(f"[discovery] listening for beacons on UDP {state.discovery_port}", flush=True)
    while not stop.is_set():
        try:
            data, addr = sock.recvfrom(4096)
        except socket.timeout:
            continue
        except OSError:
            break
        try:
            info = json.loads(data.decode("utf-8", "replace"))
        except Exception:
            continue
        if not isinstance(info, dict) or info.get("proto") != PROTOCOL:
            continue
        if state.update_phone(info, addr[0]):
            state.log(f"discovered {info.get('name') or info.get('id')} at {addr[0]}")
    sock.close()


# ----------------------------------------------------------------------------- pairing

def start_pairing(state: RelayState, phone_id: str) -> dict:
    with state.lock:
        ph = state.phones.get(phone_id)
        if ph is None or time.time() - ph["last_seen"] >= DISCOVERY_FRESH_SECONDS:
            raise ValueError("Phone is not visible on the LAN right now - enable the PC link in the app and share the WiFi")
        if state.pairing.get("state") in ("connecting", "waiting_approval"):
            raise ValueError("A pairing request is already in progress")
        code = f"{secrets.randbelow(100):02d}"
        priv, pub = dh_keypair()
        ip, ctl, name = ph["ip"], int(ph.get("ctl") or state.control_port), ph["name"]
        state.pairing = {"state": "connecting", "phone_id": phone_id, "name": name, "ip": ip, "code": code}
    threading.Thread(target=pair_worker, args=(state, phone_id, ip, ctl, name, code, priv, pub), daemon=True).start()
    with state.lock:
        return dict(state.pairing)


def pair_worker(state: RelayState, phone_id: str, ip: str, ctl: int, name: str, code: str,
                priv: int, pc_pub: str) -> None:
    def set_state(**kw) -> None:
        with state.lock:
            state.pairing = kw

    sock: socket.socket | None = None
    try:
        sock = socket.create_connection((ip, ctl), timeout=5)
        sock.settimeout(125)
        req = {"op": "pair_begin", "proto": PROTOCOL, "client": socket.gethostname() + " Relay",
               "code": code, "pub": pc_pub}
        sock.sendall((json.dumps(req) + "\n").encode("utf-8"))
        reader = sock.makefile("rb")
        line = reader.readline(8192)
        if not line:
            raise RuntimeError("Phone closed the pairing connection")
        msg = json.loads(line.decode("utf-8", "replace"))
        if msg.get("op") == "pair_ack" and msg.get("status") == "pending":
            set_state(state="waiting_approval", phone_id=phone_id, name=name, ip=ip, code=code)
            state.log(f"pairing {name}: waiting for phone approval (code {code})")
            line = reader.readline(8192)
            if not line:
                raise RuntimeError("Phone closed the connection before answering")
            msg = json.loads(line.decode("utf-8", "replace"))
        status = str(msg.get("status") or "")
        if msg.get("op") == "pair_result" and status == "accept":
            raw_pub = str(msg.get("pub") or "")
            phone_pub = normalize_pub_hex(raw_pub)
            if phone_pub is None:
                raise RuntimeError(f"phone public value malformed (received {len(raw_pub)} chars)")
            derived = derive_key_hex(dh_shared_hex(priv, phone_pub), code, pc_pub, phone_pub)
            got_proof = str(msg.get("proof") or "").lower()
            if not hmac.compare_digest(phone_proof(derived), got_proof):
                raise RuntimeError("key confirmation failed (proof mismatch)")
            with state.lock:
                state.paired[phone_id] = {"name": name, "key": derived, "last_ip": ip}
                state.selected_id = phone_id
                state.save_store_locked()
            state.log(f"paired with {name}: shared key established ({derived[:4]}...) - relay will use it automatically")
            set_state(state="accepted", phone_id=phone_id, name=name, ip=ip, code=code)
        elif msg.get("op") == "pair_result" and status in ("reject", "declined"):
            state.log(f"pairing with {name} was declined on the phone")
            set_state(state="rejected", phone_id=phone_id, name=name, ip=ip, code=code)
        elif msg.get("op") == "pair_result" and status == "timeout":
            state.log(f"pairing with {name} timed out on the phone")
            set_state(state="timeout", phone_id=phone_id, name=name, ip=ip, code=code)
        elif status == "busy":
            raise RuntimeError("phone is already showing another pairing request")
        else:
            raise RuntimeError(f"unexpected answer: {msg}")
    except socket.timeout:
        state.log(f"pairing with {name}: timed out waiting for the phone")
        set_state(state="timeout", phone_id=phone_id, name=name, ip=ip, code=code)
    except Exception as exc:
        state.log(f"pairing with {name} failed: {exc}")
        set_state(state="error", phone_id=phone_id, name=name, ip=ip, error=str(exc))
    finally:
        if sock is not None:
            try:
                sock.close()
            except OSError:
                pass


# ----------------------------------------------------------------------------- TCP relay (18233)

def prepare_client_bytes(client: socket.socket, key: str | None) -> bytes:
    """Read the first HTTP request and inject X-LH-Key before forwarding it upstream."""
    if not key:
        return b""
    buf = b""
    client.settimeout(5)
    try:
        while b"\r\n\r\n" not in buf and len(buf) < MAX_HTTP_HEADER:
            chunk = client.recv(4096)
            if not chunk:
                break
            buf += chunk
    except OSError:
        pass
    finally:
        try:
            client.settimeout(None)
        except OSError:
            pass
    sep = buf.find(b"\r\n\r\n")
    if sep < 0:
        return buf
    head = buf[:sep]
    if b"\r\nx-lh-key:" in head.lower():
        return buf
    return head + b"\r\nX-LH-Key: " + key.encode("ascii", "ignore") + buf[sep:]


def pump(src: socket.socket, dst: socket.socket, first: bytes = b"") -> None:
    try:
        if first:
            dst.sendall(first)
        while True:
            data = src.recv(65536)
            if not data:
                break
            dst.sendall(data)
    except OSError:
        pass
    finally:
        for s in (src, dst):
            try:
                s.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            try:
                s.close()
            except OSError:
                pass


def http_short_error(code: int, text: str) -> bytes:
    body = (text + "\n").encode("ascii", "ignore")
    reason = http.server.BaseHTTPRequestHandler.responses.get(code, ("Error",))[0]
    head = (f"HTTP/1.1 {code} {reason}\r\nContent-Type: text/plain\r\n"
            f"Content-Length: {len(body)}\r\nConnection: close\r\n\r\n")
    return head.encode("ascii") + body


def handle_client(state: RelayState, client: socket.socket) -> None:
    peer = client.getpeername()
    target = state.resolve_target()
    if not target:
        try:
            client.sendall(http_short_error(503, "No phone selected or paired - open the relay web UI"))
        except OSError:
            pass
        client.close()
        state.log(f"[relay] {peer[0]}:{peer[1]} refused - no phone selected/paired yet")
        return
    try:
        upstream = socket.create_connection((target["ip"], target["port"]), timeout=5)
    except OSError as exc:
        try:
            client.sendall(http_short_error(502, f"Cannot reach phone {target['ip']}: {exc}"))
        except OSError:
            pass
        client.close()
        state.log(f"[relay] {peer[0]}:{peer[1]} -> {target['ip']}:{target['port']} FAILED: {exc}")
        return
    state.log(f"[relay] {peer[0]}:{peer[1]} -> {target['name']} ({target['ip']}:{target['port']})")
    t = threading.Thread(target=pump, args=(upstream, client), daemon=True)
    t.start()
    pump(client, upstream, prepare_client_bytes(client, target["key"]))
    t.join(timeout=2)


def serve_relay(state: RelayState) -> None:
    server = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    server.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    try:
        server.bind(("127.0.0.1", state.listen_port))
    except OSError as exc:
        sys.exit(f"Cannot bind 127.0.0.1:{state.listen_port} ({exc}).\n"
                 "TrueGear Player is probably still running and holding the port - close it and retry.")
    server.listen(16)
    print(f"[relay] forwarding 127.0.0.1:{state.listen_port} -> selected phone :{state.phone_port}", flush=True)
    while True:
        client, _ = server.accept()
        try:
            client.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        except OSError:
            pass
        threading.Thread(target=handle_client, args=(state, client), daemon=True).start()


def serve_udp(phone: str, listen_port: int, phone_port: int) -> None:
    """Legacy LH_EventPacket UDP ABI forwarder (phone UDP ingress is loopback-only now)."""
    import selectors
    local = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    local.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    try:
        local.bind(("127.0.0.1", listen_port))
    except OSError as exc:
        print(f"[udp] cannot bind 127.0.0.1:{listen_port}: {exc} (skipping UDP)", flush=True)
        return
    print(f"[udp] legacy UDP forward 127.0.0.1:{listen_port} -> {phone}:{phone_port}", flush=True)
    routes: dict[tuple[str, int], socket.socket] = {}
    sel = selectors.DefaultSelector()
    sel.register(local, selectors.EVENT_READ, data=None)
    while True:
        for key, _ in sel.select():
            sock = key.fileobj
            data, addr = sock.recvfrom(65536)
            if sock is local:
                up = routes.get(addr)
                if up is None:
                    up = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
                    up.connect((phone, phone_port))
                    routes[addr] = up
                    sel.register(up, selectors.EVENT_READ, data=addr)
                try:
                    up.send(data)
                except OSError:
                    pass
            else:
                try:
                    local.sendto(data, key.data)
                except OSError:
                    pass


# ----------------------------------------------------------------------------- test vibrations

TEST_PATTERNS = {
    "front": (list(range(0, 20)), "front all"),
    "back": (list(range(100, 120)), "back all"),
    "all": (list(range(0, 20)) + list(range(100, 120)), "all 40"),
    "center": ([6, 7, 8, 11, 12, 13, 106, 107, 108, 111, 112, 113], "center thump"),
}


def build_test_payload(pattern: str, intensity: int, duration_ms: int) -> str:
    if pattern not in TEST_PATTERNS:
        raise ValueError(f"unknown pattern {pattern!r}")
    indices, _ = TEST_PATTERNS[pattern]
    effect = {
        "name": f"relay-web-{pattern}",
        "uuid": f"relay-web-{pattern}",
        "keep": False,
        "priority": 0,
        "tracks": [{
            "action_type": "Shake", "start_time": 0, "end_time": int(duration_ms),
            "start_intensity": int(intensity), "end_intensity": int(intensity),
            "intensity_mode": "FadeInAndOut", "index": indices,
        }],
    }
    wire = {"Method": "play_effect_by_content",
            "Body": base64.b64encode(json.dumps(effect).encode("utf-8")).decode("ascii")}
    return json.dumps(wire)


def ws_send_text(port: int, payload: str, timeout: float = 4.0) -> dict:
    """Minimal WebSocket client: connect to the local relay port, send one text frame."""
    sock = socket.create_connection(("127.0.0.1", port), timeout=timeout)
    try:
        sock.settimeout(timeout)
        key = base64.b64encode(os.urandom(16)).decode("ascii")
        req = (f"GET /v1/tact/ HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nUpgrade: websocket\r\n"
               f"Connection: Upgrade\r\nSec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n")
        sock.sendall(req.encode("ascii"))
        head = b""
        while b"\r\n\r\n" not in head and len(head) < 16384:
            chunk = sock.recv(4096)
            if not chunk:
                break
            head += chunk
        status = head.split(b"\r\n", 1)[0].decode("latin-1", "replace") if head else "no response"
        if " 101" not in status:
            return {"ok": False, "detail": f"handshake refused: {status}"}
        data = payload.encode("utf-8")
        frame = bytearray([0x81])
        n = len(data)
        if n < 126:
            frame.append(0x80 | n)
        elif n < 65536:
            frame.append(0x80 | 126)
            frame += struct.pack("!H", n)
        else:
            frame.append(0x80 | 127)
            frame += struct.pack("!Q", n)
        mask = os.urandom(4)
        frame += mask
        frame += bytes(b ^ mask[i % 4] for i, b in enumerate(data))
        sock.sendall(bytes(frame))
        sock.settimeout(0.25)
        try:
            reply = sock.recv(4096)
        except OSError:
            reply = b""
        return {"ok": True, "detail": "frame sent" + (f" ({len(reply)} byte reply)" if reply else "")}
    finally:
        try:
            sock.close()
        except OSError:
            pass


# ----------------------------------------------------------------------------- web UI

HTML_PAGE = r"""<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>LibreHaptics Phone Relay</title>
<style>
:root{--bg:#101114;--card:#191b1f;--line:#2a2d33;--text:#f1f2f4;--muted:#9aa1ab;--accent:#ff5500;--ok:#22c55e;--warn:#f59e0b;--danger:#ef4444;--mono:ui-monospace,Consolas,monospace}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--text);font:14px/1.45 system-ui,Segoe UI,Roboto,sans-serif}
header{display:flex;justify-content:space-between;align-items:center;gap:12px;padding:14px 20px;border-bottom:1px solid var(--line);flex-wrap:wrap}
.brand{font-size:17px;letter-spacing:.2px}.brand b{color:var(--accent)}
.dot{display:inline-block;width:10px;height:10px;border-radius:50%;margin-right:8px;background:#555}
.dot.on{background:var(--ok)}.dot.off{background:var(--warn)}
.target{font:12px var(--mono);color:var(--muted)}
main{max-width:900px;margin:0 auto;padding:16px;display:flex;flex-direction:column;gap:14px}
.card{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:14px 16px}
h2{margin:0 0 8px;font-size:13px;text-transform:uppercase;letter-spacing:.8px;color:var(--muted)}
.hint{color:var(--muted);font-size:12px;margin:0 0 10px}
button{font:600 12px system-ui;letter-spacing:.4px;padding:8px 12px;border-radius:7px;border:1px solid var(--line);background:#24272d;color:var(--text);cursor:pointer}
button:hover{border-color:#4a4e57}button:disabled{opacity:.45;cursor:default}
button.primary{background:var(--accent);border-color:var(--accent);color:#1a0c00}
button.ghost{background:transparent}button.danger{background:#391313;border-color:#7f2a2a;color:#ffb4b4}
.phone{display:flex;justify-content:space-between;align-items:center;gap:10px;padding:10px 0;border-top:1px solid var(--line);flex-wrap:wrap}
.phone:first-child{border-top:0}.name{font-weight:600;font-size:15px}
.meta{font:11px var(--mono);color:var(--muted);margin-top:2px}
.badge{font:700 9px var(--mono);letter-spacing:.5px;padding:2px 6px;border-radius:999px;margin-left:6px;vertical-align:middle}
.badge.on{background:#0e2f1a;color:#6ee7a0}.badge.off{background:#2c2313;color:#f5c26b}.badge.paired{background:#33200c;color:#ffb066}
.actions{display:flex;gap:6px;flex-wrap:wrap}
.row{display:flex;align-items:center;gap:10px;margin:6px 0}
.row label{width:140px;color:var(--muted);font-size:12px}
input[type=range]{flex:1;accent-color:var(--accent)}
.val{font:12px var(--mono);width:42px;text-align:right}
.buttons{display:flex;gap:8px;flex-wrap:wrap;margin-top:10px}
.status{margin-top:10px;font:12px var(--mono);color:var(--muted);min-height:16px}
.status.ok{color:#6ee7a0}.status.err{color:#ff9a9a}
#pairCard{border-color:var(--warn);display:none}#pairCard.show{display:block}
.pairCode{font:700 58px var(--mono);color:var(--warn);text-align:center;letter-spacing:6px;margin:6px 0}
.pairState{text-align:center;font-size:13px;color:var(--muted)}
pre#logs{margin:0;font:11px var(--mono);color:#aab2bd;white-space:pre-wrap;max-height:190px;overflow:auto}
</style></head>
<body>
<header>
  <div class="brand"><span id="relayDot" class="dot off"></span>LibreHaptics <b>Phone Relay</b></div>
  <div id="target" class="target">connecting...</div>
</header>
<main>
  <section class="card">
    <h2>Phones on your network</h2>
    <p class="hint">Phones running the app with the PC link enabled broadcast a beacon every 2 s (UDP <span id="dport">19877</span>) - no IP address needed. Click PAIR and compare the number with the phone.</p>
    <div id="phones"></div>
  </section>
  <section class="card" id="pairCard">
    <h2>Pairing</h2>
    <div id="pairBody"></div>
  </section>
  <section class="card">
    <h2>Test vibrations</h2>
    <p class="hint">Sends a real TrueGear effect through the relay to the phone (key injected) - tests discovery, pairing, key and forwarding end-to-end.</p>
    <div class="row"><label>Intensity (1-150)</label><input type="range" id="intensity" min="1" max="150" value="60"><span class="val" id="intVal">60</span></div>
    <div class="row"><label>Duration (ms)</label><input type="range" id="duration" min="50" max="1500" step="50" value="300"><span class="val" id="durVal">300</span></div>
    <div class="buttons">
      <button data-pattern="front">FRONT PULSE</button>
      <button data-pattern="back">BACK PULSE</button>
      <button data-pattern="all">ALL SHAKE</button>
      <button data-pattern="center">CENTER THUMP</button>
      <button id="stopBtn" class="danger">STOP ALL</button>
    </div>
    <div id="testStatus" class="status"></div>
  </section>
  <section class="card">
    <h2>Activity</h2>
    <pre id="logs"></pre>
  </section>
</main>
<script>
const $=id=>document.getElementById(id);
let state=null;
function esc(s){return String(s??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));}
async function api(path, body){
  const r=await fetch(path, body?{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(body)}:{});
  let j={}; try{ j=await r.json(); }catch(e){}
  if(!r.ok) throw new Error(j.error||('HTTP '+r.status));
  return j;
}
function setStatus(id, text, cls){ const el=$(id); el.textContent=text; el.className='status'+(cls?' '+cls:''); }
function act(kind, body){
  api('/api/'+kind, body).then(refresh).catch(e=>alert(e.message));
}
function sendTest(pattern){
  if(pattern==='stop'){
    api('/api/test_stop', {}).then(r=>{ setStatus('testStatus', r.ok?('stop_all sent: '+(r.detail||'')):('STOP failed: '+(r.detail||'')), r.ok?'ok':'err'); }).catch(e=>setStatus('testStatus', e.message, 'err'));
    return;
  }
  setStatus('testStatus','sending...','');
  api('/api/test', {pattern, intensity:+$('intensity').value, duration:+$('duration').value})
    .then(r=>setStatus('testStatus', r.ok?('OK: '+(r.phone||'')+' '+r.detail):('failed: '+(r.detail||'')), r.ok?'ok':'err'))
    .catch(e=>setStatus('testStatus', e.message, 'err'));
}
function render(){
  if(!state) return;
  const t=state.target;
  $('target').textContent = t ? ((t.source==='paired'?'paired: ':'manual: ')+t.name+' ('+t.ip+')') : 'no phone selected - pair one below';
  $('relayDot').className='dot '+(t?'on':'off');
  $('dport').textContent=state.discovery_port;
  const list=$('phones');
  if(!state.phones.length){
    list.innerHTML='<div class="hint">No phone beacons heard yet. On the phone: USER view &rarr; ENABLE PC LINK, phone and PC on the same WiFi.</div>';
  } else {
    list.innerHTML=state.phones.map(p=>{
      const id=esc(p.id), n=esc(p.name), ip=esc(p.ip);
      const use=(p.paired && !p.selected)?'<button onclick="act(\'select\',{id:\''+id+'\'})">USE</button>':'';
      const pair=p.online?'<button class="primary" onclick="act(\'pair\',{id:\''+id+'\'})">'+(p.paired?'RE-PAIR':'PAIR')+'</button>':'';
      const forget=p.paired?'<button class="ghost" onclick="act(\'forget\',{id:\''+id+'\'})">FORGET</button>':'';
      return '<div class="phone"><div><div class="name">'+n+
        '<span class="badge '+(p.online?'on':'off')+'">'+(p.online?'ONLINE':'OFFLINE')+'</span>'+
        (p.paired?'<span class="badge paired">PAIRED</span>':'')+'</div>'+
        '<div class="meta">'+ip+' &middot; pairing TCP '+state.control_port+' &middot; key '+(p.hasKey?'set':'none')+
        (p.selected?' &middot; ACTIVE TARGET':'')+'</div></div><div class="actions">'+use+pair+forget+'</div></div>';
    }).join('');
  }
  const ps=state.pairing||{state:'idle'};
  const pc=$('pairCard');
  if(ps.state==='waiting_approval'||ps.state==='connecting'){
    pc.classList.add('show');
    $('pairBody').innerHTML='<div class="pairCode">'+esc(ps.code||'--')+'</div>'+
      '<div class="pairState">'+(ps.state==='connecting'?'Contacting phone...':'Waiting for approval on <b>'+esc(ps.name||'phone')+'</b>. Confirm the same number is shown in the phone app, then tap ACCEPT.')+'</div>';
  } else if(ps.state==='accepted'||ps.state==='rejected'||ps.state==='timeout'||ps.state==='error'){
    pc.classList.add('show');
    const text={accepted:['Paired - shared key exchanged. The relay now uses it automatically.','#6ee7a0'],rejected:['Declined on the phone.','#ff9a9a'],timeout:['Timed out - no answer on the phone.','#ff9a9a'],error:['Pairing failed: '+esc(ps.error||'unknown'),'#ff9a9a']}[ps.state];
    $('pairBody').innerHTML='<div class="pairState" style="color:'+text[1]+'">'+text[0]+'</div>';
  } else pc.classList.remove('show');
  $('logs').textContent=(state.logs||[]).join('\n');
}
async function refresh(){
  try{ state=await api('/api/state'); render(); }
  catch(e){ $('target').textContent='relay not reachable - is truegear_relay.py running?'; }
}
$('intensity').addEventListener('input',e=>$('intVal').textContent=e.target.value);
$('duration').addEventListener('input',e=>$('durVal').textContent=e.target.value);
document.querySelectorAll('[data-pattern]').forEach(b=>b.addEventListener('click',()=>sendTest(b.dataset.pattern)));
$('stopBtn').addEventListener('click',()=>sendTest('stop'));
setInterval(refresh,1000); refresh();
</script>
</body></html>
"""


class UiHandler(http.server.BaseHTTPRequestHandler):
    state: RelayState

    def log_message(self, fmt, *args):  # silence request logging
        pass

    def _send(self, code: int, body: bytes, ctype: str) -> None:
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        try:
            self.wfile.write(body)
        except OSError:
            pass

    def _json(self, obj, code: int = 200) -> None:
        self._send(code, json.dumps(obj).encode("utf-8"), "application/json")

    def _body(self) -> dict:
        try:
            n = int(self.headers.get("Content-Length") or 0)
        except ValueError:
            n = 0
        raw = self.rfile.read(min(max(n, 0), 65536)) if n > 0 else b"{}"
        try:
            obj = json.loads(raw.decode("utf-8", "replace") or "{}")
        except Exception:
            obj = {}
        return obj if isinstance(obj, dict) else {}

    def do_GET(self):
        path = urllib.parse.urlparse(self.path).path
        if path in ("/", "/index.html"):
            self._send(200, HTML_PAGE.encode("utf-8"), "text/html; charset=utf-8")
        elif path == "/api/state":
            self._json(self.state.snapshot())
        else:
            self._json({"error": "not found"}, 404)

    def do_POST(self):
        path = urllib.parse.urlparse(self.path).path
        st = self.state
        body = self._body()
        if path == "/api/select":
            pid = str(body.get("id") or "")
            with st.lock:
                if pid not in st.paired:
                    self._json({"error": "Pair this phone first"}, 400)
                    return
                st.selected_id = pid
                st.save_store_locked()
                st.log(f"selected {st.paired[pid]['name']} as relay target")
            self._json(st.snapshot())
            return
        if path == "/api/forget":
            pid = str(body.get("id") or "")
            with st.lock:
                rec = st.paired.pop(pid, None)
                if st.selected_id == pid:
                    st.selected_id = None
                st.save_store_locked()
            if rec:
                st.log(f"forgot pairing with {rec.get('name') or pid}")
            self._json(st.snapshot())
            return
        if path == "/api/pair":
            pid = str(body.get("id") or "")
            try:
                start_pairing(st, pid)
            except ValueError as exc:
                self._json({"error": str(exc)}, 400)
                return
            self._json(st.snapshot())
            return
        if path == "/api/test":
            pattern = str(body.get("pattern") or "front")
            try:
                intensity = int(max(1, min(150, int(body.get("intensity") or 60))))
                duration = int(max(50, min(3000, int(body.get("duration") or 300))))
            except (TypeError, ValueError):
                intensity, duration = 60, 300
            target = st.resolve_target()
            if not target:
                self._json({"ok": False, "detail": "No phone selected or paired"}, 502)
                return
            try:
                payload = build_test_payload(pattern, intensity, duration)
                res = ws_send_text(st.listen_port, payload)
                res["phone"] = target["name"]
                st.log(f"[test] {pattern} x{intensity} {duration}ms -> {target['name']}: {'ok' if res['ok'] else res['detail']}")
            except (OSError, ValueError) as exc:
                res = {"ok": False, "detail": str(exc), "phone": target["name"]}
            self._json(res, 200 if res.get("ok") else 502)
            return
        if path == "/api/test_stop":
            target = st.resolve_target()
            if not target:
                self._json({"ok": False, "detail": "No phone selected or paired"}, 502)
                return
            try:
                res = ws_send_text(st.listen_port, '{"Method":"stop_all"}')
                res["phone"] = target["name"]
            except OSError as exc:
                res = {"ok": False, "detail": str(exc), "phone": target["name"]}
            self._json(res, 200 if res.get("ok") else 502)
            return
        self._json({"error": "not found"}, 404)


def start_ui(state: RelayState) -> None:
    handler_cls = type("BoundUiHandler", (UiHandler,), {"state": state})
    try:
        httpd = http.server.ThreadingHTTPServer(("127.0.0.1", state.ui_port), handler_cls)
    except OSError as exc:
        sys.exit(f"Cannot bind web UI 127.0.0.1:{state.ui_port} ({exc}). Use --ui-port to pick another port.")
    httpd.daemon_threads = True
    threading.Thread(target=httpd.serve_forever, name="ui", daemon=True).start()
    print(f"[ui] open http://127.0.0.1:{state.ui_port} in your browser", flush=True)


# ----------------------------------------------------------------------------- main

def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("phone", nargs="?", default=None,
                    help="legacy: fixed phone IP/hostname (skip discovery; still needs --key unless paired)")
    ap.add_argument("--key", default=None, help="legacy: access key for the fixed phone target")
    ap.add_argument("--listen-port", type=int, default=TRUEGEAR_WS_PORT, help="local loopback port mods talk to (default 18233)")
    ap.add_argument("--phone-port", type=int, default=TRUEGEAR_WS_PORT, help="TrueGear WS port on the phone (default 18233)")
    ap.add_argument("--ui-port", type=int, default=UI_PORT, help=f"web UI port on 127.0.0.1 (default {UI_PORT})")
    ap.add_argument("--no-ui", action="store_true", help="do not start the web UI (headless discovery + relay)")
    ap.add_argument("--discovery-port", type=int, default=DISCOVERY_PORT, help=f"UDP beacon port (default {DISCOVERY_PORT})")
    ap.add_argument("--control-port", type=int, default=CONTROL_PORT, help=f"phone pairing TCP port (default {CONTROL_PORT})")
    ap.add_argument("--store", default=os.path.join(os.path.dirname(os.path.abspath(__file__)), "pairing.json"),
                    help="paired phones store (default pairing.json next to this script)")
    ap.add_argument("--udp", action="store_true",
                    help="legacy: also forward LH_EventPacket UDP ABI 19800 (phone UDP ingress is loopback-only now)")
    ap.add_argument("--udp-port", type=int, default=LH_UDP_ABI_PORT, help="UDP port on both ends (default 19800)")
    args = ap.parse_args()

    manual_phone = args.phone.strip() if args.phone else None
    manual_key = args.key.strip() if args.key and args.key.strip() else None
    if manual_phone and manual_key is None:
        print("[relay] note: fixed phone given without --key - pair it in the web UI or pass --key", flush=True)

    state = RelayState(args.store, args.listen_port, args.phone_port, args.ui_port,
                       args.discovery_port, args.control_port, manual_phone, manual_key)
    if state.paired:
        state.log(f"loaded {len(state.paired)} paired phone(s) from {os.path.basename(args.store)}")

    stop = threading.Event()
    threading.Thread(target=discovery_loop, args=(state, stop), daemon=True, name="discovery").start()
    if not args.no_ui:
        start_ui(state)
    if args.udp:
        if manual_phone:
            threading.Thread(target=serve_udp, args=(manual_phone, args.udp_port, args.udp_port), daemon=True).start()
        else:
            print("[udp] --udp ignored: no fixed phone target (phone UDP ingress is loopback-only anyway)", flush=True)
    serve_relay(state)


if __name__ == "__main__":
    main()
