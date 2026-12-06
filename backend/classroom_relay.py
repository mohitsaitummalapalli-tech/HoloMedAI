#!/usr/bin/env python3
"""
HoloMed AI - Zero-Dependency Python Classroom WebSocket + Static HTTP Relay
File: backend/classroom_relay.py

Implements RFC 6455 WebSocket + HTTP server mirroring relay/server.js room semantics
so Unity 6 Studio and phone/laptop web browsers can collaborate offline without Node.
"""

from __future__ import annotations

import argparse
import asyncio
import base64
from dataclasses import dataclass, field
import hashlib
import json
import math
import mimetypes
import os
from pathlib import Path
import re
import secrets
import struct
import time
from typing import Any, Dict, List, Optional, Tuple
from urllib.parse import parse_qs, unquote, urlparse

MAX_MESSAGE_BYTES = 16384
MAX_SLICE_HISTORY = 24
WS_GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
ROOM_CODE_ALPHABET = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"
ROOM_CODE_RE = re.compile(r"^[A-Z0-9]{6}$")


def is_finite_number(val: Any) -> bool:
    return isinstance(val, (int, float)) and not isinstance(val, bool) and math.isfinite(float(val))


def clamp(val: float, lo: float, hi: float) -> float:
    if not math.isfinite(val):
        return lo
    return lo if val < lo else (hi if val > hi else val)


def sanitize_vec3(arr: Any) -> Optional[List[float]]:
    if not isinstance(arr, list) or len(arr) != 3:
        return None
    if not all(is_finite_number(x) for x in arr):
        return None
    return [float(arr[0]), float(arr[1]), float(arr[2])]


def sanitize_unit_normal(arr: Any) -> Optional[List[float]]:
    v = sanitize_vec3(arr)
    if v is None:
        return None
    len_sq = v[0] * v[0] + v[1] * v[1] + v[2] * v[2]
    if not math.isfinite(len_sq) or len_sq <= 1e-8:
        return None
    inv_len = 1.0 / math.sqrt(len_sq)
    return [v[0] * inv_len, v[1] * inv_len, v[2] * inv_len]


def sanitize_quat(arr: Any) -> Optional[List[float]]:
    if not isinstance(arr, list) or len(arr) != 4:
        return None
    if not all(is_finite_number(x) for x in arr):
        return None
    len_sq = sum(float(x) * float(x) for x in arr)
    if not math.isfinite(len_sq) or len_sq <= 1e-8:
        return None
    inv_len = 1.0 / math.sqrt(len_sq)
    return [float(arr[0]) * inv_len, float(arr[1]) * inv_len, float(arr[2]) * inv_len, float(arr[3]) * inv_len]


def sanitize_name(raw: Any, fallback: str) -> str:
    if not isinstance(raw, str):
        return fallback
    cleaned = re.sub(r"[\r\n<>]", "", raw).strip()[:32]
    return cleaned if cleaned else fallback


def normalize_room_code(raw: Any) -> str:
    if not isinstance(raw, str):
        return ""
    cleaned = raw.strip().upper()
    return cleaned if ROOM_CODE_RE.match(cleaned) else ""


def encode_ws_frame(opcode: int, payload: bytes) -> bytes:
    header = bytearray([0x80 | (opcode & 0x0F)])
    length = len(payload)
    if length < 126:
        header.append(length)
    elif length <= 0xFFFF:
        header.append(126)
        header.extend(struct.pack("!H", length))
    else:
        header.append(127)
        header.extend(struct.pack("!Q", length))
    return bytes(header) + payload


