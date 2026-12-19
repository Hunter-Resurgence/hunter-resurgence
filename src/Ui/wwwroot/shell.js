// Sets the page language (the launcher's host page is static).
export function setLang(code) {
    document.documentElement.lang = code;
}

// #1171: true while a game the launcher started runs (Routes.razor); theme.css then stops every CSS animation of the page.
export function gameRunning(on) {
    document.documentElement.classList.toggle('game-running', on);
}

// #1289: a tab or pill link, or a season select, marked [data-keep-scroll] keeps the scroll position of the navigation it starts.
// Blazor's router scrolls to the top (window.scrollTo(0, 0)) after the render of every navigation to another path. The click or change saves scrollY
// and the path it leads to (a link's own; a select does not know it: the first navigation after it, within the same first path segment, names it); that
// navigation's reset then goes to the saved position, and while its page loads taller (data arriving after the first render) the position is put back. The claim has no timer: it ends
// when the history gets another path (any other navigation, or a redirect), on back/forward and on the wheel, a key, a touch or a press, so a link to
// another page and the store's own reset to the top work as before.
let keep = null, to = '';
const scrollTo = window.scrollTo.bind(window);
window.scrollTo = (...args) => scrollTo(...(keep != null && args.length === 2 && args[0] === 0 && args[1] === 0 ? [0, keep] : args));
for (const m of ['pushState', 'replaceState']) {
    const set = history[m].bind(history);
    history[m] = (...args) => {
        if (keep != null && args[2] != null) {
            const path = new URL(args[2], location.href).pathname;
            if (to ? path !== to : path.split('/')[1] !== location.pathname.split('/')[1]) keep = null;
            else to ||= path;
        }
        return set(...args);
    };
}
new ResizeObserver(() => { if (keep != null && window.scrollY < keep) scrollTo(0, keep); }).observe(document.documentElement);
const drop = () => { keep = null; };
addEventListener('popstate', drop);
for (const type of ['wheel', 'touchstart', 'keydown', 'pointerdown']) document.addEventListener(type, drop, { capture: true, passive: true });
// a link claims on its click, a select when its value changes (opening it or picking the same value navigates nowhere, and the click on a select
// itself neither claims nor drops: Chromium sends one after the change); anything else drops the claim
const claim = (e) => {
    if (e.type === 'click' && e.target.closest?.('select')) return; // the click that follows a pick (Chromium: change, then click) must not undo it
    const el = e.target.closest?.(e.type === 'click' ? 'a[data-keep-scroll]' : 'select[data-keep-scroll]');
    keep = el ? window.scrollY : null;
    to = el?.pathname ?? '';
};
document.addEventListener('click', claim, true);
document.addEventListener('change', claim, true);

// Tells the shell when the page is scrolled past a threshold (quick-nav); throttled like the old interface (25 ms).
let handler;

export function watchScroll(ref, threshold) {
    let past = false, wait = false;
    handler = () => {
        if (wait) return;
        wait = true;
        setTimeout(() => {
            wait = false;
            const now = window.scrollY > threshold;
            if (now !== past) { past = now; ref.invokeMethodAsync('Scrolled', now); }
        }, 25);
    };
    window.addEventListener('scroll', handler, { passive: true });
}

export function unwatchScroll() {
    window.removeEventListener('scroll', handler);
    document.removeEventListener('keyup', keys);
    document.removeEventListener('click', launch, true);
}

