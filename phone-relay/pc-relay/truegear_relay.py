#!/usr/bin/env python3
"""PC-side TCP/UDP relay for LibreHaptics Phone Relay.

Mods/games on the PC talk to the TrueGear Player WebSocket at 127.0.0.1:18233.
This script listens on exactly that loopback port and transparently forwards
each TCP connection to the LibreHaptics Phone Relay app running on the phone,
which decodes the TrueGear protocol and drives the ME01/ME02 vest over BLE.

Close TrueGear Player before starting this (it owns port 18233).

Example:
    python truegear_relay.py 192.168.1.50 --key 3f9a1c2b7d
    python truegear_relay.py 192.168.1.50 --key 3f9a1c2b7d --udp   (udp legacy, see --udp help)

The phone's TrueGear WS ingress requires the access key shown in the app (SETTINGS ->
PHONE RELAY NETWORK / USER view) for every LAN client. This relay injects it as the
X-LH-Key header into each client's WebSocket upgrade request. Without --key the phone
answers 401 Unauthorized and the mod's connection fails.
"""
from __future__ import annotations

import argparse
import selectors
import socket
import sys
import threading

TRUEGEAR_WS_PORT = 18233
LH_UDP_ABI_PORT = 19800


MAX_HTTP_HEADER = 32768


def prepare_client_bytes(client: socket.socket, key: str | None) -> bytes:
    """Read the first HTTP request and inject X-LH-Key before forwarding it upstream.

    Returns the bytes to hand to the upstream socket first (empty when no key or not HTTP).
    """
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
        return buf  # not an HTTP request (or too short) - forward verbatim
    head = buf[:sep]
    if b"\r\nx-lh-key:" in head.lower():
        return buf  # client already supplied its own key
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


def handle_client(client: socket.socket, phone: str, phone_port: int, key: str | None) -> None:
    peer = client.getpeername()
    try:
        upstream = socket.create_connection((phone, phone_port), timeout=5)
    except OSError as exc:
        print(f"[ws] {peer[0]}:{peer[1]} -> phone {phone}:{phone_port} FAILED: {exc}", flush=True)
        client.close()
        return
    print(f"[ws] {peer[0]}:{peer[1]} -> phone {phone}:{phone_port} connected", flush=True)
    t = threading.Thread(target=pump, args=(upstream, client), daemon=True)
    t.start()
    pump(client, upstream, prepare_client_bytes(client, key))
    t.join(timeout=2)


def serve_ws(listen_port: int, phone: str, phone_port: int, key: str | None) -> None:
    server = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    server.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    try:
        server.bind(("127.0.0.1", listen_port))
    except OSError as exc:
        sys.exit(
            f"Cannot bind 127.0.0.1:{listen_port} ({exc}).\n"
            "TrueGear Player is probably still running and holding the port - close it and retry."
        )
    server.listen(16)
    server.settimeout(None)
    print(f"[ws] listening on 127.0.0.1:{listen_port} -> {phone}:{phone_port}", flush=True)
    while True:
        client, _ = server.accept()
        client.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        threading.Thread(target=handle_client, args=(client, phone, phone_port, key), daemon=True).start()


def serve_udp(listen_port: int, phone: str, phone_port: int) -> None:
    """Forward LH_EventPacket UDP ABI datagrams (both directions, per source address)."""
    local = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    local.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    try:
        local.bind(("127.0.0.1", listen_port))
    except OSError as exc:
        print(f"[udp] cannot bind 127.0.0.1:{listen_port}: {exc} (skipping UDP)", flush=True)
        return
    print(f"[udp] listening on 127.0.0.1:{listen_port} -> {phone}:{phone_port}", flush=True)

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


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("phone", help="IP address (or hostname) of the phone running LibreHaptics Phone Relay")
    ap.add_argument("--listen-port", type=int, default=TRUEGEAR_WS_PORT, help="local loopback port to emulate (default 18233)")
    ap.add_argument("--phone-port", type=int, default=TRUEGEAR_WS_PORT, help="port open on the phone (default 18233)")
    ap.add_argument("--key", default=None, help="access key shown in the phone app (X-LH-Key header); required for LAN clients")
    ap.add_argument("--udp", action="store_true",
                    help="legacy: also forward LH_EventPacket UDP ABI 19800 (phone UDP ingress is loopback-only now)")
    ap.add_argument("--udp-port", type=int, default=LH_UDP_ABI_PORT, help="UDP port on both ends (default 19800)")
    args = ap.parse_args()

    key = args.key.strip() if args.key and args.key.strip() else None
    if key is None:
        print("[ws] warning: no --key given - the phone rejects LAN clients without its access key", flush=True)

    if args.udp:
        threading.Thread(target=serve_udp, args=(args.udp_port, args.phone, args.udp_port), daemon=True).start()
    serve_ws(args.listen_port, args.phone, args.phone_port, key)


if __name__ == "__main__":
    main()
