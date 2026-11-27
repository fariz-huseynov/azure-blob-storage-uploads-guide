<script setup lang="ts">
// Self-playing walkthrough for the home page: a client uploads a file through Files.Api into a blob
// container, a queue message wakes Files.Worker, which stamps the file "processed · sha256 ✓";
// then a SAS URL lets the client upload a large file straight to the container.
// Pauses when off screen or in a hidden tab; shows one still frame for reduced motion.
// @ts-nocheck
import { onBeforeUnmount, onMounted, ref } from 'vue'

const root = ref<HTMLElement | null>(null)
let stopAll = () => {}

onMounted(() => {
let ro: ResizeObserver | undefined, io: IntersectionObserver | undefined

const $ = id => root.value!.querySelector('#sc-' + id) as any;
const NS = 'http://www.w3.org/2000/svg';
const stage = $('stage'), vp = $('vp');
function fit() { const s = vp.clientWidth / 1000; stage.style.transform = `scale(${s})`; vp.style.height = (466 * s) + 'px'; }
ro = new ResizeObserver(fit); ro.observe(vp); fit();
const reduce = matchMedia('(prefers-reduced-motion: reduce)').matches;

// Time only runs while the band is on screen and the tab is visible.
let visible = false, gen = 0;
class Stop extends Error {}
const running = () => visible && !document.hidden;
function sleep(ms) {
  const my = gen;
  return new Promise((res, rej) => {
    let left = ms;
    const t = setInterval(() => {
      if (my !== gen) { clearInterval(t); rej(new Stop()); return; }
      if (running()) { left -= 40; if (left <= 0) { clearInterval(t); res(); } }
    }, 40);
  });
}

const COLORS = { plain: '#eaf2ff', file: '#ffc45c', msg: '#9b87ff', token: '#5fb0ff', ok: '#5fe0a0' };
const TRAIL = { plain: 'white', file: 'amber', msg: 'violet', token: 'blue', ok: 'green' };
const ICON = { file: '▤', msg: '✉', token: '⚷', ok: '✓' };
function el(tag: string, attrs: Record<string, any>, text?: string) { const e = document.createElementNS(NS, tag); for (const k in attrs) e.setAttribute(k, attrs[k]); if (text) e.textContent = text; return e; }
function drawPacket(kind, label) {
  const g = $('pk'); g.innerHTML = '';
  const plain = kind === 'plain', c = COLORS[kind];
  const w = label.length * 7.4 + (plain ? 24 : 40);
  g.appendChild(el('rect', { x: -w / 2, y: -14, width: w, height: 28, rx: kind === 'token' ? 6 : 14, fill: plain ? '#0a2c55' : c, stroke: c, 'stroke-width': 2, class: 'glow', style: `color:${c}` }));
  if (!plain) g.appendChild(el('text', { x: -w / 2 + 12, y: 4.5, fill: '#08203f', 'font-size': 13 }, ICON[kind]));
  g.appendChild(el('text', { x: plain ? 0 : 9, y: 4.5, 'text-anchor': 'middle', fill: plain ? '#eaf2ff' : '#08203f' }, label));
}
// Move a request along a route, drawing a glowing trail behind it.
async function send(route, kind, label, back = false) {
  const path = $(route), len = path.getTotalLength();
  const trail = el('path', { d: path.getAttribute('d'), class: 'trail ' + TRAIL[kind] });
  trail.style.strokeDasharray = len; trail.style.strokeDashoffset = back ? -len : len;
  $('trails').appendChild(trail);
  drawPacket(kind, label);
  const g = $('pk'); g.setAttribute('opacity', 1);
  const dur = Math.max(1100, len * 3.2), my = gen;
  await new Promise((res, rej) => {
    let acc = 0, last = null;
    const frame = now => {
      if (my !== gen) { rej(new Stop()); return; }
      if (last !== null && running()) acc += now - last;
      last = now;
      const p = Math.min(1, acc / dur), e = p < .5 ? 2 * p * p : 1 - Math.pow(-2 * p + 2, 2) / 2;
      const at = path.getPointAtLength((back ? 1 - e : e) * len);
      g.setAttribute('transform', `translate(${at.x} ${at.y})`);
      trail.style.strokeDashoffset = (back ? -1 : 1) * len * (1 - e);
      if (p < 1) requestAnimationFrame(frame); else res();
    };
    requestAnimationFrame(frame);
  });
  g.setAttribute('opacity', 0);
  setTimeout(() => { trail.style.opacity = 0; setTimeout(() => trail.remove(), 900); }, 400);
}
async function stamps(list) { $('stamps').innerHTML = ''; for (const s of list) { const d = document.createElement('span'); d.className = 'stamp'; d.textContent = s; $('stamps').appendChild(d); void d.offsetWidth; d.classList.add('show'); await sleep(420); } }
function glow(id, on) { $(id).classList.toggle('on', on); }

// Blob rows in the container and message chips in the queue.
function blobRow(id, name, size, status) {
  const r = document.createElement('div'); r.className = 'blob new'; r.id = 'sc-' + id;
  r.innerHTML = `<span class="ic">▤</span><span class="nm">${name}</span><span class="sz">${size}</span><span class="st ${status}">${status}</span>`;
  $('blobs').appendChild(r); setTimeout(() => r.classList.remove('new'), 1400);
}
function setStatus(id, text, cls) { const s = $(id).querySelector('.st'); s.className = 'st ' + cls; s.textContent = text; }
function addMsg(text) { const m = document.createElement('span'); m.className = 'msg'; m.id = 'sc-msg'; m.textContent = '✉ ' + text; $('msgs').appendChild(m); }

async function line(cls, text, ms = 28) { const d = document.createElement('div'); d.className = cls; $('tbody').appendChild(d); for (const ch of text) { d.textContent += ch; await sleep(ms); } }
async function type(target, text, ms = 40) { for (const ch of text) { target.textContent += ch; await sleep(ms); } }

let idx = 0;
function chapter(name, steps) { $('chapter').textContent = name; idx = 0; $('prog').innerHTML = '<i></i>'.repeat(steps); }
async function say(html) {
  idx++;
  [...$('prog').children].forEach((d, i) => { d.classList.toggle('on', i < idx - 1); d.classList.toggle('now', i === idx - 1); });
  const ln = $('line'); ln.style.opacity = 0; await sleep(200); ln.innerHTML = html; ln.style.opacity = 1;
}

function reset() {
  $('tbody').innerHTML = ''; $('blobs').innerHTML = ''; $('msgs').innerHTML = ''; $('stamps').innerHTML = '';
  $('hash').textContent = ''; $('wstate').textContent = 'polling the queue…';
  ['api', 'worker', 'container', 'queue'].forEach(b => glow(b, false));
}
async function upload() {
  chapter('Upload', 5); reset();
  await say('A client uploads a PDF to <em>Files.Api</em>.');
  await line('p', '$ curl -F "file=@invoice.pdf" localhost:5080/files');
  glow('api', true); await send('rt-up', 'file', 'POST /files');
  await say('The API checks the size and the type before it stores anything.');
  await stamps(['size ≤ 10 MB ✓', 'application/pdf ✓']);
  await say('It streams the file into the <em>uploads</em> container under a name it makes itself.');
  glow('container', true); await send('rt-blob', 'file', 'invoice.pdf');
  blobRow('b1', '01a2…/invoice.pdf', '48 KB', 'pending'); await sleep(500); glow('container', false);
  await say('Then it drops a <em>FileUploaded</em> message on the queue.');
  glow('queue', true); await send('rt-q', 'msg', 'FileUploaded'); addMsg('FileUploaded'); await sleep(400); glow('queue', false);
  await say('The client gets <em>201 Created</em> right away. The slow work happens later.');
  await send('rt-up', 'ok', '201 Created', true); glow('api', false); $('stamps').innerHTML = '';
  await line('d', '< 201 Created  Location: /files/01a2…', 14);
  await sleep(1400);
}
async function processFile() {
  chapter('Process', 4);
  await say('The worker receives the message. Other readers cannot see it while the worker is busy.');
  glow('worker', true); $('msg').classList.add('hidden'); await send('rt-wq', 'msg', 'receive');
  $('wstate').textContent = 'busy: invoice.pdf';
  await say('It streams the blob through <em>SHA-256</em>, a chunk at a time.');
  await send('rt-wb', 'file', 'read stream', true);
  await type($('hash'), 'sha256 f7255779…5706de', 30);
  await say('It writes the result back as blob metadata: <em>processed · sha256 ✓</em>.');
  glow('container', true); await send('rt-wb', 'ok', 'set metadata');
  setStatus('b1', 'processed · sha256 ✓', 'done'); await sleep(600); glow('container', false);
  await say('Done, so it deletes the message. A failure would bring it back for another try.');
  $('msg').remove(); $('wstate').textContent = 'polling the queue…'; $('hash').textContent = ''; glow('worker', false);
  await sleep(1800);
}
async function direct() {
  chapter('Direct upload', 4);
  await say('A large scanned PDF should not pass through the API. The client asks for an <em>upload URL</em>.');
  await line('p', '$ curl -X POST localhost:5080/files/upload-url');
  glow('api', true); await send('rt-up', 'plain', 'POST /upload-url');
  await stamps(['create + write only', 'expires in 10 min']);
  await say('The API signs a short-lived, write-only <em>SAS URL</em> for one blob.');
  await send('rt-up', 'token', 'SAS URL', true); glow('api', false); $('stamps').innerHTML = '';
  await line('d', '< {"uploadUrl": "http://127.0.0.1:10000/…?sp=cw&se=…&sig=…"}', 8);
  await say('The client uploads <em>straight to Blob Storage</em>. The API never sees the bytes.');
  await line('p', '$ curl -X PUT -T archive.pdf "<uploadUrl>"');
  glow('container', true); await send('rt-sas', 'token', 'PUT + SAS');
  blobRow('b2', '01a2…/archive.pdf', '480 MB', 'uploaded'); await sleep(400);
  await send('rt-sas', 'ok', '201 Created', true); glow('container', false);
  await line('d', '< 201 Created', 14);
  await sleep(3600);
}
async function loop() {
  const my = ++gen;
  try { while (my === gen) { await upload(); await processFile(); await direct(); } }
  catch (e) { if (!(e instanceof Stop)) throw e; }
}

reset(); chapter('Upload', 5); $('line').innerHTML = 'A client uploads a PDF to <em>Files.Api</em>.';
if (reduce) {
  // Reduced motion: one still frame that tells the main idea.
  blobRow('b1', '01a2…/invoice.pdf', '48 KB', 'pending'); setStatus('b1', 'processed · sha256 ✓', 'done');
  blobRow('b2', '01a2…/archive.pdf', '480 MB', 'uploaded');
  $('tbody').innerHTML = '<div class="p">$ curl -F "file=@invoice.pdf" localhost:5080/files</div><div class="d">&lt; 201 Created</div>';
  $('chapter').textContent = 'In short'; $('prog').innerHTML = '';
  $('line').innerHTML = 'The API streams uploads into a <em>blob container</em> and queues a message; the <em>worker</em> stamps each file with its checksum. Large files go straight to storage with a <em>SAS URL</em>.';
} else {
  io = new IntersectionObserver(es => { visible = es.some(e => e.isIntersecting); }, { threshold: 0.25 }); io.observe(vp);
  loop();
}

stopAll = () => { gen++; ro?.disconnect(); io?.disconnect() }
})
onBeforeUnmount(() => stopAll())
</script>

