import React from 'react';

export const HeadphoneGlyph: React.FC<{ className?: string }> = ({ className = 'w-[11px] h-[11px]' }) => (
  <svg
    viewBox="0 0 24 24"
    fill="none"
    aria-hidden="true"
    className={className}
  >
    <path
      d="M4.5 13V11.5C4.5 7.36 7.86 4 12 4C16.14 4 19.5 7.36 19.5 11.5V13"
      stroke="currentColor"
      strokeWidth="2.4"
      strokeLinecap="round"
    />
    <rect x="2.5" y="12" width="5.2" height="8.2" rx="2.4" fill="currentColor" />
    <rect x="16.3" y="12" width="5.2" height="8.2" rx="2.4" fill="currentColor" />
  </svg>
);
