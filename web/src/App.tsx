import { startTitleDrag } from './windowEvents';
import {flushSync} from 'react-dom';
import type {TrackArtist} from './types';
import { resizeCoverUrl } from './cover';
import { PageScene } from './components/PageScene';
import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  Play,
  Shuffle,
  Minus,
  Square,
  X,
  ArrowLeft,
  Settings,
  Sparkles,
  FolderPlus,
  Heart,
  Music2,
  BarChart3,
  Search,
  Crosshair,
  Activity,
  Cloud,
  Upload,
  RefreshCw,
  Layers,
  Plus,
  Edit3,
  Trash2,
  CheckSquare,
  ChevronDown,
} from 'lucide-react';
import {
  AccountsState,
  AlbumItem,
  AppSettingsDto,
  ArtistSuggestion,
  AudioDeviceDto,
  BootstrapPayload,
  CloudUploadProgressEvent,
  EqPresetDto,
  LyricLine,
  MixedPlaylistSummary,
  MusicSource,
  PlayerStateDto,
  PlaylistItem,
  RouteView,
  TrackItem,
} from './types';
import { onEvent, rpc, send } from './bridge';
import { Sidebar } from './components/Sidebar';
import { PlayerBar } from './components/PlayerBar';
import { TrackTable, trackIdentityKey } from './components/TrackTable';
import { ArtistView, ArtistTracksView, ArtistAlbumsView } from './components/ArtistView';
import { SearchView, SearchMoreView } from './components/SearchView';
import { ArtistLinks } from './components/ArtistLinks';
import { HeadphoneGlyph } from './components/HeadphoneGlyph';
import { LyricsOverlay } from './components/LyricsOverlay';
import { QueueDrawer } from './components/QueueDrawer';
import { SettingsModal, SettingsTab } from './components/SettingsModal';
import { AudioCenterModal } from './components/AudioCenterModal';
import { WhatsNewModal } from './components/WhatsNewModal';
import { ConfirmModal, ConfirmRequest, TextPromptModal, TextPromptRequest } from './components/MixedPlaylistDialog';
import { useModalPresence } from './components/useModalPresence';

const CHART_EDITORIAL_PALETTE = [
  { bg: 'linear-gradient(140deg, #F65D84 0%, #DF416C 100%)', tint: '#F65D84' },
  { bg: 'linear-gradient(140deg, #0BB875 0%, #07935D 100%)', tint: '#0BB875' },
  { bg: 'linear-gradient(140deg, #6286F5 0%, #4669DC 100%)', tint: '#6286F5' },
  { bg: 'linear-gradient(140deg, #8F6EEA 0%, #714FD4 100%)', tint: '#8F6EEA' },
  { bg: 'linear-gradient(140deg, #F5274C 0%, #CE183A 100%)', tint: '#F5274C' },
  { bg: 'linear-gradient(140deg, #1E7568 0%, #12524A 100%)', tint: '#1E7568' },
  { bg: 'linear-gradient(140deg, #6A3391 0%, #4B1F6C 100%)', tint: '#6A3391' },
  { bg: 'linear-gradient(140deg, #CC5A70 0%, #A94257 100%)', tint: '#CC5A70' },
  { bg: 'linear-gradient(140deg, #3A7AD0 0%, #245BA7 100%)', tint: '#3A7AD0' },
  { bg: 'linear-gradient(140deg, #B56FE6 0%, #8F4AC5 100%)', tint: '#B56FE6' },
];

const INITIAL_PRESET = (() => {
  try {
    const p = new URLSearchParams(window.location.search);
    return p.get('preset') || localStorage.getItem('pt_preset') || 'Obsidian';
  } catch {
    return 'Obsidian';
  }
})();
const INITIAL_IS_DARK = INITIAL_PRESET !== 'RosePaper' && INITIAL_PRESET !== 'Porcelain' && INITIAL_PRESET !== 'WarmSand';

