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
import itertools
import json
import math
import os
import re
import secrets
import select
import socket
import struct
import subprocess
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
RELAY_VERSION = "0.6.0"
UDP_KEY_MAGIC = b"LHK1"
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


def build_keyed_udp_datagram(access_key: str, payload: bytes) -> bytes:
    """LAN-wrapped LH UDP ABI frame: b'LHK1' + HMAC-SHA256(key, payload)[:4] + payload.

    Mirrors LibreHaptics.Ingress.Lite.IngressSecurity.BuildKeyedUdpDatagram (C#); the phone's
    UDP ingress only accepts plain 64-byte frames from loopback and this wrapper from the LAN.
    """
    key = (access_key or "").strip()
    if not key or not payload:
        raise ValueError("keyed LH UDP frame needs a non-empty key and payload")
    tag = hmac.new(key.encode("utf-8"), payload, hashlib.sha256).digest()[:4]
    return UDP_KEY_MAGIC + tag + payload


def lh_udp_payload_size_ok(payload: bytes) -> bool:
    """LH ABI datagrams carry one or more 64-byte LH_EventPacket frames."""
    return len(payload) >= 64 and len(payload) % 64 == 0


# ----------------------------------------------------------------------------- relay state

class RelayState:
    def __init__(self, store_path: str, listen_port: int, phone_port: int, ui_port: int,
                 discovery_port: int, control_port: int, manual_phone: str | None, manual_key: str | None,
                 prefer_ipv6: bool = False):
        self.lock = threading.RLock()
        self.store_path = store_path
        self.prefer_ipv6 = prefer_ipv6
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
        self.route_pref: str = "auto"
        self.manual_override: bool = False
        self.phone_telemetry: dict[str, dict] = {}
        self.phone_telemetry_at: dict[str, float] = {}
        self.pairing: dict = {"state": "idle"}
        self.ingress: dict[str, bool] = {"truegear": True, "bhaptics": True, "lh_udp": True}
        self.lh_udp_port: int = LH_UDP_ABI_PORT
        self.phone_udp_port: int = LH_UDP_ABI_PORT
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
                                            "last_ip": str(v.get("last_ip") or ""),
                                            "last_scope": int(v.get("last_scope") or 0),
                                            "last_family": str(v.get("last_family") or
                                                               ("6" if ":" in str(v.get("last_ip") or "") else "4"))}
                                   for k, v in paired.items() if isinstance(v, dict) and v.get("key")}
                rp = str(data.get("route") or "auto")
                if rp in ("auto", "phone", "librehaptics"):
                    self.route_pref = rp
                sel = data.get("selected")
                self.selected_id = str(sel) if sel else None
                if self.selected_id and self.selected_id not in self.paired:
                    self.selected_id = None
                ing = data.get("ingress")
                if isinstance(ing, dict):
                    for name in ("truegear", "bhaptics", "lh_udp"):
                        val = ing.get(name)
                        if isinstance(val, bool):
                            self.ingress[name] = val
        except FileNotFoundError:
            pass
        except Exception:
            pass

    def save_store_locked(self) -> None:
        data = {"selected": self.selected_id, "paired": self.paired, "route": self.route_pref,
                "ingress": self.ingress}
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

    # ---- discovery bookkeeping (IPv4 + IPv6 beacons share one record)
    def effective_address(self, phone: dict, now: float | None = None) -> tuple[str | None, int, str]:
        """Picks the address to reach a phone: fresh IPv4 first, fresh IPv6 otherwise (reversed with --prefer-ipv6)."""
        now = time.time() if now is None else now
        ip4 = phone.get("ip4") or ""
        ip6 = phone.get("ip6") or ""
        fresh4 = bool(ip4) and now - float(phone.get("ip4_ts") or 0.0) < DISCOVERY_FRESH_SECONDS
        fresh6 = bool(ip6) and now - float(phone.get("ip6_ts") or 0.0) < DISCOVERY_FRESH_SECONDS
        scope6 = int(phone.get("scope6") or 0)
        if self.prefer_ipv6 and fresh6:
            return ip6, scope6, "6"
        if fresh4:
            return ip4, 0, "4"
        if fresh6:
            return ip6, scope6, "6"
        if ip4:
            return ip4, 0, "4"
        if ip6:
            return ip6, scope6, "6"
        return None, 0, "4"

    def update_phone(self, info: dict, ip: str, family: str = "4", scope: int = 0) -> bool:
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
        # IPv6 addresses advertised inside the beacon (usable even when only the IPv4 beacon arrives)
        v6_adv: list[str] = []
        raw_v6 = info.get("v6") or []
        if isinstance(raw_v6, list):
            for item in raw_v6[:6]:
                if not isinstance(item, str):
                    continue
                cand = item.strip()
                try:
                    socket.inet_pton(socket.AF_INET6, cand)
                except OSError:
                    continue
                low = cand.lower()
                if low == "::1" or low.startswith("fe80"):
                    continue
                if cand not in v6_adv:
                    v6_adv.append(cand)
        with self.lock:
            old = self.phones.get(pid) or {}
            old_eff = self.effective_address(old, now)[0] if old else None
            rec = {
                "id": pid, "name": name, "port": port, "ctl": ctl, "hasKey": bool(info.get("hasKey")),
                "last_seen": now,
                "ip4": old.get("ip4") or "", "ip4_ts": float(old.get("ip4_ts") or 0.0),
                "ip6": old.get("ip6") or "", "ip6_ts": float(old.get("ip6_ts") or 0.0),
                "scope6": int(old.get("scope6") or 0),
            }
            if family == "6":
                link_local = str(ip).lower().startswith("fe80")
                if link_local and v6_adv:
                    # prefer the advertised routable/ULA address over the link-local source
                    rec["ip6"], rec["scope6"] = v6_adv[0], 0
                else:
                    rec["ip6"], rec["scope6"] = ip, int(scope or 0) if link_local else 0
                rec["ip6_ts"] = now
            else:
                rec["ip4"], rec["ip4_ts"] = ip, now
                if v6_adv:
                    rec["ip6"], rec["scope6"], rec["ip6_ts"] = v6_adv[0], 0, now
            self.phones[pid] = rec
            new_eff = self.effective_address(rec, now)[0]
            pr = self.paired.get(pid)
            if pr is not None and new_eff:
                eff_scope = int(rec.get("scope6") or 0) if ":" in new_eff else 0
                eff_fam = "6" if ":" in new_eff else "4"
                if pr.get("last_ip") != new_eff or int(pr.get("last_scope") or 0) != eff_scope or str(pr.get("last_family") or "") != eff_fam:
                    pr["last_ip"] = new_eff
                    pr["last_scope"] = eff_scope
                    pr["last_family"] = eff_fam
                    try:
                        self.save_store_locked()
                    except Exception:
                        pass
        return old.get("id") is None or old_eff != new_eff or old.get("name") != name

    # ---- target resolution used by the TCP relay and the test sender
    def resolve_target(self) -> dict | None:
        now = time.time()
        with self.lock:
            if self.manual_phone and self.manual_override:
                fam = "6" if ":" in self.manual_phone else "4"
                return {"id": None, "ip": self.manual_phone, "scope": 0, "family": fam, "port": self.phone_port,
                        "key": self.manual_key, "name": self.manual_phone, "source": "manual"}
            if self.selected_id and self.selected_id in self.paired:
                rec = self.paired[self.selected_id]
                ph = self.phones.get(self.selected_id)
                ip: str | None = None
                scope, family = 0, "4"
                if ph is not None and now - ph["last_seen"] < DISCOVERY_FRESH_SECONDS:
                    ip, scope, family = self.effective_address(ph, now)
                if not ip:
                    ip = rec.get("last_ip") or None
                    scope = int(rec.get("last_scope") or 0)
                    family = str(rec.get("last_family") or ("6" if ":" in (ip or "") else "4"))
                if ip:
                    return {"id": self.selected_id, "ip": ip, "scope": scope, "family": family,
                            "port": self.phone_port, "key": rec["key"], "name": rec.get("name") or ip,
                            "source": "paired"}
            if self.manual_phone:
                fam = "6" if ":" in self.manual_phone else "4"
                return {"id": None, "ip": self.manual_phone, "scope": 0, "family": fam, "port": self.phone_port,
                        "key": self.manual_key, "name": self.manual_phone, "source": "manual"}
        return None

    def snapshot(self) -> dict:
        now = time.time()
        with self.lock:
            phones = []
            for pid, p in self.phones.items():
                eff_ip, eff_scope, eff_fam = self.effective_address(p, now)
                fresh4 = bool(p.get("ip4")) and now - float(p.get("ip4_ts") or 0.0) < DISCOVERY_FRESH_SECONDS
                fresh6 = bool(p.get("ip6")) and now - float(p.get("ip6_ts") or 0.0) < DISCOVERY_FRESH_SECONDS
                phones.append({"id": pid, "name": p["name"], "ip": eff_ip or p.get("ip4") or p.get("ip6") or "?",
                               "ip4": p.get("ip4") if fresh4 else "", "ip6": p.get("ip6") if fresh6 else "",
                               "family": eff_fam, "scope": eff_scope, "port": p["port"], "ctl": p["ctl"],
                               "hasKey": p["hasKey"], "online": now - p["last_seen"] < DISCOVERY_FRESH_SECONDS,
                               "paired": pid in self.paired, "selected": pid == self.selected_id,
                               "last_seen_age": round(now - p["last_seen"], 1)})
            for pid, rec in self.paired.items():
                if pid not in self.phones:
                    last_ip = rec.get("last_ip") or "?"
                    phones.append({"id": pid, "name": rec.get("name") or pid, "ip": last_ip, "ip4": "", "ip6": "",
                                   "family": str(rec.get("last_family") or ("6" if ":" in last_ip else "4")),
                                   "scope": int(rec.get("last_scope") or 0), "port": self.phone_port,
                                   "ctl": self.control_port, "hasKey": True, "online": False, "paired": True,
                                   "selected": pid == self.selected_id, "last_seen_age": None})
            phones.sort(key=lambda p: (not p["online"], p["name"].lower()))
            target = self.resolve_target()
            tele = None
            tele_age = None
            if target:
                tid = target.get("id") or "__manual__"
                tele = self.phone_telemetry.get(tid)
                ts = self.phone_telemetry_at.get(tid)
                if tele is not None and ts:
                    tele_age = round(now - ts, 1)
            return {
                "protocol": PROTOCOL, "relay_version": RELAY_VERSION, "ui_port": self.ui_port, "listen_port": self.listen_port,
                "discovery_port": self.discovery_port, "control_port": self.control_port,
                "route_pref": self.route_pref,
                "ingress": dict(self.ingress),
                "manual": ({"ip": self.manual_phone, "override": bool(self.manual_override)} if self.manual_phone else None),
                "phone_telemetry": tele, "phone_telemetry_age": tele_age,
                "phones": phones,
                "target": ({"id": target["id"], "name": target["name"], "ip": target["ip"], "scope": target.get("scope", 0),
                            "family": target.get("family", "4"), "source": target["source"]} if target else None),
                "pairing": dict(self.pairing),
                "logs": list(self.logs),
                "router": self.router.describe() if getattr(self, "router", None) is not None else None,
            }


def tcp_connect(host: str, port: int, timeout: float = 5.0, scope: int = 0) -> socket.socket:
    """connect() that also works for IPv6 literals and link-local addresses (scope/zone id)."""
    if ":" not in (host or ""):
        sock4 = socket.create_connection((host, port), timeout=timeout)
        try:
            sock4.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        except OSError:
            pass
        return sock4
    infos = socket.getaddrinfo(host, port, socket.AF_INET6, socket.SOCK_STREAM, 0, socket.AI_NUMERICHOST)
    last: OSError | None = None
    for fam, stype, proto, _canon, sa in infos:
        sock = None
        try:
            sock = socket.socket(fam, stype, proto)
            try:
                sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            except OSError:
                pass
            sock.settimeout(timeout)
            zone = int(scope) if scope else (int(sa[3]) if len(sa) > 3 else 0)
            sock.connect((sa[0], sa[1], 0, zone))
            return sock
        except OSError as exc:
            last = exc
            if sock is not None:
                try:
                    sock.close()
                except OSError:
                    pass
    raise last or OSError(f"cannot connect to {host}:{port}")


def display_addr(ip: str | None, scope: int = 0) -> str:
    if ip and ":" in ip:
        return f"[{ip}]" + (f"%{scope}" if scope and "%" not in ip else "")
    return ip or "?"


def discovery_loop(state: RelayState, stop: threading.Event) -> None:
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    try:
        sock.bind(("0.0.0.0", state.discovery_port))
    except OSError as exc:
        print(f"[discovery] cannot bind UDP {state.discovery_port}: {exc} (beacon discovery off)", flush=True)
        return
    sock.settimeout(0.5)
    print(f"[discovery] listening for beacons on UDP {state.discovery_port} (IPv4 broadcast only)", flush=True)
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
        if state.update_phone(info, addr[0], family="4", scope=0):
            state.log(f"discovered {info.get('name') or info.get('id')} at {addr[0]}")
    sock.close()


