'use strict';

const crypto = require('crypto');
const http = require('http');
const { URL } = require('url');
const { WebSocketServer, WebSocket } = require('ws');

const PORT = Number.parseInt(process.env.PORT || '8080', 10) || 8080;
const MAX_MESSAGE_BYTES = 16384;
const MAX_SLICE_HISTORY = 24;
const ROOM_CODE_ALPHABET = 'ABCDEFGHJKLMNPQRSTUVWXYZ23456789';
const ROOM_CODE_REGEX = /^[A-Z0-9]{6}$/;

/** @type {Map<string, object>} */
const rooms = new Map();

function generateRoomCode() {
  for (let attempt = 0; attempt < 32; attempt++) {
    let code = '';
    const bytes = crypto.randomBytes(6);
    for (let i = 0; i < 6; i++) {
      code += ROOM_CODE_ALPHABET[bytes[i] % ROOM_CODE_ALPHABET.length];
    }
    if (!rooms.has(code)) return code;
  }
  return crypto.randomBytes(3).toString('hex').toUpperCase();
}

function generateClientId() {
  return crypto.randomBytes(4).toString('hex');
}

function isFiniteNumber(v) {
  return typeof v === 'number' && Number.isFinite(v);
}

function clamp(v, min, max) {
  if (!isFiniteNumber(v)) return min;
  if (v < min) return min;
  return v > max ? max : v;
}

function sanitizeVec3(arr) {
  if (!Array.isArray(arr) || arr.length !== 3) return null;
  const x = Number(arr[0]);
  const y = Number(arr[1]);
  const z = Number(arr[2]);
  if (!isFiniteNumber(x) || !isFiniteNumber(y) || !isFiniteNumber(z)) return null;
  return [x, y, z];
}

function sanitizeUnitNormal(arr) {
  const v = sanitizeVec3(arr);
  if (!v) return null;
  const lenSq = v[0] * v[0] + v[1] * v[1] + v[2] * v[2];
  if (!isFiniteNumber(lenSq) || lenSq <= 1e-8) return null;
  const invLen = 1.0 / Math.sqrt(lenSq);
  return [v[0] * invLen, v[1] * invLen, v[2] * invLen];
}

function sanitizeQuat(arr) {
  if (!Array.isArray(arr) || arr.length !== 4) return null;
  const x = Number(arr[0]);
  const y = Number(arr[1]);
  const z = Number(arr[2]);
  const w = Number(arr[3]);
  if (!isFiniteNumber(x) || !isFiniteNumber(y) || !isFiniteNumber(z) || !isFiniteNumber(w)) return null;
  const lenSq = x * x + y * y + z * z + w * w;
  if (!isFiniteNumber(lenSq) || lenSq <= 1e-8) return null;
  const invLen = 1.0 / Math.sqrt(lenSq);
  return [x * invLen, y * invLen, z * invLen, w * invLen];
}

function sanitizeName(raw, fallback) {
  if (typeof raw !== 'string') return fallback;
  const cleaned = raw.replace(/[\r\n<>]/g, '').trim().slice(0, 32);
  return cleaned || fallback;
}

function normalizeRoomCode(raw) {
  if (typeof raw !== 'string') return '';
  const cleaned = raw.trim().toUpperCase();
  return ROOM_CODE_REGEX.test(cleaned) ? cleaned : '';
}

function getOrCreateRoom(code) {
  if (!rooms.has(code)) {
    rooms.set(code, {
      code,
      createdAt: Date.now(),
      emptySince: 0,
      teacherId: null,
      presenterId: null,
      nextStudentSeq: 1,
      clients: new Map(),
      state: {
        sliceHistory: [],
        heartRotation: [0, 0, 0, 1],
        heartPosition: [0, 0, 0],
        heartZoom: 1.0,
        bpm: 72.0,
        potassium: 4.0,
        ph: 7.4,
        po2: 95.0,
        hb: 14.5,
        laserPoint: { active: false, point: [0, 0, 0], swiping: false }
      }
    });
  }
  const room = rooms.get(code);
  room.emptySince = 0;
  return room;
}

