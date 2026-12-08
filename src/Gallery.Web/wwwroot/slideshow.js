// Slideshow: the photos and videos of the grid (or of a selection) one after another, each photo for a set time and
// each video to its end, with a fade or a fly-over between them. Full screen where the browser allows it, otherwise
// in the window. Audio items are left out. The options are remembered in this browser.

const $ = (s, el = document) => el.querySelector(s);
const STORE = 'slideshowOptions';
const DEFAULTS = { seconds: 5, transition: 'fade', fullscreen: true, videoToEnd: true, muted: false };
const SECONDS = [2, 3, 4, 5, 8, 10, 15, 20, 30, 60];
const TRANSITIONS = { fade: 'Fade', fly: 'Fly over' };
const LOAD_TIMEOUT = 15000; // a slide that takes longer to load is skipped
const CONTROLS_FOR = 3000;  // the buttons hide when the mouse is still this long

function loadOptions() {
  try { return { ...DEFAULTS, ...JSON.parse(localStorage.getItem(STORE) || '{}') }; } catch { return { ...DEFAULTS }; }
}
function saveOptions(o) { try { localStorage.setItem(STORE, JSON.stringify(o)); } catch { /* private window */ } }

/** Whether this browser can show a page element full screen (an iPhone can't; the slideshow then fills the window). */
const canFullscreen = () => !!(document.fullscreenEnabled || document.webkitFullscreenEnabled);
const fullscreenElement = () => document.fullscreenElement || document.webkitFullscreenElement;
function enterFullscreen(el) {
  try { (el.requestFullscreen || el.webkitRequestFullscreen)?.call(el)?.catch?.(() => {}); } catch { /* refused: stays in the window */ }
}
function exitFullscreen() {
  if (!fullscreenElement()) return;
  try { (document.exitFullscreen || document.webkitExitFullscreen)?.call(document)?.catch?.(() => {}); } catch { }
}
const svg = (path, fill = false) => `<svg viewBox="0 0 24 24" width="20" height="20" ${fill ? 'fill="currentColor"' : 'fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"'} aria-hidden="true">${path}</svg>`;
const ICONS = {
  prev: svg('<path d="M15 5l-7 7 7 7"/>'),
  next: svg('<path d="M9 5l7 7-7 7"/>'),
  play: svg('<path d="M7 4.5v15l12-7.5z"/>', true),
  pause: svg('<rect x="6" y="5" width="4" height="14" rx="1"/><rect x="14" y="5" width="4" height="14" rx="1"/>', true),
  sound: svg('<path d="M4 9h4l5-4v14l-5-4H4z"/><path d="M16.5 8.5a5 5 0 0 1 0 7M19 6a8.5 8.5 0 0 1 0 12"/>'),
  muted: svg('<path d="M4 9h4l5-4v14l-5-4H4z"/><path d="M17 9l5 6M22 9l-5 6"/>'),
  fullscreen: svg('<path d="M4 9V5a1 1 0 0 1 1-1h4M15 4h4a1 1 0 0 1 1 1v4M20 15v4a1 1 0 0 1-1 1h-4M9 20H5a1 1 0 0 1-1-1v-4"/>'),
  window: svg('<path d="M9 4v4a1 1 0 0 1-1 1H4M20 9h-4a1 1 0 0 1-1-1V4M15 20v-4a1 1 0 0 1 1-1h4M4 15h4a1 1 0 0 1 1 1v4"/>'),
  close: svg('<path d="M6 6l12 12M18 6L6 18"/>'),
};
const reducedMotion = () => matchMedia('(prefers-reduced-motion: reduce)').matches;

let show = null; // the slideshow on screen, or null
export const slideshowOpen = () => !!show;

/**
 * Asks how the slideshow should run, then starts it.
 * source: { count, label, start, at(i) → Promise<item | null> } — the items in order; an item is a grid item
 *   ({ id, kind, primaryAssetId, hash, rotation, squeeze, title }).
 * host: { modal, closeModal, api, thumbUrl, previewSize, toast, onStep(index), onClose(index) } from app.js.
 */
