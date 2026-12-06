import * as THREE from 'three';
import { OrbitControls } from 'three/addons/controls/OrbitControls.js';
import { OBJLoader } from 'three/addons/loaders/OBJLoader.js';

const MAX_PACKET_BYTES = 16384;
const MAX_PIECES = 12;
const LASER_TIMEOUT_SEC = 0.25;
const ROOM_CODE_RE = /^[A-Z0-9]{6}$/;
const DEFAULT_CLOUD_RELAY_URL = 'wss://holomedai.onrender.com';
const KEEPALIVE_INTERVAL_MS = 20000;

const dom = {
  canvas: document.getElementById('stage-canvas'),
  swipeLine: document.getElementById('swipe-line'),
  connDot: document.getElementById('conn-dot'),
  connStatus: document.getElementById('conn-status-text'),
  roomPillBtn: document.getElementById('room-pill-btn'),
  roomCodeLabel: document.getElementById('room-code-label'),
  scalpelHolderLabel: document.getElementById('scalpel-holder-label'),
  bpmReadout: document.getElementById('bpm-readout'),
  participantCount: document.getElementById('participant-count'),
  openLobbyBtn: document.getElementById('open-lobby-btn'),
  toggleDrawerBtn: document.getElementById('toggle-drawer-btn'),
  closeDrawerBtn: document.getElementById('close-drawer-btn'),
  drawer: document.getElementById('participants-drawer'),
  participantsList: document.getElementById('participants-list'),
  reclaimScalpelBtn: document.getElementById('reclaim-scalpel-btn'),
  loaderCard: document.getElementById('loader-card'),
  loaderBarFill: document.getElementById('loader-bar-fill'),
  loaderSub: document.getElementById('loader-sub'),
  modeOrbit: document.getElementById('mode-orbit'),
  modeSlice: document.getElementById('mode-slice'),
  modeLaser: document.getElementById('mode-laser'),
  followToggleBtn: document.getElementById('follow-toggle-btn'),
  resetHeartBtn: document.getElementById('reset-heart-btn'),
  bpmSlider: document.getElementById('bpm-slider'),
  lobbyModal: document.getElementById('lobby-modal'),
  inputName: document.getElementById('input-name'),
  inputRoom: document.getElementById('input-room'),
  inputRelay: document.getElementById('input-relay'),
  lobbyError: document.getElementById('lobby-error'),
  btnJoinRoom: document.getElementById('btn-join-room'),
  btnCreateRoom: document.getElementById('btn-create-room'),
};

function resolveDefaultRelayUrl() {
  const isHttpsPage = window.location.protocol === 'https:';
  const params = new URLSearchParams(window.location.search);
  const queryRelay = (params.get('relay') || '').trim();
  if (queryRelay.startsWith('ws://') || queryRelay.startsWith('wss://')) {
    return queryRelay;
  }

  if (typeof window.HOLOMED_RELAY_URL === 'string' && window.HOLOMED_RELAY_URL.trim()) {
    return window.HOLOMED_RELAY_URL.trim();
  }

  try {
    if (import.meta && import.meta.env && import.meta.env.VITE_RELAY_URL) {
      return String(import.meta.env.VITE_RELAY_URL).trim();
    }
  } catch {
    // Non-Vite static host
  }

  const saved = (window.localStorage.getItem('holomed_relay_url') || '').trim();
  if (saved.startsWith('wss://') || (!isHttpsPage && saved.startsWith('ws://') && !saved.includes('localhost'))) {
    return saved;
  }

  // Same-origin fallback only when hosted locally over HTTP by Python/Node offline relay
  if (!isHttpsPage && window.location.host && !window.location.hostname.endsWith('vercel.app')) {
    return `ws://${window.location.host}`;
  }

  const metaRelay = document.querySelector('meta[name="holomed-relay-url"]')?.getAttribute('content')?.trim() || '';
  if (metaRelay.startsWith('wss://') || (!isHttpsPage && metaRelay.startsWith('ws://'))) {
    return metaRelay;
  }

  return DEFAULT_CLOUD_RELAY_URL;
}

function finiteNumber(v, fallback) {
  return typeof v === 'number' && Number.isFinite(v) ? v : fallback;
}

function isValidVec3(arr) {
  return (
    Array.isArray(arr) &&
    arr.length === 3 &&
    Number.isFinite(arr[0]) &&
    Number.isFinite(arr[1]) &&
    Number.isFinite(arr[2])
  );
}

function isValidQuat(arr) {
  if (!Array.isArray(arr) || arr.length !== 4) return false;
  if (!arr.every((v) => typeof v === 'number' && Number.isFinite(v))) return false;
  const sq = arr[0] * arr[0] + arr[1] * arr[1] + arr[2] * arr[2] + arr[3] * arr[3];
  return Number.isFinite(sq) && sq > 1e-8;
}

// =========================================================================
// Three.js WebGL Stage & Dynamic Multi-Cut Geometry Management
// =========================================================================
const renderer = new THREE.WebGLRenderer({
  canvas: dom.canvas,
  antialias: true,
  powerPreference: 'high-performance',
});
renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 2));
renderer.setSize(window.innerWidth, window.innerHeight);
renderer.setClearColor(0x05070b, 1);
renderer.localClippingEnabled = true;