<template>
  <div ref="root" class="scene">
    <div class="viewport" id="sc-vp">
      <div class="stage" id="sc-stage">
        <div class="label" style="left:24px;top:44px">a client</div>

        <div class="win term" id="sc-term">
          <div class="bbar"><span class="d"></span><span class="d"></span><span class="d"></span><span class="ttl">zsh: curl</span></div>
          <div class="tbody" id="sc-tbody"></div>
        </div>

        <div class="box app" id="sc-api">
          <div class="roof">Files.Api</div>
          <div class="sub">minimal API</div>
          <div class="ep">POST /files</div>
          <div class="ep">POST /files/upload-url</div>
        </div>
        <div class="stamps" id="sc-stamps"></div>

        <div class="box app worker" id="sc-worker">
          <div class="roof">Files.Worker</div>
          <div class="sub" id="sc-wstate">polling the queue…</div>
          <div class="hash" id="sc-hash"></div>
        </div>

        <div class="azurite">
          <div class="frame-label">Azurite · storage account</div>
          <div class="box store" id="sc-container">
            <div class="roof">Blob container</div>
            <div class="sub">uploads</div>
            <div class="blobs" id="sc-blobs"></div>
          </div>
          <div class="box store" id="sc-queue">
            <div class="roof">Queue</div>
            <div class="sub">files-uploaded</div>
            <div class="msgs" id="sc-msgs"></div>
          </div>
        </div>

        <svg class="fx" viewBox="0 0 1000 466" aria-hidden="true">
          <path id="sc-rt-up" class="route" d="M424 150 C 440 150, 452 150, 470 150"/>
          <path id="sc-rt-blob" class="route" d="M660 130 C 680 130, 696 130, 718 130"/>
          <path id="sc-rt-q" class="route" d="M660 190 C 694 190, 690 340, 718 340"/>
          <path id="sc-rt-wq" class="route" d="M718 372 C 692 372, 688 352, 660 352"/>
          <path id="sc-rt-wb" class="route" d="M660 304 C 694 304, 690 236, 718 236"/>
          <path id="sc-rt-sas" class="route" d="M330 70 C 380 4, 760 0, 840 72"/>
          <g id="sc-trails"></g>
          <g id="sc-pk" class="pk" opacity="0"></g>
        </svg>
      </div>
    </div>

    <div class="subtitle" aria-live="polite">
      <span class="chapter" id="sc-chapter">Upload</span>
      <p class="line" id="sc-line"></p>
    </div>
    <div class="prog" id="sc-prog" aria-hidden="true"></div>
  </div>
