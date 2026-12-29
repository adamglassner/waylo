// Tests RingHawk's calling engine (src/RingHawk.Desktop/Web/call.js) in real Chrome with a fake camera and mic:
// two-person video calls, voice calls, three-person group calls, camera/mute/hold/hand/reactions, in-call chat,
// hanging up, voicemail recording and the device test page. Saves screenshots to tools/call-test/out/.
//
//   node tools/call-test/run-call-test.mjs [path-to-chrome]
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';

const require = createRequire(import.meta.url);
let playwright;
for (const p of ['playwright', '/opt/npm-tools/node_modules/playwright', '/opt/npm-tools/node_modules/playwright-core'])
  try { playwright = require(p); break; } catch { /* next */ }
if (!playwright) throw new Error('Install playwright: npm i playwright');

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const out = path.join(root, 'tools/call-test/out');
fs.mkdirSync(out, { recursive: true });
const types = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.png': 'image/png' };
const server = http.createServer((req, res) => {
  const file = path.join(root, decodeURIComponent(new URL(req.url, 'http://x').pathname));
  if (!file.startsWith(root) || !fs.existsSync(file) || fs.statSync(file).isDirectory()) { res.writeHead(404); res.end(); return; }
  res.writeHead(200, { 'Content-Type': types[path.extname(file)] || 'application/octet-stream' });
  fs.createReadStream(file).pipe(res);
}).listen(0);
const base = `http://localhost:${server.address().port}`;

const browser = await playwright.chromium.launch({
  executablePath: process.argv[2] || '/usr/bin/google-chrome',
  args: ['--use-fake-ui-for-media-stream', '--use-fake-device-for-media-stream', '--autoplay-policy=no-user-gesture-required',
    '--auto-select-desktop-capture-source=Entire screen', '--enable-usermedia-screen-capturing'],
});
let failures = 0;
const ok = (name) => console.log('  ✓ ' + name);
const fail = (name, e) => { failures++; console.log('  ✗ ' + name + ': ' + (e?.message || e)); };
async function check(name, fn) { try { await fn(); ok(name); } catch (e) { fail(name, e); } }
async function until(fn, ms = 15000, what = 'condition') {
  const end = Date.now() + ms;
  let last;
  while (Date.now() < end) { try { last = await fn(); if (last) return last; } catch (e) { last = e; } await new Promise((r) => setTimeout(r, 200)); }
  throw new Error('timed out waiting for ' + what + (last instanceof Error ? ` (${last.message})` : ''));
}

async function open(people, video, mode = 'call') {
  const context = await browser.newContext({ viewport: { width: 1400, height: 820 }, permissions: ['camera', 'microphone'] });
  const page = await context.newPage();
  const errors = [];
  page.on('pageerror', (e) => errors.push(e.message));
  page.on('console', (m) => { if (m.type() === 'error') errors.push(m.text()); });
  await page.goto(`${base}/tools/call-test/harness.html?people=${people}&video=${video ? 1 : 0}&mode=${mode}`);
  await until(async () => page.frames().length === people + 1, 10000, 'frames');
  const frames = () => page.frames().slice(1);
  return { page, context, frames, errors };
}

// Each person has a working connection to everyone else, and remote video is actually playing
async function allConnected(frames, people, wantVideo) {
  await until(async () => {
    for (const f of frames()) {
      const r = await f.evaluate(() => {
        const s = window.__rh; if (!s || !s.me) return false;
        const peers = [...s.peers.values()];
        return { n: peers.length, connected: peers.filter((p) => p.pc.connectionState === 'connected').length,
          video: peers.filter((p) => p.tile && p.tile.querySelector('video').videoWidth > 0).length };
      });
      if (!r || r.n !== people - 1 || r.connected !== people - 1) return false;
      if (wantVideo && r.video !== people - 1) return false;
    }
    return true;
  }, 25000, `${people} people connected`);
}