const scene = new THREE.Scene();
scene.background = new THREE.Color(0x05070b);

const camera = new THREE.PerspectiveCamera(42, window.innerWidth / window.innerHeight, 0.05, 50);
camera.position.set(0, 0.05, 1.85);

const controls = new OrbitControls(camera, dom.canvas);
controls.enableDamping = true;
controls.dampingFactor = 0.08;
controls.minDistance = 0.65;
controls.maxDistance = 4.5;
controls.target.set(0, 0, 0);

scene.add(new THREE.AmbientLight(0xffeef2, 0.55));
const keyLight = new THREE.DirectionalLight(0xffffff, 1.65);
keyLight.position.set(2.5, 3.2, 2.8);
scene.add(keyLight);
const rimLight = new THREE.DirectionalLight(0x00f0ff, 0.72);
rimLight.position.set(-2.5, -1.2, -2.0);
scene.add(rimLight);
const fillLight = new THREE.DirectionalLight(0xff7088, 0.50);
fillLight.position.set(0.0, -2.5, 1.8);
scene.add(fillLight);

// Hierarchy: heartGroup (synced rot/pos/zoom) -> heartPulseGroup (BPM beat scale) -> pieces
const heartGroup = new THREE.Group();
scene.add(heartGroup);

const heartPulseGroup = new THREE.Group();
heartGroup.add(heartPulseGroup);

// Glowing 3D Laser Pointer Dot (auto-hides after 0.25s inactivity)
const laserDotMat = new THREE.MeshBasicMaterial({ color: 0x00f0ff });
const laserDotMesh = new THREE.Mesh(new THREE.SphereGeometry(0.014, 16, 16), laserDotMat);
laserDotMesh.visible = false;
heartPulseGroup.add(laserDotMesh);

let baseHeartGeometries = [];
let baseHeartMaterial = null;
let slicePieces = []; // [{ group, meshes, planes: [{ pt: Vector3, n: Vector3 }], targetOffset: Vector3, currentOffset: Vector3 }]

function createPieceMaterial() {
  const mat = baseHeartMaterial ? baseHeartMaterial.clone() : new THREE.MeshStandardMaterial({
    color: 0xf26b7a,
    roughness: 0.45,
    metalness: 0.05,
    side: THREE.DoubleSide,
  });
  mat.side = THREE.DoubleSide;
  mat.clipShadows = true;
  mat.clippingPlanes = [];

  // Render double-sided interior cavities in warm myocardial crimson so cuts never show black holes
  mat.onBeforeCompile = (shader) => {
    shader.fragmentShader = shader.fragmentShader.replace(
      '#include <color_fragment>',
      `#include <color_fragment>
      if (!gl_FrontFacing) {
        diffuseColor.rgb = vec3(0.56, 0.08, 0.10);
      }`
    );
    shader.fragmentShader = shader.fragmentShader.replace(
      '#include <emissivemap_fragment>',
      `#include <emissivemap_fragment>
      if (!gl_FrontFacing) {
        totalEmissiveRadiance += vec3(0.18, 0.025, 0.032);
      }`
    );
  };
  mat.customProgramCacheKey = () => 'holomed-heart-subsurface-v1';
  return mat;
}

function resetHeartVisualPieces() {
  for (const piece of slicePieces) {
    heartPulseGroup.remove(piece.group);
    if (piece.material) piece.material.dispose();
  }
  slicePieces = [];

  if (baseHeartGeometries.length === 0) return;
  const mat = createPieceMaterial();
  const group = new THREE.Group();
  const meshes = baseHeartGeometries.map((geom) => {
    const mesh = new THREE.Mesh(geom, mat);
    group.add(mesh);
    return mesh;
  });
  heartPulseGroup.add(group);
  slicePieces.push({
    group,
    meshes,
    material: mat,
    planes: [],
    targetOffset: new THREE.Vector3(),
    currentOffset: new THREE.Vector3(),
  });
}

function addLocalSlicePlaneToWebPieces(localPt, localNormal) {
  if (baseHeartGeometries.length === 0) return;
  const unitN = localNormal.clone().normalize();
  if (unitN.lengthSq() < 1e-8) return;

  if (slicePieces.length >= MAX_PIECES) {
    return;
  }

  const nextPieces = [];
  let anySplit = false;

  for (let i = 0; i < slicePieces.length; i++) {
    const piece = slicePieces[i];
    if (nextPieces.length + (slicePieces.length - i) + 1 > MAX_PIECES) {
      nextPieces.push(piece);
      continue;
    }

    // Build positive and negative half clones referencing the same GPU BufferGeometry
    const posPlanes = [...piece.planes, { pt: localPt.clone(), n: unitN.clone() }];
    const negPlanes = [...piece.planes, { pt: localPt.clone(), n: unitN.clone().negate() }];

    const sepDelta = unitN.clone().multiplyScalar(0.065);
    const makeHalf = (planes, targetOffset) => {
      const mat = createPieceMaterial();
      mat.clippingPlanes = planes.map(() => new THREE.Plane());
      const group = new THREE.Group();
      group.position.copy(piece.currentOffset);
      const meshes = baseHeartGeometries.map((geom) => {
        const mesh = new THREE.Mesh(geom, mat);
        group.add(mesh);
        return mesh;
      });
      heartPulseGroup.add(group);
      return {
        group,
        meshes,
        material: mat,
        planes,
        targetOffset,
        currentOffset: piece.currentOffset.clone(),
      };
    };

    nextPieces.push(makeHalf(posPlanes, piece.targetOffset.clone().add(sepDelta)));
    nextPieces.push(makeHalf(negPlanes, piece.targetOffset.clone().sub(sepDelta)));
    heartPulseGroup.remove(piece.group);
    if (piece.material) piece.material.dispose();
    anySplit = true;
  }

  if (anySplit) {
    slicePieces = nextPieces;
  }
}