</template>

<style>
.scene {
  --bp: #0f3b6e; --ink: #eaf2ff; --ink-soft: #a9c6ea; --line: rgba(143,194,255,.16); --line-major: rgba(143,194,255,.3);
  --violet: #9b87ff; --blue: #5fb0ff; --green: #5fe0a0; --amber: #ffc45c;
  --display: 'Archivo', 'IBM Plex Sans', system-ui, sans-serif;
  --body: 'IBM Plex Sans', system-ui, -apple-system, 'Segoe UI', sans-serif;
  --mono: 'IBM Plex Mono', ui-monospace, Menlo, monospace;
  color: var(--ink);
}
.scene *, .scene *::before, .scene *::after { box-sizing: border-box; }
.scene p { margin: 0; }

.scene .viewport {position: relative; width: 100%;}
.scene .stage {position: absolute; left: 0; top: 0; width: 1000px; height: 466px; transform-origin: 0 0;}
.scene .fx {position: absolute; inset: 0; overflow: visible; pointer-events: none;}
.scene .route {fill: none; stroke: var(--line-major); stroke-width: 2; stroke-dasharray: 2 7; stroke-linecap: round;}
.scene .trail {fill: none; stroke-width: 3; stroke-linecap: round; transition: opacity .8s;}
.scene .trail.violet {stroke: var(--violet);}
.scene .trail.blue {stroke: var(--blue);}
.scene .trail.green {stroke: var(--green);}
.scene .trail.amber {stroke: var(--amber);}
.scene .trail.white {stroke: var(--ink);}
.scene .glow {filter: drop-shadow(0 0 6px currentColor);}
.scene .pk text {font: 600 12px var(--mono);}
.scene .label {position: absolute; font: 500 12px var(--mono); color: var(--ink-soft);}