console.log('Two-person video call');
{
  const { page, context, frames, errors } = await open(2, true);
  await check('both connect with video', () => allConnected(frames, 2, true));
  const [a, b] = frames();
  await check('remote audio is flowing', () => until(() => b.evaluate(async () => {
    const p = [...window.__rh.peers.values()][0]; let got = 0;
    (await p.pc.getStats()).forEach((s) => { if (s.type === 'inbound-rtp' && s.kind === 'audio') got = s.bytesReceived; });
    return got > 1000;
  }), 10000, 'audio bytes'));
  await page.waitForTimeout(800);
  await page.screenshot({ path: path.join(out, 'video-call.png') });

  await check('mute shows on the other side', async () => {
    await a.click('#micBtn');
    await until(() => b.evaluate(() => [...window.__rh.peers.values()][0].tile.classList.contains('mic-off')), 5000, 'mic-off');
    await a.click('#micBtn');
    await until(() => b.evaluate(() => !([...window.__rh.peers.values()][0].tile.classList.contains('mic-off'))), 5000, 'mic-on');
  });
  await check('camera off and on again', async () => {
    await a.click('#camBtn');
    await until(() => b.evaluate(() => [...window.__rh.peers.values()][0].cam === false), 5000, 'cam off');
    await until(() => a.evaluate(() => !window.__rh.local.getVideoTracks().length), 5000, 'camera released');
    await a.click('#camBtn');
    await until(() => b.evaluate(() => { const p = [...window.__rh.peers.values()][0]; return p.cam && p.tile.querySelector('video').videoWidth > 0; }), 8000, 'cam back');
  });
  await check('raise hand and reactions reach the other side', async () => {
    await a.click('#handBtn');
    await until(() => b.evaluate(() => [...window.__rh.peers.values()][0].hand === true), 5000, 'hand');
    await a.click('#reactBtn');
    await a.click('#reactMenu button >> nth=0');
    await until(() => b.evaluate(() => document.querySelectorAll('.float').length > 0), 3000, 'reaction');
  });
  await check('hold mutes both ways and shows a banner', async () => {
    await b.click('#holdBtn');
    await until(() => a.evaluate(() => [...window.__rh.peers.values()][0].held === true), 5000, 'held');
    await until(() => b.evaluate(() => window.__rh.local.getTracks().every((t) => !t.enabled)), 3000, 'tracks disabled');
    await b.click('#holdBtn');
    await until(() => a.evaluate(() => [...window.__rh.peers.values()][0].held === false), 5000, 'resumed');
  });
  await check('in-call chat', async () => {
    await a.click('#chatBtn');
    await a.fill('#chatInput', 'Can you hear me?');
    await a.press('#chatInput', 'Enter');
    await until(() => b.evaluate(() => document.querySelector('#chatList .msg .text')?.textContent === 'Can you hear me?'), 3000, 'chat');
    await until(() => b.evaluate(() => !document.getElementById('chatDot').hidden), 3000, 'unread dot');
  });
  await check('screen sharing replaces the camera', async () => {
    const shared = await a.evaluate(async () => { document.getElementById('shareBtn').click(); await new Promise((r) => setTimeout(r, 1500)); return window.__rh.sharing; });
    if (!shared) throw new Error('getDisplayMedia not available in this browser');
    await until(() => b.evaluate(() => [...window.__rh.peers.values()][0].sharing === true), 5000, 'sharing');
    await page.screenshot({ path: path.join(out, 'screen-share.png') });
    await a.click('#shareBtn');
    await until(() => b.evaluate(() => [...window.__rh.peers.values()][0].sharing === false), 5000, 'stopped');
  });
  await check('device menus are filled', async () => {
    const n = await a.evaluate(() => document.querySelectorAll('#selMic option, #selCam option').length);
    if (n < 2) throw new Error('only ' + n + ' devices');
  });
  await check('hanging up tells the app and closes the connection', async () => {
    await b.click('#hangupBtn');
    await until(() => page.evaluate(() => window.received.some((m) => m.type === 'hangup' && m.from === 1)), 3000, 'hangup');
    await until(() => a.evaluate(() => window.__rh.peers.size === 0), 5000, 'peer removed');
  });
  await check('no script errors', () => { if (errors.length) throw new Error(errors.join(' | ')); return true; });
  await context.close();
}

