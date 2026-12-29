import React, { useMemo, useRef, useState } from 'react';
import {
  Play,
  Shuffle,
  Plus,
  ChevronRight,
  ChevronLeft,
  Disc3,
  Search,
  X,
} from 'lucide-react';
import {
  AlbumItem,
  ArtistSuggestion,
  MixedPlaylistSummary,
  MusicSource,
  PlaylistItem,
  TrackArtist,
  TrackItem,
} from '../types';
import { resizeCoverUrl } from '../cover';
import { TrackTable } from './TrackTable';
import { HeartGlyph } from './HeartGlyph';
import { ArtistLinks } from './ArtistLinks';
import { HeadphoneGlyph } from './HeadphoneGlyph';

export interface SearchPageData {
  keyword: string;
  tracks: TrackItem[];
  artists: ArtistSuggestion[];
  albums?: AlbumItem[];
  playlists: PlaylistItem[];
}

export type SearchSectionKind = 'artists' | 'albums' | 'tracks' | 'playlists';

interface SearchViewProps {
  data: SearchPageData;
  activeSource: MusicSource;
  currentTrack: TrackItem | null;
  isPlaying: boolean;
  isLoading: boolean;
  onPlayTrack: (t: TrackItem, queue?: TrackItem[], force?: boolean) => void;
  onToggleLike: (t: TrackItem) => void;
  onCollectTrack: (t: TrackItem) => void;
  onOpenArtist: (ar: ArtistSuggestion) => void;
  onOpenArtistFromTrack: (artist: TrackArtist) => void;
  onOpenAlbum: (al: AlbumItem) => void;
  onOpenPlaylist: (pl: PlaylistItem) => void;
  onOpenMore: (section: SearchSectionKind) => void;
}