def start_pairing(state: RelayState, phone_id: str) -> dict:
    with state.lock:
        ph = state.phones.get(phone_id)
        if ph is None or time.time() - ph["last_seen"] >= DISCOVERY_FRESH_SECONDS:
            raise ValueError("Phone is not visible on the LAN right now - enable the PC link in the app and share the WiFi")
        if state.pairing.get("state") in ("connecting", "waiting_approval"):
            raise ValueError("A pairing request is already in progress")
        ip, scope, family = state.effective_address(ph)
        if not ip:
            raise ValueError("Phone has no usable IPv4/IPv6 address yet")
        code = f"{secrets.randbelow(100):02d}"
        priv, pub = dh_keypair()
        ctl, name = int(ph.get("ctl") or state.control_port), ph["name"]
        state.pairing = {"state": "connecting", "phone_id": phone_id, "name": name, "ip": ip, "scope": scope, "code": code}
    threading.Thread(target=pair_worker, args=(state, phone_id, ip, ctl, name, code, priv, pub, scope), daemon=True).start()
    with state.lock:
        return dict(state.pairing)


def pair_worker(state: RelayState, phone_id: str, ip: str, ctl: int, name: str, code: str,
                priv: int, pc_pub: str, scope: int = 0) -> None:
    def set_state(**kw) -> None:
        with state.lock:
            state.pairing = kw

    sock: socket.socket | None = None
    try:
        sock = tcp_connect(ip, ctl, timeout=5.0, scope=scope)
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
                state.paired[phone_id] = {"name": name, "key": derived, "last_ip": ip, "last_scope": scope,
                                          "last_family": "6" if ":" in ip else "4", "ctl": ctl}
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

def http_short_error(code: int, message: str) -> bytes:
    """Minimal plain-text HTTP error response for a refused ingress connection."""
    reason = {400: "Bad Request", 502: "Bad Gateway", 503: "Service Unavailable"}.get(code, "Error")
    body = message.encode("utf-8")
    head = (f"HTTP/1.1 {code} {reason}\r\nContent-Type: text/plain; charset=utf-8\r\n"
            f"Content-Length: {len(body)}\r\nConnection: close\r\n\r\n")
    return head.encode("ascii") + body


def refuse_client(client: socket.socket, code: int, message: str) -> None:
    """Answer a refused ingress connection without a TCP RST (drain request bytes, then half-close)."""
    try:
        client.settimeout(0.5)
        buf = b""
        try:
            while b"\r\n\r\n" not in buf and len(buf) < MAX_HTTP_HEADER:
                chunk = client.recv(4096)
                if not chunk:
                    break
                buf += chunk
        except OSError:
            pass
        client.sendall(http_short_error(code, message))
        try:
            client.shutdown(socket.SHUT_WR)
        except OSError:
            pass
    except OSError:
        pass
    finally:
        try:
            client.close()
        except OSError:
            pass


def prepare_client_bytes(client: socket.socket, key: str | None) -> bytes:
    """Read the first HTTP request and inject X-LH-Key (when we have one) before forwarding upstream."""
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
    if sep < 0 or not key:
        return buf
    head = buf[:sep]
    if b"\r\nx-lh-key:" in head.lower():
        return buf
    return head + b"\r\nX-LH-Key: " + key.encode("ascii", "ignore") + buf[sep:]


def _split_ws_request(first: bytes) -> tuple[bytes, bytes]:
    sep = first.find(b"\r\n\r\n")
    if sep < 0:
        return first, b""
    return first[:sep + 4], first[sep + 4:]


def _read_http_header(sock: socket.socket, limit: int = 8192, timeout: float = 8.0) -> tuple[bytes, bytes]:
    sock.settimeout(timeout)
    buf = b""
    try:
        while b"\r\n\r\n" not in buf and len(buf) < limit:
            chunk = sock.recv(4096)
            if not chunk:
                break
            buf += chunk
    finally:
        try:
            sock.settimeout(None)
        except OSError:
            pass
    sep = buf.find(b"\r\n\r\n")
    if sep < 0:
        return buf, b""
    return buf[:sep + 4], buf[sep + 4:]


def _open_upstream(target: dict, request_head: bytes, first_rest: bytes, drain_replay: bool) -> tuple[socket.socket, bytes]:
    """Open a phone WS upstream. On reconnect (drain_replay) the new HTTP 101 response is consumed and returned as leftover."""
    up = tcp_connect(target["ip"], target["port"], timeout=5.0, scope=int(target.get("scope") or 0))
    try:
        up.sendall(request_head + (b"" if drain_replay else first_rest))
        leftover = b""
        if drain_replay:
            head, leftover = _read_http_header(up)
            first_line = head.split(b"\r\n", 1)[0] if head else b""
            if b" 101 " not in first_line:
                raise OSError(f"phone refused relay reconnect: {first_line.decode('latin-1', 'replace')[:80] or 'no response'}")
        return up, leftover
    except Exception:
        try:
            up.close()
        except OSError:
            pass
        raise


def _target_with_port(target: dict, port: int | None) -> dict:
    """Copy of a resolved target with an ingress-specific phone port (bHaptics proxy uses 15881 etc.)."""
    if port is None or target.get("port") == port:
        return target
    return {**target, "port": port}


def handle_client(state: RelayState, client: socket.socket) -> None:
    router = getattr(state, "router", None)
    if router is not None and router.route() == "librehaptics":
        router.serve_truegear_connection(client)
        return
    if router is not None:
        router.stats["tg_proxied"] += 1
    proxy_client_to_phone(state, client)


def proxy_client_to_phone(state: RelayState, client: socket.socket, upstream_port: int | None = None) -> None:
    """Transparent TCP/WS proxy to the phone's matching ingress (key injected).

    Keeps the envelope untouched (no re-encoding) so this is the lowest-latency path: the phone
    adapts protocol events to LibreHaptics itself and renders onto whatever vest is connected.
    """
    peer = client.getpeername()
    target = state.resolve_target()
    if target and upstream_port:
        target = _target_with_port(target, upstream_port)
    if not target:
        refuse_client(client, 503, "No phone selected or paired - open the relay web UI")
        state.log(f"[relay] {peer[0]}:{peer[1]} refused - no phone selected/paired yet")
        return

    first = prepare_client_bytes(client, target["key"])
    request_head, first_rest = _split_ws_request(first)
    try:
        upstream, _ = _open_upstream(target, request_head, first_rest, drain_replay=False)
    except OSError as exc:
        try:
            client.sendall(http_short_error(502, f"Cannot reach phone {display_addr(target['ip'], int(target.get('scope') or 0))}: {exc}"))
        except OSError:
            pass
        client.close()
        state.log(f"[relay] {peer[0]}:{peer[1]} -> {display_addr(target['ip'], int(target.get('scope') or 0))}:{target['port']} FAILED: {exc}")
        return
    state.log(f"[relay] {peer[0]}:{peer[1]} -> {target['name']} ({display_addr(target['ip'], int(target.get('scope') or 0))}:{target['port']})")

    holder: dict = {"up": upstream, "client": client}
    state_lock = threading.Lock()
    send_lock = threading.Lock()
    grace = float(getattr(state, "phone_grace_seconds", 15.0) or 0.0)

    def upstream_reader(up: socket.socket, generation: int) -> None:
        try:
            while True:
                data = up.recv(65536)
                if not data:
                    break
                with send_lock:
                    client.sendall(data)
        except OSError:
            pass
        finally:
            try:
                up.close()
            except OSError:
                pass
            with state_lock:
                if holder.get("up") is up:
                    holder["up"] = None
                    state.log(f"[relay] {peer[0]}:{peer[1]} phone upstream lost - holding game session up to {int(grace)} s for reconnect")

    def spawn_reader(up: socket.socket, generation: int) -> None:
        threading.Thread(target=upstream_reader, args=(up, generation), daemon=True).start()

    generation = 0
    spawn_reader(upstream, generation)

    def reconnect() -> socket.socket | None:
        nonlocal generation
        deadline = time.monotonic() + grace
        while time.monotonic() < deadline:
            tgt = _target_with_port(state.resolve_target() or target, upstream_port)
            try:
                up, leftover = _open_upstream(tgt, request_head, b"", drain_replay=True)
                generation += 1
                with state_lock:
                    holder["up"] = up
                spawn_reader(up, generation)
                if leftover:
                    with send_lock:
                        client.sendall(leftover)
                state.log(f"[relay] {peer[0]}:{peer[1]} phone upstream reconnected - game session kept")
                return up
            except OSError:
                time.sleep(0.5)
        return None

    def finish() -> None:
        with state_lock:
            up = holder.get("up")
            holder["up"] = None
        for sock in (up, client):
            if sock is None:
                continue
            try:
                sock.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            try:
                sock.close()
            except OSError:
                pass

    try:
        while True:
            try:
                data = client.recv(65536)
            except OSError:
                break
            if not data:
                break
            while True:
                with state_lock:
                    up = holder.get("up")
                if up is None:
                    up = reconnect()
                    if up is None:
                        state.log(f"[relay] {peer[0]}:{peer[1]} phone did not return within {int(grace)} s - closing game session")
                        return
                try:
                    up.sendall(data)
                    break
                except OSError:
                    try:
                        up.close()
                    except OSError:
                        pass
                    with state_lock:
                        if holder.get("up") is up:
                            holder["up"] = None
    finally:
        finish()


# ----------------------------------------------------------------------------- LibreHaptics unified ingress

LH_UDP_PORT = 19800
BHAPTICS_PORT = 15881
BHAPTICS_SECONDARY_PORT = 15882
BHAPTICS_LEGACY_PORT = 14801
WS_MAGIC_GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
LH_COLS_X = (-0.75, -0.25, 0.25, 0.75)
LH_ROWS_Y = (0.80, 0.40, 0.00, -0.40, -0.80)
_FNV_OFFSET = 2166136261
_FNV_PRIME = 16777619
_LH_SEQ = itertools.count(1)

BUS_CRITICAL_IMPACT, BUS_WEAPON_RECOIL, BUS_ENVIRONMENT, BUS_PLAYER_VITALS, BUS_UI_FEEDBACK = 0, 1, 2, 3, 4
ZONE_TORSO, ZONE_HEAD, ZONE_ARM_LEFT, ZONE_ARM_RIGHT, ZONE_HAND_LEFT, ZONE_HAND_RIGHT, ZONE_FEET = 0, 1, 2, 3, 4, 5, 6
FLAG_ACTIVE_BRAKING, FLAG_HEADSHOT = 1, 8


def clamp(value: float, lo: float, hi: float) -> float:
    return lo if value < lo else hi if value > hi else value


def fnv1a32(text: str) -> int:
    """FNV-1a 32-bit over UTF-8 with ASCII A-Z folded to lowercase - mirrors LH_EffectHash.ComputeFnv1a32."""
    if not text:
        return 0
    h = _FNV_OFFSET
    for b in text.encode("utf-8"):
        if 65 <= b <= 90:
            b += 32
        h ^= b
        h = (h * _FNV_PRIME) & 0xFFFFFFFF
    return h


def _ci_get(obj, *names, default=None):
    if not isinstance(obj, dict):
        return default
    lowered = None
    for name in names:
        if name in obj:
            return obj[name]
    lowered = {str(k).lower(): v for k, v in obj.items()}
    for name in names:
        key = str(name).lower()
        if key in lowered:
            return lowered[key]
    return default


def _ci_str(obj, *names, default="") -> str:
    v = _ci_get(obj, *names)
    return v.strip() if isinstance(v, str) else default


def _ci_num(obj, *names, default: float = 0.0) -> float:
    v = _ci_get(obj, *names)
    if isinstance(v, bool):
        return default
    if isinstance(v, (int, float)):
        return float(v)
    return default


def _ci_int(obj, *names, default: int = 0) -> int:
    return int(round(_ci_num(obj, *names, default=float(default))))


def _ci_bool(obj, *names, default: bool = False) -> bool:
    v = _ci_get(obj, *names)
    if isinstance(v, bool):
        return v
    if isinstance(v, str):
        return v.strip().lower() in ("true", "1", "yes")
    if isinstance(v, (int, float)):
        return v != 0
    return default


