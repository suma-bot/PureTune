import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import './index.css';
import App from './App';

// Auto-hide scrollbars after 1.1s of scroll inactivity (macOS overlay feel, zero React re-renders)
const scrollTimers = new WeakMap<HTMLElement, number>();
let pointerDown = false;
const activeScrolling = new Set<HTMLElement>();

function scheduleHideScrollbar(el: HTMLElement) {
  const prev = scrollTimers.get(el);
  if (prev !== undefined) window.clearTimeout(prev);
  const timer = window.setTimeout(() => {
    scrollTimers.delete(el);
    if (pointerDown) {
      scheduleHideScrollbar(el);
      return;
    }
    delete el.dataset.scrolling;
    activeScrolling.delete(el);
  }, 1100);
  scrollTimers.set(el, timer);
}

document.addEventListener(
  'scroll',
  (e) => {
    const target = e.target;
    if (!(target instanceof HTMLElement)) return;
    if (target.dataset.scrolling !== 'true') {
      target.dataset.scrolling = 'true';
      activeScrolling.add(target);
    }
    scheduleHideScrollbar(target);
  },
  { capture: true, passive: true }
);

window.addEventListener('pointerdown', () => { pointerDown = true; }, { passive: true });
window.addEventListener(
  'pointerup',
  () => {
    pointerDown = false;
    for (const el of activeScrolling) scheduleHideScrollbar(el);
  },
  { passive: true }
);

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <App />
  </StrictMode>
);