export function slideshowDialog(source, host) {
  const o = loadOptions();
  const fs = canFullscreen();
  host.modal(`<h2>Slideshow</h2><form id="ssForm" class="form" autocomplete="off">
    <p class="muted small">${source.label}. Audio is left out; at the end it starts over.</p>
    <label>Show each photo for <select name="seconds">${SECONDS.map(s => `<option value="${s}"${s === o.seconds ? ' selected' : ''}>${s} seconds</option>`).join('')}</select></label>
    <label class="chk"><input type="checkbox" name="videoToEnd"${o.videoToEnd ? ' checked' : ''}> Play videos to the end</label>
    <p class="muted small ss-note">Otherwise a video plays for the same time as a photo.</p>
    <label>Transition <select name="transition">${Object.entries(TRANSITIONS).map(([k, v]) => `<option value="${k}"${k === o.transition ? ' selected' : ''}>${v}</option>`).join('')}</select></label>
    <label class="chk"><input type="checkbox" name="fullscreen"${o.fullscreen && fs ? ' checked' : ''}${fs ? '' : ' disabled'}> Full screen</label>
    ${fs ? '' : '<p class="muted small">This browser can\'t show a page full screen, so the slideshow fills the window.</p>'}
    <p class="muted small">Space pauses, ← → step, Esc stops. Move the mouse or tap for the buttons; on a phone, swipe to step.</p>
    <div class="row"><button>Start</button><button type="button" class="ghost" data-close>Cancel</button></div></form>`, 'slideshow');
  const f = $('#ssForm');
  f.onsubmit = e => {
    e.preventDefault();
    const n = { ...o, seconds: +f.seconds.value, transition: f.transition.value, videoToEnd: f.videoToEnd.checked, fullscreen: fs ? f.fullscreen.checked : o.fullscreen };
    saveOptions(n);
    host.closeModal();
    start(source, n, host); // still in the click, so the browser lets it go full screen
  };
}

function start(source, o, host) {
  if (show) stop();
  for (const m of document.querySelectorAll('video, audio')) m.pause(); // the viewer's, when started from there
  const el = document.createElement('div');
  el.id = 'slideshow';
  el.innerHTML = `<div class="ss-stage"></div>
    <div class="ss-msg" hidden></div>
    <div class="ss-bar">
      <button class="icon" data-act="prev" title="Previous (←)" aria-label="Previous">${ICONS.prev}</button>
      <button class="icon ss-play" data-act="pause" title="Pause (space)" aria-label="Pause"></button>
      <button class="icon" data-act="next" title="Next (→)" aria-label="Next">${ICONS.next}</button>
      <span class="ss-count"></span>
      <span class="ss-title"></span>
      <button class="icon" data-act="sound" title="Sound (m)" aria-label="Sound"></button>
      <button class="icon" data-act="fullscreen" title="Full screen (f)" aria-label="Full screen"${canFullscreen() ? '' : ' hidden'}></button>
      <button class="icon" data-act="close" title="Stop (Esc)" aria-label="Stop">${ICONS.close}</button>
    </div>
    <div class="ss-progress"></div>`;
  document.body.appendChild(el);
  document.body.classList.add('slideshow');
  show = { source, o, host, el, stage: $('.ss-stage', el), index: -1, cur: null, ahead: null, gen: 0, timer: 0, paused: false,
    hideT: 0, wake: null, touch: null, progress: null };
  if (o.fullscreen && canFullscreen()) enterFullscreen(el);
  keepAwake();
  el.addEventListener('click', onClick);
  el.addEventListener('pointermove', e => { if (e.pointerType === 'mouse') showControls(); });
  el.addEventListener('touchstart', onTouchStart, { passive: true });
  el.addEventListener('touchend', onTouchEnd);
  document.addEventListener('keydown', onKey, true);
  document.addEventListener('fullscreenchange', renderBar);
  document.addEventListener('webkitfullscreenchange', renderBar);
  document.addEventListener('visibilitychange', onVisibility);
  renderBar(); showControls();
  go(clampIndex(source.start), 1);
}

/** Stops the slideshow and goes back to where it was started from. */
function stop() {
  if (!show) return;
  const s = show; show = null;
  clearTimeout(s.timer); clearTimeout(s.hideT); s.gen++;
  for (const v of s.el.querySelectorAll('video')) { v.pause(); v.removeAttribute('src'); v.load(); }
  s.ahead?.ready.then(a => a?.el && dropSlide(a.el));
  if (fullscreenElement() === s.el) exitFullscreen();
  s.wake?.release?.().catch?.(() => {});
  document.removeEventListener('keydown', onKey, true);
  document.removeEventListener('fullscreenchange', renderBar);
  document.removeEventListener('webkitfullscreenchange', renderBar);
  document.removeEventListener('visibilitychange', onVisibility);
  s.el.remove();
  document.body.classList.remove('slideshow');
  s.host.onClose?.(s.index);
}

