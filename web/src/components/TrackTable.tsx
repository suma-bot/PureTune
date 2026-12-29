import { observeSize } from '../windowEvents';
import { resizeCoverUrl } from '../cover';
import { HeartGlyph } from './HeartGlyph';
import React, { useEffect, useMemo, useRef, useState } from 'react';
import {
  Play,
  Heart,
  ListPlus,
  User,
  Disc3,
  Copy,
  Trash2,
  FolderOpen,
  PlusCircle,
  ChevronRight,
  Music2,
  Layers,
  CheckSquare,
  Square,
  MoreHorizontal,
  Plus,
  X,
} from 'lucide-react';
import { MixedPlaylistSummary, PlaylistItem, TrackArtist, TrackItem } from '../types';

export function trackIdentityKey(t: TrackItem): string {
  if (t.source === 'QQ' && t.externalId?.trim()) return `QQ:${t.externalId.trim()}`;
  if (t.source === 'Local') return `Local:${t.externalId || t.id}`;
  if (t.source === 'Netease' && t.cloudOwnerId && t.cloudOwnerId > 0) {
    return `NeteaseCloud:${t.cloudOwnerId}:${t.id}`;
  }
  return `${t.source}:${t.id}:${t.externalId || ''}`;
}

export function trackSourceLabel(t: TrackItem): { text: string; tone: 'netease' | 'cloud' | 'qq' | 'local' } {
  if (t.source === 'QQ') return { text: 'QQ', tone: 'qq' };
  if (t.source === 'Local') return { text: '本地', tone: 'local' };
  if ((t.cloudOwnerId && t.cloudOwnerId > 0) || t.cloudSongId > 0) return { text: '云盘', tone: 'cloud' };
  return { text: '网易云', tone: 'netease' };
}

interface TrackTableProps {
  tracks: TrackItem[];
  currentTrack: TrackItem | null;
  isPlaying: boolean;
  isLoading: boolean;
  userPlaylists: PlaylistItem[];
  mixedPlaylists?: MixedPlaylistSummary[];
  canRemove?: boolean;
  removeLabel?: string;
  showSourceBadge?: boolean;
  batchMode?: boolean;
  onBatchModeChange?: (active: boolean) => void;
  onPlay: (track: TrackItem, queue: TrackItem[]) => void;
  onInsertNext: (track: TrackItem) => void;
  onInsertNextBatch?: (tracks: TrackItem[]) => void;
  onToggleLike: (track: TrackItem) => void;
  onAddToPlaylist: (playlist: PlaylistItem, track: TrackItem) => void;
  onAddToMixed?: (mixId: string, tracks: TrackItem[]) => void;
  onCreateMixedWithTracks?: (tracks: TrackItem[], desc?: string) => void;
  onRemoveTrack?: (track: TrackItem) => void;
  onBatchRemove?: (tracks: TrackItem[]) => void;
  onOpenArtist: (artist: TrackArtist) => void;
  onOpenAlbum: (track: TrackItem) => void;
  onOpenLocalFolder?: (track: TrackItem) => void;
}

interface MenuState {
  x: number;
  y: number;
  track: TrackItem;
  targets: TrackItem[];
  showPlaylists: boolean;
  showMixed: boolean;
}

type RowProps = Pick<
  TrackTableProps,
  'tracks' | 'onPlay' | 'onToggleLike' | 'onOpenArtist' | 'onOpenAlbum' | 'isPlaying' | 'isLoading' | 'showSourceBadge'
> & {
  track: TrackItem;
  idx: number;
  staggerIdx: number;
  active: boolean;
  batchMode: boolean;
  selected: boolean;
  onToggleSelect: (idx: number, shiftKey: boolean) => void;
  openContextMenu: (e: React.MouseEvent, track: TrackItem) => void;
  openMoreMenu: (e: React.MouseEvent<HTMLButtonElement>, track: TrackItem) => void;
};

function artistsOf(track: TrackItem): TrackArtist[] {
  if (track.artistList?.length) return track.artistList;
  return track.artists
    .split('/')
    .map((name) => name.trim())
    .filter(Boolean)
    .map((name, i) => ({
      name,
      source: track.source,
      id: i ? 0 : track.primaryArtistId || 0,
      externalId: i ? '' : track.externalArtistId || '',
    }));
}

const SOURCE_BADGE_STYLES: Record<'netease' | 'cloud' | 'qq' | 'local', string> = {
  netease: 'bg-[#FA2D48]/12 text-[#FA2D48]',
  cloud: 'bg-[#3B82F6]/14 text-[#3B82F6]',
  qq: 'bg-[#1CC466]/14 text-[#16A34A]',
  local: 'bg-[var(--bg-hover)] text-[var(--text-secondary)]',
};

