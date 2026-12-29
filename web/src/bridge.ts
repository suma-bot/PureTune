type EventHandler = (data: any) => void;

interface PendingCall {
  resolve: (val: any) => void;
  reject: (err: Error) => void;
}

const pending = new Map<string, PendingCall>();
const listeners = new Map<string, Set<EventHandler>>();
let seq = 0;

declare global {
  interface Window {
    chrome?: {
      webview?: {
        postMessage: (message: any) => void;
        addEventListener: (type: 'message', listener: (ev: { data: any }) => void) => void;
      };
    };
  }
}

let initialized = false;

function ensureListener() {
  if (initialized) return;
  initialized = true;
  window.chrome?.webview?.addEventListener('message', (ev) => {
    const msg = typeof ev.data === 'string' ? JSON.parse(ev.data) : ev.data;
    if (!msg) return;
    if (msg.id && pending.has(msg.id)) {
      const p = pending.get(msg.id)!;
      pending.delete(msg.id);
      if (msg.error) p.reject(new Error(String(msg.error)));
      else p.resolve(msg.result);
      return;
    }
    if (msg.event) {
      const set = listeners.get(msg.event);
      if (set) {
        for (const fn of set) {
          try {
            fn(msg.data);
          } catch (err) {
            console.error('Event handler error:', msg.event, err);
          }
        }
      }
    }
  });
}

export function rpc<T = any>(method: string, params: Record<string, any> = {}): Promise<T> {
  ensureListener();
  const webview = window.chrome?.webview;
  if (!webview) {
    return Promise.reject(new Error('WebView2 bridge unavailable'));
  }
  const id = `r_${++seq}_${Date.now().toString(36)}`;
  return new Promise<T>((resolve, reject) => {
    pending.set(id, { resolve, reject });
    webview.postMessage({ id, method, params });
    setTimeout(() => {
      if (pending.has(id)) {
        pending.delete(id);
        reject(new Error(`RPC timeout: ${method}`));
      }
    }, 30000);
  });
}

export function send(method: string, params: Record<string, any> = {}): void {
  ensureListener();
  window.chrome?.webview?.postMessage({ method, params });
}

export function onEvent<T = any>(event: string, handler: (data: T) => void): () => void {
  ensureListener();
  let set = listeners.get(event);
  if (!set) {
    set = new Set();
    listeners.set(event, set);
  }
  set.add(handler as EventHandler);
  return () => {
    set?.delete(handler as EventHandler);
  };
}

export function formatTime(ms: number): string {
  if (!Number.isFinite(ms) || ms < 0) return '00:00';
  const totalSec = Math.floor(ms / 1000);
  const h = Math.floor(totalSec / 3600);
  const m = Math.floor((totalSec % 3600) / 60);
  const s = totalSec % 60;
  if (h > 0) return `${h}:${String(m).padStart(2, '0')}:${String(s).padStart(2, '0')}`;
  return `${String(m).padStart(2, '0')}:${String(s).padStart(2, '0')}`;
}
