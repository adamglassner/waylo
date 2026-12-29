// RingHawk calling engine. Runs in WebView2 inside the RingHawk app (or in a test page in Chrome).
//
// The app sends:  init, peer-joined, peer-left, signal, chat, status, title, end
// The page sends: ready, signal, state, connected, hangup, chat-send, add-people, voicemail, voicemail-cancel,
//                 devices, device-choice, error, log
//
// Calls connect every device to every other device (mesh). Each pair uses WebRTC "perfect negotiation": either
// side may renegotiate (camera on, screen share), and the "polite" side gives way when both offer at once.
// Audio and video are encrypted by WebRTC (DTLS-SRTP) and go straight between devices, or through TURN if needed.
'use strict';

// ----- Bridge to the app -----
const bridge = (() => {
  if (window.chrome && window.chrome.webview) {
    return {
      send: (m) => window.chrome.webview.postMessage(m),
      on: (f) => window.chrome.webview.addEventListener('message', (e) => f(e.data)),
    };
  }
  // Test harness: the parent page relays messages
  return {
    send: (m) => window.parent.postMessage({ fromCall: true, m }, '*'),
    on: (f) => window.addEventListener('message', (e) => { if (e.data && e.data.toCall) f(e.data.m); }),
  };
})();
const send = (type, fields = {}) => bridge.send({ type, ...fields });
const log = (...a) => { try { send('log', { text: a.map(String).join(' ') }); } catch { /* ignore */ } };

const $ = (id) => document.getElementById(id);
const COLORS = ['#E8833A', '#2BA88A', '#8E6CE0', '#D9566F', '#1A6FD1', '#5A7184', '#B5561A', '#0E7C86'];
const REACTIONS = ['👍', '❤️', '😂', '👏', '🎉', '😮'];

const state = {
  mode: 'call', me: null, call: null, ice: [], prefs: {},
  local: null,          // MediaStream with our mic (and camera)
  screen: null,         // MediaStream while sharing
  muted: false, camOn: false, sharing: false, hand: false, held: false,
  peers: new Map(),     // sessionId → peer
  startedAt: null, ended: false, layout: 'grid', unreadChat: 0,
  audioCtx: null,
  ready: false,         // camera and mic are set up; until then connection messages wait in `queued`
  queued: [],
};

function hash(s) { let h = 0; for (const c of s || '') h = (h * 31 + c.charCodeAt(0)) | 0; return Math.abs(h); }
function colorFor(name) { return COLORS[hash(name) % COLORS.length]; }
function initials(name) {
  const parts = (name || '?').trim().split(/\s+/).filter(Boolean);
  return ((parts[0] || '?')[0] + (parts.length > 1 ? parts[parts.length - 1][0] : (parts[0] || '').slice(1, 2))).toUpperCase();
}
function avatarEl(person, cls = '') {
  const a = document.createElement('div');
  a.className = 'avatar ' + cls;
  if (person.avatar) { a.style.backgroundImage = `url("${person.avatar}")`; }
  else { a.style.background = colorFor(person.username); a.textContent = initials(person.displayName || person.username); }
  return a;
}
function esc(s) { return String(s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c])); }
function fmtTime(sec) { sec = Math.max(0, Math.floor(sec)); const h = Math.floor(sec / 3600), m = Math.floor(sec / 60) % 60, s = sec % 60; return (h ? h + ':' + String(m).padStart(2, '0') : m) + ':' + String(s).padStart(2, '0'); }
function banner(text, ms = 4000) {
  const b = $('banner'); b.textContent = text; b.hidden = false;
  clearTimeout(banner.t); if (ms) banner.t = setTimeout(() => { b.hidden = true; }, ms);
}

// ----- Media -----
function audioConstraints() {
  const noise = state.prefs.noiseSuppression !== false;
  return { deviceId: state.prefs.mic ? { ideal: state.prefs.mic } : undefined, echoCancellation: true, noiseSuppression: noise, autoGainControl: true };
}
function videoConstraints() {
  return { deviceId: state.prefs.camera ? { ideal: state.prefs.camera } : undefined, width: { ideal: 1280 }, height: { ideal: 720 }, frameRate: { ideal: 30 } };
}

async function getLocal(video) {
  const stream = new MediaStream();
  try {
    const a = await navigator.mediaDevices.getUserMedia({ audio: audioConstraints() });
    a.getAudioTracks().forEach((t) => stream.addTrack(t));
  } catch (e) {
    banner("RingHawk can't use your microphone. Check that it's connected and allowed in Windows settings.", 8000);
    send('error', { message: 'microphone: ' + e.name });
  }
  if (video) {
    try {
      const v = await navigator.mediaDevices.getUserMedia({ video: videoConstraints() });
      v.getVideoTracks().forEach((t) => stream.addTrack(t));
    } catch (e) {
      banner("Your camera isn't available, so this call starts with audio only.", 6000);
      send('error', { message: 'camera: ' + e.name });
    }
  }
  return stream;
}

const camTrack = () => state.local && state.local.getVideoTracks()[0];
const micTrack = () => state.local && state.local.getAudioTracks()[0];
const outgoingVideo = () => (state.sharing && state.screen ? state.screen.getVideoTracks()[0] : (state.camOn ? camTrack() : null)) || null;