async function loadHeartAssets() {
  const texLoader = new THREE.TextureLoader();
  const loadTex = (url) =>
    new Promise((resolve) => {
      texLoader.load(
        url,
        (tex) => {
          tex.colorSpace = THREE.SRGBColorSpace;
          resolve(tex);
        },
        undefined,
        () => resolve(null)
      );
    });

  let diffuseTex = await loadTex('./models/Heart_Diffuse.png');
  if (!diffuseTex) {
    diffuseTex = await loadTex('./public/models/Heart_Diffuse.png');
  }

  baseHeartMaterial = new THREE.MeshStandardMaterial({
    color: 0xf48490,
    map: diffuseTex || null,
    roughness: 0.42,
    metalness: 0.04,
    side: THREE.DoubleSide,
  });

  const objLoader = new OBJLoader();
  const loadObjUrl = (url) =>
    new Promise((resolve, reject) => {
      objLoader.load(
        url,
        (grp) => resolve(grp),
        (xhr) => {
          if (xhr.lengthComputable && xhr.total > 0) {
            const pct = Math.min(99, Math.round((xhr.loaded / xhr.total) * 100));
            dom.loaderBarFill.style.width = `${pct}%`;
            dom.loaderSub.textContent = `${pct}% · ${(xhr.loaded / 1048576).toFixed(1)} / ${(xhr.total / 1048576).toFixed(1)} MB`;
          }
        },
        (err) => reject(err)
      );
    });

  let loadedGroup;
  try {
    loadedGroup = await loadObjUrl('./models/Human%20Heart.obj');
  } catch {
    loadedGroup = await loadObjUrl('./public/models/Human%20Heart.obj');
  }

  const bbox = new THREE.Box3().setFromObject(loadedGroup);
  const center = bbox.getCenter(new THREE.Vector3());

  baseHeartGeometries = [];
  loadedGroup.traverse((child) => {
    if (child.isMesh && child.geometry) {
      child.geometry.translate(-center.x, -center.y, -center.z);
      child.geometry.computeBoundingSphere();
      baseHeartGeometries.push(child.geometry);
    }
  });

  dom.loaderBarFill.style.width = '100%';
  dom.loaderCard.classList.add('hidden');
  resetHeartVisualPieces();
}

// =========================================================================
// WebSocket Room State, Security Guards, and Mode Controls
// =========================================================================
const state = {
  ws: null,
  connected: false,
  connecting: false,
  wantsConnection: false,
  reconnectAttempt: 0,
  reconnectTimerId: null,
  keepaliveTimerId: null,
  pendingSession: null,
  relayUrl: '',
  roomCode: '',
  clientId: '',
  role: 'Student',
  label: 'Student',
  presenterId: '',
  participants: [],
  mode: 'orbit', // orbit | slice | laser
  followTeacher: true,
  bpm: 72,
  targetRot: new THREE.Quaternion(),
  targetPos: new THREE.Vector3(),
  targetZoom: 1.0,
  remoteLaserActive: false,
  remoteLaserTarget: new THREE.Vector3(),
  remoteLaserSwiping: false,
  lastLaserRecvMs: 0,
  lastLaserSendMs: 0,
  lastTransformSendMs: 0,
  heartbeatPhase: 0,
  swiping: false,
  swipeStartPx: { x: 0, y: 0 },
  swipeEndPx: { x: 0, y: 0 },
};

function amPresenter() {
  return state.connected && state.clientId && (state.presenterId === state.clientId || state.role === 'Teacher');
}

