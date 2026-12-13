#!/usr/bin/env python3
"""
Mail relay for GwsBusinessSuite on Grant's Mac (13-12-26).

DigitalOcean blocks outgoing mail ports (25, 465, 587) on the droplet, so the app's SMTP
connections leave through this Mac instead (SmtpRelay.cs on the server). This is a minimal
SOCKS5 server (CONNECT only, no sign-in) on 127.0.0.1:1587; Tailscale Serve offers it to the
tailnet only (`tailscale serve --bg --tcp 1587 tcp://127.0.0.1:1587`), never to the internet.

It only carries bytes: TLS runs end to end between the app and the mail server, so this Mac
never sees a message or a password. It refuses anything but the mail submission ports
(465, 587) and any address that isn't a public internet address, so it can't be used to reach
this Mac's own services or the local network. Each connection's destination is logged
(host and port only) to /tmp/gws-smtp-relay.log.

Installed as a LaunchAgent by scripts/install-smtp-relay.sh.
"""

from __future__ import annotations

import asyncio
import ipaddress
import os
import socket
import struct
import sys
import time

LISTEN_HOST = os.environ.get("SMTP_RELAY_HOST", "127.0.0.1")
LISTEN_PORT = int(os.environ.get("SMTP_RELAY_PORT", "1587"))
ALLOWED_PORTS = {465, 587}
MAX_CONNECTIONS = 32
HANDSHAKE_SECONDS = 15
CONNECT_SECONDS = 20
IDLE_SECONDS = 300

_open = 0


def log(text: str) -> None:
    print(f"{time.strftime('%d-%m-%y %H:%M:%S')} {text}", flush=True)


def reply(code: int) -> bytes:
    # VER, REP, RSV, ATYP=IPv4, BND.ADDR 0.0.0.0, BND.PORT 0
    return struct.pack("!BBBB4sH", 5, code, 0, 1, b"\0\0\0\0", 0)


async def public_address(host: str, port: int) -> str | None:
    loop = asyncio.get_running_loop()
    infos = await loop.getaddrinfo(host, port, type=socket.SOCK_STREAM)
    for _, _, _, _, sockaddr in infos:
        address = ipaddress.ip_address(sockaddr[0])
        if address.is_global:
            return sockaddr[0]
    return None


async def pipe(source: asyncio.StreamReader, target: asyncio.StreamWriter) -> None:
    try:
        while True:
            chunk = await asyncio.wait_for(source.read(65536), IDLE_SECONDS)
            if not chunk:
                break
            target.write(chunk)
            await target.drain()
    except (asyncio.TimeoutError, ConnectionError, OSError):
        pass
    finally:
        try:
            target.close()
        except Exception:
            pass


async def handle(reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
    global _open
    if _open >= MAX_CONNECTIONS:
        writer.close()
        return
    _open += 1
    upstream_writer = None
    try:
        version, count = await asyncio.wait_for(reader.readexactly(2), HANDSHAKE_SECONDS)
        methods = await asyncio.wait_for(reader.readexactly(count), HANDSHAKE_SECONDS)
        if version != 5 or 0 not in methods:
            writer.write(b"\x05\xff")
            await writer.drain()
            return
        writer.write(b"\x05\x00")
        await writer.drain()

        _, command, _, address_type = await asyncio.wait_for(reader.readexactly(4), HANDSHAKE_SECONDS)
        if address_type == 1:
            host = socket.inet_ntop(socket.AF_INET, await reader.readexactly(4))
        elif address_type == 3:
            length = (await reader.readexactly(1))[0]
            host = (await reader.readexactly(length)).decode("idna")
        elif address_type == 4:
            host = socket.inet_ntop(socket.AF_INET6, await reader.readexactly(16))
        else:
            writer.write(reply(8))
            return
        port = struct.unpack("!H", await reader.readexactly(2))[0]

        if command != 1:
            writer.write(reply(7))
            return
        if port not in ALLOWED_PORTS:
            log(f"refused {host}:{port} (not a mail port)")
            writer.write(reply(2))
            return
        try:
            address = await public_address(host, port)
        except OSError:
            writer.write(reply(4))
            return
        if address is None:
            log(f"refused {host}:{port} (not a public address)")
            writer.write(reply(2))
            return
        try:
            upstream_reader, upstream_writer = await asyncio.wait_for(
                asyncio.open_connection(address, port), CONNECT_SECONDS)
        except (OSError, asyncio.TimeoutError):
            log(f"couldn't reach {host}:{port}")
            writer.write(reply(5))
            return
        log(f"relaying {host}:{port}")
        writer.write(reply(0))
        await writer.drain()
        await asyncio.gather(pipe(reader, upstream_writer), pipe(upstream_reader, writer))
    except (asyncio.IncompleteReadError, asyncio.TimeoutError, ConnectionError, ValueError, OSError):
        pass
    finally:
        _open -= 1
        for stream in (writer, upstream_writer):
            if stream is not None:
                try:
                    stream.close()
                except Exception:
                    pass


async def main() -> None:
    server = await asyncio.start_server(handle, LISTEN_HOST, LISTEN_PORT)
    log(f"mail relay listening on {LISTEN_HOST}:{LISTEN_PORT} (ports {sorted(ALLOWED_PORTS)})")
    async with server:
        await server.serve_forever()


if __name__ == "__main__":
    try:
        asyncio.run(main())
    except KeyboardInterrupt:
        sys.exit(0)