const TrackRow = React.memo(function TrackRow({
  track,
  idx,
  staggerIdx,
  tracks,
  active,
  isPlaying,
  isLoading,
  showSourceBadge,
  batchMode,
  selected,
  onToggleSelect,
  onPlay,
  onToggleLike,
  onOpenArtist,
  onOpenAlbum,
  openContextMenu,
  openMoreMenu,
}: RowProps) {
  const animateStyle =
    staggerIdx >= 0 && staggerIdx < 18
      ? ({ '--delay': `${staggerIdx * 30}ms` } as React.CSSProperties)
      : undefined;
  const isPrivateCloud = Boolean(track.cloudOwnerId && track.cloudOwnerId > 0);
  const badge = showSourceBadge ? trackSourceLabel(track) : null;

  return (
    <div
      data-active-track={active ? 'true' : undefined}
      onMouseDown={(e) => {
        if (e.detail > 1) e.preventDefault();
      }}
      onClick={(e) => {
        if (batchMode) {
          onToggleSelect(idx, e.shiftKey);
        }
      }}
      onDoubleClick={() => {
        if (!batchMode) onPlay(track, tracks);
      }}
      onContextMenu={(e) => openContextMenu(e, track)}
      style={animateStyle}
      className={`group select-none track-row-perf relative h-[54px] px-2.5 rounded-[10px] grid grid-cols-[30px_52px_minmax(0,1.53fr)_minmax(0,1fr)_64px_54px] items-center ${
        staggerIdx >= 0 && staggerIdx < 18 ? 'entry-row' : ''
      } ${
        batchMode && selected
          ? 'bg-[var(--accent-soft)]'
          : active
            ? 'bg-[var(--bg-surface)]'
            : 'hover:bg-[var(--bg-hover)]'
      } ${batchMode ? 'cursor-pointer' : ''}`}
    >
      {/* Track index / Batch checkbox / Equalizer / Hover play */}
      <div className="relative h-7 flex items-center justify-center">
        {batchMode ? (
          <button
            type="button"
            aria-label={selected ? '取消选择' : '选择歌曲'}
            onClick={(e) => {
              e.stopPropagation();
              onToggleSelect(idx, e.shiftKey);
            }}
            className="w-6 h-6 rounded-md flex items-center justify-center text-[var(--text-secondary)] hover:text-[var(--accent)] cursor-pointer"
          >
            {selected ? (
              <CheckSquare className="w-4 h-4 text-[var(--accent)]" />
            ) : (
              <Square className="w-4 h-4 opacity-60" />
            )}
          </button>
        ) : active && (isPlaying || isLoading) ? (
          <div
            style={{ contain: 'strict', willChange: 'transform' }}
            className="w-4 h-3.5 flex items-end justify-center gap-[2.5px]"
          >
            <span className="w-[2.5px] h-full rounded-full bg-[var(--accent)] eq-bar" style={{ animationDelay: '0ms' }} />
            <span className="w-[2.5px] h-full rounded-full bg-[var(--accent)] eq-bar" style={{ animationDelay: '180ms' }} />
            <span className="w-[2.5px] h-full rounded-full bg-[var(--accent)] eq-bar" style={{ animationDelay: '340ms' }} />
          </div>
        ) : (
          <>
            <span
              className={`text-[12px] tnum group-hover:opacity-0 ${
                active ? 'text-[var(--accent)] font-semibold' : 'text-[var(--text-muted)]'
              }`}
            >
              {String(idx + 1).padStart(2, '0')}
            </span>
            <button
              onClick={() => onPlay(track, tracks)}
              className="absolute inset-0 flex items-center justify-center text-[var(--text-primary)] opacity-0 group-hover:opacity-100 cursor-pointer"
            >
              <Play className="w-3.5 h-3.5 fill-current ml-0.5" />
            </button>
          </>
        )}
      </div>

      {/* 40x40 crisp cover */}
      <div
        onClick={(e) => {
          if (batchMode) return;
          e.stopPropagation();
          onPlay(track, tracks);
        }}
        className="w-10 h-10 rounded-[7px] overflow-hidden bg-[var(--bg-surface)] shrink-0 cursor-pointer cover-frame"
      >
        {track.thumbCoverUrl || track.coverUrl ? (
          <img
            src={resizeCoverUrl(track.thumbCoverUrl || track.coverUrl, 120)}
            alt=""
            loading={idx < 28 ? 'eager' : 'lazy'}
            decoding="async"
            className="w-full h-full object-cover"
          />
        ) : (
          <div className="w-full h-full flex items-center justify-center text-[var(--text-muted)]">
            <Music2 className="w-4 h-4" />
          </div>
        )}
      </div>

      {/* Title + VIP + Source badge + Artist */}
      <div className="min-w-0 pr-2">
        <div className="flex items-center gap-1.5 min-w-0">
          <span
            className={`song-title truncate ${
              active ? 'text-[var(--accent)]' : 'text-[var(--text-primary)]'
            }`}
          >
            {track.name}
          </span>
          {track.fee === 1 && !isPrivateCloud && (
            <span className="px-1 py-[0.5px] rounded caption font-semibold bg-[var(--accent-soft)] text-[var(--accent)] shrink-0">
              VIP
            </span>
          )}
          {badge && (
            <span
              className={`px-1.5 py-[0.5px] rounded text-[10px] font-semibold shrink-0 leading-tight ${SOURCE_BADGE_STYLES[badge.tone]}`}
            >
              {badge.text}
            </span>
          )}
        </div>
        <div className="song-meta truncate max-w-full text-left">
          {artistsOf(track).map((artist, i) => (
            <React.Fragment key={i}>
              {i > 0 && ' / '}
              {artist.source === 'Local' || isPrivateCloud || batchMode ? (
                <span>{artist.name}</span>
              ) : (
                <button
                  className="hover:text-[var(--text-primary)] transition-colors cursor-pointer"
                  onClick={(e) => {
                    e.stopPropagation();
                    onOpenArtist(artist);
                  }}
                  onDoubleClick={(e) => e.stopPropagation()}
                >
                  {artist.name}
                </button>
              )}
            </React.Fragment>
          ))}
        </div>
      </div>

      {/* Album */}
      <div className="song-meta min-w-0 pr-2">
        {track.source === 'Local' || isPrivateCloud || batchMode || (!track.albumId && !track.externalAlbumId) ? (
          <span className="truncate max-w-full inline-block align-bottom">{track.album}</span>
        ) : (
          <button
            onClick={(e) => {
              e.stopPropagation();
              onOpenAlbum(track);
            }}
            onDoubleClick={(e) => e.stopPropagation()}
            className="hover:text-[var(--text-primary)] transition-colors truncate max-w-full inline-block align-bottom text-left cursor-pointer"
          >
            {track.album}
          </button>
        )}
      </div>

      {/* Like heart + subtle more actions trigger */}
      <div className="flex items-center justify-end gap-0.5 pr-1">
        {track.source !== 'Local' && !isPrivateCloud && (
          <button
            onClick={(e) => {
              e.stopPropagation();
              onToggleLike(track);
            }}
            onDoubleClick={(e) => e.stopPropagation()}
            title={track.isLiked ? '取消喜欢' : '喜欢'}
            className={`w-7 h-7 rounded-lg flex items-center justify-center active:scale-90 transition-transform cursor-pointer ${
              track.isLiked ? 'opacity-100' : 'opacity-0 group-hover:opacity-80 hover:!opacity-100'
            }`}
          >
            <HeartGlyph
              liked={!!track.isLiked}
              className={`w-[14px] h-[14px] ${
                track.isLiked ? 'fill-[#FA2D48] text-[#FA2D48]' : 'text-[var(--text-secondary)]'
              }`}
            />
          </button>
        )}
        <button
          type="button"
          title="更多操作"
          onClick={(e) => openMoreMenu(e, track)}
          onDoubleClick={(e) => e.stopPropagation()}
          className="w-7 h-7 rounded-lg flex items-center justify-center text-[var(--text-secondary)] hover:text-[var(--text-primary)] hover:bg-[var(--bg-surface)] opacity-0 group-hover:opacity-85 hover:!opacity-100 transition-opacity cursor-pointer"
        >
          <MoreHorizontal className="w-4 h-4" />
        </button>
      </div>

      {/* Duration */}
      <span className="text-[12px] text-[var(--text-muted)] tnum text-right pr-1">
        {track.durationText}
      </span>
    </div>
  );
});

