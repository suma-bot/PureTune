import { resizeCoverUrl } from '../cover';
import React, { useEffect, useRef, useState } from 'react';
import {
  Search,
  ChevronDown,
  Disc3,
  ListMusic,
  Bookmark,
  Layers,
  Plus,
  CheckSquare,
  Square,
  Edit3,
  Trash2,
  X,
} from 'lucide-react';
import {
  AccountsState,
  AlbumItem,
  ArtistSuggestion,
  MixedPlaylistSummary,
  MusicSource,
  PlaylistItem,
  RouteView,
  TrackItem,
} from '../types';
import { rpc } from '../bridge';

const glyphs: Record<string, string> = {
  discover: 'M12,3 A9,9 0 1 0 12,21 A9,9 0 1 0 12,3 Z M16.2,7.8 L10.4,10.4 L7.8,16.2 L13.6,13.6 Z',
  mixed: 'M12,3.5 L3.5,8 L12,12.5 L20.5,8 Z M3.5,12.2 L12,16.7 L20.5,12.2 M3.5,16.4 L12,20.9 L20.5,16.4',
  cloud: 'M 6.8,18.2 L 17.6,18.2 A 3.6,3.6 0 0 0 18.2,11.1 A 5.2,5.2 0 0 0 8.1,9.3 A 4.1,4.1 0 0 0 6.8,18.2 Z',
  liked: 'M12,20.2 C12,20.2 4,14.8 4,9.2 C4,6.4 6.2,4.4 8.8,4.4 C10.3,4.4 11.4,5.1 12,6.2 C12.6,5.1 13.7,4.4 15.2,4.4 C17.8,4.4 20,6.4 20,9.2 C20,14.8 12,20.2 12,20.2 Z',
  local: 'M3.5,7.2 A1.8,1.8 0 0 1 5.3,5.4 L9.6,5.4 L11.4,7.4 L18.7,7.4 A1.8,1.8 0 0 1 20.5,9.2 L20.5,17.4 A1.8,1.8 0 0 1 18.7,19.2 L5.3,19.2 A1.8,1.8 0 0 1 3.5,17.4 Z',
};

function PaneGlyph({ name }: { name: string }) {
  return (
    <svg
      width="18"
      height="18"
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth="1.75"
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
    >
      <path d={glyphs[name]} />
    </svg>
  );
}

function playlistIdentityKey(pl: PlaylistItem): string {
  return `${pl.source}:${pl.id}:${pl.externalId || ''}:${pl.externalKind || 0}`;
}

interface SidebarProps {
  expanded: boolean;
  hoverExpandEnabled: boolean;
  suppressHover?: boolean;
  searchRequest: number;
  onToggleExpanded: (next?: boolean) => void;
  route: RouteView;
  canGoBack: boolean;
  onGoBack: () => void;
  onNavigate: (view: RouteView) => void;
  onSearchSubmit: (kw: string) => void;
  onPlaySingleTrack: (track: TrackItem) => void;
  activeSource: MusicSource;
  accounts: AccountsState;
  playlists: PlaylistItem[];
  collectedAlbums: AlbumItem[];
  mixedPlaylists: MixedPlaylistSummary[];
  glassEnabled: boolean;
  onSwitchSource: (source: 'Netease' | 'QQ') => void;
  onOpenSettings: (tab?: 'appearance' | 'playback' | 'system' | 'account') => void;
  onCreateMixedPlaylist: () => void;
  onRenameMixedPlaylist: (mix: MixedPlaylistSummary) => void;
  onDeleteMixedPlaylist: (mix: MixedPlaylistSummary) => void;
  onImportPlaylistsToMixed: (playlists: PlaylistItem[], targetMixId?: string) => void;
}

type SidebarMenuState =
  | { kind: 'platform'; x: number; y: number; targets: PlaylistItem[]; clicked: PlaylistItem }
  | { kind: 'mixed'; x: number; y: number; mix: MixedPlaylistSummary };