// "Hunt now" (a link with data-launch="<link of the launcher>", href /download): on Windows it opens the launcher's link and stays on the page.
// A page can't ask whether the link is registered, so if neither the window blurred nor the page hid within 2 s (the browser's prompt or the
// launcher's window took the focus), the launcher is not installed and the page goes to the href. Elsewhere, and with a modified click, the href works as usual.
// Capture phase: Blazor's own link handling must see a click that was already handled.
function launch(e) {
    const a = e.target.closest?.('a[data-launch]');
    if (!a || e.button || e.ctrlKey || e.shiftKey || e.altKey || e.metaKey || !/Windows NT/.test(navigator.userAgent)) return;
    e.preventDefault();
    let opened = false;
    const seen = () => { opened = true; };
    window.addEventListener('blur', seen);
    document.addEventListener('visibilitychange', seen);
    // in a hidden frame: Firefox shows an error page when a top-level address has no application, a frame stays silent
    const frame = Object.assign(document.createElement('iframe'), { hidden: true, src: a.dataset.launch });
    const here = location.href;
    document.body.append(frame);
    setTimeout(() => {
        frame.remove();
        window.removeEventListener('blur', seen);
        document.removeEventListener('visibilitychange', seen);
        if (!opened && location.href === here) location.assign(a.href);
    }, 2000);
}

export function watchLaunch() {
    document.addEventListener('click', launch, true);
}

// Ctrl+D in the launcher window opens or closes the developer tools, as the old launcher did (on key up); calls ref.DevTools().
let keys;

export function watchKeys(ref) {
    keys = (e) => { if (e.ctrlKey && e.key.toLowerCase() === 'd') ref.invokeMethodAsync('DevTools'); };
    document.addEventListener('keyup', keys);
}

// Calls ref.Moved() once, at the next mouse move; returns what cancels the wait.
export function onceMouse(ref) {
    const h = () => { document.removeEventListener('mousemove', h); ref.invokeMethodAsync('Moved'); };
    document.addEventListener('mousemove', h);
    return () => document.removeEventListener('mousemove', h);
}

// Calls ref.Dismiss() once, at the next click anywhere (capture phase: the click still does what it was for); a ref that is gone by then is ignored.
export function onceClick(ref) {
    document.addEventListener('click', () => ref.invokeMethodAsync('Dismiss').catch(() => { }), { capture: true, once: true });
}

// Opens or closes the modal host's <dialog>. Modal: the page behind is inert and focus stays inside. Escape does nothing, as in the old app
// (a dialog that wants it handles the key itself); a browser that closes the dialog anyway after repeated Escape gets it opened again.
// Called after every render of the host: once the content is there and nothing inside has focus, the [autofocus] element gets it (no ring).
// closeOnBackdrop: a click on the dialog itself (its backdrop, not its content) calls ref.Dismiss().
export function dialog(el, want, modal, ref, closeOnBackdrop) {
    const show = () => (el.dataset.modal ? el.showModal() : el.show());
    el.oncancel = (e) => e.preventDefault();
    el.onclick = (e) => { if (closeOnBackdrop && e.target === el) ref.invokeMethodAsync('Dismiss'); };
    el.onclose = () => { if (el.dataset.want) show(); };
    if (el.open && (el.dataset.modal === '1') !== modal) { delete el.dataset.want; el.close(); }
    el.dataset.modal = modal ? '1' : '';
    if (!want) { delete el.dataset.want; if (el.open) el.close(); return; }
    el.dataset.want = '1';
    if (!el.open) show();
    if (!el.contains(document.activeElement) || document.activeElement === el) el.querySelector('[autofocus]')?.focus({ focusVisible: false });
}

// Scrolls the pack of the missions page (data-pack) into view, once it is open.
export function scrollToPack(id) {
    requestAnimationFrame(() => document.querySelector(`[data-pack="${id}"]`)?.scrollIntoView({ block: 'start' }));
}

// Saves a file made in the app through the browser (a stream from the server side).
export async function save(name, stream) {
    const a = document.createElement('a');
    a.href = URL.createObjectURL(new Blob([await stream.arrayBuffer()]));
    a.download = name;
    a.click();
    URL.revokeObjectURL(a.href);
}

// Closes the popover with the given id (the friends list after "Send message").
export function hidePopover(id) {
    document.getElementById(id)?.hidePopover();
}

// Opens the popover with the given id again if the browser closed it (the friends list after a dialog took the focus).
export function showPopover(id) {
    const el = document.getElementById(id);
    if (el && !el.matches(':popover-open')) el.showPopover();
}