function buildParticipantsList(room) {
  const list = [];
  for (const c of room.clients.values()) {
    list.push({
      id: c.id,
      name: c.name,
      role: c.role,
      label: c.label,
      clientType: c.clientType,
      isPresenter: room.presenterId === c.id
    });
  }
  return list;
}

function safeSend(ws, payloadObj) {
  if (!ws || ws.readyState !== WebSocket.OPEN) return;
  try {
    const raw = JSON.stringify(payloadObj);
    if (Buffer.byteLength(raw, 'utf8') > MAX_MESSAGE_BYTES) return;
    ws.send(raw);
  } catch {
    // Ignore closed socket races
  }
}

function broadcastRoom(room, payloadObj, excludeClientId = null) {
  let raw;
  try {
    raw = JSON.stringify(payloadObj);
    if (Buffer.byteLength(raw, 'utf8') > MAX_MESSAGE_BYTES) return;
  } catch {
    return;
  }

  for (const c of room.clients.values()) {
    if (excludeClientId && c.id === excludeClientId) continue;
    if (c.ws.readyState === WebSocket.OPEN) {
      try {
        c.ws.send(raw);
      } catch {
        // Ignore transient write errors
      }
    }
  }
}

function leaveCurrentRoom(client) {
  if (!client.roomCode) return;
  const room = rooms.get(client.roomCode);
  client.roomCode = null;
  if (!room) return;

  room.clients.delete(client.id);
  if (room.teacherId === client.id) {
    room.teacherId = null;
  }
  if (room.presenterId === client.id) {
    room.presenterId = room.teacherId && room.clients.has(room.teacherId)
      ? room.teacherId
      : (room.clients.size > 0 ? room.clients.keys().next().value : null);
  }

  if (room.clients.size === 0) {
    room.emptySince = Date.now();
    return;
  }

  broadcastRoom(room, {
    type: 'PARTICIPANTS_UPDATED',
    room: room.code,
    presenterId: room.presenterId,
    participants: buildParticipantsList(room)
  });
}

function attachClientToRoom(client, requestedRoom, requestedRole, requestedName, clientType) {
  leaveCurrentRoom(client);

  const code = requestedRoom ? normalizeRoomCode(requestedRoom) : generateRoomCode();
  if (!code) {
    safeSend(client.ws, {
      type: 'ERROR',
      code: 'INVALID_ROOM',
      message: 'Room code must be 6 uppercase alphanumeric characters.'
    });
    return;
  }

  const room = getOrCreateRoom(code);
  const wantsTeacher = String(requestedRole || '').toLowerCase() === 'teacher';
  const hasActiveTeacher = Boolean(room.teacherId && room.clients.has(room.teacherId));

  let assignedRole = 'Student';
  let assignedLabel = '';
  if ((wantsTeacher && !hasActiveTeacher) || room.clients.size === 0) {
    assignedRole = 'Teacher';
    assignedLabel = 'Teacher';
    room.teacherId = client.id;
    room.presenterId = client.id;
  } else {
    const seq = room.nextStudentSeq++;
    assignedLabel = `Student-${String(seq).padStart(2, '0')}`;
    if (!room.presenterId || !room.clients.has(room.presenterId)) {
      room.presenterId = room.teacherId || client.id;
    }
  }

  client.roomCode = code;
  client.role = assignedRole;
  client.label = assignedLabel;
  client.clientType = clientType === 'unity' ? 'unity' : 'web';
  client.name = sanitizeName(requestedName, assignedLabel);

  room.clients.set(client.id, client);

  safeSend(client.ws, {
    type: 'ROOM_STATE',
    room: code,
    clientId: client.id,
    role: client.role,
    label: client.label,
    presenterId: room.presenterId,
    participants: buildParticipantsList(room),
    state: room.state
  });

  broadcastRoom(room, {
    type: 'PARTICIPANTS_UPDATED',
    room: code,
    presenterId: room.presenterId,
    participants: buildParticipantsList(room)
  }, client.id);
}

