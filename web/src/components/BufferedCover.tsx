import {memo, useLayoutEffect, useState, type ReactNode} from 'react';

interface CoverProps {
  url: string;
  fallback?: ReactNode;
  className?: string;
}

// Keep the previous decoded node under the incoming image. A running fade
// finishes before the next request takes the free slot.
export const BufferedCover = memo(function BufferedCover({url, fallback, className = ''}: CoverProps) {
  const [base, setBase] = useState('');
  const [incoming, setIncoming] = useState('');
  const [ready, setReady] = useState(false);
  useLayoutEffect(() => {
    if (!url) { setBase(''); setIncoming(''); setReady(false); return; }
    if (!ready) setIncoming(url === base ? '' : url);
  }, [url, base, ready]);

  useLayoutEffect(() => {
    if (!ready || !incoming) return;
    const timer = window.setTimeout(() => {
      setBase(incoming);
      setIncoming('');
      setReady(false);
    }, 260);
    return () => clearTimeout(timer);
  }, [ready, incoming]);

  return <>
    {!base && fallback}
    {[base, incoming].filter(Boolean).map(src => (
      <img key={src} src={src} alt="" decoding="async"
        className={`absolute inset-0 size-full object-cover ${className}`}
        style={{opacity: src === base || ready ? 1 : 0, transition: 'opacity 220ms cubic-bezier(0.22,1,0.36,1)'}}
        onLoad={async e => {
          const img = e.currentTarget;
          try { await img.decode(); } catch { if (!img.naturalWidth) return; }
          if (!img.isConnected || src !== incoming) return;
          if (base) setReady(true);
          else { setBase(src); setIncoming(''); }
        }}
        onTransitionEnd={e => {
          if (e.propertyName !== 'opacity' || src !== incoming || !ready) return;
          setBase(src);
          setIncoming('');
          setReady(false);
        }}
      />
    ))}
  </>;
});