const clampIndex = i => Math.min(Math.max(0, i | 0), Math.max(0, show.source.count - 1));
const wrap = i => { const n = show.source.count; return ((i % n) + n) % n; };

/** The screen stays on while the slideshow runs (where the browser supports it). */
async function keepAwake() {
  try { if (show && navigator.wakeLock && document.visibilityState === 'visible') show.wake = await navigator.wakeLock.request('screen'); } catch { }
}
function onVisibility() { if (document.visibilityState === 'visible') keepAwake(); }

/** The next item that can be shown, from index i going in direction dir (wrapping round): { index, item } or null. */
async function findSlide(i, dir, gen) {
  const n = show.source.count;
  for (let tries = 0; tries < Math.min(n, 400); tries++, i = wrap(i + dir)) {
    let it = null;
    try { it = await show.source.at(i); } catch { }
    if (!show || gen !== show.gen) return null;
    if (it && it.primaryAssetId && (it.kind === 'image' || it.kind === 'video')) return { index: i, item: it };
  }
  return null;
}

/** Makes the slide for an item and waits until it can be shown. Resolves to the element, or null if it can't load. */
async function makeSlide(item) {
  const { host } = show;
  const el = document.createElement('div');
  el.className = 'ss-slide';
  if (item.kind === 'image') {
    const img = new Image();
    img.alt = item.title || '';
    const loaded = new Promise(res => { img.onload = () => res(true); img.onerror = () => res(false); });
    img.src = host.thumbUrl(item.primaryAssetId, item.hash, item.rotation, host.previewSize(), item.squeeze);
    el.appendChild(img);
    if (!await Promise.race([loaded, timeout(LOAD_TIMEOUT)])) return null;
    // Decoded before it comes on screen, so the transition doesn't stutter (a page in the background may never decode).
    await Promise.race([img.decode().catch(() => {}), timeout(500)]);
    return el;
  }
  let info;
  try { info = await host.api(`/api/assets/${item.primaryAssetId}/playinfo`); } catch { return null; }
  const v = document.createElement('video');
  v.playsInline = true; v.preload = 'auto'; v.muted = !!show?.o.muted;
  el.appendChild(v);
  // A video this browser can't decode is played from the server's converted copy instead (as in the viewer).
  let converting = false;
  const convert = () => { if (!converting && info.fallback) { converting = true; v.src = info.fallback; return true; } return false; };
  const ready = new Promise(res => {
    v.addEventListener('loadeddata', () => { if (v.videoWidth || !convert()) res(true); });
    v.addEventListener('error', () => { if (!convert()) res(false); });
  });
  v.addEventListener('loadedmetadata', () => fitVideo(v, item));
  v.src = info.url;
  const ok = await Promise.race([ready, timeout(LOAD_TIMEOUT)]);
  if (!ok) { dropSlide(el); return null; }
  return el;
}
const timeout = ms => new Promise(res => setTimeout(() => res(false), ms));
function dropSlide(el) {
  const v = el.querySelector('video');
  if (v) { v.pause(); v.removeAttribute('src'); v.load(); }
  el.remove();
}

/** Turns and stretches a video as its item says (photos come from the server already turned). */
function fitVideo(v, item) {
  const rot = item.rotation || 0, squeeze = item.squeeze || 1;
  if (!rot && squeeze === 1) return;
  let w = v.videoWidth, h = v.videoHeight; if (!w || !h) return;
  if (w >= h) w *= squeeze; else h *= squeeze;
  const W = innerWidth, H = innerHeight, sideways = ((rot % 180) + 180) % 180 === 90;
  const scale = Math.min(W / (sideways ? h : w), H / (sideways ? w : h));
  Object.assign(v.style, { maxWidth: 'none', maxHeight: 'none', width: `${w * scale}px`, height: `${h * scale}px`, objectFit: 'fill', transform: rot ? `rotate(${rot}deg)` : '' });
}