.scene .box {position: absolute; border: 2px solid var(--ink-soft); border-radius: 14px; background: rgba(10, 44, 85, .75); padding: 12px 14px; transition: box-shadow .3s, border-color .3s;}
.scene .box .roof {font: 700 16px var(--display); font-stretch: 112%;}
.scene .box .sub {font: 12px var(--mono); color: var(--ink-soft); margin-top: 2px;}
.scene .box.on {border-color: var(--amber); box-shadow: 0 0 26px rgba(255, 196, 92, .35);}
.scene .app {left: 470px; width: 190px;}
.scene #sc-api {top: 86px; height: 128px;}
.scene .ep {font: 600 11.5px var(--mono); color: var(--blue); margin-top: 8px; padding: 3px 8px; border: 1px solid rgba(95, 176, 255, .5); border-radius: 6px; background: rgba(95, 176, 255, .08); width: max-content;}
.scene .ep + .ep {margin-top: 5px;}
.scene .worker {top: 280px; height: 120px;}
.scene .hash {font: 600 11.5px var(--mono); color: var(--green); margin-top: 14px; min-height: 16px; white-space: nowrap;}
.scene .stamps {position: absolute; left: 470px; top: 222px; width: 200px; display: flex; flex-wrap: wrap; gap: 5px;}
.scene .stamp {font: 600 11px var(--mono); padding: 2px 8px; border-radius: 6px; border: 1.5px solid var(--green); color: var(--green); background: rgba(95, 224, 160, .1); opacity: 0; transform: scale(1.4) rotate(-4deg); transition: opacity .2s, transform .25s cubic-bezier(.2, 1.6, .4, 1);}
.scene .stamp.show {opacity: 1; transform: none;}

