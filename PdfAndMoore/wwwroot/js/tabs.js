// Document tabs (v9.10): several documents open at once, one shown at a time.
// The rest of the app only ever looks at `state` (the document on screen), so switching tabs means:
// put away what belongs to this document (place on the page, zoom, undo steps...), then bring out the other one.
// Also "Full page": hide the menus and panels so the whole page fits on screen.
import { state, emit } from './state.js';
import { rebuild, setTool, setZoom, applyFit, hideSelectionMenu, readSpot, goToSpot } from './viewer.js';
import { el, icon, $, baseName } from './util.js';

const tabs = []; // { id, doc, view: { zoom, fitMode, spot, formMode, history, future }, full }
let active = null; // the tab on screen; null = the start screen
let nextId = 1;
let hooks = { canLeave: () => true, close: () => {}, save: () => {} };

const START = { page: 0, at: 0 };

export function initTabs(h) {
  hooks = { ...hooks, ...h };
  renderTabs();
}

export const openCount = () => tabs.length;
export const activeTab = () => active;
export const unsavedTabs = () => tabs.filter((t) => t.doc.dirty);

/** The tab that already has this file open, if any (Windows paths ignore upper/lower case). */
export function tabForPath(path) {
  const p = (path || '').toLowerCase();
  return p ? tabs.find((t) => (t.doc.path || '').toLowerCase() === p) || null : null;
}

/** Remember everything about the document on screen before something else is shown. */
function putAway() {
  // Finish anything being typed first, while its own document is still the open one.
  document.querySelectorAll('.note-popup').forEach((n) => {
    if (n.querySelector('textarea').value !== n.dataset.saved) n.querySelector('.btn-primary').click();
  });
  if (document.activeElement && document.activeElement !== document.body) document.activeElement.blur();
  hideSelectionMenu();
  setTool('select'); // a signature or box waiting for a click belongs to this document
  if (!active) return;
  active.view = {
    zoom: state.zoom,
    fitMode: state.fitMode,
    spot: readSpot(),
    formMode: state.formMode,
    history: state.history,
    future: state.future,
  };
}

function bringOut(tab, isNew = false) {
  active = tab;
  const v = tab ? tab.view : { zoom: state.zoom, fitMode: 'width', spot: START, formMode: 'fill', history: [], future: [] };
  if (tab && menuHidden() && !tab.full) {
    tab.full = { zoom: v.zoom, fitMode: v.fitMode, spot: v.spot };
    v.fitMode = 'page';
    v.spot = { page: v.spot.page, at: 0 };
  }
  state.doc = tab ? tab.doc : null;
  state.zoom = v.zoom;
  state.fitMode = v.fitMode;
  state.formMode = v.formMode;
  state.history = v.history;
  state.future = v.future;
  state.selectedAnnot = null;
  state.searchQuery = '';
  state.currentPage = v.spot.page;
  document.body.dataset.formMode = v.formMode;
  document.body.classList.toggle('no-doc', !tab);
  if (!tab) setMenuHidden(false); // the start screen always has its menus
  rebuild();
  emit('docswitch', { isNew });
  if (isNew) emit('docopen');
  if (tab) {
    applyFit();
    goToSpot(v.spot);
    emit('zoom', state.zoom);
  } else $('#viewer').scrollTop = 0;
  renderTabs();
}

/** Open a document in a new tab, next to the one on screen. */
export function addTab(doc) {
  putAway();
  const tab = { id: nextId++, doc, view: { zoom: 1, fitMode: 'width', spot: START, formMode: 'fill', history: [], future: [] } };
  tabs.splice(active ? tabs.indexOf(active) + 1 : tabs.length, 0, tab);
  bringOut(tab, true);
  return tab;
}

/** Show a tab (null = the start screen). Returns false if the app is in the middle of something. */
export function showTab(tab) {
  if (tab === active) return true;
  if (!hooks.canLeave()) return false;
  putAway();
  bringOut(tab);
  return true;
}

/** Next (1) or previous (-1) tab, going around at the ends. */
export function stepTab(dir) {
  if (!tabs.length) return;
  const i = active ? tabs.indexOf(active) : dir > 0 ? -1 : 0;
  showTab(tabs[(i + dir + tabs.length) % tabs.length]);
}