// ----- Peers -----
function makePeer(info) {
  if (state.peers.has(info.sessionId)) return state.peers.get(info.sessionId);
  const pc = new RTCPeerConnection({ iceServers: state.ice, bundlePolicy: 'max-bundle' });
  const peer = {
    ...info, pc, polite: state.me.sessionId > info.sessionId, makingOffer: false, ignoreOffer: false,
    pendingCandidates: [], stream: new MediaStream(), dc: null, mic: true, cam: false, hand: false, sharing: false, held: false,
    tile: null, connected: false, level: 0, videoSender: null, audioSender: null,
    negotiated: false,  // the first offer/answer is done
  };
  state.peers.set(info.sessionId, peer);

  // Our tracks (audio always; video when the camera or a share is on)
  const a = micTrack();
  if (a) peer.audioSender = pc.addTrack(a, state.local);
  else pc.addTransceiver('audio', { direction: 'recvonly' });
  const v = outgoingVideo();
  if (v) peer.videoSender = pc.addTrack(v, state.local);
  else if (state.call && state.call.video) peer.videoSender = pc.addTransceiver('video', { direction: 'sendrecv' }).sender;

  peer.dc = pc.createDataChannel('rh', { negotiated: true, id: 0 });
  peer.dc.onopen = () => sendState(peer);
  peer.dc.onmessage = (e) => { try { onPeerData(peer, JSON.parse(e.data)); } catch { /* ignore */ } };

  pc.onnegotiationneeded = async () => {
    // The first connection is always offered by the impolite side, so two first offers never cross (Chrome can
    // drop the polite side's ICE candidates when it rolls its offer back). After that, either side renegotiates.
    if (peer.polite && !peer.negotiated) return;
    try {
      peer.makingOffer = true;
      await pc.setLocalDescription();
      send('signal', { to: peer.sessionId, data: { description: pc.localDescription.toJSON() } });
    } catch (e) { log('negotiation failed', e.message); }
    finally { peer.makingOffer = false; }
  };
  pc.onicecandidate = ({ candidate }) => { if (candidate) send('signal', { to: peer.sessionId, data: { candidate: candidate.toJSON() } }); };
  pc.ontrack = ({ track }) => {
    peer.stream.getTracks().filter((t) => t.kind === track.kind).forEach((t) => peer.stream.removeTrack(t));
    peer.stream.addTrack(track);
    const redraw = () => { renderPeer(peer); layout(); };
    track.onunmute = redraw;
    track.onmute = redraw;
    track.onended = redraw;
    if (track.kind === 'audio') watchLevel(peer, peer.stream);
    redraw();
  };
  pc.onsignalingstatechange = () => {
    if (pc.signalingState === 'stable' && pc.remoteDescription && !peer.negotiated) {
      peer.negotiated = true;
      // Watchdog: if nothing connects within 6 s of agreeing, restart ICE (once per stall)
      setTimeout(() => {
        if (pc.signalingState !== 'closed' && ['new', 'checking', 'failed'].includes(pc.connectionState) && !peer.restarted) {
          peer.restarted = true; log('no connection yet, restarting ICE'); pc.restartIce();
        }
      }, 6000);
    }
  };
  pc.onconnectionstatechange = () => {
    const s = pc.connectionState;
    if (s === 'connected' && !peer.connected) {
      peer.connected = true;
      if (!state.startedAt) state.startedAt = Date.now();
      send('connected', { sessionId: peer.sessionId });
    }
    if (s === 'failed') { log('connection failed, restarting ICE'); pc.restartIce(); }
    renderPeer(peer);
    updateHeader();
  };
  renderPeer(peer);
  layout();
  return peer;
}

function onSignal(from, fromUser, data) {
  let peer = state.peers.get(from);
  if (!peer) peer = makePeer({ sessionId: from, username: fromUser, displayName: fromUser });
  // One connection's messages are handled strictly in order, never overlapping
  peer.chain = (peer.chain || Promise.resolve()).then(() => applySignal(peer, data)).catch((e) => log('signal failed', e.message));
  return peer.chain;
}

async function applySignal(peer, data) {
  const pc = peer.pc;
  if (pc.signalingState === 'closed') return;
  if (data.description) {
    const d = data.description;
    const collision = d.type === 'offer' && (peer.makingOffer || pc.signalingState !== 'stable');
    peer.ignoreOffer = !peer.polite && collision;
    if (peer.ignoreOffer) return;
    await pc.setRemoteDescription(d);
    if (d.type === 'offer') {
      await pc.setLocalDescription();
      send('signal', { to: peer.sessionId, data: { description: pc.localDescription.toJSON() } });
    }
    for (const c of peer.pendingCandidates.splice(0)) await pc.addIceCandidate(c).catch(() => {});
  } else if (data.candidate) {
    if (!pc.remoteDescription) { peer.pendingCandidates.push(data.candidate); return; }
    try { await pc.addIceCandidate(data.candidate); }
    catch (e) { if (!peer.ignoreOffer) log('candidate failed', e.message); else peer.pendingCandidates.push(data.candidate); }
  }
}

