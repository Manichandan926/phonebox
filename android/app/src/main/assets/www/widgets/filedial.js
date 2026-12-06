import { API, PANEL_HEADERS, h, haptic, tp, toast } from '../main.js';
import { W } from '../registry.js';

// ---------------------------------------------------------------- File dial: browse the computer's files on a ring
// The agent lists a folder and hands out an id for each entry; the phone only ever sends those ids back (never a path).
// Turn the dial (drag around it) or tap an entry to select it; the centre enters a folder, and a file opens a panel with
// Read, Open on the computer and Run (each only when this widget's option on the computer allows it).

const SLOTS = 8, STEP_DEG = 28;
const fmtSize = (n) => (n < 1024 ? n + ' B' : n < 1 << 20 ? (n / 1024).toFixed(1) + ' KB' : n < 2 ** 30 ? (n / (1 << 20)).toFixed(1) + ' MB' : (n / 2 ** 30).toFixed(1) + ' GB');
const fmtDate = (s) => (s ? new Date(s * 1000).toLocaleDateString() : '');

/** The agent answers a refused request with a code; say it in the panel language where there is a translation. */
const ERRORS = {
  off: 'Turn on “Let the phone browse files” in this widget’s settings on the computer',
  previewoff: 'Turn on “Let the phone read files” in this widget’s settings',
  openoff: 'Turn on “Let the phone open files on the computer” in this widget’s settings',
  executeoff: 'Turn on “Let the phone run programs” in this widget’s settings',
  gone: 'That file or folder is no longer there',
  denied: 'The computer does not allow reading that',
  program: 'That is a program: use Run, not Open',
  notrunnable: 'That file cannot be run from here',
  busy: 'Wait a moment before the next action',
};