function updateClassroomHud() {
  dom.connDot.classList.toggle('online', state.connected);
  dom.connDot.classList.toggle('connecting', !state.connected && state.connecting);
  if (state.connected) {
    dom.connStatus.textContent = `Connected as ${state.label} (${amPresenter() ? 'Presenter' : 'Observer'})`;
  } else if (state.connecting) {
    dom.connStatus.textContent = state.reconnectAttempt > 0
      ? `Connecting to Cloud Relay... (waking server, retry ${state.reconnectAttempt})`
      : 'Connecting to Cloud Relay...';
  } else {
    dom.connStatus.textContent = 'Offline · Connect to Classroom';
  }

  dom.roomCodeLabel.textContent = state.roomCode || '------';
  dom.bpmReadout.textContent = String(Math.round(state.bpm));
  dom.bpmSlider.value = String(Math.round(state.bpm));
  dom.participantCount.textContent = String(state.participants.length);

  const presenter = state.participants.find((p) => p.id === state.presenterId);
  dom.scalpelHolderLabel.textContent = presenter ? presenter.label : 'Teacher';

  const canAct = amPresenter();
  dom.modeSlice.disabled = !canAct;
  dom.modeLaser.disabled = !canAct;
  dom.resetHeartBtn.disabled = !canAct;
  dom.bpmSlider.disabled = !canAct;
  dom.reclaimScalpelBtn.classList.toggle(
    'hidden',
    !(state.connected && state.role === 'Teacher' && state.presenterId !== state.clientId)
  );

  renderParticipantsList();
}

function renderParticipantsList() {
  dom.participantsList.innerHTML = '';
  const isTeacher = state.role === 'Teacher';
  const canDelegate = isTeacher || state.presenterId === state.clientId;

  for (const p of state.participants) {
    const li = document.createElement('li');
    li.className = `participant-row${p.isPresenter ? ' is-presenter' : ''}`;

    const meta = document.createElement('div');
    meta.className = 'participant-meta';
    const title = document.createElement('strong');
    title.textContent = `${p.name}${p.id === state.clientId ? ' (You)' : ''}`;
    const sub = document.createElement('span');
    sub.className = 'participant-sub';
    sub.textContent = `${p.label} · ${p.clientType.toUpperCase()}${p.isPresenter ? ' · Holds Scalpel' : ''}`;
    meta.append(title, sub);
    li.appendChild(meta);

    if (canDelegate && !p.isPresenter) {
      const btn = document.createElement('button');
      btn.className = 'pass-btn';
      btn.textContent = 'Pass Scalpel';
      btn.addEventListener('click', () => {
        sendWsMessage({ type: 'PASS_SCALPEL', targetClientId: p.id });
      });
      li.appendChild(btn);
    }
    dom.participantsList.appendChild(li);
  }
}

function sendWsMessage(obj) {
  if (!state.ws || state.ws.readyState !== WebSocket.OPEN) return;
  const raw = JSON.stringify(obj);
  if (new TextEncoder().encode(raw).length > MAX_PACKET_BYTES) return;
  state.ws.send(raw);
}

function clearReconnectTimer() {
  if (state.reconnectTimerId !== null) {
    window.clearTimeout(state.reconnectTimerId);
    state.reconnectTimerId = null;
  }
}

function stopKeepalive() {
  if (state.keepaliveTimerId !== null) {
    window.clearInterval(state.keepaliveTimerId);
    state.keepaliveTimerId = null;
  }
}

function scheduleReconnect() {
  clearReconnectTimer();
  if (!state.wantsConnection || !state.pendingSession) {
    state.connecting = false;
    updateClassroomHud();
    return;
  }

  state.reconnectAttempt += 1;
  state.connecting = true;
  if (state.reconnectAttempt >= 6) {
    showLobbyError(`Cloud relay at ${state.relayUrl} is still starting or unreachable — retrying automatically...`);
  }
  updateClassroomHud();

  const delayMs = Math.min(8000, Math.round(1200 * Math.pow(1.45, Math.min(state.reconnectAttempt - 1, 5))));
  state.reconnectTimerId = window.setTimeout(() => {
    state.reconnectTimerId = null;
    if (state.wantsConnection && state.pendingSession) {
      openRelaySocket();
    }
  }, delayMs);
}

function openRelaySocket() {
  const session = state.pendingSession;
  if (!session) return;

  stopKeepalive();
  if (state.ws) {
    const prev = state.ws;
    state.ws = null;
    try {
      prev.close();
    } catch {
      // Ignore
    }
  }

  state.relayUrl = session.relayUrl;
  state.connecting = true;
  state.connected = false;
  updateClassroomHud();

  const ws = new WebSocket(session.relayUrl);
  state.ws = ws;

  ws.addEventListener('open', () => {
    if (state.ws !== ws) return;
    clearReconnectTimer();
    state.reconnectAttempt = 0;
    state.connecting = false;
    state.connected = true;
    hideLobbyError();
    updateClassroomHud();

    const rejoinExisting = Boolean(state.roomCode && ROOM_CODE_RE.test(state.roomCode));
    const roomToUse = rejoinExisting ? state.roomCode : session.roomCode;
    const shouldCreate = !rejoinExisting && session.create;
    sendWsMessage({
      type: shouldCreate ? 'CREATE_ROOM' : 'JOIN_ROOM',
      room: roomToUse,
      role: session.create ? 'teacher' : 'student',
      name: (session.name || '').trim() || (session.create ? 'Web Teacher' : 'Web Student'),
      clientType: 'web',
    });

    state.keepaliveTimerId = window.setInterval(() => {
      if (state.ws === ws && ws.readyState === WebSocket.OPEN) {
        sendWsMessage({ type: 'PING', ts: Date.now() });
      }
    }, KEEPALIVE_INTERVAL_MS);
  });

  ws.addEventListener('message', (evt) => {
    if (state.ws !== ws || typeof evt.data !== 'string') return;
    if (new TextEncoder().encode(evt.data).length > MAX_PACKET_BYTES) return;

    let msg;
    try {
      msg = JSON.parse(evt.data);
    } catch {
      return;
    }
    if (!msg || typeof msg !== 'object') return;
    handleIncomingRelayMessage(msg);
  });

  ws.addEventListener('close', () => {
    if (state.ws !== ws) return;
    state.ws = null;
    stopKeepalive();
    state.connected = false;
    scheduleReconnect();
  });

  ws.addEventListener('error', () => {
    if (state.ws !== ws) return;
    stopKeepalive();
    state.connected = false;
    updateClassroomHud();
  });
}