// True the first time this browser asks for the cookie `name`, which it then sets for a year (the backup tool dialog opens once).
export function firstTime(name) {
    if (document.cookie.split('; ').some((c) => c.startsWith(name + '='))) return false;
    document.cookie = `${name}=1; max-age=31536000; path=/; samesite=lax; secure`;
    return true;
}

// Copies text to the clipboard (the Steam launch option line).
export function copy(text) {
    return navigator.clipboard.writeText(text);
}

// The visitor's own time zone (a tz database name), for the times a server-side page prints; empty when the browser has none.
export function timeZone() {
    return Intl.DateTimeFormat().resolvedOptions().timeZone || '';
}

// The zones the browser knows, for the account's time zone setting (UTC is not always in the list).
export function timeZones() {
    const zones = Intl.supportedValuesOf ? Intl.supportedValuesOf('timeZone') : [];
    return zones.includes('UTC') ? zones : ['UTC', ...zones];
}

// Pan and zoom of a map with the zoom buttons (MapPlaceholder): drag (mouse, pen, one finger), wheel around the cursor, arrow keys and +/- while the map has focus.
// The view lives in map.dataset (s: scale 1..m, x/y: pan in percent of the map, applied before the scale; the picture's edge can't pass the map's edge)
// and the plane is moved at once (its css variables --s, --x, --y: the css lays the plane out at the scale and eases the change, so a zoom is never a scaled raster); ref.View(s, x, y) tells the component where a gesture ended (a round trip per pointer move would lag on the website).
// A map with a world view (w: the scale at which the reserve's picture fills the map, c: the pan that centres it) is the world picture at scale 1; the keys step by x1.5 with w as a stop,
// and a step in from below w moves the view to c on the way.
// The css keeps the markers' screen size from --s.
export function panZoom(map, ref) {
    const plane = map.querySelector('.plane');
    let down, moved, wait;
    const get = () => ({ s: +map.dataset.s, x: +map.dataset.x, y: +map.dataset.y });
    const ratio = +(map.dataset.r || 1); // the map's height over the plane's: a wide map shows a strip of its square picture
    // the plane's size at the scale 1: the map's, or a square of the map's width in a wide map (the plane itself is laid out at the scale)
    const base = () => { const r = map.getBoundingClientRect(); return [r.width, ratio < 1 ? r.width : r.height]; };
    const set = (s, x, y) => {
        s = Math.min(+map.dataset.m, Math.max(1, s));
        const limit = 50 * (s - 1) / s, limitY = 50 * (1 - ratio / s);
        x = Math.min(limit, Math.max(-limit, x));
        y = Math.min(limitY, Math.max(-limitY, y));
        Object.assign(map.dataset, { s, x, y });
        plane.style.setProperty('--s', s);
        plane.style.setProperty('--x', x + '%');
        plane.style.setProperty('--y', y + '%');
    };
    // the scale after a key: a step of .5, or x1.5 with a world view, where the reserve's scale w is a stop on the way
    const stepped = (s, up) => {
        const w = +map.dataset.w;
        if (!w) return s + (up ? .5 : -.5);
        const next = up ? s * 1.5 : s / 1.5;
        return (up ? s < w && next > w : s > w && next < w) ? w : next;
    };
    const toward = (s, next, x, y) => {
        const w = +map.dataset.w, c = (map.dataset.c ?? '').split(',').map(Number);
        if (!w || s >= w || next <= s) return [x, y];
        const t = Math.log(Math.min(next, w) / s) / Math.log(w / s);
        return [x + (c[0] - x) * t, y + (c[1] - y) * t];
    };
    const sync = (delay) => {
        clearTimeout(wait);
        if (down?.drag) return; // the drag reports the view where it ends
        wait = setTimeout(() => { const v = get(); ref.invokeMethodAsync('View', v.s, v.x, v.y).catch(() => { }); }, delay);
    };

    // A press that moves less than 4 px stays a click (a marker is picked). Past that the map takes the pointer, and the click that ends the drag is swallowed.
    map.addEventListener('pointerdown', (e) => {
        moved = false;
        down = e.isPrimary && !e.button && !e.target.closest('.zoom') ? { id: e.pointerId, x: e.clientX, y: e.clientY, drag: false } : null;
    });
    map.addEventListener('pointermove', (e) => {
        if (!down || e.pointerId !== down.id) return;
        if (!down.drag) {
            if (Math.hypot(e.clientX - down.x, e.clientY - down.y) < 4) return;
            down.drag = moved = true;
            clearTimeout(wait);
            map.setPointerCapture(e.pointerId);
            map.classList.add('dragging');
        }
        const v = get(), [w, h] = base();
        set(v.s, v.x + (e.clientX - down.x) / (w * v.s) * 100, v.y + (e.clientY - down.y) / (h * v.s) * 100);
        down.x = e.clientX;
        down.y = e.clientY;
    });
    const end = (e) => {
        if (!down || e.pointerId !== down.id) return;
        const dragged = down.drag;
        down = null;
        map.classList.remove('dragging');
        if (!dragged) return;
        sync(0);
        setTimeout(() => { moved = false; }, 0); // a drag that ends without a click must not swallow the next one (a key press on a marker)
    };
    map.addEventListener('pointerup', end);
    map.addEventListener('pointercancel', end);
    map.addEventListener('click', (e) => { if (moved) { moved = false; e.stopPropagation(); e.preventDefault(); } }, true);
    map.addEventListener('dragstart', (e) => e.preventDefault()); // a marker's picture is not dragged away with the pointer

    // Not passive: the page must not scroll while the wheel is on the map.
    map.addEventListener('wheel', (e) => {
        e.preventDefault();
        const r = map.getBoundingClientRect(), v = get();
        const dy = e.deltaY * (e.deltaMode === 1 ? 33 : e.deltaMode === 2 ? 400 : 1);
        const s = Math.min(+map.dataset.m, Math.max(1, v.s * Math.exp(-dy * .002)));
        const [w, h] = base();
        const px = (e.clientX - r.left - r.width / 2) / w * 100, py = (e.clientY - r.top - r.height / 2) / h * 100;
        // the point under the cursor stays under it: its screen place is 50 + s * (its place on the plane - 50 + pan)
        set(s, v.x + px * (1 / s - 1 / v.s), v.y + py * (1 / s - 1 / v.s));
        sync(150);
    }, { passive: false });

    map.addEventListener('keydown', (e) => {
        if (e.ctrlKey || e.altKey || e.metaKey) return;
        const v = get(), step = 10 / v.s;
        const pan = { ArrowLeft: [step, 0], ArrowRight: [-step, 0], ArrowUp: [0, step], ArrowDown: [0, -step] }[e.key];
        const zoom = { '+': true, '=': true, '-': false, '_': false }[e.key];
        if (!pan && zoom === undefined) return;
        e.preventDefault();
        const next = zoom === undefined ? v.s : stepped(v.s, zoom), [x, y] = zoom ? toward(v.s, next, v.x, v.y) : [v.x, v.y];
        set(next, x + (pan?.[0] ?? 0), y + (pan?.[1] ?? 0));
        sync(150);
    });
}

