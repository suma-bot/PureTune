import { observeSize } from '../windowEvents';
import React, { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import {
  Play,
  Shuffle,
  Info,
  Star,
  Plus,
  ChevronRight,
  ChevronLeft,
  X,
  Disc3,
  Search,
  ArrowUpDown,
} from 'lucide-react';
import { AlbumItem, MixedPlaylistSummary, MusicSource, PlaylistItem, TrackArtist, TrackItem } from '../types';
import { resizeCoverUrl } from '../cover';
import { TrackTable } from './TrackTable';
import { HeartGlyph } from './HeartGlyph';
import { useModalPresence } from './useModalPresence';

export interface ArtistPageData {
  id: number;
  externalId: string;
  source: MusicSource;
  name: string;
  avatarUrl: string;
  briefDesc: string;
  isFollowed: boolean;
  tracks: TrackItem[];
  albums: AlbumItem[];
}

export type ArtistAlbumTab = 'all' | 'albums' | 'singles';

interface AlbumTabBarProps {
  value: ArtistAlbumTab;
  onChange: (next: ArtistAlbumTab) => void;
  allCount: number;
  albumsCount: number;
  singlesCount: number;
  size?: 'sm' | 'md';
}

const AlbumTabBar: React.FC<AlbumTabBarProps> = ({
  value,
  onChange,
  allCount,
  albumsCount,
  singlesCount,
  size = 'sm',
}) => {
  const hostRef = useRef<HTMLDivElement>(null);
  const btnRefs = useRef<Record<string, HTMLButtonElement | null>>({});
  const [pill, setPill] = useState<{ left: number; width: number; ready: boolean }>({
    left: 0,
    width: 0,
    ready: false,
  });

  const tabs = useMemo(
    () => [
      { id: 'all' as const, label: `全部 ${allCount}` },
      { id: 'albums' as const, label: `专辑 ${albumsCount}` },
      { id: 'singles' as const, label: `单曲与 EP ${singlesCount}` },
    ],
    [allCount, albumsCount, singlesCount]
  );

  useLayoutEffect(() => {
    const measure = () => {
      const btn = btnRefs.current[value];
      const host = hostRef.current;
      if (!btn || !host) return;
      const left = btn.offsetLeft, width = btn.offsetWidth;
      setPill(prev => prev.ready && prev.left === left && prev.width === width ? prev : { left, width, ready: true });
    };
    measure();
    if (hostRef.current) return observeSize(measure, hostRef.current);
  }, [value, allCount, albumsCount, singlesCount]);

  return (
    <div
      ref={hostRef}
      className={`relative inline-flex items-center gap-0.5 p-0.5 rounded-full bg-[var(--bg-surface)] border border-[var(--border-subtle)] ${
        size === 'md' ? 'text-[12px]' : 'text-[11.5px]'
      }`}
    >
      {pill.ready && (
        <span
          aria-hidden="true"
          style={{
            transform: `translate3d(${pill.left}px, 0, 0)`,
            width: pill.width,
          }}
          className="pointer-events-none absolute top-0.5 bottom-0.5 left-0 rounded-full bg-[var(--bg-hover)] shadow-xs transition-[transform,width] duration-300 ease-[cubic-bezier(0.22,1,0.36,1)]"
        />
      )}
      {tabs.map((tab) => (
        <button
          key={tab.id}
          ref={(el) => {
            btnRefs.current[tab.id] = el;
          }}
          onClick={() => onChange(tab.id)}
          className={`relative z-10 ${size === 'md' ? 'px-3' : 'px-2.5'} py-1 rounded-full transition-colors duration-200 cursor-pointer tnum ${
            value === tab.id
              ? 'text-[var(--text-primary)] font-semibold'
              : 'text-[var(--text-secondary)] hover:text-[var(--text-primary)]'
          }`}
        >
          {tab.label}
        </button>
      ))}
    </div>
  );
};

interface ArtistViewProps {
  artist: ArtistPageData;
  isDark: boolean;
  currentTrack: TrackItem | null;
  isPlaying: boolean;
  isLoading: boolean;
  onPlayTrack: (t: TrackItem, queue?: TrackItem[]) => void;
  onToggleLike: (t: TrackItem) => void;
  onCollectTrack: (t: TrackItem) => void;
  onOpenAlbum: (album: AlbumItem) => void;
  onOpenAllTracks: () => void;
  onOpenAllAlbums: (tab: ArtistAlbumTab) => void;
  onToggleFollow: () => void;
}

export const ArtistView: React.FC<ArtistViewProps> = ({
  artist,
  isDark,
  currentTrack,
  isPlaying,
  isLoading,
  onPlayTrack,
  onToggleLike,
  onCollectTrack,
  onOpenAlbum,
  onOpenAllTracks,
  onOpenAllAlbums,
  onToggleFollow,
}) => {
  const [bioOpen, setBioOpen] = useState(false);
  const bioModal = useModalPresence(bioOpen ? true : null);
  const [albumTab, setAlbumTab] = useState<ArtistAlbumTab>('all');
  const topSongsRailRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (!bioOpen) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        e.stopPropagation();
        setBioOpen(false);
      }
    };
    window.addEventListener('keydown', onKey, true);
    return () => window.removeEventListener('keydown', onKey, true);
  }, [bioOpen]);

  const sortedAlbums = useMemo(() => {
    const arr = [...artist.albums];
    arr.sort((a, b) => (b.publishTimeMs || 0) - (a.publishTimeMs || 0));
    return arr;
  }, [artist.albums]);

  const fullAlbums = useMemo(() => sortedAlbums.filter((a) => a.size >= 4 || a.size === 0), [sortedAlbums]);
  const singleEps = useMemo(() => sortedAlbums.filter((a) => a.size > 0 && a.size < 4), [sortedAlbums]);

  const activeAlbums = useMemo(() => {
    return albumTab === 'albums' ? fullAlbums : albumTab === 'singles' ? singleEps : sortedAlbums;
  }, [albumTab, fullAlbums, singleEps, sortedAlbums]);

  const previewAlbums = useMemo(() => activeAlbums.slice(0, 10), [activeAlbums]);
  const topTracksPreview = useMemo(() => artist.tracks.slice(0, 24), [artist.tracks]);

  const isSameTrack = (t: TrackItem) =>
    !!currentTrack &&
    currentTrack.source === t.source &&
    ((t.id > 0 && currentTrack.id === t.id) || (!!t.externalId && currentTrack.externalId === t.externalId));

  return (
    <div className="relative isolate pb-[128px]">
      {/* Subtle top warm atmospheric portrait wash fading smoothly into page canvas */}
      {artist.avatarUrl && (
        <div
          aria-hidden="true"
          className="pointer-events-none absolute -top-14 -left-10 -right-8 h-[360px] overflow-hidden -z-10"
          style={{
            maskImage: 'linear-gradient(to bottom, black 0%, rgba(0,0,0,0.45) 58%, transparent 100%)',
            WebkitMaskImage: 'linear-gradient(to bottom, black 0%, rgba(0,0,0,0.45) 58%, transparent 100%)',
          }}
        >
          <img
            src={resizeCoverUrl(artist.avatarUrl, 120)}
            alt=""
            decoding="async"
            className="w-full h-full object-cover scale-125"
            style={{
              filter: 'blur(78px) saturate(1.25)',
              opacity: isDark ? 0.30 : 0.12,
            }}
          />
        </div>
      )}

      {/* ── Centered Artist Hero Stage ── */}
      <section className="flex flex-col items-center text-center pt-4 pb-8">
        <div className="w-[164px] h-[164px] rounded-full overflow-hidden bg-[var(--bg-surface)] ring-1 ring-[var(--border-subtle)] shadow-[0_18px_42px_-10px_rgba(0,0,0,0.42)] shrink-0">
          {artist.avatarUrl ? (
            <img
              src={resizeCoverUrl(artist.avatarUrl, 360)}
              alt=""
              className="w-full h-full object-cover"
            />
          ) : (
            <div className="w-full h-full flex items-center justify-center text-[42px] font-bold text-[var(--text-muted)]">
              {artist.name?.[0] || '艺'}
            </div>
          )}
        </div>

        <h1 className="page-title mt-4">{artist.name}</h1>

        {/* Centered 3-button action trio: Info (i) · Hero Play · Follow (Star) */}
        <div className="mt-4 flex items-center justify-center gap-4">
          <button
            onClick={() => artist.briefDesc && setBioOpen(true)}
            disabled={!artist.briefDesc}
            title={artist.briefDesc ? '查看歌手简介' : '暂无歌手简介'}
            className="w-9 h-9 rounded-full bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] disabled:opacity-35 border border-[var(--border-subtle)] flex items-center justify-center text-[var(--text-secondary)] hover:text-[var(--text-primary)] transition-colors cursor-pointer disabled:cursor-default"
          >
            <Info className="w-[16px] h-[16px]" strokeWidth={1.9} />
          </button>

          <button
            onClick={() => {
              if (artist.tracks.length > 0) onPlayTrack(artist.tracks[0], artist.tracks);
            }}
            disabled={artist.tracks.length === 0}
            title={`播放 ${artist.name} 热门歌曲`}
            className={`w-[52px] h-[52px] rounded-full flex items-center justify-center shadow-[0_10px_28px_-6px_rgba(0,0,0,0.45)] hover:scale-[1.04] active:scale-[0.95] disabled:opacity-40 transition-transform cursor-pointer ${
              isDark ? 'bg-white text-[#121214]' : 'bg-[#1d1d1f] text-white'
            }`}
          >
            <Play className="w-[22px] h-[22px] fill-current ml-0.5" />
          </button>

          <button
            onClick={onToggleFollow}
            title={artist.isFollowed ? '已关注（点击取消）' : '关注艺人'}
            aria-pressed={artist.isFollowed}
            className={`w-9 h-9 rounded-full border flex items-center justify-center transition-colors cursor-pointer ${
              artist.isFollowed
                ? 'bg-[var(--accent-soft)] border-[var(--accent)]/40 text-[var(--accent)]'
                : 'bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border-[var(--border-subtle)] text-[var(--text-secondary)] hover:text-[var(--text-primary)]'
            }`}
          >
            <Star className={`w-[16px] h-[16px] ${artist.isFollowed ? 'fill-current' : ''}`} strokeWidth={1.9} />
          </button>
        </div>
      </section>

      {/* ── Top Songs 3-Row Multi-Column Shelf (Full Width) — clicking header jumps to dedicated all-tracks page ── */}
      {artist.tracks.length > 0 && (
        <section className="mb-9 min-w-0">
          <div className="flex items-center justify-between mb-3">
            <button
              onClick={onOpenAllTracks}
              title={`查看全部 ${artist.tracks.length} 首歌曲`}
              className="group/hdr inline-flex items-center gap-0.5 text-[15px] font-bold text-[var(--text-primary)] hover:text-[var(--accent)] transition-colors cursor-pointer"
            >
              <span>歌曲排行</span>
              <ChevronRight className="w-4 h-4 opacity-70 group-hover/hdr:translate-x-0.5 transition-transform duration-200" />
            </button>
            <div className="flex items-center gap-1">
              {topTracksPreview.length > 9 && (
                <>
                  <button
                    aria-label="上一列歌曲"
                    onClick={() => topSongsRailRef.current?.scrollBy({ left: -560, behavior: 'smooth' })}
                    className="size-7 rounded-full hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] flex items-center justify-center cursor-pointer transition-colors"
                  >
                    <ChevronLeft className="w-4 h-4" />
                  </button>
                  <button
                    aria-label="下一列歌曲"
                    onClick={() => topSongsRailRef.current?.scrollBy({ left: 560, behavior: 'smooth' })}
                    className="size-7 rounded-full hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] flex items-center justify-center cursor-pointer transition-colors"
                  >
                    <ChevronRight className="w-4 h-4" />
                  </button>
                </>
              )}
            </div>
          </div>

          <div
            ref={topSongsRailRef}
            className="grid grid-rows-3 grid-flow-col auto-cols-[minmax(272px,312px)] gap-x-4 gap-y-0.5 overflow-x-auto [scrollbar-width:none]"
          >
            {topTracksPreview.map((t, idx) => {
              const active = isSameTrack(t);
              return (
                <div
                  key={`ar-top-${t.source}-${t.id}-${idx}`}
                  onClick={() => onPlayTrack(t, artist.tracks)}
                  className={`group min-w-0 w-full h-[52px] px-2 rounded-[9px] flex items-center gap-2.5 border-b border-[var(--border-subtle)]/55 transition-colors cursor-pointer ${
                    active ? 'bg-[var(--accent-soft)]' : 'hover:bg-[var(--bg-hover)]'
                  }`}
                >
                  <div className="relative w-10 h-10 rounded-[6px] overflow-hidden bg-[var(--bg-surface)] shrink-0 cover-thumb">
                    {t.thumbCoverUrl || t.coverUrl ? (
                      <img
                        src={resizeCoverUrl(t.thumbCoverUrl || t.coverUrl, 120)}
                        alt=""
                        loading="lazy"
                        decoding="async"
                        className="w-full h-full object-cover"
                      />
                    ) : (
                      <div className="w-full h-full flex items-center justify-center text-[var(--text-muted)]">
                        <Disc3 className="w-4 h-4" />
                      </div>
                    )}
                    <div
                      className={`absolute inset-0 bg-black/40 flex items-center justify-center text-white transition-opacity ${
                        active ? 'opacity-100' : 'opacity-0 group-hover:opacity-100'
                      }`}
                    >
                      {active && (isPlaying || isLoading) ? (
                        <div className="flex items-end gap-[2px] h-3">
                          <span className="w-[2.5px] bg-white rounded-full animate-[eqBar_0.8s_ease-in-out_infinite]" style={{ height: '65%' }} />
                          <span className="w-[2.5px] bg-white rounded-full animate-[eqBar_0.65s_ease-in-out_infinite_0.15s]" style={{ height: '100%' }} />
                          <span className="w-[2.5px] bg-white rounded-full animate-[eqBar_0.9s_ease-in-out_infinite_0.3s]" style={{ height: '45%' }} />
                        </div>
                      ) : (
                        <Play className="w-3.5 h-3.5 fill-current ml-0.5" />
                      )}
                    </div>
                  </div>

                  <div className="min-w-0 flex-1">
                    <div
                      className={`text-[13px] font-medium truncate leading-snug ${
                        active ? 'text-[var(--accent)]' : 'text-[var(--text-primary)]'
                      }`}
                    >
                      {t.name}
                    </div>
                    <div className="text-[11.5px] text-[var(--text-secondary)] truncate leading-snug">
                      {t.album || t.artists}
                    </div>
                  </div>

                  <div
                    onClick={(e) => e.stopPropagation()}
                    className="flex items-center gap-1 shrink-0"
                  >
                    <button
                      onClick={() => onToggleLike(t)}
                      title={t.isLiked ? '取消喜欢' : '喜欢'}
                      className={`w-7 h-7 rounded-full flex items-center justify-center hover:bg-[var(--bg-surface)] active:scale-90 cursor-pointer transition-all ${
                        t.isLiked
                          ? 'text-[#FA2D48]'
                          : 'text-[var(--text-secondary)] opacity-75 group-hover:opacity-100 hover:text-[#FA2D48]'
                      }`}
                    >
                      <HeartGlyph liked={!!t.isLiked} className={`w-3.5 h-3.5 ${t.isLiked ? 'fill-current' : ''}`} strokeWidth={2} />
                    </button>
                    <button
                      onClick={() => onCollectTrack(t)}
                      title="收藏到歌单"
                      className="w-7 h-7 rounded-full flex items-center justify-center hover:bg-[var(--bg-surface)] text-[var(--text-secondary)] opacity-75 group-hover:opacity-100 hover:text-[var(--text-primary)] transition-colors cursor-pointer"
                    >
                      <Plus className="w-3.5 h-3.5" strokeWidth={2} />
                    </button>
                  </div>
                </div>
              );
            })}
          </div>
        </section>
      )}

      {/* ── Discography Preview (5-column big artwork grid) — View All opens dedicated albums page ── */}
      {sortedAlbums.length > 0 && (
        <section>
          <div className="flex flex-wrap items-center justify-between gap-3 mb-4">
            <div className="flex items-center gap-3">
              <button
                onClick={() => onOpenAllAlbums(albumTab)}
                className="group/hdr inline-flex items-center gap-1 section-title hover:text-[var(--accent)] transition-colors cursor-pointer"
              >
                <span>代表专辑</span>
                <span className="text-[13px] font-normal text-[var(--text-secondary)] ml-0.5 tnum">{activeAlbums.length}</span>
                <ChevronRight className="w-4 h-4 opacity-70 group-hover/hdr:translate-x-0.5 transition-transform duration-200" />
              </button>
              {singleEps.length > 0 && fullAlbums.length > 0 && (
                <AlbumTabBar
                  value={albumTab}
                  onChange={setAlbumTab}
                  allCount={sortedAlbums.length}
                  albumsCount={fullAlbums.length}
                  singlesCount={singleEps.length}
                  size="sm"
                />
              )}
            </div>

            {activeAlbums.length > 10 && (
              <button
                onClick={() => onOpenAllAlbums(albumTab)}
                className="inline-flex items-center gap-0.5 text-[12.5px] font-medium text-[var(--text-secondary)] hover:text-[var(--accent)] transition-colors cursor-pointer"
              >
                <span>查看全部（{activeAlbums.length} 张）</span>
                <ChevronRight className="w-3.5 h-3.5" />
              </button>
            )}
          </div>

          <div key={`ar-alb-grid-${albumTab}`} className="tab-grid-enter grid grid-cols-2 sm:grid-cols-3 md:grid-cols-4 lg:grid-cols-5 gap-5">
            {previewAlbums.map((al) => (
              <div
                key={`aral-${al.source}-${al.id}-${al.externalId}`}
                onClick={() => onOpenAlbum(al)}
                className="group cursor-pointer shelf-card-lift"
              >
                <div className="aspect-square rounded-[10px] overflow-hidden bg-[var(--bg-surface)] cover-frame">
                  {al.coverUrl ? (
                    <img
                      src={resizeCoverUrl(al.coverUrl, 360)}
                      loading="lazy"
                      decoding="async"
                      alt=""
                      className="w-full h-full object-cover group-hover:scale-105 transition-transform duration-500"
                    />
                  ) : (
                    <div className="w-full h-full flex items-center justify-center text-[var(--text-muted)]">
                      <Disc3 className="w-10 h-10" />
                    </div>
                  )}
                  <div className="absolute right-2.5 bottom-2.5 w-9 h-9 rounded-full bg-[var(--accent)] text-white shadow-lg flex items-center justify-center opacity-0 translate-y-1 group-hover:opacity-100 group-hover:translate-y-0 transition-all duration-200">
                    <Play className="w-4 h-4 fill-current ml-0.5" />
                  </div>
                </div>
                <div className="mt-2 song-title line-clamp-2 leading-snug text-[var(--text-primary)]">
                  {al.name}
                </div>
                <div className="text-[11.5px] text-[var(--text-secondary)] mt-0.5 tnum">
                  {al.yearText}
                  {al.yearText && al.size > 0 ? ' · ' : ''}
                  {al.size > 0 ? `${al.size} 首` : ''}
                </div>
              </div>
            ))}
          </div>

          {activeAlbums.length > 10 && (
            <div className="mt-6 flex justify-center">
              <button
                onClick={() => onOpenAllAlbums(albumTab)}
                className="px-5 h-9 rounded-full bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border border-[var(--border-subtle)] text-[12.5px] font-medium text-[var(--text-primary)] inline-flex items-center gap-1 transition-colors cursor-pointer"
              >
                <span>查看全部 {activeAlbums.length} 张专辑</span>
                <ChevronRight className="w-3.5 h-3.5 opacity-75" />
              </button>
            </div>
          )}
        </section>
      )}

      {/* ── Artist Bio Modal (opened from centered 'i' button, smooth scale/fade via useModalPresence) ── */}
      {bioModal.content && (
        <div
          {...bioModal.props}
          onClick={() => setBioOpen(false)}
          className="fixed inset-0 z-50 bg-black/55 backdrop-blur-sm flex items-center justify-center p-6"
        >
          <div
            onClick={(e) => e.stopPropagation()}
            style={{ background: 'var(--panel-bg, var(--bg-modal))', border: '1px solid var(--border-strong)' }}
            className="glass-panel w-full max-w-[520px] rounded-2xl p-6 shadow-2xl"
          >
            <div className="flex items-center justify-between mb-3">
              <div className="flex items-center gap-3">
                {artist.avatarUrl && (
                  <img src={resizeCoverUrl(artist.avatarUrl, 120)} alt="" className="w-10 h-10 rounded-full object-cover" />
                )}
                <div>
                  <div className="text-[15px] font-bold text-[var(--text-primary)]">{artist.name}</div>
                  <div className="text-[11.5px] text-[var(--text-secondary)]">艺人简介</div>
                </div>
              </div>
              <button
                onClick={() => setBioOpen(false)}
                className="w-8 h-8 rounded-lg hover:bg-[var(--bg-hover)] flex items-center justify-center text-[var(--text-secondary)] hover:text-[var(--text-primary)] cursor-pointer"
              >
                <X className="w-4 h-4" />
              </button>
            </div>
            <p className="text-[13px] leading-relaxed text-[var(--text-secondary)] max-h-[340px] overflow-y-auto whitespace-pre-line">
              {artist.briefDesc}
            </p>
          </div>
        </div>
      )}
    </div>
  );
};