function connectToClassroom({ relayUrl, roomCode, name, create }) {
  const cleanUrl = (relayUrl || '').trim();
  if (!cleanUrl.startsWith('ws://') && !cleanUrl.startsWith('wss://')) {
    showLobbyError('Please enter a valid ws:// or wss:// Relay URL.');
    return;
  }

  const normalizedCode = (roomCode || '').trim().toUpperCase();
  if (!create && !ROOM_CODE_RE.test(normalizedCode)) {
    showLobbyError('Room Code must be 6 uppercase letters/digits (e.g. H7K9P2).');
    return;
  }

  window.localStorage.setItem('holomed_relay_url', cleanUrl);
  hideLobbyError();
  clearReconnectTimer();
  state.wantsConnection = true;
  state.reconnectAttempt = 0;
  state.roomCode = normalizedCode;
  state.pendingSession = { relayUrl: cleanUrl, roomCode: normalizedCode, name, create };
  openRelaySocket();
}

function handleIncomingRelayMessage(msg) {
  switch (msg.type) {
    case 'ERROR':
      showLobbyError(msg.message || 'Room error.');
      break;

    case 'ROOM_STATE':
      state.roomCode = msg.room;
      state.clientId = msg.clientId;
      state.role = msg.role || 'Student';
      state.label = msg.label || 'Student';
      state.presenterId = msg.presenterId || '';
      state.participants = Array.isArray(msg.participants) ? msg.participants : [];
      dom.lobbyModal.classList.add('hidden');

      if (msg.state) {
        resetHeartVisualPieces();
        if (Array.isArray(msg.state.sliceHistory)) {
          for (const sl of msg.state.sliceHistory) {
            if (isValidVec3(sl.point) && isValidVec3(sl.normal)) {
              addLocalSlicePlaneToWebPieces(
                new THREE.Vector3(...sl.point),
                new THREE.Vector3(...sl.normal)
              );
            }
          }
        }
        if (isValidQuat(msg.state.heartRotation)) {
          state.targetRot.set(...msg.state.heartRotation).normalize();
          heartGroup.quaternion.copy(state.targetRot);
        }
        if (typeof msg.state.heartZoom === 'number' && Number.isFinite(msg.state.heartZoom)) {
          state.targetZoom = Math.min(4.0, Math.max(0.25, msg.state.heartZoom));
          heartGroup.scale.setScalar(state.targetZoom);
        }
        if (typeof msg.state.bpm === 'number' && Number.isFinite(msg.state.bpm)) {
          state.bpm = Math.min(220, Math.max(30, msg.state.bpm));
        }
      }
      syncUrlQueryRoom();
      updateClassroomHud();
      break;

    case 'PARTICIPANTS_UPDATED':
    case 'SCALPEL_PASSED':
      state.presenterId = msg.presenterId || state.presenterId;
      if (Array.isArray(msg.participants)) {
        state.participants = msg.participants;
      }
      if (!amPresenter() && state.mode !== 'orbit') {
        setInteractionMode('orbit');
      }
      updateClassroomHud();
      break;

    case 'SLICE_PLANE':
      if (isValidVec3(msg.point) && isValidVec3(msg.normal)) {
        addLocalSlicePlaneToWebPieces(
          new THREE.Vector3(...msg.point),
          new THREE.Vector3(...msg.normal)
        );
      }
      break;

    case 'RESET_HEART':
      resetHeartVisualPieces();
      state.remoteLaserActive = false;
      laserDotMesh.visible = false;
      break;

    case 'HEART_TRANSFORM':
      if (isValidQuat(msg.rotation)) {
        state.targetRot.set(...msg.rotation).normalize();
      }
      if (typeof msg.zoom === 'number' && Number.isFinite(msg.zoom)) {
        state.targetZoom = Math.min(4.0, Math.max(0.25, msg.zoom));
      }
      if (isValidVec3(msg.position)) {
        state.targetPos.set(...msg.position);
      }
      break;

    case 'LASER_POINT':
      if (!msg.active || !isValidVec3(msg.point)) {
        state.remoteLaserActive = false;
      } else {
        state.remoteLaserActive = true;
        state.remoteLaserTarget.set(...msg.point);
        state.remoteLaserSwiping = Boolean(msg.swiping);
        state.lastLaserRecvMs = performance.now();
      }
      break;

    case 'VITALS_SYNC':
      if (typeof msg.bpm === 'number' && Number.isFinite(msg.bpm)) {
        state.bpm = Math.min(220, Math.max(30, msg.bpm));
        dom.bpmReadout.textContent = String(Math.round(state.bpm));
        dom.bpmSlider.value = String(Math.round(state.bpm));
      }
      break;

    default:
      break;
  }
}