.scene .azurite {position: absolute; left: 700px; top: 40px; width: 280px; height: 380px; border: 1.5px dashed var(--line-major); border-radius: 16px; background: rgba(234, 242, 255, .03);}
.scene .frame-label {position: absolute; left: 16px; top: 8px; font: 500 12px var(--mono); color: var(--ink-soft);}
.scene .store {left: 16px; width: 248px; border-color: var(--blue);}
.scene #sc-container {top: 34px; height: 196px;}
.scene #sc-queue {top: 248px; height: 116px; border-color: var(--violet);}
.scene .blobs {margin-top: 10px; display: flex; flex-direction: column; gap: 6px;}
.scene .blob {display: grid; grid-template-columns: 14px 1fr auto; grid-template-rows: auto auto; column-gap: 6px; row-gap: 2px; padding: 5px 8px; border: 1px solid rgba(169, 198, 234, .35); border-radius: 8px; background: rgba(8, 32, 63, .6); font: 11px var(--mono); transition: background-color 1s, border-color 1s;}
.scene .blob.new {background: rgba(255, 196, 92, .18); border-color: var(--amber);}
.scene .blob .ic {color: var(--amber); grid-row: 1 / 3;}
.scene .blob .nm {color: var(--ink); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;}
.scene .blob .sz {color: var(--ink-soft);}
.scene .blob .st {grid-column: 2 / 4; width: max-content; font-weight: 600; font-size: 10.5px; padding: 0 6px; border-radius: 999px; border: 1px solid var(--ink-soft); color: var(--ink-soft);}
.scene .blob .st.done {border-color: var(--green); color: #08203f; background: var(--green);}
.scene .blob .st.uploaded {border-color: var(--blue); color: var(--blue);}
.scene .msgs {margin-top: 12px; display: flex; gap: 6px; min-height: 26px;}
.scene .msg {font: 600 11.5px var(--mono); padding: 4px 10px; border-radius: 999px; background: var(--violet); color: #08203f; transition: opacity .4s;}
.scene .msg.hidden {opacity: .35;}

.scene .win {position: absolute; left: 24px; top: 70px; width: 400px; height: 330px; border-radius: 12px; overflow: hidden; box-shadow: 0 30px 60px -20px rgba(0, 10, 30, .7);}
.scene .bbar {height: 34px; display: flex; align-items: center; gap: 6px; padding: 0 10px;}
.scene .bbar .d {width: 9px; height: 9px; border-radius: 50%;}
.scene .term {background: #071a33; color: #cfe0f5; font: 12px/1.7 var(--mono);}
.scene .term .bbar {background: #0f2a50;}
.scene .term .bbar .d {background: #2c4d7a;}
.scene .term .ttl {color: #8fb3db; font-size: 12px; margin-left: 8px;}
.scene .tbody {padding: 12px 14px; white-space: pre-wrap; word-break: break-all;}
.scene .tbody .p {color: #7fd1a6;}
.scene .tbody .d {color: #8fb3db; margin-bottom: 6px;}

.scene .subtitle {display: flex; align-items: center; gap: 14px; margin-top: 18px; min-height: 52px;}
.scene .chapter {flex: none; font: 600 12px var(--mono); color: #08203f; background: var(--amber); border-radius: 6px; padding: 4px 10px;}
.scene .line {margin: 0; font: 500 clamp(15px, 1.7vw, 19px)/1.4 var(--body); color: var(--ink); text-wrap: balance; transition: opacity .3s;}
.scene .line em {font-style: normal; color: var(--amber);}
.scene .prog {display: flex; gap: 4px; margin-top: 14px;}
.scene .prog i {flex: 1; height: 3px; border-radius: 2px; background: var(--line-major); transition: background-color .4s;}
.scene .prog i.on {background: var(--ink-soft);}
.scene .prog i.now {background: var(--amber);}
@media (max-width: 640px) {
  .scene .subtitle {flex-direction: column; align-items: flex-start; gap: 8px;}
}
@media (prefers-reduced-motion: reduce) {
  .scene .box, .scene .stamp, .scene .blob, .scene .msg, .scene .trail, .scene .line {transition: none !important;}
}
</style>