/* ══════════════════════════════════════════════════════════════════════════════
   Dedicated Sub-Page: Artist All Songs (route.kind === 'artist_tracks')
   ══════════════════════════════════════════════════════════════════════════════ */
interface ArtistTracksViewProps {
  artist: ArtistPageData;
  currentTrack: TrackItem | null;
  isPlaying: boolean;
  isLoading: boolean;
  userPlaylists: PlaylistItem[];
  mixedPlaylists?: MixedPlaylistSummary[];
  onPlayTrack: (t: TrackItem, queue?: TrackItem[], force?: boolean) => void;
  onInsertNext: (t: TrackItem) => void;
  onInsertNextBatch?: (tracks: TrackItem[]) => void;
  onToggleLike: (t: TrackItem) => void;
  onAddToPlaylist: (playlist: PlaylistItem, track: TrackItem) => void;
  onAddToMixed?: (mixId: string, tracks: TrackItem[]) => void;
  onCreateMixedWithTracks?: (tracks: TrackItem[], desc?: string) => void;
  onOpenArtist: (artist: TrackArtist) => void;
  onOpenAlbumFromTrack: (t: TrackItem) => void;
  onBackToArtist: () => void;
}

export const ArtistTracksView: React.FC<ArtistTracksViewProps> = ({
  artist,
  currentTrack,
  isPlaying,
  isLoading,
  userPlaylists,
  mixedPlaylists,
  onPlayTrack,
  onInsertNext,
  onInsertNextBatch,
  onToggleLike,
  onAddToPlaylist,
  onAddToMixed,
  onCreateMixedWithTracks,
  onOpenArtist,
  onOpenAlbumFromTrack,
  onBackToArtist,
}) => {
  const [filter, setFilter] = useState('');

  const filteredTracks = useMemo(() => {
    const kw = filter.trim().toLowerCase();
    if (!kw) return artist.tracks;
    return artist.tracks.filter(
      (t) =>
        t.name.toLowerCase().includes(kw) ||
        t.artists.toLowerCase().includes(kw) ||
        (t.album && t.album.toLowerCase().includes(kw))
    );
  }, [artist.tracks, filter]);

  return (
    <div className="pb-[128px] space-y-6">
      {/* Header */}
      <div className="flex flex-wrap items-end justify-between gap-4 pt-1">
        <div className="flex items-center gap-4 min-w-0">
          <button
            onClick={onBackToArtist}
            title={`返回 ${artist.name}`}
            className="w-14 h-14 rounded-full overflow-hidden bg-[var(--bg-surface)] ring-1 ring-[var(--border-subtle)] shrink-0 hover:scale-[1.04] transition-transform cursor-pointer"
          >
            {artist.avatarUrl ? (
              <img src={resizeCoverUrl(artist.avatarUrl, 120)} alt="" className="w-full h-full object-cover" />
            ) : (
              <div className="w-full h-full flex items-center justify-center text-lg font-bold text-[var(--text-muted)]">
                {artist.name?.[0] || '艺'}
              </div>
            )}
          </button>
          <div className="min-w-0">
            <button
              onClick={onBackToArtist}
              className="text-[12px] font-medium text-[var(--text-secondary)] hover:text-[var(--accent)] transition-colors cursor-pointer"
            >
              {artist.name}
            </button>
            <h1 className="page-title leading-tight">歌曲排行</h1>
            <div className="text-[12px] text-[var(--text-secondary)] mt-0.5 tnum">
              共 {artist.tracks.length} 首热门歌曲
            </div>
          </div>
        </div>

        <div className="flex flex-wrap items-center gap-2.5">
          <button
            onClick={() => {
              if (filteredTracks.length > 0) onPlayTrack(filteredTracks[0], filteredTracks, true);
            }}
            disabled={filteredTracks.length === 0}
            className="px-4 h-9 rounded-full bg-[var(--accent)] hover:brightness-110 disabled:opacity-40 text-white text-[13px] font-semibold inline-flex items-center gap-1.5 transition cursor-pointer"
          >
            <Play className="w-3.5 h-3.5 fill-current" /> 播放全部
          </button>
          <button
            onClick={() => {
              if (filteredTracks.length === 0) return;
              const shuffled = [...filteredTracks].sort(() => Math.random() - 0.5);
              onPlayTrack(shuffled[0], shuffled, true);
            }}
            disabled={filteredTracks.length === 0}
            className="px-4 h-9 rounded-full bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] disabled:opacity-40 border border-[var(--border-subtle)] text-[13px] font-medium inline-flex items-center gap-1.5 transition cursor-pointer"
          >
            <Shuffle className="w-3.5 h-3.5" /> 随机播放
          </button>
          <div className="relative">
            <Search className="w-3.5 h-3.5 text-[var(--text-muted)] absolute left-3 top-1/2 -translate-y-1/2 pointer-events-none" />
            <input
              value={filter}
              onChange={(e) => setFilter(e.target.value)}
              placeholder="筛选歌曲 / 专辑..."
              className="h-9 w-[200px] pl-8 pr-7 rounded-full bg-[var(--bg-surface)] border border-[var(--border-subtle)] text-[12.5px] text-[var(--text-primary)] placeholder:text-[var(--text-muted)] focus:outline-none focus:border-[var(--accent)]/60 transition-colors"
            />
            {filter && (
              <button
                onClick={() => setFilter('')}
                className="absolute right-2.5 top-1/2 -translate-y-1/2 text-[var(--text-muted)] hover:text-[var(--text-primary)] cursor-pointer"
              >
                <X className="w-3.5 h-3.5" />
              </button>
            )}
          </div>
        </div>
      </div>

      <TrackTable
        tracks={filteredTracks}
        currentTrack={currentTrack}
        isPlaying={isPlaying}
        isLoading={isLoading}
        userPlaylists={userPlaylists}
        mixedPlaylists={mixedPlaylists}
        onPlay={(t, q) => onPlayTrack(t, q)}
        onInsertNext={onInsertNext}
        onInsertNextBatch={onInsertNextBatch}
        onToggleLike={onToggleLike}
        onAddToPlaylist={onAddToPlaylist}
        onAddToMixed={onAddToMixed}
        onCreateMixedWithTracks={onCreateMixedWithTracks}
        onOpenArtist={onOpenArtist}
        onOpenAlbum={onOpenAlbumFromTrack}
      />
    </div>
  );
};