function showLobbyError(msg) {
  dom.lobbyError.textContent = msg;
  dom.lobbyError.classList.remove('hidden');
}

function hideLobbyError() {
  dom.lobbyError.classList.add('hidden');
}

function syncUrlQueryRoom() {
  if (!state.roomCode) return;
  const url = new URL(window.location.href);
  url.searchParams.set('room', state.roomCode);
  window.history.replaceState({}, '', url.toString());
}

// =========================================================================
// Interaction Modes (Orbit, Swipe-to-Slice, 3D Laser Pointer)
// =========================================================================
function setInteractionMode(nextMode) {
  if ((nextMode === 'slice' || nextMode === 'laser') && !amPresenter()) {
    nextMode = 'orbit';
  }
  state.mode = nextMode;
  dom.modeOrbit.classList.toggle('active', nextMode === 'orbit');
  dom.modeSlice.classList.toggle('active', nextMode === 'slice');
  dom.modeLaser.classList.toggle('active', nextMode === 'laser');
  controls.enabled = nextMode === 'orbit';
  if (nextMode !== 'slice') {
    dom.swipeLine.setAttribute('visibility', 'hidden');
    state.swiping = false;
  }
}

function getPointerNormalized(evt) {
  const rect = dom.canvas.getBoundingClientRect();
  const nx = Math.min(1, Math.max(0, (evt.clientX - rect.left) / Math.max(1, rect.width)));
  const ny = Math.min(1, Math.max(0, (evt.clientY - rect.top) / Math.max(1, rect.height)));
  return { nx, ny };
}

function viewportNormToHeartDepthWorld(nx, ny) {
  const ndcX = nx * 2 - 1;
  const ndcY = 1 - ny * 2;
  const heartPos = new THREE.Vector3();
  heartGroup.getWorldPosition(heartPos);
  const camForward = new THREE.Vector3();
  camera.getWorldDirection(camForward);
  const depth = Math.max(0.2, heartPos.clone().sub(camera.position).dot(camForward));

  const nearPt = new THREE.Vector3(ndcX, ndcY, -1).unproject(camera);
  const dir = nearPt.clone().sub(camera.position).normalize();
  const denom = dir.dot(camForward);
  const t = Math.abs(denom) > 1e-5 ? depth / denom : depth;
  return camera.position.clone().add(dir.multiplyScalar(t));
}

function commitWebSwipeSlice(startNorm, endNorm) {
  const dist = Math.hypot(endNorm.nx - startNorm.nx, endNorm.ny - startNorm.ny);
  if (dist < 0.04) return;

  const wStart = viewportNormToHeartDepthWorld(startNorm.nx, startNorm.ny);
  const wEnd = viewportNormToHeartDepthWorld(endNorm.nx, endNorm.ny);
  const swipeVec = wEnd.clone().sub(wStart);
  if (swipeVec.lengthSq() < 1e-6) return;

  const camForward = new THREE.Vector3();
  camera.getWorldDirection(camForward);
  const worldNormal = new THREE.Vector3().crossVectors(swipeVec, camForward).normalize();
  if (worldNormal.lengthSq() < 1e-6) return;

  const worldMid = wStart.clone().add(wEnd).multiplyScalar(0.5);
  heartGroup.updateWorldMatrix(true, false);
  const invHeart = heartGroup.matrixWorld.clone().invert();
  const localPt = worldMid.applyMatrix4(invHeart);
  const normalMat = new THREE.Matrix3().getNormalMatrix(invHeart);
  const localNorm = worldNormal.applyMatrix3(normalMat).normalize();

  addLocalSlicePlaneToWebPieces(localPt, localNorm);
  sendWsMessage({
    type: 'SLICE_PLANE',
    point: [localPt.x, localPt.y, localPt.z],
    normal: [localNorm.x, localNorm.y, localNorm.z],
  });
}

const raycaster = new THREE.Raycaster();
function raycastLaserPoint(evt) {
  const { nx, ny } = getPointerNormalized(evt);
  raycaster.setFromCamera(new THREE.Vector2(nx * 2 - 1, 1 - ny * 2), camera);
  const candidates = [];
  for (const piece of slicePieces) {
    candidates.push(...piece.meshes);
  }
  const hits = raycaster.intersectObjects(candidates, false);
  if (hits.length === 0) return null;

  heartPulseGroup.updateWorldMatrix(true, false);
  const invMat = heartPulseGroup.matrixWorld.clone().invert();
  return hits[0].point.clone().applyMatrix4(invMat);
}