/** Take a tab away (after any "save changes?" question) and show its neighbor. */
export function removeTab(tab) {
  const i = tabs.indexOf(tab);
  if (i < 0) return;
  if (tab === active) {
    putAway();
    tabs.splice(i, 1);
    bringOut(tabs[i] || tabs[i - 1] || null);
  } else {
    tabs.splice(i, 1);
    renderTabs();
  }
  // Give back the memory the closed document used.
  for (const s of tab.doc.sources) Promise.resolve(s.pdf.destroy && s.pdf.destroy()).catch(() => {});
}

// ---------------------------------------------------------------------------
// The strip
// ---------------------------------------------------------------------------
const chips = new Map(); // tab -> its element. Kept (not rebuilt) so a click is never lost while something is being saved.

function makeChip(t) {
  const name = el('span', { class: 'doc-tab-name' });
  const dot = el('span', { class: 'doc-tab-dot', 'aria-label': 'unsaved changes' });
  const main = el('button', { class: 'doc-tab-main', role: 'tab', onclick: () => showTab(t) }, icon('picture_as_pdf'), name, dot);
  const x = el('button', { class: 'doc-tab-x', title: 'Close (Ctrl+W)', onclick: () => hooks.close(t) }, icon('close'));
  const root = el('div', { class: 'doc-tab' }, main, x);
  // The mouse wheel button closes a tab, like in a web browser.
  root.addEventListener('mousedown', (e) => e.button === 1 && e.preventDefault());
  root.addEventListener('auxclick', (e) => e.button === 1 && hooks.close(t));
  return { root, main, name, dot, x };
}

let shown = null; // the tab last scrolled into view
export function renderTabs() {
  const list = $('#tabList');
  if (!list) return;
  document.body.classList.toggle('has-tabs', tabs.length > 0);
  for (const [t, c] of chips) {
    if (tabs.includes(t)) continue;
    c.root.remove();
    chips.delete(t);
  }
  tabs.forEach((t, i) => {
    if (!chips.has(t)) chips.set(t, makeChip(t));
    const c = chips.get(t);
    const name = baseName(t.doc.name);
    c.name.textContent = name;
    c.dot.classList.toggle('hidden', !t.doc.dirty);
    c.root.title = (t.doc.path || t.doc.name) + (t.doc.dirty ? '\n(unsaved changes)' : '');
    c.root.classList.toggle('on', t === active);
    c.main.setAttribute('aria-selected', String(t === active));
    c.x.setAttribute('aria-label', `Close ${name}`);
    if (list.children[i] !== c.root) list.insertBefore(c.root, list.children[i] || null);
  });
  if (active && active !== shown) chips.get(active).root.scrollIntoView({ block: 'nearest', inline: 'nearest' });
  shown = active;
  $('#tabNew').classList.toggle('on', !active);
}

// ---------------------------------------------------------------------------
// Full page: hide the menus, tools and panels
// ---------------------------------------------------------------------------
export const menuHidden = () => document.body.classList.contains('menu-hidden');
let panelWasOpen = false;

export function setMenuHidden(hide) {
  if (hide === menuHidden() || (hide && !active)) return;
  const spot = active ? readSpot() : START;
  const body = document.body.classList;
  body.toggle('menu-hidden', hide);
  if (hide) {
    panelWasOpen = !body.contains('hide-panel');
    body.add('hide-panel');
    active.full = { zoom: state.zoom, fitMode: state.fitMode, spot };
    applyFit('page');
    goToSpot({ page: spot.page, at: 0 }); // the whole page, from its top edge
  } else {
    if (panelWasOpen) body.remove('hide-panel');
    // Every document goes back to the size it had before.
    for (const t of tabs) {
      if (!t.full) continue;
      const { zoom, fitMode, spot: before } = t.full;
      delete t.full;
      const now = t === active ? spot : t.view.spot;
      const back = now.page === before.page ? before : now; // same page: exactly where you were
      if (t !== active) Object.assign(t.view, { zoom, fitMode, spot: back });
      else {
        if (fitMode) applyFit(fitMode);
        else setZoom(zoom);
        goToSpot(back);
      }
    }
  }
  const b = $('#btnFullPage');
  b.replaceChildren(icon(hide ? 'fullscreen_exit' : 'fullscreen'), el('span', {}, hide ? 'Show menu' : 'Full page'));
  b.title = hide ? 'Bring back the menus and tools (F11 or Esc)' : 'Hide the menus and tools to see the whole page (F11)';
  emit('selection');
}
