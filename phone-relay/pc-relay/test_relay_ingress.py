"""Ingress/proxy tests for the PC relay (truegear_relay.py).

Run: python3 -m unittest test_relay_ingress -v   (inside phone-relay/pc-relay)
Uses only stdlib; binds ephemeral loopback ports so a live relay is not disturbed.
"""
from __future__ import annotations

import hashlib
import hmac
import os
import re
import socket
import sys
import tempfile
import threading
import time
import unittest
import importlib.util
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

spec = importlib.util.spec_from_file_location("truegear_relay", HERE / "truegear_relay.py")
relay = importlib.util.module_from_spec(spec)
spec.loader.exec_module(relay)

KEY = "0123456789abcdef0123456789abcdef"


def free_port(kind: int = socket.SOCK_STREAM) -> int:
    s = socket.socket(socket.AF_INET, kind)
    s.bind(("127.0.0.1", 0))
    port = s.getsockname()[1]
    s.close()
    return port


def make_state(tmp: str, phone_port: int, udp_port: int) -> "relay.RelayState":
    st = relay.RelayState(os.path.join(tmp, "pairing.json"), free_port(), phone_port, free_port(),
                          free_port(), free_port(), "127.0.0.1", KEY)
    st.manual_override = True
    st.lh_udp_port = free_port(socket.SOCK_DGRAM)
    st.phone_udp_port = udp_port
    return st


