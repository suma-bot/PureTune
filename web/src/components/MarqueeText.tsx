import { observeSize } from '../windowEvents';
import React, { useLayoutEffect, useRef, useState } from 'react';

interface MarqueeTextProps {
  children: React.ReactNode;
  /** Re-measure and reset scroll phase whenever this key changes (e.g. track id + text). */
  measureKey?: string | number;
  /** Whether scrolling is allowed to run (e.g. playing & visible). Pauses cleanly at 0 CPU when false. */
  active?: boolean;
  /** Gap between seamless copies in pixels. */
  gap?: number;
  /** Scroll speed in px/sec (gentle Apple Music pace ~26-28 px/s). */
  speed?: number;
  /** Center-align text when it fits without overflowing (macOS Apple Music LCD style). */
  center?: boolean;
  className?: string;
}

export const MarqueeText: React.FC<MarqueeTextProps> = ({
  children,
  measureKey,
  active = true,
  gap = 48,
  speed = 24,
  center = false,
  className = '',
}) => {
  const outerRef = useRef<HTMLDivElement>(null);
  const contentRef = useRef<HTMLSpanElement>(null);
  const [metrics, setMetrics] = useState<{ overflow: boolean; distance: number; duration: number }>({
    overflow: false,
    distance: 0,
    duration: 12,
  });

  useLayoutEffect(() => {
    const outer = outerRef.current;
    const content = contentRef.current;
    if (!outer || !content) return;

    const measure = () => {
      const boxW = outer.clientWidth;
      const textW = content.offsetWidth;
      if (boxW <= 0) return;
      const overflow = textW > boxW + 1;
      if (!overflow) {
        setMetrics((prev) => (prev.overflow ? { overflow: false, distance: 0, duration: 12 } : prev));
        return;
      }
      const distance = Math.ceil(textW + gap);
      const moveSec = Math.max(4.0, distance / Math.max(12, speed));
      // 28% rest pause at start of cycle -> totalSec = moveSec / 0.72 (~3s comfortable rest before gliding)
      const duration = Math.max(7.2, moveSec / 0.72);
      setMetrics((prev) =>
        prev.overflow && Math.abs(prev.distance - distance) < 1 && Math.abs(prev.duration - duration) < 0.05
          ? prev
          : { overflow: true, distance, duration }
      );
    };

    measure();
    return observeSize(measure, outer, content);
  }, [measureKey, gap, speed]);

  return (
    <div ref={outerRef} className={`min-w-0 w-full ${className}`}>
      <div
        data-overflow={metrics.overflow}
        data-running={metrics.overflow && active}
        className={`marquee-host ${center && !metrics.overflow ? 'text-center' : ''}`}
      >
        <div
          key={measureKey}
          className="marquee-track"
          style={
            metrics.overflow
              ? ({
                  '--mq-dist': `${metrics.distance}px`,
                  '--mq-dur': `${metrics.duration.toFixed(2)}s`,
                  '--mq-gap': `${gap}px`,
                } as React.CSSProperties)
              : undefined
          }
        >
          <span ref={contentRef} className="marquee-copy">
            {children}
          </span>
          {metrics.overflow && (
            <span className="marquee-copy" aria-hidden="true">
              {children}
            </span>
          )}
        </div>
      </div>
    </div>
  );
};