console.log('Voice call');
{
  const { page, context, frames, errors } = await open(2, false);
  await check('connects audio only and shows the voice layout', async () => {
    await allConnected(frames, 2, false);
    await until(() => frames()[0].evaluate(() => document.body.classList.contains('voice-only')), 5000, 'voice layout');
    const tracks = await frames()[0].evaluate(() => window.__rh.local.getVideoTracks().length);
    if (tracks) throw new Error('camera was turned on');
  });
  await check('turning the camera on upgrades to video (renegotiates)', async () => {
    await frames()[0].click('#camBtn');
    await until(() => frames()[1].evaluate(() => { const p = [...window.__rh.peers.values()][0]; return p.cam && p.tile.querySelector('video').videoWidth > 0; }), 10000, 'video arrives');
    await until(() => frames()[1].evaluate(() => !document.body.classList.contains('voice-only')), 3000, 'grid layout');
  });
  await page.screenshot({ path: path.join(out, 'voice-call.png') });
  await check('no script errors', () => { if (errors.length) throw new Error(errors.join(' | ')); return true; });
  await context.close();
}

console.log('Group call (3 people)');
{
  const { page, context, frames, errors } = await open(3, true);
  await check('everyone connects to everyone', () => allConnected(frames, 3, true));
  await page.waitForTimeout(800);
  await page.screenshot({ path: path.join(out, 'group-call.png') });
  await check('someone leaving keeps the others connected', async () => {
    await frames()[2].click('#hangupBtn');
    await until(async () => (await frames()[0].evaluate(() => window.__rh.peers.size)) === 1 && (await frames()[1].evaluate(() => window.__rh.peers.size)) === 1, 5000, 'left');
    const still = await frames()[0].evaluate(() => [...window.__rh.peers.values()][0].pc.connectionState);
    if (still !== 'connected') throw new Error(still);
  });
  await check('no script errors', () => { if (errors.length) throw new Error(errors.join(' | ')); return true; });
  await context.close();
}

console.log('Voicemail');
{
  const { page, context, frames, errors } = await open(1, false, 'voicemail');
  const f = frames()[0];
  await check('records, plays back and sends a clip', async () => {
    await until(() => f.evaluate(() => !document.getElementById('voicemail').hidden), 5000, 'voicemail screen');
    await f.click('#vmRecord');
    await page.waitForTimeout(2200);
    await f.click('#vmStop');
    await until(() => f.evaluate(() => !document.getElementById('vmSend').hidden), 5000, 'send button');
    await page.screenshot({ path: path.join(out, 'voicemail.png') });
    await f.click('#vmSend');
    const msg = await until(() => page.evaluate(() => window.received.find((m) => m.type === 'voicemail')), 5000, 'voicemail message');
    if (!(msg.data.length > 1000 && msg.mime.startsWith('audio/') && msg.seconds >= 2)) throw new Error(JSON.stringify({ len: msg.data.length, mime: msg.mime, s: msg.seconds }));
  });
  await check('no script errors', () => { if (errors.length) throw new Error(errors.join(' | ')); return true; });
  await context.close();
}

console.log('Device test (Settings)');
{
  const { page, context, frames, errors } = await open(1, true, 'devices');
  const f = frames()[0];
  await check('lists devices and shows the camera preview', async () => {
    await until(() => page.evaluate(() => window.received.some((m) => m.type === 'devices' && m.mics.length && m.cameras.length)), 8000, 'devices');
    await until(() => f.evaluate(() => document.getElementById('devPreview').videoWidth > 0), 5000, 'preview');
    await f.click('#devTone');
  });
  await page.screenshot({ path: path.join(out, 'devices.png') });
  await check('no script errors', () => { if (errors.length) throw new Error(errors.join(' | ')); return true; });
  await context.close();
}

await browser.close();
server.close();
console.log(failures ? `\n${failures} check(s) failed` : '\nAll call engine checks passed');
process.exit(failures ? 1 : 0);