W.filedial = {
  needs: [],
  create(box, { o, page, w }) {
    const wq = 'widget=' + encodeURIComponent(`${page.id}/${w.id}`);
    // where we are: the folders opened so far (the first has no id: the starting list)
    const trail = [{ id: null, name: tp('This computer') }];
    let entries = [], total = 0, sel = 0, loading = false, error = '', detail = null, token = 0;

    const ring = h('div', 'fd-ring'), crumb = h('div', 'fd-crumb'), centre = h('button', 'fd-hub'), side = h('div', 'fd-side');
    const back = h('button', 'pb fd-back', '↑'), more = h('div', 'fd-more');
    back.title = back.ariaLabel = tp('Up one folder');
    const panel = h('div', 'fd-panel');
    box.append(h('div', 'w-title', o.title || tp('Files')), crumb, h('div', 'fd-body', ring, side), panel);
    ring.append(centre);
    side.append(back, more);
    panel.hidden = true;

    const call = async (path, method = 'GET') => {
      const r = await fetch(`${API}/files/${path}${path.includes('?') ? '&' : '?'}${wq}`, { method, cache: 'no-store', headers: PANEL_HEADERS });
      const j = await r.json().catch(() => ({}));
      if (!r.ok) throw Object.assign(new Error(j.error || 'HTTP ' + r.status), { code: j.code });
      return j;
    };
    const say = (e) => tp(ERRORS[e.code] || 'Could not reach the computer');

    const cur = () => trail[trail.length - 1];
    const load = async (more_ = false) => {
      if (loading) return;
      loading = true; error = '';
      const mine = ++token, folder = cur();
      try {
        const off = more_ ? entries.length : 0;
        const j = await call(`list?offset=${off}` + (folder.id ? '&id=' + encodeURIComponent(folder.id) : ''));
        if (mine !== token) return;
        entries = more_ ? entries.concat(j.entries) : j.entries;
        total = j.total;
        if (!more_) sel = 0;
      } catch (e) { if (mine === token) { error = say(e); if (!more_) entries = []; } }
      loading = false; render();
    };

    const enter = (e) => { trail.push({ id: e.id, name: e.name }); detail = null; entries = []; total = 0; render(); load(); };
    const up = () => {
      if (detail) { detail = null; render(); return; }
      if (trail.length < 2) return;
      trail.pop(); detail = null; entries = []; total = 0; render(); load();
    };

    const showDetail = async (e, text) => {
      detail = { e, text: text || null, busy: false };
      render();
    };
    const act = async (e, path, okText) => {
      haptic();
      try { await call(`${path}?id=${encodeURIComponent(e.id)}`, 'POST'); toast(okText, 'ok'); }
      catch (err) { toast(say(err), 'err'); }
    };
    const read = async (e) => {
      detail.busy = true; render();
      try {
        const p = await call('preview?id=' + encodeURIComponent(e.id));
        detail = { e, preview: p };
      } catch (err) { detail = { e, error: say(err) }; }
      render();
    };

    const pick = (e) => (e.dir ? enter(e) : showDetail(e));
    centre.addEventListener('click', () => { if (entries[sel]) { haptic(); pick(entries[sel]); } });
    back.addEventListener('click', () => { haptic(); up(); });

    // turning the dial: every STEP_DEG of drag around the centre moves the selection by one
    let dragging = false, lastAng = 0, acc = 0;
    const angleOf = (ev) => { const r = ring.getBoundingClientRect(); return Math.atan2(ev.clientY - (r.top + r.height / 2), ev.clientX - (r.left + r.width / 2)) * 180 / Math.PI; };
    const step = (d) => {
      const n = Math.max(0, Math.min(entries.length - 1, sel + d));
      if (n === sel) return;
      sel = n; haptic(); render();
      if (entries.length < total && sel >= entries.length - 3) load(true);
    };
    ring.addEventListener('pointerdown', (ev) => {
      if (ev.target.closest('.fd-hub, .fd-item') || detail) return;
      dragging = true; lastAng = angleOf(ev); acc = 0;
      try { ring.setPointerCapture(ev.pointerId); } catch (_) {}
    });
    ring.addEventListener('pointermove', (ev) => {
      if (!dragging) return;
      const a = angleOf(ev);
      let d = a - lastAng; if (d > 180) d -= 360; if (d < -180) d += 360;
      lastAng = a; acc += d;
      while (Math.abs(acc) >= STEP_DEG) { step(acc > 0 ? 1 : -1); acc -= Math.sign(acc) * STEP_DEG; }
    });
    const stop = () => { dragging = false; };
    ring.addEventListener('pointerup', stop);
    ring.addEventListener('pointercancel', stop);
    ring.addEventListener('keydown', (ev) => {
      const d = { ArrowRight: 1, ArrowDown: 1, ArrowLeft: -1, ArrowUp: -1 }[ev.key];
      if (d) { ev.preventDefault(); step(d); } else if (ev.key === 'Enter' && entries[sel]) pick(entries[sel]);
      else if (ev.key === 'Backspace') up();
    });
    ring.tabIndex = 0;
    ring.setAttribute('role', 'listbox');
    ring.setAttribute('aria-label', tp('Files'));

    const render = () => {
      crumb.replaceChildren(h('span', 'fd-path', trail.map((t_) => t_.name).join(' › ')));
      back.disabled = trail.length < 2 && !detail;
      panel.hidden = !detail;
      ring.classList.toggle('fd-hidden', !!detail);
      // the ring: the eight entries of the page the selection is on, from the top, clockwise
      ring.querySelectorAll('.fd-item').forEach((n) => n.remove());
      const start = Math.floor(sel / SLOTS) * SLOTS;
      for (let i = 0; i < SLOTS && start + i < entries.length; i++) {
        const e = entries[start + i], a = (i / SLOTS) * 2 * Math.PI;
        const b = h('button', 'fd-item' + (start + i === sel ? ' on' : '') + (e.dir ? ' dir' : ''), h('span', 'fd-ico', e.dir ? '📁' : '📄'), h('span', 'fd-name', e.name));
        b.style.setProperty('--x', (50 + 40 * Math.sin(a)).toFixed(1) + '%');
        b.style.setProperty('--y', (50 - 40 * Math.cos(a)).toFixed(1) + '%');
        b.title = e.name;
        b.setAttribute('role', 'option');
        b.setAttribute('aria-selected', String(start + i === sel));
        b.addEventListener('click', () => { haptic(); if (start + i === sel) pick(e); else { sel = start + i; render(); } });
        ring.append(b);
      }
      const e = entries[sel];
      centre.replaceChildren(
        h('span', 'fd-cname', error ? '⚠' : loading && !entries.length ? '…' : e ? e.name : tp('Empty')),
        h('span', 'fd-csub', error ? '' : e ? (e.dir ? tp('Open folder') : [fmtSize(e.size), fmtDate(e.modified)].filter(Boolean).join(' · ')) : ''));
      more.textContent = error || (entries.length ? `${sel + 1} / ${total}` : '');
      more.classList.toggle('err', !!error);
      renderPanel();
    };

    const renderPanel = () => {
      panel.replaceChildren();
      if (!detail) return;
      const { e } = detail;
      panel.append(h('div', 'fd-title', e.name), h('div', 'fd-meta', [fmtSize(e.size), fmtDate(e.modified)].filter(Boolean).join(' · ')));
      if (detail.error) panel.append(h('div', 'fd-err', detail.error));
      if (detail.busy) panel.append(h('div', 'fd-meta', '…'));
      const p = detail.preview;
      if (p?.kind === 'text') {
        const pre = h('pre', 'fd-text');
        pre.textContent = p.text + (p.truncated ? '\n…' : ''); // textContent: a file's words never become markup
        panel.append(pre);
      } else if (p?.kind === 'image') {
        if (p.data) { const img = h('img', 'fd-img'); img.alt = e.name; img.src = `data:${p.mime};base64,${p.data}`; panel.append(img); }
        else panel.append(h('div', 'fd-meta', tp('Too large to show')));
      } else if (p?.kind === 'none') panel.append(h('div', 'fd-meta', tp('No preview for this kind of file')));
      const btn = (label, fn) => { const b = h('button', 'pb', label); b.addEventListener('click', fn); return b; };
      panel.append(h('div', 'fd-actions',
        btn(tp('Back'), () => { haptic(); up(); }),
        btn(tp('Read'), () => read(e)),
        btn(tp('Open on PC'), () => act(e, 'open', tp('Opening on the computer'))),
        btn(tp('Run'), () => act(e, 'execute', tp('Started on the computer')))));
    };

    render();
    load();
    return { update() {} };
  },
};
