import type { MouseEvent } from 'react';
import { send } from './bridge';

export function startTitleDrag(event: MouseEvent) {
  if (event.button !== 0 || (event.target as Element).closest('button')) return;
  const {screenX, screenY} = event;
  const stop = () => {
    window.removeEventListener('mousemove', move);
    window.removeEventListener('mouseup', stop);
    window.removeEventListener('blur', stop);
  };
  const move = (e: globalThis.MouseEvent) => {
    if (!(e.buttons & 1)) return stop();
    if (Math.max(Math.abs(e.screenX - screenX), Math.abs(e.screenY - screenY)) < 3) return;
    stop();
    send('window.drag');
  };
  window.addEventListener('mousemove', move);
  window.addEventListener('mouseup', stop);
  window.addEventListener('blur', stop);
}

export function observeSize(measure: () => void, ...elements: Element[]) {
  let frame = 0;
  const observer = new ResizeObserver(() => {
    if (frame) return;
    frame = requestAnimationFrame(() => {
      frame = 0;
      measure();
    });
  });
  elements.forEach(el => observer.observe(el));
  return () => {
    observer.disconnect();
    cancelAnimationFrame(frame);
  };
}