def lh_kinetic_packet(position, energy: float, sharpness: float = 0.8, base_freq_hz: float = 180.0,
                      decay_ms: float = 45.0, spread_radius: float = 0.08, bus: int = 0, zone: int = 0,
                      flags: int = FLAG_ACTIVE_BRAKING, effect_hash: int = 0) -> bytes:
    """64-byte LH_EventPacket (ABI v1.1) Parametric C.1 packet - mirrors LH_EventPacket.CreateKinetic."""
    return struct.pack(
        "<QIBBBBHHfffffffffB3sI", 0, next(_LH_SEQ) & 0xFFFFFFFF, bus & 0xFF, 0, zone & 0xFF, 0,
        flags & 0xFFFF, 0, float(position[0]), float(position[1]), float(position[2]),
        float(spread_radius), float(energy), float(sharpness), float(base_freq_hz), 0.0,
        float(decay_ms), 0, b"\x00\x00\x00", effect_hash & 0xFFFFFFFF)


def lh_stop_packet(effect_hash: int) -> bytes:
    """64-byte Control frame LH_ControlOp.StopByHash - mirrors LH_EventPacket.CreateStopByHash(true)."""
    pkt = bytearray(64)
    struct.pack_into("<I", pkt, 8, next(_LH_SEQ) & 0xFFFFFFFF)
    pkt[13] = 3  # LH_PayloadType.Control
    struct.pack_into("<I", pkt, 36, 2)  # LH_ControlOp.StopByHash (pcm_offset slot)
    struct.pack_into("<I", pkt, 60, effect_hash & 0xFFFFFFFF)
    return bytes(pkt)


def bhaptics_angle_position(angle_x_deg: float, y_shift: float):
    rad = math.radians(angle_x_deg)
    return (-math.sin(rad), clamp(y_shift * 2.0, -1.0, 1.0), math.cos(rad))


def bhaptics_path_position(x_norm: float, y_norm: float, is_back: bool):
    return (clamp((x_norm - 0.5) * 2.0, -1.0, 1.0), clamp(-(y_norm - 0.5) * 2.0, -1.0, 1.0),
            -1.0 if is_back else 1.0)


# ---- TrueGear -> LH packets (mirrors VirtualTrueGearServer.ConvertEffectObjectToScheduledPackets)

def truegear_motor_position(canonical_index: int):
    if 0 <= canonical_index <= 19:
        row, col = divmod(canonical_index, 4)
        return (LH_COLS_X[col], LH_ROWS_Y[row], 1.0)
    if 100 <= canonical_index <= 119:
        row, col = divmod(canonical_index - 100, 4)
        return (LH_COLS_X[col], LH_ROWS_Y[row], -1.0)
    return None


def truegear_effect_events(effect: dict, source_override: str | None = None):
    """Effect JSON -> list of {delay_ms, kind, event kwargs}, same geometry as the C# TrueGear server."""
    tracks = _ci_get(effect, "tracks", "trackList", default=[]) or []
    name = _ci_str(effect, "uuid", "Uuid", "name", "Name") or "truegear"
    if source_override:
        name = source_override
    effect_hash = fnv1a32(name) or 1
    out = []
    for track in tracks if isinstance(tracks, list) else []:
        if not isinstance(track, dict):
            continue
        indices = _ci_get(track, "index", "Index", default=[]) or []
        try:
            indices = [int(i) for i in indices]
        except Exception:
            indices = []
        if not indices:
            continue
        peak = max(_ci_int(track, "start_intensity", "StartIntensity", default=0),
                   _ci_int(track, "end_intensity", "EndIntensity", default=0))
        if peak <= 0:
            continue
        start_ms = _ci_int(track, "start_time", "StartTime", default=0)
        end_ms = _ci_int(track, "end_time", "EndTime", default=0)
        delay = max(0, start_ms)
        action_raw = _ci_get(track, "action_type", "ActionType", default="Shake")
        electrical = (isinstance(action_raw, (int, float)) and not isinstance(action_raw, bool) and int(action_raw) == 1) \
            or (isinstance(action_raw, str) and action_raw.strip().lower() in ("electrical", "1"))
        energy = clamp(peak / 100.0, 0.0, 1.5)
        if electrical:
            once = _ci_bool(track, "once", "Once", default=False)
            raw_duration = float(end_ms - start_ms)
            decay_ms = 40.0 if (once and raw_duration <= 0.0) else max(1.0, raw_duration)
            interval = _ci_int(track, "interval", "Interval", default=0)
            freq = clamp(1000.0 / max(10, interval), 5.0, 120.0) if interval > 0 else 80.0
            has_left = 0 in indices
            has_right = 100 in indices
            if not has_left and not has_right:
                has_left = True
            if has_left:
                out.append({"delay_ms": delay, "kind": "ems", "label": name, "hash": effect_hash, "kwargs": {
                    "position": (-1.4, 0.35, 0.2), "energy": energy, "sharpness": 1.0, "base_freq_hz": freq,
                    "decay_ms": decay_ms, "spread_radius": 0.35, "bus": BUS_CRITICAL_IMPACT,
                    "zone": ZONE_ARM_LEFT, "flags": FLAG_ACTIVE_BRAKING, "effect_hash": effect_hash, "label": name}})
            if has_right:
                out.append({"delay_ms": delay, "kind": "ems", "label": name, "hash": effect_hash, "kwargs": {
                    "position": (1.4, 0.35, 0.2), "energy": energy, "sharpness": 1.0, "base_freq_hz": freq,
                    "decay_ms": decay_ms, "spread_radius": 0.35, "bus": BUS_CRITICAL_IMPACT,
                    "zone": ZONE_ARM_RIGHT, "flags": FLAG_ACTIVE_BRAKING, "effect_hash": effect_hash, "label": name}})
            continue
        decay_ms = max(1.0, float(end_ms - start_ms))
        positions = [p for p in (truegear_motor_position(i) for i in indices) if p is not None]
        if positions:
            n = len(positions)
            centroid = (sum(p[0] for p in positions) / n, sum(p[1] for p in positions) / n,
                        sum(p[2] for p in positions) / n)
        else:
            n = 0
            centroid = (0.0, 0.0, 1.0)
        max_dist = 0.0
        for p in positions:
            d = math.sqrt((centroid[0] - p[0]) ** 2 + (centroid[1] - p[1]) ** 2 + (centroid[2] - p[2]) ** 2)
            max_dist = max(max_dist, d)
        spread = clamp(max(0.38, (n / 40.0) * 0.8, max_dist + 0.22), 0.05, 1.0)
        mode = str(_ci_get(track, "intensity_mode", "IntensityMode", default="Const") or "").strip().lower()
        if mode == "fade":
            sharpness = 0.35 if _ci_int(track, "end_intensity", "EndIntensity", default=0) > _ci_int(
                track, "start_intensity", "StartIntensity", default=0) else 0.85
        elif mode == "fadeinandout":
            sharpness = 0.55
        else:
            sharpness = 0.70
        out.append({"delay_ms": delay, "kind": "shake", "label": name, "hash": effect_hash, "kwargs": {
            "position": centroid, "energy": energy, "sharpness": sharpness, "base_freq_hz": 140.0,
            "decay_ms": decay_ms, "spread_radius": spread, "bus": BUS_CRITICAL_IMPACT, "zone": ZONE_TORSO,
            "flags": FLAG_ACTIVE_BRAKING, "effect_hash": effect_hash, "label": name}})
    return out


def decode_effect_body(body) -> dict | None:
    if not isinstance(body, str):
        return None
    text = body.strip()
    if not text:
        return None
    try:
        raw = text if text.startswith("{") else base64.b64decode(text).decode("utf-8", "replace")
        obj = json.loads(raw)
    except Exception:
        return None
    return obj if isinstance(obj, dict) else None


def encode_effect_body(effect: dict) -> str:
    return base64.b64encode(json.dumps(effect, separators=(",", ":")).encode("utf-8")).decode("ascii")


def synth_truegear_fallback_effect(uuid: str) -> dict:
    return {"name": uuid, "uuid": uuid, "keep": False, "priority": 0, "tracks": [{
        "action_type": "Shake", "intensity_mode": "Const", "start_time": 0, "end_time": 120,
        "start_intensity": 60, "end_intensity": 30, "once": False, "interval": 0, "index": [5, 6]}]}


# ---- bHaptics -> LH packets (mirrors VirtualBhapticsServer)