export const TrackTable: React.FC<TrackTableProps> = React.memo(({
  tracks,
  currentTrack,
  isPlaying,
  isLoading,
  userPlaylists,
  mixedPlaylists = [],
  canRemove = false,
  removeLabel = '从歌单中移除',
  showSourceBadge = false,
  batchMode: controlledBatchMode,
  onBatchModeChange,
  onPlay,
  onInsertNext,
  onInsertNextBatch,
  onToggleLike,
  onAddToPlaylist,
  onAddToMixed,
  onCreateMixedWithTracks,
  onRemoveTrack,
  onBatchRemove,
  onOpenArtist,
  onOpenAlbum,
  onOpenLocalFolder,
}) => {
  const root = useRef<HTMLDivElement>(null);
  const count = tracks.length;
  const [range, setRange] = useState({ start: 0, end: 32, visibleStart: 0 });
  const [internalBatchMode, setInternalBatchMode] = useState(false);
  const batchMode = controlledBatchMode ?? internalBatchMode;
  const setBatchMode = React.useCallback(
    (next: boolean) => {
      if (controlledBatchMode === undefined) setInternalBatchMode(next);
      onBatchModeChange?.(next);
    },
    [controlledBatchMode, onBatchModeChange]
  );

  const [selectedKeys, setSelectedKeys] = useState<Set<string>>(() => new Set());
  const anchorIndexRef = useRef<number>(-1);
  const [batchMixMenuOpen, setBatchMixMenuOpen] = useState(false);

  // Clear selection when leaving batch mode or when track list changes identity significantly
  useEffect(() => {
    if (!batchMode) {
      setSelectedKeys(new Set());
      anchorIndexRef.current = -1;
      setBatchMixMenuOpen(false);
    }
  }, [batchMode]);

  useEffect(() => {
    if (!batchMode || selectedKeys.size === 0) return;
    const valid = new Set(tracks.map(trackIdentityKey));
    setSelectedKeys((prev) => {
      let changed = false;
      const next = new Set<string>();
      for (const k of prev) {
        if (valid.has(k)) next.add(k);
        else changed = true;
      }
      return changed ? next : prev;
    });
  }, [tracks, batchMode]);

  const selectedTracks = useMemo(
    () => (batchMode ? tracks.filter((t) => selectedKeys.has(trackIdentityKey(t))) : []),
    [batchMode, tracks, selectedKeys]
  );

  const handleToggleSelect = React.useCallback(
    (idx: number, shiftKey: boolean) => {
      const clicked = tracks[idx];
      if (!clicked) return;
      const clickedKey = trackIdentityKey(clicked);
      setSelectedKeys((prev) => {
        const next = new Set(prev);
        if (shiftKey && anchorIndexRef.current >= 0 && anchorIndexRef.current < tracks.length) {
          const targetState = !prev.has(clickedKey);
          const from = Math.min(anchorIndexRef.current, idx);
          const to = Math.max(anchorIndexRef.current, idx);
          for (let i = from; i <= to; i++) {
            const k = trackIdentityKey(tracks[i]);
            if (targetState) next.add(k);
            else next.delete(k);
          }
        } else {
          if (next.has(clickedKey)) next.delete(clickedKey);
          else next.add(clickedKey);
          anchorIndexRef.current = idx;
        }
        return next;
      });
    },
    [tracks]
  );

  const handleToggleSelectAll = () => {
    if (tracks.length === 0) return;
    if (selectedTracks.length === tracks.length) {
      setSelectedKeys(new Set());
    } else {
      setSelectedKeys(new Set(tracks.map(trackIdentityKey)));
    }
  };

  React.useLayoutEffect(() => {
    const table = root.current;
    const viewport = table?.closest<HTMLElement>('.page-scroll');
    if (!viewport || !table) return;
    let previousStart = -1,
      previousEnd = -1,
      anchorVisible = 0;
    let tableTop = 0;
    const update = (updateAnchor = false) => {
      const offset = viewport.scrollTop - tableTop;
      const curVisible = Math.min(count, Math.max(0, Math.floor(offset / 54)));
      const anchor = updateAnchor ? curVisible : anchorVisible;
      const start = count > 60 ? Math.min(count, Math.max(0, curVisible - 8)) : 0;
      const end =
        count > 60
          ? Math.min(count, Math.max(16, Math.ceil((offset + viewport.clientHeight) / 54) + 8))
          : count;
      if (anchor === anchorVisible && previousStart === start && previousEnd === end) return;
      anchorVisible = anchor;
      previousStart = start;
      previousEnd = end;
      setRange({ start, end, visibleStart: anchorVisible });
    };
    const onScroll = () => update(false);
    const measure = () => {
      tableTop = table.getBoundingClientRect().top - viewport.getBoundingClientRect().top + viewport.scrollTop;
      update(true);
    };
    const disconnect = observeSize(measure, viewport, viewport.firstElementChild!);
    if (count > 60) viewport.addEventListener('scroll', onScroll, { passive: true });
    viewport.addEventListener('restore-scroll', measure);
    measure();
    return () => {
      disconnect();
      if (count > 60) viewport.removeEventListener('scroll', onScroll);
      viewport.removeEventListener('restore-scroll', measure);
    };
  }, [count]);

  const start = count > 60 ? Math.min(count, range.start) : 0;
  const end = count > 60 ? Math.min(count, range.end) : count;
  const visibleStart = range.visibleStart;
  const [menu, setMenu] = useState<MenuState | null>(null);

  useEffect(() => {
    if (!menu && !batchMixMenuOpen) return;
    const close = (event: Event) => {
      if (event.target instanceof Element && event.target.closest('[data-track-menu]')) return;
      setMenu(null);
      setBatchMixMenuOpen(false);
    };
    window.addEventListener('click', close);
    window.addEventListener('scroll', close, true);
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        setMenu(null);
        setBatchMixMenuOpen(false);
      }
    };
    window.addEventListener('keydown', onKey);
    return () => {
      window.removeEventListener('click', close);
      window.removeEventListener('scroll', close, true);
      window.removeEventListener('keydown', onKey);
    };
  }, [menu, batchMixMenuOpen]);

  const currentKey = currentTrack ? trackIdentityKey(currentTrack) : '';

  const buildMenuTargets = React.useCallback(
    (track: TrackItem): TrackItem[] => {
      if (!batchMode) return [track];
      const key = trackIdentityKey(track);
      if (selectedKeys.has(key)) {
        const list = tracks.filter((t) => selectedKeys.has(trackIdentityKey(t)));
        return list.length > 0 ? list : [track];
      }
      setSelectedKeys((prev) => new Set(prev).add(key));
      const list = tracks.filter((t) => selectedKeys.has(trackIdentityKey(t)) || trackIdentityKey(t) === key);
      return list.length > 0 ? list : [track];
    },
    [batchMode, selectedKeys, tracks]
  );

  const openContextMenu = React.useCallback(
    (e: React.MouseEvent, track: TrackItem) => {
      e.preventDefault();
      const targets = buildMenuTargets(track);
      const x = Math.min(e.clientX, window.innerWidth - 244);
      const y = Math.min(e.clientY, window.innerHeight - 360);
      setMenu({ x: Math.max(8, x), y: Math.max(8, y), track, targets, showPlaylists: false, showMixed: false });
    },
    [buildMenuTargets]
  );

  const openMoreMenu = React.useCallback(
    (e: React.MouseEvent<HTMLButtonElement>, track: TrackItem) => {
      e.stopPropagation();
      const rect = e.currentTarget.getBoundingClientRect();
      const targets = buildMenuTargets(track);
      const x = Math.min(rect.right - 224, window.innerWidth - 244);
      const y = Math.min(rect.bottom + 6, window.innerHeight - 360);
      setMenu({ x: Math.max(8, x), y: Math.max(8, y), track, targets, showPlaylists: false, showMixed: false });
    },
    [buildMenuTargets]
  );

  const compatiblePlaylists = menu
    ? userPlaylists.filter((p) => p.isMine && p.source === menu.track.source)
    : [];
  const isMenuBatch = menu ? menu.targets.length > 1 : false;
  const isMenuPrivateCloud = menu ? Boolean(menu.track.cloudOwnerId && menu.track.cloudOwnerId > 0) : false;

  const handlePlayNextTargets = (targets: TrackItem[]) => {
    if (targets.length === 0) return;
    if (targets.length === 1) onInsertNext(targets[0]);
    else if (onInsertNextBatch) onInsertNextBatch(targets);
    else targets.slice().reverse().forEach((t) => onInsertNext(t));
  };

  return (
    <div ref={root} data-track-list="" className="select-none pb-[124px]">
      {/* Batch selection inline toolbar */}
      {batchMode && (
        <div className="sticky top-0 z-20 mb-2.5 px-3 py-2 rounded-xl bg-[var(--bg-surface-strong)] border border-[var(--border-subtle)] flex flex-wrap items-center justify-between gap-2 shadow-sm">
          <div className="flex items-center gap-2.5">
            <button
              type="button"
              onClick={handleToggleSelectAll}
              className="px-2.5 h-7 rounded-lg bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border border-[var(--border-subtle)] text-[12px] font-medium cursor-pointer"
            >
              {tracks.length > 0 && selectedTracks.length === tracks.length ? '取消全选' : '全选'}
            </button>
            <span className="text-[12.5px] font-semibold tnum text-[var(--text-primary)]">
              已选 {selectedTracks.length} 首
            </span>
            <span className="text-[11px] text-[var(--text-muted)] hidden sm:inline">
              按住 Shift 可连续多选
            </span>
          </div>

          <div className="flex flex-wrap items-center gap-1.5">
            <button
              type="button"
              disabled={selectedTracks.length === 0}
              onClick={() => handlePlayNextTargets(selectedTracks)}
              className="px-3 h-7 rounded-lg bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] disabled:opacity-40 border border-[var(--border-subtle)] text-[12px] font-medium inline-flex items-center gap-1.5 cursor-pointer"
            >
              <ListPlus className="w-3.5 h-3.5" /> 下一首播放
            </button>

            {(onAddToMixed || onCreateMixedWithTracks) && (
              <div className="relative" data-track-menu="">
                <button
                  type="button"
                  disabled={selectedTracks.length === 0}
                  onClick={(e) => {
                    e.stopPropagation();
                    setBatchMixMenuOpen((v) => !v);
                  }}
                  className="px-3 h-7 rounded-lg bg-[var(--accent)] hover:brightness-110 disabled:opacity-40 text-white text-[12px] font-semibold inline-flex items-center gap-1.5 cursor-pointer"
                >
                  <Layers className="w-3.5 h-3.5" /> 加入混合歌单
                </button>
                {batchMixMenuOpen && (
                  <div
                    data-track-menu=""
                    onClick={(e) => e.stopPropagation()}
                    style={{
                      background: 'var(--panel-bg, var(--bg-modal))',
                      border: '1px solid var(--border-strong)',
                      boxShadow: '0 16px 40px rgba(0,0,0,0.42)',
                    }}
                    className="popover-enter absolute right-0 top-9 z-40 w-[216px] max-h-[260px] overflow-y-auto rounded-[12px] p-1.5 text-[12.5px] glass-panel"
                  >
                    {mixedPlaylists.map((mix) => (
                      <button
                        key={mix.id}
                        type="button"
                        onClick={() => {
                          setBatchMixMenuOpen(false);
                          onAddToMixed?.(mix.id, selectedTracks);
                        }}
                        className="w-full px-2.5 py-1.5 rounded-lg text-left hover:bg-[var(--bg-hover)] flex items-center justify-between gap-2 cursor-pointer"
                      >
                        <span className="truncate">{mix.name}</span>
                        <span className="text-[11px] text-[var(--text-muted)] tnum shrink-0">{mix.trackCount}</span>
                      </button>
                    ))}
                    {mixedPlaylists.length > 0 && <div className="my-1 border-t border-[var(--border-subtle)]" />}
                    <button
                      type="button"
                      onClick={() => {
                        setBatchMixMenuOpen(false);
                        onCreateMixedWithTracks?.(selectedTracks);
                      }}
                      className="w-full px-2.5 py-1.5 rounded-lg text-left text-[var(--accent)] font-medium hover:bg-[var(--bg-hover)] flex items-center gap-1.5 cursor-pointer"
                    >
                      <Plus className="w-3.5 h-3.5" /> 新建歌单并加入…
                    </button>
                  </div>
                )}
              </div>
            )}

            {canRemove && (onBatchRemove || onRemoveTrack) && (
              <button
                type="button"
                disabled={selectedTracks.length === 0}
                onClick={() => {
                  if (onBatchRemove) onBatchRemove(selectedTracks);
                  else if (onRemoveTrack) selectedTracks.forEach((t) => onRemoveTrack(t));
                }}
                className="px-3 h-7 rounded-lg bg-[#FA2D48]/14 hover:bg-[#FA2D48]/22 disabled:opacity-40 text-[#FA2D48] text-[12px] font-semibold inline-flex items-center gap-1.5 cursor-pointer"
              >
                <Trash2 className="w-3.5 h-3.5" /> {removeLabel}
              </button>
            )}

            <button
              type="button"
              onClick={() => setBatchMode(false)}
              className="px-2.5 h-7 rounded-lg hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] text-[12px] inline-flex items-center gap-1 cursor-pointer"
            >
              <X className="w-3.5 h-3.5" /> 退出批量
            </button>
          </div>
        </div>
      )}

      {count > 0 && <div aria-hidden className="h-px bg-[var(--border-subtle)] mx-2.5 mb-1.5" />}
      {start > 0 && <div aria-hidden style={{ height: start * 54 }} />}
      {tracks.slice(start, end).map((track, index) => {
        const idx = start + index;
        const rowKey = trackIdentityKey(track);
        const active = currentKey !== '' && rowKey === currentKey;
        const selected = batchMode && selectedKeys.has(rowKey);
        return (
          <TrackRow
            key={`${rowKey}-${idx}`}
            track={track}
            idx={idx}
            staggerIdx={idx - visibleStart}
            tracks={tracks}
            active={active}
            isPlaying={active && isPlaying}
            isLoading={active && isLoading}
            showSourceBadge={showSourceBadge}
            batchMode={batchMode}
            selected={selected}
            onToggleSelect={handleToggleSelect}
            onPlay={onPlay}
            onToggleLike={onToggleLike}
            onOpenArtist={onOpenArtist}
            onOpenAlbum={onOpenAlbum}
            openContextMenu={openContextMenu}
            openMoreMenu={openMoreMenu}
          />
        );
      })}

      {end < count && <div aria-hidden style={{ height: (count - end) * 54 }} />}

      {/* Theme-aware Right-Click / More Context Menu */}
      {menu && (
        <div
          data-track-menu=""
          onClick={(e) => e.stopPropagation()}
          style={{
            left: menu.x,
            top: menu.y,
            background: 'var(--panel-bg, var(--bg-modal))',
            border: '1px solid var(--border-strong)',
            boxShadow: '0 18px 44px rgba(0, 0, 0, 0.48)',
          }}
          className="popover-enter fixed z-50 max-h-[min(370px,92vh)] overflow-y-auto w-[232px] rounded-[13px] p-1.5 text-[12.5px] glass-surface"
        >
          {/* Mini preview header */}
          <div className="flex items-center gap-2 px-2 py-1.5 mb-1 border-b border-[var(--border-subtle)]">
            {menu.track.thumbCoverUrl || menu.track.coverUrl ? (
              <img
                src={resizeCoverUrl(menu.track.thumbCoverUrl || menu.track.coverUrl, 120)}
                alt=""
                className="w-8 h-8 rounded-[6px] object-cover shrink-0"
              />
            ) : (
              <div className="w-8 h-8 rounded-[6px] bg-[var(--bg-surface)] flex items-center justify-center shrink-0">
                <Music2 className="w-3.5 h-3.5 text-[var(--text-muted)]" />
              </div>
            )}
            <div className="min-w-0">
              <div className="font-semibold text-[var(--text-primary)] truncate text-[12px]">
                {isMenuBatch ? `已选中 ${menu.targets.length} 首歌曲` : menu.track.name}
              </div>
              <div className="text-[10.5px] text-[var(--text-secondary)] truncate">
                {isMenuBatch ? `包含《${menu.track.name}》等` : menu.track.artists}
              </div>
            </div>
          </div>

          {!isMenuBatch && (
            <button
              onClick={() => {
                onPlay(menu.track, tracks);
                setMenu(null);
              }}
              className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] cursor-pointer"
            >
              <Play className="w-3.5 h-3.5" /> 立即播放
            </button>
          )}

          <button
            onClick={() => {
              handlePlayNextTargets(menu.targets);
              setMenu(null);
            }}
            className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] cursor-pointer"
          >
            <ListPlus className="w-3.5 h-3.5" />
            {isMenuBatch ? `下一首播放（${menu.targets.length} 首）` : '下一首播放'}
          </button>

          <button
            onClick={() => {
              if (!batchMode) {
                const k = trackIdentityKey(menu.track);
                setBatchMode(true);
                setSelectedKeys(new Set([k]));
                anchorIndexRef.current = tracks.findIndex((t) => trackIdentityKey(t) === k);
              } else {
                setBatchMode(false);
              }
              setMenu(null);
            }}
            className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] cursor-pointer"
          >
            <CheckSquare className="w-3.5 h-3.5" />
            {batchMode ? '退出批量选择' : '批量选择'}
          </button>

          {!isMenuBatch && menu.track.source !== 'Local' && !isMenuPrivateCloud && (
            <button
              onClick={() => {
                onToggleLike(menu.track);
                setMenu(null);
              }}
              className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] cursor-pointer"
            >
              <Heart className={`w-3.5 h-3.5 ${menu.track.isLiked ? 'fill-[#FA2D48] text-[#FA2D48]' : ''}`} />
              {menu.track.isLiked ? '取消喜欢' : '喜欢这首歌'}
            </button>
          )}

          {/* Add to Mixed Playlist submenu */}
          {(onAddToMixed || onCreateMixedWithTracks) && (
            <div className="relative">
              <button
                onClick={() =>
                  setMenu((m) => (m ? { ...m, showMixed: !m.showMixed, showPlaylists: false } : null))
                }
                className="w-full px-2.5 py-1.5 rounded-lg flex items-center justify-between hover:bg-[var(--bg-hover)] cursor-pointer"
              >
                <span className="flex items-center gap-2.5">
                  <Layers className="w-3.5 h-3.5" />
                  {isMenuBatch ? `加入混合歌单（${menu.targets.length} 首）` : '加入混合歌单'}
                </span>
                <ChevronRight
                  className={`w-3.5 h-3.5 text-[var(--text-muted)] transition-transform ${
                    menu.showMixed ? 'rotate-90' : ''
                  }`}
                />
              </button>
              {menu.showMixed && (
                <div
                  style={{ background: 'var(--bg-modal)', border: '1px solid var(--border-strong)' }}
                  className="mt-1 mb-1 max-h-[168px] overflow-y-auto rounded-lg p-1 space-y-0.5"
                >
                  {mixedPlaylists.map((mix) => (
                    <button
                      key={`add-mix-${mix.id}`}
                      onClick={() => {
                        onAddToMixed?.(mix.id, menu.targets);
                        setMenu(null);
                      }}
                      className="w-full px-2 py-1 rounded text-left text-[12px] flex items-center justify-between gap-2 hover:bg-[var(--bg-hover)] cursor-pointer"
                    >
                      <span className="truncate">{mix.name}</span>
                      <span className="text-[10.5px] text-[var(--text-muted)] tnum shrink-0">{mix.trackCount}</span>
                    </button>
                  ))}
                  {mixedPlaylists.length > 0 && <div className="my-0.5 border-t border-[var(--border-subtle)]" />}
                  <button
                    onClick={() => {
                      onCreateMixedWithTracks?.(menu.targets);
                      setMenu(null);
                    }}
                    className="w-full px-2 py-1 rounded text-left text-[12px] font-medium text-[var(--accent)] flex items-center gap-1.5 hover:bg-[var(--bg-hover)] cursor-pointer"
                  >
                    <Plus className="w-3 h-3" /> 新建歌单并加入…
                  </button>
                </div>
              )}
            </div>
          )}

          {!isMenuBatch && !isMenuPrivateCloud && compatiblePlaylists.length > 0 && (
            <div className="relative">
              <button
                onClick={() =>
                  setMenu((m) => (m ? { ...m, showPlaylists: !m.showPlaylists, showMixed: false } : null))
                }
                className="w-full px-2.5 py-1.5 rounded-lg flex items-center justify-between hover:bg-[var(--bg-hover)] cursor-pointer"
              >
                <span className="flex items-center gap-2.5">
                  <PlusCircle className="w-3.5 h-3.5" /> 收藏到平台歌单
                </span>
                <ChevronRight
                  className={`w-3.5 h-3.5 text-[var(--text-muted)] transition-transform ${
                    menu.showPlaylists ? 'rotate-90' : ''
                  }`}
                />
              </button>
              {menu.showPlaylists && (
                <div
                  style={{ background: 'var(--bg-modal)', border: '1px solid var(--border-strong)' }}
                  className="mt-1 mb-1 max-h-[160px] overflow-y-auto rounded-lg p-1 space-y-0.5"
                >
                  {compatiblePlaylists.map((pl) => (
                    <button
                      key={`add-${pl.id}-${pl.externalId}`}
                      onClick={() => {
                        onAddToPlaylist(pl, menu.track);
                        setMenu(null);
                      }}
                      className="w-full px-2 py-1 rounded text-left text-[12px] truncate hover:bg-[var(--bg-hover)] cursor-pointer"
                    >
                      {pl.name}
                    </button>
                  ))}
                </div>
              )}
            </div>
          )}

          {!isMenuBatch && (
            <>
              <div className="my-1 border-t border-[var(--border-subtle)]" />

              {menu.track.source !== 'Local' && !isMenuPrivateCloud && (
                <>
                  <div className="max-h-28 overflow-y-auto">
                    {artistsOf(menu.track).map((artist, i) => (
                      <button
                        key={i}
                        onClick={() => {
                          onOpenArtist(artist);
                          setMenu(null);
                        }}
                        className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] cursor-pointer"
                      >
                        <User className="size-3.5 shrink-0" />
                        <span className="truncate">查看歌手 · {artist.name}</span>
                      </button>
                    ))}
                  </div>
                  {(menu.track.albumId > 0 || menu.track.externalAlbumId) && (
                    <button
                      onClick={() => {
                        onOpenAlbum(menu.track);
                        setMenu(null);
                      }}
                      className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] cursor-pointer"
                    >
                      <Disc3 className="w-3.5 h-3.5" /> 查看专辑
                    </button>
                  )}
                </>
              )}

              <button
                onClick={() => {
                  navigator.clipboard?.writeText(`${menu.track.name} - ${menu.track.artists}`);
                  setMenu(null);
                }}
                className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] cursor-pointer"
              >
                <Copy className="w-3.5 h-3.5" /> 复制歌名与歌手
              </button>

              {menu.track.source === 'Local' && onOpenLocalFolder && (
                <button
                  onClick={() => {
                    onOpenLocalFolder(menu.track);
                    setMenu(null);
                  }}
                  className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] cursor-pointer"
                >
                  <FolderOpen className="w-3.5 h-3.5" /> 打开文件所在位置
                </button>
              )}
            </>
          )}

          {canRemove && (onBatchRemove || onRemoveTrack) && (
            <>
              <div className="my-1 border-t border-[var(--border-subtle)]" />
              <button
                onClick={() => {
                  if (isMenuBatch && onBatchRemove) onBatchRemove(menu.targets);
                  else if (isMenuBatch && onRemoveTrack) menu.targets.forEach((t) => onRemoveTrack(t));
                  else if (onBatchRemove && menu.targets.length === 1 && !onRemoveTrack) onBatchRemove(menu.targets);
                  else onRemoveTrack?.(menu.track);
                  setMenu(null);
                }}
                className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2.5 text-[#FF4D6A] hover:bg-[#FA2D48]/15 cursor-pointer font-medium"
              >
                <Trash2 className="w-3.5 h-3.5" />
                {isMenuBatch ? `${removeLabel}（${menu.targets.length} 首）` : removeLabel}
              </button>
            </>
          )}
        </div>
      )}
    </div>
  );
});
