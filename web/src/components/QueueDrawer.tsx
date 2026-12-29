import { observeSize } from '../windowEvents';
import { resizeCoverUrl } from '../cover';
import { ArtistLinks } from './ArtistLinks';
import { trackIdentityKey, trackSourceLabel } from './TrackTable';
import React, { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { X, Music2, Crosshair, Trash2, GripVertical } from 'lucide-react';
import { TrackArtist, TrackItem } from '../types';

const ROW_HEIGHT = 52;
const OVERSCAN = 8;

interface QueueDrawerProps {
  open: boolean;
  queue: TrackItem[];
  queueSource?: string;
  currentTrack: TrackItem | null;
  onClose: () => void;
  onPlayTrack: (track: TrackItem) => void;
  onReorderQueue: (from: number, to: number) => void;
  onRemoveTrack: (track: TrackItem) => void;
  onClearQueue: () => void;
  onOpenArtist: (artist: TrackArtist) => void;
}

export const QueueDrawer: React.FC<QueueDrawerProps> = ({
  open,
  queue,
  queueSource,
  currentTrack,
  onClose,
  onPlayTrack,
  onReorderQueue,
  onRemoveTrack,
  onClearQueue,
  onOpenArtist,
}) => {
  const listRef = useRef<HTMLDivElement>(null);
  const [range, setRange] = useState({ start: 0, end: 28 });
  const [confirmClear, setConfirmClear] = useState(false);
  const [dragIndex, setDragIndex] = useState<number | null>(null);
  const [dropIndex, setDropIndex] = useState<number | null>(null);

  useEffect(() => {
    if (!open) {
      setConfirmClear(false);
      setDragIndex(null);
      setDropIndex(null);
    }
  }, [open]);

  const isSame = (a: TrackItem | null, b: TrackItem) =>
    a != null && trackIdentityKey(a) === trackIdentityKey(b);

  const hasMixedSources = useMemo(() => {
    if (queue.length < 2) return false;
    const first = trackSourceLabel(queue[0]).tone;
    return queue.some((t) => trackSourceLabel(t).tone !== first);
  }, [queue]);

  const currentIndex = useMemo(
    () => (currentTrack ? queue.findIndex((t) => isSame(currentTrack, t)) : -1),
    [queue, currentTrack]
  );

  const scrollToCurrent = useCallback((smooth: boolean) => {
    const el = listRef.current;
    if (!el || currentIndex < 0) return;
    const vh = el.clientHeight || 560;
    const targetTop = Math.max(0, currentIndex * ROW_HEIGHT - (vh - ROW_HEIGHT) / 2);
    if (smooth) el.scrollTo({ top: targetTop, behavior: 'smooth' });
    else el.scrollTop = targetTop;
  }, [currentIndex]);

  useLayoutEffect(() => {
    const el = listRef.current;
    if (!open || !el) return;
    let prevStart = -1;
    let prevEnd = -1;
    const update = () => {
      const top = el.scrollTop;
      const vh = el.clientHeight || 560;
      const start = Math.max(0, Math.floor(top / ROW_HEIGHT) - OVERSCAN);
      const end = Math.min(queue.length, Math.ceil((top + vh) / ROW_HEIGHT) + OVERSCAN);
      if (start === prevStart && end === prevEnd) return;
      prevStart = start;
      prevEnd = end;
      setRange({ start, end });
    };
    // Auto-center currently playing track immediately when opening the queue drawer
    if (currentIndex >= 0) {
      const vh = el.clientHeight || 560;
      el.scrollTop = Math.max(0, currentIndex * ROW_HEIGHT - (vh - ROW_HEIGHT) / 2);
    }
    const disconnect = observeSize(update, el);
    el.addEventListener('scroll', update, { passive: true });
    update();
    return () => {
      disconnect();
      el.removeEventListener('scroll', update);
    };
  }, [open, queue.length]);

  const sourceLabel = queueSource?.trim() || (queue.length > 0 ? '当前歌单' : '暂无队列');
  const start = open ? Math.min(queue.length, range.start) : 0;
  const end = open ? Math.min(queue.length, range.end) : 0;

  return (
    <>
      <div
        onClick={onClose}
        className={`fixed inset-0 z-50 transition-opacity duration-200 ${
          open ? 'opacity-100 pointer-events-auto bg-black/35' : 'opacity-0 pointer-events-none'
        }`}
      />
      <aside
        style={{
          background: 'var(--panel-bg, var(--bg-modal))',
          border: '1px solid var(--border-strong)',
          visibility: open ? 'visible' : 'hidden',
          transitionProperty: 'transform, visibility, background-color',
          transitionDelay: open ? '0ms' : '0ms, 300ms, 0ms',
          transitionDuration: '300ms, 0ms, 160ms',
          transform: open ? 'translateX(0)' : 'translateX(calc(100% + 56px))',
        }}
        className="glass-panel fixed top-[50px] right-[14px] bottom-[90px] rounded-[22px] overflow-hidden z-50 w-[348px] flex flex-col transition-transform duration-300 ease-[cubic-bezier(0.22,1,0.36,1)] shadow-2xl"
      >
        <div className="px-4 py-3 flex items-center justify-between gap-2 border-b border-[var(--border-subtle)] shrink-0">
          <div className="min-w-0 flex-1">
            <div className="flex items-center gap-2">
              <h3 className="text-[14.5px] font-bold shrink-0">当前播放队列</h3>
              <span className="text-[11px] text-[var(--text-muted)] tnum shrink-0">共 {queue.length} 首</span>
            </div>
            <p
              title={sourceLabel}
              className="text-[11.5px] text-[var(--text-secondary)] truncate mt-0.5"
            >
              来源：{sourceLabel}
            </p>
          </div>
          <div className="flex items-center gap-1 shrink-0">
            {queue.length > 0 && (
              confirmClear ? (
                <div className="flex items-center gap-1 mr-0.5">
                  <button
                    onClick={() => {
                      setConfirmClear(false);
                      onClearQueue();
                    }}
                    className="px-2 py-1 rounded-md text-[11px] font-medium bg-[var(--accent)] text-white cursor-pointer hover:brightness-110 transition"
                  >
                    确认清空
                  </button>
                  <button
                    onClick={() => setConfirmClear(false)}
                    className="px-1.5 py-1 rounded-md text-[11px] text-[var(--text-secondary)] hover:bg-[var(--bg-hover)] cursor-pointer"
                  >
                    取消
                  </button>
                </div>
              ) : (
                <button
                  onClick={() => setConfirmClear(true)}
                  title="清空播放队列"
                  className="w-8 h-8 rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[#fa2d48] transition-colors cursor-pointer"
                >
                  <Trash2 className="w-3.5 h-3.5" />
                </button>
              )
            )}
            {currentIndex >= 0 && !confirmClear && (
              <button
                onClick={() => scrollToCurrent(true)}
                title="定位当前播放歌曲"
                className="w-8 h-8 rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--accent)] transition-colors cursor-pointer"
              >
                <Crosshair className="w-4 h-4" />
              </button>
            )}
            <button
              onClick={onClose}
              className="w-8 h-8 rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] cursor-pointer"
            >
              <X className="w-4 h-4" />
            </button>
          </div>
        </div>

        <div ref={listRef} className="flex-1 overflow-y-auto p-2">
          {queue.length === 0 ? (
            <div className="h-full flex flex-col items-center justify-center text-center text-[var(--text-muted)] gap-2 px-6">
              <Music2 className="w-8 h-8 opacity-40" />
              <p className="text-[12.5px]">当前待播队列为空</p>
            </div>
          ) : (
            <>
              {start > 0 && <div aria-hidden style={{ height: start * ROW_HEIGHT }} />}
              {queue.slice(start, end).map((t, offset) => {
                const i = start + offset;
                const active = isSame(currentTrack, t);
                const isDragging = dragIndex === i;
                const showDropTop = dragIndex !== null && dropIndex === i && dragIndex > i;
                const showDropBottom = dragIndex !== null && dropIndex === i && dragIndex < i;
                return (
                  <div
                    key={`q-${t.source}-${t.id}-${t.externalId}-${i}`}
                    role="button"
                    tabIndex={0}
                    draggable
                    onDragStart={(e) => {
                      setDragIndex(i);
                      setDropIndex(i);
                      e.dataTransfer.effectAllowed = 'move';
                      e.dataTransfer.setData('text/plain', String(i));
                    }}
                    onDragOver={(e) => {
                      e.preventDefault();
                      e.dataTransfer.dropEffect = 'move';
                      if (dropIndex !== i) setDropIndex(i);
                    }}
                    onDrop={(e) => {
                      e.preventDefault();
                      if (dragIndex !== null && dragIndex !== i) {
                        onReorderQueue(dragIndex, i);
                      }
                      setDragIndex(null);
                      setDropIndex(null);
                    }}
                    onDragEnd={() => {
                      setDragIndex(null);
                      setDropIndex(null);
                    }}
                    onClick={() => onPlayTrack(t)}
                    onKeyDown={(e) => {
                      if (e.key === 'Enter' || e.key === ' ') {
                        e.preventDefault();
                        onPlayTrack(t);
                      }
                    }}
                    style={{ height: ROW_HEIGHT }}
                    className={`group relative w-full px-1.5 rounded-lg flex items-center gap-2 text-left transition-colors cursor-pointer ${
                      active ? 'bg-[var(--accent-soft)]' : 'hover:bg-[var(--bg-hover)]'
                    } ${isDragging ? 'opacity-45' : ''}`}
                  >
                    {showDropTop && (
                      <div className="pointer-events-none absolute top-0 left-2 right-2 h-[2px] rounded-full bg-[var(--accent)]" />
                    )}
                    {showDropBottom && (
                      <div className="pointer-events-none absolute bottom-0 left-2 right-2 h-[2px] rounded-full bg-[var(--accent)]" />
                    )}
                    <span
                      title="拖动调整播放顺序"
                      onClick={(e) => e.stopPropagation()}
                      className="w-4 h-7 flex items-center justify-center text-[var(--text-muted)] opacity-0 group-hover:opacity-70 hover:!opacity-100 cursor-grab active:cursor-grabbing shrink-0 transition-opacity"
                    >
                      <GripVertical className="w-3.5 h-3.5" />
                    </span>
                    {t.thumbCoverUrl || t.coverUrl ? (
                      <img
                        src={resizeCoverUrl(t.thumbCoverUrl || t.coverUrl, 120)}
                        alt=""
                        loading="lazy"
                        decoding="async"
                        className="w-9 h-9 rounded-[6px] object-cover shrink-0"
                      />
                    ) : (
                      <div className="w-9 h-9 rounded-[6px] bg-[var(--bg-surface)] flex items-center justify-center shrink-0">
                        <Music2 className="w-4 h-4 text-[var(--text-muted)]" />
                      </div>
                    )}
                    <div className="min-w-0 flex-1">
                      <div className="flex items-center gap-1.5 min-w-0">
                        <div className={`text-[12.5px] truncate ${active ? 'text-[var(--accent)] font-semibold' : 'text-[var(--text-primary)]'}`}>
                          {t.name}
                        </div>
                        {hasMixedSources && (() => {
                          const src = trackSourceLabel(t);
                          return (
                            <span className="px-1 py-[0.5px] rounded text-[9.5px] font-semibold bg-[var(--bg-surface)] text-[var(--text-secondary)] shrink-0">
                              {src.text}
                            </span>
                          );
                        })()}
                      </div>
                      <div className="text-[11px] text-[var(--text-secondary)] truncate">
                        <ArtistLinks
                          track={t}
                          onOpenArtist={(ar) => {
                            onClose();
                            onOpenArtist(ar);
                          }}
                        />
                      </div>
                    </div>
                    <span className="text-[11px] text-[var(--text-muted)] tnum shrink-0 group-hover:hidden">
                      {t.durationText}
                    </span>
                    <button
                      title="从队列移除"
                      onClick={(e) => {
                        e.stopPropagation();
                        onRemoveTrack(t);
                      }}
                      className="hidden group-hover:flex w-6 h-6 rounded-md items-center justify-center text-[var(--text-muted)] hover:text-[#fa2d48] hover:bg-[var(--bg-surface)] shrink-0 cursor-pointer"
                    >
                      <X className="w-3.5 h-3.5" />
                    </button>
                  </div>
                );
              })}
              {end < queue.length && <div aria-hidden style={{ height: (queue.length - end) * ROW_HEIGHT }} />}
            </>
          )}
        </div>
      </aside>
    </>
  );
};