function removePeer(sessionId) {
  const peer = state.peers.get(sessionId);
  if (!peer) return;
  try { peer.pc.close(); } catch { /* ignore */ }
  if (peer.tile) peer.tile.remove();
  state.peers.delete(sessionId);
  layout();
  updateHeader();
}

function sendData(obj, only) {
  const text = JSON.stringify(obj);
  for (const p of only ? [only] : state.peers.values())
    if (p.dc && p.dc.readyState === 'open') try { p.dc.send(text); } catch { /* ignore */ }
}
function sendState(only) {
  sendData({ t: 'state', mic: !state.muted, cam: state.camOn, hand: state.hand, sharing: state.sharing, held: state.held }, only);
}
function onPeerData(peer, d) {
  if (d.t === 'state') {
    const handBefore = peer.hand;
    Object.assign(peer, { mic: d.mic, cam: d.cam, hand: d.hand, sharing: d.sharing, held: d.held });
    if (d.hand && !handBefore) banner(`${peer.displayName} raised their hand`);
    if (d.held) banner(`${peer.displayName} put the call on hold`, 0);
    else if ($('banner').textContent.includes('on hold')) $('banner').hidden = true;
    renderPeer(peer);
    layout();
  } else if (d.t === 'react' && REACTIONS.includes(d.e)) {
    floatReaction(d.e, peer.displayName);
  }
}

// ----- Tiles -----
function tileFor(person, self) {
  const tile = document.createElement('div');
  tile.className = 'tile' + (self ? ' self' : '');
  tile.innerHTML = `<video playsinline autoplay ${self ? 'muted' : ''}></video><div class="status"></div>
    <div class="badge"></div>
    <div class="name"><svg class="muted-ico" viewBox="0 0 24 24" role="img" aria-label="Muted"><path d="M1 1l22 22"/><path d="M9 9v3a3 3 0 0 0 5.1 2.1M15 9.3V4a3 3 0 0 0-5.9-.6"/><path d="M17 16.9A7 7 0 0 1 5 12v-2m14 0v2c0 .8-.1 1.5-.4 2.2M12 19v4"/></svg><span></span></div>`;
  tile.insertBefore(avatarEl(person), tile.firstChild);
  tile.querySelector('.name span').textContent = self ? 'You' : (person.displayName || person.username);
  $('grid').appendChild(tile);
  return tile;
}

function renderSelf() {
  if (!state.selfTile) state.selfTile = tileFor(state.me, true);
  const t = state.selfTile, video = t.querySelector('video');
  const track = outgoingVideo();
  const want = track ? new MediaStream([track]) : null;
  if (want && (!video.srcObject || video.srcObject.getVideoTracks()[0] !== track)) video.srcObject = want;
  if (!want) video.srcObject = null;
  video.hidden = !want;
  t.classList.toggle('screen', state.sharing);
  t.classList.toggle('mic-off', state.muted);
  t.querySelector('.badge').innerHTML = (state.hand ? '<span class="hand">✋ Hand raised</span>' : '') + (state.held ? '<span>On hold</span>' : '');
  t.querySelector('.status').textContent = state.sharing ? 'Sharing your screen' : '';
  t.querySelector('.status').hidden = !state.sharing;
}

function renderPeer(peer) {
  if (!peer.tile) peer.tile = tileFor(peer, false);
  const t = peer.tile, video = t.querySelector('video');
  if (video.srcObject !== peer.stream) { video.srcObject = peer.stream; video.play().catch(() => {}); }
  if (state.prefs.speaker && video.setSinkId) video.setSinkId(state.prefs.speaker).catch(() => {});
  video.muted = state.held;
  const vt = peer.stream.getVideoTracks()[0];
  const showVideo = !!vt && vt.readyState === 'live' && !vt.muted && (peer.cam || peer.sharing);
  video.style.visibility = showVideo ? 'visible' : 'hidden';
  t.classList.toggle('screen', peer.sharing);
  t.classList.toggle('mic-off', !peer.mic);
  const s = peer.pc.connectionState;
  const status = s === 'connected' ? (peer.sharing ? 'Sharing their screen' : '') : s === 'failed' ? "Can't connect" : s === 'disconnected' ? 'Reconnecting…' : 'Connecting…';
  t.querySelector('.status').textContent = status;
  t.querySelector('.status').hidden = !status;
  t.querySelector('.badge').innerHTML = (peer.hand ? '<span class="hand">✋</span>' : '') + (peer.held ? '<span>On hold</span>' : '');
}

function layout() {
  const peers = [...state.peers.values()];
  const anyVideo = state.camOn || state.sharing || peers.some((p) => (p.cam || p.sharing) && p.stream.getVideoTracks().some((t) => t.readyState === 'live'));
  const voiceOnly = state.mode === 'call' && !anyVideo && peers.length <= 1;
  document.body.classList.toggle('voice-only', voiceOnly);
  const grid = $('grid');
  // One other person on video: they fill the screen and you're a small window in the corner
  const mini = peers.length === 1 && state.layout === 'grid';
  if (state.selfTile) state.selfTile.classList.toggle('mini', mini);
  grid.dataset.n = String(mini ? 1 : peers.length + 1);
  grid.classList.toggle('speaker', state.layout === 'speaker');
  if (voiceOnly) {
    const other = peers[0] || state.callee || state.me;
    const va = $('voiceAvatar');
    const fresh = avatarEl(other, 'xl'); fresh.id = 'voiceAvatar';
    va.replaceWith(fresh);
    $('voiceName').textContent = other.displayName || other.username;
  }
  $('peopleCount').textContent = String(peers.length + 1);
  renderPeople();
}