def bhaptics_parse_project(project) -> dict:
    """Extract the spatial hints and layer timings TactToLhfxConverter derives from a .tact project."""
    meta = {"freq": 180.0, "decay": 80.0, "position": (0.0, 0.4, 1.0), "spread": 0.08, "keyframes": []}
    if not isinstance(project, dict):
        return meta
    tracks = _ci_get(project, "tracks", "Tracks")
    if not isinstance(tracks, list):
        return meta
    for track in tracks:
        if not isinstance(track, dict):
            continue
        track_name = _ci_str(track, "name", "Name")
        effects = _ci_get(track, "effects", "Effects")
        if not isinstance(effects, list):
            continue
        for eff in effects:
            if not isinstance(eff, dict):
                continue
            modes = _ci_str(eff, "modes", "Modes", "mode", "Mode").lower()
            points = _ci_get(eff, "pointList", "pathPoints")
            is_path = modes == "path_mode" or points is not None
            is_dot = modes == "dot_mode" or _ci_get(eff, "dotPoints") is not None
            hint = _ci_str(eff, "layout", "Layout", "position", "Position") or track_name
            is_back = "back" in hint.lower()
            if is_path:
                if isinstance(points, list):
                    for pt in points:
                        if not isinstance(pt, dict):
                            continue
                        x = _ci_num(pt, "x", "X", default=0.5)
                        y = _ci_num(pt, "y", "Y", default=0.5)
                        if _ci_get(pt, "time", "offsetTime") is not None:
                            tv = _ci_num(pt, "time", "offsetTime", default=0.0)
                        else:
                            tv = 0.0
                        t_ms = tv * 1000.0 if tv <= 60.0 else tv
                        meta["keyframes"].append({"time_ms": max(0.0, t_ms), "position": bhaptics_path_position(x, y, is_back)})
                meta["freq"], meta["decay"] = 200.0, 120.0
            elif is_dot:
                motors = []
                inner = _ci_get(eff, "effects", "Effects")
                if isinstance(inner, list):
                    for motor in inner:
                        if not isinstance(motor, dict):
                            continue
                        idx = _ci_int(motor, "index", "Index", default=-1)
                        inten = _ci_num(motor, "intensity", "Intensity", default=0.0)
                        if 0 <= idx < 20 and inten > 0:
                            motors.append((idx, inten))
                else:
                    idx = _ci_int(eff, "index", "Index", default=-1)
                    inten = _ci_num(eff, "intensity", "Intensity", default=0.0)
                    if 0 <= idx < 20 and inten > 0:
                        motors.append((idx, inten))
                if motors:
                    sx = sum(LH_COLS_X[idx % 4] * (inten / 100.0) for idx, inten in motors)
                    sy = sum(LH_ROWS_Y[idx // 4] * (inten / 100.0) for idx, inten in motors)
                    sw = sum(inten / 100.0 for _, inten in motors)
                    if sw > 1e-6:
                        meta["position"] = (sx / sw, sy / sw, -1.0 if is_back else 1.0)
                        meta["spread"] = clamp(math.sqrt(len(motors) / 20.0) * 0.35, 0.05, 0.8)
                meta["freq"], meta["decay"] = 160.0, 80.0
    if len(meta["keyframes"]) > 1:
        meta["keyframes"].sort(key=lambda k: k["time_ms"])
    return meta


def bhaptics_device_status_json(active_keys: list[str]) -> str:
    devices = [
        ("TactSuit X40", "Vest"), ("Tactal", "Head"), ("Tactosy_Left", "ForearmL"), ("Tactosy_Right", "ForearmR"),
        ("TactGlove_Left", "HandL"), ("TactGlove_Right", "HandR"), ("TactFoot_Left", "FootL"), ("TactFoot_Right", "FootR"),
    ]
    payload = {
        "connected": True, "status": "Success", "message": "LH Relay Virtual bHaptics Server", "version": "2.4.0",
        "ActiveKeys": active_keys[:32], "ConnectedDeviceCount": len(devices),
        "DeviceList": [{"DeviceName": name, "Address": f"LH:RELAY:{i + 1:02d}", "Position": pos,
                        "IsConnected": True, "IsPaired": True, "Battery": 100} for i, (name, pos) in enumerate(devices)],
    }
    return json.dumps(payload)


# ---- WebSocket framing helpers

def ws_send_frame(sock: socket.socket, opcode: int, payload: bytes = b"") -> None:
    if isinstance(payload, str):
        payload = payload.encode("utf-8")
    header = bytearray([0x80 | (opcode & 0x0F)])
    n = len(payload)
    if n < 126:
        header.append(n)
    elif n < 65536:
        header.append(126)
        header += struct.pack("!H", n)
    else:
        header.append(127)
        header += struct.pack("!Q", n)
    sock.sendall(bytes(header) + payload)


class WsReader:
    def __init__(self, sock: socket.socket, initial: bytes = b""):
        self.sock = sock
        self.buf = initial

    def _read_exact(self, n: int) -> bytes:
        while len(self.buf) < n:
            chunk = self.sock.recv(max(4096, n - len(self.buf)))
            if not chunk:
                raise EOFError("websocket closed")
            self.buf += chunk
        out, self.buf = self.buf[:n], self.buf[n:]
        return out

    def read_message(self) -> str | None:
        """Returns the next complete text message (str), or None after a close frame / EOF."""
        fragments: list[bytes] = []
        total = 0
        while True:
            try:
                head = self._read_exact(2)
            except (EOFError, OSError):
                return None
            b1, b2 = head[0], head[1]
            fin = bool(b1 & 0x80)
            opcode = b1 & 0x0F
            masked = bool(b2 & 0x80)
            length = b2 & 0x7F
            try:
                if length == 126:
                    length = struct.unpack("!H", self._read_exact(2))[0]
                elif length == 127:
                    length = struct.unpack("!Q", self._read_exact(8))[0]
                if length > 4 * 1024 * 1024:
                    return None
                mask = self._read_exact(4) if masked else b""
                payload = self._read_exact(length) if length else b""
            except (EOFError, OSError):
                return None
            if masked and payload:
                payload = bytes(b ^ mask[i % 4] for i, b in enumerate(payload))
            if opcode == 0x8:  # close
                try:
                    ws_send_frame(self.sock, 0x8, b"")
                except OSError:
                    pass
                return None
            if opcode == 0x9:  # ping
                try:
                    ws_send_frame(self.sock, 0xA, payload)
                except OSError:
                    return None
                continue
            if opcode == 0xA:  # pong
                continue
            if opcode in (0x0, 0x1):
                fragments.append(payload)
                total += len(payload)
                if total > 4 * 1024 * 1024:
                    return None
            if fin:
                return b"".join(fragments).decode("utf-8", "replace")


def read_http_head(sock: socket.socket, timeout: float = 5.0) -> tuple[bytes, bytes]:
    """Reads HTTP request headers; returns (header including CRLFCRLF, bytes already read after it)."""
    sock.settimeout(timeout)
    buf = b""
    try:
        while b"\r\n\r\n" not in buf and len(buf) < 65536:
            chunk = sock.recv(4096)
            if not chunk:
                break
            buf += chunk
    except OSError:
        pass
    sep = buf.find(b"\r\n\r\n")
    if sep < 0:
        return buf, b""
    return buf[:sep + 4], buf[sep + 4:]


def http_ws_accept(head: bytes) -> str | None:
    text = head.decode("latin-1", "replace")
    match = re.search(r"Sec-WebSocket-Key:\s*([^\r\n]+)", text, re.I)
    if not match:
        return None
    key = match.group(1).strip()
    return base64.b64encode(hashlib.sha1((key + WS_MAGIC_GUID).encode("ascii", "ignore")).digest()).decode("ascii")


def _scan_librehaptics_processes() -> list[str]:
    names: list[str] = []
    try:
        if os.name == "nt":
            out = subprocess.run(["tasklist", "/FO", "CSV", "/NH"], capture_output=True, text=True, timeout=5).stdout
            for line in out.splitlines():
                low = line.lower()
                if "librehaptics" in low:
                    names.append(line.split(",", 1)[0].strip('"'))
        elif sys.platform.startswith("linux"):
            for pid in os.listdir("/proc"):
                if not pid.isdigit():
                    continue
                try:
                    with open(f"/proc/{pid}/comm", "r", encoding="utf-8", errors="replace") as fh:
                        comm = fh.read().strip()
                    matched = "librehaptics" in comm.lower()
                    if not matched:
                        with open(f"/proc/{pid}/cmdline", "rb") as fh:
                            cmd = fh.read().replace(b"\x00", b" ").decode("utf-8", "replace")
                        low = cmd.lower()
                        matched = "librehaptics" in low and "truegear_relay" not in low and "python" not in low
                        if matched:
                            comm = cmd[:60]
                    if matched:
                        names.append(comm)
                except OSError:
                    continue
        else:
            out = subprocess.run(["pgrep", "-fl", "librehaptics"], capture_output=True, text=True, timeout=5).stdout
            for line in out.splitlines():
                if "truegear_relay" not in line.lower():
                    names.append(line.strip()[:60])
    except Exception:
        pass
    return sorted(set(n for n in names if n))


class LocalTcpIngress:
    """Loopback TCP ingress listener that can be enabled/disabled at runtime (web UI + config store).

    All three protocol front doors (TrueGear WS 18233, bHaptics WS 15881/15882/14801) share this:
    accept a connection with TCP_NODELAY and hand the socket to the router's connection handler.
    Disabling closes the listening socket (refused connections, no damage to the other ingresses).
    """

    def __init__(self, name: str, port: int | None, handler, log):
        self.name = name
        self.port = int(port or 0)
        self.handler = handler
        self.log = log
        self._sock: socket.socket | None = None
        self._thread: threading.Thread | None = None
        self._lock = threading.Lock()
        self.error: str | None = None
        self.accepted = 0

    @property
    def bound(self) -> bool:
        return self._sock is not None

    def start(self) -> bool:
        with self._lock:
            if self._sock is not None or not self.port:
                return self._sock is not None
            srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            try:
                srv.bind(("127.0.0.1", self.port))
                srv.listen(16)
            except OSError as exc:
                srv.close()
                self.error = str(exc)
                self.log(f"[ingress] {self.name} port {self.port} busy ({exc}) - ingress disabled until freed")
                return False
            self._sock = srv
            self.error = None
            self._thread = threading.Thread(target=self._accept_loop, args=(srv,), daemon=True, name=f"in-{self.name}")
            self._thread.start()
            self.log(f"[ingress] {self.name} listening on 127.0.0.1:{self.port}")
            return True

    def _accept_loop(self, srv: socket.socket) -> None:
        while True:
            try:
                client, _ = srv.accept()
            except OSError:
                break
            if self._sock is not srv:
                try:
                    client.close()
                except OSError:
                    pass
                break
            try:
                client.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            except OSError:
                pass
            self.accepted += 1
            threading.Thread(target=self._dispatch, args=(client,), daemon=True, name=f"cl-{self.name}").start()

    def _dispatch(self, client: socket.socket) -> None:
        try:
            self.handler(client)
        except Exception as exc:
            self.log(f"[ingress] {self.name} connection failed: {exc}")
            try:
                client.close()
            except OSError:
                pass

    def stop(self) -> None:
        with self._lock:
            srv, self._sock = self._sock, None
        if srv is not None:
            try:
                srv.close()
            except OSError:
                pass
            self.log(f"[ingress] {self.name} stopped")

    def describe(self) -> dict:
        return {"name": self.name, "port": self.port, "bound": self.bound,
                "accepted": self.accepted, "error": self.error}


class LhUdpForwarder:
    """127.0.0.1:<port> LH_EventPacket UDP ABI ingress -> paired phone's LAN keyed UDP ingress.

    Mods/native games on the PC write plain 64-byte LH frames to 127.0.0.1:19800. While the phone
    route is active this forwarder wraps each datagram (LHK1 + HMAC tag) and sends it straight to
    the phone's VirtualBhaptics/TrueGear/LH adapter chain — no protocol round trip, lowest latency.
    In the LibreHaptics-desktop route it stays unbound so the desktop Player owns port 19800.
    """

    def __init__(self, router, port: int, phone_port: int, log):
        self.router = router
        self.port = int(port)
        self.phone_port = int(phone_port)
        self.log = log
        self._sock: socket.socket | None = None
        self._thread: threading.Thread | None = None
        self._lock = threading.Lock()
        self._tx: socket.socket | None = None
        self.error: str | None = None
        self.forwarded = 0
        self.dropped = 0
        self.bad = 0

    @property
    def bound(self) -> bool:
        return self._sock is not None

    def start(self) -> bool:
        with self._lock:
            if self._sock is not None:
                return True
            s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            try:
                s.bind(("127.0.0.1", self.port))
            except OSError as exc:
                s.close()
                self.error = str(exc)
                self.log(f"[lh-udp] port {self.port} busy ({exc}) - LH UDP forwarding idle")
                return False
            s.setblocking(False)
            self._sock = s
            self.error = None
            self._thread = threading.Thread(target=self._loop, args=(s,), daemon=True, name="lh-udp")
            self._thread.start()
            self.log(f"[lh-udp] listening on 127.0.0.1:{self.port} -> phone UDP :{self.phone_port} (keyed LHK1)")
            return True

    def _loop(self, s: socket.socket) -> None:
        while True:
            try:
                ready, _, _ = select.select([s], [], [], 0.25)
            except (OSError, ValueError):
                break
            if self._sock is not s:
                break
            if not ready:
                continue
            try:
                data, _addr = s.recvfrom(65536)
            except OSError:
                continue
            self._forward(data)

    def _forward(self, data: bytes) -> None:
        if self.router.route() != "phone":
            return
        if not lh_udp_payload_size_ok(data):
            self.bad += 1
            return
        target = self.router.state.resolve_target()
        key = str((target or {}).get("key") or "")
        if not target or not key:
            self.dropped += 1
            return
        try:
            wrapped = build_keyed_udp_datagram(key, data)
        except ValueError:
            self.dropped += 1
            return
        ip = target["ip"]
        scope = int(target.get("scope") or 0)
        try:
            tx = self._tx_socket(ip)
            if ":" in ip:
                tx.sendto(wrapped, (ip, self.phone_port, 0, scope))
            else:
                tx.sendto(wrapped, (ip, self.phone_port))
            self.forwarded += 1
        except OSError as exc:
            self.dropped += 1
            self.log(f"[lh-udp] send to {display_addr(ip, scope)}:{self.phone_port} failed: {exc}")

    def _tx_socket(self, ip: str) -> socket.socket:
        fam = socket.AF_INET6 if ":" in ip else socket.AF_INET
        if self._tx is None or self._tx.family != fam:
            if self._tx is not None:
                try:
                    self._tx.close()
                except OSError:
                    pass
            self._tx = socket.socket(fam, socket.SOCK_DGRAM)
        return self._tx

    def stop(self) -> None:
        with self._lock:
            s, self._sock = self._sock, None
        if s is not None:
            try:
                s.close()
            except OSError:
                pass
            self.log("[lh-udp] forwarding idle (port released)")
        if self._tx is not None:
            try:
                self._tx.close()
            except OSError:
                pass
            self._tx = None

    def describe(self) -> dict:
        return {"port": self.port, "phone_port": self.phone_port, "bound": self.bound,
                "forwarded": self.forwarded, "dropped": self.dropped, "bad": self.bad, "error": self.error}


class UnifiedRouter:
    """Routes protocol events either into LibreHaptics desktop (LH_EventPacket UDP) or to the paired phone."""

    def __init__(self, state: "RelayState", route_setting: str = "auto", lh_host: str = "127.0.0.1",
                 lh_port: int = LH_UDP_PORT, bhaptics_port: int = BHAPTICS_PORT,
                 bhaptics_secondary_port: int = BHAPTICS_SECONDARY_PORT,
                 bhaptics_legacy_port: int | None = BHAPTICS_LEGACY_PORT, listen_port: int = TRUEGEAR_WS_PORT,
                 bhaptics_phone_ports: dict[int, int] | None = None):
        self.state = state
        self._route_setting = route_setting if route_setting in ("auto", "phone", "librehaptics") else "auto"
        self.lh_host = lh_host
        self.lh_port = lh_port
        self.bhaptics_port = bhaptics_port
        self.bhaptics_secondary_port = bhaptics_secondary_port
        self.bhaptics_legacy_port = bhaptics_legacy_port
        self.listen_port = listen_port
        self.bhaptics_phone_ports = dict(bhaptics_phone_ports or {})
        self.lock = threading.RLock()
        self.librehaptics_running = False
        self.librehaptics_names: list[str] = []
        self._last_route_logged: str | None = None
        self.bhaptics_ports_bound: list[int] = []
        self.tg_registered: dict[str, dict] = {}
        self.bh_key_meta: dict[str, dict] = {}
        self.active_keys: dict[int, str] = {}
        self.timers: set[threading.Timer] = set()
        self.epoch = 0
        self.stats = {"lh_packets": 0, "phone_events": 0, "tg_clients": 0, "bh_clients": 0,
                      "tg_proxied": 0, "bh_proxied": 0}
        if ":" in (lh_host or ""):
            self._udp = socket.socket(socket.AF_INET6, socket.SOCK_DGRAM)
            self._lh_addr = (lh_host, lh_port, 0, 0)
        else:
            self._udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            self._lh_addr = (lh_host, lh_port)

        ports: list[int] = []
        for port in (bhaptics_port, bhaptics_secondary_port, bhaptics_legacy_port):
            if port and port not in ports:
                ports.append(port)
        self.bh_ingresses: dict[int, LocalTcpIngress] = {
            port: LocalTcpIngress(
                f"bhaptics-{port}", port,
                (lambda client, p=port: self.serve_bhaptics_client(client, p)), state.log)
            for port in ports
        }
        self.tg_ingress = LocalTcpIngress("truegear", listen_port, (lambda client: handle_client(state, client)), state.log)
        self.lh_udp = LhUdpForwarder(self, getattr(state, "lh_udp_port", LH_UDP_PORT),
                                     getattr(state, "phone_udp_port", LH_UDP_PORT), state.log)

    # ---- routing decision
    @property
    def route_setting(self) -> str:
        return self._route_setting

    @route_setting.setter
    def route_setting(self, value: str) -> None:
        if value not in ("auto", "phone", "librehaptics"):
            return
        self._route_setting = value
        if hasattr(self, "tg_ingress"):
            self.sync_ingress()

    def route(self) -> str:
        if self._route_setting in ("phone", "librehaptics"):
            return self._route_setting
        return "librehaptics" if self.librehaptics_running else "phone"

    def detect_once(self) -> None:
        names = _scan_librehaptics_processes()
        running = bool(names)
        with self.lock:
            changed = running != self.librehaptics_running
            self.librehaptics_running = running
            self.librehaptics_names = names
        if changed:
            if running:
                self.state.log(f"[route] LibreHaptics desktop detected ({', '.join(names[:3])}) - events go to LH UDP {self.lh_host}:{self.lh_port}")
            else:
                self.state.log("[route] LibreHaptics desktop not running - relay uses the phone target")
            self.sync_ingress()

    # ---- ingress lifecycle (web UI toggles + persisted settings + route-aware LH UDP)
    def sync_ingress(self) -> None:
        """Start/stop listeners from RelayState.ingress; LH UDP is bound only while the phone route is active."""
        settings = getattr(self.state, "ingress", {}) or {}
        want_tg = bool(settings.get("truegear", True))
        want_bh = bool(settings.get("bhaptics", True))
        want_lh = bool(settings.get("lh_udp", True)) and self.route() == "phone"
        if want_tg:
            if not self.tg_ingress.bound:
                self.tg_ingress.start()
        else:
            self.tg_ingress.stop()
        for ingress in self.bh_ingresses.values():
            if want_bh:
                if not ingress.bound:
                    ingress.start()
            else:
                ingress.stop()
        with self.lock:
            self.bhaptics_ports_bound = [p for p, ing in self.bh_ingresses.items() if ing.bound]
        if want_lh:
            if not self.lh_udp.bound:
                self.lh_udp.start()
        else:
            self.lh_udp.stop()

    def start(self) -> None:
        self.detect_once()
        self.sync_ingress()
        threading.Thread(target=self._detection_loop, daemon=True, name="lh-detect").start()

    def _detection_loop(self) -> None:
        while True:
            time.sleep(3.0)
            self.detect_once()

    def describe(self) -> dict:
        route = self.route()
        if self._route_setting == "phone":
            reason = "pinned to phone"
        elif self._route_setting == "librehaptics":
            reason = "pinned to LibreHaptics UDP"
        else:
            reason = ("auto: LibreHaptics desktop detected" if self.librehaptics_running
                      else "auto: no LibreHaptics desktop detected, using phone")
        return {"route": route, "setting": self._route_setting, "reason": reason,
                "librehaptics_running": self.librehaptics_running,
                "librehaptics_processes": list(self.librehaptics_names),
                "lh_host": self.lh_host, "lh_port": self.lh_port,
                "bhaptics_port": self.bhaptics_port, "bhaptics_ports_bound": list(self.bhaptics_ports_bound),
                "bhaptics_secondary_port": self.bhaptics_secondary_port,
                "bhaptics_legacy_port": self.bhaptics_legacy_port,
                "ingress": {
                    "truegear": self.tg_ingress.describe(),
                    "bhaptics": [ing.describe() for ing in self.bh_ingresses.values()],
                    "lh_udp": self.lh_udp.describe(),
                },
                "proxied": {"truegear": self.stats["tg_proxied"], "bhaptics": self.stats["bh_proxied"]},
                "lh_packets": self.stats["lh_packets"], "phone_events": self.stats["phone_events"],
                "tg_registered": len(self.tg_registered), "bh_keys": len(self.bh_key_meta),
                "active_keys": len(self.active_keys)}

    # ---- scheduling
    def schedule(self, delay_ms: float, fn) -> None:
        epoch = self.epoch
        if delay_ms <= 0.5:
            self._run_scheduled(epoch, fn)
            return

        def runner() -> None:
            with self.lock:
                self.timers.discard(timer)
            self._run_scheduled(epoch, fn)

        timer = threading.Timer(delay_ms / 1000.0, runner)
        timer.daemon = True
        with self.lock:
            self.timers.add(timer)
        timer.start()

    def _run_scheduled(self, epoch: int, fn) -> None:
        if epoch != self.epoch:
            return
        try:
            fn()
        except Exception as exc:
            self.state.log(f"[route] scheduled emit failed: {exc}")

    # ---- sink
    def emit_kinetic(self, position, energy: float, sharpness: float = 0.8, base_freq_hz: float = 180.0,
                     decay_ms: float = 45.0, spread_radius: float = 0.08, bus: int = 0, zone: int = 0,
                     flags: int = FLAG_ACTIVE_BRAKING, effect_hash: int = 0, label: str = "") -> None:
        h = int(effect_hash) & 0xFFFFFFFF
        if self.route() == "librehaptics":
            pkt = lh_kinetic_packet(position, energy, sharpness, base_freq_hz, decay_ms, spread_radius, bus, zone, flags, h)
            try:
                self._udp.sendto(pkt, self._lh_addr)
                self.stats["lh_packets"] += 1
            except OSError as exc:
                self.state.log(f"[lh] UDP send to {self.lh_host}:{self.lh_port} failed: {exc}")
            if h:
                with self.lock:
                    self.active_keys[h] = label or f"0x{h:08X}"
            return
        # Phone sink: pick the nearest TrueGear motors around the TCS position and send a real Shake effect.
        indices = truegear_indices_for_position(position, spread_radius)
        intensity = int(clamp(round(energy * 100.0), 1, 150))
        duration_ms = int(clamp(round(decay_ms), 30, 8000))
        effect_uuid = label or f"lh-{h:08x}"
        effect = {"name": effect_uuid, "uuid": effect_uuid, "keep": False, "priority": 0, "tracks": [{
            "action_type": "Shake", "intensity_mode": "FadeInAndOut", "start_time": 0, "end_time": duration_ms,
            "start_intensity": intensity, "end_intensity": intensity, "once": False, "interval": 0, "index": indices}]}
        payload = json.dumps({"Method": "play_effect_by_content", "Body": encode_effect_body(effect)})
        try:
            res = ws_send_text(self.listen_port, payload)
            if res.get("ok"):
                self.stats["phone_events"] += 1
            if h:
                with self.lock:
                    self.active_keys[h] = label or effect_uuid
        except OSError as exc:
            self.state.log(f"[route] phone emit failed: {exc}")

    def stop_hash(self, effect_hash: int, label: str = "") -> None:
        h = int(effect_hash) & 0xFFFFFFFF
        if not h:
            return
        with self.lock:
            key_label = self.active_keys.pop(h, "") or label
        if self.route() == "librehaptics":
            try:
                self._udp.sendto(lh_stop_packet(h), self._lh_addr)
            except OSError:
                pass
        elif key_label:
            try:
                ws_send_text(self.listen_port, json.dumps({"Method": "stop", "Uuid": key_label}))
            except OSError:
                pass

    def stop_key(self, key: str) -> None:
        self.stop_hash(fnv1a32(key) or 1, key)

    def stop_all(self) -> None:
        with self.lock:
            self.epoch += 1
            timers = list(self.timers)
            self.timers.clear()
            hashes = dict(self.active_keys)
            self.active_keys.clear()
        for t in timers:
            t.cancel()
        if self.route() == "librehaptics":
            for h in hashes:
                try:
                    self._udp.sendto(lh_stop_packet(h), self._lh_addr)
                except OSError:
                    pass
        elif hashes or True:
            try:
                ws_send_text(self.listen_port, json.dumps({"Method": "stop_all"}))
            except OSError:
                pass

    # ---- TrueGear ingest (LibreHaptics route)
    def play_truegear_effect(self, effect: dict, source_override: str | None = None) -> None:
        events = truegear_effect_events(effect, source_override)
        if not events:
            return
        name = events[0]["label"]
        self.state.log(f"[lh] TrueGear effect {name}: {len(events)} packet(s) -> {self.route()} sink")
        for item in events:
            kwargs = item["kwargs"]
            if item["kind"] == "ems":
                kwargs = dict(kwargs)
            self.schedule(item["delay_ms"], lambda kw=kwargs: self.emit_kinetic(**kw))

    def serve_truegear_connection(self, client: socket.socket) -> None:
        peer = client.getpeername()
        head, rest = read_http_head(client)
        accept = http_ws_accept(head)
        if not accept:
            try:
                client.sendall(http_short_error(400, "WebSocket upgrade required"))
            except OSError:
                pass
            client.close()
            return
        try:
            client.sendall(("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                            f"Sec-WebSocket-Accept: {accept}\r\n\r\n").encode("ascii"))
        except OSError:
            client.close()
            return
        client.settimeout(None)
        self.stats["tg_clients"] += 1
        req_line = head.split(b"\r\n", 1)[0].decode("latin-1", "replace")
        self.state.log(f"[lh] TrueGear client {peer[0]}:{peer[1]} connected ({req_line}) - mapping to LibreHaptics UDP {self.lh_host}:{self.lh_port}")
        reader = WsReader(client, rest)
        try:
            while True:
                msg = reader.read_message()
                if msg is None:
                    break
                resp = self.process_truegear_message(msg)
                if resp:
                    ws_send_frame(client, 0x1, resp)
        except Exception:
            pass
        finally:
            try:
                client.close()
            except OSError:
                pass
            self.state.log(f"[lh] TrueGear client {peer[0]}:{peer[1]} disconnected")

    def process_truegear_message(self, text: str) -> str | None:
        try:
            root = json.loads(text)
        except Exception:
            return None
        if not isinstance(root, dict):
            return None
        method = _ci_str(root, "Method", "method").lower()
        if method in ("play_no_registered", "play_effect_by_content"):
            body = _ci_get(root, "Body", "body", "Result", "result")
            effect = decode_effect_body(body)
            if effect is not None:
                self.play_truegear_effect(effect)
            return None
        if method in ("play", "play_effect", "play_effect_by_uuid"):
            event = _ci_str(root, "Uuid", "uuid", "EventName", "eventName", "Body", "body", "Result", "result")
            if event:
                found = self.tg_registered.get(event.lower())
                if found is not None:
                    self.play_truegear_effect(found, event)
                else:
                    self.state.log(f"[lh] TrueGear key '{event}' not registered - ignored")
            return None
        if method in ("seek_by_uuid", "pre_seek_effect"):
            uuid = _ci_str(root, "Uuid", "uuid", "EventName", "eventName", "Body", "body")
            if uuid:
                found = self.tg_registered.get(uuid.lower()) or synth_truegear_fallback_effect(uuid)
                return json.dumps({"Method": "seek_by_uuid", "Result": encode_effect_body(found)}, separators=(",", ":"))
            return '{"Method":"seek_by_uuid","Result":""}'
        if method == "register":
            body = _ci_get(root, "Body", "body", "Result", "result")
            effect = decode_effect_body(body)
            name = _ci_str(root, "EventName", "eventName")
            if effect is not None:
                keys = [name] if name else []
                for f in ("Uuid", "uuid", "Name", "name"):
                    v = effect.get(f)
                    if isinstance(v, str) and v.strip():
                        keys.append(v.strip())
                for k in keys:
                    self.tg_registered[k.lower()] = effect
            return None
        if method in ("ping", "status"):
            return '{"connected":true,"device":"TrueGear Vest (LH Virtual)","status":"OK"}'
        if method in ("stop", "stop_all"):
            key = _ci_str(root, "Uuid", "uuid", "EventName", "eventName", "Body", "body")
            if method == "stop" and key:
                self.stop_key(key)
            else:
                self.stop_all()
            return '{"status":"stopped"}'
        return None

    # ---- bHaptics ingest
    def serve_bhaptics_client(self, client: socket.socket, port: int) -> None:
        """bHaptics WS connection: proxy raw to the phone (phone route) or adapt locally (LibreHaptics/UDP route)."""
        if self.route() == "phone":
            if not self.state.resolve_target():
                refuse_client(client, 503, "No phone selected or paired - open the relay web UI")
                self.state.log(f"[bhaptics] :{port} refused - no phone selected/paired yet")
                return
            self.stats["bh_proxied"] += 1
            phone_port = self.bhaptics_phone_ports.get(port, port)
            self.state.log(f"[bhaptics] :{port} -> phone :{phone_port} transparent proxy (phone adapts to LibreHaptics)")
            proxy_client_to_phone(self.state, client, upstream_port=phone_port)
            return
        self.serve_bhaptics_connection(client, port)

    def serve_bhaptics_connection(self, client: socket.socket, port: int) -> None:
        peer = client.getpeername()
        head, rest = read_http_head(client)
        accept = http_ws_accept(head)
        status_json = bhaptics_device_status_json(list(self.active_keys.values()))
        if not accept:
            body = status_json.encode("utf-8")
            try:
                client.sendall(b"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n"
                               + f"Content-Length: {len(body)}\r\nConnection: close\r\n\r\n".encode("ascii") + body)
            except OSError:
                pass
            client.close()
            return
        try:
            client.sendall(("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                            f"Sec-WebSocket-Accept: {accept}\r\n\r\n").encode("ascii"))
            ws_send_frame(client, 0x1, status_json)
        except OSError:
            client.close()
            return
        client.settimeout(None)
        self.stats["bh_clients"] += 1
        req_line = head.split(b"\r\n", 1)[0].decode("latin-1", "replace")
        self.state.log(f"[bhaptics] client {peer[0]}:{peer[1]} connected on :{port} ({req_line})")
        reader = WsReader(client, rest)
        try:
            while True:
                msg = reader.read_message()
                if msg is None:
                    break
                resp = self.process_bhaptics_message(msg)
                if resp:
                    ws_send_frame(client, 0x1, resp)
        except Exception:
            pass
        finally:
            try:
                client.close()
            except OSError:
                pass
            self.state.log(f"[bhaptics] client {peer[0]}:{peer[1]} disconnected")

    def process_bhaptics_message(self, text: str) -> str | None:
        try:
            root = json.loads(text)
        except Exception:
            return None
        if not isinstance(root, dict):
            return None
        status_json = lambda: bhaptics_device_status_json(list(self.active_keys.values()))

        register = _ci_get(root, "Register", "register")
        if isinstance(register, list):
            for item in register:
                if not isinstance(item, dict):
                    continue
                key = _ci_str(item, "Key", "key")
                if not key:
                    continue
                project = _ci_get(item, "Project", "project", default=item)
                self.bh_key_meta[key.lower()] = bhaptics_parse_project(project)
                self.state.log(f"[bhaptics] registered key '{key}' ({self.bh_key_meta[key.lower()]['freq']:.0f} Hz layer)")
        submit = _ci_get(root, "Submit", "submit")
        if isinstance(submit, list):
            for item in submit:
                if isinstance(item, dict):
                    self._bhaptics_submit(item)
        play = _ci_get(root, "Play", "play")
        if isinstance(play, dict):
            name = _ci_str(play, "eventName", "EventName") or "sdk2_event"
            intensity = _ci_num(play, "intensity", "Intensity", default=1.0)
            duration = _ci_num(play, "duration", "Duration", default=1.0)
            has_spatial = any(_ci_get(play, n) is not None and isinstance(_ci_get(play, n), (int, float))
                              for n in ("angleX", "offsetAngleX", "offsetY"))
            override = bhaptics_angle_position(_ci_num(play, "angleX", "offsetAngleX", default=0.0),
                                               _ci_num(play, "offsetY", default=0.0)) if has_spatial else None
            self._bhaptics_emit_key(name, intensity, duration, override)
        if _ci_get(root, "StopAll", "stopAll") is not None:
            self.stop_all()
            return status_json()
        for prop in ("Stop", "stop", "StopByEvent", "stopByEvent"):
            if prop in root:
                key = self._bhaptics_extract_key(root[prop])
                if key:
                    self.stop_key(key)
                else:
                    self.stop_all()
                return status_json()
        for prop in ("IsPlaying", "isPlaying", "IsPlayingByEvent", "isPlayingByEvent"):
            if prop in root:
                key = self._bhaptics_extract_key(root[prop])
                active = list(self.active_keys.values())
                playing = bool(active) if not key else (fnv1a32(key) in self.active_keys)
                return json.dumps({"isPlaying": playing, "key": key or "", "ActiveKeys": active})
        if "Command" in root or "command" in root:
            cmd = str(_ci_get(root, "Command", "command") or "")
            low = cmd.lower()
            if any(w in low for w in ("device", "ping", "status", "isplaying")):
                return status_json()
            if low in ("stopall", "turnoffall"):
                self.stop_all()
                return status_json()
        if _ci_get(root, "GetDeviceList", "getDeviceList") is not None:
            return status_json()
        return None

    @staticmethod
    def _bhaptics_extract_key(value) -> str:
        if isinstance(value, str):
            return value.strip()
        if isinstance(value, dict):
            return _ci_str(value, "eventName", "EventName", "key", "Key")
        return ""

    def _bhaptics_submit(self, item: dict) -> None:
        typ = (_ci_str(item, "Type", "type") or "key").lower()
        key = _ci_str(item, "Key", "key") or "bhaptics_event"
        params = _ci_get(item, "Parameters", "parameters")
        intensity = _ci_num(params, "intensity", "Intensity", default=1.0) if isinstance(params, dict) else 1.0
        duration = _ci_num(params, "duration", "Duration", default=1.0) if isinstance(params, dict) else 1.0
        override = None
        if isinstance(params, dict) and any(_ci_get(params, n) is not None and isinstance(_ci_get(params, n), (int, float))
                                            for n in ("offsetAngleX", "offsetY")):
            override = bhaptics_angle_position(_ci_num(params, "offsetAngleX", default=0.0),
                                               _ci_num(params, "offsetY", default=0.0))
        if typ in ("key", "submitregistered"):
            self._bhaptics_emit_key(key, intensity, duration, override)
        elif typ == "dot":
            position = _ci_str(item, "Position", "position") or "VestFront"
            dots: list[tuple[int, float]] = []
            dot_arr = _ci_get(item, "DotPoints", "dotPoints")
            if isinstance(dot_arr, list):
                for d in dot_arr:
                    if isinstance(d, dict):
                        dots.append((_ci_int(d, "Index", "index", default=0), _ci_num(d, "Intensity", "intensity", default=0.0)))
            else:
                mv = _ci_get(item, "motorValues")
                if isinstance(mv, list):
                    for i, v in enumerate(mv):
                        if isinstance(v, (int, float)) and not isinstance(v, bool):
                            dots.append((i, float(v)))
            if dots:
                self._bhaptics_emit_dot(key, position, dots)
        elif typ in ("turnoff", "stop"):
            if key:
                self.stop_key(key)
        elif typ in ("turnoffall", "stopall"):
            self.stop_all()
        elif typ == "path":
            position = _ci_str(item, "Position", "position") or "VestFront"
            is_back = "back" in position.lower()
            pts = _ci_get(item, "PathPoints", "pathPoints")
            if isinstance(pts, list):
                h = fnv1a32(key) or 1
                for pt in pts:
                    if not isinstance(pt, dict):
                        continue
                    x = _ci_num(pt, "X", "x", default=0.5)
                    y = _ci_num(pt, "Y", "y", default=0.5)
                    val = _ci_num(pt, "Intensity", "intensity", default=100.0)
                    self.emit_kinetic(bhaptics_path_position(x, y, is_back), clamp(val / 100.0, 0.0, 1.5),
                                      sharpness=0.7, base_freq_hz=140.0, decay_ms=60.0, spread_radius=0.15,
                                      bus=BUS_CRITICAL_IMPACT, zone=ZONE_TORSO, effect_hash=h, label=key)

    def _bhaptics_emit_key(self, key: str, intensity: float, duration: float, override_pos=None) -> None:
        if not math.isfinite(intensity):
            intensity = 1.0
        if not math.isfinite(duration):
            duration = 1.0
        energy = clamp(intensity, 0.0, 1.5)
        safe_duration = clamp(duration, 0.05, 20.0)
        meta = self.bh_key_meta.get(key.lower()) or {"freq": 180.0, "decay": 80.0, "position": (0.0, 0.4, 1.0),
                                                     "spread": 0.08, "keyframes": []}
        h = fnv1a32(key) or 1
        if override_pos is not None or not meta.get("keyframes"):
            pos = override_pos if override_pos is not None else meta["position"]
            decay = clamp(safe_duration * 1000.0, 20.0, 8000.0)
            self.emit_kinetic(pos, energy, sharpness=0.8, base_freq_hz=meta["freq"], decay_ms=decay,
                              spread_radius=meta["spread"], bus=BUS_CRITICAL_IMPACT, zone=ZONE_TORSO,
                              effect_hash=h, label=key)
            return
        for kf in meta["keyframes"]:
            t_ms = clamp(kf["time_ms"], 0.0, 20000.0)
            pos = kf["position"]
            self.schedule(t_ms, lambda p=pos: self.emit_kinetic(
                p, energy, sharpness=0.8, base_freq_hz=meta["freq"], decay_ms=meta["decay"],
                spread_radius=meta["spread"], bus=BUS_CRITICAL_IMPACT, zone=ZONE_TORSO,
                effect_hash=h, label=key))

    def _bhaptics_emit_dot(self, key: str, position: str, dots: list[tuple[int, float]]) -> None:
        low = position.lower()
        h = fnv1a32(key) or 1
        max_norm = clamp(max((v for _, v in dots), default=0.0) / 100.0, 0.0, 1.0)
        if "head" in low:
            self.emit_kinetic((0.0, 1.4, 0.8), max_norm, sharpness=0.7, base_freq_hz=160.0, decay_ms=70.0,
                              spread_radius=0.25, bus=BUS_CRITICAL_IMPACT, zone=ZONE_HEAD, flags=FLAG_HEADSHOT,
                              effect_hash=h, label=key)
            return
        if "handl" in low:
            self.emit_kinetic((-1.8, 0.4, 0.8), max_norm, sharpness=0.8, base_freq_hz=180.0, decay_ms=50.0,
                              spread_radius=0.15, bus=BUS_UI_FEEDBACK, zone=ZONE_HAND_LEFT, effect_hash=h, label=key)
            return
        if "handr" in low:
            self.emit_kinetic((1.8, 0.4, 0.8), max_norm, sharpness=0.8, base_freq_hz=180.0, decay_ms=50.0,
                              spread_radius=0.15, bus=BUS_UI_FEEDBACK, zone=ZONE_HAND_RIGHT, effect_hash=h, label=key)
            return
        if "forearml" in low or "arml" in low:
            self.emit_kinetic((-1.5, 0.5, 0.6), max_norm, sharpness=0.7, base_freq_hz=150.0, decay_ms=65.0,
                              spread_radius=0.2, bus=BUS_CRITICAL_IMPACT, zone=ZONE_ARM_LEFT, effect_hash=h, label=key)
            return
        if "forearmr" in low or "armr" in low:
            self.emit_kinetic((1.5, 0.5, 0.6), max_norm, sharpness=0.7, base_freq_hz=150.0, decay_ms=65.0,
                              spread_radius=0.2, bus=BUS_CRITICAL_IMPACT, zone=ZONE_ARM_RIGHT, effect_hash=h, label=key)
            return
        if "foot" in low:
            self.emit_kinetic((0.0, -1.5, 0.3), max_norm, sharpness=0.6, base_freq_hz=90.0, decay_ms=80.0,
                              spread_radius=0.3, bus=BUS_ENVIRONMENT, zone=ZONE_FEET, effect_hash=h, label=key)
            return
        is_back = "back" in low
        sum_w = sum_x = sum_y = sum_z = 0.0
        max_norm_i = 0.0
        positions: list[tuple] = []
        for raw_index, raw_intensity in dots:
            if raw_intensity <= 0.01:
                continue
            topo_idx = raw_index + 20 if (is_back and raw_index < 20) else raw_index
            if 0 <= topo_idx < 40:
                k = topo_idx if topo_idx < 20 else topo_idx - 20
                row, col = divmod(k, 4)
                pos = (LH_COLS_X[col], LH_ROWS_Y[row], 1.0 if topo_idx < 20 else -1.0)
            else:
                pos = (0.0, 0.0, -1.0 if is_back else 1.0)
            weight = clamp(raw_intensity, 0.0, 100.0)
            sum_x += pos[0] * weight
            sum_y += pos[1] * weight
            sum_z += pos[2] * weight
            sum_w += weight
            max_norm_i = max(max_norm_i, weight)
            positions.append(pos)
        centroid = (sum_x / sum_w, sum_y / sum_w, sum_z / sum_w) if sum_w > 1e-4 else (0.0, 0.0, -1.0 if is_back else 1.0)
        max_dist = 0.0
        for pos in positions:
            d = math.sqrt((centroid[0] - pos[0]) ** 2 + (centroid[1] - pos[1]) ** 2 + (centroid[2] - pos[2]) ** 2)
            max_dist = max(max_dist, d)
        spread = clamp(max(0.38, max_dist + 0.25), 0.38, 1.0)
        self.emit_kinetic(centroid, clamp(max_norm_i / 100.0, 0.0, 1.0), sharpness=0.75, base_freq_hz=150.0,
                          decay_ms=70.0, spread_radius=spread, bus=BUS_CRITICAL_IMPACT, zone=ZONE_TORSO,
                          effect_hash=h, label=key)


def truegear_indices_for_position(position, spread_radius: float) -> list[int]:
    """Phone sink: TrueGear motors around a TCS point (front 0..19, back 100..119), nearest fallback."""
    x, y, z = position
    base = 0 if z >= 0 else 100
    cands = []
    for i in range(20):
        row, col = divmod(i, 4)
        d = math.sqrt((x - LH_COLS_X[col]) ** 2 + (y - LH_ROWS_Y[row]) ** 2)
        cands.append((d, base + i))
    cands.sort()
    radius = max(0.25, abs(spread_radius))
    in_range = [idx for d, idx in cands if d <= radius]
    if not in_range:
        in_range = [cands[0][1]]
    return sorted(in_range)[:20]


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
.toggle{display:flex;align-items:center;gap:10px;padding:8px 0;border-top:1px solid var(--line);cursor:pointer;flex-wrap:wrap}
.toggle:first-of-type{border-top:0}
.toggle input[type=checkbox]{width:16px;height:16px;accent-color:var(--accent);flex:none}
.toggle .tname{font-weight:600;font-size:13px;min-width:170px}
.toggle .meta{margin:0}
.row{display:flex;align-items:center;gap:10px;margin:6px 0}
.row label{width:140px;color:var(--muted);font-size:12px}
input[type=range]{flex:1;accent-color:var(--accent)}
select,input[type=text]{background:#17191e;color:var(--text);border:1px solid var(--line);border-radius:6px;padding:7px 9px;font:12px var(--mono)}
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
  <div class="brand"><span id="relayDot" class="dot off"></span>LibreHaptics <b>Phone Relay</b> <span id="ver" style="font:11px var(--mono);color:var(--muted)"></span></div>
  <div style="text-align:right"><div id="target" class="target">connecting...</div><div id="route" class="target"></div></div>
</header>
<main>
  <section class="card">
    <h2>Phones on your network</h2>
    <p class="hint">Phones running the app with the PC link enabled broadcast a beacon every 2 s (UDP <span id="dport">19877</span>) - no IP address needed. Click PAIR and compare the number with the phone.</p>
    <div id="phones"></div>
  </section>
  <section class="card" id="ctlCard">
    <h2>Connection control</h2>
    <div class="row"><label>Haptics route</label><select id="routeSel"><option value="auto">auto (detect LibreHaptics desktop)</option><option value="phone">phone only (pin)</option><option value="librehaptics">LibreHaptics UDP only (pin)</option></select><button id="routeBtn">APPLY</button></div>
    <div class="row"><label>Manual phone IP</label><input id="manualIp" type="text" placeholder="192.168.x.x" style="flex:1"><button id="manualBtn">USE IP</button><button id="manualClear" class="ghost">CLEAR</button></div>
    <div class="buttons"><button id="releaseBtn" class="danger">RELEASE VEST TO PC</button><button id="dlDiag" class="ghost">DOWNLOAD DIAGNOSTICS</button></div>
    <div id="chain" class="status"></div>
    <div id="ctlStatus" class="status"></div>
  </section>
  <section class="card" id="ingCard">
    <h2>Ingress &amp; forwarding</h2>
    <p class="hint">Local protocol front doors on 127.0.0.1. <b>Phone route:</b> transparent proxy with key injected - the phone adapts the protocol to LibreHaptics and drives whichever vest is connected. <b>LibreHaptics route:</b> events are converted here into LH_EventPacket UDP. The LH UDP ingress is bound only while the phone route is active (the desktop Player owns 19800 otherwise).</p>
    <label class="toggle"><input type="checkbox" id="ingTg"><span class="tname">TrueGear WS</span><span class="meta" id="ingTgMeta"></span></label>
    <label class="toggle"><input type="checkbox" id="ingBh"><span class="tname">bHaptics WS (SDK1+2)</span><span class="meta" id="ingBhMeta"></span></label>
    <label class="toggle"><input type="checkbox" id="ingLh"><span class="tname">LibreHaptics UDP ABI</span><span class="meta" id="ingLhMeta"></span></label>
    <div id="ingStatus" class="status"></div>
  </section>
  <section class="card" id="pairCard">
    <h2>Pairing</h2>
    <div id="pairBody"></div>
  </section>
  <section class="card">
    <h2>Test vibrations</h2>
    <p class="hint">Sends real effects through the enabled ingresses to the phone (key injected) - tests discovery, pairing, key and forwarding end-to-end for each supported protocol.</p>
    <div class="row"><label>Intensity (1-150)</label><input type="range" id="intensity" min="1" max="150" value="60"><span class="val" id="intVal">60</span></div>
    <div class="row"><label>Duration (ms)</label><input type="range" id="duration" min="50" max="1500" step="50" value="300"><span class="val" id="durVal">300</span></div>
    <div class="buttons">
      <button data-pattern="front">FRONT PULSE</button>
      <button data-pattern="back">BACK PULSE</button>
      <button data-pattern="all">ALL SHAKE</button>
      <button data-pattern="center">CENTER THUMP</button>
      <button id="bhTest">bHAPTICS DOT</button>
      <button id="lhTest">LH UDP PULSE</button>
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
  $('ver').textContent = state.relay_version ? ('v'+state.relay_version) : '';
  $('target').textContent = t ? ((t.source==='paired'?'paired: ':'manual: ')+t.name+' ('+t.ip+')') : 'no phone selected - pair one below';
  $('relayDot').className='dot '+(t?'on':'off');
  const r=state.router;
  $('route').textContent = r ? ('route: '+(r.route==='librehaptics'?'LibreHaptics UDP '+r.lh_port+' (unified)':'phone'+(r.setting==='auto'?' (no LibreHaptics detected)':''))+(r.bhaptics_ports_bound.length?' · bHaptics ws :'+r.bhaptics_ports_bound.join(','):'')) : '';
  if(r) $('routeSel').value = r.setting || 'auto';
  const ig=state.ingress||{truegear:true,bhaptics:true,lh_udp:true};
  $('ingTg').checked=!!ig.truegear; $('ingBh').checked=!!ig.bhaptics; $('ingLh').checked=!!ig.lh_udp;
  const ingInfo=r&&r.ingress;
  if(ingInfo){
    const tg=ingInfo.truegear, bh=(ingInfo.bhaptics||[]), lh=ingInfo.lh_udp;
    $('ingTgMeta').textContent=tg.bound?('listening 127.0.0.1:'+tg.port+' · proxied '+(r.proxied?r.proxied.truegear:0)):('off'+(tg.error?' ('+tg.error+')':''));
    const bhBound=bh.filter(b=>b.bound).map(b=>b.port);
    const bhErr=bh.find(b=>b.error);
    $('ingBhMeta').textContent=bhBound.length?('listening '+bhBound.map(p=>':'+p).join(' ')+' · proxied '+(r.proxied?r.proxied.bhaptics:0)):('off'+(bhErr?' ('+bhErr.error+')':''));
    $('ingLhMeta').textContent=lh.bound?('listening 127.0.0.1:'+lh.port+' -> phone UDP :'+lh.phone_port+' · forwarded '+lh.forwarded+(lh.dropped?(' · dropped '+lh.dropped):'')):(r.route==='librehaptics'?'idle (LibreHaptics route owns :'+lh.port+')':('off'+(lh.error?' ('+lh.error+')':'')));
  }
  if(state.manual && state.manual.ip && !$('manualIp').value) $('manualIp').value = state.manual.ip;
  const pt = state.phone_telemetry;
  $('chain').textContent = t ? ('PC relay → ' + t.name + ' · ' + (pt ? ('phone v' + (pt.phoneVersion || '?') + ' · vest ' + (pt.vestConnected ? 'connected' : 'disconnected') + (pt.batteryPct > 0 ? ' ' + pt.batteryPct + '%' : '') + (pt.releasedToPc ? ' · RELEASED TO PC' : '') + ' · RTT ' + pt.rttMs + ' ms · ' + state.phone_telemetry_age + ' s ago') : 'no phone telemetry yet (keepalive pending)')) : 'no phone target - pair one below';
  $('dport').textContent=state.discovery_port;
  const list=$('phones');
  if(!state.phones.length){
    list.innerHTML='<div class="hint">No phone beacons heard yet. On the phone: USER view &rarr; ENABLE PC LINK, phone and PC on the same WiFi.</div>';
  } else {
    list.innerHTML=state.phones.map(p=>{
      const id=esc(p.id), n=esc(p.name), ip=esc(p.ip);
      const other=(p.ip6 && p.ip6!==p.ip)?(' &middot; IPv6 '+esc(p.ip6)):((p.ip4 && p.ip4!==p.ip)?(' &middot; IPv4 '+esc(p.ip4)):'');
      const use=(p.paired && !p.selected)?'<button onclick="act(\'select\',{id:\''+id+'\'})">USE</button>':'';
      const pair='<button class="primary" onclick="act(\'pair\',{id:\''+id+'\'})">'+(p.paired?'RE-PAIR':'PAIR')+'</button>';
      const forget=p.paired?'<button class="ghost" onclick="act(\'forget\',{id:\''+id+'\'})">FORGET</button>':'';
      return '<div class="phone"><div><div class="name">'+n+
        '<span class="badge '+(p.online?'on':'off')+'">'+(p.online?'ONLINE':'OFFLINE')+'</span>'+
        (p.paired?'<span class="badge paired">PAIRED</span>':'')+'</div>'+
        '<div class="meta">'+ip+other+' &middot; pairing TCP '+state.control_port+' &middot; key '+(p.hasKey?'set':'none')+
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
$('routeBtn').onclick=()=>api('/api/route',{route:$('routeSel').value}).then(r=>{state=r;render();setStatus('ctlStatus','Route pinned','ok');}).catch(e=>setStatus('ctlStatus',e.message,'err'));
function setIngress(name, enabled){
  api('/api/ingress',{name, enabled}).then(r=>{state=r;render();setStatus('ingStatus', name+(enabled?' enabled':' disabled'),'ok');}).catch(e=>{setStatus('ingStatus',e.message,'err');refresh();});
}
$('ingTg').onchange=e=>setIngress('truegear', e.target.checked);
$('ingBh').onchange=e=>setIngress('bhaptics', e.target.checked);
$('ingLh').onchange=e=>setIngress('lh_udp', e.target.checked);
$('bhTest').onclick=()=>{ setStatus('testStatus','bHaptics WS test...',''); api('/api/test_bhaptics',{}).then(r=>setStatus('testStatus', r.ok?('OK: '+(r.detail||'')):('failed: '+(r.detail||'')), r.ok?'ok':'err')).catch(e=>setStatus('testStatus',e.message,'err')); };
$('lhTest').onclick=()=>{ setStatus('testStatus','LH UDP test...',''); api('/api/test_lh',{}).then(r=>setStatus('testStatus', r.ok?('OK: '+(r.detail||'')):('failed: '+(r.detail||'')), r.ok?'ok':'err')).catch(e=>setStatus('testStatus',e.message,'err')); };
$('manualBtn').onclick=()=>api('/api/manual',{ip:$('manualIp').value}).then(r=>{state=r;render();setStatus('ctlStatus','Manual IP active','ok');}).catch(e=>setStatus('ctlStatus',e.message,'err'));
$('manualClear').onclick=()=>api('/api/manual_clear',{}).then(r=>{state=r;render();setStatus('ctlStatus','Manual IP cleared','ok');}).catch(e=>setStatus('ctlStatus',e.message,'err'));
$('releaseBtn').onclick=()=>{ if(!confirm('Disconnect the phone from the vest and disable phone auto-connect so this PC can connect BLE directly?')) return; setStatus('ctlStatus','releasing...',''); api('/api/release',{}).then(r=>{setStatus('ctlStatus','Released to PC: '+r.detail,'ok'); refresh();}).catch(e=>setStatus('ctlStatus',e.message,'err')); };
$('dlDiag').onclick=()=>{ const blob=new Blob([JSON.stringify({at:new Date().toISOString(),relay:state},null,2)],{type:'application/json'}); const a=document.createElement('a'); a.href=URL.createObjectURL(blob); a.download='librehaptics-relay-diagnostics.json'; a.click(); setTimeout(()=>URL.revokeObjectURL(a.href),1000); };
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
        if path == "/api/ingress":
            name = str(body.get("name") or "")
            if name not in ("truegear", "bhaptics", "lh_udp"):
                self._json({"error": "name must be truegear, bhaptics or lh_udp"}, 400)
                return
            enabled = bool(body.get("enabled"))
            with st.lock:
                st.ingress[name] = enabled
                st.save_store_locked()
                router = getattr(st, "router", None)
                if router is not None:
                    router.sync_ingress()
                st.log(f"[ingress] {name} {'enabled' if enabled else 'disabled'} from web UI")
            self._json(st.snapshot())
            return
        if path == "/api/test_bhaptics":
            router = getattr(st, "router", None)
            target = st.resolve_target()
            if not target:
                self._json({"ok": False, "detail": "No phone selected or paired"}, 502)
                return
            if router is None or not router.bhaptics_port:
                self._json({"ok": False, "detail": "bHaptics ingress is not configured"}, 502)
                return
            payload = json.dumps({"Submit": [{"Type": "dot", "Key": "relay-web-test", "Position": "VestFront",
                                              "DotPoints": [{"Index": 12, "Intensity": 90}]}]})
            try:
                res = ws_send_text(router.bhaptics_port, payload)
                res["phone"] = target["name"]
                st.log(f"[test] bHaptics dot -> {target['name']}: {'ok' if res['ok'] else res['detail']}")
            except OSError as exc:
                res = {"ok": False, "detail": str(exc), "phone": target["name"]}
            self._json(res, 200 if res.get("ok") else 502)
            return
        if path == "/api/test_lh":
            router = getattr(st, "router", None)
            target = st.resolve_target()
            if not target:
                self._json({"ok": False, "detail": "No phone selected or paired"}, 502)
                return
            if router is None or router.route() != "phone" or not router.lh_udp.bound:
                self._json({"ok": False, "detail": "LH UDP forwarding is idle (needs the phone route and the lh_udp ingress enabled)"}, 502)
                return
            pkt = lh_kinetic_packet((0.0, 0.3, 1.0), energy=0.75, sharpness=0.75, base_freq_hz=180.0,
                                    decay_ms=220.0, spread_radius=0.25, bus=BUS_CRITICAL_IMPACT, zone=ZONE_TORSO,
                                    flags=FLAG_ACTIVE_BRAKING, effect_hash=0)
            try:
                snd = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
                try:
                    snd.sendto(pkt, ("127.0.0.1", st.lh_udp_port))
                finally:
                    snd.close()
                res = {"ok": True, "phone": target["name"],
                       "detail": f"LH pulse sent to 127.0.0.1:{st.lh_udp_port} -> {target['name']} UDP :{st.phone_udp_port}"}
                st.log(f"[test] LH UDP pulse -> {target['name']}: sent")
            except OSError as exc:
                res = {"ok": False, "detail": str(exc), "phone": target["name"]}
            self._json(res, 200 if res.get("ok") else 502)
            return
        if path == "/api/route":
            val = str(body.get("route") or "auto")
            if val not in ("auto", "phone", "librehaptics"):
                self._json({"error": "route must be auto, phone or librehaptics"}, 400)
                return
            with st.lock:
                st.route_pref = val
                st.save_store_locked()
                router = getattr(st, "router", None)
                if router is not None:
                    router.route_setting = val
                st.log(f"[route] pinned route set to {val} from web UI")
            self._json(st.snapshot())
            return
        if path == "/api/manual":
            ip = str(body.get("ip") or "").strip()
            valid = False
            for fam in (socket.AF_INET, socket.AF_INET6):
                try:
                    socket.inet_pton(fam, ip)
                    valid = True
                    break
                except OSError:
                    pass
            if not valid:
                self._json({"error": "Enter a valid IPv4 or IPv6 address"}, 400)
                return
            with st.lock:
                key = ""
                if st.selected_id and st.selected_id in st.paired:
                    key = str(st.paired[st.selected_id].get("key") or "")
                if not key:
                    key = str(st.manual_key or "")
                if not key and any((p.get("hasKey") for p in st.phones.values())):
                    self._json({"error": "Access key required: pair the phone once first"}, 400)
                    return
                st.manual_phone = ip
                st.manual_key = key or None
                st.manual_override = True
                st.log(f"manual phone IP override: {ip}")
            self._json(st.snapshot())
            return
        if path == "/api/manual_clear":
            with st.lock:
                st.manual_override = False
                st.log("manual phone IP override cleared")
            self._json(st.snapshot())
            return
        if path == "/api/release":
            target = st.resolve_target()
            if not target:
                self._json({"ok": False, "detail": "No phone selected or paired"}, 502)
                return
            res = control_request(st, target, {"op": "release_vest", "proto": PROTOCOL,
                                               "client": socket.gethostname() + " Relay",
                                               "key": target.get("key") or ""})
            ack = res["msg"]
            ok = res["ok"] and ack.get("op") == "release_ack"
            if ok:
                st.log(f"[release] {target.get('name') or target['ip']} released the vest to this PC - phone auto-connect is now OFF")
            else:
                st.log(f"[release] {target.get('name') or target['ip']} failed: {res['detail']}")
            self._json({"ok": ok, "detail": res["detail"], "rttMs": res["rttMs"], "ack": ack}, 200 if ok else 502)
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

def resolve_control_port(state: RelayState, target: dict) -> int:
    pid = target.get("id")
    ctl = state.control_port
    with state.lock:
        ph = state.phones.get(pid) if pid else None
        rec = state.paired.get(pid) if pid else None
        if ph and ph.get("ctl"):
            ctl = int(ph["ctl"])
        elif rec and rec.get("ctl"):
            ctl = int(rec["ctl"])
    return ctl


def control_request(state: RelayState, target: dict, payload: dict, timeout: float = 2.0) -> dict:
    """One authenticated JSON op on the phone's pairing/control TCP port; returns {ok,msg,detail,rttMs,ctl}."""
    ctl = resolve_control_port(state, target)
    sock = None
    t0 = time.perf_counter()
    try:
        sock = tcp_connect(target["ip"], ctl, timeout=timeout, scope=int(target.get("scope") or 0))
        sock.settimeout(timeout)
        sock.sendall((json.dumps(payload) + "\n").encode("utf-8"))
        reader = sock.makefile("rb")
        line = reader.readline(4096)
        msg = json.loads(line.decode("utf-8", "replace")) if line else {}
        rtt = round((time.perf_counter() - t0) * 1000.0, 1)
        ok = msg.get("status") == "ok"
        return {"ok": ok, "msg": msg, "detail": str(msg.get("status") or "no reply"), "rttMs": rtt, "ctl": ctl}
    except Exception as exc:
        rtt = round((time.perf_counter() - t0) * 1000.0, 1)
        return {"ok": False, "msg": {}, "detail": str(exc), "rttMs": rtt, "ctl": ctl}
    finally:
        if sock is not None:
            try:
                sock.close()
            except OSError:
                pass


def heartbeat_loop(state: RelayState, interval: float) -> None:
    """Non-haptic keepalive + telemetry pull from the phone's background service.

    Uses the pairing TCP channel op "keepalive" (no TrueGear frames, no vibration); the phone
    answers keepalive_ack (with CPU-light status fields) and refreshes its idle-auto-stop timestamp.
    """
    last_ok: bool | None = None
    while True:
        time.sleep(interval)
        target = state.resolve_target()
        if not target:
            continue
        name = target.get("name") or target.get("ip")
        pid = target.get("id") or "__manual__"
        res = control_request(state, target, {"op": "keepalive", "proto": PROTOCOL,
                                               "client": socket.gethostname() + " Relay",
                                               "key": target.get("key") or ""})
        ok = res["ok"] and res["msg"].get("op") == "keepalive_ack"
        detail = res["detail"]
        if ok:
            tele = {k: v for k, v in res["msg"].items() if k not in ("op", "status")}
            tele["rttMs"] = res["rttMs"]
            with state.lock:
                state.phone_telemetry[pid] = tele
                state.phone_telemetry_at[pid] = time.time()
        if ok and last_ok is not True:
            state.log(f"[heartbeat] keepalive to {name} ({target['ip']}:{res['ctl']}) active in {res['rttMs']} ms - phone will not idle-stop while relay runs")
        elif not ok and last_ok is not False:
            state.log(f"[heartbeat] keepalive to {name} ({target['ip']}:{res['ctl']}) failed: {detail}")
        last_ok = ok

def main() -> None:
    print(f"[relay] truegear_relay.py v{RELAY_VERSION} ({os.path.abspath(__file__)})", flush=True)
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
                    help="obsolete: LH UDP ingress forwarding (19800 -> phone, keyed) is now automatic on the phone route; "
                         "toggle it in the web UI / config store")
    ap.add_argument("--udp-port", type=int, default=LH_UDP_ABI_PORT, help="UDP port on both ends (default 19800)")
    ap.add_argument("--route", choices=["auto", "phone", "librehaptics"], default="auto",
                    help="auto: if the LibreHaptics desktop app runs, map events to LH_EventPacket UDP (unified ingress); "
                         "otherwise relay to the paired phone. phone/librehaptics force one route")
    ap.add_argument("--lh-host", default="127.0.0.1", help=f"LibreHaptics UDP ingress host (default 127.0.0.1)")
    ap.add_argument("--lh-port", type=int, default=LH_UDP_PORT,
                    help=f"LibreHaptics UDP ingress port (default {LH_UDP_PORT})")
    ap.add_argument("--bhaptics-port", type=int, default=BHAPTICS_PORT,
                    help=f"bHaptics SDK1 WebSocket ingress port to open on 127.0.0.1 (default {BHAPTICS_PORT}, 0 off)")
    ap.add_argument("--bhaptics-secondary-port", type=int, default=BHAPTICS_SECONDARY_PORT,
                    help=f"bHaptics secondary WebSocket port (default {BHAPTICS_SECONDARY_PORT}, 0 off)")
    ap.add_argument("--bhaptics-legacy-port", type=int, default=BHAPTICS_LEGACY_PORT,
                    help=f"bHaptics legacy WebSocket port (default {BHAPTICS_LEGACY_PORT}, 0 off)")
    ap.add_argument("--prefer-ipv6", action="store_true",
                    help="when a phone is discovered over both families use its IPv6 address (default: IPv4 first, IPv6 fallback)")
    ap.add_argument("--heartbeat-seconds", type=float, default=20.0,
                    help="how often to send a non-haptic keepalive to the phone so its background service stays alive (0 = off, default 20)")
    ap.add_argument("--phone-grace-seconds", type=float, default=15.0,
                    help="if the phone link drops mid-game keep the game connection open and retry the phone for this long (0 = close immediately)")
    args = ap.parse_args()

    manual_phone = args.phone.strip() if args.phone else None
    manual_key = args.key.strip() if args.key and args.key.strip() else None
    if manual_phone and manual_key is None:
        print("[relay] note: fixed phone given without --key - pair it in the web UI or pass --key", flush=True)

    state = RelayState(args.store, args.listen_port, args.phone_port, args.ui_port,
                       args.discovery_port, args.control_port, manual_phone, manual_key, args.prefer_ipv6)
    state.phone_grace_seconds = args.phone_grace_seconds
    state.lh_udp_port = args.udp_port
    state.phone_udp_port = args.udp_port
    if state.paired:
        state.log(f"loaded {len(state.paired)} paired phone(s) from {os.path.basename(args.store)}")

    router = UnifiedRouter(state, args.route, args.lh_host, args.lh_port,
                           args.bhaptics_port if args.bhaptics_port != 0 else None,
                           args.bhaptics_secondary_port if args.bhaptics_secondary_port != 0 else None,
                           args.bhaptics_legacy_port if args.bhaptics_legacy_port else None,
                           args.listen_port)
    state.router = router
    router.start()
    if args.route == "auto" and state.route_pref in ("phone", "librehaptics"):
        router.route_setting = state.route_pref
        state.log(f"[route] restored pinned route from store: {state.route_pref}")
    if args.route != "auto":
        state.log(f"[route] forced route: {args.route}")

    stop = threading.Event()
    threading.Thread(target=discovery_loop, args=(state, stop), daemon=True, name="discovery").start()
    if args.heartbeat_seconds and args.heartbeat_seconds > 0:
        threading.Thread(target=heartbeat_loop, args=(state, args.heartbeat_seconds), daemon=True, name="heartbeat").start()
    if not args.no_ui:
        start_ui(state)
    if args.udp:
        print("[relay] note: --udp is obsolete - LH UDP 19800 forwarding is managed by the ingress settings "
              "(default ON, phone route only; toggle in the web UI)", flush=True)
    print(f"[relay] ready: TrueGear ws :{args.listen_port}, bHaptics ws :{router.bhaptics_port}/:{router.bhaptics_secondary_port}/:{router.bhaptics_legacy_port}, "
          f"LH UDP :{args.udp_port} (phone route) - Ctrl+C to stop", flush=True)
    try:
        threading.Event().wait()
    except KeyboardInterrupt:
        print("\n[relay] shutting down", flush=True)


if __name__ == "__main__":
    main()