@dataclass
class ClientSession:
    client_id: str
    reader: asyncio.StreamReader
    writer: asyncio.StreamWriter
    room_code: Optional[str] = None
    role: str = "Student"
    label: str = "Student"
    name: str = "Participant"
    client_type: str = "web"
    closed: bool = False
    send_lock: asyncio.Lock = field(default_factory=asyncio.Lock)

    async def send_json(self, obj: Dict[str, Any]) -> None:
        if self.closed:
            return
        raw = json.dumps(obj, separators=(",", ":")).encode("utf-8")
        if len(raw) > MAX_MESSAGE_BYTES:
            return
        frame = encode_ws_frame(0x1, raw)
        await self._write_raw(frame)

    async def send_pong(self, payload: bytes) -> None:
        if self.closed or len(payload) > 125:
            return
        await self._write_raw(encode_ws_frame(0xA, payload))

    async def close_ws(self, code: int = 1000, reason: str = "") -> None:
        if self.closed:
            return
        self.closed = True
        try:
            body = struct.pack("!H", code) + reason.encode("utf-8")[:120]
            async with self.send_lock:
                self.writer.write(encode_ws_frame(0x8, body))
                await self.writer.drain()
        except Exception:
            pass
        try:
            self.writer.close()
        except Exception:
            pass

    async def _write_raw(self, data: bytes) -> None:
        if self.closed:
            return
        try:
            async with self.send_lock:
                if self.closed:
                    return
                self.writer.write(data)
                await self.writer.drain()
        except Exception:
            self.closed = True


@dataclass
class RoomState:
    code: str
    created_at: float = field(default_factory=time.time)
    empty_since: float = 0.0
    teacher_id: Optional[str] = None
    presenter_id: Optional[str] = None
    next_student_seq: int = 1
    clients: Dict[str, ClientSession] = field(default_factory=dict)
    slice_history: List[Dict[str, List[float]]] = field(default_factory=list)
    heart_rotation: List[float] = field(default_factory=lambda: [0.0, 0.0, 0.0, 1.0])
    heart_position: List[float] = field(default_factory=lambda: [0.0, 0.0, 0.0])
    heart_zoom: float = 1.0
    bpm: float = 72.0
    potassium: float = 4.0
    ph: float = 7.4
    po2: float = 95.0
    hb: float = 14.5
    laser_point: Dict[str, Any] = field(
        default_factory=lambda: {"active": False, "point": [0.0, 0.0, 0.0], "swiping": False}
    )

    def to_wire_state(self) -> Dict[str, Any]:
        return {
            "sliceHistory": list(self.slice_history),
            "heartRotation": list(self.heart_rotation),
            "heartPosition": list(self.heart_position),
            "heartZoom": self.heart_zoom,
            "bpm": self.bpm,
            "potassium": self.potassium,
            "ph": self.ph,
            "po2": self.po2,
            "hb": self.hb,
            "laserPoint": dict(self.laser_point),
        }

    def participants_list(self) -> List[Dict[str, Any]]:
        return [
            {
                "id": c.client_id,
                "name": c.name,
                "role": c.role,
                "label": c.label,
                "clientType": c.client_type,
                "isPresenter": self.presenter_id == c.client_id,
            }
            for c in self.clients.values()
        ]