function renderPeople() {
  const list = $('peopleList');
  const rows = [{ ...state.me, self: true, mic: !state.muted, hand: state.hand }, ...state.peers.values()];
  list.innerHTML = '';
  for (const p of rows) {
    const row = document.createElement('div');
    row.className = 'person';
    row.appendChild(avatarEl(p, 'sm'));
    const name = document.createElement('div');
    name.className = 'grow';
    name.textContent = p.self ? `${p.displayName || p.username} (you)` : (p.displayName || p.username);
    row.appendChild(name);
    if (p.hand) row.insertAdjacentHTML('beforeend', '<span title="Hand raised">✋</span>');
    if (!p.mic) row.insertAdjacentHTML('beforeend', '<svg viewBox="0 0 24 24" role="img" aria-label="Muted"><path d="M1 1l22 22"/><path d="M9 9v3a3 3 0 0 0 5.1 2.1M15 9.3V4a3 3 0 0 0-5.9-.6"/></svg>');
    list.appendChild(row);
  }
}

// ----- Talking indicator and connection quality -----
function ctx() {
  if (!state.audioCtx) state.audioCtx = new (window.AudioContext || window.webkitAudioContext)();
  return state.audioCtx;
}
function watchLevel(target, stream) {
  try {
    const src = ctx().createMediaStreamSource(stream);
    const an = ctx().createAnalyser();
    an.fftSize = 512;
    src.connect(an);
    target.analyser = an;
  } catch { /* no audio */ }
}
function level(an) {
  if (!an) return 0;
  const buf = new Uint8Array(an.fftSize);
  an.getByteTimeDomainData(buf);
  let sum = 0;
  for (const v of buf) { const x = (v - 128) / 128; sum += x * x; }
  return Math.sqrt(sum / buf.length);
}
setInterval(() => {
  if (state.mode !== 'call') return;
  let loudest = null, max = 0.02;
  for (const p of state.peers.values()) {
    p.level = p.mic ? level(p.analyser) : 0;
    if (p.level > max) { max = p.level; loudest = p; }
  }
  const mine = state.muted ? 0 : level(state.selfAnalyser);
  for (const p of state.peers.values()) if (p.tile) p.tile.classList.toggle('speaking', p === loudest);
  if (state.selfTile) state.selfTile.classList.toggle('speaking', mine > Math.max(max, 0.03));
  if (state.layout === 'speaker' && loudest) {
    for (const p of state.peers.values()) if (p.tile) p.tile.classList.toggle('speaking-main', p === loudest);
  }
  document.querySelector('.rings')?.classList.toggle('talking', (loudest && loudest.level > 0.03) || mine > 0.04);
}, 200);

setInterval(async () => {
  if (state.mode !== 'call' || state.peers.size === 0) return;
  let worst = 4, any = false;
  for (const p of state.peers.values()) {
    if (p.pc.connectionState !== 'connected') continue;
    any = true;
    try {
      const stats = await p.pc.getStats();
      let rtt = 0, lost = 0, got = 0;
      stats.forEach((s) => {
        if (s.type === 'candidate-pair' && s.nominated && s.currentRoundTripTime) rtt = s.currentRoundTripTime;
        if (s.type === 'inbound-rtp' && !s.isRemote) { lost += s.packetsLost || 0; got += s.packetsReceived || 0; }
      });
      const loss = got ? lost / (lost + got) : 0;
      const q = rtt > 0.4 || loss > 0.08 ? 1 : rtt > 0.25 || loss > 0.04 ? 2 : rtt > 0.12 || loss > 0.015 ? 3 : 4;
      worst = Math.min(worst, q);
    } catch { /* ignore */ }
  }
  const el = $('quality');
  el.dataset.q = any ? String(worst) : '0';
  $('qualityText').textContent = !any ? 'Connecting' : ['', 'Poor connection', 'Fair connection', 'Good connection', 'Excellent connection'][worst];
}, 2000);

function updateHeader() {
  const n = state.peers.size;
  const connected = [...state.peers.values()].some((p) => p.connected);
  let sub;
  if (state.ended) sub = 'Call ended';
  else if (connected && state.startedAt) sub = `${n + 1} ${n + 1 === 1 ? 'person' : 'people'} · ${fmtTime((Date.now() - state.startedAt) / 1000)}`;
  else sub = state.statusText || (n ? 'Connecting…' : 'Calling…');
  $('callSub').textContent = sub;
  $('voiceTime').textContent = connected && state.startedAt ? fmtTime((Date.now() - state.startedAt) / 1000) : (state.statusText || 'Calling…');
}
setInterval(updateHeader, 1000);