/** Shows the item at index i (or the next one that can be shown, going in direction dir). */
async function go(i, dir) {
  if (!show || !show.source.count) { showMsg('Nothing to show'); return; }
  const gen = ++show.gen;
  clearTimeout(show.timer); show.progress?.cancel();
  // The next slide was got ready while the one before it was on screen.
  const ahead = show.ahead; show.ahead = null;
  let slide = null; // { index, item, el }
  if (ahead && ahead.from === i && dir > 0) slide = await ahead.ready;
  else ahead?.ready.then(s => s?.el && dropSlide(s.el));
  if (!show || gen !== show.gen) { if (slide?.el) dropSlide(slide.el); return; }
  if (slide && !slide.el) { i = wrap(slide.index + 1); slide = null; } // it couldn't load: the one after it
  for (let tries = 0; !slide && tries < 20; tries++) {
    const f = await findSlide(i, dir, gen);
    if (!show || gen !== show.gen) return;
    if (!f) { showMsg('No photos or videos to show'); return; }
    if (tries > 0 || !show.cur) showMsg('Loading…', 600);
    const el = await makeSlide(f.item);
    if (!show || gen !== show.gen) { if (el) dropSlide(el); return; }
    if (el) slide = { ...f, el }; else i = wrap(f.index + dir);
  }
  if (!slide) { showMsg('These photos could not be loaded'); return; }
  hideMsg();
  show.index = slide.index;
  show.item = slide.item;
  const entered = enter(slide.el, dir);
  show.host.onStep?.(show.index);
  renderBar();
  entered.then(() => { if (show && gen === show.gen) run(); }); // a photo's time counts once it is fully on screen
  // Get the next one ready while this one is on screen.
  const from = wrap(show.index + 1);
  if (from !== show.index) {
    const g = show.gen;
    show.ahead = { from, ready: findSlide(from, 1, g).then(async f => f && show && g === show.gen ? { ...f, el: await makeSlide(f.item) } : null) };
  }
}

/** Brings the new slide on screen with the chosen transition and takes the old one away. Resolves when it is in place. */
function enter(el, dir) {
  const old = show.cur;
  show.stage.appendChild(el);
  show.cur = el;
  const v = el.querySelector('video');
  if (v) { v.onended = () => { if (show?.cur === el && !show.paused) go(wrap(show.index + 1), 1); }; playVideo(v); }
  // Timed rather than waiting for the animation, which a hidden page doesn't run.
  const after = ms => new Promise(res => setTimeout(res, ms));
  if (!old) { el.animate([{ opacity: 0 }, { opacity: 1 }], { duration: 500, easing: 'ease-out' }); return after(500); }
  const kind = reducedMotion() ? 'fade' : show.o.transition;
  const ms = kind === 'fly' ? 1100 : 1000;
  if (kind === 'fly') {
    // The new picture flies in from the side over the old one, which sinks back and fades.
    const from = dir < 0 ? '-100%' : '100%';
    el.animate([{ transform: `translateX(${from}) scale(.9)`, opacity: .6 }, { transform: 'translateX(0) scale(1)', opacity: 1 }],
      { duration: ms, easing: 'cubic-bezier(.22,.8,.25,1)' });
    old.animate([{ transform: 'scale(1)', opacity: 1 }, { transform: 'scale(.82)', opacity: 0 }], { duration: ms, easing: 'ease-in', fill: 'forwards' });
  } else {
    el.animate([{ opacity: 0 }, { opacity: 1 }], { duration: ms, easing: 'ease-in-out' });
    old.animate([{ opacity: 1 }, { opacity: 0 }], { duration: ms, easing: 'ease-in-out', fill: 'forwards' });
  }
  const oldVideo = old.querySelector('video'); if (oldVideo) oldVideo.pause();
  return after(ms).then(() => dropSlide(old));
}

async function playVideo(v) {
  try { await v.play(); }
  catch (e) {
    // The browser won't play with sound without a tap: play without it, the sound button turns it on.
    if (e.name === 'NotAllowedError' && !v.muted) { v.muted = true; renderBar(); try { await v.play(); } catch { } }
  }
}

/** Starts the clock for the slide on screen: a photo's time, or a video's end. */
function run() {
  clearTimeout(show.timer); show.progress?.cancel(); show.progress = null;
  if (show.paused || !show.cur) return;
  const v = show.cur.querySelector('video');
  const gen = show.gen, next = () => { if (show && gen === show.gen && !show.paused) go(wrap(show.index + 1), 1); };
  if (v) {
    if (v.ended) { next(); return; }
    if (v.paused && !v.ended) playVideo(v);
    if (show.o.videoToEnd) return;
  }
  const ms = show.o.seconds * 1000;
  show.timer = setTimeout(next, ms);
  show.progress = $('.ss-progress', show.el).animate([{ transform: 'scaleX(0)' }, { transform: 'scaleX(1)' }], { duration: ms, easing: 'linear' });
}

function setPaused(p) {
  if (!show) return;
  show.paused = p;
  const v = show.cur?.querySelector('video');
  if (p) { clearTimeout(show.timer); show.progress?.cancel(); v?.pause(); }
  else run();
  renderBar(); showControls();
}