/* ══════════════════════════════════════════════════════════════════════════════
   Dedicated Sub-Page: Artist All Albums (route.kind === 'artist_albums')
   ══════════════════════════════════════════════════════════════════════════════ */
interface ArtistAlbumsViewProps {
  artist: ArtistPageData;
  initialTab?: ArtistAlbumTab;
  onOpenAlbum: (album: AlbumItem) => void;
  onBackToArtist: () => void;
}

export const ArtistAlbumsView: React.FC<ArtistAlbumsViewProps> = ({
  artist,
  initialTab = 'all',
  onOpenAlbum,
  onBackToArtist,
}) => {
  const [albumTab, setAlbumTab] = useState<ArtistAlbumTab>(initialTab);
  const [sortDesc, setSortDesc] = useState(true);
  const [filter, setFilter] = useState('');

  const sortedAlbums = useMemo(() => {
    const arr = [...artist.albums];
    arr.sort((a, b) =>
      sortDesc
        ? (b.publishTimeMs || 0) - (a.publishTimeMs || 0)
        : (a.publishTimeMs || 0) - (b.publishTimeMs || 0)
    );
    return arr;
  }, [artist.albums, sortDesc]);

  const fullAlbums = useMemo(() => sortedAlbums.filter((a) => a.size >= 4 || a.size === 0), [sortedAlbums]);
  const singleEps = useMemo(() => sortedAlbums.filter((a) => a.size > 0 && a.size < 4), [sortedAlbums]);

  const visibleAlbums = useMemo(() => {
    const base = albumTab === 'albums' ? fullAlbums : albumTab === 'singles' ? singleEps : sortedAlbums;
    const kw = filter.trim().toLowerCase();
    if (!kw) return base;
    return base.filter(
      (al) =>
        al.name.toLowerCase().includes(kw) ||
        (al.yearText && al.yearText.includes(kw)) ||
        (al.dateText && al.dateText.includes(kw))
    );
  }, [albumTab, fullAlbums, singleEps, sortedAlbums, filter]);

  return (
    <div className="pb-[128px] space-y-6">
      {/* Header */}
      <div className="flex flex-wrap items-end justify-between gap-4 pt-1">
        <div className="flex items-center gap-4 min-w-0">
          <button
            onClick={onBackToArtist}
            title={`返回 ${artist.name}`}
            className="w-14 h-14 rounded-full overflow-hidden bg-[var(--bg-surface)] ring-1 ring-[var(--border-subtle)] shrink-0 hover:scale-[1.04] transition-transform cursor-pointer"
          >
            {artist.avatarUrl ? (
              <img src={resizeCoverUrl(artist.avatarUrl, 120)} alt="" className="w-full h-full object-cover" />
            ) : (
              <div className="w-full h-full flex items-center justify-center text-lg font-bold text-[var(--text-muted)]">
                {artist.name?.[0] || '艺'}
              </div>
            )}
          </button>
          <div className="min-w-0">
            <button
              onClick={onBackToArtist}
              className="text-[12px] font-medium text-[var(--text-secondary)] hover:text-[var(--accent)] transition-colors cursor-pointer"
            >
              {artist.name}
            </button>
            <h1 className="page-title leading-tight">全部专辑</h1>
            <div className="text-[12px] text-[var(--text-secondary)] mt-0.5 tnum">
              共 {visibleAlbums.length} 张作品
            </div>
          </div>
        </div>

        <div className="flex flex-wrap items-center gap-2.5">
          {singleEps.length > 0 && fullAlbums.length > 0 && (
            <AlbumTabBar
              value={albumTab}
              onChange={setAlbumTab}
              allCount={sortedAlbums.length}
              albumsCount={fullAlbums.length}
              singlesCount={singleEps.length}
              size="md"
            />
          )}

          <button
            onClick={() => setSortDesc((v) => !v)}
            title="切换发行时间排序"
            className="px-3.5 h-9 rounded-full bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border border-[var(--border-subtle)] text-[12.5px] font-medium text-[var(--text-secondary)] hover:text-[var(--text-primary)] inline-flex items-center gap-1.5 transition-colors cursor-pointer"
          >
            <ArrowUpDown className="w-3.5 h-3.5" />
            <span>{sortDesc ? '最新优先' : '最早优先'}</span>
          </button>

          <div className="relative">
            <Search className="w-3.5 h-3.5 text-[var(--text-muted)] absolute left-3 top-1/2 -translate-y-1/2 pointer-events-none" />
            <input
              value={filter}
              onChange={(e) => setFilter(e.target.value)}
              placeholder="搜索专辑 / 年份..."
              className="h-9 w-[188px] pl-8 pr-7 rounded-full bg-[var(--bg-surface)] border border-[var(--border-subtle)] text-[12.5px] text-[var(--text-primary)] placeholder:text-[var(--text-muted)] focus:outline-none focus:border-[var(--accent)]/60 transition-colors"
            />
            {filter && (
              <button
                onClick={() => setFilter('')}
                className="absolute right-2.5 top-1/2 -translate-y-1/2 text-[var(--text-muted)] hover:text-[var(--text-primary)] cursor-pointer"
              >
                <X className="w-3.5 h-3.5" />
              </button>
            )}
          </div>
        </div>
      </div>

      {/* 5-column large artwork grid with staggered entrance */}
      {visibleAlbums.length > 0 ? (
        <div
          key={`all-alb-grid-${albumTab}-${sortDesc ? 'desc' : 'asc'}`}
          className="tab-grid-enter grid grid-cols-2 sm:grid-cols-3 md:grid-cols-4 lg:grid-cols-5 gap-5"
        >
          {visibleAlbums.map((al, i) => (
            <div
              key={`all-al-${al.source}-${al.id}-${al.externalId}`}
              onClick={() => onOpenAlbum(al)}
              style={i < 20 ? ({ '--delay': `${i * 22}ms` } as React.CSSProperties) : undefined}
              className={`group cursor-pointer shelf-card-lift ${i < 20 ? 'entry-row' : ''}`}
            >
              <div className="aspect-square rounded-[10px] overflow-hidden bg-[var(--bg-surface)] cover-frame">
                {al.coverUrl ? (
                  <img
                    src={resizeCoverUrl(al.coverUrl, 360)}
                    loading="lazy"
                    decoding="async"
                    alt=""
                    className="w-full h-full object-cover group-hover:scale-105 transition-transform duration-500"
                  />
                ) : (
                  <div className="w-full h-full flex items-center justify-center text-[var(--text-muted)]">
                    <Disc3 className="w-10 h-10" />
                  </div>
                )}
                <div className="absolute right-2.5 bottom-2.5 w-9 h-9 rounded-full bg-[var(--accent)] text-white shadow-lg flex items-center justify-center opacity-0 translate-y-1 group-hover:opacity-100 group-hover:translate-y-0 transition-all duration-200">
                  <Play className="w-4 h-4 fill-current ml-0.5" />
                </div>
              </div>
              <div className="mt-2 song-title line-clamp-2 leading-snug text-[var(--text-primary)]">
                {al.name}
              </div>
              <div className="text-[11.5px] text-[var(--text-secondary)] mt-0.5 tnum">
                {al.dateText || al.yearText}
                {(al.dateText || al.yearText) && al.size > 0 ? ' · ' : ''}
                {al.size > 0 ? `${al.size} 首` : ''}
              </div>
            </div>
          ))}
        </div>
      ) : (
        <div className="py-20 text-center text-[13px] text-[var(--text-secondary)]">
          未找到匹配的专辑
        </div>
      )}
    </div>
  );
};