// ----- Controls -----
function setButtons() {
  $('micBtn').classList.toggle('is-off', state.muted);
  $('micBtn').setAttribute('aria-label', state.muted ? 'Unmute' : 'Mute');
  $('camBtn').classList.toggle('is-off', !state.camOn);
  $('camBtn').setAttribute('aria-label', state.camOn ? 'Turn camera off' : 'Turn camera on');
  $('shareBtn').classList.toggle('active', state.sharing);
  $('shareBtn').setAttribute('aria-label', state.sharing ? 'Stop sharing' : 'Share screen');
  $('handBtn').classList.toggle('active', state.hand);
  $('holdBtn').classList.toggle('active', state.held);
  $('holdBtn').setAttribute('aria-label', state.held ? 'Resume' : 'Hold');
  send('state', { muted: state.muted, camOn: state.camOn, sharing: state.sharing, held: state.held, hand: state.hand });
}

function toggleMute() {
  state.muted = !state.muted;
  const t = micTrack(); if (t) t.enabled = !state.muted && !state.held;
  renderSelf(); sendState(); setButtons(); renderPeople();
}

/** Puts a video track on every connection: replaces the one being sent, or adds it (which renegotiates). */
function sendVideo(track) {
  for (const p of state.peers.values()) {
    if (p.videoSender) p.videoSender.replaceTrack(track).catch((e) => log('replaceTrack', e.message));
    else if (track) p.videoSender = p.pc.addTrack(track, state.local);
  }
}

async function toggleCamera() {
  if (state.camOn) {
    state.camOn = false;
    const t = camTrack();
    if (t) { state.local.removeTrack(t); t.stop(); }   // turns the camera light off
    if (!state.sharing) sendVideo(null);
  } else {
    try {
      const v = await navigator.mediaDevices.getUserMedia({ video: videoConstraints() });
      const t = v.getVideoTracks()[0];
      state.local.addTrack(t);
      state.camOn = true;
      if (!state.sharing) sendVideo(t);
    } catch (e) {
      banner("Your camera isn't available. Check that it's connected and not in use by another app.");
      return;
    }
  }
  renderSelf(); sendState(); setButtons(); layout();
}

async function toggleShare() {
  if (state.sharing) return stopShare();
  try {
    state.screen = await navigator.mediaDevices.getDisplayMedia({ video: { frameRate: { ideal: 15 } }, audio: false });
  } catch { return; }   // they closed the picker
  const t = state.screen.getVideoTracks()[0];
  try { t.contentHint = 'detail'; } catch { /* ignore */ }
  t.onended = () => stopShare();
  state.sharing = true;
  sendVideo(t);
  renderSelf(); sendState(); setButtons(); layout();
}
function stopShare() {
  if (!state.sharing) return;
  state.sharing = false;
  if (state.screen) state.screen.getTracks().forEach((t) => t.stop());
  state.screen = null;
  sendVideo(state.camOn ? camTrack() : null);
  renderSelf(); sendState(); setButtons(); layout();
}

function toggleHold() {
  state.held = !state.held;
  state.local?.getTracks().forEach((t) => { t.enabled = !state.held && !(t.kind === 'audio' && state.muted); });
  for (const p of state.peers.values()) renderPeer(p);
  banner(state.held ? "The call is on hold. They can't hear or see you." : 'The call is back on.', state.held ? 0 : 3000);
  renderSelf(); sendState(); setButtons();
}

function toggleHand() {
  state.hand = !state.hand;
  renderSelf(); sendState(); setButtons(); renderPeople();
}

function floatReaction(e, who) {
  const f = document.createElement('div');
  f.className = 'float';
  f.style.left = (20 + Math.random() * 60) + '%';
  f.innerHTML = `${e}<small>${esc(who)}</small>`;
  $('reactions').appendChild(f);
  setTimeout(() => f.remove(), 2700);
}
function react(e) {
  floatReaction(e, 'You');
  sendData({ t: 'react', e });
  $('reactMenu').hidden = true;
}

function hangup() {
  if (state.ended) return;
  cleanup();
  send('hangup');
}
function cleanup() {
  state.ended = true;
  for (const id of [...state.peers.keys()]) removePeer(id);
  state.local?.getTracks().forEach((t) => t.stop());
  state.screen?.getTracks().forEach((t) => t.stop());
  updateHeader();
}

// ----- Side panel (chat and people) -----
function toggleSide(show) {
  const side = $('side');
  side.hidden = show === undefined ? !side.hidden : !show;
  $('chatBtn').classList.toggle('on', !side.hidden);
  if (!side.hidden) { state.unreadChat = 0; $('chatDot').hidden = true; $('chatInput').focus(); }
}
function showTab(name) {
  document.querySelectorAll('.tab').forEach((t) => t.classList.toggle('on', t.dataset.tab === name));
  document.querySelectorAll('[data-body]').forEach((b) => { b.hidden = b.dataset.body !== name; });
}
function addChat(m) {
  const div = document.createElement('div');
  div.className = 'msg' + (m.mine ? ' mine' : '');
  const when = new Date(m.at || Date.now()).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
  div.innerHTML = `<div class="who">${m.mine ? 'You' : `<b>${esc(m.displayName || m.from)}</b>`} · ${esc(when)}</div><div class="text"></div>`;
  div.querySelector('.text').textContent = m.text;
  $('chatList').appendChild(div);
  $('chatList').scrollTop = 1e9;
  if ($('side').hidden && !m.mine) { state.unreadChat++; $('chatDot').hidden = false; }
}

