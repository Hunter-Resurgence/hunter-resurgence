// Sets the page language (the launcher's host page is static).
export function setLang(code) {
    document.documentElement.lang = code;
}

// True for a background tab or a minimized launcher (it hides its page control); a window that is only covered is not hidden.
export function hidden() {
    return document.hidden;
}

// Calls ref.PageShown() once, when the page is not hidden any more; a ref that is gone by then is ignored.
export function onceVisible(ref) {
    const h = () => {
        if (document.hidden) return;
        document.removeEventListener('visibilitychange', h);
        ref.invokeMethodAsync('PageShown').catch(() => { });
    };
    document.addEventListener('visibilitychange', h);
    h();
}

// /statistics: the chart is drawn for its own width; a coarse pointer spaces its marks wider
export function watchWidth(el, ref) {
    let last = 0;
    new ResizeObserver(() => {
        const width = Math.round(el.clientWidth);
        if (width && width !== last) ref.invokeMethodAsync('Sized', last = width, matchMedia('(pointer:coarse)').matches).catch(() => {});
    }).observe(el);
}

// /statistics on a narrow screen: the list and the entry replace each other, so the list's scroll place is taken before a row is opened.
// The arrow keys read a chart's days ([data-arrows]) instead of scrolling; a combobox ("updown") keeps the others for its cursor.
let listTop = 0;
const narrow = () => matchMedia('(max-width:999px)').matches;
export function statsInit(root) {
    root.addEventListener('click', (e) => { if (narrow() && e.target.closest('.row')) listTop = scrollY; });
    root.addEventListener('keydown', (e) => {
        const arrows = e.target.closest('[data-arrows]')?.dataset.arrows;
        if (arrows && (arrows === 'all' ? /^(Arrow|Home|End|Page)/ : /^Arrow(Up|Down)$/).test(e.key)) e.preventDefault();
    });
}

// after another entry or comparison: the result is brought into view (a narrow screen starts it at the top and gives the list its place back), then focused
export function statsMoved(root, fromDetail, detail, focus) {
    if (narrow()) window.scrollTo(0, fromDetail && !detail ? listTop : 0);
    else {
        const panel = root.querySelector('.detail')?.getBoundingClientRect();
        if (panel && (panel.top < 0 || panel.top > innerHeight / 2)) root.querySelector('.detail').scrollIntoView({ block: 'start' });
    }
    root.querySelector(focus)?.focus({ preventScroll: true });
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
// Known limit: with 'always open' ticked in the browser, a launcher whose window needs more than 2 s to appear starts, yet the page goes to the download page too:
// it cannot tell that apart from a missing launcher.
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

// the launcher's "server not reachable" notice asks again at once when the window gets the focus back
export function watchFocus(ref) {
    const asked = () => ref.invokeMethodAsync('Focused');
    window.addEventListener('focus', asked);
    return { stop: () => window.removeEventListener('focus', asked) };
}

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
    if (!el.contains(document.activeElement) || document.activeElement === el) {  // a closed list's chosen entry can't take it
        const to = el.querySelector('[autofocus]:not([popover] *)');
        to?.focus(to.hasAttribute('data-ring') ? {} : { focusVisible: false });  // data-ring: the browser decides, a ring after keys
    }
}

// Without CSS anchor positioning (Chromium before 125, an old WebView2) the browser centres a popover: one marked data-at-button
// opens under its button's right edge instead, or above it when there is no room below. It does not follow its button, so scrolling or
// resizing closes it: it must not stay beside another row.
if (globalThis.CSS?.supports('top: anchor(bottom)') === false) {  // the tests import this file without a browser
    document.addEventListener('toggle', (e) => {
        const list = e.target;
        if (e.newState !== 'open' || !list.matches('[data-at-button]')) return;
        const at = document.querySelector(`[popovertarget="${list.id}"]`).getBoundingClientRect();
        const height = list.offsetHeight;
        const top = at.bottom + 4 + height > innerHeight ? at.top - 4 - height : at.bottom + 4;
        Object.assign(list.style, { inset: 'auto', margin: '0', left: `${at.right - list.offsetWidth}px`, top: `${top}px` });
    }, true);
    const close = (e) => {
        for (const list of document.querySelectorAll('[data-at-button]:popover-open')) if (e.target !== list) list.hidePopover();
    };
    document.addEventListener('scroll', close, true);
    addEventListener('resize', close);
}