dom.canvas.addEventListener('pointerdown', (evt) => {
  if (state.mode === 'slice' && amPresenter()) {
    state.swiping = true;
    const pt = getPointerNormalized(evt);
    state.swipeStartPx = pt;
    state.swipeEndPx = pt;
    dom.swipeLine.setAttribute('x1', String(pt.nx * 100));
    dom.swipeLine.setAttribute('y1', String(pt.ny * 100));
    dom.swipeLine.setAttribute('x2', String(pt.nx * 100));
    dom.swipeLine.setAttribute('y2', String(pt.ny * 100));
    dom.swipeLine.setAttribute('visibility', 'visible');
  } else if (state.mode === 'laser' && amPresenter()) {
    const localPt = raycastLaserPoint(evt);
    if (localPt) {
      state.remoteLaserActive = true;
      state.remoteLaserTarget.copy(localPt);
      state.remoteLaserSwiping = true;
      state.lastLaserRecvMs = performance.now();
      sendWsMessage({
        type: 'LASER_POINT',
        active: true,
        swiping: true,
        point: [localPt.x, localPt.y, localPt.z],
      });
    }
  }
});

dom.canvas.addEventListener('pointermove', (evt) => {
  if (state.mode === 'slice' && state.swiping) {
    const pt = getPointerNormalized(evt);
    state.swipeEndPx = pt;
    dom.swipeLine.setAttribute('x2', String(pt.nx * 100));
    dom.swipeLine.setAttribute('y2', String(pt.ny * 100));
  } else if (state.mode === 'laser' && amPresenter()) {
    const now = performance.now();
    if (now - state.lastLaserSendMs < 40) return;
    const localPt = raycastLaserPoint(evt);
    if (localPt) {
      state.lastLaserSendMs = now;
      state.remoteLaserActive = true;
      state.remoteLaserTarget.copy(localPt);
      state.remoteLaserSwiping = (evt.buttons & 1) !== 0;
      state.lastLaserRecvMs = now;
      sendWsMessage({
        type: 'LASER_POINT',
        active: true,
        swiping: state.remoteLaserSwiping,
        point: [localPt.x, localPt.y, localPt.z],
      });
    }
  }
});

function finishSwipeOrLaser() {
  if (state.mode === 'slice' && state.swiping) {
    state.swiping = false;
    dom.swipeLine.setAttribute('visibility', 'hidden');
    commitWebSwipeSlice(state.swipeStartPx, state.swipeEndPx);
  } else if (state.mode === 'laser' && amPresenter() && state.remoteLaserActive) {
    state.remoteLaserActive = false;
    sendWsMessage({ type: 'LASER_POINT', active: false, swiping: false, point: [0, 0, 0] });
  }
}
window.addEventListener('pointerup', finishSwipeOrLaser);
dom.canvas.addEventListener('pointercancel', finishSwipeOrLaser);

// DOM Wireups
dom.modeOrbit.addEventListener('click', () => setInteractionMode('orbit'));
dom.modeSlice.addEventListener('click', () => setInteractionMode('slice'));
dom.modeLaser.addEventListener('click', () => setInteractionMode('laser'));

dom.followToggleBtn.addEventListener('click', () => {
  state.followTeacher = !state.followTeacher;
  dom.followToggleBtn.textContent = `Follow Teacher: ${state.followTeacher ? 'ON' : 'OFF'}`;
  dom.followToggleBtn.setAttribute('aria-pressed', String(state.followTeacher));
});

dom.resetHeartBtn.addEventListener('click', () => {
  if (!amPresenter()) return;
  resetHeartVisualPieces();
  sendWsMessage({ type: 'RESET_HEART' });
});

dom.bpmSlider.addEventListener('input', () => {
  if (!amPresenter()) return;
  const val = Math.min(220, Math.max(30, Number(dom.bpmSlider.value) || 72));
  state.bpm = val;
  dom.bpmReadout.textContent = String(val);
  sendWsMessage({ type: 'VITALS_SYNC', bpm: val });
});

dom.toggleDrawerBtn.addEventListener('click', () => dom.drawer.classList.toggle('hidden'));
dom.closeDrawerBtn.addEventListener('click', () => dom.drawer.classList.add('hidden'));
dom.reclaimScalpelBtn.addEventListener('click', () => {
  if (state.connected && state.role === 'Teacher') {
    sendWsMessage({ type: 'PASS_SCALPEL', targetClientId: state.clientId });
  }
});

dom.roomPillBtn.addEventListener('click', async () => {
  if (!state.roomCode) return;
  const url = new URL(window.location.href);
  url.searchParams.set('room', state.roomCode);
  try {
    await navigator.clipboard.writeText(url.toString());
    dom.connStatus.textContent = `Copied invite URL for Room ${state.roomCode}`;
  } catch {
    dom.connStatus.textContent = `Share Room Code: ${state.roomCode}`;
  }
});

dom.openLobbyBtn.addEventListener('click', () => dom.lobbyModal.classList.remove('hidden'));
dom.btnJoinRoom.addEventListener('click', () => {
  connectToClassroom({
    relayUrl: dom.inputRelay.value,
    roomCode: dom.inputRoom.value,
    name: dom.inputName.value,
    create: false,
  });
});
dom.btnCreateRoom.addEventListener('click', () => {
  connectToClassroom({
    relayUrl: dom.inputRelay.value,
    roomCode: '',
    name: dom.inputName.value,
    create: true,
  });
});

