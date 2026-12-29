import React, { useEffect, useRef, useState } from 'react';
import { Heart } from 'lucide-react';

interface HeartGlyphProps {
  liked?: boolean;
  className?: string;
  strokeWidth?: number;
}

/**
 * Heart icon that plays a subtle spring pop ONLY when `liked` transitions false -> true
 * (never replays on initial mount or virtualized scroll reuse).
 */
export const HeartGlyph: React.FC<HeartGlyphProps> = ({ liked = false, className = '', strokeWidth }) => {
  const prevLiked = useRef(liked);
  const [popping, setPopping] = useState(false);

  useEffect(() => {
    if (liked && !prevLiked.current) {
      setPopping(true);
      const timer = window.setTimeout(() => setPopping(false), 380);
      prevLiked.current = liked;
      return () => clearTimeout(timer);
    }
    prevLiked.current = liked;
  }, [liked]);

  return (
    <Heart
      strokeWidth={strokeWidth}
      className={`${className} ${popping ? 'heart-pop' : ''}`}
    />
  );
};