// Scrolls the pack of the missions page (data-pack) into view, once it is open.
export function scrollToPack(id) {
    requestAnimationFrame(() => document.querySelector(`[data-pack="${id}"]`)?.scrollIntoView({ block: 'start' }));
}

// Brings a <details> that was just opened to the top of its scroll box; closing it moves nothing.
export function showOpened(el) {
    if (el?.open) el.scrollIntoView({ block: 'start' });
}

// Takes a file made in the app (a stream from the server side) into the browser; returns the address `save` saves it from.
let last = {};
export async function receive(stream, number) {
    const mine = last = { number, outcome: null };
    try {
        // a Blob as it arrives: one block of the whole file and a copy of that would take twice its size, and end at about 2 GB
        return mine.outcome = URL.createObjectURL(await new Response(await stream.stream()).blob());
    } catch (e) {
        mine.outcome = '';
        throw e;
    }
}

// What came of the `receive` of that number: null while it works (or when it never got here), '' when it failed, else the file's address.
// A lost connection takes the answer with it, so the app asks.
export const received = number => last.number === number ? last.outcome : null;

// Gives `element` the focus when nothing has it (what had it was removed).
export function refocus(element) {
    if (document.activeElement === document.body) element?.focus({ preventScroll: true });
}

// Saves what `receive` took as `name` and lets go of it; with no name (only part of the file came) it only lets go.
export function save(url, name) {
    if (name) {
        const a = document.createElement('a');
        a.href = url;
        a.download = name;
        a.click();
    }
    URL.revokeObjectURL(url);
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
        // at an end of the range its zoom button goes off, and the focus it had would drop out of the map (and its window, which then misses Escape)
        if ((s <= 1 || s >= +map.dataset.m) && document.activeElement?.closest('.zoom') && map.contains(document.activeElement)) map.focus({ preventScroll: true });
    };
    // the scale after a key: a step of .5, or x1.5 with a world view, where the reserve's scale w is a stop on the way
    const stepped = (s, up) => {
        const w = +map.dataset.w;
        if (!w) return s + (up ? .5 : -.5);
        const next = up ? s * 1.5 : s / 1.5;
        return Math.abs(next - w) <= w * .01 || (up ? s < w && next > w : s > w && next < w) ? w : next;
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

// The harvest card (#1961, free placement and look #1994): one painter draws it on the canvas over the picture in the viewer and, at the picture's own size, into the file of "Download with info", so the two look the same.
// card = the player's settings (fields are already in `lines`), lines = [{key, label, value}] in their order, mark = the server mark's text or null. Sizes are fractions of the width.
// `planCard` is the arithmetic alone and is `HarvestCardPainter.Plan` of the server, line for line (a test compares their numbers): the share link's picture is drawn from the same settings.
const CARD_FONT = 'Roboto, "Open Sans", Arial, sans-serif';

function rgba(hex, a) {
    const n = parseInt(hex.slice(1), 16);
    return `rgba(${n >> 16}, ${n >> 8 & 255}, ${n & 255}, ${a})`;
}

// the card's items measured at the text size u: measure(text, size, weight) is a text's width
function layoutCard(r, card, lines, mark, u, measure) {
    const pad = card.pad * u, line = u * 1.4, margin = u * .9, gapH = (1.4 + card.gap) * u, gapV = card.gap * u, band = card.place === 'band';
    const maxW = band ? r.w - 2 * pad : card.layout === 'line' ? r.w - 2 * margin - 2 * pad : r.w * .62 - 2 * pad;
    // an item is a label and its value with their widths; the species stands bigger and has no label; a field may be shown as its value alone
    const items = lines.map(l => {
        const species = l.key === 'species', label = species || card.bare.includes(l.key) ? '' : l.label;
        const lw = label === '' ? 0 : measure(label, u, 400) + u * .4;
        const vw = Math.max(1, Math.min(measure(l.value, species ? u * 1.25 : u, 500), maxW - lw));
        return { species, accent: card.accented.includes(l.key), text: label, value: l.value, lw, w: lw + vw, vw, h: species ? line * 1.25 : line };
    });
    if (mark) { const w = measure(mark, u * .8, 400); items.push({ mark: true, accent: true, value: mark, lw: 0, vw: w, w, h: line * .8 }); }
    if (card.layout === 'column') return { pad, margin, gapH, gapV, items, need: Math.max(...items.map(i => i.w)) + 2 * pad, w: Math.max(...items.map(i => i.w)) + 2 * pad, h: items.reduce((t, i) => t + i.h, 0) + gapV * (items.length - 1) + 2 * pad };
    // the items flow across the card and wrap (one line: they do not); the mark ends the last row
    const rows = [[]];
    let x = 0;
    for (const it of items) {
        if (card.layout === 'lines' && x > 0 && x + it.w > maxW) { rows.push([]); x = 0; }
        rows.at(-1).push(it); x += it.w + gapH;
    }
    const rowsWidth = Math.max(...rows.map(row => row.reduce((t, i) => t + i.w, 0) + gapH * (row.length - 1)));
    return { pad, margin, gapH, gapV, items, rows, need: rowsWidth + 2 * pad, w: band ? r.w : rowsWidth + 2 * pad, h: rows.reduce((t, row) => t + Math.max(...row.map(i => i.h)), 0) + gapV * (rows.length - 1) + 2 * pad };
}

// where the card's box and every text go in r = {x, y, w, h} (the picture's rectangle in canvas pixels); null when there is nothing to draw.
// `move` says how a free card is dragged: its box is at x0 + card.x * aw, y0 + card.y * ah.
export function planCard(r, card, lines, mark, measure) {
    if (!lines.length && !mark) return null;
    // the size is a fraction of the picture's width, then made smaller until the card fits the picture too (a very wide picture, a one-line card)
    const band = card.place === 'band';
    let u = r.w * card.size, L = layoutCard(r, card, lines, mark, u, measure);
    for (let i = 0; i < 8; i++) {
        const tooTall = L.h > r.h * .9 ? r.h * .9 / L.h : 1, room = band ? r.w : r.w - 2 * L.margin, tooWide = L.need > room ? room / L.need : 1;
        if (tooTall === 1 && tooWide === 1) break;
        u *= Math.max(.5, Math.min(tooTall, tooWide) * .98); L = layoutCard(r, card, lines, mark, u, measure);
    }
    const { pad, margin } = L;
    const aw = Math.max(0, r.w - 2 * margin - L.w), ah = Math.max(0, r.h - 2 * margin - L.h);
    // X and Y are 0 to 1 across the room the card has inside the picture's margins
    const box = band ? { x: r.x, y: r.y + card.y * Math.max(0, r.h - L.h), w: r.w, h: L.h, r: 0 }
        : { x: r.x + margin + card.x * aw, y: r.y + margin + card.y * ah, w: L.w, h: L.h, r: card.radius * u };
    const texts = [];
    const add = (it, x, y) => {
        if (it.text) texts.push({ t: it.text, x, y, size: u, w: 400, accent: false, a: .8, mw: null });
        texts.push({ t: it.value, x: x + it.lw, y, size: it.mark ? u * .8 : it.species ? u * 1.25 : u, w: it.mark ? 400 : 500, accent: it.accent, a: 1, mw: it.vw });
    };
    let y = box.y + pad;
    if (L.rows) for (const row of L.rows) {
        const rh = Math.max(...row.map(i => i.h));
        let px = box.x + pad;
        for (const it of row) { add(it, px, y + rh * .75); px += it.w + L.gapH; }
        y += rh + L.gapV;
    } else for (const it of L.items) { add(it, box.x + pad, y + it.h * .75); y += it.h + L.gapV; }
    return { u, box, texts, shadow: card.shadow ? { dx: u * .05, dy: u * .08, blur: u * .3 } : null, move: band ? { x0: r.x, y0: r.y, aw: 0, ah: Math.max(0, r.h - L.h) } : { x0: r.x + margin, y0: r.y + margin, aw, ah } };
}

function paintCard(ctx, r, card, lines, mark) {
    const measure = (text, size, weight) => { ctx.font = `${weight} ${size}px ${CARD_FONT}`; return ctx.measureText(text).width; };
    const plan = planCard(r, card, lines, mark, measure);
    if (!plan) return null;
    const { box } = plan;
    ctx.fillStyle = rgba(card.colors.bg, card.opacity);
    if (box.r > 0) { ctx.beginPath(); ctx.roundRect(box.x, box.y, box.w, box.h, box.r); ctx.fill(); } else ctx.fillRect(box.x, box.y, box.w, box.h);
    ctx.textBaseline = 'alphabetic';
    if (plan.shadow) { ctx.shadowColor = 'rgba(0, 0, 0, .75)'; ctx.shadowOffsetX = plan.shadow.dx; ctx.shadowOffsetY = plan.shadow.dy; ctx.shadowBlur = plan.shadow.blur; }
    for (const t of plan.texts) {
        ctx.font = `${t.w} ${t.size}px ${CARD_FONT}`;
        ctx.globalAlpha = t.a;
        ctx.fillStyle = t.accent ? card.colors.accent : card.colors.fg;
        if (t.mw === null) ctx.fillText(t.t, t.x, t.y); else ctx.fillText(t.t, t.x, t.y, t.mw);
    }
    ctx.globalAlpha = 1;
    ctx.shadowColor = 'transparent';
    return plan;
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
// While the card is edited, `handle` (a focusable box over the card) follows it and moves it: dragged with a mouse or a finger, or with the arrow keys while it has the focus. The new place is told to `dotnet` (`CardMoved`) once it settles.
export async function drawCard(canvas, card, lines, mark, handle, dotnet) {
    await cardFonts();
    const img = canvas.closest('.video')?.querySelector('.frame img');
    if (img && !img.complete) { img.addEventListener('load', () => drawCard(canvas, card, lines, mark, handle, dotnet), { once: true }); return; }
    const state = { img, card, lines, mark, handle, plan: null };
    cards.set(canvas, state);
    measure(canvas, state);
    watch(canvas);
    if (handle && !bound.has(handle)) { bound.add(handle); bindHandle(canvas, handle, dotnet); }
}

// The canvas takes the size the page gives it, and the card its place on it.
function measure(canvas, state) {
    const { img } = state, r = canvas.getBoundingClientRect(), k = window.devicePixelRatio || 1;
    canvas.width = Math.round(r.width * k); canvas.height = Math.round(r.height * k);
    state.own = img?.naturalWidth && img.naturalHeight ? contained(canvas.width, canvas.height, img.naturalWidth, img.naturalHeight) : { x: 0, y: 0, w: canvas.width, h: canvas.height };
    redraw(canvas, state);
}

// A window that changes size changes the picture's: the card is drawn anew. The observer goes with the canvas (the viewer closed, or another picture).
function watch(canvas) {
    if (watched.has(canvas)) return;
    watched.add(canvas);
    const seen = new ResizeObserver(() => {
        if (!canvas.isConnected) seen.disconnect();
        else if (canvas.getBoundingClientRect().width) measure(canvas, cards.get(canvas));
    });
    seen.observe(canvas);
}

const cards = new WeakMap(), bound = new WeakSet(), watched = new WeakSet();

function redraw(canvas, state) {
    const ctx = canvas.getContext('2d');
    ctx.clearRect(0, 0, canvas.width, canvas.height);
    state.plan = paintCard(ctx, state.own, state.card, state.lines, state.mark);
    const { handle, plan } = state, k = canvas.width / canvas.getBoundingClientRect().width;
    if (!handle) return;
    handle.hidden = !plan;
    if (handle.hidden) return;
    const { x, y, w, h } = plan.box;
    Object.assign(handle.style, { left: `${canvas.offsetLeft + x / k}px`, top: `${canvas.offsetTop + y / k}px`, width: `${w / k}px`, height: `${h / k}px` });
}

function bindHandle(canvas, handle, dotnet) {
    const clamp = v => Math.min(1, Math.max(0, v));
    let drag = null, timer = 0;
    const put = (x, y) => { const s = cards.get(canvas); s.card = { ...s.card, x: clamp(x), y: clamp(y) }; redraw(canvas, s); };
    const settle = () => { const { x, y } = cards.get(canvas).card; dotnet?.invokeMethodAsync('CardMoved', x, y); };
    handle.addEventListener('pointerdown', (e) => {
        if (!e.isPrimary || e.button) return;
        const { x, y } = cards.get(canvas).card;
        drag = { px: e.clientX, py: e.clientY, x, y };
        handle.setPointerCapture(e.pointerId);
        handle.classList.add('dragging');
        e.preventDefault();
        handle.focus();
    });
    handle.addEventListener('pointermove', (e) => {
        if (!drag) return;
        const { move } = cards.get(canvas).plan, k = canvas.width / canvas.getBoundingClientRect().width;
        put(move.aw ? drag.x + (e.clientX - drag.px) * k / move.aw : drag.x, move.ah ? drag.y + (e.clientY - drag.py) * k / move.ah : drag.y);
    });
    const end = () => { if (!drag) return; drag = null; handle.classList.remove('dragging'); settle(); };
    handle.addEventListener('pointerup', end);
    handle.addEventListener('pointercancel', end);
    // an arrow moves the card by 1 % of the room it has, shift by 5 %; the viewer's own arrows (next and previous picture) do not see these
    handle.addEventListener('keydown', (e) => {
        const by = e.shiftKey ? .05 : .01, move = { ArrowLeft: [-by, 0], ArrowRight: [by, 0], ArrowUp: [0, -by], ArrowDown: [0, by] }[e.key];
        if (!move || e.ctrlKey || e.altKey || e.metaKey) return;
        e.preventDefault(); e.stopPropagation();
        const { x, y, place } = cards.get(canvas).card;
        put(place === 'band' ? x : x + move[0], y + move[1]);
        clearTimeout(timer);
        timer = setTimeout(settle, 400);
    });
}

// the pictures the download takes: more pixels than the 8K pictures the server accepts (33 million) is refused before a second full-size surface is made
const CARD_MAX_PIXELS = 40000000;

// Saves the picture at its full size with the card drawn in, as a JPEG; the picture is read again from its link (a display link is public and allows any origin), the stored one is never changed.
// The viewer's own <img> of that link, already loaded, says the size before the second decode (a restored PNG or WebP too); the size after the decode is checked as well.
export async function downloadCard(url, name, card, lines, mark, cardCanvas) {
    await cardFonts();
    const img = cardCanvas?.closest('.video')?.querySelector('.frame img');
    if (img?.complete && img.src === new URL(url, document.baseURI).href && img.naturalWidth * img.naturalHeight > CARD_MAX_PIXELS) throw new Error('picture too large');
    const response = await fetch(url, { credentials: 'omit' });
    if (!response.ok) throw new Error(`picture ${response.status}`);
    const picture = await createImageBitmap(await response.blob());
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