// The harvest card (#1961): one painter draws it on the canvas over the picture in the viewer and, at the picture's own size, into the file of "Download with info", so the two look the same.
// card = the player's settings (fields are already in `lines`), lines = [{key, label, value}] in their order, mark = the server mark's text or null. Sizes are fractions of the width.
const CARD_FONT = 'Roboto, "Open Sans", Arial, sans-serif';
const CARD_SIZE = { small: .0155, medium: .0195, large: .025 };

function rgba(hex, a) {
    const n = parseInt(hex.slice(1), 16);
    return `rgba(${n >> 16}, ${n >> 8 & 255}, ${n & 255}, ${a})`;
}

// the card's items measured at the text size u, and how they sit in the rectangle of the picture: r = {x, y, w, h} in canvas pixels
function layoutCard(ctx, r, card, lines, mark, u) {
    const pad = u * .8, line = u * 1.4, band = card.place.endsWith('band'), maxW = band ? r.w - 2 * pad : r.w * .62 - 2 * pad;
    const label = `400 ${u}px ${CARD_FONT}`, value = `500 ${u}px ${CARD_FONT}`, head = `500 ${u * 1.25}px ${CARD_FONT}`, small = `400 ${u * .8}px ${CARD_FONT}`;
    // an item is [label, value] with its widths; the species stands without its label, bigger, in the accent colour
    const items = lines.map(l => {
        const species = l.key === 'species';
        ctx.font = label; const lw = species ? 0 : ctx.measureText(l.label).width + u * .4;
        ctx.font = species ? head : value; const vw = Math.min(ctx.measureText(l.value).width, maxW - lw);
        return { species, text: species ? '' : l.label, value: l.value, lw, w: lw + vw, vw, h: species ? line * 1.25 : line };
    });
    if (mark) { ctx.font = small; const w = ctx.measureText(mark).width; items.push({ mark: true, value: mark, lw: 0, vw: w, w, h: line * .8 }); }
    const fonts = { label, value, head, small };
    if (band) {
        // the items flow across the band and wrap; the mark ends the last row
        const rows = [[]];
        let x = 0;
        for (const it of items) {
            if (x > 0 && x + it.w > maxW) { rows.push([]); x = 0; }
            rows.at(-1).push(it); x += it.w + u * 1.4;
        }
        return { u, pad, items, rows, fonts, w: r.w, h: rows.reduce((t, row) => t + Math.max(...row.map(i => i.h)), 0) + 2 * pad };
    }
    return { u, pad, items, fonts, w: Math.max(...items.map(i => i.w)) + 2 * pad, h: items.reduce((t, i) => t + i.h, 0) + 2 * pad };
}