const server = http.createServer((req, res) => {
  res.setHeader('Access-Control-Allow-Origin', '*');
  res.setHeader('Access-Control-Allow-Methods', 'GET, OPTIONS');
  if (req.method === 'OPTIONS') {
    res.writeHead(204);
    res.end();
    return;
  }

  const path = (req.url || '/').split('?')[0];
  if (path === '/' || path === '/health') {
    res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' });
    res.end(JSON.stringify({
      status: 'ok',
      service: 'holomed-classroom-relay',
      activeRooms: rooms.size
    }));
    return;
  }

  res.writeHead(404, { 'Content-Type': 'application/json; charset=utf-8' });
  res.end(JSON.stringify({ error: 'Not Found' }));
});

const wss = new WebSocketServer({
  server,
  maxPayload: MAX_MESSAGE_BYTES
});

wss.on('connection', (ws, req) => {
  const client = {
    id: generateClientId(),
    ws,
    roomCode: null,
    role: 'Student',
    label: 'Student',
    name: 'Participant',
    clientType: 'web',
    lastHeartbeat: Date.now()
  };

  try {
    const reqUrl = new URL(req.url || '/', 'http://127.0.0.1');
    const queryRoom = normalizeRoomCode(reqUrl.searchParams.get('room') || '');
    const queryRole = reqUrl.searchParams.get('role') || '';
    const queryName = reqUrl.searchParams.get('name') || '';
    const queryType = reqUrl.searchParams.get('clientType') || 'web';
    if (queryRoom) {
      attachClientToRoom(client, queryRoom, queryRole, queryName, queryType);
    }
  } catch {
    // Ignore malformed query string; wait for explicit JOIN_ROOM message
  }

  ws.on('message', (data, isBinary) => {
    if (isBinary) return;
    const byteLen = Buffer.isBuffer(data) ? data.length : Buffer.byteLength(String(data), 'utf8');
    if (byteLen > MAX_MESSAGE_BYTES) {
      ws.close(1009, 'Message exceeds 16384 byte limit');
      return;
    }

    let msg;
    try {
      msg = JSON.parse(data.toString('utf8'));
    } catch {
      return;
    }
    if (!msg || typeof msg !== 'object' || typeof msg.type !== 'string') return;

    const msgType = msg.type.toUpperCase();
    client.lastHeartbeat = Date.now();

    if (msgType === 'PING') {
      safeSend(ws, { type: 'PONG', ts: isFiniteNumber(msg.ts) ? msg.ts : Date.now() });
      return;
    }

    if (msgType === 'CREATE_ROOM' || msgType === 'JOIN_ROOM') {
      const targetCode = msgType === 'CREATE_ROOM' && !msg.room ? '' : String(msg.room || '');
      attachClientToRoom(
        client,
        targetCode,
        msg.role || (msgType === 'CREATE_ROOM' ? 'teacher' : 'student'),
        msg.name || '',
        msg.clientType || 'web'
      );
      return;
    }

    if (!client.roomCode) return;
    const room = rooms.get(client.roomCode);
    if (!room) return;

    if (msgType === 'PASS_SCALPEL') {
      const canDelegate = client.id === room.teacherId || client.id === room.presenterId;
      if (!canDelegate) return;
      const targetId = typeof msg.targetClientId === 'string' ? msg.targetClientId.trim() : '';
      if (!targetId || !room.clients.has(targetId)) return;

      room.presenterId = targetId;
      broadcastRoom(room, {
        type: 'SCALPEL_PASSED',
        room: room.code,
        presenterId: room.presenterId,
        participants: buildParticipantsList(room)
      });
      return;
    }

    const hasAuthority = client.id === room.presenterId || client.id === room.teacherId;
    if (!hasAuthority) return;

    if (msgType === 'SLICE_PLANE') {
      const point = sanitizeVec3(msg.point);
      const normal = sanitizeUnitNormal(msg.normal);
      if (!point || !normal) return;

      const sliceEntry = { point, normal };
      if (room.state.sliceHistory.length >= MAX_SLICE_HISTORY) {
        room.state.sliceHistory.shift();
      }
      room.state.sliceHistory.push(sliceEntry);

      broadcastRoom(room, {
        type: 'SLICE_PLANE',
        senderId: client.id,
        point,
        normal
      }, client.id);
      return;
    }

    if (msgType === 'RESET_HEART') {
      room.state.sliceHistory = [];
      room.state.laserPoint = { active: false, point: [0, 0, 0], swiping: false };
      broadcastRoom(room, {
        type: 'RESET_HEART',
        senderId: client.id
      }, client.id);
      return;
    }

    if (msgType === 'HEART_TRANSFORM') {
      const rot = msg.rotation !== undefined ? sanitizeQuat(msg.rotation) : room.state.heartRotation;
      if (!rot) return;
      const zoom = msg.zoom !== undefined
        ? (isFiniteNumber(msg.zoom) ? clamp(msg.zoom, 0.25, 4.0) : null)
        : room.state.heartZoom;
      if (zoom === null) return;
      const pos = msg.position !== undefined ? sanitizeVec3(msg.position) : room.state.heartPosition;
      if (!pos) return;

      room.state.heartRotation = rot;
      room.state.heartZoom = zoom;
      room.state.heartPosition = pos;

      broadcastRoom(room, {
        type: 'HEART_TRANSFORM',
        senderId: client.id,
        rotation: rot,
        zoom,
        position: pos
      }, client.id);
      return;
    }

    if (msgType === 'LASER_POINT') {
      const active = Boolean(msg.active);
      const swiping = Boolean(msg.swiping);
      const point = msg.point !== undefined ? sanitizeVec3(msg.point) : [0, 0, 0];
      if (!point) return;

      room.state.laserPoint = { active, point, swiping };
      broadcastRoom(room, {
        type: 'LASER_POINT',
        senderId: client.id,
        active,
        point,
        swiping
      }, client.id);
      return;
    }

    if (msgType === 'VITALS_SYNC') {
      const bpm = isFiniteNumber(msg.bpm) ? clamp(msg.bpm, 30, 220) : room.state.bpm;
      const k = isFiniteNumber(msg.k) ? clamp(msg.k, 1.5, 10.0) : room.state.potassium;
      const ph = isFiniteNumber(msg.ph) ? clamp(msg.ph, 6.8, 7.8) : room.state.ph;
      const po2 = isFiniteNumber(msg.po2) ? clamp(msg.po2, 10, 600) : room.state.po2;
      const hb = isFiniteNumber(msg.hb) ? clamp(msg.hb, 3, 24) : room.state.hb;

      room.state.bpm = bpm;
      room.state.potassium = k;
      room.state.ph = ph;
      room.state.po2 = po2;
      room.state.hb = hb;

      broadcastRoom(room, {
        type: 'VITALS_SYNC',
        senderId: client.id,
        bpm,
        k,
        ph,
        po2,
        hb
      }, client.id);
      return;
    }

    if (msgType === 'PIECE_BATCH') {
      if (!Array.isArray(msg.pieces) || msg.pieces.length > 24) return;
      const cleanPieces = [];
      for (const p of msg.pieces) {
        if (!p || typeof p !== 'object') return;
        const pos = sanitizeVec3(p.pos);
        const rot = sanitizeQuat(p.rot);
        const scl = sanitizeVec3(p.scl);
        if (!pos || !rot || !scl) return;
        cleanPieces.push({ pos, rot, scl });
      }
      broadcastRoom(room, {
        type: 'PIECE_BATCH',
        senderId: client.id,
        pieces: cleanPieces
      }, client.id);
    }
  });

  ws.on('close', () => {
    leaveCurrentRoom(client);
  });

  ws.on('error', () => {
    leaveCurrentRoom(client);
  });
});

setInterval(() => {
  const now = Date.now();
  for (const [code, room] of rooms.entries()) {
    if (room.clients.size === 0 && room.emptySince > 0 && (now - room.emptySince) > 300000) {
      rooms.delete(code);
    }
  }
}, 60000).unref();

server.listen(PORT, () => {
  console.log(`[HoloMed Relay] Listening on port ${PORT} (maxPayload=${MAX_MESSAGE_BYTES}B)`);
});