// ----- Devices -----
async function listDevices() {
  try {
    const all = await navigator.mediaDevices.enumerateDevices();
    const pick = (kind) => all.filter((d) => d.kind === kind).map((d, i) => ({ id: d.deviceId, label: d.label || `${kind === 'audioinput' ? 'Microphone' : kind === 'videoinput' ? 'Camera' : 'Speakers'} ${i + 1}` }));
    return { mics: pick('audioinput'), cameras: pick('videoinput'), speakers: pick('audiooutput') };
  } catch { return { mics: [], cameras: [], speakers: [] }; }
}
function fill(select, list, current) {
  select.innerHTML = '';
  for (const d of list) {
    const o = document.createElement('option');
    o.value = d.id; o.textContent = d.label;
    if (d.id === current) o.selected = true;
    select.appendChild(o);
  }
  if (!list.length) select.innerHTML = '<option value="">None found</option>';
}
async function refreshDeviceMenus() {
  const d = await listDevices();
  fill($('selMic'), d.mics, state.prefs.mic || micTrack()?.getSettings().deviceId);
  fill($('selCam'), d.cameras, state.prefs.camera || camTrack()?.getSettings().deviceId);
  fill($('selSpk'), d.speakers, state.prefs.speaker);
  send('devices', d);
}
async function switchMic(id) {
  state.prefs.mic = id;
  try {
    const s = await navigator.mediaDevices.getUserMedia({ audio: audioConstraints() });
    const t = s.getAudioTracks()[0];
    const old = micTrack();
    if (old) { state.local.removeTrack(old); old.stop(); }
    t.enabled = !state.muted && !state.held;
    state.local.addTrack(t);
    for (const p of state.peers.values()) if (p.audioSender) p.audioSender.replaceTrack(t);
    watchLevel(state, new MediaStream([t])); state.selfAnalyser = state.analyser;
  } catch { banner("That microphone isn't available."); }
  send('device-choice', { ...state.prefs });
}
async function switchCamera(id) {
  state.prefs.camera = id;
  if (state.camOn) {
    try {
      const s = await navigator.mediaDevices.getUserMedia({ video: videoConstraints() });
      const t = s.getVideoTracks()[0];
      const old = camTrack();
      if (old) { state.local.removeTrack(old); old.stop(); }
      state.local.addTrack(t);
      if (!state.sharing) sendVideo(t);
      renderSelf();
    } catch { banner("That camera isn't available."); }
  }
  send('device-choice', { ...state.prefs });
}
function switchSpeaker(id) {
  state.prefs.speaker = id;
  for (const p of state.peers.values()) renderPeer(p);
  send('device-choice', { ...state.prefs });
}

// ----- Voicemail mode -----
const vm = { recorder: null, chunks: [], blob: null, started: 0, timer: null, stream: null, seconds: 0 };
async function startVoicemailMode(msg) {
  document.body.classList.add('mode-voicemail');
  $('grid').hidden = true; $('voicemail').hidden = false;
  state.statusText = 'Voicemail'; $('callSub').textContent = 'Voicemail';
  const who = msg.callee || { username: '?', displayName: '?' };
  const a = avatarEl(who, 'xl'); a.id = 'vmAvatar'; $('vmAvatar').replaceWith(a);
  $('vmTitle').textContent = `Leave ${who.displayName || who.username} a voicemail`;
  if (msg.reason) $('vmHint').textContent = msg.reason;
  $('vmVideo').checked = !!msg.video;
}
async function vmRecord() {
  vm.chunks = []; vm.blob = null;
  const withVideo = $('vmVideo').checked;
  try {
    vm.stream = await navigator.mediaDevices.getUserMedia({ audio: audioConstraints(), video: withVideo ? videoConstraints() : false });
  } catch {
    banner("RingHawk can't use your microphone right now.");
    return;
  }
  const preview = $('vmPreview');
  preview.hidden = !withVideo; $('vmPlayback').hidden = true;
  if (withVideo) { preview.srcObject = vm.stream; preview.muted = true; preview.play().catch(() => {}); }
  watchLevel(vm, vm.stream);
  const type = withVideo ? ['video/webm;codecs=vp8,opus', 'video/webm'].find((t) => MediaRecorder.isTypeSupported(t)) : ['audio/webm;codecs=opus', 'audio/webm'].find((t) => MediaRecorder.isTypeSupported(t));
  vm.recorder = new MediaRecorder(vm.stream, type ? { mimeType: type, audioBitsPerSecond: 48000, videoBitsPerSecond: 900000 } : undefined);
  vm.recorder.ondataavailable = (e) => { if (e.data.size) vm.chunks.push(e.data); };
  vm.recorder.onstop = () => {
    vm.blob = new Blob(vm.chunks, { type: vm.recorder.mimeType || type || 'audio/webm' });
    vm.stream.getTracks().forEach((t) => t.stop());
    clearInterval(vm.timer);
    const url = URL.createObjectURL(vm.blob);
    if (withVideo) { preview.srcObject = null; preview.src = url; preview.muted = false; preview.controls = true; }
    else { const p = $('vmPlayback'); p.src = url; p.hidden = false; }
    $('vmStop').hidden = true; $('vmRedo').hidden = false; $('vmSend').hidden = false; $('vmLevel').style.width = '0';
  };
  vm.recorder.start(1000);
  vm.started = Date.now();
  vm.timer = setInterval(() => {
    vm.seconds = (Date.now() - vm.started) / 1000;
    $('vmTime').textContent = fmtTime(vm.seconds) + ' / 2:00';
    $('vmLevel').style.width = Math.min(100, level(vm.analyser) * 400) + '%';
    if (vm.seconds >= 120) vmStop();
  }, 100);
  $('vmRecord').hidden = true; $('vmStop').hidden = false; $('vmRedo').hidden = true; $('vmSend').hidden = true; $('vmVideo').disabled = true;
}
function vmStop() { if (vm.recorder && vm.recorder.state === 'recording') vm.recorder.stop(); }
async function vmSend() {
  if (!vm.blob) return;
  $('vmSend').disabled = true; $('vmSend').textContent = 'Sending…';
  const buf = new Uint8Array(await vm.blob.arrayBuffer());
  let bin = '';
  for (let i = 0; i < buf.length; i += 0x8000) bin += String.fromCharCode.apply(null, buf.subarray(i, i + 0x8000));
  send('voicemail', { data: btoa(bin), mime: vm.blob.type.split(';')[0], seconds: Math.round(vm.seconds), video: $('vmVideo').checked });
}