function paintCard(ctx, r, card, lines, mark) {
    if (!lines.length && !mark) return;
    // the size is a fraction of the picture's width, then made smaller until the card fits the picture's height too (a very wide picture)
    let u = r.w * (CARD_SIZE[card.size] ?? CARD_SIZE.medium), L = layoutCard(ctx, r, card, lines, mark, u);
    for (let i = 0; i < 8 && L.h > r.h * .9; i++) { u *= Math.max(.5, r.h * .9 / L.h * .98); L = layoutCard(ctx, r, card, lines, mark, u); }
    const { pad, items, rows, fonts } = L;
    const draw = (it, x, y) => {
        ctx.textBaseline = 'alphabetic';
        if (it.text) { ctx.font = fonts.label; ctx.globalAlpha = .8; ctx.fillStyle = card.colors.fg; ctx.fillText(it.text, x, y); ctx.globalAlpha = 1; }
        ctx.font = it.mark ? fonts.small : it.species ? fonts.head : fonts.value;
        ctx.fillStyle = it.species || it.mark ? card.colors.accent : card.colors.fg;
        ctx.fillText(it.value, x + it.lw, y, it.vw);
    };
    ctx.fillStyle = rgba(card.colors.bg, card.opacity);
    if (rows) {
        const top = card.place === 'top-band' ? r.y : r.y + r.h - L.h;
        ctx.fillRect(r.x, top, r.w, L.h);
        let y = top + pad;
        for (const row of rows) {
            const rh = Math.max(...row.map(i => i.h));
            let px = r.x + pad;
            for (const it of row) { draw(it, px, y + rh * .75); px += it.w + u * 1.4; }
            y += rh;
        }
    } else {
        const margin = u * .9;
        const x = card.place.endsWith('left') ? r.x + margin : r.x + r.w - margin - L.w, y = card.place.startsWith('top') ? r.y + margin : r.y + r.h - margin - L.h;
        ctx.beginPath(); ctx.roundRect(x, y, L.w, L.h, u * .5); ctx.fill();
        let py = y + pad;
        for (const it of items) { draw(it, x + pad, py + it.h * .75); py += it.h; }
    }
}