function step(dir) { if (show?.source.count) go(wrap(show.index + dir), dir); }

function toggleSound() {
  show.o.muted = !show.o.muted; saveOptions(show.o);
  const v = show.cur?.querySelector('video'); if (v) v.muted = show.o.muted;
  renderBar();
}

function toggleFullscreen() { if (fullscreenElement()) exitFullscreen(); else enterFullscreen(show.el); }

function renderBar() {
  if (!show) return;
  const el = show.el;
  const play = $('.ss-play', el);
  play.innerHTML = show.paused ? ICONS.play : ICONS.pause;
  play.title = show.paused ? 'Play (space)' : 'Pause (space)';
  play.setAttribute('aria-label', show.paused ? 'Play' : 'Pause');
  play.dataset.act = show.paused ? 'play' : 'pause';
  el.classList.toggle('paused', show.paused);
  $('.ss-count', el).textContent = show.index >= 0 ? `${(show.index + 1).toLocaleString()} / ${show.source.count.toLocaleString()}` : '';
  $('.ss-title', el).textContent = show.item?.title || '';
  const v = show.cur?.querySelector('video'), sound = $('[data-act=sound]', el);
  sound.hidden = !v;
  sound.innerHTML = v?.muted ? ICONS.muted : ICONS.sound;
  sound.title = v?.muted ? 'Turn the sound on (m)' : 'Mute (m)';
  const fsBtn = $('[data-act=fullscreen]', el), full = !!fullscreenElement();
  fsBtn.innerHTML = full ? ICONS.window : ICONS.fullscreen;
  fsBtn.title = full ? 'Leave full screen (f)' : 'Full screen (f)';
}

function showControls() {
  if (!show) return;
  show.el.classList.add('controls');
  clearTimeout(show.hideT);
  show.hideT = setTimeout(() => show?.el.classList.remove('controls'), CONTROLS_FOR);
}

function showMsg(text, after = 0) {
  const m = $('.ss-msg', show.el);
  clearTimeout(show.msgT);
  show.msgT = setTimeout(() => { if (show) { m.textContent = text; m.hidden = false; } }, after);
}
function hideMsg() { clearTimeout(show.msgT); $('.ss-msg', show.el).hidden = true; }

function onClick(e) {
  const b = e.target.closest('button[data-act]');
  if (!b) {
    if (e.target.closest('.ss-bar')) { showControls(); return; }
    // A tap on the picture shows or hides the buttons; a click with the mouse pauses or plays.
    if (show.touchTap) { show.touchTap = false; if (show.el.classList.toggle('controls')) showControls(); return; }
    setPaused(!show.paused);
    return;
  }
  showControls();
  switch (b.dataset.act) {
    case 'prev': step(-1); break;
    case 'next': step(1); break;
    case 'pause': setPaused(true); break;
    case 'play': setPaused(false); break;
    case 'sound': toggleSound(); break;
    case 'fullscreen': toggleFullscreen(); break;
    case 'close': stop(); break;
  }
}

// A swipe steps; a tap shows the buttons.
function onTouchStart(e) { const t = e.touches[0]; show.touch = e.touches.length === 1 ? { x: t.clientX, y: t.clientY, at: Date.now() } : null; }
function onTouchEnd(e) {
  const s = show?.touch; if (!s) return;
  show.touch = null;
  const t = e.changedTouches[0], dx = t.clientX - s.x, dy = t.clientY - s.y;
  if (Math.abs(dx) > 50 && Math.abs(dx) > Math.abs(dy) * 1.5 && Date.now() - s.at < 800) { e.preventDefault(); step(dx < 0 ? 1 : -1); return; }
  if (Math.hypot(dx, dy) < 10 && !e.target.closest('button')) show.touchTap = true; // the click that follows toggles the buttons
}

function onKey(e) {
  if (!show || e.ctrlKey || e.metaKey || e.altKey) return;
  const keys = { ' ': () => setPaused(!show.paused), k: () => setPaused(!show.paused), ArrowLeft: () => step(-1), ArrowRight: () => step(1),
    Escape: stop, f: toggleFullscreen, m: toggleSound };
  const act = keys[e.key]; if (!act) return;
  e.preventDefault(); e.stopPropagation();
  showControls();
  act();
}

addEventListener('resize', () => { const v = show?.cur?.querySelector('video'); if (v && show.item) fitVideo(v, show.item); });