// ----- Device test mode (Settings → Audio and video) -----
const dev = { stream: null, tone: null };
async function startDevicesMode(msg) {
  document.body.classList.add('mode-devices');
  $('grid').hidden = true; $('devices').hidden = false;
  $('devNoise').checked = state.prefs.noiseSuppression !== false;
  await devRestart();
  const d = await listDevices();
  fill($('devCamera'), d.cameras, state.prefs.camera || dev.stream?.getVideoTracks()[0]?.getSettings().deviceId);
  fill($('devMic'), d.mics, state.prefs.mic || dev.stream?.getAudioTracks()[0]?.getSettings().deviceId);
  fill($('devSpeaker'), d.speakers, state.prefs.speaker);
  send('devices', d);
  setInterval(() => { $('devLevel').style.width = Math.min(100, level(dev.analyser) * 400) + '%'; }, 100);
}
async function devRestart() {
  dev.stream?.getTracks().forEach((t) => t.stop());
  dev.stream = new MediaStream();
  try { (await navigator.mediaDevices.getUserMedia({ audio: audioConstraints() })).getTracks().forEach((t) => dev.stream.addTrack(t)); } catch { /* none */ }
  try { (await navigator.mediaDevices.getUserMedia({ video: videoConstraints() })).getTracks().forEach((t) => dev.stream.addTrack(t)); } catch { /* none */ }
  const hasVideo = dev.stream.getVideoTracks().length > 0;
  $('devPreview').hidden = !hasVideo; $('devOff').hidden = hasVideo;
  $('devPreview').srcObject = hasVideo ? new MediaStream(dev.stream.getVideoTracks()) : null;
  if (dev.stream.getAudioTracks().length) watchLevel(dev, new MediaStream(dev.stream.getAudioTracks()));
}
async function devTone() {
  const c = ctx();
  const osc = c.createOscillator(), gain = c.createGain(), dest = c.createMediaStreamDestination();
  osc.type = 'sine';
  gain.gain.setValueAtTime(0.0001, c.currentTime);
  // The first notes of the RingHawk ringtone: G5, C6
  osc.frequency.setValueAtTime(784, c.currentTime);
  osc.frequency.setValueAtTime(1047, c.currentTime + 0.22);
  gain.gain.exponentialRampToValueAtTime(0.3, c.currentTime + 0.02);
  gain.gain.exponentialRampToValueAtTime(0.0001, c.currentTime + 0.9);
  osc.connect(gain).connect(dest);
  const el = new Audio();
  el.srcObject = dest.stream;
  if (state.prefs.speaker && el.setSinkId) await el.setSinkId(state.prefs.speaker).catch(() => {});
  el.play().catch(() => {});
  osc.start(); osc.stop(c.currentTime + 1);
}

// ----- Messages from the app -----
bridge.on(async (msg) => {
  if (!msg || !msg.type) return;
  switch (msg.type) {
    case 'init': return init(msg);
    case 'peer-joined': case 'peer-left': case 'signal':
      // Connections start only once our own camera and mic are ready, so our tracks are in the first offer/answer
      if (!state.ready) { state.queued.push(msg); return; }
      return handlePeerMessage(msg);
    case 'chat': return addChat(msg);
    case 'status': state.statusText = msg.text; updateHeader(); return;
    case 'title': $('callTitle').textContent = msg.title; document.title = msg.title; return;
    case 'banner': return banner(msg.text, msg.ms ?? 5000);
    case 'end': cleanup(); return;
    case 'toggle': ({ mute: toggleMute, camera: toggleCamera, hold: toggleHold, share: toggleShare })[msg.what]?.(); return;
    case 'voicemail-sent': $('vmSend').textContent = 'Sent'; return;
  }
});