class ClassroomRelayServer:
    def __init__(self, host: str, port: int, web_root: Path) -> None:
        self.host = host
        self.port = port
        self.web_root = web_root.resolve()
        self.rooms: Dict[str, RoomState] = {}

    def generate_room_code(self) -> str:
        for _ in range(32):
            code = "".join(secrets.choice(ROOM_CODE_ALPHABET) for _ in range(6))
            if code not in self.rooms:
                return code
        return secrets.token_hex(3).upper()

    def get_or_create_room(self, code: str) -> RoomState:
        room = self.rooms.get(code)
        if room is None:
            room = RoomState(code=code)
            self.rooms[code] = room
        room.empty_since = 0.0
        return room

    async def broadcast_room(self, room: RoomState, payload: Dict[str, Any], exclude_id: Optional[str] = None) -> None:
        raw = json.dumps(payload, separators=(",", ":")).encode("utf-8")
        if len(raw) > MAX_MESSAGE_BYTES:
            return
        frame = encode_ws_frame(0x1, raw)
        tasks = [
            c._write_raw(frame)
            for cid, c in list(room.clients.items())
            if cid != exclude_id and not c.closed
        ]
        if tasks:
            await asyncio.gather(*tasks, return_exceptions=True)

    async def leave_room(self, client: ClientSession) -> None:
        if not client.room_code:
            return
        room = self.rooms.get(client.room_code)
        client.room_code = None
        if room is None:
            return

        room.clients.pop(client.client_id, None)
        if room.teacher_id == client.client_id:
            room.teacher_id = None
        if room.presenter_id == client.client_id:
            if room.teacher_id and room.teacher_id in room.clients:
                room.presenter_id = room.teacher_id
            elif room.clients:
                room.presenter_id = next(iter(room.clients.keys()))
            else:
                room.presenter_id = None

        if not room.clients:
            room.empty_since = time.time()
            return

        await self.broadcast_room(
            room,
            {
                "type": "PARTICIPANTS_UPDATED",
                "room": room.code,
                "presenterId": room.presenter_id,
                "participants": room.participants_list(),
            },
        )

    async def attach_client_to_room(
        self,
        client: ClientSession,
        requested_room: str,
        requested_role: str,
        requested_name: str,
        client_type: str,
    ) -> None:
        await self.leave_room(client)

        code = normalize_room_code(requested_room) if requested_room else self.generate_room_code()
        if not code:
            await client.send_json(
                {
                    "type": "ERROR",
                    "code": "INVALID_ROOM",
                    "message": "Room code must be 6 uppercase alphanumeric characters.",
                }
            )
            return

        room = self.get_or_create_room(code)
        wants_teacher = str(requested_role or "").strip().lower() == "teacher"
        has_active_teacher = bool(room.teacher_id and room.teacher_id in room.clients)

        if (wants_teacher and not has_active_teacher) or len(room.clients) == 0:
            client.role = "Teacher"
            client.label = "Teacher"
            room.teacher_id = client.client_id
            room.presenter_id = client.client_id
        else:
            client.role = "Student"
            seq = room.next_student_seq
            room.next_student_seq += 1
            client.label = f"Student-{seq:02d}"
            if not room.presenter_id or room.presenter_id not in room.clients:
                room.presenter_id = room.teacher_id or client.client_id

        client.room_code = code
        client.client_type = "unity" if str(client_type).lower() == "unity" else "web"
        client.name = sanitize_name(requested_name, client.label)
        room.clients[client.client_id] = client

        await client.send_json(
            {
                "type": "ROOM_STATE",
                "room": code,
                "clientId": client.client_id,
                "role": client.role,
                "label": client.label,
                "presenterId": room.presenter_id,
                "participants": room.participants_list(),
                "state": room.to_wire_state(),
            }
        )

        await self.broadcast_room(
            room,
            {
                "type": "PARTICIPANTS_UPDATED",
                "room": code,
                "presenterId": room.presenter_id,
                "participants": room.participants_list(),
            },
            exclude_id=client.client_id,
        )

    async def handle_ws_message(self, client: ClientSession, raw_text: str) -> None:
        try:
            msg = json.loads(raw_text)
        except Exception:
            return
        if not isinstance(msg, dict) or not isinstance(msg.get("type"), str):
            return

        msg_type = str(msg["type"]).upper()

        if msg_type == "PING":
            ts = msg.get("ts")
            await client.send_json({"type": "PONG", "ts": ts if is_finite_number(ts) else time.time()})
            return

        if msg_type in ("CREATE_ROOM", "JOIN_ROOM"):
            req_room = "" if (msg_type == "CREATE_ROOM" and not msg.get("room")) else str(msg.get("room", ""))
            req_role = str(msg.get("role") or ("teacher" if msg_type == "CREATE_ROOM" else "student"))
            await self.attach_client_to_room(
                client,
                req_room,
                req_role,
                str(msg.get("name") or ""),
                str(msg.get("clientType") or "web"),
            )
            return

        if not client.room_code:
            return
        room = self.rooms.get(client.room_code)
        if room is None:
            return

        if msg_type == "PASS_SCALPEL":
            if client.client_id not in (room.teacher_id, room.presenter_id):
                return
            target_id = str(msg.get("targetClientId") or "").strip()
            if not target_id or target_id not in room.clients:
                return
            room.presenter_id = target_id
            await self.broadcast_room(
                room,
                {
                    "type": "SCALPEL_PASSED",
                    "room": room.code,
                    "presenterId": room.presenter_id,
                    "participants": room.participants_list(),
                },
            )
            return

        if client.client_id not in (room.presenter_id, room.teacher_id):
            return

        if msg_type == "SLICE_PLANE":
            pt = sanitize_vec3(msg.get("point"))
            norm = sanitize_unit_normal(msg.get("normal"))
            if pt is None or norm is None:
                return
            if len(room.slice_history) >= MAX_SLICE_HISTORY:
                room.slice_history.pop(0)
            room.slice_history.append({"point": pt, "normal": norm})
            await self.broadcast_room(
                room,
                {"type": "SLICE_PLANE", "senderId": client.client_id, "point": pt, "normal": norm},
                exclude_id=client.client_id,
            )
            return

        if msg_type == "RESET_HEART":
            room.slice_history.clear()
            room.laser_point = {"active": False, "point": [0.0, 0.0, 0.0], "swiping": False}
            await self.broadcast_room(
                room,
                {"type": "RESET_HEART", "senderId": client.client_id},
                exclude_id=client.client_id,
            )
            return

        if msg_type == "HEART_TRANSFORM":
            rot = sanitize_quat(msg["rotation"]) if "rotation" in msg else room.heart_rotation
            if rot is None:
                return
            zoom_raw = msg.get("zoom")
            if zoom_raw is not None and not is_finite_number(zoom_raw):
                return
            zoom = clamp(float(zoom_raw), 0.25, 4.0) if zoom_raw is not None else room.heart_zoom
            pos = sanitize_vec3(msg["position"]) if "position" in msg else room.heart_position
            if pos is None:
                return
            room.heart_rotation = rot
            room.heart_zoom = zoom
            room.heart_position = pos
            await self.broadcast_room(
                room,
                {
                    "type": "HEART_TRANSFORM",
                    "senderId": client.client_id,
                    "rotation": rot,
                    "zoom": zoom,
                    "position": pos,
                },
                exclude_id=client.client_id,
            )
            return

        if msg_type == "LASER_POINT":
            pt = sanitize_vec3(msg["point"]) if "point" in msg else [0.0, 0.0, 0.0]
            if pt is None:
                return
            active = bool(msg.get("active", False))
            swiping = bool(msg.get("swiping", False))
            room.laser_point = {"active": active, "point": pt, "swiping": swiping}
            await self.broadcast_room(
                room,
                {
                    "type": "LASER_POINT",
                    "senderId": client.client_id,
                    "active": active,
                    "point": pt,
                    "swiping": swiping,
                },
                exclude_id=client.client_id,
            )
            return

        if msg_type == "VITALS_SYNC":
            bpm = clamp(float(msg["bpm"]), 30.0, 220.0) if is_finite_number(msg.get("bpm")) else room.bpm
            k = clamp(float(msg["k"]), 1.5, 10.0) if is_finite_number(msg.get("k")) else room.potassium
            ph = clamp(float(msg["ph"]), 6.8, 7.8) if is_finite_number(msg.get("ph")) else room.ph
            po2 = clamp(float(msg["po2"]), 10.0, 600.0) if is_finite_number(msg.get("po2")) else room.po2
            hb = clamp(float(msg["hb"]), 3.0, 24.0) if is_finite_number(msg.get("hb")) else room.hb
            room.bpm, room.potassium, room.ph, room.po2, room.hb = bpm, k, ph, po2, hb
            await self.broadcast_room(
                room,
                {"type": "VITALS_SYNC", "senderId": client.client_id, "bpm": bpm, "k": k, "ph": ph, "po2": po2, "hb": hb},
                exclude_id=client.client_id,
            )
            return

        if msg_type == "PIECE_BATCH":
            pieces = msg.get("pieces")
            if not isinstance(pieces, list) or len(pieces) > 24:
                return
            clean_pieces: List[Dict[str, List[float]]] = []
            for p in pieces:
                if not isinstance(p, dict):
                    return
                pos = sanitize_vec3(p.get("pos"))
                rot = sanitize_quat(p.get("rot"))
                scl = sanitize_vec3(p.get("scl"))
                if pos is None or rot is None or scl is None:
                    return
                clean_pieces.append({"pos": pos, "rot": rot, "scl": scl})
            await self.broadcast_room(
                room,
                {"type": "PIECE_BATCH", "senderId": client.client_id, "pieces": clean_pieces},
                exclude_id=client.client_id,
            )

    async def handle_connection(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        client: Optional[ClientSession] = None
        try:
            raw_head = await asyncio.wait_for(reader.readuntil(b"\r\n\r\n"), timeout=10.0)
        except Exception:
            try:
                writer.close()
            except Exception:
                pass
            return

        lines = raw_head.decode("utf-8", errors="replace").split("\r\n")
        if not lines:
            writer.close()
            return

        req_parts = lines[0].split(" ")
        if len(req_parts) < 2:
            writer.close()
            return
        method, raw_target = req_parts[0].upper(), req_parts[1]
        headers: Dict[str, str] = {}
        for line in lines[1:]:
            if ":" in line:
                k, v = line.split(":", 1)
                headers[k.strip().lower()] = v.strip()

        if headers.get("upgrade", "").lower() == "websocket" and "sec-websocket-key" in headers:
            key = headers["sec-websocket-key"]
            accept = base64.b64encode(hashlib.sha1((key + WS_GUID).encode("ascii")).digest()).decode("ascii")
            resp = (
                "HTTP/1.1 101 Switching Protocols\r\n"
                "Upgrade: websocket\r\n"
                "Connection: Upgrade\r\n"
                f"Sec-WebSocket-Accept: {accept}\r\n\r\n"
            ).encode("ascii")
            writer.write(resp)
            await writer.drain()

            client = ClientSession(
                client_id=secrets.token_hex(4),
                reader=reader,
                writer=writer,
            )
            try:
                parsed = urlparse(raw_target)
                qs = parse_qs(parsed.query)
                q_room = normalize_room_code((qs.get("room") or [""])[0])
                q_role = (qs.get("role") or [""])[0]
                q_name = (qs.get("name") or [""])[0]
                q_type = (qs.get("clientType") or ["web"])[0]
                if q_room:
                    await self.attach_client_to_room(client, q_room, q_role, q_name, q_type)

                await self._ws_read_loop(client)
            finally:
                await self.leave_room(client)
                await client.close_ws()
            return

        if method == "GET":
            await self._handle_http_get(raw_target, writer)
        else:
            writer.write(b"HTTP/1.1 405 Method Not Allowed\r\nConnection: close\r\nContent-Length: 0\r\n\r\n")
            await writer.drain()
        try:
            writer.close()
        except Exception:
            pass

    async def _ws_read_loop(self, client: ClientSession) -> None:
        fragment_buf = bytearray()
        while not client.closed:
            try:
                hdr = await client.reader.readexactly(2)
            except asyncio.IncompleteReadError:
                break
            except Exception:
                break

            b1, b2 = hdr[0], hdr[1]
            fin = (b1 & 0x80) != 0
            opcode = b1 & 0x0F
            masked = (b2 & 0x80) != 0
            length = b2 & 0x7F

            try:
                if length == 126:
                    length = struct.unpack("!H", await client.reader.readexactly(2))[0]
                elif length == 127:
                    length = struct.unpack("!Q", await client.reader.readexactly(8))[0]

                if length > MAX_MESSAGE_BYTES or (len(fragment_buf) + length) > MAX_MESSAGE_BYTES:
                    await client.close_ws(1009, "Message exceeds 16384 byte cap")
                    return

                mask_key = await client.reader.readexactly(4) if masked else b""
                payload = bytearray(await client.reader.readexactly(length))
            except Exception:
                break

            if masked:
                for i in range(length):
                    payload[i] ^= mask_key[i & 3]

            if opcode == 0x8:
                await client.close_ws(1000, "Client closed")
                return
            if opcode == 0x9:
                await client.send_pong(bytes(payload))
                continue
            if opcode == 0xA:
                continue

            if opcode in (0x1, 0x0):
                fragment_buf.extend(payload)
                if fin:
                    try:
                        text = fragment_buf.decode("utf-8")
                    except UnicodeDecodeError:
                        fragment_buf.clear()
                        continue
                    fragment_buf.clear()
                    await self.handle_ws_message(client, text)
            elif opcode == 0x2:
                # Reject binary telemetry frames cleanly
                fragment_buf.clear()

    async def _handle_http_get(self, raw_target: str, writer: asyncio.StreamWriter) -> None:
        parsed = urlparse(raw_target)
        req_path = unquote(parsed.path or "/")

        if req_path == "/health":
            body = json.dumps(
                {
                    "status": "ok",
                    "service": "holomed-python-classroom-relay",
                    "activeRooms": len(self.rooms),
                }
            ).encode("utf-8")
            await self._send_http_bytes(writer, 200, "application/json; charset=utf-8", body)
            return

        if not self.web_root.is_dir():
            await self._send_http_bytes(writer, 200, "text/plain; charset=utf-8", b"HoloMed Classroom Relay Ready")
            return

        rel_path = "index.html" if req_path in ("", "/") else req_path.lstrip("/")
        candidate = (self.web_root / rel_path).resolve()

        # Map /models/... seamlessly onto web-companion/public/models/...
        if (not candidate.is_file()) and rel_path.startswith("models/"):
            alt = (self.web_root / "public" / rel_path).resolve()
            if alt.is_relative_to(self.web_root) and alt.is_file():
                candidate = alt

        if not candidate.is_relative_to(self.web_root) or not candidate.is_file():
            await self._send_http_bytes(writer, 404, "text/plain; charset=utf-8", b"Not Found")
            return

        ctype, _ = mimetypes.guess_type(str(candidate))
        mime = ctype or "application/octet-stream"
        data = await asyncio.to_thread(candidate.read_bytes)
        await self._send_http_bytes(writer, 200, mime, data)

    @staticmethod
    async def _send_http_bytes(
        writer: asyncio.StreamWriter, status: int, content_type: str, body: bytes
    ) -> None:
        reason = "OK" if status == 200 else "Not Found"
        headers = (
            f"HTTP/1.1 {status} {reason}\r\n"
            f"Content-Type: {content_type}\r\n"
            f"Content-Length: {len(body)}\r\n"
            "Access-Control-Allow-Origin: *\r\n"
            "Cache-Control: no-cache\r\n"
            "Connection: close\r\n\r\n"
        ).encode("ascii")
        writer.write(headers + body)
        await writer.drain()

    async def cleanup_loop(self) -> None:
        while True:
            await asyncio.sleep(60.0)
            now = time.time()
            stale = [
                code
                for code, rm in self.rooms.items()
                if not rm.clients and rm.empty_since > 0.0 and (now - rm.empty_since) > 300.0
            ]
            for code in stale:
                self.rooms.pop(code, None)

    async def run(self) -> Tuple[asyncio.AbstractServer, asyncio.Task[None]]:
        srv = await asyncio.start_server(self.handle_connection, self.host, self.port)
        cleanup = asyncio.create_task(self.cleanup_loop())
        print(f"[HoloMed Classroom Relay] Listening on ws://{self.host}:{self.port} (HTTP web root: {self.web_root})", flush=True)
        return srv, cleanup


async def serve_forever(host: str, port: int, web_root: Path) -> None:
    relay = ClassroomRelayServer(host, port, web_root)
    srv, cleanup = await relay.run()
    try:
        async with srv:
            await srv.serve_forever()
    finally:
        cleanup.cancel()


def main() -> None:
    default_port = int(os.environ.get("PORT", os.environ.get("HOLOMED_RELAY_PORT", "8080")))
    default_web_root = Path(__file__).resolve().parent.parent / "web-companion"
    parser = argparse.ArgumentParser(description="HoloMed AI Classroom WebSocket + Static HTTP Relay")
    parser.add_argument("--host", default="0.0.0.0", help="Bind address (default 0.0.0.0)")
    parser.add_argument("--port", type=int, default=default_port, help="Port to listen on (default 8080)")
    parser.add_argument("--web-root", default=str(default_web_root), help="Static web-companion directory")
    args = parser.parse_args()

    try:
        asyncio.run(serve_forever(args.host, args.port, Path(args.web_root)))
    except KeyboardInterrupt:
        print("[HoloMed Classroom Relay] Stopped.")


if __name__ == "__main__":
    main()