class FakePhoneWs:
    """Fake phone WS ingresses: records the HTTP head (so we can assert the injected key) and answers 101."""

    def __init__(self) -> None:
        self.srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.srv.bind(("127.0.0.1", 0))
        self.srv.listen(8)
        self.port = self.srv.getsockname()[1]
        self.requests: list[bytes] = []
        self._closed = False
        threading.Thread(target=self._loop, daemon=True).start()

    def _loop(self) -> None:
        self.srv.settimeout(0.3)
        while not self._closed:
            try:
                conn, _ = self.srv.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            threading.Thread(target=self._handle, args=(conn,), daemon=True).start()

    def _handle(self, conn: socket.socket) -> None:
        try:
            conn.settimeout(2.0)
            head, _rest = relay.read_http_head(conn, timeout=2.0)
            self.requests.append(head)
            match = re.search(r"Sec-WebSocket-Key:\s*([^\r\n]+)", head.decode("latin-1", "replace"), re.I)
            if not match:
                conn.sendall(b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}")
                return
            accept = relay.http_ws_accept(head)
            conn.sendall(("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                          f"Sec-WebSocket-Accept: {accept}\r\n\r\n").encode("ascii"))
            time.sleep(0.4)
        except OSError:
            pass
        finally:
            try:
                conn.close()
            except OSError:
                pass

    def close(self) -> None:
        self._closed = True
        try:
            self.srv.close()
        except OSError:
            pass


class FakeUdpSink:
    def __init__(self) -> None:
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.bind(("127.0.0.1", 0))
        self.sock.settimeout(2.0)
        self.port = self.sock.getsockname()[1]
        self.datagrams: list[bytes] = []

    def recv_one(self, timeout: float = 2.5) -> bytes | None:
        self.sock.settimeout(timeout)
        try:
            data, _ = self.sock.recvfrom(65536)
            self.datagrams.append(data)
            return data
        except socket.timeout:
            return None

    def close(self) -> None:
        try:
            self.sock.close()
        except OSError:
            pass


def ws_upgrade_request(port: int) -> bytes:
    return (f"GET /v1/tact/ HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nUpgrade: websocket\r\n"
            "Connection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n"
            "Sec-WebSocket-Version: 13\r\n\r\n").encode("ascii")


def read_until_close(sock: socket.socket, timeout: float = 3.0) -> bytes:
    sock.settimeout(timeout)
    out = b""
    try:
        while True:
            chunk = sock.recv(4096)
            if not chunk:
                break
            out += chunk
    except OSError:
        pass
    return out


class RelayIngressTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.mkdtemp(prefix="lh-relay-test-")
        self.cleanup = []

    def tearDown(self) -> None:
        for fn in reversed(self.cleanup):
            try:
                fn()
            except Exception:
                pass

    def _router(self, st, **kwargs):
        defaults = dict(
            route_setting="auto",
            lh_port=19999,
            bhaptics_port=0,
            bhaptics_secondary_port=0,
            bhaptics_legacy_port=None,
            listen_port=free_port(),
        )
        defaults.update(kwargs)
        router = relay.UnifiedRouter(st, **defaults)
        st.router = router
        router.route_setting = "phone"
        self.cleanup.append(router.tg_ingress.stop)
        self.cleanup.append(router.lh_udp.stop)
        for ing in router.bh_ingresses.values():
            self.cleanup.append(ing.stop)
        return router

    def test_keyed_udp_datagram_matches_csharp_wrapper(self) -> None:
        payload = b"\x07" * 64
        wrapped = relay.build_keyed_udp_datagram(KEY, payload)
        self.assertEqual(b"LHK1", wrapped[:4])
        expected_tag = hmac.new(KEY.encode("utf-8"), payload, hashlib.sha256).digest()[:4]
        self.assertEqual(expected_tag, wrapped[4:8])
        self.assertEqual(payload, wrapped[8:])
        self.assertTrue(relay.lh_udp_payload_size_ok(payload))
        self.assertFalse(relay.lh_udp_payload_size_ok(b"\x00" * 10))
        with self.assertRaises(ValueError):
            relay.build_keyed_udp_datagram("", payload)

    def test_lh_udp_forward_on_phone_route_then_release_on_desktop_route(self) -> None:
        sink = FakeUdpSink()
        self.cleanup.append(sink.close)
        st = make_state(self.tmp, phone_port=free_port(), udp_port=sink.port)
        router = self._router(st)
        self.assertTrue(router.lh_udp.bound)

        pkt = relay.lh_kinetic_packet((0.0, 0.3, 1.0), 0.7, sharpness=0.75, base_freq_hz=180.0,
                                     decay_ms=220.0, spread_radius=0.25, bus=0, zone=0, flags=1, effect_hash=0)
        self.assertEqual(64, len(pkt))
        sender = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        sender.sendto(pkt, ("127.0.0.1", st.lh_udp_port))
        sender.close()

        got = sink.recv_one()
        self.assertIsNotNone(got)
        self.assertEqual(b"LHK1", got[:4])
        self.assertEqual(got[8:], pkt)
        self.assertEqual(hmac.new(KEY.encode("utf-8"), pkt, hashlib.sha256).digest()[:4], got[4:8])
        self.assertGreaterEqual(router.lh_udp.forwarded, 1)
        self.assertEqual(0, router.lh_udp.bad)

        router.route_setting = "librehaptics"
        time.sleep(0.4)
        self.assertFalse(router.lh_udp.bound)
        sender = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        sender.sendto(pkt, ("127.0.0.1", st.lh_udp_port))
        sender.close()
        self.assertIsNone(sink.recv_one(timeout=0.5))

    def test_bhaptics_proxy_injects_key_and_streams_phone_handshake(self) -> None:
        phone = FakePhoneWs()
        self.cleanup.append(phone.close)
        st = make_state(self.tmp, phone_port=free_port(), udp_port=free_port(socket.SOCK_DGRAM))
        local_bh = free_port()
        router = self._router(st, bhaptics_port=local_bh, bhaptics_phone_ports={local_bh: phone.port})
        self.assertTrue(router.bh_ingresses[local_bh].bound)

        client = socket.create_connection(("127.0.0.1", local_bh), timeout=3.0)
        client.sendall(ws_upgrade_request(local_bh))
        resp = read_until_close(client, timeout=2.0)
        client.close()

        self.assertIn(b"101", resp.split(b"\r\n", 1)[0])
        self.assertTrue(phone.requests, "phone did not receive the proxied handshake")
        head = phone.requests[0].decode("latin-1", "replace")
        self.assertIn("X-LH-Key: " + KEY, head)
        time.sleep(0.2)
        self.assertGreaterEqual(router.stats["bh_proxied"], 1)

    def test_bhaptics_ingress_without_target_answers_503(self) -> None:
        st = relay.RelayState(os.path.join(self.tmp, "pairing.json"), free_port(), free_port(), free_port(),
                              free_port(), free_port(), None, None)
        local_bh = free_port()
        router = relay.UnifiedRouter(st, route_setting="auto", lh_port=19999, bhaptics_port=local_bh,
                                     bhaptics_secondary_port=0, bhaptics_legacy_port=None, listen_port=free_port())
        st.router = router
        router.route_setting = "phone"
        self.cleanup.append(router.tg_ingress.stop)
        self.cleanup.append(router.lh_udp.stop)
        for ing in router.bh_ingresses.values():
            self.cleanup.append(ing.stop)

        client = socket.create_connection(("127.0.0.1", local_bh), timeout=3.0)
        client.sendall(b"GET / HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n")
        resp = read_until_close(client, timeout=2.0)
        client.close()
        self.assertTrue(resp.startswith(b"HTTP/1.1 503"), resp[:60])

    def test_truegear_proxy_path_reuses_generic_proxy(self) -> None:
        phone = FakePhoneWs()
        self.cleanup.append(phone.close)
        st = make_state(self.tmp, phone_port=phone.port, udp_port=free_port(socket.SOCK_DGRAM))
        local_tg = free_port()
        router = self._router(st, listen_port=local_tg)
        self.assertTrue(router.tg_ingress.bound)

        client = socket.create_connection(("127.0.0.1", local_tg), timeout=3.0)
        client.sendall(ws_upgrade_request(local_tg))
        resp = read_until_close(client, timeout=2.0)
        client.close()
        self.assertIn(b"101", resp.split(b"\r\n", 1)[0])
        self.assertIn("X-LH-Key: " + KEY, phone.requests[0].decode("latin-1", "replace"))
        self.assertGreaterEqual(router.stats["tg_proxied"], 1)

    def test_ingress_toggle_stops_binding_and_persists(self) -> None:
        st = make_state(self.tmp, phone_port=free_port(), udp_port=free_port(socket.SOCK_DGRAM))
        local_bh = free_port()
        router = self._router(st, bhaptics_port=local_bh)
        self.assertTrue(router.bh_ingresses[local_bh].bound)

        st.ingress["bhaptics"] = False
        with st.lock:
            st.save_store_locked()
        router.sync_ingress()
        self.assertFalse(router.bh_ingresses[local_bh].bound)
        with self.assertRaises(OSError):
            socket.create_connection(("127.0.0.1", local_bh), timeout=1.0).close()

        reloaded = relay.RelayState(os.path.join(self.tmp, "pairing.json"), free_port(), free_port(), free_port(),
                                    free_port(), free_port(), None, None)
        self.assertFalse(reloaded.ingress["bhaptics"])
        self.assertTrue(reloaded.ingress["truegear"])

        st.ingress["bhaptics"] = True
        router.sync_ingress()
        self.assertTrue(router.bh_ingresses[local_bh].bound)

    def test_lh_udp_toggle_off_closes_port(self) -> None:
        sink = FakeUdpSink()
        self.cleanup.append(sink.close)
        st = make_state(self.tmp, phone_port=free_port(), udp_port=sink.port)
        router = self._router(st)
        self.assertTrue(router.lh_udp.bound)
        st.ingress["lh_udp"] = False
        router.sync_ingress()
        self.assertFalse(router.lh_udp.bound)
        st.ingress["lh_udp"] = True
        router.sync_ingress()
        self.assertTrue(router.lh_udp.bound)


if __name__ == "__main__":
    unittest.main(verbosity=2)