export const Sidebar: React.FC<SidebarProps> = React.memo(({
  expanded: pinnedExpanded,
  hoverExpandEnabled,
  suppressHover = false,
  searchRequest,
  onToggleExpanded,
  route,
  canGoBack,
  onGoBack,
  onNavigate,
  onSearchSubmit,
  onPlaySingleTrack,
  activeSource,
  accounts,
  playlists,
  collectedAlbums,
  mixedPlaylists,
  glassEnabled,
  onSwitchSource,
  onOpenSettings,
  onCreateMixedPlaylist,
  onRenameMixedPlaylist,
  onDeleteMixedPlaylist,
  onImportPlaylistsToMixed,
}) => {
  const [searchText, setSearchText] = useState('');
  const [searchFocused, setSearchFocused] = useState(false);
  const [suggestData, setSuggestData] = useState<{
    keywords: string[];
    artists: ArtistSuggestion[];
    songs: TrackItem[];
  } | null>(null);
  const readOpen = (k: string) => {
    try {
      return localStorage.getItem(k) !== '0';
    } catch {
      return true;
    }
  };
  const [mixedOpen, setMixedOpen] = useState(() => readOpen('pt_sb_mixed'));
  const [createdOpen, setCreatedOpen] = useState(() => readOpen('pt_sb_created'));
  const [favOpen, setFavOpen] = useState(() => readOpen('pt_sb_fav'));
  const [albumsOpen, setAlbumsOpen] = useState(() => readOpen('pt_sb_albums'));
  const toggleGroup = (key: string, setter: React.Dispatch<React.SetStateAction<boolean>>) => {
    setter((v) => {
      const next = !v;
      try {
        localStorage.setItem(key, next ? '1' : '0');
      } catch {}
      return next;
    });
  };

  // Multi-select platform playlists to import into Mixed Playlists
  const [playlistBatchMode, setPlaylistBatchMode] = useState(false);
  const [selectedPlaylistKeys, setSelectedPlaylistKeys] = useState<Set<string>>(() => new Set());
  const [batchImportMenuOpen, setBatchImportMenuOpen] = useState(false);
  const [ctxMenu, setCtxMenu] = useState<SidebarMenuState | null>(null);

  const [hoverExpanded, setHoverExpanded] = useState(false);
  const expanded = pinnedExpanded || hoverExpanded || playlistBatchMode || Boolean(ctxMenu);
  const hoverOpenTimerRef = useRef<number | null>(null);
  const hoverCloseTimerRef = useRef<number | null>(null);
  const pointerInsideRef = useRef(false);
  const suppressUntilRef = useRef(0);
  const searchInputRef = useRef<HTMLInputElement>(null);
  const suggestSeqRef = useRef(0);

  const clearHoverTimers = () => {
    if (hoverOpenTimerRef.current !== null) {
      window.clearTimeout(hoverOpenTimerRef.current);
      hoverOpenTimerRef.current = null;
    }
    if (hoverCloseTimerRef.current !== null) {
      window.clearTimeout(hoverCloseTimerRef.current);
      hoverCloseTimerRef.current = null;
    }
  };

  useEffect(() => {
    setPlaylistBatchMode(false);
    setSelectedPlaylistKeys(new Set());
    setBatchImportMenuOpen(false);
  }, [activeSource]);

  useEffect(() => {
    if (!ctxMenu && !batchImportMenuOpen) return;
    const close = (ev: Event) => {
      if (ev.target instanceof Element && ev.target.closest('[data-sidebar-menu]')) return;
      setCtxMenu(null);
      setBatchImportMenuOpen(false);
    };
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        setCtxMenu(null);
        setBatchImportMenuOpen(false);
      }
    };
    window.addEventListener('click', close);
    window.addEventListener('keydown', onKey);
    return () => {
      window.removeEventListener('click', close);
      window.removeEventListener('keydown', onKey);
    };
  }, [ctxMenu, batchImportMenuOpen]);

  useEffect(() => {
    if (!hoverExpandEnabled || suppressHover) {
      clearHoverTimers();
      setHoverExpanded(false);
    }
  }, [hoverExpandEnabled, suppressHover]);

  useEffect(() => {
    if (pinnedExpanded) {
      clearHoverTimers();
      setHoverExpanded(false);
    }
  }, [pinnedExpanded]);

  useEffect(() => {
    if (!searchFocused && hoverExpanded && !pointerInsideRef.current && !playlistBatchMode && !ctxMenu) {
      clearHoverTimers();
      hoverCloseTimerRef.current = window.setTimeout(() => {
        hoverCloseTimerRef.current = null;
        if (!pointerInsideRef.current) setHoverExpanded(false);
      }, 260);
    }
  }, [searchFocused, hoverExpanded, playlistBatchMode, ctxMenu]);

  useEffect(() => clearHoverTimers, []);

  const handlePointerEnterSidebar = () => {
    pointerInsideRef.current = true;
    if (hoverCloseTimerRef.current !== null) {
      window.clearTimeout(hoverCloseTimerRef.current);
      hoverCloseTimerRef.current = null;
    }
    if (!hoverExpandEnabled || suppressHover || pinnedExpanded || hoverExpanded) return;
    if (performance.now() < suppressUntilRef.current) return;
    if (hoverOpenTimerRef.current !== null) window.clearTimeout(hoverOpenTimerRef.current);
    hoverOpenTimerRef.current = window.setTimeout(() => {
      hoverOpenTimerRef.current = null;
      if (pointerInsideRef.current && !suppressHover) setHoverExpanded(true);
    }, 200);
  };

  const handlePointerLeaveSidebar = () => {
    pointerInsideRef.current = false;
    if (hoverOpenTimerRef.current !== null) {
      window.clearTimeout(hoverOpenTimerRef.current);
      hoverOpenTimerRef.current = null;
    }
    if (!hoverExpanded || searchFocused || playlistBatchMode || ctxMenu) return;
    if (hoverCloseTimerRef.current !== null) window.clearTimeout(hoverCloseTimerRef.current);
    hoverCloseTimerRef.current = window.setTimeout(() => {
      hoverCloseTimerRef.current = null;
      if (!pointerInsideRef.current) setHoverExpanded(false);
    }, 280);
  };

  const closeSidebarAll = (suppressMs = 500) => {
    suppressUntilRef.current = performance.now() + suppressMs;
    clearHoverTimers();
    setHoverExpanded(false);
    setPlaylistBatchMode(false);
    setSelectedPlaylistKeys(new Set());
    setBatchImportMenuOpen(false);
    setCtxMenu(null);
    if (pinnedExpanded) onToggleExpanded(false);
  };

  useEffect(() => {
    if (!expanded) {
      setSearchFocused(false);
      setSuggestData(null);
      return;
    }
    const kw = searchText.trim();
    if (!kw) {
      setSuggestData(null);
      return;
    }
    const seq = ++suggestSeqRef.current;
    const timer = window.setTimeout(() => {
      rpc<{ keywords: string[]; artists: ArtistSuggestion[]; songs: TrackItem[] }>('search.suggest', { keyword: kw })
        .then((res) => {
          if (seq === suggestSeqRef.current) setSuggestData(res);
        })
        .catch(() => {});
    }, 180);
    return () => clearTimeout(timer);
  }, [searchText, expanded, activeSource]);

  const likedPlaylist = playlists.find(
    (p) => p.isLikedPlaylist || (p.source === 'QQ' && p.isMine && p.externalKind === 201)
  );
  const createdPlaylists = playlists.filter((p) => p.isMine && p !== likedPlaylist);
  const favPlaylists = playlists.filter((p) => !p.isMine && p !== likedPlaylist);
  const allSelectablePlaylists = [...createdPlaylists, ...favPlaylists];
  const selectedPlaylists = allSelectablePlaylists.filter((pl) =>
    selectedPlaylistKeys.has(playlistIdentityKey(pl))
  );

  const curAccount = activeSource === 'QQ' ? accounts.qq : accounts.netease;

  const isRouteActive = (kind: RouteView['kind']) => route.kind === kind;
  const isPlaylistActive = (pl: PlaylistItem) =>
    route.kind === 'playlist' &&
    ((pl.externalId && route.playlist.externalId === pl.externalId) || (pl.id > 0 && route.playlist.id === pl.id));
  const isAlbumActive = (al: AlbumItem) =>
    route.kind === 'album' &&
    ((al.externalId && route.album.externalId === al.externalId) || (al.id > 0 && route.album.id === al.id));
  const isMixedActive = (mix: MixedPlaylistSummary) =>
    route.kind === 'mixed' && (route.id ? route.id === mix.id : mixedPlaylists[0]?.id === mix.id);

  const focusTimer = useRef<number | null>(null);
  const lastRequest = useRef(0);
  const clearFocusTimer = () => {
    if (focusTimer.current !== null) window.clearTimeout(focusTimer.current);
    focusTimer.current = null;
  };
  const focusSearch = () => {
    clearFocusTimer();
    onToggleExpanded(true);
    focusTimer.current = window.setTimeout(() => {
      focusTimer.current = null;
      const input = searchInputRef.current;
      if (!input || input.disabled) return;
      input.focus({ preventScroll: true });
      input.select();
    }, 60);
  };
  useEffect(() => {
    if (!expanded) clearFocusTimer();
    else if (lastRequest.current !== searchRequest) {
      lastRequest.current = searchRequest;
      focusSearch();
    }
  }, [expanded, searchRequest]);
  useEffect(() => clearFocusTimer, []);

  const handleSearchKeyDown = (e: React.KeyboardEvent<HTMLInputElement>) => {
    if (e.key === 'Enter' && searchText.trim()) {
      onSearchSubmit(searchText.trim());
      setSearchFocused(false);
      closeSidebarAll();
    } else if (e.key === 'Escape') {
      setSearchFocused(false);
      closeSidebarAll();
    }
  };

  const navClick = (fn: () => void) => {
    fn();
    if (expanded) closeSidebarAll();
  };

  const togglePlaylistSelected = (pl: PlaylistItem) => {
    const key = playlistIdentityKey(pl);
    setSelectedPlaylistKeys((prev) => {
      const next = new Set(prev);
      if (next.has(key)) next.delete(key);
      else next.add(key);
      return next;
    });
  };

  const openPlatformPlaylistMenu = (e: React.MouseEvent, pl: PlaylistItem) => {
    e.preventDefault();
    const k = playlistIdentityKey(pl);
    let targets: PlaylistItem[] = [pl];
    if (playlistBatchMode) {
      if (!selectedPlaylistKeys.has(k)) {
        const nextSet = new Set(selectedPlaylistKeys);
        nextSet.add(k);
        setSelectedPlaylistKeys(nextSet);
        targets = allSelectablePlaylists.filter((p) => nextSet.has(playlistIdentityKey(p)));
      } else {
        targets = selectedPlaylists.length > 0 ? selectedPlaylists : [pl];
      }
    }
    const x = Math.min(e.clientX, window.innerWidth - 246);
    const y = Math.min(e.clientY, window.innerHeight - 310);
    setCtxMenu({ kind: 'platform', x: Math.max(8, x), y: Math.max(8, y), targets, clicked: pl });
  };

  const openMixedPlaylistMenu = (e: React.MouseEvent, mix: MixedPlaylistSummary) => {
    e.preventDefault();
    const x = Math.min(e.clientX, window.innerWidth - 220);
    const y = Math.min(e.clientY, window.innerHeight - 200);
    setCtxMenu({ kind: 'mixed', x: Math.max(8, x), y: Math.max(8, y), mix });
  };

  const pillWidth = expanded ? 244 : 44;

  const renderPlatformPlaylistRow = (pl: PlaylistItem, keyPrefix: string) => {
    const active = isPlaylistActive(pl);
    const pKey = playlistIdentityKey(pl);
    const selected = playlistBatchMode && selectedPlaylistKeys.has(pKey);

    return (
      <button
        key={`${keyPrefix}-${pKey}`}
        onClick={() => {
          if (playlistBatchMode) {
            togglePlaylistSelected(pl);
          } else {
            navClick(() => onNavigate({ kind: 'playlist', playlist: pl }));
          }
        }}
        onContextMenu={(e) => openPlatformPlaylistMenu(e, pl)}
        title={pl.name}
        style={{ width: pillWidth }}
        className={`relative h-[44px] rounded-[5px] flex items-center overflow-hidden transition-[width,background-color] duration-300 ease-[cubic-bezier(0.1,0.9,0.2,1)] cursor-pointer ${
          selected ? 'bg-[var(--accent-soft)]' : active ? 'bg-[var(--bg-hover)]' : 'hover:bg-[var(--bg-hover)]'
        }`}
      >
        <span
          className={`absolute left-0 w-[3px] h-[16px] rounded-full bg-[var(--accent)] transition-opacity ${
            active && !playlistBatchMode ? 'opacity-100' : 'opacity-0'
          }`}
        />
        <div className="w-[44px] flex items-center justify-center shrink-0">
          {playlistBatchMode && expanded ? (
            selected ? (
              <CheckSquare className="w-4 h-4 text-[var(--accent)]" />
            ) : (
              <Square className="w-4 h-4 text-[var(--text-secondary)] opacity-70" />
            )
          ) : (
            <img
              src={resizeCoverUrl(pl.thumbCoverUrl || pl.coverUrl, 120)}
              alt=""
              loading="eager"
              decoding="async"
              className="w-8 h-8 cover-thumb object-cover bg-[var(--bg-surface)]"
            />
          )}
        </div>
        <div
          className={`min-w-0 flex-1 text-left pr-2 transition-opacity duration-200 ${
            expanded ? 'opacity-100' : 'opacity-0 pointer-events-none'
          }`}
        >
          <div className="text-[12.5px] text-[var(--text-primary)] truncate leading-snug">{pl.name}</div>
          <div className="caption text-[var(--text-secondary)] leading-tight">{pl.trackCount} 首</div>
        </div>
      </button>
    );
  };

  return (
    <>
      {/* Backdrop only when manually pinned expanded */}
      <div
        onClick={() => closeSidebarAll(300)}
        className={`fixed inset-0 z-30 transition-opacity duration-200 ${
          pinnedExpanded ? 'opacity-100 pointer-events-auto bg-black/25' : 'opacity-0 pointer-events-none'
        }`}
      />

      <aside
        onMouseEnter={handlePointerEnterSidebar}
        onMouseLeave={handlePointerLeaveSidebar}
        style={{
          width: expanded ? 268 : 68,
          borderRadius: '0 10px 10px 0',
          transitionDuration: expanded ? '350ms' : '200ms',
          background: glassEnabled ? 'var(--bg-sidebar-glass)' : 'var(--bg-sidebar)',
          borderRight: expanded && glassEnabled ? '1px solid transparent' : '1px solid var(--border-subtle)',
          boxShadow: expanded ? 'var(--drawer-shadow, 16px 0 42px rgba(0,0,0,0.36))' : 'none',
        }}
        className={`fixed top-0 left-0 bottom-0 z-40 flex flex-col overflow-x-clip overflow-y-hidden transition-[width,box-shadow,background-color] duration-300 ease-[cubic-bezier(0.1,0.9,0.2,1)] ${
          glassEnabled ? 'glass-surface' : ''
        }`}
      >
        <div className="w-[268px] h-full flex flex-col pt-3">
          <div className="flex h-[34px] shrink-0 items-center pl-[18px] pr-[10px] mb-[10px]">
            <button
              onClick={() => {
                if (expanded) closeSidebarAll(600);
                else onToggleExpanded(true);
              }}
              title="展开 / 收起侧边栏"
              aria-expanded={expanded}
              aria-label="展开 / 收起侧边栏"
              className="group/brand size-8 shrink-0 grid place-items-center rounded-[9px] cursor-pointer"
            >
              <span className="relative size-7 overflow-hidden rounded-[7.5px] transition-transform duration-150 ease-out group-hover/brand:scale-105 group-active/brand:scale-95 motion-reduce:transition-none">
                <img
                  src="./app.ico"
                  alt=""
                  draggable={false}
                  width={28}
                  height={28}
                  className="absolute inset-0 size-full scale-[1.08475] pointer-events-none"
                />
              </span>
            </button>
            <span
              aria-hidden={!expanded}
              className={`ml-[10px] flex-1 text-[15px] font-bold transition-opacity ease-out ${
                expanded ? 'opacity-100 duration-[180ms]' : 'opacity-0 pointer-events-none duration-100'
              }`}
            >
              PureTune
            </span>
            <button
              onClick={() => navClick(onGoBack)}
              disabled={!expanded || !canGoBack}
              aria-hidden={!expanded}
              title="返回上一页"
              className={`size-7 shrink-0 rounded-lg grid place-items-center transition-[opacity,background-color] ease-out ${
                expanded ? 'duration-[180ms]' : 'opacity-0 pointer-events-none duration-100'
              } ${expanded && !canGoBack ? 'opacity-[0.35]' : ''} enabled:hover:bg-[var(--bg-hover)] enabled:cursor-pointer`}
            >
              <svg
                width="14"
                height="14"
                viewBox="0 0 24 24"
                fill="none"
                stroke="currentColor"
                strokeWidth="1.9"
                strokeLinecap="round"
                strokeLinejoin="round"
                aria-hidden="true"
              >
                <path d="M13.6,5.5 L7,12 L13.6,18.5 M7,12 L20,12" />
              </svg>
            </button>
          </div>

          {/* Search Row */}
          <div className="h-9 mb-[7px] px-3 flex items-center shrink-0 relative">
            <button
              onClick={focusSearch}
              title="搜索 (Ctrl+F)"
              className={`w-[44px] h-9 rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] transition-opacity duration-150 cursor-pointer absolute left-3 ${
                expanded ? 'opacity-0 pointer-events-none' : 'opacity-100'
              }`}
            >
              <Search className="w-[15px] h-[15px] text-[var(--text-primary)]" strokeWidth={1.85} />
            </button>

            <div
              className={`w-full h-[34px] rounded-full border border-[var(--border-subtle)] bg-[var(--bg-surface)] flex items-center px-3 gap-2 transition-opacity duration-200 relative ${
                expanded ? 'opacity-100' : 'opacity-0 pointer-events-none'
              }`}
            >
              <Search className="w-3.5 h-3.5 text-[var(--text-secondary)] shrink-0" strokeWidth={1.9} />
              <input
                ref={searchInputRef}
                value={searchText}
                onFocus={() => setSearchFocused(true)}
                onBlur={() => setTimeout(() => setSearchFocused(false), 160)}
                onChange={(e) => setSearchText(e.target.value)}
                onKeyDown={handleSearchKeyDown}
                placeholder="搜索歌曲、歌手、歌单..."
                className="w-full bg-transparent outline-none text-[12.5px] text-[var(--text-primary)] placeholder:text-[var(--text-muted)]"
              />
              {searchText && (
                <button
                  onClick={() => {
                    setSearchText('');
                    setSuggestData(null);
                  }}
                  className="text-[var(--text-secondary)] hover:text-[var(--text-primary)] cursor-pointer"
                >
                  <X className="w-3.5 h-3.5" />
                </button>
              )}
            </div>
          </div>

          {/* Primary Nav (Deliberately omits Daily Recommend & Song Roam per fork policy) */}
          <nav className="px-3 space-y-1 shrink-0">
            {[
              {
                key: 'discover',
                label: '主页',
                active: isRouteActive('discover'),
                onClick: () => navClick(() => onNavigate({ kind: 'discover' })),
              },
              {
                key: 'mixed',
                label: '混合歌单',
                active: isRouteActive('mixed'),
                onClick: () => navClick(() => onNavigate({ kind: 'mixed', id: mixedPlaylists[0]?.id })),
              },
              {
                key: 'cloud',
                label: '音乐云盘',
                active: isRouteActive('cloud'),
                onClick: () => navClick(() => onNavigate({ kind: 'cloud' })),
              },
              {
                key: 'liked',
                label: '我喜欢的音乐',
                active: likedPlaylist ? isPlaylistActive(likedPlaylist) : false,
                onClick: () => {
                  if (likedPlaylist) navClick(() => onNavigate({ kind: 'playlist', playlist: likedPlaylist }));
                  else onOpenSettings('account');
                },
              },
              {
                key: 'local',
                label: '本地音乐',
                active: isRouteActive('local'),
                onClick: () => navClick(() => onNavigate({ kind: 'local' })),
              },
            ].map((item) => (
              <button
                key={item.key}
                onClick={item.onClick}
                title={item.label}
                style={{ width: pillWidth }}
                className={`relative h-9 rounded-[5px] flex items-center overflow-hidden transition-[width,background-color] duration-300 ease-[cubic-bezier(0.1,0.9,0.2,1)] cursor-pointer ${
                  item.active
                    ? 'bg-[var(--bg-hover)] text-[var(--text-primary)] font-medium'
                    : 'hover:bg-[var(--bg-hover)] text-[var(--text-primary)]'
                }`}
              >
                <span
                  className={`absolute left-0 w-[3px] h-[16px] rounded-full bg-[var(--accent)] transition-opacity duration-200 ${
                    item.active ? 'opacity-100' : 'opacity-0'
                  }`}
                />
                <span className="w-[44px] flex items-center justify-center shrink-0">
                  <PaneGlyph name={item.key} />
                </span>
                <span
                  className={`nav-label truncate transition-opacity duration-200 ${
                    expanded ? 'opacity-100' : 'opacity-0 pointer-events-none'
                  }`}
                >
                  {item.label}
                </span>
              </button>
            ))}
          </nav>

          {/* Multi-select platform playlist batch import bar */}
          {playlistBatchMode && expanded && (
            <div className="mx-3 mt-2 p-2 rounded-lg bg-[var(--bg-surface)] border border-[var(--border-subtle)] space-y-1.5 shrink-0">
              <div className="flex items-center justify-between text-[11.5px]">
                <span className="font-semibold tnum">已选 {selectedPlaylists.length} 个歌单</span>
                <button
                  onClick={() => {
                    setPlaylistBatchMode(false);
                    setSelectedPlaylistKeys(new Set());
                    setBatchImportMenuOpen(false);
                  }}
                  className="text-[var(--text-secondary)] hover:text-[var(--text-primary)] cursor-pointer"
                >
                  完成
                </button>
              </div>
              <div className="relative" data-sidebar-menu="">
                <button
                  disabled={selectedPlaylists.length === 0}
                  onClick={(e) => {
                    e.stopPropagation();
                    setBatchImportMenuOpen((v) => !v);
                  }}
                  className="w-full h-7 rounded-md bg-[var(--accent)] hover:brightness-110 disabled:opacity-40 text-white text-[11.5px] font-semibold cursor-pointer"
                >
                  将所选歌单加入混合歌单…
                </button>
                {batchImportMenuOpen && (
                  <div
                    data-sidebar-menu=""
                    onClick={(e) => e.stopPropagation()}
                    style={{
                      background: 'var(--panel-bg, var(--bg-modal))',
                      border: '1px solid var(--border-strong)',
                      boxShadow: '0 14px 34px rgba(0,0,0,0.42)',
                    }}
                    className="popover-enter absolute left-0 right-0 top-8 z-50 max-h-[220px] overflow-y-auto rounded-[10px] p-1 text-[12px] glass-panel"
                  >
                    {mixedPlaylists.map((mix) => (
                      <button
                        key={`sb-imp-${mix.id}`}
                        onClick={() => {
                          const snapshot = [...selectedPlaylists];
                          setBatchImportMenuOpen(false);
                          setPlaylistBatchMode(false);
                          setSelectedPlaylistKeys(new Set());
                          onImportPlaylistsToMixed(snapshot, mix.id);
                        }}
                        className="w-full px-2 py-1.5 rounded-md text-left hover:bg-[var(--bg-hover)] flex items-center justify-between gap-2 cursor-pointer"
                      >
                        <span className="truncate">{mix.name}</span>
                        <span className="text-[10.5px] text-[var(--text-muted)] tnum">{mix.trackCount}</span>
                      </button>
                    ))}
                    {mixedPlaylists.length > 0 && <div className="my-1 border-t border-[var(--border-subtle)]" />}
                    <button
                      onClick={() => {
                        const snapshot = [...selectedPlaylists];
                        setBatchImportMenuOpen(false);
                        setPlaylistBatchMode(false);
                        setSelectedPlaylistKeys(new Set());
                        onImportPlaylistsToMixed(snapshot);
                      }}
                      className="w-full px-2 py-1.5 rounded-md text-left text-[var(--accent)] font-medium hover:bg-[var(--bg-hover)] flex items-center gap-1 cursor-pointer"
                    >
                      <Plus className="w-3.5 h-3.5" /> 新建歌单并加入…
                    </button>
                  </div>
                )}
              </div>
            </div>
          )}

          {/* Scrollable Library Groups */}
          <div className="flex-1 overflow-y-auto overflow-x-hidden px-3 mt-1 pb-2 space-y-0.5">
            {(mixedPlaylists.length > 0 ||
              createdPlaylists.length > 0 ||
              favPlaylists.length > 0 ||
              collectedAlbums.length > 0) && (
              <div
                className={`mx-2.5 bg-[var(--border-subtle)] transition-all duration-200 ${
                  expanded ? 'h-px my-2 opacity-100' : 'h-0 my-0 opacity-0'
                }`}
              />
            )}

            {/* Group 0: Local Mixed Playlists */}
            {mixedPlaylists.length > 0 && (
              <div>
                <div
                  className={`relative flex items-center transition-[height,opacity] duration-200 ${
                    expanded
                      ? 'h-9 opacity-100'
                      : mixedOpen
                        ? 'h-[18px] opacity-100'
                        : 'h-0 opacity-0 overflow-hidden pointer-events-none'
                  }`}
                >
                  <div
                    className={`w-[24px] h-[1px] bg-[var(--border-strong)] ml-[10px] transition-opacity duration-200 ${
                      expanded ? 'opacity-0' : 'opacity-70'
                    }`}
                  />
                  <div
                    style={{ width: pillWidth }}
                    className={`group absolute inset-y-0 left-0 rounded-[6px] flex items-center transition-opacity duration-200 ${
                      expanded ? 'opacity-100 pointer-events-auto' : 'opacity-0 pointer-events-none'
                    }`}
                  >
                    <button
                      onClick={() => toggleGroup('pt_sb_mixed', setMixedOpen)}
                      className="flex-1 h-full flex items-center rounded-[6px] hover:bg-[var(--bg-hover)] cursor-pointer min-w-0"
                    >
                      <span className="w-[44px] flex items-center justify-center shrink-0 text-[var(--text-secondary)] group-hover:text-[var(--text-primary)] transition-colors">
                        <Layers className="w-[17px] h-[17px]" strokeWidth={1.75} />
                      </span>
                      <span className="flex-1 text-left text-[13px] font-medium text-[var(--text-primary)]/90 group-hover:text-[var(--text-primary)] truncate">
                        混合歌单
                      </span>
                      <span className="flex items-center gap-1 pr-1.5 shrink-0 text-[var(--text-muted)]">
                        <span className="text-[11.5px] font-medium tnum">{mixedPlaylists.length}</span>
                        <ChevronDown
                          className={`w-3.5 h-3.5 transition-transform duration-300 ease-[cubic-bezier(0.22,1,0.36,1)] ${
                            mixedOpen ? '' : '-rotate-90'
                          }`}
                        />
                      </span>
                    </button>
                    <button
                      onClick={(e) => {
                        e.stopPropagation();
                        onCreateMixedPlaylist();
                      }}
                      title="新建混合歌单"
                      className="w-6 h-6 mr-1 rounded-md flex items-center justify-center text-[var(--text-muted)] hover:text-[var(--text-primary)] hover:bg-[var(--bg-hover)] cursor-pointer shrink-0"
                    >
                      <Plus className="w-3.5 h-3.5" />
                    </button>
                  </div>
                </div>
                <div className="sidebar-group-collapse" data-open={mixedOpen} inert={!mixedOpen}>
                  <div className="sidebar-group-inner">
                    <div className="space-y-0.5 mt-0.5 mb-1.5">
                      {mixedPlaylists.map((mix) => {
                        const active = isMixedActive(mix);
                        return (
                          <button
                            key={`mix-${mix.id}`}
                            onClick={() => navClick(() => onNavigate({ kind: 'mixed', id: mix.id }))}
                            onContextMenu={(e) => openMixedPlaylistMenu(e, mix)}
                            title={mix.name}
                            style={{ width: pillWidth }}
                            className={`relative h-[44px] rounded-[5px] flex items-center overflow-hidden transition-[width,background-color] duration-300 ease-[cubic-bezier(0.1,0.9,0.2,1)] cursor-pointer ${
                              active ? 'bg-[var(--bg-hover)]' : 'hover:bg-[var(--bg-hover)]'
                            }`}
                          >
                            <span
                              className={`absolute left-0 w-[3px] h-[16px] rounded-full bg-[var(--accent)] transition-opacity ${
                                active ? 'opacity-100' : 'opacity-0'
                              }`}
                            />
                            <div className="w-[44px] flex items-center justify-center shrink-0">
                              {mix.coverUrl ? (
                                <img
                                  src={resizeCoverUrl(mix.coverUrl, 120)}
                                  alt=""
                                  loading="eager"
                                  decoding="async"
                                  className="w-8 h-8 cover-thumb object-cover bg-[var(--bg-surface)]"
                                />
                              ) : (
                                <div className="w-8 h-8 rounded-[7px] bg-[var(--bg-surface)] flex items-center justify-center text-[var(--text-secondary)]">
                                  <Layers className="w-4 h-4" />
                                </div>
                              )}
                            </div>
                            <div
                              className={`min-w-0 flex-1 text-left pr-2 transition-opacity duration-200 ${
                                expanded ? 'opacity-100' : 'opacity-0 pointer-events-none'
                              }`}
                            >
                              <div className="text-[12.5px] text-[var(--text-primary)] truncate leading-snug">
                                {mix.name}
                              </div>
                              <div className="caption text-[var(--text-secondary)] leading-tight tnum">
                                {mix.trackCount} 首
                              </div>
                            </div>
                          </button>
                        );
                      })}
                    </div>
                  </div>
                </div>
              </div>
            )}

            {/* Group 1: Created Playlists */}
            {createdPlaylists.length > 0 && (
              <div>
                <div
                  className={`relative flex items-center transition-[height,opacity] duration-200 ${
                    expanded
                      ? 'h-9 opacity-100'
                      : createdOpen
                        ? 'h-[18px] opacity-100'
                        : 'h-0 opacity-0 overflow-hidden pointer-events-none'
                  }`}
                >
                  <div
                    className={`w-[24px] h-[1px] bg-[var(--border-strong)] ml-[10px] transition-opacity duration-200 ${
                      expanded ? 'opacity-0' : 'opacity-70'
                    }`}
                  />
                  <div
                    style={{ width: pillWidth }}
                    className={`group absolute inset-y-0 left-0 rounded-[6px] flex items-center transition-opacity duration-200 ${
                      expanded ? 'opacity-100 pointer-events-auto' : 'opacity-0 pointer-events-none'
                    }`}
                  >
                    <button
                      onClick={() => toggleGroup('pt_sb_created', setCreatedOpen)}
                      className="flex-1 h-full flex items-center rounded-[6px] hover:bg-[var(--bg-hover)] cursor-pointer min-w-0"
                    >
                      <span className="w-[44px] flex items-center justify-center shrink-0 text-[var(--text-secondary)] group-hover:text-[var(--text-primary)] transition-colors">
                        <ListMusic className="w-[17px] h-[17px]" strokeWidth={1.75} />
                      </span>
                      <span className="flex-1 text-left text-[13px] font-medium text-[var(--text-primary)]/90 group-hover:text-[var(--text-primary)] truncate">
                        创建的歌单
                      </span>
                      <span className="flex items-center gap-1 pr-1.5 shrink-0 text-[var(--text-muted)]">
                        <span className="text-[11.5px] font-medium tnum">{createdPlaylists.length}</span>
                        <ChevronDown
                          className={`w-3.5 h-3.5 transition-transform duration-300 ease-[cubic-bezier(0.22,1,0.36,1)] ${
                            createdOpen ? '' : '-rotate-90'
                          }`}
                        />
                      </span>
                    </button>
                    <button
                      onClick={(e) => {
                        e.stopPropagation();
                        setPlaylistBatchMode((v) => {
                          if (v) setSelectedPlaylistKeys(new Set());
                          return !v;
                        });
                      }}
                      title="多选歌单导入混合歌单"
                      className={`px-1.5 h-6 mr-1 rounded-md text-[11px] font-medium cursor-pointer shrink-0 transition-colors ${
                        playlistBatchMode
                          ? 'bg-[var(--accent-soft)] text-[var(--accent)]'
                          : 'text-[var(--text-muted)] hover:text-[var(--text-primary)] hover:bg-[var(--bg-hover)]'
                      }`}
                    >
                      {playlistBatchMode ? '完成' : '多选'}
                    </button>
                  </div>
                </div>
                <div className="sidebar-group-collapse" data-open={createdOpen} inert={!createdOpen}>
                  <div className="sidebar-group-inner">
                    <div className="space-y-0.5 mt-0.5 mb-1.5">
                      {createdPlaylists.map((pl) => renderPlatformPlaylistRow(pl, 'cr'))}
                    </div>
                  </div>
                </div>
              </div>
            )}

            {/* Group 2: Collected Playlists */}
            {favPlaylists.length > 0 && (
              <div>
                <div
                  className={`relative flex items-center transition-[height,opacity] duration-200 ${
                    expanded
                      ? 'h-9 opacity-100'
                      : favOpen
                        ? 'h-[18px] opacity-100'
                        : 'h-0 opacity-0 overflow-hidden pointer-events-none'
                  }`}
                >
                  <div
                    className={`w-[24px] h-[1px] bg-[var(--border-strong)] ml-[10px] transition-opacity duration-200 ${
                      expanded ? 'opacity-0' : 'opacity-70'
                    }`}
                  />
                  <button
                    onClick={() => toggleGroup('pt_sb_fav', setFavOpen)}
                    style={{ width: pillWidth }}
                    className={`group absolute inset-y-0 left-0 rounded-[6px] flex items-center hover:bg-[var(--bg-hover)] transition-[opacity,background-color] duration-200 cursor-pointer ${
                      expanded ? 'opacity-100 pointer-events-auto' : 'opacity-0 pointer-events-none'
                    }`}
                  >
                    <span className="w-[44px] flex items-center justify-center shrink-0 text-[var(--text-secondary)] group-hover:text-[var(--text-primary)] transition-colors">
                      <Bookmark className="w-[17px] h-[17px]" strokeWidth={1.75} />
                    </span>
                    <span className="flex-1 text-left text-[13px] font-medium text-[var(--text-primary)]/90 group-hover:text-[var(--text-primary)] truncate">
                      收藏的歌单
                    </span>
                    <span className="flex items-center gap-1.5 pr-2.5 shrink-0 text-[var(--text-muted)] group-hover:text-[var(--text-secondary)] transition-colors">
                      <span className="text-[11.5px] font-medium tnum">{favPlaylists.length}</span>
                      <ChevronDown
                        className={`w-3.5 h-3.5 transition-transform duration-300 ease-[cubic-bezier(0.22,1,0.36,1)] ${
                          favOpen ? '' : '-rotate-90'
                        }`}
                      />
                    </span>
                  </button>
                </div>
                <div className="sidebar-group-collapse" data-open={favOpen} inert={!favOpen}>
                  <div className="sidebar-group-inner">
                    <div className="space-y-0.5 mt-0.5 mb-1.5">
                      {favPlaylists.map((pl) => renderPlatformPlaylistRow(pl, 'fv'))}
                    </div>
                  </div>
                </div>
              </div>
            )}

            {/* Group 3: Collected Albums */}
            {collectedAlbums.length > 0 && (
              <div>
                <div
                  className={`relative flex items-center transition-[height,opacity] duration-200 ${
                    expanded
                      ? 'h-9 opacity-100'
                      : albumsOpen
                        ? 'h-[18px] opacity-100'
                        : 'h-0 opacity-0 overflow-hidden pointer-events-none'
                  }`}
                >
                  <div
                    className={`w-[24px] h-[1px] bg-[var(--border-strong)] ml-[10px] transition-opacity duration-200 ${
                      expanded ? 'opacity-0' : 'opacity-70'
                    }`}
                  />
                  <button
                    onClick={() => toggleGroup('pt_sb_albums', setAlbumsOpen)}
                    style={{ width: pillWidth }}
                    className={`group absolute inset-y-0 left-0 rounded-[6px] flex items-center hover:bg-[var(--bg-hover)] transition-[opacity,background-color] duration-200 cursor-pointer ${
                      expanded ? 'opacity-100 pointer-events-auto' : 'opacity-0 pointer-events-none'
                    }`}
                  >
                    <span className="w-[44px] flex items-center justify-center shrink-0 text-[var(--text-secondary)] group-hover:text-[var(--text-primary)] transition-colors">
                      <Disc3 className="w-[17px] h-[17px]" strokeWidth={1.75} />
                    </span>
                    <span className="flex-1 text-left text-[13px] font-medium text-[var(--text-primary)]/90 group-hover:text-[var(--text-primary)] truncate">
                      收藏的专辑
                    </span>
                    <span className="flex items-center gap-1.5 pr-2.5 shrink-0 text-[var(--text-muted)] group-hover:text-[var(--text-secondary)] transition-colors">
                      <span className="text-[11.5px] font-medium tnum">{collectedAlbums.length}</span>
                      <ChevronDown
                        className={`w-3.5 h-3.5 transition-transform duration-300 ease-[cubic-bezier(0.22,1,0.36,1)] ${
                          albumsOpen ? '' : '-rotate-90'
                        }`}
                      />
                    </span>
                  </button>
                </div>
                <div className="sidebar-group-collapse" data-open={albumsOpen} inert={!albumsOpen}>
                  <div className="sidebar-group-inner">
                    <div className="space-y-0.5 mt-0.5 mb-1.5">
                      {collectedAlbums.map((al) => {
                        const active = isAlbumActive(al);
                        return (
                          <button
                            key={`al-${al.source}-${al.id}-${al.externalId}`}
                            onClick={() => navClick(() => onNavigate({ kind: 'album', album: al }))}
                            title={al.name}
                            style={{ width: pillWidth }}
                            className={`relative h-[44px] rounded-[5px] flex items-center overflow-hidden transition-[width,background-color] duration-300 ease-[cubic-bezier(0.1,0.9,0.2,1)] cursor-pointer ${
                              active ? 'bg-[var(--bg-hover)]' : 'hover:bg-[var(--bg-hover)]'
                            }`}
                          >
                            {active && <span className="absolute left-0 w-[3px] h-4 rounded-full bg-[var(--accent)]" />}
                            <div className="w-[44px] flex items-center justify-center shrink-0">
                              {al.coverUrl ? (
                                <img
                                  src={resizeCoverUrl(al.coverUrl, 120)}
                                  alt=""
                                  loading="eager"
                                  decoding="async"
                                  className="w-8 h-8 cover-thumb object-cover bg-[var(--bg-surface)]"
                                />
                              ) : (
                                <div className="w-8 h-8 rounded-[7px] bg-[var(--bg-surface)] flex items-center justify-center">
                                  <Disc3 className="w-4 h-4 text-[var(--text-muted)]" />
                                </div>
                              )}
                            </div>
                            <div
                              className={`min-w-0 flex-1 text-left pr-2 transition-opacity duration-200 ${
                                expanded ? 'opacity-100' : 'opacity-0 pointer-events-none'
                              }`}
                            >
                              <div className="text-[12.5px] text-[var(--text-primary)] truncate leading-snug">
                                {al.name}
                              </div>
                              <div className="caption text-[var(--text-secondary)] truncate leading-tight">
                                {al.artistName}
                              </div>
                            </div>
                          </button>
                        );
                      })}
                    </div>
                  </div>
                </div>
              </div>
            )}
          </div>

          {/* Account and platform switch */}
          <div className="px-2.5 pb-2.5 pt-1.5 border-t border-[var(--border-subtle)] shrink-0">
            <div className="h-[46px] flex items-center">
              <button
                onClick={() => onOpenSettings('account')}
                title="账号管理"
                className="w-[48px] h-[44px] flex items-center justify-center shrink-0 relative cursor-pointer"
              >
                {curAccount.avatarUrl ? (
                  <img
                    src={curAccount.avatarUrl}
                    alt=""
                    className="w-8 h-8 rounded-full object-cover ring-1 ring-[var(--border-strong)]"
                  />
                ) : (
                  <div className="w-8 h-8 rounded-full bg-[var(--accent-soft)] text-[var(--accent)] flex items-center justify-center text-xs font-bold">
                    {activeSource === 'QQ' ? 'Q' : '云'}
                  </div>
                )}
                <span
                  className={`absolute right-1.5 bottom-1.5 w-3.5 h-3.5 rounded-full text-[8px] font-bold flex items-center justify-center text-white shadow ${
                    activeSource === 'QQ' ? 'bg-[#1CC466]' : 'bg-[#FA2D48]'
                  }`}
                >
                  {activeSource === 'QQ' ? 'Q' : '网'}
                </span>
              </button>

              <div
                onClick={() => onOpenSettings('account')}
                className={`min-w-0 flex-1 cursor-pointer transition-opacity duration-200 ${
                  expanded ? 'opacity-100' : 'opacity-0 pointer-events-none'
                }`}
              >
                <div className="text-[12.5px] font-semibold text-[var(--text-primary)] truncate">
                  {curAccount.isLoggedIn ? curAccount.nickname : '未登录'}
                </div>
                <div className="caption text-[var(--text-secondary)] truncate">
                  {curAccount.isLoggedIn
                    ? curAccount.vipLabel || (activeSource === 'QQ' ? 'QQ 音乐' : '网易云音乐')
                    : '点击扫码登录'}
                </div>
              </div>

              <div
                className={`flex items-center gap-1 pr-1.5 transition-opacity duration-200 ${
                  expanded ? 'opacity-100' : 'opacity-0 pointer-events-none'
                }`}
              >
                <button
                  onClick={() => onSwitchSource('Netease')}
                  title="切换到网易云音乐"
                  className={`px-1.5 py-0.5 rounded text-[10px] font-semibold cursor-pointer transition-all ${
                    activeSource === 'Netease'
                      ? 'bg-[#FA2D48] text-white'
                      : 'bg-[var(--bg-surface)] text-[var(--text-secondary)] hover:text-[var(--text-primary)]'
                  }`}
                >
                  网易
                </button>
                <button
                  onClick={() => onSwitchSource('QQ')}
                  title="切换到 QQ 音乐"
                  className={`px-1.5 py-0.5 rounded text-[10px] font-semibold cursor-pointer transition-all ${
                    activeSource === 'QQ'
                      ? 'bg-[#1CC466] text-white'
                      : 'bg-[var(--bg-surface)] text-[var(--text-secondary)] hover:text-[var(--text-primary)]'
                  }`}
                >
                  QQ
                </button>
              </div>
            </div>
          </div>
        </div>
      </aside>

      {/* Sidebar Context Menu (Platform playlist import / Mixed playlist manage) */}
      {ctxMenu && (
        <div
          data-sidebar-menu=""
          onClick={(e) => e.stopPropagation()}
          style={{
            left: ctxMenu.x,
            top: ctxMenu.y,
            background: 'var(--panel-bg, var(--bg-modal))',
            border: '1px solid var(--border-strong)',
            boxShadow: '0 18px 44px rgba(0, 0, 0, 0.48)',
          }}
          className="popover-enter fixed z-[55] w-[236px] max-h-[340px] overflow-y-auto rounded-[13px] p-1.5 text-[12.5px] glass-panel"
        >
          {ctxMenu.kind === 'mixed' ? (
            <>
              <div className="px-2.5 py-1.5 text-[11.5px] font-semibold text-[var(--text-secondary)] truncate border-b border-[var(--border-subtle)] mb-1">
                {ctxMenu.mix.name}
              </div>
              <button
                onClick={() => {
                  const target = ctxMenu.mix;
                  setCtxMenu(null);
                  navClick(() => onNavigate({ kind: 'mixed', id: target.id }));
                }}
                className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2 hover:bg-[var(--bg-hover)] cursor-pointer"
              >
                <Layers className="w-3.5 h-3.5" /> 打开混合歌单
              </button>
              <button
                onClick={() => {
                  const target = ctxMenu.mix;
                  setCtxMenu(null);
                  onRenameMixedPlaylist(target);
                }}
                className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2 hover:bg-[var(--bg-hover)] cursor-pointer"
              >
                <Edit3 className="w-3.5 h-3.5" /> 重命名
              </button>
              <div className="my-1 border-t border-[var(--border-subtle)]" />
              <button
                onClick={() => {
                  const target = ctxMenu.mix;
                  setCtxMenu(null);
                  onDeleteMixedPlaylist(target);
                }}
                className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2 text-[#FF4D6A] hover:bg-[#FA2D48]/15 cursor-pointer font-medium"
              >
                <Trash2 className="w-3.5 h-3.5" /> 删除歌单…
              </button>
            </>
          ) : (
            <>
              {ctxMenu.targets.length === 1 && (
                <button
                  onClick={() => {
                    const pl = ctxMenu.clicked;
                    setCtxMenu(null);
                    navClick(() => onNavigate({ kind: 'playlist', playlist: pl }));
                  }}
                  className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2 hover:bg-[var(--bg-hover)] cursor-pointer"
                >
                  <ListMusic className="w-3.5 h-3.5" /> 打开歌单
                </button>
              )}
              <button
                onClick={() => {
                  if (!playlistBatchMode) {
                    setPlaylistBatchMode(true);
                    setSelectedPlaylistKeys(new Set([playlistIdentityKey(ctxMenu.clicked)]));
                  } else {
                    setPlaylistBatchMode(false);
                    setSelectedPlaylistKeys(new Set());
                  }
                  setCtxMenu(null);
                }}
                className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2 hover:bg-[var(--bg-hover)] cursor-pointer"
              >
                <CheckSquare className="w-3.5 h-3.5" />
                {playlistBatchMode ? '退出多选歌单' : '多选歌单'}
              </button>
              <div className="my-1 border-t border-[var(--border-subtle)]" />
              <div className="px-2.5 py-1 text-[11px] font-semibold text-[var(--text-muted)]">
                {ctxMenu.targets.length > 1
                  ? `将所选 ${ctxMenu.targets.length} 个歌单加入混合歌单`
                  : '将整张歌单加入混合歌单'}
              </div>
              {mixedPlaylists.map((mix) => (
                <button
                  key={`ctx-imp-${mix.id}`}
                  onClick={() => {
                    const targets = ctxMenu.targets;
                    setCtxMenu(null);
                    setPlaylistBatchMode(false);
                    setSelectedPlaylistKeys(new Set());
                    onImportPlaylistsToMixed(targets, mix.id);
                  }}
                  className="w-full px-2.5 py-1.5 rounded-lg text-left hover:bg-[var(--bg-hover)] flex items-center justify-between gap-2 cursor-pointer"
                >
                  <span className="truncate">{mix.name}</span>
                  <span className="text-[10.5px] text-[var(--text-muted)] tnum shrink-0">{mix.trackCount}</span>
                </button>
              ))}
              <button
                onClick={() => {
                  const targets = ctxMenu.targets;
                  setCtxMenu(null);
                  setPlaylistBatchMode(false);
                  setSelectedPlaylistKeys(new Set());
                  onImportPlaylistsToMixed(targets);
                }}
                className="w-full px-2.5 py-1.5 rounded-lg text-left text-[var(--accent)] font-medium hover:bg-[var(--bg-hover)] flex items-center gap-1.5 cursor-pointer"
              >
                <Plus className="w-3.5 h-3.5" /> 新建歌单并加入…
              </button>
            </>
          )}
        </div>
      )}

      {/* Floating Search Suggest Dropdown */}
      {expanded &&
        searchFocused &&
        suggestData &&
        (suggestData.keywords.length > 0 || suggestData.artists.length > 0 || suggestData.songs.length > 0) && (
          <div
            onMouseEnter={handlePointerEnterSidebar}
            onMouseLeave={handlePointerLeaveSidebar}
            style={{
              background: 'var(--panel-bg, var(--bg-modal))',
              border: '1px solid var(--border-strong)',
              boxShadow: '0 16px 40px rgba(0,0,0,0.36)',
            }}
            className="fixed left-[12px] top-[98px] w-[296px] z-50 rounded-[14px] p-1.5 max-h-[460px] overflow-y-auto space-y-0.5 glass-panel popover-enter"
          >
            {suggestData.keywords.slice(0, 4).map((kw) => (
              <button
                key={`skw-${kw}`}
                onMouseDown={(e) => {
                  e.preventDefault();
                  setSearchText(kw);
                  setSearchFocused(false);
                  onSearchSubmit(kw);
                  closeSidebarAll();
                }}
                className="w-full px-2.5 py-[7px] rounded-lg flex items-center gap-2 text-[12.5px] text-[var(--text-primary)] hover:bg-[var(--bg-hover)] text-left cursor-pointer transition-colors"
              >
                <Search className="w-3.5 h-3.5 text-[var(--text-muted)] shrink-0" />
                <span className="truncate">{kw}</span>
              </button>
            ))}

            {suggestData.artists.length > 0 && (
              <div className="pt-1 space-y-0.5">
                {suggestData.artists.slice(0, 4).map((ar) => (
                  <button
                    key={`sar-${ar.id}-${ar.externalId}`}
                    onMouseDown={(e) => {
                      e.preventDefault();
                      setSearchFocused(false);
                      onNavigate({
                        kind: 'artist',
                        id: ar.id,
                        externalId: ar.externalId,
                        name: ar.name,
                        source: ar.source,
                      });
                      closeSidebarAll();
                    }}
                    className="w-full px-2 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] text-left cursor-pointer transition-colors"
                  >
                    <div className="w-[34px] h-[34px] rounded-full overflow-hidden bg-[var(--bg-surface)] shrink-0 flex items-center justify-center">
                      {ar.avatarUrl ? (
                        <img
                          src={resizeCoverUrl(ar.avatarUrl, 120)}
                          alt=""
                          decoding="async"
                          className="w-full h-full object-cover"
                        />
                      ) : (
                        <span className="text-[12px] font-semibold text-[var(--text-secondary)]">
                          {ar.name?.[0] || '艺'}
                        </span>
                      )}
                    </div>
                    <div className="min-w-0 flex-1">
                      <div className="text-[13px] font-semibold text-[var(--text-primary)] truncate leading-snug">
                        {ar.name}
                      </div>
                      <div className="text-[11px] text-[var(--text-secondary)] leading-snug">艺人</div>
                    </div>
                  </button>
                ))}
              </div>
            )}

            {suggestData.songs.length > 0 && (
              <div className="pt-1 space-y-0.5">
                {suggestData.songs.slice(0, 4).map((s) => {
                  const thumb = resizeCoverUrl(s.thumbCoverUrl || s.coverUrl, 120);
                  return (
                    <button
                      key={`ssong-${s.id}-${s.externalId}`}
                      onMouseDown={(e) => {
                        e.preventDefault();
                        setSearchFocused(false);
                        onPlaySingleTrack(s);
                        closeSidebarAll();
                      }}
                      className="w-full px-2 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] text-left cursor-pointer transition-colors group"
                    >
                      <div className="w-[34px] h-[34px] rounded-[8.5px] overflow-hidden bg-[var(--bg-surface)] shrink-0 flex items-center justify-center">
                        {thumb ? (
                          <img
                            src={thumb}
                            alt=""
                            decoding="async"
                            className="w-full h-full object-cover"
                          />
                        ) : (
                          <Disc3 className="w-4 h-4 text-[var(--text-muted)]" />
                        )}
                      </div>
                      <div className="min-w-0 flex-1">
                        <div className="text-[12.5px] font-semibold text-[var(--text-primary)] truncate leading-snug">
                          {s.name}
                        </div>
                        <div className="text-[11px] text-[var(--text-secondary)] truncate leading-snug">
                          歌曲 · {s.artists}
                        </div>
                      </div>
                    </button>
                  );
                })}
              </div>
            )}
          </div>
        )}
    </>
  );
});
