import type React from 'react';

type Quality = {val: number; label: string; tier?: 'VIP' | 'SVIP'};
export const NETEASE_QUALITIES: Quality[] = [
  {val: 6, label: '超清母带', tier: 'SVIP'},
  {val: 8, label: '沉浸环绕声', tier: 'SVIP'},
  {val: 7, label: '臻音全景', tier: 'VIP'},
  {val: 5, label: '高清臻音', tier: 'VIP'},
  {val: 4, label: 'Hi-Res', tier: 'VIP'},
  {val: 3, label: '无损 FLAC', tier: 'VIP'},
  {val: 2, label: '极高', tier: 'VIP'},
  {val: 1, label: '较高'},
  {val: 0, label: '标准'},
];

export const QQ_QUALITIES: Quality[] = [
  {val: 6, label: '臻品母带 2.0', tier: 'SVIP'},
  {val: 5, label: '臻品全景声', tier: 'SVIP'},
  {val: 4, label: 'Hi-Res', tier: 'VIP'},
  {val: 3, label: 'SQ 无损', tier: 'VIP'},
  {val: 2, label: 'HQ 高品质', tier: 'VIP'},
  {val: 0, label: '标准品质'},
];

export function hasQualityAccess(q: Quality, account: {isVip: boolean; isSvip: boolean}) {
  return !q.tier || account.isSvip || (q.tier === 'VIP' && account.isVip);
}

export function qualityStyle(q: Quality, account: {isVip: boolean; isSvip: boolean}) {
  return hasQualityAccess(q, account) ? 'cursor-pointer' : 'opacity-45 cursor-not-allowed';
}

export function QualityLabel({q}: {q: Quality}) {
  return <>{q.label}{q.tier && <span className={`ml-1.5 inline-block align-middle rounded px-1 py-0.5 text-[9px] leading-none font-bold ${q.tier === 'SVIP' ? 'bg-[#edb853] text-[#422700]' : 'bg-[var(--accent-soft)] text-[var(--accent)]'}`}>{q.tier}</span>}</>;
}

export const ToggleRow: React.FC<{
  label: string;
  desc?: string;
  checked: boolean;
  disabled?: boolean;
  onToggle: () => void;
}> = ({ label, desc, checked, disabled = false, onToggle }) => (
  <div
    className={`px-3.5 py-2.5 rounded-xl bg-[var(--bg-surface)] flex items-center justify-between gap-4 ${
      disabled ? 'opacity-45' : ''
    }`}
  >
    <div className="min-w-0">
      <div className="text-[13px] font-medium text-[var(--text-primary)]">{label}</div>
      {desc && <div className="text-[11px] text-[var(--text-secondary)] mt-0.5 leading-snug">{desc}</div>}
    </div>
    <button
      disabled={disabled}
      onClick={onToggle}
      className={`w-10 h-[22px] rounded-full p-0.5 transition-colors shrink-0 ${
        disabled ? 'cursor-not-allowed' : 'cursor-pointer'
      } ${checked && !disabled ? 'bg-[var(--accent)]' : 'bg-[var(--bg-hover)]'}`}
    >
      <div
        className={`w-[18px] h-[18px] rounded-full bg-white shadow transition-transform ${
          checked ? 'translate-x-[18px]' : 'translate-x-0'
        }`}
      />
    </button>
  </div>
);