window.addEventListener('resize', () => {
  camera.aspect = window.innerWidth / window.innerHeight;
  camera.updateProjectionMatrix();
  renderer.setSize(window.innerWidth, window.innerHeight);
});

// =========================================================================
// Main Render Loop (Heartbeat Pulse, Frame-Rate Independent Transform Lerp)
// =========================================================================
let prevTimeMs = performance.now();
function animate(nowMs) {
  requestAnimationFrame(animate);
  const dt = Math.min(0.1, Math.max(0.001, (nowMs - prevTimeMs) * 0.001));
  prevTimeMs = nowMs;

  controls.update();

  // Physiological double-beat pulse (systole + diastole) driven by live BPM
  const omega = (finiteNumber(state.bpm, 72) / 60) * Math.PI * 2;
  state.heartbeatPhase = (state.heartbeatPhase + dt * omega) % (Math.PI * 2);
  const s1 = Math.pow(Math.max(0, Math.sin(state.heartbeatPhase)), 3.5);
  const s2 = Math.pow(Math.max(0, Math.sin(state.heartbeatPhase * 2 - Math.PI * 0.45)), 3.5) * 0.42;
  const pulseAmp = 0.032 * (s1 + s2);
  heartPulseGroup.scale.set(1 + pulseAmp, 1 + pulseAmp * 1.15, 1 + pulseAmp);

  const alpha = 1 - Math.exp(-18 * dt);

  if (state.connected && state.followTeacher && !amPresenter()) {
    controls.enabled = false;
    camera.position.lerp(new THREE.Vector3(0, 0.05, 1.85), alpha);
    controls.target.lerp(new THREE.Vector3(0, 0, 0), alpha);
    heartGroup.quaternion.slerp(state.targetRot, alpha);
    heartGroup.position.lerp(state.targetPos, alpha);
    const curS = heartGroup.scale.x;
    const nextS = curS + (state.targetZoom - curS) * alpha;
    heartGroup.scale.setScalar(nextS);
  } else if (state.mode === 'orbit') {
    controls.enabled = true;
  }

  // Broadcast Presenter camera-relative Heart orientation when Presenter orbits locally
  if (state.connected && amPresenter() && (nowMs - state.lastTransformSendMs) > 50) {
    state.lastTransformSendMs = nowMs;
    const viewQuat = camera.quaternion.clone().invert();
    const zoomEst = Math.min(4.0, Math.max(0.25, 1.85 / Math.max(0.45, camera.position.length())));
    sendWsMessage({
      type: 'HEART_TRANSFORM',
      rotation: [viewQuat.x, viewQuat.y, viewQuat.z, viewQuat.w],
      zoom: Number(zoomEst.toFixed(3)),
      position: [0, 0, 0],
    });
  }

  // Update per-piece separation and world-space Three.js clipping planes
  heartGroup.updateMatrixWorld(true);
  for (const piece of slicePieces) {
    piece.currentOffset.lerp(piece.targetOffset, alpha);
    piece.group.position.copy(piece.currentOffset);
    piece.group.updateMatrixWorld(true);

    if (piece.planes.length > 0 && piece.material && Array.isArray(piece.material.clippingPlanes)) {
      for (let k = 0; k < piece.planes.length; k++) {
        const def = piece.planes[k];
        piece.material.clippingPlanes[k]
          .setFromNormalAndCoplanarPoint(def.n, def.pt)
          .applyMatrix4(piece.group.matrixWorld);
      }
    }
  }

  // Update 3D laser pointer sphere & enforce 0.25s inactivity auto-hide
  if (state.remoteLaserActive && (nowMs - state.lastLaserRecvMs) > LASER_TIMEOUT_SEC * 1000) {
    state.remoteLaserActive = false;
  }
  laserDotMesh.visible = state.remoteLaserActive;
  if (state.remoteLaserActive) {
    laserDotMesh.position.lerp(state.remoteLaserTarget, 1 - Math.exp(-24 * dt));
    laserDotMat.color.setHex(state.remoteLaserSwiping ? 0xffb020 : 0x00f0ff);
  }

  renderer.render(scene, camera);
}

// Bootstrap
(function bootstrap() {
  const detectedRelay = resolveDefaultRelayUrl();
  dom.inputRelay.value = detectedRelay;

  const params = new URLSearchParams(window.location.search);
  const urlRoom = (params.get('room') || '').trim().toUpperCase();
  if (ROOM_CODE_RE.test(urlRoom)) {
    dom.inputRoom.value = urlRoom;
    if (detectedRelay) {
      connectToClassroom({
        relayUrl: detectedRelay,
        roomCode: urlRoom,
        name: params.get('name') || 'Web Student',
        create: false,
      });
    }
  }

  loadHeartAssets().catch((err) => {
    dom.loaderSub.textContent = `Could not load Human Heart.obj (${err?.message || 'error'}).`;
  });

  updateClassroomHud();
  requestAnimationFrame(animate);
})();