// a font that cannot be loaded (offline, blocked) is no reason to lose the card: the fallback fonts of CARD_FONT draw it
async function cardFonts() {
    try { await Promise.all(['400', '500'].map(w => document.fonts.load(`${w} 20px Roboto`))); } catch { }
}

// where a picture of nw x nh sits in a box of w x h with object-fit: contain
function contained(w, h, nw, nh) {
    const k = Math.min(w / nw, h / nh);
    return { x: (w - nw * k) / 2, y: (h - nh * k) / 2, w: nw * k, h: nh * k };
}

// Draws the card on its canvas, which lies over the viewer's picture box: the card sits on the picture's own rectangle in it (a 4:3 picture leaves bands at its sides).
export async function drawCard(canvas, card, lines, mark) {
    await cardFonts();
    const img = canvas.closest('.video')?.querySelector('.frame img');
    if (img && !img.complete) { img.addEventListener('load', () => drawCard(canvas, card, lines, mark), { once: true }); return; }
    const r = canvas.getBoundingClientRect(), k = window.devicePixelRatio || 1;
    canvas.width = Math.round(r.width * k); canvas.height = Math.round(r.height * k);
    const ctx = canvas.getContext('2d');
    ctx.clearRect(0, 0, canvas.width, canvas.height);
    const own = img?.naturalWidth && img.naturalHeight ? contained(canvas.width, canvas.height, img.naturalWidth, img.naturalHeight) : { x: 0, y: 0, w: canvas.width, h: canvas.height };
    paintCard(ctx, own, card, lines, mark);
}

// the pictures the download takes: more pixels than the 8K pictures the server accepts (33 million) is refused before a second full-size surface is made
const CARD_MAX_PIXELS = 40000000;

// the width times the height of a JPEG, read from its header (0: not a JPEG, or no size found)
function jpegPixels(buffer) {
    const v = new DataView(buffer);
    if (v.byteLength < 4 || v.getUint16(0) !== 65496) return 0;
    for (let i = 2; i + 9 < v.byteLength;) {
        if (v.getUint8(i) !== 255) return 0;
        const marker = v.getUint8(i + 1);
        // a start-of-frame marker (192 to 207, but not 196, 200 and 204) holds the height and the width
        if (marker >= 192 && marker <= 207 && marker !== 196 && marker !== 200 && marker !== 204) return v.getUint16(i + 5) * v.getUint16(i + 7);
        i += 2 + v.getUint16(i + 2);
    }
    return 0;
}

// Saves the picture at its full size with the card drawn in, as a JPEG; the picture is read again from its link (a display link is public and allows any origin), the stored one is never changed.
export async function downloadCard(url, name, card, lines, mark) {
    await cardFonts();
    const response = await fetch(url, { credentials: 'omit' });
    if (!response.ok) throw new Error(`picture ${response.status}`);
    const blob = await response.blob();
    if (jpegPixels(await blob.arrayBuffer()) > CARD_MAX_PIXELS) throw new Error('picture too large');
    const picture = await createImageBitmap(blob);
    let canvas;
    try {
        if (picture.width * picture.height > CARD_MAX_PIXELS) throw new Error('picture too large');
        canvas = document.createElement('canvas');
        canvas.width = picture.width; canvas.height = picture.height;
        const ctx = canvas.getContext('2d');
        ctx.drawImage(picture, 0, 0);
        picture.close();  // the decoded picture is not needed once it is on the canvas
        paintCard(ctx, { x: 0, y: 0, w: canvas.width, h: canvas.height }, card, lines, mark);
        const jpeg = await new Promise(done => canvas.toBlob(done, 'image/jpeg', .92));
        if (!jpeg) throw new Error('the picture could not be encoded');
        const a = document.createElement('a');
        a.href = URL.createObjectURL(jpeg);
        a.download = name;
        a.click();
        URL.revokeObjectURL(a.href);
    } finally {
        picture.close();
        if (canvas) canvas.width = canvas.height = 0;  // the full-size surface is released now, whatever happened
    }
}
