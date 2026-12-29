import React, { memo, useLayoutEffect, useRef, useState } from 'react';

// Keep the original DOM and scroll position. Hidden lists need no playback updates.
const PageBody = memo(function PageBody({children}: {live: boolean; children: React.ReactNode}) {
  return <>{children}</>;
}, (_, next) => !next.live);

interface Props {
  pageId: string;
  memory?: Map<string, number>;
  active: boolean;
  loaded: boolean;
  direction?: 'forward' | 'back';
  skeletonKind?: 'home' | 'detail' | 'artist' | 'albums';
  error?: string;
  retry: () => void;
  scrollRef: React.RefObject<HTMLDivElement | null>;
  children: React.ReactNode;
}

export function PageScene({pageId, memory, active, loaded, direction = 'forward', skeletonKind = 'home', error, retry, scrollRef, children}: Props) {
  const viewport = useRef<HTMLDivElement>(null);
  const restored = useRef(loaded ? memory?.get(pageId) : undefined);
  const [prepared, setPrepared] = useState(restored.current !== undefined);
  const [fresh, setFresh] = useState(true);
  const [skeleton, setSkeleton] = useState(restored.current === undefined);
  const wasActive = useRef(active);

  useLayoutEffect(() => {
    if (active && !wasActive.current) {
      setFresh(true);
    }
    wasActive.current = active;
  }, [active]);

  useLayoutEffect(() => {
    if (!active) return;
    const el = viewport.current;
    scrollRef.current = el;
    if (el && restored.current !== undefined) {
      el.scrollTop = restored.current;
      el.dispatchEvent(new Event('restore-scroll'));
      restored.current = undefined;
    }
    return () => {
      if (el && prepared) memory?.set(pageId, el.scrollTop);
      if (scrollRef.current === el) scrollRef.current = null;
      if (prepared) setFresh(false);
    };
  }, [active, prepared, scrollRef, memory, pageId]);

  useLayoutEffect(() => {
    if (!active || !loaded || prepared) return;
    // Decode only already-loaded images; never stall page entry on cold remote thumbnails.
    const el = viewport.current!;
    const {bottom, left, right} = el.getBoundingClientRect();
    const covers: HTMLImageElement[] = [];
    const images = el.getElementsByTagName('img');
    for (let i = 0; i < images.length; i++) {
      const image = images[i];
      const rect = image.getBoundingClientRect();
      if (rect.top >= bottom || covers.length === 16) break;
      if (rect.left >= right || rect.right <= left) continue;
      if (image.getAttribute('src')) covers.push(image);
    }
    let disposed = false;
    const reveal = () => {
      if (disposed) return;
      disposed = true;
      clearTimeout(timer);
      setPrepared(true);
    };
    const timer = window.setTimeout(reveal, 36);
    const readyCovers = covers.filter(img => img.complete);
    if (readyCovers.length === 0) {
      reveal();
    } else {
      Promise.allSettled(readyCovers.map(img => img.decode())).then(reveal);
    }
    return () => { disposed = true; clearTimeout(timer); };
  }, [active, loaded, prepared]);

  // Clear fresh after reveal finishes so in-page filter/like edits and subsequent scrolling never replay row cascade.
  useLayoutEffect(() => {
    if (!active || !prepared || !fresh) return;
    const done = window.setTimeout(() => setFresh(false), 1650);
    return () => clearTimeout(done);
  }, [active, prepared, fresh]);

  const visible = active && prepared && loaded;
  const content = useRef<HTMLDivElement>(null);
  const directionRef = useRef(direction);
  directionRef.current = direction;
  useLayoutEffect(() => {
    const el = content.current;
    if (!visible || !el || matchMedia('(prefers-reduced-motion: reduce)').matches) return;
    const isBack = directionRef.current === 'back';
    const offsetX = isBack ? -24 : 28;
    const blurPx = isBack ? 4 : 6;
    const duration = isBack ? 500 : 560;
    el.style.opacity = '0';
    let focusAnim: Animation | undefined;
    const frame = requestAnimationFrame(() => {
      el.style.removeProperty('opacity');
      focusAnim = el.animate([
        {opacity: 0, filter: `blur(${blurPx}px)`, transform: `translate3d(${offsetX}px,0,0)`},
        {opacity: 1, filter: 'blur(0px)', transform: 'translate3d(0,0,0)'},
      ], {duration, easing: 'cubic-bezier(0.22,1,0.36,1)'});
    });
    return () => {
      cancelAnimationFrame(frame);
      focusAnim?.cancel();
      el.style.removeProperty('opacity');
    };
  }, [visible]);
  return (
    <div className="page-scene" inert={!active} aria-hidden={!active} data-active={active}>
      <div ref={viewport} inert={!visible} className="page-scroll overflow-y-auto pl-9 pr-6 pt-1">
        <div ref={content} className="page-content" data-show={visible} data-fresh={fresh}>
          <PageBody live={active}>{children}</PageBody>
        </div>
      </div>
      {active && error ? (
        <div className="absolute inset-0 grid place-content-center text-center text-sm">
          <p>{error}</p>
          <button className="mt-4 text-[var(--accent)] cursor-pointer" onClick={retry}>重新加载</button>
        </div>
      ) : active && fresh && skeleton && (
        <div className="page-skeleton" data-leave={visible} role="status" aria-label="正在加载"
          onAnimationEnd={e => { if (e.animationName === 'skeletonOut') setSkeleton(false); }}>
          {skeletonKind === 'artist' ? (
            <div className="mx-auto max-w-[1320px] pt-4">
              <div className="flex flex-col items-center">
                <div className="w-[164px] h-[164px] rounded-full bg-[var(--bg-surface)]" />
                <div className="h-7 w-40 mt-4 rounded-lg bg-[var(--bg-surface)]" />
                <div className="flex items-center gap-4 mt-4">
                  <div className="w-9 h-9 rounded-full bg-[var(--bg-surface)]" />
                  <div className="w-[52px] h-[52px] rounded-full bg-[var(--bg-surface)]" />
                  <div className="w-9 h-9 rounded-full bg-[var(--bg-surface)]" />
                </div>
              </div>
              <div className="h-5 w-24 mt-9 mb-3 rounded bg-[var(--bg-surface)]" />
              <div className="grid grid-cols-3 gap-4 mb-9">
                {Array.from({length: 9}, (_, i) => <div key={i} className="h-12 rounded-lg bg-[var(--bg-surface)]" />)}
              </div>
              <div className="h-5 w-24 mb-4 rounded bg-[var(--bg-surface)]" />
              <div className="grid grid-cols-5 gap-5">
                {Array.from({length: 5}, (_, i) => <div key={i} className="aspect-square rounded-[10px] bg-[var(--bg-surface)]" />)}
              </div>
            </div>
          ) : skeletonKind === 'detail' ? (
            <div className="mx-auto max-w-[1320px] pt-2">
              <div className="flex items-end gap-6 mb-7">
                <div className="w-[176px] h-[176px] rounded-[14px] shrink-0 bg-[var(--bg-surface)]" />
                <div className="flex-1 space-y-3 pb-1">
                  <div className="h-7 w-64 rounded-lg bg-[var(--bg-surface)]" />
                  <div className="h-3.5 w-44 rounded bg-[var(--bg-surface)]" />
                  <div className="flex gap-2.5 pt-2">
                    <div className="h-9 w-28 rounded-full bg-[var(--bg-surface)]" />
                    <div className="h-9 w-28 rounded-full bg-[var(--bg-surface)]" />
                  </div>
                </div>
              </div>
              {Array.from({length: 8}, (_, i) => <div key={i} className="mb-2.5 h-11 rounded-lg bg-[var(--bg-surface)]" />)}
            </div>
          ) : skeletonKind === 'albums' ? (
            <div className="mx-auto max-w-[1320px] pt-2">
              <div className="flex items-center gap-4 mb-6">
                <div className="w-14 h-14 rounded-full bg-[var(--bg-surface)]" />
                <div className="space-y-2">
                  <div className="h-3.5 w-24 rounded bg-[var(--bg-surface)]" />
                  <div className="h-7 w-36 rounded-lg bg-[var(--bg-surface)]" />
                </div>
              </div>
              <div className="grid grid-cols-5 gap-5">
                {Array.from({length: 10}, (_, i) => <div key={i} className="aspect-square rounded-[10px] bg-[var(--bg-surface)]" />)}
              </div>
            </div>
          ) : (
            <div className="mx-auto max-w-[1320px]">
              <div className="h-7 w-44 rounded-lg bg-[var(--bg-surface)]" />
              <div className="h-3 w-28 mt-3 mb-7 rounded bg-[var(--bg-surface)]" />
              <div className="h-[212px] rounded-[14px] bg-[var(--bg-surface)]" />
              <div className="h-5 mt-7 mb-4 w-36 rounded bg-[var(--bg-surface)]" />
              {Array.from({length: 6}, (_, i) => <div key={i} className="mb-3 h-10 rounded-lg bg-[var(--bg-surface)]" />)}
            </div>
          )}
        </div>
      )}
    </div>
  );
}