export const SearchView: React.FC<SearchViewProps> = ({
  data,
  activeSource,
  currentTrack,
  isPlaying,
  isLoading,
  onPlayTrack,
  onToggleLike,
  onCollectTrack,
  onOpenArtist,
  onOpenArtistFromTrack,
  onOpenAlbum,
  onOpenPlaylist,
  onOpenMore,
}) => {
  const artistsRailRef = useRef<HTMLDivElement>(null);
  const albumsRailRef = useRef<HTMLDivElement>(null);
  const tracksRailRef = useRef<HTMLDivElement>(null);
  const playlistsRailRef = useRef<HTMLDivElement>(null);

  const albums = data.albums ?? [];

  const isSameTrack = (t: TrackItem) =>
    !!currentTrack &&
    currentTrack.source === t.source &&
    ((t.id > 0 && currentTrack.id === t.id) || (!!t.externalId && currentTrack.externalId === t.externalId));

  // Best results: top matched artist (if any) + top matching tracks (up to 8 cards in a clean 3-column grid)
  const bestItems = useMemo(() => {
    type BestCard =
      | { kind: 'artist'; artist: ArtistSuggestion }
      | { kind: 'track'; track: TrackItem };
    const list: BestCard[] = [];
    if (data.artists.length > 0) {
      list.push({ kind: 'artist', artist: data.artists[0] });
    }
    const maxTracks = list.length > 0 ? 7 : 8;
    for (const t of data.tracks.slice(0, maxTracks)) {
      list.push({ kind: 'track', track: t });
    }
    return list;
  }, [data.artists, data.tracks]);

  const topTracksPreview = useMemo(() => data.tracks.slice(0, 24), [data.tracks]);

  const isEmpty =
    data.tracks.length === 0 &&
    data.artists.length === 0 &&
    albums.length === 0 &&
    data.playlists.length === 0;

  return (
    <div className="pb-[128px] space-y-8">
      {/* Preserved PureTune Search Header */}
      <div>
        <div className="caption font-semibold text-[var(--text-secondary)]">
          搜索 · {activeSource === 'QQ' ? 'QQ 音乐' : '网易云音乐'}
        </div>
        <h1 className="page-title mt-0.5">“{data.keyword}”</h1>
      </div>

      {isEmpty && (
        <div className="py-20 text-center text-[13px] text-[var(--text-secondary)]">
          未找到与“{data.keyword}”相关的结果
        </div>
      )}

      {/* ── 1. 最佳结果 (3-column matte card grid) ── */}
      {bestItems.length > 0 && (
        <section>
          <div className="flex items-center justify-between mb-3">
            <h2 className="text-[15.5px] font-bold text-[var(--text-primary)]">最佳结果</h2>
          </div>
          <div className="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-3 gap-3.5">
            {bestItems.map((item, idx) => {
              if (item.kind === 'artist') {
                const ar = item.artist;
                return (
                  <div
                    key={`best-ar-${ar.source}-${ar.id}-${ar.externalId}`}
                    onClick={() => onOpenArtist(ar)}
                    style={{ '--delay': `${idx * 24}ms` } as React.CSSProperties}
                    className="entry-row group p-3 rounded-[12px] bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border border-[var(--border-subtle)]/70 flex items-center gap-3.5 transition-colors cursor-pointer"
                  >
                    <div className="w-[68px] h-[68px] rounded-full overflow-hidden bg-[var(--bg-hover)] ring-1 ring-[var(--border-subtle)] shrink-0">
                      {ar.avatarUrl ? (
                        <img
                          src={resizeCoverUrl(ar.avatarUrl, 120)}
                          alt=""
                          decoding="async"
                          className="w-full h-full object-cover group-hover:scale-105 transition-transform duration-500"
                        />
                      ) : (
                        <div className="w-full h-full flex items-center justify-center text-[22px] font-bold text-[var(--text-secondary)]">
                          {ar.name?.[0] || '艺'}
                        </div>
                      )}
                    </div>
                    <div className="min-w-0 flex-1">
                      <div className="text-[14.5px] font-semibold text-[var(--text-primary)] truncate leading-snug">
                        {ar.name}
                      </div>
                      <div className="text-[12px] text-[var(--text-secondary)] mt-0.5">艺人</div>
                    </div>
                    <ChevronRight className="w-4 h-4 text-[var(--text-muted)] group-hover:text-[var(--text-primary)] group-hover:translate-x-0.5 transition-all shrink-0" />
                  </div>
                );
              }

              const t = item.track;
              const active = isSameTrack(t);
              return (
                <div
                  key={`best-tr-${t.source}-${t.id}-${t.externalId}-${idx}`}
                  onClick={() => onPlayTrack(t, data.tracks)}
                  style={{ '--delay': `${idx * 24}ms` } as React.CSSProperties}
                  className={`entry-row group p-3 rounded-[12px] border flex items-center gap-3.5 transition-colors cursor-pointer ${
                    active
                      ? 'bg-[var(--accent-soft)] border-[var(--accent)]/30'
                      : 'bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border-[var(--border-subtle)]/70'
                  }`}
                >
                  <div className="relative w-[68px] h-[68px] rounded-[9px] overflow-hidden bg-[var(--bg-hover)] shrink-0 cover-frame">
                    {t.thumbCoverUrl || t.coverUrl ? (
                      <img
                        src={resizeCoverUrl(t.thumbCoverUrl || t.coverUrl, 120)}
                        alt=""
                        decoding="async"
                        className="w-full h-full object-cover group-hover:scale-105 transition-transform duration-500"
                      />
                    ) : (
                      <div className="w-full h-full flex items-center justify-center text-[var(--text-muted)]">
                        <Disc3 className="w-6 h-6" />
                      </div>
                    )}
                    <div
                      className={`absolute inset-0 bg-black/40 flex items-center justify-center text-white transition-opacity ${
                        active ? 'opacity-100' : 'opacity-0 group-hover:opacity-100'
                      }`}
                    >
                      {active && (isPlaying || isLoading) ? (
                        <div className="flex items-end gap-[2.5px] h-3.5">
                          <span className="w-[2.5px] bg-white rounded-full animate-[eqBar_0.8s_ease-in-out_infinite]" style={{ height: '65%' }} />
                          <span className="w-[2.5px] bg-white rounded-full animate-[eqBar_0.65s_ease-in-out_infinite_0.15s]" style={{ height: '100%' }} />
                          <span className="w-[2.5px] bg-white rounded-full animate-[eqBar_0.9s_ease-in-out_infinite_0.3s]" style={{ height: '45%' }} />
                        </div>
                      ) : (
                        <Play className="w-5 h-5 fill-current ml-0.5" />
                      )}
                    </div>
                  </div>
                  <div className="min-w-0 flex-1">
                    <div
                      className={`text-[14px] font-semibold truncate leading-snug ${
                        active ? 'text-[var(--accent)]' : 'text-[var(--text-primary)]'
                      }`}
                    >
                      {t.name}
                    </div>
                    <div className="text-[12px] text-[var(--text-secondary)] truncate mt-0.5">
                      歌曲 · {t.artists}
                    </div>
                  </div>
                </div>
              );
            })}
          </div>
        </section>
      )}

      {/* ── 2. 艺人 > (Horizontal large circular portraits) ── */}
      {data.artists.length > 0 && (
        <section>
          <div className="flex items-center justify-between mb-3.5">
            <button
              onClick={() => onOpenMore('artists')}
              className="group/hdr inline-flex items-center gap-0.5 text-[15.5px] font-bold text-[var(--text-primary)] hover:text-[var(--accent)] transition-colors cursor-pointer"
            >
              <span>艺人</span>
              <ChevronRight className="w-4 h-4 opacity-70 group-hover/hdr:translate-x-0.5 transition-transform duration-200" />
            </button>
            {data.artists.length > 6 && (
              <div className="flex items-center gap-1">
                <button
                  aria-label="上一组艺人"
                  onClick={() => artistsRailRef.current?.scrollBy({ left: -520, behavior: 'smooth' })}
                  className="size-7 rounded-full hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] flex items-center justify-center cursor-pointer transition-colors"
                >
                  <ChevronLeft className="w-4 h-4" />
                </button>
                <button
                  aria-label="下一组艺人"
                  onClick={() => artistsRailRef.current?.scrollBy({ left: 520, behavior: 'smooth' })}
                  className="size-7 rounded-full hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] flex items-center justify-center cursor-pointer transition-colors"
                >
                  <ChevronRight className="w-4 h-4" />
                </button>
              </div>
            )}
          </div>
          <div
            ref={artistsRailRef}
            className="flex gap-5 overflow-x-auto pb-1 [scrollbar-width:none]"
          >
            {data.artists.map((ar) => (
              <button
                key={`sar-${ar.source}-${ar.id}-${ar.externalId}`}
                onClick={() => onOpenArtist(ar)}
                className="group shelf-card-lift w-[132px] shrink-0 flex flex-col items-center text-center cursor-pointer"
              >
                <div className="w-[132px] h-[132px] rounded-full overflow-hidden bg-[var(--bg-surface)] ring-1 ring-[var(--border-subtle)] shadow-md">
                  {ar.avatarUrl ? (
                    <img
                      src={resizeCoverUrl(ar.avatarUrl, 360)}
                      alt=""
                      loading="lazy"
                      decoding="async"
                      className="w-full h-full object-cover group-hover:scale-105 transition-transform duration-500"
                    />
                  ) : (
                    <div className="w-full h-full flex items-center justify-center text-[32px] font-bold text-[var(--text-muted)]">
                      {ar.name?.[0] || '艺'}
                    </div>
                  )}
                </div>
                <div className="mt-2.5 w-full text-[13px] font-medium text-[var(--text-primary)] group-hover:text-[var(--accent)] transition-colors truncate">
                  {ar.name}
                </div>
              </button>
            ))}
          </div>
        </section>
      )}

      {/* ── 3. 专辑 > (Horizontal large square artwork shelf) ── */}
      {albums.length > 0 && (
        <section>
          <div className="flex items-center justify-between mb-3.5">
            <button
              onClick={() => onOpenMore('albums')}
              className="group/hdr inline-flex items-center gap-0.5 text-[15.5px] font-bold text-[var(--text-primary)] hover:text-[var(--accent)] transition-colors cursor-pointer"
            >
              <span>专辑</span>
              <ChevronRight className="w-4 h-4 opacity-70 group-hover/hdr:translate-x-0.5 transition-transform duration-200" />
            </button>
            {albums.length > 5 && (
              <div className="flex items-center gap-1">
                <button
                  aria-label="上一组专辑"
                  onClick={() => albumsRailRef.current?.scrollBy({ left: -560, behavior: 'smooth' })}
                  className="size-7 rounded-full hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] flex items-center justify-center cursor-pointer transition-colors"
                >
                  <ChevronLeft className="w-4 h-4" />
                </button>
                <button
                  aria-label="下一组专辑"
                  onClick={() => albumsRailRef.current?.scrollBy({ left: 560, behavior: 'smooth' })}
                  className="size-7 rounded-full hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] flex items-center justify-center cursor-pointer transition-colors"
                >
                  <ChevronRight className="w-4 h-4" />
                </button>
              </div>
            )}
          </div>
          <div
            ref={albumsRailRef}
            className="flex gap-4 overflow-x-auto pb-1 [scrollbar-width:none]"
          >
            {albums.slice(0, 15).map((al) => (
              <div
                key={`sal-${al.source}-${al.id}-${al.externalId}`}
                onClick={() => onOpenAlbum(al)}
                style={{ width: 184 }}
                className="group shelf-card-lift shrink-0 cursor-pointer"
              >
                <div className="aspect-square rounded-[10px] overflow-hidden bg-[var(--bg-surface)] cover-frame">
                  {al.coverUrl ? (
                    <img
                      src={resizeCoverUrl(al.coverUrl, 360)}
                      alt=""
                      loading="lazy"
                      decoding="async"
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
                <div className="mt-2 song-title truncate text-[var(--text-primary)]">{al.name}</div>
                <div className="text-[11.5px] text-[var(--text-secondary)] truncate mt-0.5">
                  <ArtistLinks artistText={al.artistName} source={al.source} onOpenArtist={onOpenArtistFromTrack} />
                  {al.artistName && al.yearText ? ' · ' : ''}
                  {al.yearText}
                </div>
              </div>
            ))}
          </div>
        </section>
      )}

      {/* ── 4. 歌曲 > (3-row multi-column horizontal track shelf) ── */}
      {data.tracks.length > 0 && (
        <section className="min-w-0">
          <div className="flex items-center justify-between mb-3">
            <button
              onClick={() => onOpenMore('tracks')}
              title={`查看全部 ${data.tracks.length} 首歌曲`}
              className="group/hdr inline-flex items-center gap-0.5 text-[15.5px] font-bold text-[var(--text-primary)] hover:text-[var(--accent)] transition-colors cursor-pointer"
            >
              <span>歌曲</span>
              <ChevronRight className="w-4 h-4 opacity-70 group-hover/hdr:translate-x-0.5 transition-transform duration-200" />
            </button>
            {topTracksPreview.length > 9 && (
              <div className="flex items-center gap-1">
                <button
                  aria-label="上一列歌曲"
                  onClick={() => tracksRailRef.current?.scrollBy({ left: -560, behavior: 'smooth' })}
                  className="size-7 rounded-full hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] flex items-center justify-center cursor-pointer transition-colors"
                >
                  <ChevronLeft className="w-4 h-4" />
                </button>
                <button
                  aria-label="下一列歌曲"
                  onClick={() => tracksRailRef.current?.scrollBy({ left: 560, behavior: 'smooth' })}
                  className="size-7 rounded-full hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] flex items-center justify-center cursor-pointer transition-colors"
                >
                  <ChevronRight className="w-4 h-4" />
                </button>
              </div>
            )}
          </div>

          <div
            ref={tracksRailRef}
            className="grid grid-rows-3 grid-flow-col auto-cols-[minmax(272px,312px)] gap-x-4 gap-y-0.5 overflow-x-auto [scrollbar-width:none]"
          >
            {topTracksPreview.map((t, idx) => {
              const active = isSameTrack(t);
              return (
                <div
                  key={`sr-top-${t.source}-${t.id}-${t.externalId}-${idx}`}
                  onClick={() => onPlayTrack(t, data.tracks)}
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
                      <ArtistLinks track={t} onOpenArtist={onOpenArtistFromTrack} />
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

      {/* ── 5. 歌单 > (Horizontal playlist shelf with headphone play-count badge) ── */}
      {data.playlists.length > 0 && (
        <section>
          <div className="flex items-center justify-between mb-3.5">
            <button
              onClick={() => onOpenMore('playlists')}
              className="group/hdr inline-flex items-center gap-0.5 text-[15.5px] font-bold text-[var(--text-primary)] hover:text-[var(--accent)] transition-colors cursor-pointer"
            >
              <span>歌单</span>
              <ChevronRight className="w-4 h-4 opacity-70 group-hover/hdr:translate-x-0.5 transition-transform duration-200" />
            </button>
            {data.playlists.length > 5 && (
              <div className="flex items-center gap-1">
                <button
                  aria-label="上一组歌单"
                  onClick={() => playlistsRailRef.current?.scrollBy({ left: -560, behavior: 'smooth' })}
                  className="size-7 rounded-full hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] flex items-center justify-center cursor-pointer transition-colors"
                >
                  <ChevronLeft className="w-4 h-4" />
                </button>
                <button
                  aria-label="下一组歌单"
                  onClick={() => playlistsRailRef.current?.scrollBy({ left: 560, behavior: 'smooth' })}
                  className="size-7 rounded-full hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] flex items-center justify-center cursor-pointer transition-colors"
                >
                  <ChevronRight className="w-4 h-4" />
                </button>
              </div>
            )}
          </div>
          <div
            ref={playlistsRailRef}
            className="flex gap-4 overflow-x-auto pb-1 [scrollbar-width:none]"
          >
            {data.playlists.slice(0, 15).map((pl) => (
              <div
                key={`spl-${pl.source}-${pl.id}-${pl.externalId}`}
                onClick={() => onOpenPlaylist(pl)}
                style={{ width: 184 }}
                className="group shelf-card-lift shrink-0 cursor-pointer"
              >
                <div className="aspect-square rounded-[10px] overflow-hidden bg-[var(--bg-surface)] cover-frame">
                  <img
                    src={resizeCoverUrl(pl.coverUrl, 360)}
                    alt=""
                    loading="lazy"
                    decoding="async"
                    className="w-full h-full object-cover group-hover:scale-105 transition-transform duration-500"
                  />
                  {pl.playCountText && (
                    <span className="absolute top-2 right-2 px-2 py-0.5 rounded-full caption tnum font-semibold bg-black/55 text-white backdrop-blur-md inline-flex items-center gap-1">
                      <HeadphoneGlyph className="w-[11px] h-[11px] shrink-0 opacity-95" />
                      <span>{pl.playCountText}</span>
                    </span>
                  )}
                  <div className="absolute right-2.5 bottom-2.5 w-9 h-9 rounded-full bg-[var(--accent)] text-white shadow-lg flex items-center justify-center opacity-0 translate-y-1 group-hover:opacity-100 group-hover:translate-y-0 transition-all duration-200">
                    <Play className="w-4 h-4 fill-current ml-0.5" />
                  </div>
                </div>
                <div className="mt-2 song-title line-clamp-2 leading-snug text-[var(--text-primary)]">
                  {pl.name}
                </div>
                {(pl.creatorName || pl.trackCount > 0) && (
                  <div className="text-[11.5px] text-[var(--text-secondary)] truncate mt-0.5 tnum">
                    {pl.creatorName}
                    {pl.creatorName && pl.trackCount > 0 ? ' · ' : ''}
                    {pl.trackCount > 0 ? `${pl.trackCount} 首` : ''}
                  </div>
                )}
              </div>
            ))}
          </div>
        </section>
      )}
    </div>
  );
};

/* ══════════════════════════════════════════════════════════════════════════════
   Dedicated Sub-Page: Search Section Full View (route.kind === 'search_more')
   ══════════════════════════════════════════════════════════════════════════════ */
interface SearchMoreViewProps {
  data: SearchPageData;
  section: SearchSectionKind;
  activeSource: MusicSource;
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
  onOpenArtist: (ar: ArtistSuggestion) => void;
  onOpenArtistFromTrack: (artist: TrackArtist) => void;
  onOpenAlbum: (al: AlbumItem) => void;
  onOpenAlbumFromTrack: (t: TrackItem) => void;
  onOpenPlaylist: (pl: PlaylistItem) => void;
  onBackToSearch: () => void;
}

const SECTION_TITLES: Record<SearchSectionKind, string> = {
  artists: '相关艺人',
  albums: '相关专辑',
  tracks: '全部歌曲',
  playlists: '相关歌单',
};

export const SearchMoreView: React.FC<SearchMoreViewProps> = ({
  data,
  section,
  activeSource,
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
  onOpenArtistFromTrack,
  onOpenAlbum,
  onOpenAlbumFromTrack,
  onOpenPlaylist,
  onBackToSearch,
}) => {
  const [filter, setFilter] = useState('');
  const albums = data.albums ?? [];

  const filteredTracks = useMemo(() => {
    const kw = filter.trim().toLowerCase();
    if (!kw) return data.tracks;
    return data.tracks.filter(
      (t) =>
        t.name.toLowerCase().includes(kw) ||
        t.artists.toLowerCase().includes(kw) ||
        (t.album && t.album.toLowerCase().includes(kw))
    );
  }, [data.tracks, filter]);

  return (
    <div className="pb-[128px] space-y-6">
      {/* Header preserving PureTune search style */}
      <div className="flex flex-wrap items-end justify-between gap-4">
        <div>
          <button
            onClick={onBackToSearch}
            className="caption font-semibold text-[var(--text-secondary)] hover:text-[var(--accent)] transition-colors cursor-pointer"
          >
            搜索 · {activeSource === 'QQ' ? 'QQ 音乐' : '网易云音乐'} · “{data.keyword}”
          </button>
          <h1 className="page-title mt-0.5">{SECTION_TITLES[section]}</h1>
        </div>

        {section === 'tracks' && (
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
                placeholder="筛选歌曲 / 歌手..."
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
        )}
      </div>

      {section === 'tracks' && (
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
          onOpenArtist={onOpenArtistFromTrack}
          onOpenAlbum={onOpenAlbumFromTrack}
        />
      )}

      {section === 'artists' && (
        <div className="grid grid-cols-2 sm:grid-cols-4 md:grid-cols-5 lg:grid-cols-6 gap-6">
          {data.artists.map((ar, i) => (
            <button
              key={`more-ar-${ar.source}-${ar.id}-${ar.externalId}`}
              onClick={() => onOpenArtist(ar)}
              style={i < 24 ? ({ '--delay': `${i * 22}ms` } as React.CSSProperties) : undefined}
              className={`group shelf-card-lift flex flex-col items-center text-center cursor-pointer ${i < 24 ? 'entry-row' : ''}`}
            >
              <div className="w-full aspect-square max-w-[144px] rounded-full overflow-hidden bg-[var(--bg-surface)] ring-1 ring-[var(--border-subtle)] shadow-md">
                {ar.avatarUrl ? (
                  <img
                    src={resizeCoverUrl(ar.avatarUrl, 360)}
                    alt=""
                    loading="lazy"
                    decoding="async"
                    className="w-full h-full object-cover group-hover:scale-105 transition-transform duration-500"
                  />
                ) : (
                  <div className="w-full h-full flex items-center justify-center text-[32px] font-bold text-[var(--text-muted)]">
                    {ar.name?.[0] || '艺'}
                  </div>
                )}
              </div>
              <div className="mt-2.5 w-full text-[13.5px] font-medium text-[var(--text-primary)] group-hover:text-[var(--accent)] transition-colors truncate">
                {ar.name}
              </div>
              <div className="text-[11.5px] text-[var(--text-secondary)]">艺人</div>
            </button>
          ))}
        </div>
      )}

      {section === 'albums' && (
        <div className="grid grid-cols-2 sm:grid-cols-3 md:grid-cols-4 lg:grid-cols-5 gap-5">
          {albums.map((al, i) => (
            <div
              key={`more-al-${al.source}-${al.id}-${al.externalId}`}
              onClick={() => onOpenAlbum(al)}
              style={i < 20 ? ({ '--delay': `${i * 22}ms` } as React.CSSProperties) : undefined}
              className={`group shelf-card-lift cursor-pointer ${i < 20 ? 'entry-row' : ''}`}
            >
              <div className="aspect-square rounded-[10px] overflow-hidden bg-[var(--bg-surface)] cover-frame">
                {al.coverUrl ? (
                  <img
                    src={resizeCoverUrl(al.coverUrl, 360)}
                    alt=""
                    loading="lazy"
                    decoding="async"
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
              <div className="mt-2 song-title line-clamp-2 leading-snug text-[var(--text-primary)]">{al.name}</div>
              <div className="text-[11.5px] text-[var(--text-secondary)] truncate mt-0.5 tnum">
                <ArtistLinks artistText={al.artistName} source={al.source} onOpenArtist={onOpenArtistFromTrack} />
                {al.artistName && al.yearText ? ' · ' : ''}
                {al.yearText}
              </div>
            </div>
          ))}
        </div>
      )}

      {section === 'playlists' && (
        <div className="grid grid-cols-2 sm:grid-cols-3 md:grid-cols-4 lg:grid-cols-5 gap-5">
          {data.playlists.map((pl, i) => (
            <div
              key={`more-pl-${pl.source}-${pl.id}-${pl.externalId}`}
              onClick={() => onOpenPlaylist(pl)}
              style={i < 20 ? ({ '--delay': `${i * 22}ms` } as React.CSSProperties) : undefined}
              className={`group shelf-card-lift cursor-pointer ${i < 20 ? 'entry-row' : ''}`}
            >
              <div className="aspect-square rounded-[10px] overflow-hidden bg-[var(--bg-surface)] cover-frame">
                <img
                  src={resizeCoverUrl(pl.coverUrl, 360)}
                  alt=""
                  loading="lazy"
                  decoding="async"
                  className="w-full h-full object-cover group-hover:scale-105 transition-transform duration-500"
                />
                {pl.playCountText && (
                  <span className="absolute top-2 right-2 px-2 py-0.5 rounded-full caption tnum font-semibold bg-black/55 text-white backdrop-blur-md inline-flex items-center gap-1">
                    <HeadphoneGlyph className="w-[11px] h-[11px] shrink-0 opacity-95" />
                    <span>{pl.playCountText}</span>
                  </span>
                )}
                <div className="absolute right-2.5 bottom-2.5 w-9 h-9 rounded-full bg-[var(--accent)] text-white shadow-lg flex items-center justify-center opacity-0 translate-y-1 group-hover:opacity-100 group-hover:translate-y-0 transition-all duration-200">
                  <Play className="w-4 h-4 fill-current ml-0.5" />
                </div>
              </div>
              <div className="mt-2 song-title line-clamp-2 leading-snug text-[var(--text-primary)]">{pl.name}</div>
              {(pl.creatorName || pl.trackCount > 0) && (
                <div className="text-[11.5px] text-[var(--text-secondary)] truncate mt-0.5 tnum">
                  {pl.creatorName}
                  {pl.creatorName && pl.trackCount > 0 ? ' · ' : ''}
                  {pl.trackCount > 0 ? `${pl.trackCount} 首` : ''}
                </div>
              )}
            </div>
          ))}
        </div>
      )}
    </div>
  );
};