async function handlePeerMessage(msg) {
  if (state.mode !== 'call' || state.ended) return;
  if (msg.type === 'peer-joined') { if (msg.peer.sessionId !== state.me.sessionId) makePeer(msg.peer); }
  else if (msg.type === 'peer-left') removePeer(msg.sessionId);
  else if (msg.type === 'signal') await onSignal(msg.from, msg.fromUser, msg.data);
}

async function init(msg) {
  state.mode = msg.mode || 'call';
  state.me = msg.me;
  state.prefs = msg.prefs || {};
  state.ice = msg.ice || [];
  state.call = msg.call || null;
  state.callee = msg.callee || null;
  $('callTitle').textContent = msg.title || 'Call';
  document.title = msg.title || 'RingHawk call';
  document.body.classList.remove('loading');

  if (state.mode === 'voicemail') return startVoicemailMode(msg);
  if (state.mode === 'devices') return startDevicesMode(msg);

  state.local = await getLocal(!!(msg.call && msg.call.video) && !msg.startCameraOff);
  state.camOn = !!camTrack();
  state.muted = !!msg.startMuted;
  const m = micTrack(); if (m) m.enabled = !state.muted;
  if (m) { watchLevel(state, new MediaStream([m])); state.selfAnalyser = state.analyser; }
  renderSelf();
  for (const p of msg.peers || []) if (p.sessionId !== state.me.sessionId) makePeer(p);
  state.ready = true;
  for (const q of state.queued.splice(0)) await handlePeerMessage(q);
  layout(); setButtons(); updateHeader();
  refreshDeviceMenus();
  navigator.mediaDevices.addEventListener?.('devicechange', refreshDeviceMenus);
}

// ----- Wire up the buttons -----
$('micBtn').onclick = toggleMute;
$('camBtn').onclick = toggleCamera;
$('shareBtn').onclick = toggleShare;
$('handBtn').onclick = toggleHand;
$('holdBtn').onclick = toggleHold;
$('hangupBtn').onclick = hangup;
$('chatBtn').onclick = () => toggleSide();
$('closeSide').onclick = () => toggleSide(false);
$('layoutBtn').onclick = () => { state.layout = state.layout === 'grid' ? 'speaker' : 'grid'; layout(); };
document.querySelectorAll('.tab').forEach((t) => { t.onclick = () => showTab(t.dataset.tab); });
$('chatForm').onsubmit = (e) => {
  e.preventDefault();
  const text = $('chatInput').value.trim();
  if (!text) return;
  $('chatInput').value = '';
  send('chat-send', { text });
};
const menu = (btn, pop) => {
  $(btn).onclick = (e) => { e.stopPropagation(); const p = $(pop); const open = p.hidden; document.querySelectorAll('.popup').forEach((x) => { x.hidden = true; }); p.hidden = !open; };
};
menu('reactBtn', 'reactMenu');
menu('moreBtn', 'moreMenu');
document.addEventListener('click', (e) => { if (!e.target.closest('.popup')) document.querySelectorAll('.popup').forEach((x) => { x.hidden = true; }); });
$('reactMenu').innerHTML = REACTIONS.map((r) => `<button type="button" class="react" aria-label="React with ${r}">${r}</button>`).join('');
$('reactMenu').querySelectorAll('button').forEach((b) => { b.onclick = () => react(b.textContent); });
$('selMic').onchange = (e) => switchMic(e.target.value);
$('selCam').onchange = (e) => switchCamera(e.target.value);
$('selSpk').onchange = (e) => switchSpeaker(e.target.value);
$('addPeopleBtn').onclick = () => { $('moreMenu').hidden = true; send('add-people'); };
$('vmRecord').onclick = vmRecord;
$('vmStop').onclick = vmStop;
$('vmRedo').onclick = vmRecord;
$('vmSend').onclick = vmSend;
$('vmCancel').onclick = () => { vmStop(); send('voicemail-cancel'); };
$('devCamera').onchange = async (e) => { state.prefs.camera = e.target.value; await devRestart(); send('device-choice', { ...state.prefs }); };
$('devMic').onchange = async (e) => { state.prefs.mic = e.target.value; await devRestart(); send('device-choice', { ...state.prefs }); };
$('devSpeaker').onchange = (e) => { state.prefs.speaker = e.target.value; send('device-choice', { ...state.prefs }); };
$('devNoise').onchange = async (e) => { state.prefs.noiseSuppression = e.target.checked; await devRestart(); send('device-choice', { ...state.prefs }); };
$('devTone').onclick = devTone;
document.addEventListener('keydown', (e) => {
  if (state.mode !== 'call' || !e.ctrlKey) return;
  if (e.key === 'm' || e.key === 'M') { e.preventDefault(); toggleMute(); }
  if (e.key === 'e' || e.key === 'E') { e.preventDefault(); toggleCamera(); }
});
window.addEventListener('beforeunload', () => cleanup());

send('ready');
// Exposed for the automated test page
window.__rh = state;
