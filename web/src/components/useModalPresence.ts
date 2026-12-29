import {useLayoutEffect, useRef, useState, type TransitionEvent} from 'react';

export function useModalPresence<T>(value: T | null) {
  const open = value !== null;
  const [mounted, setMounted] = useState(open);
  const [shown, setShown] = useState(false);
  const retained = useRef(value);
  useLayoutEffect(() => { if (value !== null) retained.current = value; }, [value]);
  useLayoutEffect(() => {
    if (!open) {
      setShown(false);
      if (!mounted) { retained.current = null; return; }
      const id = window.setTimeout(() => setMounted(false), 240);
      return () => clearTimeout(id);
    }
    setMounted(true);
    let second = 0;
    const first = requestAnimationFrame(() => {
      second = requestAnimationFrame(() => setShown(true));
    });
    return () => { cancelAnimationFrame(first); cancelAnimationFrame(second); };
  }, [open, mounted]);
  return {
    content: open ? value : mounted ? retained.current : null,
    props: {
      'data-dialog': open ? (shown ? 'shown' : 'enter') : 'exit',
      inert: !open,
      onTransitionEnd: (e: TransitionEvent<HTMLDivElement>) => {
        if (!open && e.target === e.currentTarget.firstElementChild && e.propertyName === 'opacity') setMounted(false);
      },
    },
  };
}