const DEFAULT_SETTINGS: AppSettingsDto = {
  themePreset: INITIAL_PRESET,
  isDark: INITIAL_IS_DARK,
  glassIntensity: 'Off',
  glassOpacity: 1.0,
  crystalGlassMode: false,
  coverAmbientOnHome: true,
  lyricsBackgroundStyle: 'EditorialTone',
  enableLyricBlur: true,
  enableCoverRhythm: true,
  enableLyricsVisualizer: true,
  showLyricsTranslation: true,
  showLyricsRomaji: false,
  enableWordByWordLyrics: true,
  autoHideImmersiveControls: true,
  autoHideOnCoverFocusPage: true,
  pauseFadeMs: 650,
  autoDeviceAudioProfile: true,
  taskbarCoverPreview: true,
  closeToTray: true,
  quality: 3,
  neteaseQuality: 3,
  qqQuality: 3,
  eqEnabled: false,
  eqPreset: 'Flat',
  eqBands: [0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
  spatialMode: 'Off',
  spatialDepth: 0.7,
  spatialClarity: 0.65,
  loudnessNormEnabled: false,
  exclusiveMode: false,
  desktopLyricsVisible: false,
  desktopLyricsOnMinimize: false,
  desktopLyricsClickThrough: false,
  desktopLyricsTopmost: true,
  desktopLyricsImmersiveFade: true,
  enableGlobalHotkeys: false,
  hotkeyPlayPause: 'Ctrl+Shift+Space',
  hotkeyNext: 'Ctrl+Shift+Right',
  hotkeyPrev: 'Ctrl+Shift+Left',
  hotkeyVolUp: 'Ctrl+Shift+Up',
  hotkeyVolDown: 'Ctrl+Shift+Down',
};

const DEFAULT_PLAYER: PlayerStateDto = {
  isLoading: false, canUseHeartbeat: false,
  queueSource: '',
  isPlaying: false,
  track: null,
  positionMs: 0,
  durationMs: 0,
  volume: 0.75,
  isMuted: false,
  playMode: 0,
  quality: 3,
  qualityBadge: '无损音质',
  editorialColor: '#242429',
  accentColor: '#FA2D48',
  chorus: null,
  audioStatus: {
    summary: 'WASAPI 共享 · 待初始化',
    isExclusive: false,
    sampleRate: 48000,
    trackSampleRate: 0,
    deviceName: '',
    anyDsp: false,
  },
};

const DEFAULT_ACCOUNTS: AccountsState = {
  netease: { isLoggedIn: false, userId: 0, nickname: '', avatarUrl: '', isVip: false, isSvip: false, vipLabel: '' },
  qq: { isLoggedIn: false, nickname: '', avatarUrl: '', isVip: false, isSvip: false, vipLabel: '' },
};

function getGreeting(): string {
  const h = new Date().getHours();
  if (h < 6) return '夜深了';
  if (h < 11) return '早上好';
  if (h < 14) return '中午好';
  if (h < 18) return '下午好';
  return '晚上好';
}

function getDateLabel(): string {
  const d = new Date();
  const days = ['星期日', '星期一', '星期二', '星期三', '星期四', '星期五', '星期六'];
  return `${d.getMonth() + 1}月${d.getDate()}日 ${days[d.getDay()]}`;
}

function formatTotalDuration(tracks: TrackItem[]): string {
  const totalSec = Math.floor(tracks.reduce((sum, t) => sum + (t.durationMs || 0), 0) / 1000);
  if (totalSec <= 0) return '';
  const h = Math.floor(totalSec / 3600);
  const m = Math.floor((totalSec % 3600) / 60);
  return h > 0 ? `总时长 ${h} 小时 ${m} 分钟` : `总时长 ${Math.max(1, m)} 分钟`;
}

type DiscoverData = {
  source: MusicSource;
  featured?: PlaylistItem[];
  charts?: PlaylistItem[];
  offset?: number;
  recommendPlaylists: PlaylistItem[];
  newSongs: TrackItem[];
};

type TrackPage = {
  filter?: string;
  title: string;
  subtitle: string;
  description?: string;
  coverUrl: string;
  tracks: TrackItem[];
  canRemove?: boolean;
  removeLabel?: string;
  playlistId?: number;
  playlistExternalId?: string;
  playlistExternalKind?: number;
  playlistSource?: MusicSource;
  isLikedPlaylist?: boolean;
  albumId?: number;
  albumSource?: MusicSource;
  albumArtistName?: string;
  isAlbumCollected?: boolean;
  cloudRequiresLogin?: boolean;
  cloudNextOffset?: number | null;
  cloudTotal?: number;
  cloudUsedBytes?: number;
  cloudCapacityBytes?: number;
  cloudOwnerNickname?: string;
  mixedId?: string;
  mixedFound?: boolean;
  mixedNeteaseCount?: number;
  mixedQqCount?: number;
  mixedLocalCount?: number;
};

type SearchPage = {
  keyword: string;
  tracks: TrackItem[];
  artists: ArtistSuggestion[];
  albums?: AlbumItem[];
  playlists: PlaylistItem[];
};

type ArtistPage = {
  id: number;
  externalId: string;
  source: MusicSource;
  name: string;
  avatarUrl: string;
  briefDesc: string;
  isFollowed: boolean;
  tracks: TrackItem[];
  albums: AlbumItem[];
};

type StatsPage = {
  summaryCards: { label: string; value: string }[];
  rank: { rank: string; countText: string; track: TrackItem }[];
  friends: { rank: string; nickname: string; durationText: string }[];
};
interface PageData {
  home?: DiscoverData;
  list?: TrackPage;
  search?: SearchPage;
  artist?: ArtistPage;
  stats?: StatsPage;
}

function isArtistRoute(view: RouteView): view is Extract<RouteView, { kind: 'artist' | 'artist_tracks' | 'artist_albums' }> {
  return view.kind === 'artist' || view.kind === 'artist_tracks' || view.kind === 'artist_albums';
}

function formatCloudSubtitle(
  ownerNickname: string,
  shown: number,
  total: number,
  usedBytes: number,
  capacityBytes: number
): string {
  const name = ownerNickname || '网易云音乐';
  let text = `${name} · 已显示 ${shown} 首`;
  if (total > 0) text += ` / 共 ${total} 首`;
  if (usedBytes >= 0 && capacityBytes > 0) {
    const usedGiB = (usedBytes / 1073741824).toFixed(2).replace(/\.?0+$/, '');
    const capGiB = (capacityBytes / 1073741824).toFixed(2).replace(/\.?0+$/, '');
    text += ` · 已用 ${usedGiB} / ${capGiB} GiB`;
  }
  return text;
}

function formatMixedSubtitle(neteaseCount: number, qqCount: number, localCount: number): string {
  let text = `本机混合歌单 · 网易云音乐 ${neteaseCount} 首 · QQ 音乐 ${qqCount} 首`;
  if (localCount > 0) text += ` · 本地 ${localCount} 首`;
  return text;
}

function routeIdentity(view: RouteView) {
  if (isArtistRoute(view)) {
    if (!view.id && !view.externalId) return JSON.stringify([view.kind, view.source, view.name]);
    return JSON.stringify([view.kind, view.source, view.id, view.externalId]);
  }
  const target = view.kind === 'playlist' ? view.playlist : view.kind === 'album' ? view.album : null;
  if (target) return JSON.stringify([view.kind, target.source, target.id, target.externalId]);
  if (view.kind === 'mixed') return JSON.stringify(['mixed', view.id || '']);
  if (view.kind === 'search_more') return JSON.stringify([view.kind, view.keyword, view.section]);
  return view.kind === 'search' ? JSON.stringify([view.kind, view.keyword]) : view.kind;
}

function dataIdentity(view: RouteView) {
  if (isArtistRoute(view)) {
    if (!view.id && !view.externalId) return JSON.stringify(['artist', view.source, view.name]);
    return JSON.stringify(['artist', view.source, view.id, view.externalId]);
  }
  if (view.kind === 'search_more') return JSON.stringify(['search', view.keyword]);
  return routeIdentity(view);
}

async function loadPage(route: RouteView, source: MusicSource): Promise<PageData> {
  if (route.kind === 'discover') {
    const home = await rpc<DiscoverData>('discover.load');
    if (home.source !== source) throw new Error('音源已切换，请重新加载');
    return { home };
  } else if (route.kind === 'playlist') {
    const pl = route.playlist;
    const data = await rpc<any>('playlist.load', {
      id: pl.id,
      externalId: pl.externalId,
      externalKind: pl.externalKind,
      source: pl.source,
      name: pl.name,
      creatorName: pl.creatorName,
    });
    return {
      list: {
        title: data.name || pl.name,
        subtitle: `${data.creatorName || pl.creatorName || '歌单'} · ${(data.tracks || []).length} 首歌曲`,
        description: data.description,
        coverUrl: data.coverUrl || pl.coverUrl,
        tracks: data.tracks || [],
        canRemove: Boolean(data.isMine),
        removeLabel: '从歌单中移除',
        playlistId: data.id || pl.id,
        playlistExternalId: data.externalId || pl.externalId,
        playlistExternalKind: data.externalKind ?? pl.externalKind,
        playlistSource: data.source || pl.source,
        isLikedPlaylist: Boolean(pl.isLikedPlaylist || (pl.source === 'QQ' && pl.isMine && pl.externalKind === 201)),
      },
    };
  } else if (route.kind === 'album') {
    const al = route.album;
    const data = await rpc<any>('album.load', {
      id: al.id,
      externalId: al.externalId,
      source: al.source,
      name: al.name,
      artistName: al.artistName,
      coverUrl: al.coverUrl,
    });
    return {
      list: {
        title: data.name || al.name,
        subtitle: `专辑 · ${data.artistName || al.artistName} · ${(data.tracks || []).length} 首`,
        coverUrl: data.coverUrl || al.coverUrl,
        tracks: data.tracks || [],
        albumId: data.id || al.id,
        albumSource: data.source || al.source,
        albumArtistName: data.artistName || al.artistName,
        isAlbumCollected: Boolean(data.isCollected),
      },
    };
  } else if (route.kind === 'cloud') {
    const data = await rpc<any>('cloud.loadPage', { offset: 0, limit: 100 });
    const tracks: TrackItem[] = data.tracks || [];
    const requiresLogin = Boolean(data.requiresLogin);
    return {
      list: {
        title: '音乐云盘',
        subtitle: requiresLogin
          ? '网易云音乐个人云盘'
          : formatCloudSubtitle(
              data.ownerNickname || '',
              tracks.length,
              data.totalCount || tracks.length,
              data.usedSize || 0,
              data.maxSize || 0
            ),
        coverUrl: tracks[0]?.coverUrl || '',
        tracks,
        canRemove: !requiresLogin,
        removeLabel: '从网易云盘删除',
        cloudRequiresLogin: requiresLogin,
        cloudNextOffset: data.nextOffset ?? null,
        cloudTotal: data.totalCount || tracks.length,
        cloudUsedBytes: data.usedSize || 0,
        cloudCapacityBytes: data.maxSize || 0,
        cloudOwnerNickname: data.ownerNickname || '',
      },
    };
  } else if (route.kind === 'mixed') {
    const data = await rpc<any>('mixed.get', { id: route.id || '' });
    const tracks: TrackItem[] = data.tracks || [];
    const found = Boolean(data.found);
    return {
      list: {
        title: found ? data.name : '混合歌单',
        subtitle: found
          ? formatMixedSubtitle(data.neteaseCount || 0, data.qqCount || 0, data.localCount || 0)
          : '在本机保存，播放时使用歌曲所属平台的账号',
        coverUrl: data.coverUrl || tracks[0]?.coverUrl || '',
        tracks,
        canRemove: found,
        removeLabel: '从混合歌单移除',
        mixedId: data.id || '',
        mixedFound: found,
        mixedNeteaseCount: data.neteaseCount || 0,
        mixedQqCount: data.qqCount || 0,
        mixedLocalCount: data.localCount || 0,
      },
    };
  } else if (route.kind === 'local') {
    const data = await rpc<any>('local.load');
    return {
      list: {
        title: '本地音乐',
        subtitle: `支持 MP3 / FLAC / WAV / M4A / AAC / OGG / OPUS · 共 ${data.count || 0} 首`,
        coverUrl: data.tracks?.[0]?.coverUrl || '',
        tracks: data.tracks || [],
        canRemove: true,
        removeLabel: '从本地曲库移除',
      },
    };
  } else if (route.kind === 'search' || route.kind === 'search_more') {
    return { search: await rpc<SearchPage>('search.run', { keyword: route.keyword }) };
  } else if (isArtistRoute(route)) {
    return {
      artist: await rpc<ArtistPage>('artist.load', {
        id: route.id,
        externalId: route.externalId,
        name: route.name,
        source: route.source,
      }),
    };
  }
  return { stats: await rpc<StatsPage>('stats.load') };
}
export default function App() {
  const [ready, setReady] = useState(false);
  const [version, setVersion] = useState('1.7.0');
  const [activeSource, setActiveSource] = useState<MusicSource>('Netease');
  const [accounts, setAccounts] = useState<AccountsState>(DEFAULT_ACCOUNTS);
  const [playlists, setPlaylists] = useState<PlaylistItem[]>([]);
  const [collectedAlbums, setCollectedAlbums] = useState<AlbumItem[]>([]);
  const [mixedPlaylists, setMixedPlaylists] = useState<MixedPlaylistSummary[]>([]);
  const [settings, setSettings] = useState<AppSettingsDto>(DEFAULT_SETTINGS);
  const [player, setPlayer] = useState<PlayerStateDto>(DEFAULT_PLAYER);
  const [lyrics, setLyrics] = useState<LyricLine[]>([]);
  const [eqPresets, setEqPresets] = useState<EqPresetDto[]>([]);
  const [eqFrequencies, setEqFrequencies] = useState<number[]>([31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000]);
  const [audioDevices, setAudioDevices] = useState<AudioDeviceDto[]>([]);
  const [isFullscreen, setIsFullscreen] = useState(false);
  const [cloudUpload, setCloudUpload] = useState<CloudUploadProgressEvent | null>(null);
  const [loadingMoreCloud, setLoadingMoreCloud] = useState(false);
  const [batchMode, setBatchMode] = useState(false);
  const [viewMixMenuOpen, setViewMixMenuOpen] = useState(false);
  const [mixSwitchMenuOpen, setMixSwitchMenuOpen] = useState(false);
  const [discoverMenu, setDiscoverMenu] = useState<{ x: number; y: number; playlist: PlaylistItem } | null>(null);
  const [textPrompt, setTextPrompt] = useState<TextPromptRequest | null>(null);
  const [confirmPrompt, setConfirmPrompt] = useState<ConfirmRequest | null>(null);

  const [sidebarOpen, setSidebarOpen] = useState(false);
  const [whatsNewOpen, setWhatsNewOpen] = useState(false);
  const [sidebarGuideOpen, setSidebarGuideOpen] = useState(false);
  const dismissSidebarGuide = useCallback(() => {
    setSidebarGuideOpen(false);
    try { localStorage.setItem('pt_onboarding_v170', '1'); } catch {}
  }, []);
  const handleCloseWhatsNew = useCallback(() => {
    setWhatsNewOpen(false);
    try { localStorage.setItem('pt_whatsnew_v170', '1'); } catch {}
    let guideSeen = false;
    try { guideSeen = localStorage.getItem('pt_onboarding_v170') === '1'; } catch {}
    if (!guideSeen) {
      window.setTimeout(() => setSidebarGuideOpen(true), 240);
    }
  }, []);
  useEffect(() => {
    if (!ready) return;
    let whatsNewSeen = false;
    let guideSeen = false;
    try {
      whatsNewSeen = localStorage.getItem('pt_whatsnew_v170') === '1';
      guideSeen = localStorage.getItem('pt_onboarding_v170') === '1';
    } catch {}
    if (!whatsNewSeen) {
      const timer = window.setTimeout(() => setWhatsNewOpen(true), 420);
      return () => clearTimeout(timer);
    }
    if (!guideSeen) {
      const timer = window.setTimeout(() => setSidebarGuideOpen(true), 480);
      return () => clearTimeout(timer);
    }
  }, [ready]);
  const [lyricsOpen, setLyricsOpen] = useState(false);
  const [fsPhase, setFsPhase] = useState<'out' | 'in'>();
  const resizingWindow = useRef(false);
  const resizeLyricsWindow = useCallback((fullscreen: boolean) => {
    if (resizingWindow.current) return;
    resizingWindow.current = true;
    const reduce = matchMedia('(prefers-reduced-motion: reduce)').matches;
    let frame = 0;
    let timer = 0;
    let finished = false;
    const finish = () => {
      finished = true;
      cancelAnimationFrame(frame);
      clearTimeout(timer);
      clearTimeout(watchdog);
      resizingWindow.current = false;
      setFsPhase(undefined);
    };
    const watchdog = window.setTimeout(finish, 1600);
    const resize = async () => {
      try {
        await rpc('window.setFullscreen', { enable: fullscreen });
      } catch {
        if (!finished) finish();
        return;
      }
      if (finished) return;
      if (reduce) { finish(); return; }

      // 宿主完成定位后，等待网页视口连续两帧保持相同尺寸。
      let width = innerWidth, height = innerHeight, stable = 0;
      const settle = () => {
        if (width === innerWidth && height === innerHeight) stable++;
        else { width = innerWidth; height = innerHeight; stable = 0; }
        if (stable < 2) { frame = requestAnimationFrame(settle); return; }
        flushSync(() => setFsPhase('in'));
        timer = window.setTimeout(finish, 250);
      };
      frame = requestAnimationFrame(settle);
    };
    if (reduce) void resize();
    else {
      flushSync(() => setFsPhase('out'));
      timer = window.setTimeout(resize, 110);
    }
  }, []);

  const [queueOpen, setQueueOpen] = useState(false);
  const [queueTracks, setQueueTracks] = useState<TrackItem[]>([]);
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [settingsTab, setSettingsTab] = useState<SettingsTab>('appearance');

  const [history, setHistory] = useState<RouteView[]>([{ kind: 'discover' }]);
  const [navDirection, setNavDirection] = useState<'forward' | 'back'>('forward');
  const route = history[history.length - 1];
  const scrollRef = useRef<HTMLDivElement>(null);

  const homeShelves = useRef<Record<string, HTMLDivElement | null>>({});
  const [changingBatch, setChangingBatch] = useState(false);
  const [collectTrack, setCollectTrack] = useState<TrackItem | null>(null);
  const collectModal = useModalPresence(collectTrack);
  const collecting = collectModal.content;
  const [audioOpen, setAudioOpen] = useState(false);
  const [searchRequest, setSearchRequest] = useState(0);
  const sentQueue = useRef<WeakRef<TrackItem[]> | null>(null);
  const nextPlayId = useRef(0);
  const pendingPlayId = useRef(0);
  const scrollMemory = useRef(new Map<string, number>());
  const insertNext = useCallback((track: TrackItem) => {
    sentQueue.current = null;
    send('player.insertNext', { track });
  }, []);
  const insertNextBatch = useCallback((tracks: TrackItem[]) => {
    if (!tracks.length) return;
    sentQueue.current = null;
    void rpc('player.insertNextBatch', { tracks }).catch((err: any) => {
      showToast(err?.message || '添加到下一首失败');
    });
  }, []);
  const openLocalFolder = useCallback((track: TrackItem) => send('local.openLocation', {path: track.externalId}), []);
  const setQuality = useCallback(async (source: 'Netease' | 'QQ', quality: number) => {
    setSettings(await rpc<AppSettingsDto>('settings.setQualityForSource', {source, quality}));
  }, []);
  const likedPlaylist = playlists.find(p => p.isLikedPlaylist || (p.source === 'QQ' && p.isMine && p.externalKind === 201));
  const [pages, setPages] = useState(() => new Map<string, PageData>());
  const pending = useRef(new Map<string, Promise<PageData>>());
  const recent = useRef<string[]>([]);
  const [failed, setFailed] = useState<{key: string; message: string} | null>(null);
  const [retry, setRetry] = useState(0);
  const accountScope = JSON.stringify([accounts.netease.isLoggedIn, accounts.netease.userId,
    accounts.qq.isLoggedIn, accounts.qq.nickname, accounts.qq.avatarUrl]);
  const key = JSON.stringify([accountScope, activeSource, routeIdentity(route)]);
  const dataKey = JSON.stringify([accountScope, activeSource, dataIdentity(route)]);
  const page = pages.get(dataKey);
  const cached = !!page;
  const discoverData = page?.home;
  const visibleTrackPage = page?.list;
  const visibleSearchData = page?.search;
  const visibleArtistData = page?.artist;
  const statsData = page?.stats;
  const playlistFilter = visibleTrackPage?.filter ?? '';

  // Each handler writes back to the page that initiated the action, even after navigation.
  const patchPage = useCallback((update: (current: PageData) => PageData) => {
    setPages(prev => {
      const current = prev.get(dataKey);
      return current ? new Map(prev).set(dataKey, update(current)) : prev;
    });
  }, [dataKey]);
  const setTrackPageData = useCallback((update: (value: TrackPage) => TrackPage) =>
    patchPage(p => p.list ? {...p, list: update(p.list)} : p), [patchPage]);
  const setPlaylistFilter = (filter: string) => setTrackPageData(cur => ({...cur, filter}));

  const [toast, setToast] = useState<{ msg: string; id: number; leaving?: boolean } | null>(null);
  const toastLeaveTimer = useRef<number | null>(null);
  const toastClearTimer = useRef<number | null>(null);
  const showToast = useCallback((msg: string) => {
    if (toastLeaveTimer.current !== null) window.clearTimeout(toastLeaveTimer.current);
    if (toastClearTimer.current !== null) window.clearTimeout(toastClearTimer.current);
    const id = Date.now();
    setToast({ msg, id, leaving: false });
    toastLeaveTimer.current = window.setTimeout(() => {
      setToast((cur) => (cur?.id === id ? { ...cur, leaving: true } : cur));
    }, 2550);
    toastClearTimer.current = window.setTimeout(() => {
      setToast((cur) => (cur?.id === id ? null : cur));
    }, 2800);
  }, []);

  // Apply theme attribute on root element
  useEffect(() => {
    const preset = settings.themePreset;
    document.documentElement.dataset.preset = preset;
    let themeVal = 'dark';
    if (preset === 'WarmSand') {
      themeVal = 'warm';
      document.documentElement.setAttribute('data-theme', 'warm');
    } else if (preset === 'RosePaper' || preset === 'Porcelain') {
      themeVal = 'light';
      document.documentElement.setAttribute('data-theme', 'light');
    } else {
      document.documentElement.removeAttribute('data-theme');
    }
    try {
      localStorage.setItem('pt_theme', themeVal);
      localStorage.setItem('pt_preset', preset);
    } catch {}
  }, [settings.themePreset]);

  const handleSeek = useCallback((ms: number) => send('player.seek', { positionMs: ms }), []);
  const glassEnabled = settings.glassIntensity !== 'Off';
  const glassMode = !glassEnabled ? 'off' : settings.crystalGlassMode ? 'crystal' : 'frosted';
  const glassAlpha = Math.min(1, Math.max(0.2, settings.glassOpacity ?? 1));

  // Bootstrap & live event subscriptions
  useEffect(() => {
    let mounted = true;
    rpc<BootstrapPayload>('app.bootstrap')
      .then((data) => {
        if (!mounted) return;
        setVersion(data.version || '1.7.0');
        setActiveSource(data.activeSource);
        setAccounts(data.accounts);
        setPlaylists(data.playlists || []);
        setCollectedAlbums(data.collectedAlbums || []);
        setMixedPlaylists(data.mixedPlaylists || []);
        setSettings(data.settings);
        setPlayer(data.player);
        setLyrics(data.lyrics || []);
        setEqPresets(data.eqPresets || []);
        if (data.eqFrequencies?.length) setEqFrequencies(data.eqFrequencies);
        setAudioDevices(data.audioDevices || []);
        setIsFullscreen(data.window?.isFullscreen ?? false);
        setReady(true);
      })
      .catch((err) => {
        console.error('Bootstrap failed:', err);
        setReady(true);
      });

    const offs = [
      onEvent<PlayerStateDto>('player.state', (st) => {
        if (pendingPlayId.current && st.clientPlayId !== pendingPlayId.current) return;
        pendingPlayId.current = 0;
        setPlayer(prev => ({...st,
          editorialColor: st.editorialColor || prev.editorialColor,
          deepBaseColor: st.deepBaseColor || prev.deepBaseColor,
        }));
      }),
      onEvent<{
        lines: LyricLine[];
        editorialColor?: string;
        deepBaseColor?: string;
        primaryColor?: string;
        secondaryColor?: string;
        accentColor?: string;
      }>('player.lyrics', (payload) => {
        setLyrics(payload.lines || []);
        if (payload.editorialColor || payload.deepBaseColor) {
          setPlayer((prev) => ({
            ...prev,
            editorialColor: payload.editorialColor || prev.editorialColor,
            deepBaseColor: payload.deepBaseColor || prev.deepBaseColor,
            primaryColor: payload.primaryColor || prev.primaryColor,
            secondaryColor: payload.secondaryColor || prev.secondaryColor,
            accentColor: payload.accentColor || prev.accentColor,
          }));
        }
      }),
      onEvent<{ isMaximized: boolean; isFullscreen: boolean }>('window.state', (ws) => {
        setIsFullscreen(ws.isFullscreen);
      }),
      onEvent<AppSettingsDto>('settings.updated', (s) => setSettings(s)),
      onEvent<{
        activeSource: MusicSource;
        accounts: AccountsState;
        playlists: PlaylistItem[];
        collectedAlbums: AlbumItem[];
        settings: AppSettingsDto;
      }>('library.updated', (lib) => {
        setActiveSource(lib.activeSource);
        setAccounts(lib.accounts);
        setPlaylists(lib.playlists || []);
        setCollectedAlbums(lib.collectedAlbums || []);
        setSettings(lib.settings);
      }),
      onEvent<{ message: string }>('toast', (t) => showToast(t.message)),
      onEvent<MixedPlaylistSummary[]>('mixed.updated', (list) => {
        if (Array.isArray(list)) setMixedPlaylists(list);
      }),
      onEvent<CloudUploadProgressEvent>('cloud.uploadProgress', (ev) => {
        if (!ev) return;
        if (ev.phase === 'uploading') {
          setCloudUpload(ev);
        } else {
          setCloudUpload(null);
          if (ev.phase === 'done') {
            setPages((prev) => {
              let changed = false;
              const next = new Map(prev);
              for (const [k] of prev) {
                if (k.includes('"cloud"')) {
                  next.delete(k);
                  changed = true;
                }
              }
              return changed ? next : prev;
            });
            setRetry((n) => n + 1);
          }
        }
      }),
      onEvent<any>('playlist.refreshed', (data) => {
        if (!data) return;
        setPages(prev => {
          let changed = false;
          const next = new Map(prev);
          for (const [k, entry] of prev) {
            if (!entry.list) continue;
            const sameSource = (entry.list.playlistSource || '') === (data.source || '');
            const sameId =
              (data.id && entry.list.playlistId === data.id) ||
              (data.externalKind === 201 && entry.list.playlistExternalKind === 201);
            if (sameSource && sameId) {
              const tracks: TrackItem[] = data.tracks || [];
              next.set(k, {
                list: {
                  ...entry.list,
                  title: data.name || entry.list.title,
                  subtitle: `${data.creatorName || '歌单'} · ${tracks.length} 首歌曲`,
                  description: data.description ?? entry.list.description,
                  coverUrl: data.coverUrl || entry.list.coverUrl,
                  tracks,
                },
              });
              changed = true;
            }
          }
          return changed ? next : prev;
        });
      }),
    ];

    return () => {
      mounted = false;
      offs.forEach((off) => off());
    };
  }, [showToast]);

  const navigate = useCallback((view: RouteView) => {
    const nextKey = JSON.stringify([accountScope, activeSource, routeIdentity(view)]);
    setNavDirection('forward');
    setHistory(prev => {
      if (routeIdentity(prev[prev.length - 1]) === routeIdentity(view)) return prev;
      scrollMemory.current.delete(nextKey);
      if (prev.length >= 30) return [prev[0], ...prev.slice(-28), view];
      return [...prev, view];
    });
  }, [accountScope, activeSource]);
  const goBack = useCallback(() => {
    setNavDirection('back');
    setHistory(prev => prev.length > 1 ? prev.slice(0, -1) : prev);
  }, []);

  // Reset transient per-page UI popovers & batch mode when navigating
  useEffect(() => {
    setBatchMode(false);
    setViewMixMenuOpen(false);
    setMixSwitchMenuOpen(false);
    setDiscoverMenu(null);
  }, [key]);

  useEffect(() => {
    if (!viewMixMenuOpen && !mixSwitchMenuOpen && !discoverMenu) return;
    const close = (ev: Event) => {
      if (ev.target instanceof Element && ev.target.closest('[data-app-popover]')) return;
      setViewMixMenuOpen(false);
      setMixSwitchMenuOpen(false);
      setDiscoverMenu(null);
    };
    window.addEventListener('click', close);
    return () => window.removeEventListener('click', close);
  }, [viewMixMenuOpen, mixSwitchMenuOpen, discoverMenu]);

  // Global keyboard shortcuts & mouse side back button (XButton1 / Alt+Left)
  useEffect(() => {
    const triggerBackAction = () => {
      if (textPrompt) setTextPrompt(null);
      else if (confirmPrompt) setConfirmPrompt(null);
      else if (discoverMenu) setDiscoverMenu(null);
      else if (audioOpen) setAudioOpen(false);
      else if (collectTrack) setCollectTrack(null);
      else if (settingsOpen) setSettingsOpen(false);
      else if (queueOpen) setQueueOpen(false);
      else if (lyricsOpen) {
        if (resizingWindow.current) return;
        if (isFullscreen) resizeLyricsWindow(false);
        else setLyricsOpen(false);
      } else if (sidebarOpen) {
        setSidebarOpen(false);
      } else {
        goBack();
      }
    };
    const onKey = (e: KeyboardEvent) => {
      const tag = (e.target as HTMLElement)?.tagName;
      const inInput = tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT';
      if (e.code === 'Space' && !inInput) {
        e.preventDefault();
        send('player.togglePlay');
      } else if (e.key === 'Escape') {
        if (textPrompt) setTextPrompt(null);
        else if (confirmPrompt) setConfirmPrompt(null);
        else if (discoverMenu) setDiscoverMenu(null);
        else if (audioOpen) setAudioOpen(false);
        else if (collectTrack) setCollectTrack(null);
        else if (settingsOpen) setSettingsOpen(false);
        else if (queueOpen) setQueueOpen(false);
        else if (lyricsOpen) {
          if (resizingWindow.current || e.repeat) return;
          if (isFullscreen) resizeLyricsWindow(false);
          else setLyricsOpen(false);
        } else if (sidebarOpen) setSidebarOpen(false);
      } else if (e.altKey && e.key === 'ArrowLeft') {
        e.preventDefault();
        triggerBackAction();
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'f') {
        e.preventDefault();
        if (!settingsOpen && !audioOpen && !collectTrack && !lyricsOpen && !textPrompt && !confirmPrompt) {
          setSidebarOpen(true);
          setSearchRequest((n) => n + 1);
        }
      }
    };
    const onMouseDown = (e: MouseEvent) => {
      if (e.button === 3) e.preventDefault();
    };
    const onMouseUp = (e: MouseEvent) => {
      if (e.button === 3) {
        e.preventDefault();
        triggerBackAction();
      }
    };
    window.addEventListener('keydown', onKey);
    window.addEventListener('mousedown', onMouseDown);
    window.addEventListener('mouseup', onMouseUp);
    return () => {
      window.removeEventListener('keydown', onKey);
      window.removeEventListener('mousedown', onMouseDown);
      window.removeEventListener('mouseup', onMouseUp);
    };
  }, [textPrompt, confirmPrompt, discoverMenu, audioOpen, collectTrack, settingsOpen, queueOpen, lyricsOpen, isFullscreen, sidebarOpen, goBack, resizeLyricsWindow]);

  const [covered, setCovered] = useState(false);
  useEffect(() => {
    if (!lyricsOpen) { setCovered(false); return; }
    const timer = window.setTimeout(() => setCovered(true), 580);
    return () => clearTimeout(timer);
  }, [lyricsOpen]);

  // Notify backend when lyrics overlay opens/closes so BASS spectrum timer only runs when visible
  useEffect(() => {
    send('lyrics.setOpen', { open: lyricsOpen });
  }, [lyricsOpen]);

  // Clear per-playlist search filter when switching accounts
  const previousAccount = useRef(accountScope);
  useEffect(() => {
    if (previousAccount.current === accountScope) return;
    previousAccount.current = accountScope;
    pending.current.clear();
    sentQueue.current = null;
    scrollMemory.current.clear();
    recent.current = [];
    setPages(new Map());
  }, [accountScope]);

  useEffect(() => {
    if (!ready) return;
    setFailed(null);
    if (route.kind !== 'discover') {
      recent.current = [dataKey, ...recent.current.filter(k => k !== dataKey)].slice(0, 12);
      const historyKeys = new Set(
        history.map(v => JSON.stringify([accountScope, activeSource, routeIdentity(v)]))
      );
      for (const id of scrollMemory.current.keys()) {
        if (!historyKeys.has(id) && !recent.current.includes(id)) scrollMemory.current.delete(id);
      }
    }
    if (cached) return;
    let live = true;
    const requests = pending.current;
    let task = requests.get(dataKey);
    if (!task) {
      task = loadPage(route, activeSource);
      requests.set(dataKey, task);
      task.then(result => {
        if (requests.get(dataKey) !== task) return;
        const keep = recent.current;
        if (!result.home && !keep.includes(dataKey)) return;
        setPages(prev => {
          const next = new Map(prev).set(dataKey, result);
          // Pin the two home pages, cap retained lists to avoid unbounded cache growth.
          for (const [k, value] of next) {
            if (!value.home && !keep.includes(k)) next.delete(k);
          }
          return next;
        });
      }, () => {}).finally(() => {
        if (requests.get(dataKey) === task) requests.delete(dataKey);
      });
    }
    task.catch(err => {
      if (live) setFailed({key: dataKey, message: err?.message || '页面加载失败'});
    });
    return () => { live = false; };
  }, [route, activeSource, accountScope, dataKey, history, ready, retry, cached]);

  const handlePlayTrack = useCallback(async (track: TrackItem, queue?: TrackItem[], force = false, likedPlaylistId = 0, queueSource?: string) => {
    const clientPlayId = ++nextPlayId.current;
    pendingPlayId.current = clientPlayId;
    // Commit the row before WebView serializes a new playlist.
    flushSync(() => setPlayer(prev => ({...prev, track, clientPlayId, isLoading: true,
      positionMs: 0, durationMs: track.durationMs, chorus: null,
      queueSource: queueSource || prev.queueSource,
      canUseHeartbeat: track.source !== 'Local' && !track.cloudSongId &&
        (queue ? likedPlaylistId !== 0 : prev.canUseHeartbeat),
    })));
    const reuse = queue && !force && queue === sentQueue.current?.deref();
    if (queue && !reuse) sentQueue.current = new WeakRef(queue);
    try {
      await rpc('player.playTrack', {track, queue: reuse ? null : queue, likedPlaylistId, clientPlayId, queueSource: queueSource || ''});
    } catch (err: any) {
      if (nextPlayId.current !== clientPlayId) return;
      pendingPlayId.current = 0;
      setPlayer(prev => prev.clientPlayId === clientPlayId && prev.isLoading
        ? {...prev, isLoading: false, isPlaying: false} : prev);
      if (sentQueue.current?.deref() === queue) sentQueue.current = null;
      showToast(err?.message || '播放失败');
    }
  }, [showToast]);

  const handleToggleLike = useCallback(
    async (track?: TrackItem | null) => {
      const target = track;
      if (!target || target.source === 'Local') return;
      try {
        const res = await rpc<{ ok: boolean; isLiked: boolean }>('player.toggleLike', { track: target });
        if (res.ok) {
          showToast(res.isLiked ? `已喜欢《${target.name}》` : `已取消喜欢《${target.name}》`);
          setPages(prev => {
            const next = new Map(prev);
            const update = (tracks: TrackItem[]) => tracks.map(t =>
              t.source === target.source && t.id === target.id && t.externalId === target.externalId
                ? {...t, isLiked: res.isLiked} : t);
            for (const [k, entry] of prev) {
              if (entry.list) {
                const tracks = update(entry.list.tracks);
                if (entry.list.isLikedPlaylist && entry.list.playlistSource === target.source) {
                  const others = tracks.filter(t => t.id !== target.id || t.externalId !== target.externalId);
                  if (res.isLiked) others.unshift({...target, isLiked: true});
                  next.set(k, {list: {...entry.list, tracks: others}});
                } else next.set(k, {list: {...entry.list, tracks}});
              }
              if (entry.search) next.set(k, {search: {...entry.search, tracks: update(entry.search.tracks)}});
              if (entry.artist) next.set(k, {artist: {...entry.artist, tracks: update(entry.artist.tracks)}});
            }
            return next;
          });
        }
      } catch (err: any) {
        showToast(err?.message || '操作失败');
      }
    },
    [showToast]
  );

  const handleAddToPlaylist = useCallback(
    async (pl: PlaylistItem, track: TrackItem) => {
      try {
        const res = await rpc<{ ok: boolean; alreadyExists: boolean }>('playlist.addTrack', {
          source: pl.source,
          playlistId: pl.id,
          externalId: pl.externalId || '',
          externalKind: pl.externalKind,
          trackId: track.id,
          trackExternalId: track.externalId || '',
          trackIsSynthetic: Boolean(track.isSyntheticQqId),
        });
        if (res.alreadyExists) showToast(`《${track.name}》已在「${pl.name}」中`);
        else if (res.ok) {
          setPages(prev => {
            const next = new Map(prev);
            for (const [k, {list}] of prev) {
              if (list && list.playlistSource === pl.source && list.playlistId === pl.id &&
                  list.playlistExternalKind === pl.externalKind &&
                  !list.tracks.some(t => t.id === track.id && t.externalId === track.externalId))
                next.set(k, {list: {...list, tracks: [track, ...list.tracks]}});
            }
            return next;
          });
          showToast(`已收藏到「${pl.name}」`);
        }
        else showToast('收藏到歌单失败');
      } catch (err: any) {
        showToast(err?.message || '收藏失败');
      }
    },
    [showToast]
  );

  const invalidateMixedPages = useCallback((mixId?: string) => {
    setPages((prev) => {
      let changed = false;
      const next = new Map(prev);
      for (const [k, entry] of prev) {
        if (k.includes('"mixed"') && (!mixId || entry.list?.mixedId === mixId || k.includes(`"${mixId}"`) || k.includes('""'))) {
          next.delete(k);
          changed = true;
        }
      }
      return changed ? next : prev;
    });
  }, []);

  const invalidateCloudPages = useCallback(() => {
    setPages((prev) => {
      let changed = false;
      const next = new Map(prev);
      for (const [k] of prev) {
        if (k.includes('"cloud"')) {
          next.delete(k);
          changed = true;
        }
      }
      return changed ? next : prev;
    });
  }, []);

  const handleAddTracksToMixed = useCallback(
    async (mixId: string, tracks: TrackItem[], sourceLabel?: string) => {
      if (!tracks.length) {
        showToast('没有可加入的歌曲');
        return;
      }
      const mixName = mixedPlaylists.find((m) => m.id === mixId)?.name || '混合歌单';
      try {
        const res = await rpc<{ added: number; skipped: number; playlists?: MixedPlaylistSummary[] }>(
          'mixed.addTracks',
          { id: mixId, tracks }
        );
        if (res.playlists) setMixedPlaylists(res.playlists);
        const prefix = sourceLabel ? `从${sourceLabel}` : '';
        if (res.added === 0) {
          showToast(
            tracks.length === 1
              ? `“${mixName}”里已有这首歌`
              : `“${mixName}”里已包含全部 ${tracks.length} 首歌曲`
          );
        } else if (tracks.length === 1) {
          showToast(`已加入“${mixName}”`);
        } else {
          showToast(
            res.skipped > 0
              ? `已${prefix}加入 ${res.added} 首歌曲到“${mixName}”（跳过 ${res.skipped} 首重复）`
              : `已${prefix}加入 ${res.added} 首歌曲到“${mixName}”`
          );
        }
        if (res.added > 0) {
          invalidateMixedPages(mixId);
          setRetry((n) => n + 1);
        }
      } catch (err: any) {
        showToast(`加入混合歌单失败：${err?.message || '未知错误'}`);
      }
    },
    [mixedPlaylists, showToast, invalidateMixedPages]
  );

  const handleCreateMixedWithTracks = useCallback(
    (tracks: TrackItem[] = [], sourceDesc?: string) => {
      const desc =
        tracks.length === 0
          ? '本机混合歌单保存在这台电脑，可自由混排网易云音乐与 QQ 音乐歌曲。'
          : tracks.length === 1
            ? `为《${tracks[0].name}》新建本地混合歌单。`
            : sourceDesc
              ? `为${sourceDesc}（共 ${tracks.length} 首）新建本地混合歌单。`
              : `为所选 ${tracks.length} 首歌曲新建本地混合歌单。`;
      setTextPrompt({
        title: '新建混合歌单',
        description: desc,
        confirmLabel: tracks.length === 0 ? '创建' : '创建并加入',
        placeholder: '输入混合歌单名称',
        onConfirm: async (name) => {
          const res = await rpc<{ id: string; name: string; added: number; playlists?: MixedPlaylistSummary[] }>(
            'mixed.create',
            { name, tracks }
          );
          if (res.playlists) setMixedPlaylists(res.playlists);
          invalidateMixedPages();
          showToast(
            tracks.length === 0
              ? `已创建“${res.name}”`
              : tracks.length === 1
                ? `已创建“${res.name}”并加入歌曲`
                : `已创建“${res.name}”并加入 ${res.added} 首歌曲`
          );
          if (route.kind === 'mixed' || tracks.length === 0) {
            navigate({ kind: 'mixed', id: res.id });
          }
        },
      });
    },
    [route.kind, navigate, showToast, invalidateMixedPages]
  );

  const handleRenameMixedPlaylist = useCallback(
    (mix: MixedPlaylistSummary) => {
      setTextPrompt({
        title: '重命名混合歌单',
        description: '修改本机混合歌单名称，不影响任何线上平台歌单。',
        confirmLabel: '保存',
        initialValue: mix.name,
        placeholder: '输入新名称',
        onConfirm: async (name) => {
          const res = await rpc<{ ok: boolean; name: string; playlists?: MixedPlaylistSummary[] }>('mixed.rename', {
            id: mix.id,
            name,
          });
          if (res.playlists) setMixedPlaylists(res.playlists);
          invalidateMixedPages(mix.id);
          setRetry((n) => n + 1);
          showToast(`已重命名为“${res.name}”`);
        },
      });
    },
    [showToast, invalidateMixedPages]
  );

  const handleDeleteMixedPlaylist = useCallback(
    (mix: MixedPlaylistSummary) => {
      setConfirmPrompt({
        title: '删除混合歌单',
        description: `确认删除本机的“${mix.name}”？网易云音乐、QQ 音乐及本地磁盘上的歌曲不会被删除。`,
        confirmLabel: '删除歌单',
        danger: true,
        onConfirm: async () => {
          const res = await rpc<{ ok: boolean; playlists?: MixedPlaylistSummary[] }>('mixed.delete', { id: mix.id });
          const nextLists = res.playlists ?? mixedPlaylists.filter((m) => m.id !== mix.id);
          setMixedPlaylists(nextLists);
          invalidateMixedPages();
          showToast(`已删除“${mix.name}”`);
          if (route.kind === 'mixed' && (!route.id || route.id === mix.id)) {
            navigate({ kind: 'mixed', id: nextLists[0]?.id });
          }
        },
      });
    },
    [mixedPlaylists, route, navigate, showToast, invalidateMixedPages]
  );

  const handleImportPlaylistsToMixed = useCallback(
    (targetPlaylists: PlaylistItem[], targetMixId?: string) => {
      if (!targetPlaylists.length) return;
      const desc =
        targetPlaylists.length === 1
          ? `《${targetPlaylists[0].name}》`
          : `所选 ${targetPlaylists.length} 个歌单`;

      const runImport = async (newName?: string) => {
        showToast(`正在读取${desc}…`);
        const res = await rpc<{
          id: string;
          name: string;
          added: number;
          skipped: number;
          failed: number;
          playlists?: MixedPlaylistSummary[];
        }>('mixed.importPlaylists', {
          playlists: targetPlaylists.map((pl) => ({
            id: pl.id,
            externalId: pl.externalId,
            externalKind: pl.externalKind,
            source: pl.source,
            name: pl.name,
          })),
          targetId: targetMixId || '',
          newName: newName || '',
        });
        if (res.playlists) setMixedPlaylists(res.playlists);
        invalidateMixedPages(res.id);
        setRetry((n) => n + 1);
        if (res.added === 0) {
          showToast(`“${res.name}”里已包含所选全部歌曲`);
        } else {
          showToast(
            res.skipped > 0
              ? `已从${desc}加入 ${res.added} 首歌曲到“${res.name}”（跳过 ${res.skipped} 首重复）`
              : `已从${desc}加入 ${res.added} 首歌曲到“${res.name}”`
          );
        }
      };

      if (targetMixId) {
        void runImport().catch((err: any) => showToast(`导入失败：${err?.message || '未知错误'}`));
      } else {
        setTextPrompt({
          title: '新建混合歌单并导入',
          description: `将${desc}中的歌曲去重导入到新的本机混合歌单。`,
          confirmLabel: '创建并导入',
          initialValue: targetPlaylists.length === 1 ? targetPlaylists[0].name : '',
          placeholder: '输入混合歌单名称',
          onConfirm: async (name) => {
            await runImport(name);
          },
        });
      }
    },
    [showToast, invalidateMixedPages]
  );

  const handleCloudUploadClick = useCallback(async () => {
    if (cloudUpload) {
      await rpc('cloud.cancelUpload').catch(() => {});
      return;
    }
    try {
      const res = await rpc<{ started?: boolean; cancelled?: boolean; message?: string }>('cloud.upload');
      if (!res.started && !res.cancelled && res.message) {
        showToast(res.message);
      }
    } catch (err: any) {
      showToast(err?.message || '启动云盘上传失败');
    }
  }, [cloudUpload, showToast]);

  const handleLoadMoreCloud = useCallback(async () => {
    if (!visibleTrackPage || visibleTrackPage.cloudNextOffset == null || loadingMoreCloud) return;
    setLoadingMoreCloud(true);
    try {
      const nextOffset = visibleTrackPage.cloudNextOffset;
      const data = await rpc<any>('cloud.loadPage', { offset: nextOffset, limit: 100 });
      if (data.requiresLogin) {
        invalidateCloudPages();
        setRetry((n) => n + 1);
        return;
      }
      const incoming: TrackItem[] = data.tracks || [];
      setTrackPageData((cur) => {
        const seen = new Set(cur.tracks.map(trackIdentityKey));
        const fresh = incoming.filter((t) => {
          const k = trackIdentityKey(t);
          if (seen.has(k)) return false;
          seen.add(k);
          return true;
        });
        const merged = [...cur.tracks, ...fresh];
        const total = data.totalCount || cur.cloudTotal || merged.length;
        const used = data.usedSize ?? cur.cloudUsedBytes ?? 0;
        const cap = data.maxSize ?? cur.cloudCapacityBytes ?? 0;
        return {
          ...cur,
          tracks: merged,
          cloudNextOffset: data.nextOffset ?? null,
          cloudTotal: total,
          cloudUsedBytes: used,
          cloudCapacityBytes: cap,
          subtitle: formatCloudSubtitle(cur.cloudOwnerNickname || data.ownerNickname || '', merged.length, total, used, cap),
        };
      });
    } catch (err: any) {
      showToast(`读取更多云盘歌曲失败：${err?.message || '网络异常'}`);
    } finally {
      setLoadingMoreCloud(false);
    }
  }, [visibleTrackPage, loadingMoreCloud, invalidateCloudPages, setTrackPageData, showToast]);

  const handleDeleteCloudTracks = useCallback(
    (targets: TrackItem[]) => {
      if (!targets.length) return;
      if (cloudUpload) {
        showToast('请在上传结束或取消后删除云盘文件');
        return;
      }
      const ownerName = accounts.netease.nickname || '网易云音乐';
      const prompt =
        targets.length === 1
          ? `从“${ownerName}”的网易云盘永久删除《${targets[0].name}》？此操作会同步删除网易云音乐上的文件。`
          : `从“${ownerName}”的网易云盘永久删除所选 ${targets.length} 首歌曲？此操作会同步删除网易云音乐上的文件。`;
      setConfirmPrompt({
        title: '从网易云盘删除',
        description: prompt,
        confirmLabel: '永久删除',
        danger: true,
        onConfirm: async () => {
          try {
            const res = await rpc<{ deleted: number }>('cloud.delete', { tracks: targets });
            setBatchMode(false);
            showToast(res.deleted === 1 ? '已从网易云盘删除' : `已从网易云盘删除 ${res.deleted} 首歌曲`);
            invalidateCloudPages();
            setRetry((n) => n + 1);
          } catch (err: any) {
            showToast(`云盘删除未确认：${err?.message || '请刷新查看'}`);
            throw err;
          }
        },
      });
    },
    [cloudUpload, accounts.netease.nickname, showToast, invalidateCloudPages]
  );

  const handleBatchRemoveTracks = useCallback(
    async (targets: TrackItem[]) => {
      if (!targets.length) return;
      if (route.kind === 'cloud') {
        handleDeleteCloudTracks(targets);
        return;
      }
      if (route.kind === 'mixed' && visibleTrackPage?.mixedId) {
        try {
          const res = await rpc<{ removed: number; playlists?: MixedPlaylistSummary[] }>('mixed.removeTracks', {
            id: visibleTrackPage.mixedId,
            tracks: targets,
          });
          if (res.playlists) setMixedPlaylists(res.playlists);
          setBatchMode(false);
          if (res.removed > 0) {
            const removedSet = new Set(targets.map(trackIdentityKey));
            setTrackPageData((cur) => {
              const remaining = cur.tracks.filter((t) => !removedSet.has(trackIdentityKey(t)));
              const qq = remaining.filter((t) => t.source === 'QQ').length;
              const local = remaining.filter((t) => t.source === 'Local').length;
              const netease = remaining.length - qq - local;
              return {
                ...cur,
                tracks: remaining,
                coverUrl: remaining[0]?.coverUrl || '',
                mixedNeteaseCount: netease,
                mixedQqCount: qq,
                mixedLocalCount: local,
                subtitle: formatMixedSubtitle(netease, qq, local),
              };
            });
            showToast(res.removed === 1 ? '已从混合歌单移除' : `已从混合歌单移除 ${res.removed} 首歌曲`);
          }
        } catch (err: any) {
          showToast(`移除失败：${err?.message || '未知错误'}`);
        }
        return;
      }
      if (route.kind === 'local') {
        let latestTracks: TrackItem[] | null = null;
        for (const t of targets) {
          const res = await rpc<{ ok: boolean; tracks: TrackItem[] }>('local.removeTrack', { path: t.externalId });
          if (res.ok) latestTracks = res.tracks;
        }
        setBatchMode(false);
        if (latestTracks) {
          const nextTracks = latestTracks;
          setTrackPageData((cur) => ({
            ...cur,
            tracks: nextTracks,
            subtitle: `支持 MP3 / FLAC / WAV / M4A / AAC / OGG / OPUS · 共 ${nextTracks.length} 首`,
          }));
          showToast(targets.length === 1 ? `已从本地曲库移除《${targets[0].name}》` : `已从本地曲库移除 ${targets.length} 首歌曲`);
        }
        return;
      }
      if (visibleTrackPage?.playlistId) {
        let removedCount = 0;
        const removedSet = new Set<string>();
        for (const track of targets) {
          const res = await rpc<{ ok: boolean }>('playlist.removeTrack', {
            source: visibleTrackPage.playlistSource || activeSource,
            playlistId: visibleTrackPage.playlistId,
            externalId: visibleTrackPage.playlistExternalId || '',
            externalKind: visibleTrackPage.playlistExternalKind || 0,
            trackId: track.id,
            trackExternalId: track.externalId || '',
            trackIsSynthetic: Boolean(track.isSyntheticQqId),
          });
          if (res.ok) {
            removedCount++;
            removedSet.add(trackIdentityKey(track));
          }
        }
        setBatchMode(false);
        if (removedCount > 0) {
          setTrackPageData((cur) => ({
            ...cur,
            tracks: cur.tracks.filter((t) => !removedSet.has(trackIdentityKey(t))),
          }));
          showToast(removedCount === 1 ? `已从歌单移除《${targets[0].name}》` : `已从歌单移除 ${removedCount} 首歌曲`);
        } else {
          showToast('移除歌曲失败');
        }
      }
    },
    [route.kind, visibleTrackPage, activeSource, handleDeleteCloudTracks, setTrackPageData, showToast]
  );

  const handleRemoveTrack = useCallback(
    (track: TrackItem) => {
      void handleBatchRemoveTracks([track]);
    },
    [handleBatchRemoveTracks]
  );

  const handleOpenArtistFromTrack = useCallback(
    (artist: TrackArtist) => {
      if (artist.source !== 'Local') navigate({kind: 'artist', ...artist});
    },
    [navigate]
  );

  const handleOpenAlbumFromTrack = useCallback(
    (track: TrackItem) => {
      if (track.source === 'Local') return;
      if (!track.albumId && !track.externalAlbumId) return;
      navigate({
        kind: 'album',
        album: {
          id: track.albumId,
          externalId: track.externalAlbumId,
          source: track.source,
          name: track.album,
          artistName: track.artists,
          coverUrl: track.coverUrl,
          size: 0,
          yearText: '',
        },
      });
    },
    [navigate]
  );

  const queueLoading = useRef(false);
  const queueVersion = JSON.stringify([player.playMode, player.queueSource]);
  const loadedQueueVersion = useRef('');
  const handleOpenQueue = useCallback(async () => {
    if (queueLoading.current) return;
    queueLoading.current = true;
    try {
      const q = await rpc<TrackItem[]>('player.getQueue');
      loadedQueueVersion.current = queueVersion;
      setQueueTracks(q || []);
    } catch {
      loadedQueueVersion.current = '';
    } finally {
      queueLoading.current = false;
      setQueueOpen(true);
    }
  }, [queueVersion]);

  useEffect(() => {
    if (!queueOpen) {
      // 退出动画结束后释放队列副本，快速重开时保留新数据。
      const timer = window.setTimeout(() => {
        if (!queueLoading.current) setQueueTracks(prev => prev.length ? [] : prev);
      }, 350);
      return () => clearTimeout(timer);
    }
    if (loadedQueueVersion.current === queueVersion) return;
    let alive = true;
    rpc<TrackItem[]>('player.getQueue').then(q => {
      if (!alive) return;
      loadedQueueVersion.current = queueVersion;
      setQueueTracks(q || []);
    }).catch(() => {});
    return () => { alive = false; };
  }, [queueOpen, queueVersion]);

  const handleUpdateSettings = useCallback(async (patch: Partial<AppSettingsDto>) => {
    setSettings((prev) => ({ ...prev, ...patch }));
    try {
      const updated = await rpc<AppSettingsDto>('settings.update', patch as any);
      setSettings(updated);
    } catch {}
  }, []);

  const handleSwitchSource = useCallback(
    async (source: 'Netease' | 'QQ') => {
      try {
        sentQueue.current = null;
        await rpc('account.switchSource', { source });
        showToast(`已切换到${source === 'QQ' ? ' QQ 音乐' : '网易云音乐'}`);
        setNavDirection('forward');
        setHistory([{ kind: 'discover' }]);
      } catch (err: any) {
        showToast(err?.message || '切换平台失败');
      }
    },
    [showToast]
  );

  const handleAddLocalFolder = useCallback(async () => {
    const res = await rpc<{ cancelled: boolean; added: number; tracks: TrackItem[] }>('local.addFolder');
    if (!res.cancelled) {
      setTrackPageData((cur) =>
        cur ? { ...cur, tracks: res.tracks, subtitle: `本地开放音频曲库 · 共 ${res.tracks.length} 首` } : cur
      );
      showToast(res.added > 0 ? `成功导入 ${res.added} 首本地歌曲` : '未发现新增音频文件');
    }
  }, [showToast, setTrackPageData]);

  const likedPlaylistId = route.kind !== 'playlist' || !visibleTrackPage?.isLikedPlaylist ? 0
    : visibleTrackPage.playlistSource === 'QQ' ? -1 : Math.max(0, visibleTrackPage.playlistId || 0);
  const activeQueueSource = useMemo(() => {
    if (route.kind === 'cloud') return '音乐云盘';
    if (route.kind === 'local') return '本地音乐';
    if (route.kind === 'mixed') return visibleTrackPage?.title ? `混合歌单 · ${visibleTrackPage.title}` : '混合歌单';
    if (!visibleTrackPage) return '';
    if (route.kind === 'album') return `专辑 · ${visibleTrackPage.title}`;
    if (visibleTrackPage.isLikedPlaylist) return '我喜欢的音乐';
    return `歌单 · ${visibleTrackPage.title}`;
  }, [route.kind, visibleTrackPage]);
  const playListTrack = useCallback((track: TrackItem, queue: TrackItem[], force = false) =>
    handlePlayTrack(track, queue, force, likedPlaylistId, activeQueueSource), [handlePlayTrack, likedPlaylistId, activeQueueSource]);

  const handleStartHeartbeat = useCallback(async (origin = 0) => {
    try {
      sentQueue.current = null;
      await rpc('player.startHeartbeat', {likedPlaylistId: origin});
    } catch (err: any) {
      showToast(err?.message || '开启心动模式失败');
    }
  }, [showToast]);

  const handleCyclePlayMode = useCallback(() => {
    const next = player.playMode === 3 ? 0 : (player.playMode + 1) % (player.canUseHeartbeat ? 4 : 3);
    if (next === 3) {
      handleStartHeartbeat();
    } else {
      send('player.setPlayMode', { mode: next });
    }
  }, [player.playMode, player.canUseHeartbeat, handleStartHeartbeat]);

  const filteredVisibleTracks = useMemo(() => {
    if (!visibleTrackPage) return [];
    const kw = playlistFilter.trim().toLowerCase();
    if (!kw) return visibleTrackPage.tracks;
    return visibleTrackPage.tracks.filter(
      (t) =>
        t.name.toLowerCase().includes(kw) ||
        t.artists.toLowerCase().includes(kw) ||
        (t.album && t.album.toLowerCase().includes(kw))
    );
  }, [visibleTrackPage, playlistFilter]);

  const currentIndex = useMemo(() => {
    const cur = player.track;
    if (!cur) return -1;
    const ck = trackIdentityKey(cur);
    return filteredVisibleTracks.findIndex((t) => trackIdentityKey(t) === ck);
  }, [player.track, filteredVisibleTracks]);
  const isCurrentTrackInVisibleList = currentIndex >= 0;

  const handleLocateCurrentTrack = useCallback(() => {
    const viewport = scrollRef.current;
    const table = viewport?.querySelector<HTMLElement>('[data-track-list]');
    if (!viewport || !table || currentIndex < 0) return;
    const top = table.getBoundingClientRect().top - viewport.getBoundingClientRect().top + viewport.scrollTop;
    viewport.scrollTo({top: top + (currentIndex + .5) * 54 - viewport.clientHeight / 2, behavior: 'smooth'});
  }, [currentIndex]);

  const curNickname = useMemo(() => {
    const a = activeSource === 'QQ' ? accounts.qq : accounts.netease;
    return a.isLoggedIn ? a.nickname : '';
  }, [activeSource, accounts]);

  async function changeBatch() {
    if (!discoverData || changingBatch) return;
    setChangingBatch(true);
    const offset = ((discoverData.offset ?? 0) + 12) % 120;
    try {
      const featured = await rpc<PlaylistItem[]>('discover.featured', {source: activeSource, offset});
      if (!featured.length) return showToast('暂无更多歌单');
      patchPage(p => p.home === discoverData ? {home: {...discoverData, featured, offset}} : p);
      homeShelves.current[activeSource + '精选好歌单']?.scrollTo({left: 0});
    } catch { showToast('歌单加载失败'); }
    finally { setChangingBatch(false); }
  }

  const hasInstantTrackShell = !visibleTrackPage && (route.kind === 'playlist' || route.kind === 'album');
  const displayTrackPage: TrackPage | undefined = visibleTrackPage ?? (
    route.kind === 'playlist'
      ? {
          title: route.playlist.name,
          subtitle: `${route.playlist.creatorName || '歌单'}${route.playlist.trackCount > 0 ? ` · ${route.playlist.trackCount} 首歌曲` : ''}`,
          description: route.playlist.description,
          coverUrl: route.playlist.coverUrl,
          tracks: [],
          playlistId: route.playlist.id,
          playlistExternalId: route.playlist.externalId,
          playlistExternalKind: route.playlist.externalKind,
          playlistSource: route.playlist.source,
          isLikedPlaylist: Boolean(
            route.playlist.isLikedPlaylist || (route.playlist.source === 'QQ' && route.playlist.isMine && route.playlist.externalKind === 201)
          ),
        }
      : route.kind === 'album'
        ? {
            title: route.album.name,
            subtitle: `专辑 · ${route.album.artistName}${route.album.size > 0 ? ` · ${route.album.size} 首` : ''}`,
            coverUrl: route.album.coverUrl,
            tracks: [],
            albumId: route.album.id,
            albumSource: route.album.source,
            albumArtistName: route.album.artistName,
          }
        : undefined
  );

  return (
    <div data-glass={glassMode}
      style={{
        '--glass-alpha': glassAlpha,
        '--accent': settings.themePreset === 'Dynamic' ? player.accentColor || '#FA2D48' : undefined,
      } as React.CSSProperties}
      className="h-screen w-screen overflow-hidden bg-[var(--bg-canvas)] text-[var(--text-primary)] relative">
      <div className="underlay" data-covered={lyricsOpen && covered && !audioOpen && !queueOpen && !settingsOpen && !collectTrack}>
      {/* Zero-flash GPU ambient color bleed on home when Glass + CoverAmbientOnHome are enabled */}
      {((glassEnabled && settings.coverAmbientOnHome) || settings.themePreset === 'Dynamic') && (
        <div
          className="fixed inset-0 pointer-events-none z-0 overflow-hidden"
          style={{ opacity: (settings.isDark ? 0.24 : 0.045) * glassAlpha }}
        >
          <HomeAura top={player.editorialColor || '#242429'} bottom={player.accentColor || '#FA2D48'} />
        </div>
      )}
      {/* Sidebar Drawer */}
      <Sidebar
        expanded={sidebarOpen}
        hoverExpandEnabled={Boolean(settings.hoverExpandSidebar)}
        suppressHover={
          lyricsOpen ||
          settingsOpen ||
          audioOpen ||
          queueOpen ||
          Boolean(collectTrack) ||
          whatsNewOpen ||
          Boolean(textPrompt) ||
          Boolean(confirmPrompt)
        }
        searchRequest={searchRequest}
        onToggleExpanded={(next) => {
          if (sidebarGuideOpen) dismissSidebarGuide();
          setSidebarOpen((v) => (next !== undefined ? next : !v));
        }}
        route={route}
        canGoBack={history.length > 1}
        onGoBack={goBack}
        onNavigate={navigate}
        onSearchSubmit={(kw) => navigate({ kind: 'search', keyword: kw })}
        onPlaySingleTrack={(t) => handlePlayTrack(t, [t], false, 0, '搜索单曲')}
        activeSource={activeSource}
        accounts={accounts}
        playlists={playlists}
        collectedAlbums={collectedAlbums}
        mixedPlaylists={mixedPlaylists}
        glassEnabled={glassEnabled}
        onSwitchSource={handleSwitchSource}
        onOpenSettings={(tab = 'appearance') => {
          setSettingsTab(tab);
          setSettingsOpen(true);
        }}
        onCreateMixedPlaylist={() => handleCreateMixedWithTracks([])}
        onRenameMixedPlaylist={handleRenameMixedPlaylist}
        onDeleteMixedPlaylist={handleDeleteMixedPlaylist}
        onImportPlaylistsToMixed={handleImportPlaylistsToMixed}
      />

      {/* Right Main Column (offset by fixed 68px collapsed rail so drawer never shifts layout!) */}
      <div className="h-full pl-[68px] flex flex-col relative">
        {/* Frameless Draggable Titlebar */}
        <header
          onMouseDown={startTitleDrag}
          onDoubleClick={(e) => {
            if ((e.target as HTMLElement).closest('button')) return;
            send('window.toggleMaximize');
          }}
          className="h-12 px-6 flex items-center justify-between shrink-0 z-10"
        >
          <div className="flex items-center gap-2">
            {history.length > 1 && (
              <button
                onClick={goBack}
                title="返回"
                className="w-8 h-8 rounded-full bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border border-[var(--border-subtle)] flex items-center justify-center transition-colors cursor-pointer"
              >
                <ArrowLeft className="w-4 h-4" />
              </button>
            )}
          </div>

          <div className="flex items-center gap-1">
            <button
              onClick={() => {
                setSettingsTab('appearance');
                setSettingsOpen(true);
              }}
              title="设置"
              className="w-8 h-8 rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] cursor-pointer"
            >
              <Settings className="w-4 h-4" strokeWidth={1.8} />
            </button>
            <button
              onClick={() => send('window.minimize')}
              title="最小化"
              className="w-8 h-8 rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] cursor-pointer"
            >
              <Minus className="w-4 h-4" />
            </button>
            <button
              onClick={() => send('window.toggleMaximize')}
              title="最大化 / 还原"
              className="w-8 h-8 rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] cursor-pointer"
            >
              <Square className="w-3.5 h-3.5" />
            </button>
            <button
              onClick={() => send('window.close')}
              title={settings.closeToTray !== false ? '最小化到托盘' : '退出程序'}
              className="w-8 h-8 rounded-lg flex items-center justify-center hover:bg-[#FA2D48] hover:text-white text-[var(--text-secondary)] transition-colors cursor-pointer"
            >
              <X className="w-4 h-4" />
            </button>
          </div>
        </header>

        {/* Scrollable Page Viewport */}
        <main className="relative isolate flex-1 min-h-0" data-solid={!glassEnabled && settings.themePreset !== "Dynamic"}>
          {[...Array.from(pages).filter(([id, data]) => data.home && id !== key).map(([id]) => id), key].map(id => (
            <PageScene key={id} active={id === key}
              loaded={id === key ? (pages.has(dataKey) || hasInstantTrackShell) : pages.has(id)}
              direction={navDirection}
              skeletonKind={
                id !== key ? 'home'
                  : route.kind === 'artist' ? 'artist'
                  : (route.kind === 'artist_albums' || (route.kind === 'search_more' && route.section !== 'tracks')) ? 'albums'
                  : (route.kind === 'playlist' || route.kind === 'album' || route.kind === 'mixed' || route.kind === 'local' || route.kind === 'cloud' || route.kind === 'artist_tracks' || (route.kind === 'search_more' && route.section === 'tracks')) ? 'detail'
                  : 'home'
              }
              scrollRef={scrollRef}
              memory={pages.get(id)?.home ? undefined : scrollMemory.current} pageId={id}
              error={id === key && failed?.key === dataKey ? failed.message : undefined} retry={() => setRetry(n => n + 1)}>
              {id === key && (page || hasInstantTrackShell) && <>
                {discoverData && <div className="discover-home mx-auto max-w-[1320px] pb-[116px] pl-2 space-y-6">
                  <div className="mb-4">
                        <h1 className="page-title">
                          {getGreeting()}
                          {curNickname ? `，${curNickname}` : ''}
                        </h1>
                        <p className="text-[12px] text-[var(--text-secondary)] mt-0.5">
                          {getDateLabel()} · {activeSource === 'QQ' ? 'QQ 音乐' : '网易云音乐'}
                        </p>
                      </div>

                      {/* Featured Hero Row */}
                      <section>
                    <div className="flex items-center justify-between mb-2.5">
                      <h2 className="section-title">为你精选</h2>
                      <button onClick={() => navigate({ kind: 'stats' })} className="flex items-center gap-1.5 text-[12px] font-medium px-3 py-1 rounded-full hover:bg-[var(--bg-hover)] cursor-pointer">
                        <BarChart3 size={14} />听歌统计
                      </button>
                    </div>
                    <div className="hero-grid">
                          {/* Liked Music Editorial Poster Card */}
                          {(() => {
                            const likedCover = likedPlaylist?.coverUrl || discoverData?.recommendPlaylists?.[0]?.coverUrl;
                            return (
                              <div
                                onClick={() =>
                                  likedPlaylist
                                    ? navigate({ kind: 'playlist', playlist: likedPlaylist })
                                    : (() => {
                                        setSettingsTab('account');
                                        setSettingsOpen(true);
                                      })()
                                }
                                className="group hero-card hero-card-liked"
                              >
                                {likedCover && (
                                  <img
                                    src={resizeCoverUrl(likedCover, 360)}
                                    alt=""
                                    className="absolute inset-0 w-full h-full object-cover blur-[24px] scale-[1.24] saturate-[1.25] brightness-[0.58] group-hover:brightness-[0.68] transition-all duration-700 ease-out"
                                  />
                                )}
                                <div className="absolute inset-0 bg-[linear-gradient(180deg,rgba(26,11,17,0.22)_0%,rgba(20,10,15,0.44)_48%,rgba(14,9,12,0.88)_100%)]" />
                                <div className="pointer-events-none absolute top-4 right-4 z-10">
                                  {likedPlaylist?.coverUrl ? (
                                    <div className="relative w-[56px] h-[56px] rounded-[11px] rotate-[4deg] group-hover:rotate-[1deg] group-hover:scale-[1.06] transition-transform duration-500 shadow-[0_12px_26px_rgba(0,0,0,0.46)] ring-1 ring-white/20 overflow-visible">
                                      <img
                                        src={resizeCoverUrl(likedPlaylist.coverUrl, 120)}
                                        alt=""
                                        className="w-full h-full rounded-[11px] object-cover"
                                      />
                                      <span className="absolute -bottom-1.5 -right-1.5 w-5 h-5 rounded-full bg-[#FA2D48] text-white shadow-md flex items-center justify-center ring-2 ring-[#1c1016]/85">
                                        <Heart className="w-2.5 h-2.5 fill-current" />
                                      </span>
                                    </div>
                                  ) : (
                                    <div className="w-[52px] h-[52px] rounded-[12px] bg-white/10 backdrop-blur-md ring-1 ring-white/16 flex items-center justify-center">
                                      <Heart className="w-5 h-5 text-[#FA2D48] fill-[#FA2D48]" />
                                    </div>
                                  )}
                                </div>
                                <div className="relative z-10 h-full p-5 flex flex-col justify-between">
                                  <span className="hero-pill tnum">
                                    <Heart className="w-3 h-3 text-[#FA2D48] fill-[#FA2D48]" />
                                    {likedPlaylist && likedPlaylist.trackCount > 0
                                      ? `喜欢 · ${likedPlaylist.trackCount} 首`
                                      : '红心收藏'}
                                  </span>
                                  <div className="flex items-end justify-between gap-3">
                                    <div className="min-w-0">
                                      <div className="text-[22px] font-bold tracking-tight leading-tight">我喜欢的音乐</div>
                                      <div className="text-[12px] text-white/80 truncate mt-1">
                                        {likedPlaylist ? '红心歌单 · 支持心动模式' : '登录账号查看红心收藏'}
                                      </div>
                                    </div>
                                    <div className="hero-play-fab shrink-0">
                                      <Play className="w-4 h-4 fill-current ml-0.5" />
                                    </div>
                                  </div>
                                </div>
                              </div>
                            );
                          })()}

                          {/* Local Cross-Platform Mixed Playlists Card */}
                          {(() => {
                            const totalMixedTracks = mixedPlaylists.reduce((s, m) => s + m.trackCount, 0);
                            const mixedCover = mixedPlaylists.find((m) => m.coverUrl)?.coverUrl;
                            return (
                              <div
                                onClick={() => navigate({ kind: 'mixed', id: mixedPlaylists[0]?.id })}
                                className="group hero-card hero-card-mixed"
                              >
                                {mixedCover && (
                                  <img
                                    src={resizeCoverUrl(mixedCover, 360)}
                                    alt=""
                                    className="absolute inset-0 w-full h-full object-cover blur-[26px] scale-[1.28] saturate-[1.3] brightness-[0.55] group-hover:brightness-[0.65] transition-all duration-700 ease-out"
                                  />
                                )}
                                <div className="absolute inset-0 bg-[linear-gradient(180deg,rgba(14,22,34,0.24)_0%,rgba(12,18,28,0.48)_48%,rgba(10,14,22,0.90)_100%)]" />
                                <div className="pointer-events-none absolute top-4 right-4 z-10 w-[46px] h-[46px] rounded-[12px] bg-white/10 backdrop-blur-md ring-1 ring-white/16 flex items-center justify-center text-white/90">
                                  <Layers className="w-5 h-5" />
                                </div>
                                <div className="relative z-10 h-full p-5 flex flex-col justify-between">
                                  <span className="hero-pill tnum">
                                    <Layers className="w-3 h-3" />
                                    {mixedPlaylists.length > 0
                                      ? `${mixedPlaylists.length} 个歌单 · ${totalMixedTracks} 首`
                                      : '本机跨平台'}
                                  </span>
                                  <div className="flex items-end justify-between gap-3">
                                    <div className="min-w-0">
                                      <div className="text-[20px] font-bold tracking-tight leading-tight">混合歌单</div>
                                      <div className="text-[11.5px] text-white/76 truncate mt-1">
                                        {mixedPlaylists[0]
                                          ? `${mixedPlaylists[0].name} · 自动按来源播放`
                                          : '自由混排网易云、云盘与 QQ 音乐'}
                                      </div>
                                    </div>
                                    <div className="hero-play-fab shrink-0">
                                      <Play className="w-4 h-4 fill-current ml-0.5" />
                                    </div>
                                  </div>
                                </div>
                              </div>
                            );
                          })()}

                          {/* NetEase Cloud Drive Card */}
                          <div
                            onClick={() => navigate({ kind: 'cloud' })}
                            className="group hero-card hero-card-cloud"
                          >
                            <div className="absolute inset-0 bg-[linear-gradient(180deg,rgba(18,20,34,0.28)_0%,rgba(14,16,26,0.52)_48%,rgba(10,12,20,0.92)_100%)]" />
                            <div className="pointer-events-none absolute top-4 right-4 z-10 w-[46px] h-[46px] rounded-[12px] bg-white/10 backdrop-blur-md ring-1 ring-white/16 flex items-center justify-center text-white/90">
                              <Cloud className="w-5 h-5" />
                            </div>
                            <div className="relative z-10 h-full p-5 flex flex-col justify-between">
                              <span className="hero-pill">
                                <Cloud className="w-3 h-3" />
                                {accounts.netease.isLoggedIn ? accounts.netease.nickname : '网易云个人云盘'}
                              </span>
                              <div className="flex items-end justify-between gap-3">
                                <div className="min-w-0">
                                  <div className="text-[20px] font-bold tracking-tight leading-tight">音乐云盘</div>
                                  <div className="text-[11.5px] text-white/76 truncate mt-1">
                                    {accounts.netease.isLoggedIn
                                      ? '浏览、播放、上传与管理个人云盘歌曲'
                                      : '登录网易云账号即可浏览与上传'}
                                  </div>
                                </div>
                                <div className="hero-play-fab shrink-0">
                                  <Play className="w-4 h-4 fill-current ml-0.5" />
                                </div>
                              </div>
                            </div>
                          </div>
                        </div>
                      </section>

                  {discoverData && [
                    { title: '今日为你推荐', items: discoverData.recommendPlaylists },
                    { title: '精选好歌单', items: discoverData.featured ?? [] },
                    { title: '官方排行榜', items: discoverData.charts ?? [] },
                  ].map(({title, items}) => items.length > 0 && (
                        <section key={title}>
                      <div className="flex items-center gap-2 mb-2.5">
                        <h2 className="section-title mr-auto">{title}</h2>
                        {title === '精选好歌单' && (
                          <button className="text-[11.5px] px-2 py-1 rounded-full hover:bg-[var(--bg-hover)] cursor-pointer" disabled={changingBatch} onClick={changeBatch}>换一批</button>
                        )}
                        {[-1, 1].map(dir => (
                          <button key={dir} aria-label={dir < 0 ? '上一组' : '下一组'}
                            className="size-6 rounded-full hover:bg-[var(--bg-hover)] cursor-pointer"
                            onClick={() => homeShelves.current[activeSource + title]?.scrollBy({left: dir * 460, behavior: 'smooth'})}>
                            {dir < 0 ? '‹' : '›'}
                          </button>
                        ))}
                      </div>
                      <div ref={el => { homeShelves.current[activeSource + title] = el; }} className="flex gap-4 overflow-x-auto pb-1 [scrollbar-width:none]">
                        {title === '官方排行榜'
                          ? items.map((pl, idx) => {
                              const tone = CHART_EDITORIAL_PALETTE[idx % CHART_EDITORIAL_PALETTE.length];
                              return (
                                <div
                                  key={`rec-${pl.source}-${pl.id}-${pl.externalId}`}
                                  onClick={() => navigate({ kind: 'playlist', playlist: pl })}
                                  style={{ width: 214, background: tone.bg }}
                                  className="group chart-editorial-card aspect-[16/10] shrink-0 cursor-pointer select-none"
                                >
                                  {/* Crisp bespoke vector editorial motif (avoids garish source banners & duplicate cover text) */}
                                  <svg
                                    viewBox="0 0 220 138"
                                    fill="none"
                                    aria-hidden="true"
                                    className="pointer-events-none absolute inset-0 w-full h-full opacity-[0.22] group-hover:opacity-[0.30] group-hover:scale-[1.04] transition-all duration-500 ease-out"
                                  >
                                    {idx % 3 === 0 ? (
                                      <>
                                        <circle cx="176" cy="36" r="24" stroke="white" strokeWidth="1.6" opacity="0.9" />
                                        <circle cx="176" cy="36" r="46" stroke="white" strokeWidth="1.3" opacity="0.6" />
                                        <circle cx="176" cy="36" r="70" stroke="white" strokeWidth="1.1" opacity="0.35" />
                                        <circle cx="176" cy="36" r="96" stroke="white" strokeWidth="1" opacity="0.18" />
                                      </>
                                    ) : idx % 3 === 1 ? (
                                      <>
                                        <path d="M-10 98 Q 65 44, 140 72 T 236 32" stroke="white" strokeWidth="22" strokeLinecap="round" opacity="0.22" />
                                        <path d="M-10 122 Q 78 68, 154 94 T 236 58" stroke="white" strokeWidth="14" strokeLinecap="round" opacity="0.16" />
                                        <circle cx="188" cy="24" r="44" fill="white" opacity="0.12" />
                                      </>
                                    ) : (
                                      <>
                                        <rect x="128" y="-12" width="38" height="38" rx="9" fill="white" opacity="0.20" />
                                        <rect x="174" y="-12" width="38" height="38" rx="9" fill="white" opacity="0.14" />
                                        <rect x="128" y="34" width="38" height="38" rx="9" fill="white" opacity="0.14" />
                                        <rect x="174" y="34" width="38" height="38" rx="9" fill="white" opacity="0.24" />
                                        <rect x="174" y="80" width="38" height="38" rx="9" fill="white" opacity="0.12" />
                                      </>
                                    )}
                                  </svg>
                                  {/* Subtle editorial top-light & bottom readability scrim */}
                                  <div className="absolute inset-0 bg-[linear-gradient(180deg,rgba(255,255,255,0.10)_0%,rgba(0,0,0,0.00)_44%,rgba(0,0,0,0.28)_100%)]" />
                                  <div className="relative z-10 h-full p-3.5 flex flex-col justify-between">
                                    <div className="flex items-center justify-between gap-2">
                                      <span className="text-[10px] font-bold tracking-[0.08em] uppercase text-white/75">
                                        TOP CHART
                                      </span>
                                      {pl.playCountText && (
                                        <span className="px-2 py-0.5 rounded-full text-[10.5px] tnum font-semibold bg-black/24 text-white/95 backdrop-blur-md inline-flex items-center gap-1">
                                          <HeadphoneGlyph className="w-[10.5px] h-[10.5px] shrink-0 opacity-95" />
                                          <span>{pl.playCountText}</span>
                                        </span>
                                      )}
                                    </div>
                                    <div className="flex items-end justify-between gap-2">
                                      <div className="min-w-0">
                                        <div className="text-[15.5px] font-bold tracking-tight text-white leading-snug line-clamp-2 drop-shadow-[0_1px_2px_rgba(0,0,0,0.22)]">
                                          {pl.name}
                                        </div>
                                      </div>
                                      <div className="w-8 h-8 rounded-full bg-white/22 hover:bg-white/32 backdrop-blur-md border border-white/25 text-white shadow-lg flex items-center justify-center shrink-0 opacity-0 translate-y-1 group-hover:opacity-100 group-hover:translate-y-0 transition-all duration-200">
                                        <Play className="w-3.5 h-3.5 fill-current ml-0.5" />
                                      </div>
                                    </div>
                                  </div>
                                </div>
                              );
                            })
                          : items.map((pl) => (
                              <div
                                key={`rec-${pl.source}-${pl.id}-${pl.externalId}`}
                                onClick={() => navigate({ kind: 'playlist', playlist: pl })}
                                onContextMenu={(e) => {
                                  e.preventDefault();
                                  setDiscoverMenu({
                                    x: Math.min(e.clientX, window.innerWidth - 236),
                                    y: Math.min(e.clientY, window.innerHeight - 280),
                                    playlist: pl,
                                  });
                                }}
                                className="group shelf-card-lift cursor-pointer shrink-0"
                                style={{ width: 174 }}
                              >
                                <div className="aspect-square rounded-[10px] overflow-hidden bg-[var(--bg-surface)] cover-frame">
                                  <img
                                    src={resizeCoverUrl(pl.coverUrl, 360)}
                                    alt=""
                                    loading={title === '今日为你推荐' ? 'eager' : 'lazy'}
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
                              </div>
                            ))}
                      </div>
                        </section>
                  ))}

                      {/* New Songs */}
                      {discoverData && discoverData.newSongs.length > 0 && (
                        <section>
                      <h2 className="section-title mb-2.5">新歌速递</h2>
                          <div className="grid grid-cols-1 md:grid-cols-2 gap-2">
                            {discoverData.newSongs.map((t, idx) => (
                              <div
                                key={`ns-${t.id}-${idx}`}
                                onClick={() => handlePlayTrack(t, discoverData.newSongs, false, 0, '新歌速递')}
                                className="group p-2 rounded-xl flex items-center gap-3 hover:bg-[var(--bg-hover)] transition-colors cursor-pointer"
                              >
                                <img
                                  src={resizeCoverUrl(t.thumbCoverUrl || t.coverUrl, 120)}
                                  alt=""
                                  className="w-11 h-11 cover-thumb object-cover shrink-0 bg-[var(--bg-surface)]"
                                />
                                <div className="min-w-0 flex-1">
                                  <div className="song-title truncate">{t.name}</div>
                                  <div className="song-meta truncate">
                                    <ArtistLinks track={t} onOpenArtist={handleOpenArtistFromTrack} />
                                  </div>
                                </div>
                                <span className="caption text-[var(--text-muted)] tnum pr-1">{t.durationText}</span>
                              </div>
                            ))}
                          </div>
                        </section>
                      )}
                </div>}
                <div className="max-w-[1320px] mx-auto">

                  {/* ── TRACK LIST PAGES (Playlist / Album / Mixed / Cloud / Local) ── */}
                  {displayTrackPage && (
                    <div>
                            {/* Header */}
                            <div className="flex items-end gap-6 mb-7">
                              <div className="w-[192px] h-[192px] rounded-[13px] overflow-hidden shrink-0 bg-[var(--bg-surface)] shadow-xl cover-frame">
                                {displayTrackPage.coverUrl ? (
                                  <img src={resizeCoverUrl(displayTrackPage.coverUrl, 360)} alt="" className="w-full h-full object-cover" />
                                ) : (
                                  <div className="w-full h-full flex items-center justify-center text-[var(--text-muted)]">
                                    {route.kind === 'mixed' ? (
                                      <Layers className="w-12 h-12" />
                                    ) : route.kind === 'cloud' ? (
                                      <Cloud className="w-12 h-12" />
                                    ) : (
                                      <Music2 className="w-12 h-12" />
                                    )}
                                  </div>
                                )}
                              </div>

                              <div className="min-w-0 flex-1 pb-1">
                                <div className="caption font-semibold text-[var(--text-secondary)] mb-1">
                                  {route.kind === 'album'
                                    ? '专辑'
                                    : route.kind === 'cloud'
                                      ? '云盘'
                                      : route.kind === 'mixed'
                                        ? '本机混合歌单'
                                        : route.kind === 'local'
                                          ? '本地曲库'
                                          : '歌单'}
                                </div>
                                <h1 className="page-title truncate">{displayTrackPage.title}</h1>
                                <p className="song-meta tnum mt-1">
                                  {route.kind === 'album' && displayTrackPage.albumArtistName ? (
                                    <>
                                      <span>专辑 · </span>
                                      <ArtistLinks
                                        artistText={displayTrackPage.albumArtistName}
                                        source={displayTrackPage.albumSource || activeSource}
                                        onOpenArtist={handleOpenArtistFromTrack}
                                      />
                                      {displayTrackPage.tracks.length > 0 && ` · ${displayTrackPage.tracks.length} 首`}
                                    </>
                                  ) : (
                                    displayTrackPage.subtitle
                                  )}
                                  {displayTrackPage.tracks.length > 0 && ` · ${formatTotalDuration(displayTrackPage.tracks)}`}
                                </p>
                                {displayTrackPage.description && (
                                  <p className="text-[12px] text-[var(--text-muted)] mt-1.5 line-clamp-2 max-w-[620px]">
                                    {displayTrackPage.description}
                                  </p>
                                )}

                                <div className="mt-4 flex flex-wrap items-center justify-between gap-3">
                                  <div className="flex flex-wrap items-center gap-2">
                                    {!(route.kind === 'cloud' && visibleTrackPage?.cloudRequiresLogin) &&
                                      !(route.kind === 'mixed' && visibleTrackPage && !visibleTrackPage.mixedFound) && (
                                        <>
                                          <button
                                            onClick={() => {
                                              if (filteredVisibleTracks.length > 0)
                                                playListTrack(filteredVisibleTracks[0], filteredVisibleTracks);
                                            }}
                                            disabled={!visibleTrackPage || filteredVisibleTracks.length === 0}
                                            className="px-5 h-9 rounded-full bg-[var(--accent)] hover:opacity-90 disabled:opacity-50 text-white text-[13px] font-semibold flex items-center gap-1.5 shadow cursor-pointer transition-opacity"
                                          >
                                            <Play className="w-4 h-4 fill-current" /> 播放全部
                                          </button>
                                          <button
                                            onClick={() => {
                                              if (filteredVisibleTracks.length > 0) {
                                                const rnd =
                                                  filteredVisibleTracks[Math.floor(Math.random() * filteredVisibleTracks.length)];
                                                send('player.setPlayMode', { mode: 2 });
                                                playListTrack(rnd, filteredVisibleTracks, true);
                                              }
                                            }}
                                            disabled={!visibleTrackPage || filteredVisibleTracks.length === 0}
                                            className="px-3.5 h-9 rounded-full bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] disabled:opacity-50 border border-[var(--border-subtle)] text-[12.5px] font-medium flex items-center gap-1.5 cursor-pointer"
                                          >
                                            <Shuffle className="w-3.5 h-3.5" /> 随机播放
                                          </button>
                                        </>
                                      )}

                                    {displayTrackPage.isLikedPlaylist && (
                                      <button
                                        onClick={() => handleStartHeartbeat(likedPlaylistId)}
                                        className="px-3.5 h-9 rounded-full bg-[var(--accent-soft)] hover:opacity-90 border border-[var(--accent)]/30 text-[var(--accent)] text-[12.5px] font-semibold flex items-center gap-1.5 cursor-pointer"
                                      >
                                        <Activity className="w-3.5 h-3.5" /> 心动模式
                                      </button>
                                    )}

                                    {/* Cloud Drive Actions: Login / Upload / Refresh */}
                                    {route.kind === 'cloud' && visibleTrackPage && (
                                      visibleTrackPage.cloudRequiresLogin ? (
                                        <button
                                          onClick={() => {
                                            setSettingsTab('account');
                                            setSettingsOpen(true);
                                          }}
                                          className="px-5 h-9 rounded-full bg-[var(--accent)] hover:brightness-110 text-white text-[13px] font-semibold flex items-center gap-1.5 cursor-pointer"
                                        >
                                          <Cloud className="w-4 h-4" /> 登录网易云音乐
                                        </button>
                                      ) : (
                                        <>
                                          <button
                                            onClick={() => void handleCloudUploadClick()}
                                            className={`px-3.5 h-9 rounded-full border text-[12.5px] font-medium flex items-center gap-1.5 cursor-pointer transition-colors ${
                                              cloudUpload
                                                ? 'bg-[var(--accent-soft)] border-[var(--accent)]/40 text-[var(--accent)]'
                                                : 'bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border-[var(--border-subtle)]'
                                            }`}
                                          >
                                            <Upload className="w-3.5 h-3.5" />
                                            {cloudUpload ? `取消上传（${cloudUpload.percent}%）` : '上传音乐'}
                                          </button>
                                          <button
                                            onClick={() => {
                                              invalidateCloudPages();
                                              setRetry((n) => n + 1);
                                            }}
                                            className="px-3.5 h-9 rounded-full bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border border-[var(--border-subtle)] text-[12.5px] font-medium flex items-center gap-1.5 cursor-pointer"
                                          >
                                            <RefreshCw className="w-3.5 h-3.5" /> 刷新
                                          </button>
                                        </>
                                      )
                                    )}

                                    {/* Mixed Playlist Actions: New / Switch / Rename / Delete */}
                                    {route.kind === 'mixed' && (
                                      <>
                                        <button
                                          onClick={() => handleCreateMixedWithTracks([])}
                                          className="px-3.5 h-9 rounded-full bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border border-[var(--border-subtle)] text-[12.5px] font-medium flex items-center gap-1.5 cursor-pointer"
                                        >
                                          <Plus className="w-3.5 h-3.5" /> 新建歌单
                                        </button>
                                        {mixedPlaylists.length > 1 && (
                                          <div className="relative" data-app-popover="">
                                            <button
                                              onClick={(e) => {
                                                e.stopPropagation();
                                                setMixSwitchMenuOpen((v) => !v);
                                              }}
                                              className="px-3.5 h-9 rounded-full bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border border-[var(--border-subtle)] text-[12.5px] font-medium flex items-center gap-1 cursor-pointer"
                                            >
                                              切换歌单 <ChevronDown className="w-3.5 h-3.5" />
                                            </button>
                                            {mixSwitchMenuOpen && (
                                              <div
                                                data-app-popover=""
                                                style={{
                                                  background: 'var(--panel-bg, var(--bg-modal))',
                                                  border: '1px solid var(--border-strong)',
                                                  boxShadow: '0 16px 40px rgba(0,0,0,0.42)',
                                                }}
                                                className="popover-enter absolute left-0 top-10 z-40 w-[220px] max-h-[260px] overflow-y-auto rounded-[12px] p-1.5 text-[12.5px] glass-panel"
                                              >
                                                {mixedPlaylists.map((m) => (
                                                  <button
                                                    key={`sw-${m.id}`}
                                                    onClick={() => {
                                                      setMixSwitchMenuOpen(false);
                                                      navigate({ kind: 'mixed', id: m.id });
                                                    }}
                                                    className={`w-full px-2.5 py-1.5 rounded-lg text-left flex items-center justify-between gap-2 cursor-pointer ${
                                                      m.id === visibleTrackPage?.mixedId
                                                        ? 'bg-[var(--accent-soft)] text-[var(--accent)] font-semibold'
                                                        : 'hover:bg-[var(--bg-hover)]'
                                                    }`}
                                                  >
                                                    <span className="truncate">{m.name}</span>
                                                    <span className="text-[11px] opacity-75 tnum shrink-0">{m.trackCount} 首</span>
                                                  </button>
                                                ))}
                                              </div>
                                            )}
                                          </div>
                                        )}
                                        {visibleTrackPage?.mixedFound && visibleTrackPage.mixedId && (() => {
                                          const activeMix = mixedPlaylists.find((m) => m.id === visibleTrackPage.mixedId) ?? {
                                            id: visibleTrackPage.mixedId,
                                            name: visibleTrackPage.title,
                                            trackCount: visibleTrackPage.tracks.length,
                                            neteaseCount: visibleTrackPage.mixedNeteaseCount || 0,
                                            qqCount: visibleTrackPage.mixedQqCount || 0,
                                            localCount: visibleTrackPage.mixedLocalCount || 0,
                                            coverUrl: visibleTrackPage.coverUrl,
                                          };
                                          return (
                                            <>
                                              <button
                                                onClick={() => handleRenameMixedPlaylist(activeMix)}
                                                className="px-3 h-9 rounded-full bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border border-[var(--border-subtle)] text-[12.5px] font-medium flex items-center gap-1.5 cursor-pointer"
                                              >
                                                <Edit3 className="w-3.5 h-3.5" /> 重命名
                                              </button>
                                              <button
                                                onClick={() => handleDeleteMixedPlaylist(activeMix)}
                                                className="px-3 h-9 rounded-full bg-[var(--bg-surface)] hover:bg-[#FA2D48]/15 hover:text-[#FA2D48] border border-[var(--border-subtle)] text-[12.5px] font-medium flex items-center gap-1.5 cursor-pointer transition-colors"
                                              >
                                                <Trash2 className="w-3.5 h-3.5" /> 删除
                                              </button>
                                            </>
                                          );
                                        })()}
                                      </>
                                    )}

                                    {route.kind === 'album' && displayTrackPage.albumSource === 'Netease' && visibleTrackPage && (
                                      <button
                                        onClick={async () => {
                                          const next = !visibleTrackPage.isAlbumCollected;
                                          const res = await rpc<{ ok: boolean; isCollected: boolean }>('album.collect', {
                                            id: visibleTrackPage.albumId,
                                            source: visibleTrackPage.albumSource,
                                            collect: next,
                                          });
                                          if (res.ok) {
                                            setTrackPageData((cur) =>
                                              cur ? { ...cur, isAlbumCollected: res.isCollected } : cur
                                            );
                                            showToast(res.isCollected ? '已收藏该专辑' : '已取消收藏专辑');
                                          }
                                        }}
                                        className="px-3.5 h-9 rounded-full bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border border-[var(--border-subtle)] text-[12.5px] font-medium flex items-center gap-1.5 cursor-pointer"
                                      >
                                        <Heart
                                          className={`w-3.5 h-3.5 ${
                                            visibleTrackPage.isAlbumCollected ? 'fill-[#FA2D48] text-[#FA2D48]' : ''
                                          }`}
                                        />
                                        {visibleTrackPage.isAlbumCollected ? '已收藏专辑' : '收藏专辑'}
                                      </button>
                                    )}
                                    {route.kind === 'local' && (
                                      <button
                                        onClick={handleAddLocalFolder}
                                        className="px-3.5 h-9 rounded-full bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border border-[var(--border-subtle)] text-[12.5px] font-medium flex items-center gap-1.5 cursor-pointer"
                                      >
                                        <FolderPlus className="w-4 h-4" /> 添加文件夹
                                      </button>
                                    )}

                                    {/* Import entire visible track list to Mixed Playlist */}
                                    {route.kind !== 'mixed' && visibleTrackPage && visibleTrackPage.tracks.length > 0 && (
                                      <div className="relative" data-app-popover="">
                                        <button
                                          onClick={(e) => {
                                            e.stopPropagation();
                                            setViewMixMenuOpen((v) => !v);
                                          }}
                                          className="px-3.5 h-9 rounded-full bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border border-[var(--border-subtle)] text-[12.5px] font-medium flex items-center gap-1.5 cursor-pointer"
                                        >
                                          <Layers className="w-3.5 h-3.5" /> 加入混合歌单
                                        </button>
                                        {viewMixMenuOpen && (
                                          <div
                                            data-app-popover=""
                                            style={{
                                              background: 'var(--panel-bg, var(--bg-modal))',
                                              border: '1px solid var(--border-strong)',
                                              boxShadow: '0 16px 40px rgba(0,0,0,0.42)',
                                            }}
                                            className="popover-enter absolute left-0 top-10 z-40 w-[230px] max-h-[260px] overflow-y-auto rounded-[12px] p-1.5 text-[12.5px] glass-panel"
                                          >
                                            <div className="px-2.5 py-1 text-[11px] font-semibold text-[var(--text-muted)]">
                                              将当前列表（{visibleTrackPage.tracks.length} 首）加入
                                            </div>
                                            {mixedPlaylists.map((m) => (
                                              <button
                                                key={`vadd-${m.id}`}
                                                onClick={() => {
                                                  setViewMixMenuOpen(false);
                                                  void handleAddTracksToMixed(
                                                    m.id,
                                                    visibleTrackPage.tracks,
                                                    `《${visibleTrackPage.title}》`
                                                  );
                                                }}
                                                className="w-full px-2.5 py-1.5 rounded-lg text-left hover:bg-[var(--bg-hover)] flex items-center justify-between gap-2 cursor-pointer"
                                              >
                                                <span className="truncate">{m.name}</span>
                                                <span className="text-[11px] text-[var(--text-muted)] tnum shrink-0">
                                                  {m.trackCount}
                                                </span>
                                              </button>
                                            ))}
                                            {mixedPlaylists.length > 0 && (
                                              <div className="my-1 border-t border-[var(--border-subtle)]" />
                                            )}
                                            <button
                                              onClick={() => {
                                                setViewMixMenuOpen(false);
                                                handleCreateMixedWithTracks(
                                                  visibleTrackPage.tracks,
                                                  `《${visibleTrackPage.title}》`
                                                );
                                              }}
                                              className="w-full px-2.5 py-1.5 rounded-lg text-left text-[var(--accent)] font-medium hover:bg-[var(--bg-hover)] flex items-center gap-1.5 cursor-pointer"
                                            >
                                              <Plus className="w-3.5 h-3.5" /> 新建歌单并加入…
                                            </button>
                                          </div>
                                        )}
                                      </div>
                                    )}

                                    {/* Batch select toggle */}
                                    {visibleTrackPage && visibleTrackPage.tracks.length > 0 && (
                                      <button
                                        onClick={() => setBatchMode((v) => !v)}
                                        className={`px-3.5 h-9 rounded-full border text-[12.5px] font-medium flex items-center gap-1.5 cursor-pointer transition-colors ${
                                          batchMode
                                            ? 'bg-[var(--accent-soft)] border-[var(--accent)]/40 text-[var(--accent)]'
                                            : 'bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border-[var(--border-subtle)]'
                                        }`}
                                      >
                                        <CheckSquare className="w-3.5 h-3.5" />
                                        {batchMode ? '退出批量' : '批量选择'}
                                      </button>
                                    )}
                                  </div>

                                  {/* In-playlist instant filter box */}
                                  {visibleTrackPage && visibleTrackPage.tracks.length > 0 && (
                                    <div className="h-9 w-[200px] rounded-full bg-[var(--bg-surface)] border border-[var(--border-subtle)] px-3 flex items-center gap-2">
                                      <Search className="w-3.5 h-3.5 text-[var(--text-muted)] shrink-0" />
                                      <input
                                        value={playlistFilter}
                                        onChange={(e) => setPlaylistFilter(e.target.value)}
                                        placeholder="筛选歌单内歌曲..."
                                        className="w-full bg-transparent outline-none text-[12px] text-[var(--text-primary)] placeholder:text-[var(--text-muted)]"
                                      />
                                      {playlistFilter && (
                                        <button
                                          onClick={() => setPlaylistFilter('')}
                                          className="text-[var(--text-muted)] hover:text-[var(--text-primary)] cursor-pointer"
                                        >
                                          <X className="w-3.5 h-3.5" />
                                        </button>
                                      )}
                                    </div>
                                  )}
                                </div>
                              </div>
                            </div>

                            {visibleTrackPage ? (
                              route.kind === 'cloud' && visibleTrackPage.cloudRequiresLogin ? (
                                <div className="py-16 px-6 rounded-2xl bg-[var(--bg-surface)] border border-[var(--border-subtle)] text-center space-y-3">
                                  <Cloud className="w-10 h-10 mx-auto text-[var(--text-muted)]" />
                                  <div className="text-[15px] font-semibold">登录后查看云盘歌曲</div>
                                  <p className="text-[12.5px] text-[var(--text-secondary)] max-w-[380px] mx-auto">
                                    使用上传歌曲的网易云账号登录，可在这里直接播放原始上传文件、上传新音频或加入混合歌单。
                                  </p>
                                </div>
                              ) : route.kind === 'mixed' && !visibleTrackPage.mixedFound ? (
                                <div className="py-16 px-6 rounded-2xl bg-[var(--bg-surface)] border border-[var(--border-subtle)] text-center space-y-3">
                                  <Layers className="w-10 h-10 mx-auto text-[var(--text-muted)]" />
                                  <div className="text-[15px] font-semibold">还没有混合歌单</div>
                                  <p className="text-[12.5px] text-[var(--text-secondary)] max-w-[400px] mx-auto">
                                    点上方「新建歌单」，或右键任意歌曲与歌单即可把网易云音乐、云盘和 QQ 音乐曲目自由混排。
                                  </p>
                                </div>
                              ) : visibleTrackPage.tracks.length === 0 ? (
                                <div className="py-16 px-6 rounded-2xl bg-[var(--bg-surface)] border border-[var(--border-subtle)] text-center space-y-2">
                                  <Music2 className="w-9 h-9 mx-auto text-[var(--text-muted)] opacity-60" />
                                  <div className="text-[14.5px] font-semibold">
                                    {route.kind === 'mixed'
                                      ? '歌单里还没有歌曲'
                                      : route.kind === 'cloud'
                                        ? '云盘里还没有可显示的歌曲'
                                        : '暂无歌曲'}
                                  </div>
                                  <p className="text-[12.5px] text-[var(--text-secondary)]">
                                    {route.kind === 'mixed'
                                      ? '右键歌曲或点右侧「⋯」，也可以把整张歌单加入这个混合歌单。'
                                      : route.kind === 'cloud'
                                        ? '点上方「上传音乐」上传本地 MP3 / FLAC / M4A，或点「刷新」重试。'
                                        : '当前列表为空。'}
                                  </p>
                                </div>
                              ) : (
                                <>
                                  <TrackTable
                                    tracks={filteredVisibleTracks}
                                    currentTrack={player.track}
                                    isPlaying={player.isPlaying}
                                    isLoading={player.isLoading}
                                    userPlaylists={playlists}
                                    mixedPlaylists={mixedPlaylists}
                                    canRemove={visibleTrackPage.canRemove}
                                    removeLabel={visibleTrackPage.removeLabel}
                                    showSourceBadge={route.kind === 'mixed'}
                                    batchMode={batchMode}
                                    onBatchModeChange={setBatchMode}
                                    onPlay={playListTrack}
                                    onInsertNext={insertNext}
                                    onInsertNextBatch={insertNextBatch}
                                    onToggleLike={handleToggleLike}
                                    onAddToPlaylist={handleAddToPlaylist}
                                    onAddToMixed={(mixId, list) => void handleAddTracksToMixed(mixId, list)}
                                    onCreateMixedWithTracks={handleCreateMixedWithTracks}
                                    onRemoveTrack={handleRemoveTrack}
                                    onBatchRemove={(list) => void handleBatchRemoveTracks(list)}
                                    onOpenArtist={handleOpenArtistFromTrack}
                                    onOpenAlbum={handleOpenAlbumFromTrack}
                                    onOpenLocalFolder={openLocalFolder}
                                  />
                                  {route.kind === 'cloud' && visibleTrackPage.cloudNextOffset != null && (
                                    <div className="-mt-[96px] pb-[112px] flex justify-center">
                                      <button
                                        disabled={loadingMoreCloud}
                                        onClick={() => void handleLoadMoreCloud()}
                                        className="px-5 h-9 rounded-full bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border border-[var(--border-subtle)] text-[12.5px] font-medium cursor-pointer disabled:opacity-50"
                                      >
                                        {loadingMoreCloud ? '正在读取更多歌曲…' : '加载更多云盘歌曲'}
                                      </button>
                                    </div>
                                  )}
                                </>
                              )
                            ) : (
                              <div className="space-y-2 pb-[110px]">
                                {Array.from({ length: 8 }, (_, idx) => (
                                  <div key={`pl-sk-${idx}`} className="h-[52px] rounded-xl bg-[var(--bg-surface)]/75 animate-pulse" />
                                ))}
                              </div>
                            )}

                            {/* Floating Locate Current Playing Track Crosshair Button */}
                              <button
                                onClick={handleLocateCurrentTrack}
                                title="定位到当前正在播放的歌曲"
                                inert={!isCurrentTrackInVisibleList}
                                style={{
                                  opacity: isCurrentTrackInVisibleList ? 1 : 0,
                                  pointerEvents: isCurrentTrackInVisibleList ? 'auto' : 'none',
                                  background: 'var(--panel-bg, var(--bg-modal))',
                                  border: '1px solid var(--border-strong)',
                                  boxShadow: '0 8px 24px rgba(0,0,0,0.36)',
                                }}
                                className="fixed right-7 bottom-[92px] z-30 w-10 h-10 rounded-full flex items-center justify-center text-[var(--text-primary)] hover:text-[var(--accent)] hover:scale-105 active:scale-95 transition-all cursor-pointer glass-surface"
                              >
                                <Crosshair className="w-[18px] h-[18px]" strokeWidth={1.9} />
                              </button>
                    </div>
                  )}

                  {/* ── SEARCH RESULTS ──────────────────────────────────────────── */}
                  {route.kind === 'search' && visibleSearchData && (
                    <SearchView
                      key={key}
                      data={visibleSearchData}
                      activeSource={activeSource}
                      currentTrack={player.track}
                      isPlaying={player.isPlaying}
                      isLoading={player.isLoading}
                      onPlayTrack={(t: TrackItem, q?: TrackItem[], force?: boolean) => {
                        void handlePlayTrack(t, q, !!force, 0, `搜索 · ${visibleSearchData.keyword}`);
                      }}
                      onToggleLike={handleToggleLike}
                      onCollectTrack={(t) => setCollectTrack(t)}
                      onOpenArtist={(ar) =>
                        navigate({
                          kind: 'artist',
                          id: ar.id,
                          externalId: ar.externalId,
                          name: ar.name,
                          source: ar.source,
                        })
                      }
                      onOpenArtistFromTrack={handleOpenArtistFromTrack}
                      onOpenAlbum={(al) => navigate({ kind: 'album', album: al })}
                      onOpenPlaylist={(pl) => navigate({ kind: 'playlist', playlist: pl })}
                      onOpenMore={(section) =>
                        navigate({ kind: 'search_more', keyword: visibleSearchData.keyword, section })
                      }
                    />
                  )}

                  {/* ── SEARCH MORE SUB-PAGE ────────────────────────────────────── */}
                  {route.kind === 'search_more' && visibleSearchData && (
                    <SearchMoreView
                      key={key}
                      data={visibleSearchData}
                      section={route.section}
                      activeSource={activeSource}
                      currentTrack={player.track}
                      isPlaying={player.isPlaying}
                      isLoading={player.isLoading}
                      userPlaylists={playlists}
                      mixedPlaylists={mixedPlaylists}
                      onPlayTrack={(t: TrackItem, q?: TrackItem[], force?: boolean) => {
                        void handlePlayTrack(t, q, !!force, 0, `搜索 · ${visibleSearchData.keyword}`);
                      }}
                      onInsertNext={insertNext}
                      onInsertNextBatch={insertNextBatch}
                      onToggleLike={handleToggleLike}
                      onAddToPlaylist={handleAddToPlaylist}
                      onAddToMixed={(mixId, list) => void handleAddTracksToMixed(mixId, list)}
                      onCreateMixedWithTracks={handleCreateMixedWithTracks}
                      onOpenArtist={(ar) =>
                        navigate({
                          kind: 'artist',
                          id: ar.id,
                          externalId: ar.externalId,
                          name: ar.name,
                          source: ar.source,
                        })
                      }
                      onOpenArtistFromTrack={handleOpenArtistFromTrack}
                      onOpenAlbum={(al) => navigate({ kind: 'album', album: al })}
                      onOpenAlbumFromTrack={handleOpenAlbumFromTrack}
                      onOpenPlaylist={(pl) => navigate({ kind: 'playlist', playlist: pl })}
                      onBackToSearch={() => {
                        const prev = history[history.length - 2];
                        if (prev && prev.kind === 'search' && prev.keyword === route.keyword) {
                          goBack();
                        } else {
                          navigate({ kind: 'search', keyword: route.keyword });
                        }
                      }}
                    />
                  )}

                  {/* ── ARTIST DETAIL ───────────────────────────────────────────── */}
                  {route.kind === 'artist' && visibleArtistData && (
                    <ArtistView
                      key={key}
                      artist={visibleArtistData}
                      isDark={settings.isDark}
                      currentTrack={player.track}
                      isPlaying={player.isPlaying}
                      isLoading={player.isLoading}
                      onPlayTrack={(t: TrackItem, q?: TrackItem[]) => {
                        void handlePlayTrack(t, q, false, 0, `艺人热门 · ${visibleArtistData.name}`);
                      }}
                      onToggleLike={handleToggleLike}
                      onCollectTrack={(t) => setCollectTrack(t)}
                      onOpenAlbum={(al) => navigate({ kind: 'album', album: al })}
                      onOpenAllTracks={() =>
                        navigate({
                          kind: 'artist_tracks',
                          id: visibleArtistData.id || route.id,
                          externalId: visibleArtistData.externalId || route.externalId,
                          name: visibleArtistData.name || route.name,
                          source: visibleArtistData.source || route.source,
                        })
                      }
                      onOpenAllAlbums={(tab) =>
                        navigate({
                          kind: 'artist_albums',
                          id: visibleArtistData.id || route.id,
                          externalId: visibleArtistData.externalId || route.externalId,
                          name: visibleArtistData.name || route.name,
                          source: visibleArtistData.source || route.source,
                          initialTab: tab,
                        })
                      }
                      onToggleFollow={async () => {
                        const next = !visibleArtistData.isFollowed;
                        const res = await rpc<{ ok: boolean; isFollowed: boolean }>('artist.follow', {
                          id: visibleArtistData.id,
                          externalId: visibleArtistData.externalId,
                          source: visibleArtistData.source,
                          follow: next,
                        });
                        if (res.ok) {
                          patchPage(p => p.artist ? {artist: {...p.artist, isFollowed: res.isFollowed}} : p);
                          showToast(res.isFollowed ? `已关注 ${visibleArtistData.name}` : `已取消关注 ${visibleArtistData.name}`);
                        }
                      }}
                    />
                  )}

                  {/* ── ARTIST ALL TRACKS ───────────────────────────────────────── */}
                  {route.kind === 'artist_tracks' && visibleArtistData && (
                    <ArtistTracksView
                      key={key}
                      artist={visibleArtistData}
                      currentTrack={player.track}
                      isPlaying={player.isPlaying}
                      isLoading={player.isLoading}
                      userPlaylists={playlists}
                      mixedPlaylists={mixedPlaylists}
                      onPlayTrack={(t: TrackItem, q?: TrackItem[], force?: boolean) => {
                        void handlePlayTrack(t, q, !!force, 0, `艺人热门 · ${visibleArtistData.name}`);
                      }}
                      onInsertNext={insertNext}
                      onInsertNextBatch={insertNextBatch}
                      onToggleLike={handleToggleLike}
                      onAddToPlaylist={handleAddToPlaylist}
                      onAddToMixed={(mixId, list) => void handleAddTracksToMixed(mixId, list)}
                      onCreateMixedWithTracks={handleCreateMixedWithTracks}
                      onOpenArtist={handleOpenArtistFromTrack}
                      onOpenAlbumFromTrack={handleOpenAlbumFromTrack}
                      onBackToArtist={() => {
                        const prev = history[history.length - 2];
                        if (prev && prev.kind === 'artist' && dataIdentity(prev) === dataIdentity(route)) {
                          goBack();
                        } else {
                          navigate({
                            kind: 'artist',
                            id: visibleArtistData.id || route.id,
                            externalId: visibleArtistData.externalId || route.externalId,
                            name: visibleArtistData.name || route.name,
                            source: visibleArtistData.source || route.source,
                          });
                        }
                      }}
                    />
                  )}

                  {/* ── ARTIST ALL ALBUMS ───────────────────────────────────────── */}
                  {route.kind === 'artist_albums' && visibleArtistData && (
                    <ArtistAlbumsView
                      key={key}
                      artist={visibleArtistData}
                      initialTab={route.initialTab}
                      onOpenAlbum={(al) => navigate({ kind: 'album', album: al })}
                      onBackToArtist={() => {
                        const prev = history[history.length - 2];
                        if (prev && prev.kind === 'artist' && dataIdentity(prev) === dataIdentity(route)) {
                          goBack();
                        } else {
                          navigate({
                            kind: 'artist',
                            id: visibleArtistData.id || route.id,
                            externalId: visibleArtistData.externalId || route.externalId,
                            name: visibleArtistData.name || route.name,
                            source: visibleArtistData.source || route.source,
                          });
                        }
                      }}
                    />
                  )}

                  {/* ── LISTENING STATS ─────────────────────────────────────────── */}
                  {route.kind === 'stats' && (
                    <div className="pb-[124px] space-y-6">
                      <div>
                        <h1 className="page-title">听歌统计</h1>
                        <p className="text-[12.5px] text-[var(--text-secondary)] mt-0.5">
                          {activeSource === 'QQ' ? 'QQ 音乐' : '网易云音乐'} 官方账号听歌数据
                        </p>
                      </div>

                      {statsData && (
                        <>
                          <div className="grid grid-cols-3 gap-4">
                            {statsData.summaryCards.map((c) => (
                              <div
                                key={c.label}
                                className="p-5 rounded-2xl bg-[var(--bg-surface)] border border-[var(--border-subtle)]"
                              >
                                <div className="text-[12px] text-[var(--text-secondary)]">{c.label}</div>
                                <div className="text-[26px] font-bold tracking-tight mt-1 tnum">{c.value}</div>
                              </div>
                            ))}
                          </div>

                          {statsData.rank.length > 0 && (
                            <section>
                              <h2 className="section-title mb-3">最常听的歌曲</h2>
                              <div className="space-y-1">
                                {statsData.rank.map((row) => (
                                  <div
                                    key={`${row.rank}-${row.track.id}`}
                                    onClick={() =>
                                      handlePlayTrack(
                                        row.track,
                                        statsData.rank.map((r) => r.track),
                                        false,
                                        0,
                                        '听歌统计 · 最常听'
                                      )
                                    }
                                    className="h-14 px-3 rounded-xl flex items-center gap-3 hover:bg-[var(--bg-hover)] cursor-pointer transition-colors"
                                  >
                                    <span className="w-7 text-center text-[13px] font-bold text-[var(--text-muted)] tnum">
                                      {row.rank}
                                    </span>
                                    <img
                                      src={resizeCoverUrl(row.track.thumbCoverUrl || row.track.coverUrl, 120)}
                                      alt=""
                                      className="w-10 h-10 cover-thumb object-cover bg-[var(--bg-surface)]"
                                    />
                                    <div className="min-w-0 flex-1">
                                      <div className="song-title truncate">{row.track.name}</div>
                                      <div className="song-meta truncate">
                                        <ArtistLinks track={row.track} onOpenArtist={handleOpenArtistFromTrack} />
                                      </div>
                                    </div>
                                    <span className="text-[12px] text-[var(--text-secondary)] tnum">{row.countText}</span>
                                  </div>
                                ))}
                              </div>
                            </section>
                          )}

                          {statsData.friends.length > 0 && (
                            <section>
                              <h2 className="section-title mb-3">好友今日听歌榜</h2>
                              <div className="grid grid-cols-2 gap-2.5">
                                {statsData.friends.map((f) => (
                                  <div
                                    key={f.rank}
                                    className="px-4 py-3 rounded-xl bg-[var(--bg-surface)] border border-[var(--border-subtle)] flex items-center justify-between"
                                  >
                                    <div className="flex items-center gap-3">
                                      <span className="text-[12.5px] font-bold text-[var(--text-muted)] tnum">{f.rank}</span>
                                      <span className="text-[13px] font-medium">{f.nickname}</span>
                                    </div>
                                    <span className="text-[12px] text-[var(--text-secondary)] tnum">{f.durationText}</span>
                                  </div>
                                ))}
                              </div>
                            </section>
                          )}
                        </>
                      )}
                    </div>
                  )}
                </div>
              </>}
            </PageScene>
          ))}
        </main>
      </div>

      {/* Bottom Floating Player Bar + 68px Pure-Black Scrim */}
      <PlayerBar
        player={player}
        glassEnabled={glassEnabled}
        onTogglePlay={() => send('player.togglePlay')}
        onPrev={() => send('player.prev')}
        onNext={() => send('player.next')}
        onSeek={handleSeek}
        onVolumeChange={(v) => send('player.setVolume', { volume: v })}
        onToggleMute={() => send('player.toggleMute')}
        onCyclePlayMode={handleCyclePlayMode}
        onCollect={() => setCollectTrack(player.track)}
        onToggleLike={() => handleToggleLike(player.track)}
        onOpenLyrics={() => setLyricsOpen(true)}
        onOpenArtist={handleOpenArtistFromTrack}
        onOpenQueue={handleOpenQueue}
        onOpenAudioSettings={() => setAudioOpen(true)}
      />

      </div>
      {/* Fullscreen Immersive Lyrics Overlay */}
      <LyricsOverlay
        open={lyricsOpen}
        player={player}
        settings={settings}
        lyrics={lyrics}
        isFullscreen={isFullscreen}
        onClose={() => {
          if (resizingWindow.current) return;
          if (isFullscreen) send('window.setFullscreen', { enable: false });
          setLyricsOpen(false);
        }}
        onTogglePlay={() => send('player.togglePlay')}
        onPrev={() => send('player.prev')}
        onNext={() => send('player.next')}
        onSeek={handleSeek}
        onVolumeChange={(v) => send('player.setVolume', { volume: v })}
        onToggleMute={() => send('player.toggleMute')}
        onCyclePlayMode={handleCyclePlayMode}
        onToggleLike={() => handleToggleLike(player.track)}
        onOpenQueue={handleOpenQueue}
        onOpenAudioSettings={() => setAudioOpen(true)}
        onOpenArtist={(artist) => {
          if (resizingWindow.current) return;
          if (isFullscreen) send('window.setFullscreen', { enable: false });
          setLyricsOpen(false);
          handleOpenArtistFromTrack(artist);
        }}
        onOpenAlbum={(track) => {
          if (resizingWindow.current) return;
          if (isFullscreen) send('window.setFullscreen', { enable: false });
          setLyricsOpen(false);
          handleOpenAlbumFromTrack(track);
        }}
        fsPhase={fsPhase}
        onToggleMaximize={() => {
          if (resizingWindow.current) return;
          if (isFullscreen) resizeLyricsWindow(false);
          else send('window.toggleMaximize');
        }}
        onToggleFullscreen={() => resizeLyricsWindow(!isFullscreen)}
        onUpdateSettings={handleUpdateSettings}
      />

      {/* Queue Drawer */}
      <QueueDrawer
        open={queueOpen}
        queue={queueTracks}
        queueSource={player.queueSource}
        currentTrack={player.track}
        onClose={() => setQueueOpen(false)}
        onPlayTrack={(t) => handlePlayTrack(t)}
        onReorderQueue={async (from, to) => {
          setQueueTracks((prev) => {
            if (from < 0 || to < 0 || from >= prev.length || to >= prev.length || from === to) return prev;
            const next = [...prev];
            const [item] = next.splice(from, 1);
            next.splice(to, 0, item);
            return next;
          });
          try {
            const res = await rpc<{ ok: boolean; queue?: TrackItem[] }>('player.reorderQueue', { from, to });
            if (res.queue) setQueueTracks(res.queue);
          } catch {}
        }}
        onRemoveTrack={async (t) => {
          try {
            const res = await rpc<{ ok: boolean; queue?: TrackItem[] }>('player.removeFromQueue', { track: t });
            if (res.queue) setQueueTracks(res.queue);
          } catch {}
        }}
        onClearQueue={async () => {
          try {
            await rpc('player.clearQueue');
            setQueueTracks([]);
            setLyrics([]);
          } catch {}
        }}
        onOpenArtist={(artist) => {
          if (lyricsOpen) {
            if (resizingWindow.current) return;
            if (isFullscreen) send('window.setFullscreen', { enable: false });
            setLyricsOpen(false);
          }
          handleOpenArtistFromTrack(artist);
        }}
      />

      <SettingsModal
        open={settingsOpen}
        initialTab={settingsTab}
        version={version}
        activeSource={activeSource}
        accounts={accounts}
        settings={settings}
        onClose={() => setSettingsOpen(false)}
        onUpdateSettings={handleUpdateSettings}
        onSwitchSource={handleSwitchSource}
        onSetQualityForSource={setQuality}
        onToast={showToast}
      />
      <AudioCenterModal
        accounts={accounts}
        open={audioOpen}
        track={player.track}
        activeSource={activeSource}
        settings={settings}
        audioStatus={player.audioStatus}
        audioDevices={audioDevices}
        eqPresets={eqPresets}
        eqFrequencies={eqFrequencies}
        onClose={() => setAudioOpen(false)}
        onSetQualityForSource={setQuality}
        onSwitchDevice={async (index, name) => {
          const res = await rpc<{ ok: boolean; devices: AudioDeviceDto[] }>('audio.switchDevice', { index, name });
          if (res.devices) setAudioDevices(res.devices);
        }}
        onRefreshDevices={async () => {
          const devs = await rpc<AudioDeviceDto[]>('audio.getDevices');
          setAudioDevices(devs || []);
        }}
        onSetExclusive={async (enabled) => {
          const res = await rpc<{ ok: boolean; enabled: boolean }>('audio.setExclusive', { enabled });
          setSettings((s) => ({ ...s, exclusiveMode: res.enabled }));
        }}
        onSetEqualizer={async (enabled, preset, bands) => {
          setSettings((s) => ({ ...s, eqEnabled: enabled, eqPreset: preset, eqBands: bands }));
          await rpc('audio.setEqualizer', { enabled, preset, bands });
        }}
        onSetSpatial={async (mode, depth, clarity, loudnessNorm) => {
          setSettings((s) => ({
            ...s,
            spatialMode: mode,
            spatialDepth: depth,
            spatialClarity: clarity,
            loudnessNormEnabled: loudnessNorm,
          }));
          await rpc('audio.setSpatial', { mode, depth, clarity, loudnessNorm });
        }}
      />

      {collecting && (
        <div {...collectModal.props} className="fixed inset-0 z-[55] grid place-items-center bg-black/40" onClick={() => setCollectTrack(null)}>
          <section role="dialog" aria-label="收藏到歌单" className="w-[376px] max-h-[min(480px,85vh)] overflow-y-auto rounded-[22px] glass-panel bg-[var(--panel-bg,var(--bg-modal))] p-5 shadow-2xl space-y-3" onClick={e => e.stopPropagation()}>
            <div className="flex items-center justify-between">
              <div className="min-w-0">
                <h2 className="font-semibold text-[15px]">收藏到歌单</h2>
                <p className="text-[11.5px] text-[var(--text-secondary)] truncate">{collecting.name} · {collecting.artists}</p>
              </div>
              <button onClick={() => setCollectTrack(null)} aria-label="关闭" className="w-7 h-7 rounded-full hover:bg-[var(--bg-hover)] flex items-center justify-center cursor-pointer"><X size={16} /></button>
            </div>

            <div className="space-y-1">
              <div className="text-[11px] font-semibold text-[var(--text-muted)] px-1">本机混合歌单</div>
              {mixedPlaylists.map((mix) => (
                <button
                  key={`col-mix-${mix.id}`}
                  className="w-full text-left text-[13px] px-3 py-2 rounded-lg hover:bg-[var(--bg-hover)] flex items-center justify-between gap-2 cursor-pointer"
                  onClick={() => {
                    const target = collecting;
                    setCollectTrack(null);
                    void handleAddTracksToMixed(mix.id, [target]);
                  }}
                >
                  <span className="truncate">{mix.name}</span>
                  <span className="text-[11px] text-[var(--text-muted)] tnum shrink-0">{mix.trackCount} 首</span>
                </button>
              ))}
              <button
                className="w-full text-left text-[12.5px] font-medium text-[var(--accent)] px-3 py-2 rounded-lg hover:bg-[var(--bg-hover)] flex items-center gap-1.5 cursor-pointer"
                onClick={() => {
                  const target = collecting;
                  setCollectTrack(null);
                  handleCreateMixedWithTracks([target]);
                }}
              >
                <Plus className="w-3.5 h-3.5" /> 新建混合歌单并加入…
              </button>
            </div>

            {collecting.source !== 'Local' && !(collecting.cloudOwnerId && collecting.cloudOwnerId > 0) && (
              <div className="space-y-1 pt-2 border-t border-[var(--border-subtle)]">
                <div className="text-[11px] font-semibold text-[var(--text-muted)] px-1">
                  {collecting.source === 'QQ' ? 'QQ 音乐自建歌单' : '网易云音乐自建歌单'}
                </div>
                {!playlists.some(pl => pl.isMine && pl.source === collecting.source) && (
                  <p className="text-[12px] text-[var(--text-secondary)] px-2 py-1">当前平台暂无可用歌单</p>
                )}
                {playlists.filter(pl => pl.isMine && pl.source === collecting.source).map(pl => (
                  <button
                    key={pl.externalId || pl.id}
                    className="w-full truncate text-left text-[13px] px-3 py-2 rounded-lg hover:bg-[var(--bg-hover)] cursor-pointer"
                    onClick={() => {
                      setCollectTrack(null);
                      void handleAddToPlaylist(pl, collecting);
                    }}
                  >
                    {pl.name}
                  </button>
                ))}
              </div>
            )}
          </section>
        </div>
      )}

      {/* Discover Playlist Right-Click Import Menu */}
      {discoverMenu && (
        <div
          data-app-popover=""
          onClick={(e) => e.stopPropagation()}
          style={{
            left: discoverMenu.x,
            top: discoverMenu.y,
            background: 'var(--panel-bg, var(--bg-modal))',
            border: '1px solid var(--border-strong)',
            boxShadow: '0 18px 44px rgba(0, 0, 0, 0.48)',
          }}
          className="popover-enter fixed z-[56] w-[228px] max-h-[300px] overflow-y-auto rounded-[13px] p-1.5 text-[12.5px] glass-panel"
        >
          <button
            onClick={() => {
              const pl = discoverMenu.playlist;
              setDiscoverMenu(null);
              navigate({ kind: 'playlist', playlist: pl });
            }}
            className="w-full px-2.5 py-1.5 rounded-lg text-left hover:bg-[var(--bg-hover)] cursor-pointer"
          >
            打开歌单
          </button>
          <div className="my-1 border-t border-[var(--border-subtle)]" />
          <div className="px-2.5 py-1 text-[11px] font-semibold text-[var(--text-muted)]">将整张歌单加入混合歌单</div>
          {mixedPlaylists.map((m) => (
            <button
              key={`disc-imp-${m.id}`}
              onClick={() => {
                const pl = discoverMenu.playlist;
                setDiscoverMenu(null);
                handleImportPlaylistsToMixed([pl], m.id);
              }}
              className="w-full px-2.5 py-1.5 rounded-lg text-left hover:bg-[var(--bg-hover)] flex items-center justify-between gap-2 cursor-pointer"
            >
              <span className="truncate">{m.name}</span>
              <span className="text-[10.5px] text-[var(--text-muted)] tnum shrink-0">{m.trackCount}</span>
            </button>
          ))}
          <button
            onClick={() => {
              const pl = discoverMenu.playlist;
              setDiscoverMenu(null);
              handleImportPlaylistsToMixed([pl]);
            }}
            className="w-full px-2.5 py-1.5 rounded-lg text-left text-[var(--accent)] font-medium hover:bg-[var(--bg-hover)] flex items-center gap-1.5 cursor-pointer"
          >
            <Plus className="w-3.5 h-3.5" /> 新建歌单并加入…
          </button>
        </div>
      )}

      <TextPromptModal request={textPrompt} onClose={() => setTextPrompt(null)} />
      <ConfirmModal request={confirmPrompt} onClose={() => setConfirmPrompt(null)} />

      {/* v1.7.0 First-Launch What's New Modal */}
      <WhatsNewModal open={whatsNewOpen} version={version} onClose={handleCloseWhatsNew} />

      {/* First-Launch Sidebar & Playlists Guide Coachmark (shown right after What's New) */}
      {sidebarGuideOpen && !whatsNewOpen && !lyricsOpen && !settingsOpen && !audioOpen && !sidebarOpen && (
        <>
          <div
            aria-hidden="true"
            className="coach-ring pointer-events-none fixed left-[14px] top-[9px] w-[40px] h-[40px] rounded-[12px] border-2 border-[var(--accent)] z-[58]"
          />
          <div
            role="dialog"
            aria-label="侧边栏与歌单新功能指引"
            style={{
              background: 'var(--panel-bg, var(--bg-modal))',
              border: '1px solid var(--border-strong)',
              boxShadow: '0 18px 46px rgba(0, 0, 0, 0.36)',
            }}
            className="popover-enter glass-panel fixed left-[78px] top-[12px] w-[328px] z-[58] rounded-[16px] p-4 text-[var(--text-primary)]"
          >
            {/* Left-pointing caret aligned with top-left PureTune icon (Y=29px) */}
            <span
              aria-hidden="true"
              style={{
                background: 'var(--panel-bg, var(--bg-modal))',
                borderLeft: '1px solid var(--border-strong)',
                borderBottom: '1px solid var(--border-strong)',
              }}
              className="pointer-events-none absolute -left-[6px] top-[13px] w-3 h-3 rotate-45"
            />
            <div className="flex items-start justify-between gap-2">
              <div className="flex items-center gap-2">
                <span className="px-2 py-0.5 rounded-full text-[10.5px] font-semibold bg-[var(--accent-soft)] text-[var(--accent)]">
                  新功能指引
                </span>
                <span className="text-[13.5px] font-bold">侧边栏与歌单快捷入口</span>
              </div>
              <button
                onClick={dismissSidebarGuide}
                aria-label="关闭指引"
                className="w-6 h-6 rounded-md hover:bg-[var(--bg-hover)] flex items-center justify-center text-[var(--text-secondary)] hover:text-[var(--text-primary)] cursor-pointer shrink-0"
              >
                <X className="w-3.5 h-3.5" />
              </button>
            </div>

            <div className="mt-2.5 space-y-2 text-[12.5px] leading-relaxed text-[var(--text-secondary)]">
              <p>
                <span className="font-semibold text-[var(--text-primary)]">1. 点击左上角 PureTune 图标</span>
                ，可展开或收起侧边栏，快速搜索并浏览「创建的歌单」「收藏的歌单」「收藏的专辑」。
              </p>
              <p>
                <span className="font-semibold text-[var(--text-primary)]">2. 极简窄栏模式</span>
                ：侧边栏收起后，仅展示你已展开分组的歌单/专辑封面，未展开分组自动折叠不占地。
              </p>
            </div>

            <div className="mt-3.5 flex items-center justify-end gap-2">
              <button
                onClick={dismissSidebarGuide}
                className="px-3 h-8 rounded-full text-[12px] font-medium text-[var(--text-secondary)] hover:text-[var(--text-primary)] hover:bg-[var(--bg-hover)] transition-colors cursor-pointer"
              >
                知道了
              </button>
              <button
                onClick={() => {
                  dismissSidebarGuide();
                  setSidebarOpen(true);
                }}
                className="px-3.5 h-8 rounded-full bg-[var(--accent)] hover:brightness-110 text-white text-[12px] font-semibold transition cursor-pointer"
              >
                展开侧边栏试试
              </button>
            </div>
          </div>
        </>
      )}

      {/* Floating Toast with smooth enter/exit motion */}
      {toast && (
        <div
          key={toast.id}
          data-leaving={toast.leaving ? 'true' : undefined}
          style={{
            background: 'var(--panel-bg, var(--bg-modal))',
            border: '1px solid var(--border-strong)',
            boxShadow: '0 10px 30px rgba(0,0,0,0.38)',
          }}
          className="toast-pill fixed top-14 left-1/2 z-[60] px-4 py-2 rounded-full text-[12.5px] font-medium glass-surface flex items-center gap-2 pointer-events-none"
        >
          <Sparkles className="w-3.5 h-3.5 text-[var(--accent)]" />
          {toast.msg}
        </div>
      )}
    </div>
  );
}

const HomeAura = React.memo(function HomeAura({top, bottom}: {top: string; bottom: string}) {
  const colors = top + '|' + bottom;
  const [base, setBase] = useState(colors);
  const [incoming, setIncoming] = useState('');
  React.useLayoutEffect(() => {
    if (!incoming && base !== colors) setIncoming(colors);
  }, [base, incoming, colors]);
  useEffect(() => {
    if (!incoming) return;
    const timer = window.setTimeout(() => { setBase(incoming); setIncoming(''); }, 960);
    return () => clearTimeout(timer);
  }, [incoming]);
  return <>{[base, incoming].filter(Boolean).map(pair => {
    const [a, b] = pair.split('|');
    return <div key={pair} className="home-aura absolute inset-0"
      data-incoming={pair === incoming}
      onAnimationEnd={() => {
        if (pair === incoming) { setBase(pair); setIncoming(''); }
      }}
      style={{'--aura-top': a, '--aura-bottom': b} as React.CSSProperties} />;
  })}</>;
});
