import {useModalPresence} from './useModalPresence';
import {QualityLabel, hasQualityAccess, qualityStyle, ToggleRow, NETEASE_QUALITIES, QQ_QUALITIES} from './SettingControls';
import React, { useEffect, useRef, useState } from 'react';
import {
  X,
  Palette,
  User,
  LogOut,
  QrCode,
  PlayCircle,
  Cpu,
  ExternalLink,
  Trash2,
  FolderOpen,
  Download,
  RefreshCw,
} from 'lucide-react';
import {
  AccountsState,
  AppSettingsDto,
  MusicSource,
  SystemInfoDto,
} from '../types';
import { onEvent, rpc, send } from '../bridge';

interface UpdateCheckResult {
  hasUpdate: boolean;
  currentVersion: string;
  latestVersion: string;
  releaseNotes?: string;
  releasePageUrl: string;
  downloadUrl?: string;
  assetFileName?: string;
  assetSizeBytes?: number;
  canAutoInstall?: boolean;
}

interface UpdateProgressEvent {
  phase: 'downloading' | 'extracting' | 'restarting' | 'cancelled' | 'error';
  percent: number;
  downloadedBytes: number;
  totalBytes: number;
  speedBytesPerSec: number;
  sourceLabel: string;
  message: string;
}

function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 B';
  if (bytes >= 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
  if (bytes >= 1024) return `${(bytes / 1024).toFixed(0)} KB`;
  return `${bytes} B`;
}

export type SettingsTab = 'appearance' | 'playback' | 'system' | 'account';

interface SettingsModalProps {
  open: boolean;
  initialTab: SettingsTab;
  version: string;
  activeSource: MusicSource;
  accounts: AccountsState;
  settings: AppSettingsDto;
  onClose: () => void;
  onUpdateSettings: (patch: Partial<AppSettingsDto>) => void;
  onSwitchSource: (source: 'Netease' | 'QQ') => void;
  onSetQualityForSource: (source: 'Netease' | 'QQ', q: number) => void;
  onToast: (msg: string) => void;
}

const SLEEP_OPTIONS = [
  { choice: 0, label: '关闭' },
  { choice: 1, label: '15 分钟' },
  { choice: 2, label: '30 分钟' },
  { choice: 3, label: '60 分钟' },
  { choice: 4, label: '播完本首' },
];

const FADE_OPTIONS = [
  { ms: 0, label: '关闭' },
  { ms: 400, label: '0.4s' },
  { ms: 650, label: '0.65s' },
  { ms: 1000, label: '1.0s' },
];

export const SettingsModal: React.FC<SettingsModalProps> = ({
  open,
  initialTab,
  version,
  activeSource,
  accounts,
  settings,
  onClose,
  onUpdateSettings,
  onSwitchSource,
  onSetQualityForSource,
  onToast,
}) => {
  const [tab, setTab] = useState<SettingsTab>(initialTab);
  const [sysInfo, setSysInfo] = useState<SystemInfoDto | null>(null);
  const [updateText, setUpdateText] = useState('检查 GitHub 最新版本，支持一键覆盖更新');
  const [checkingUpdate, setCheckingUpdate] = useState(false);
  const [updateInfo, setUpdateInfo] = useState<UpdateCheckResult | null>(null);
  const [updateProgress, setUpdateProgress] = useState<UpdateProgressEvent | null>(null);
  const [recordingHotkey, setRecordingHotkey] = useState<keyof AppSettingsDto | null>(null);
  const [qrImg, setQrImg] = useState<string>('');
  const [qrStatus, setQrStatus] = useState<string>('');
  const [qrTarget, setQrTarget] = useState<'netease' | 'qq' | 'wechat' | null>(null);
  const [cookieInput, setCookieInput] = useState('');
  const [cookieTarget, setCookieTarget] = useState<'netease' | 'qq'>('netease');
  const pollTimerRef = useRef<number | null>(null);

  useEffect(() => {
    setTab(initialTab);
  }, [initialTab, open]);

  useEffect(() => {
    if (!open) return;
    rpc<SystemInfoDto>('system.getInfo').then(setSysInfo).catch(() => {});
  }, [open, tab]);

  useEffect(() => {
    return onEvent<UpdateProgressEvent>('system.updateProgress', (ev) => {
      if (!ev) return;
      setUpdateProgress(ev);
      if (ev.message) setUpdateText(ev.message);
      if (ev.phase === 'error') {
        onToast(ev.message || '自动更新失败');
      } else if (ev.phase === 'cancelled') {
        onToast('已取消更新下载');
      } else if (ev.phase === 'restarting') {
        onToast('更新已就绪，正在自动覆盖并重启...');
      }
    });
  }, [onToast]);

  useEffect(() => {
    if (!open && pollTimerRef.current) {
      clearInterval(pollTimerRef.current);
      pollTimerRef.current = null;
      setQrImg('');
      setQrStatus('');
      setQrTarget(null);
    }
    if (!open) setRecordingHotkey(null);
  }, [open]);

  // Interactive global hotkey recorder
  useEffect(() => {
    if (!recordingHotkey) return;
    const onKeyDown = (e: KeyboardEvent) => {
      e.preventDefault();
      e.stopPropagation();
      if (e.key === 'Escape') {
        setRecordingHotkey(null);
        return;
      }
      if (['Control', 'Shift', 'Alt', 'Meta'].includes(e.key)) return;
      const mods: string[] = [];
      if (e.ctrlKey) mods.push('Ctrl');
      if (e.altKey) mods.push('Alt');
      if (e.shiftKey) mods.push('Shift');
      if (mods.length === 0) {
        onToast('全局快捷键需包含 Ctrl / Alt / Shift 修饰键');
        return;
      }
      let keyName = e.key;
      if (e.code === 'Space') keyName = 'Space';
      else if (keyName === 'ArrowRight') keyName = 'Right';
      else if (keyName === 'ArrowLeft') keyName = 'Left';
      else if (keyName === 'ArrowUp') keyName = 'Up';
      else if (keyName === 'ArrowDown') keyName = 'Down';
      else if (keyName.length === 1) keyName = keyName.toUpperCase();
      const combo = [...mods, keyName].join('+');
      onUpdateSettings({ [recordingHotkey]: combo } as Partial<AppSettingsDto>);
      setRecordingHotkey(null);
      onToast(`已设置快捷键：${combo}`);
    };
    window.addEventListener('keydown', onKeyDown, true);
    return () => window.removeEventListener('keydown', onKeyDown, true);
  }, [recordingHotkey, onUpdateSettings, onToast]);

  const modal = useModalPresence(open ? true : null);
  if (!modal.content) return null;

  const isNoGlass = settings.glassIntensity === 'Off';

  const stopPoll = () => {
    if (pollTimerRef.current) {
      clearInterval(pollTimerRef.current);
      pollTimerRef.current = null;
    }
  };

  const startQr = async (kind: 'netease' | 'qq' | 'wechat') => {
    stopPoll();
    setQrTarget(kind);
    setQrImg('');
    setQrStatus('正在生成二维码...');
    try {
      if (kind === 'netease') {
        const res = await rpc<{ key: string; qrDataUrl: string }>('account.startNeteaseQr');
        setQrImg(res.qrDataUrl);
        setQrStatus('请使用网易云音乐 App 扫码');
        pollTimerRef.current = window.setInterval(async () => {
          try {
            const st = await rpc<{ code: number; message: string; loggedIn: boolean }>('account.pollNeteaseQr', {
              key: res.key,
            });
            setQrStatus(st.message);
            if (st.loggedIn || st.code === 800) {
              stopPoll();
              if (st.loggedIn) onToast('网易云音乐登录成功');
            }
          } catch {}
        }, 2000);
      } else {
        const isWechat = kind === 'wechat';
        const res = await rpc<{ qrDataUrl: string }>('account.startQqQr', { wechat: isWechat });
        setQrImg(res.qrDataUrl);
        setQrStatus(isWechat ? '请使用微信扫码登录 QQ 音乐' : '请使用手机 QQ 扫码登录 QQ 音乐');
        pollTimerRef.current = window.setInterval(async () => {
          try {
            const st = await rpc<{ status: string; message: string; loggedIn: boolean }>('account.pollQqQr', {
              wechat: isWechat,
            });
            setQrStatus(st.message);
            if (st.loggedIn || st.status === 'Expired' || st.status === 'Failed') {
              stopPoll();
              if (st.loggedIn) onToast('QQ 音乐登录成功');
            }
          } catch {}
        }, 2000);
      }
    } catch (err: any) {
      setQrStatus(err?.message || '二维码获取失败');
    }
  };

  const submitCookie = async () => {
    if (!cookieInput.trim()) return;
    try {
      const method = cookieTarget === 'qq' ? 'account.loginQqCookie' : 'account.loginNeteaseCookie';
      const res = await rpc<{ ok: boolean; message: string }>(method, { cookie: cookieInput.trim() });
      onToast(res.message || (res.ok ? '登录成功' : 'Cookie 无效'));
      if (res.ok) setCookieInput('');
    } catch (err: any) {
      onToast(err?.message || 'Cookie 登录失败');
    }
  };

  const doLogout = async (source: 'Netease' | 'QQ') => {
    await rpc('account.logout', { source });
    onToast(`已退出${source === 'QQ' ? ' QQ 音乐' : '网易云音乐'}`);
  };

  const tabTitles: Record<SettingsTab, string> = {
    appearance: '外观材质与歌词视觉',
    playback: '播放控制、睡眠定时与全局快捷键',
    system: '性能、存储缓存与系统集成',
    account: '双平台账号与登录管理',
  };

  return (
    <div {...modal.props}
      onClick={onClose}
      className="fixed inset-0 z-50 bg-black/50 backdrop-blur-sm flex items-center justify-center p-6"
    >
      <div
        onClick={(e) => e.stopPropagation()}
        style={{
          background: 'var(--panel-bg, var(--bg-modal))',
          border: '1px solid var(--border-strong)',
          boxShadow: '0 24px 64px rgba(0, 0, 0, 0.52)',
        }}
        className="glass-panel w-full max-w-[568px] h-[min(700px,calc(100dvh-48px))] rounded-[24px] flex flex-col overflow-hidden"
      >
        <div className="flex items-center justify-between pl-[26px] pr-[22px] pt-[22px] mb-4">
          <div>
            <h2 className="text-[20px] font-bold">偏好设置</h2>
            <p className="text-[11.5px] text-[var(--text-secondary)]">PureTune v{version} · {tabTitles[tab]}</p>
          </div>
          <button onClick={onClose} aria-label="关闭设置" className="size-[34px] grid place-items-center rounded-full hover:bg-[var(--bg-hover)] cursor-pointer">
            <X size={14} />
          </button>
        </div>
        <div className="mx-[22px] flex items-center justify-between">
            {[
              { id: 'appearance' as const, label: '外观与歌词', icon: Palette },
              { id: 'playback' as const, label: '播放与快捷键', icon: PlayCircle },
              { id: 'system' as const, label: '系统与存储', icon: Cpu },
              { id: 'account' as const, label: '账号管理', icon: User },
            ].map((item) => {
              const Icon = item.icon;
              const active = tab === item.id;
              return (
                <button
                  key={item.id}
                  onClick={() => setTab(item.id)}
                className={`px-2 py-2 rounded-lg flex items-center gap-1 text-[12px] transition-colors cursor-pointer ${
                    active
                      ? 'bg-[var(--accent-soft)] text-[var(--accent)] font-semibold'
                      : 'text-[var(--text-secondary)] hover:bg-[var(--bg-hover)] hover:text-[var(--text-primary)]'
                  }`}
                >
                  <Icon className="w-4 h-4 shrink-0" />
                  {item.label}
                </button>
              );
            })}
        </div>
        <div className="flex-1 min-h-0 flex flex-col">
          <div key={tab} className="flex-1 overflow-y-auto pl-[26px] pr-[22px] py-4 space-y-5">
            {/* ── TAB 1: APPEARANCE & LYRICS ───────────────────────────── */}
            {tab === 'appearance' && (
              <>
                <section>
                  <div className="text-[12px] font-semibold text-[var(--text-secondary)] mb-2.5">主题配色</div>
                  <div className="grid grid-cols-3 gap-2.5">
                    {[
                  { id: 'RosePaper', name: '雅致红白', preview: '#fff', dot: '#fa2d48', detail: '纯白 · 绯红' },
                  { id: 'Porcelain', name: '极简纯白', preview: '#fff', dot: '#335eea', detail: '纯白 · 克制蓝' },
                  { id: 'WarmSand', name: '暖纸素白', preview: '#faf8f5', dot: '#b86b35', detail: '素白 · 琥珀' },
                  { id: 'Carbon', name: '石墨深灰', preview: '#1c1c1e', dot: '#fa2d48', detail: '深空灰 · 绯红' },
                  { id: 'PureBlack', name: '深碳墨黑', preview: '#121214', dot: '#fa2d48', detail: '微白 · 绯红' },
                  { id: 'Dynamic', name: '流光沉浸', preview: 'linear-gradient(135deg,#4f46e5,#ec4899 55%,#f59e0b)', dot: 'transparent', detail: '随封面取色' },
                    ].map((t) => {
                  const active = (settings.themePreset === 'Obsidian' ? 'PureBlack' : settings.themePreset) === t.id;
                      return (
                        <button
                          key={t.id}
                          onClick={() => onUpdateSettings({ themePreset: t.id })}
                      className={`flex items-center gap-2 px-2.5 py-[9px] rounded-xl border text-left transition-all cursor-pointer ${
                            active
                              ? 'border-[var(--accent)] bg-[var(--accent-soft)]'
                              : 'border-[var(--border-subtle)] bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)]'
                          }`}
                        >
                      <span style={{ background: t.preview }} className="relative size-[22px] rounded-full border border-[var(--border-strong)]">
                        <span className="absolute right-0 bottom-0 size-2.5 rounded-full" style={{background: t.dot}} />
                      </span>
                      <span className="text-[12px] font-semibold">{t.name}
                        <span className="block text-[10px] font-normal text-[var(--text-secondary)]">{t.detail}</span>
                      </span>
                        </button>
                      );
                    })}
                  </div>
                </section>

                <section className="space-y-2.5">
                  <div className="text-[12px] font-semibold text-[var(--text-secondary)]">界面材质</div>
                  <div className="grid grid-cols-2 gap-2.5">
                    {[
                      { id: 'Off', name: '无玻璃（纯色极简）', desc: '纯色背景，轮廓清晰' },
                      { id: 'High', name: '柔光磨砂玻璃', desc: '柔化下方内容，透出封面色彩' },
                    ].map((m) => {
                      const active = (m.id === 'Off') === isNoGlass;
                      return (
                        <button
                          key={m.id}
                          onClick={() => onUpdateSettings({ glassIntensity: m.id })}
                          className={`p-3 rounded-xl border text-left transition-all cursor-pointer ${
                            active
                              ? 'border-[var(--accent)] bg-[var(--accent-soft)]'
                              : 'border-[var(--border-subtle)] bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)]'
                          }`}
                        >
                          <div className="text-[13px] font-semibold">{m.name}</div>
                          <div className="text-[11px] text-[var(--text-secondary)] mt-0.5">{m.desc}</div>
                        </button>
                      );
                    })}
                  </div>

                  <div
                    className={`px-3.5 py-2.5 rounded-xl bg-[var(--bg-surface)] flex items-center justify-between gap-4 ${
                      isNoGlass ? 'opacity-45' : ''
                    }`}
                  >
                    <span className="text-[13px] font-medium">玻璃质感浓度</span>
                    <div className="flex items-center gap-2.5">
                      <input
                        type="range"
                        min={0.2}
                        max={1}
                        step={0.05}
                        disabled={isNoGlass}
                        value={settings.glassOpacity ?? 1}
                        onChange={(e) => onUpdateSettings({ glassOpacity: parseFloat(e.target.value) })}
                        className="w-28 h-1 accent-[var(--accent)] cursor-pointer disabled:cursor-not-allowed"
                      />
                      <span className="text-[11.5px] tnum w-9 text-right text-[var(--text-secondary)]">
                        {Math.round((settings.glassOpacity ?? 1) * 100)}%
                      </span>
                    </div>
                  </div>

                  <ToggleRow
                    label="高透水晶玻璃"
                    desc="减淡雾面底色，让背景更通透"
                    checked={settings.crystalGlassMode}
                    disabled={isNoGlass}
                    onToggle={() => onUpdateSettings({ crystalGlassMode: !settings.crystalGlassMode })}
                  />

                  <ToggleRow
                    label="封面氛围透出主页"
                    desc="将当前播放封面主色柔和透出到主页背景（无玻璃模式下禁用）"
                    checked={settings.coverAmbientOnHome}
                    disabled={isNoGlass}
                    onToggle={() => onUpdateSettings({ coverAmbientOnHome: !settings.coverAmbientOnHome })}
                  />

                  <ToggleRow
                    label="鼠标悬停自动展开侧边栏"
                    desc="悬停左侧导航栏 0.2 秒自动浮出，移开后柔和收回（搜索时不收起、不压暗主画面）"
                    checked={Boolean(settings.hoverExpandSidebar)}
                    onToggle={() => onUpdateSettings({ hoverExpandSidebar: !settings.hoverExpandSidebar })}
                  />
                </section>

                <section className="space-y-2.5">
                  <div className="text-[12px] font-semibold text-[var(--text-secondary)]">沉浸歌词页与桌面歌词</div>
                  <div className="grid grid-cols-2 gap-2.5">
                    {[
                      { id: 'EditorialTone', name: '纯净主色（默认）', desc: '高色度专辑主色 · 1.2s 柔和过渡' },
                      { id: 'CinematicCover', name: '流光氛围', desc: '双层柔焦封面 · 随播放缓慢流动' },
                    ].map((b) => {
                      const active = settings.lyricsBackgroundStyle === b.id;
                      return (
                        <button
                          key={b.id}
                          onClick={() => onUpdateSettings({ lyricsBackgroundStyle: b.id })}
                          className={`p-3 rounded-xl border text-left transition-all cursor-pointer ${
                            active
                              ? 'border-[var(--accent)] bg-[var(--accent-soft)]'
                              : 'border-[var(--border-subtle)] bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)]'
                          }`}
                        >
                          <div className="text-[13px] font-semibold">{b.name}</div>
                          <div className="text-[11px] text-[var(--text-secondary)] mt-0.5">{b.desc}</div>
                        </button>
                      );
                    })}
                  </div>

                  <ToggleRow
                    label="非当前歌词渐进景深模糊"
                    desc="突出当前演唱句，前后句柔和虚化"
                    checked={settings.enableLyricBlur}
                    onToggle={() => onUpdateSettings({ enableLyricBlur: !settings.enableLyricBlur })}
                  />
                  <ToggleRow
                    label="逐词高亮歌词"
                    desc="优先使用毫秒级逐字时间轴，120Hz 平滑扫色"
                    checked={settings.enableWordByWordLyrics}
                    onToggle={() => onUpdateSettings({ enableWordByWordLyrics: !settings.enableWordByWordLyrics })}
                  />
                  <ToggleRow
                    label="歌词页封面呼吸缩放"
                    desc="播放/暂停时封面轻微呼吸缩放，关闭后保持静止"
                    checked={settings.enableCoverRhythm}
                    onToggle={() => onUpdateSettings({ enableCoverRhythm: !settings.enableCoverRhythm })}
                  />
                  <ToggleRow
                    label="歌词页底部旋律律动"
                    desc="歌词页底部随实时音乐频谱起伏的柔焦海浪，关闭后隐藏"
                    checked={settings.enableLyricsVisualizer}
                    onToggle={() => onUpdateSettings({ enableLyricsVisualizer: !settings.enableLyricsVisualizer })}
                  />
                  <ToggleRow
                    label="无操作自动隐藏顶栏与控制"
                    desc="歌词页鼠标静止 3.5 秒后自动隐去顶栏与播放控制模块"
                    checked={settings.autoHideImmersiveControls}
                    onToggle={() => onUpdateSettings({ autoHideImmersiveControls: !settings.autoHideImmersiveControls })}
                  />
                  <ToggleRow
                    label="纯享封面页自动隐藏控制"
                    desc="点击大封面进入纯享模式后，鼠标静止 3.5 秒自动隐藏控制"
                    checked={settings.autoHideOnCoverFocusPage}
                    disabled={!settings.autoHideImmersiveControls}
                    onToggle={() => onUpdateSettings({ autoHideOnCoverFocusPage: !settings.autoHideOnCoverFocusPage })}
                  />
                  <ToggleRow
                    label="显示歌词中文翻译"
                    checked={settings.showLyricsTranslation}
                    onToggle={() => onUpdateSettings({ showLyricsTranslation: !settings.showLyricsTranslation })}
                  />
                  <ToggleRow
                    label="显示日韩罗马音（音译）"
                    checked={settings.showLyricsRomaji}
                    onToggle={() => onUpdateSettings({ showLyricsRomaji: !settings.showLyricsRomaji })}
                  />
                  <ToggleRow
                    label="开启桌面悬浮歌词"
                    checked={settings.desktopLyricsVisible}
                    onToggle={() => onUpdateSettings({ desktopLyricsVisible: !settings.desktopLyricsVisible })}
                  />
                  <ToggleRow
                    label="最小化时自动开启桌面歌词"
                    desc="主窗口最小化且正在播放时自动弹出桌面歌词，还原窗口后自动收起"
                    checked={settings.desktopLyricsOnMinimize}
                    onToggle={() => onUpdateSettings({ desktopLyricsOnMinimize: !settings.desktopLyricsOnMinimize })}
                  />
                  <ToggleRow
                    label="桌面歌词鼠标穿透"
                    desc="开启后鼠标直接穿透桌面歌词点击底层应用或游戏"
                    checked={settings.desktopLyricsClickThrough}
                    onToggle={() => onUpdateSettings({ desktopLyricsClickThrough: !settings.desktopLyricsClickThrough })}
                  />
                  <ToggleRow
                    label="桌面歌词全局置顶"
                    desc="保持桌面歌词悬浮在其他窗口上方"
                    checked={settings.desktopLyricsTopmost}
                    onToggle={() => onUpdateSettings({ desktopLyricsTopmost: !settings.desktopLyricsTopmost })}
                  />
                  <ToggleRow
                    label="桌面歌词页上下渐隐"
                    desc="关闭后歌词页模式将完整清晰显示上下全部歌词"
                    checked={settings.desktopLyricsImmersiveFade}
                    onToggle={() => onUpdateSettings({ desktopLyricsImmersiveFade: !settings.desktopLyricsImmersiveFade })}
                  />
                </section>
              </>
            )}

            {/* ── TAB 2: PLAYBACK, SLEEP TIMER & GLOBAL HOTKEYS ─────────── */}
            {tab === 'playback' && (
              <>
                <section className="space-y-2.5">
                  <div className="flex items-center justify-between">
                    <span className="text-[12px] font-semibold text-[var(--text-secondary)]">睡眠定时</span>
                    <span className="text-[11.5px] text-[var(--accent)] font-medium">
                      {sysInfo?.sleepStatusText || '未开启'}
                    </span>
                  </div>
                  <div className="grid grid-cols-5 gap-1.5 p-1 rounded-xl bg-[var(--bg-surface)]">
                    {SLEEP_OPTIONS.map((opt) => {
                      const active = (sysInfo?.sleepChoice ?? 0) === opt.choice;
                      return (
                        <button
                          key={opt.choice}
                          onClick={async () => {
                            const next = await rpc<SystemInfoDto>('system.setSleepTimer', { choice: opt.choice });
                            setSysInfo(next);
                          }}
                          className={`py-1.5 rounded-lg text-[12px] font-medium cursor-pointer transition-colors ${
                            active
                              ? 'bg-[var(--accent)] text-white'
                              : 'text-[var(--text-secondary)] hover:bg-[var(--bg-hover)] hover:text-[var(--text-primary)]'
                          }`}
                        >
                          {opt.label}
                        </button>
                      );
                    })}
                  </div>
                </section>

                <section className="space-y-2.5">
                  <div className="text-[12px] font-semibold text-[var(--text-secondary)]">暂停柔和淡出</div>
                  <div className="px-3.5 py-2.5 rounded-xl bg-[var(--bg-surface)] flex items-center justify-between gap-3">
                    <div>
                      <div className="text-[13px] font-medium">暂停淡出时长</div>
                      <div className="text-[11px] text-[var(--text-secondary)]">暂停时音量柔和衰减，避免突发截断感</div>
                    </div>
                    <div className="flex gap-1 p-1 rounded-lg bg-[var(--bg-canvas)]">
                      {FADE_OPTIONS.map((opt) => (
                        <button
                          key={opt.ms}
                          onClick={() => onUpdateSettings({ pauseFadeMs: opt.ms })}
                          className={`px-2.5 py-1 rounded-md text-[11.5px] font-medium cursor-pointer ${
                            settings.pauseFadeMs === opt.ms
                              ? 'bg-[var(--accent)] text-white'
                              : 'text-[var(--text-secondary)] hover:text-[var(--text-primary)]'
                          }`}
                        >
                          {opt.label}
                        </button>
                      ))}
                    </div>
                  </div>
                </section>

                <section className="space-y-2.5">
                  <div className="text-[12px] font-semibold text-[var(--text-secondary)]">双平台播放音质（各自独立记忆）</div>
                  <div className="p-3.5 rounded-xl bg-[var(--bg-surface)] space-y-2">
                    <div className="text-[12.5px] font-medium">网易云音乐目标音质</div>
                    <div className="flex flex-wrap gap-1.5">
                      {NETEASE_QUALITIES.map((q) => {
                        const allowed = hasQualityAccess(q, accounts.netease);
                        return (
                          <button
                            key={q.val}
                            disabled={!allowed}
                            title={!allowed ? `需要 ${q.tier} 会员权限` : undefined}
                            onClick={() => onSetQualityForSource('Netease', q.val)}
                            className={`${qualityStyle(q, accounts.netease)} px-2.5 py-1 rounded-lg text-[11.5px] border transition-colors ${
                              settings.neteaseQuality === q.val
                                ? 'border-[var(--accent)] bg-[var(--accent-soft)] text-[var(--accent)] font-semibold'
                                : allowed
                                  ? 'border-[var(--border-subtle)] hover:bg-[var(--bg-hover)]'
                                  : 'border-[var(--border-subtle)]'
                            }`}
                          >
                            <QualityLabel q={q} />
                          </button>
                        );
                      })}
                    </div>
                  </div>

                  <div className="p-3.5 rounded-xl bg-[var(--bg-surface)] space-y-2">
                    <div className="text-[12.5px] font-medium">QQ 音乐目标音质</div>
                    <div className="flex flex-wrap gap-1.5">
                      {QQ_QUALITIES.map((q) => {
                        const allowed = hasQualityAccess(q, accounts.qq);
                        return (
                          <button
                            key={q.val}
                            disabled={!allowed}
                            title={!allowed ? `需要 ${q.tier} 会员权限` : undefined}
                            onClick={() => onSetQualityForSource('QQ', q.val)}
                            className={`${qualityStyle(q, accounts.qq)} px-2.5 py-1 rounded-lg text-[11.5px] border transition-colors ${
                              settings.qqQuality === q.val
                                ? 'border-[#1CC466] bg-[#1CC466]/15 text-[#1CC466] font-semibold'
                                : allowed
                                  ? 'border-[var(--border-subtle)] hover:bg-[var(--bg-hover)]'
                                  : 'border-[var(--border-subtle)]'
                            }`}
                          >
                            <QualityLabel q={q} />
                          </button>
                        );
                      })}
                    </div>
                  </div>

                  <ToggleRow
                    label="按音频设备自动记忆音效"
                    desc="切换耳机/音箱/蓝牙时自动保存并恢复 3D 丽音、响度与 EQ 配置"
                    checked={settings.autoDeviceAudioProfile}
                    onToggle={() => onUpdateSettings({ autoDeviceAudioProfile: !settings.autoDeviceAudioProfile })}
                  />
                  <ToggleRow
                    label="任务栏悬停预览显示歌曲封面"
                    desc="以 1:1 正方形高清专辑封面铺满任务栏预览，底部附带上一首 / 播放暂停 / 下一首控制"
                    checked={settings.taskbarCoverPreview}
                    onToggle={() => onUpdateSettings({ taskbarCoverPreview: !settings.taskbarCoverPreview })}
                  />
                </section>

                <section className="space-y-2.5">
                  <div className="text-[12px] font-semibold text-[var(--text-secondary)]">全局快捷键（游戏 / 后台可用）</div>
                  <ToggleRow
                    label="启用全局系统快捷键"
                    desc="全屏游戏或最小化到托盘时，仍可用组合键切歌与调音量"
                    checked={settings.enableGlobalHotkeys}
                    onToggle={() => onUpdateSettings({ enableGlobalHotkeys: !settings.enableGlobalHotkeys })}
                  />

                  {settings.enableGlobalHotkeys && (
                    <div className="p-3.5 rounded-xl bg-[var(--bg-surface)] space-y-2">
                      {(
                        [
                          { field: 'hotkeyPlayPause', label: '播放 / 暂停' },
                          { field: 'hotkeyNext', label: '下一首' },
                          { field: 'hotkeyPrev', label: '上一首' },
                          { field: 'hotkeyVolUp', label: '音量 +2%' },
                          { field: 'hotkeyVolDown', label: '音量 -2%' },
                        ] as const
                      ).map((hk) => {
                        const isRec = recordingHotkey === hk.field;
                        return (
                          <div key={hk.field} className="flex items-center justify-between">
                            <span className="text-[12.5px] text-[var(--text-secondary)]">{hk.label}</span>
                            <button
                              onClick={() => setRecordingHotkey(isRec ? null : hk.field)}
                              className={`px-3 py-1 rounded-lg text-[11.5px] font-mono border cursor-pointer ${
                                isRec
                                  ? 'border-[var(--accent)] bg-[var(--accent-soft)] text-[var(--accent)]'
                                  : 'border-[var(--border-subtle)] bg-[var(--bg-canvas)] hover:bg-[var(--bg-hover)]'
                              }`}
                            >
                              {isRec ? '请按下组合键 (Esc 取消)...' : String(settings[hk.field] || '')}
                            </button>
                          </div>
                        );
                      })}
                      <div className="pt-1 flex items-center justify-between text-[11px] text-[var(--text-muted)]">
                        <span>点击右侧按键后直接按下新组合键</span>
                        <button
                          onClick={async () => {
                            const dto = await rpc<AppSettingsDto>('settings.resetHotkeys');
                            onUpdateSettings(dto);
                          }}
                          className="text-[var(--text-secondary)] hover:text-[var(--text-primary)] cursor-pointer"
                        >
                          恢复默认
                        </button>
                      </div>
                    </div>
                  )}
                </section>
              </>
            )}

            {/* ── TAB 4: SYSTEM, MEMORY, STORAGE & ABOUT ───────────────── */}
            {tab === 'system' && (
              <>
                <section className="space-y-2.5">
                  <div className="text-[12px] font-semibold text-[var(--text-secondary)]">内存与缓存管理</div>
                  <div className="px-3.5 py-3 rounded-xl bg-[var(--bg-surface)] flex items-center justify-between">
                    <div>
                      <div className="text-[13px] font-medium">
                        宿主进程物理内存：<span className="tnum font-semibold">{sysInfo ? `${sysInfo.memoryMb} MB` : '--'}</span>
                      </div>
                      <div className="text-[11px] text-[var(--text-secondary)] mt-0.5">
                        最小化到托盘 3 秒后会自动休眠 WebView2 渲染进程节省内存
                      </div>
                    </div>
                    <button
                      onClick={async () => setSysInfo(await rpc<SystemInfoDto>('system.freeMemory'))}
                      className="px-3 py-1.5 rounded-lg text-[12px] bg-[var(--bg-hover)] hover:opacity-90 cursor-pointer shrink-0"
                    >
                      立即释放内存
                    </button>
                  </div>

                  <div className="px-3.5 py-3 rounded-xl bg-[var(--bg-surface)] flex items-center justify-between gap-3">
                    <div>
                      <div className="text-[13px] font-medium">
                        本地磁盘与临时缓存：<span className="tnum font-semibold">{sysInfo ? `${sysInfo.diskCacheMb} MB` : '--'}</span>
                      </div>
                      <div className="text-[11px] text-[var(--text-secondary)] mt-0.5">
                        清理封面磁盘缓存与闲置临时音频缓冲（不影响当前播放）
                      </div>
                    </div>
                    <div className="flex items-center gap-1.5 shrink-0">
                      <button
                        onClick={async () => setSysInfo(await rpc<SystemInfoDto>('system.clearCache'))}
                        className="px-2.5 py-1.5 rounded-lg text-[12px] bg-[var(--bg-hover)] flex items-center gap-1 cursor-pointer"
                      >
                        <Trash2 className="w-3.5 h-3.5" /> 清除缓存
                      </button>
                      <button
                        onClick={() => send('system.openDataDir')}
                        className="px-2.5 py-1.5 rounded-lg text-[12px] bg-[var(--bg-hover)] flex items-center gap-1 cursor-pointer"
                      >
                        <FolderOpen className="w-3.5 h-3.5" /> 数据目录
                      </button>
                    </div>
                  </div>

                  <div className="px-3.5 py-3 rounded-xl bg-[var(--bg-surface)] flex items-center justify-between gap-3">
                    <div className="min-w-0">
                      <div className="text-[13px] font-medium">临时缓冲目录（退出自动清理）</div>
                      <div className="text-[11px] text-[var(--text-secondary)] truncate mt-0.5">
                        {sysInfo?.tempCacheDir || '默认：%TEMP%\\CloudLitePlayer'}
                      </div>
                    </div>
                    <div className="flex items-center gap-1.5 shrink-0">
                      <button
                        onClick={async () => setSysInfo(await rpc<SystemInfoDto>('system.changeTempDir'))}
                        className="px-2.5 py-1.5 rounded-lg text-[12px] bg-[var(--bg-hover)] cursor-pointer"
                      >
                        更改目录
                      </button>
                      <button
                        onClick={async () => setSysInfo(await rpc<SystemInfoDto>('system.resetTempDir'))}
                        className="px-2.5 py-1.5 rounded-lg text-[12px] bg-[var(--bg-hover)] cursor-pointer"
                      >
                        恢复默认
                      </button>
                    </div>
                  </div>
                </section>

                <section className="space-y-2.5">
                  <div className="text-[12px] font-semibold text-[var(--text-secondary)]">窗口行为与开机启动</div>
                  <ToggleRow
                    label="关闭窗口时最小化到系统托盘"
                    desc="点击右上角关闭按钮时隐藏至系统托盘继续后台播放；关闭后将直接退出程序"
                    checked={settings.closeToTray ?? true}
                    onToggle={() => onUpdateSettings({ closeToTray: !(settings.closeToTray ?? true) })}
                  />
                  <ToggleRow
                    label="开机自动启动"
                    desc="随 Windows 登录自动启动 PureTune（关闭后立即清除自启注册表项）"
                    checked={sysInfo?.launchAtStartup ?? false}
                    onToggle={async () => {
                      const next = !(sysInfo?.launchAtStartup ?? false);
                      setSysInfo(
                        await rpc<SystemInfoDto>('system.setStartup', {
                          enabled: next,
                          silent: sysInfo?.launchAtStartupSilent ?? false,
                        })
                      );
                    }}
                  />
                  {sysInfo?.launchAtStartup && (
                    <ToggleRow
                      label="静默启动到系统托盘"
                      desc="开机自启时不弹出主窗口，直接驻留右下角系统托盘"
                      checked={sysInfo.launchAtStartupSilent}
                      onToggle={async () =>
                        setSysInfo(
                          await rpc<SystemInfoDto>('system.setStartup', {
                            enabled: true,
                            silent: !sysInfo.launchAtStartupSilent,
                          })
                        )
                      }
                    />
                  )}
                </section>

                <section className="space-y-2.5">
                  <div className="text-[12px] font-semibold text-[var(--text-secondary)]">版本更新与关于</div>
                  <div className="px-3.5 py-3 rounded-xl bg-[var(--bg-surface)] space-y-2.5">
                    <div className="flex items-center justify-between gap-3">
                      <div className="min-w-0">
                        <div className="text-[13px] font-medium flex items-center gap-2">
                          <span>版本更新（当前 v{version}）</span>
                          {updateInfo?.hasUpdate && (
                            <span className="px-1.5 py-0.5 rounded-md text-[10.5px] font-semibold bg-[var(--accent-soft)] text-[var(--accent)]">
                              v{updateInfo.latestVersion}
                            </span>
                          )}
                        </div>
                        <div className="text-[11px] text-[var(--text-secondary)] mt-0.5 truncate">{updateText}</div>
                      </div>
                      <div className="flex items-center gap-2 shrink-0">
                        {updateProgress && (updateProgress.phase === 'downloading' || updateProgress.phase === 'extracting' || updateProgress.phase === 'restarting') ? (
                          updateProgress.phase === 'downloading' && (
                            <button
                              onClick={() => rpc('system.cancelUpdate').catch(() => {})}
                              className="px-3 py-1.5 rounded-lg text-[12px] bg-[var(--bg-hover)] cursor-pointer"
                            >
                              取消下载
                            </button>
                          )
                        ) : (
                          <>
                            {updateInfo?.hasUpdate && updateInfo.canAutoInstall && (
                              <button
                                onClick={async () => {
                                  try {
                                    const res = await rpc<{ ok: boolean; message?: string }>('system.startUpdate', {
                                      downloadUrl: updateInfo.downloadUrl,
                                      assetFileName: updateInfo.assetFileName,
                                      assetSizeBytes: updateInfo.assetSizeBytes || 0,
                                    });
                                    if (!res.ok) {
                                      setUpdateText(res.message || '启动自动更新失败');
                                      onToast(res.message || '启动自动更新失败');
                                    }
                                  } catch (err: any) {
                                    setUpdateText(`启动更新失败：${err?.message || '未知错误'}`);
                                  }
                                }}
                                className="px-3 py-1.5 rounded-lg text-[12px] font-medium bg-[var(--accent)] text-white flex items-center gap-1.5 cursor-pointer hover:brightness-110 transition"
                              >
                                <Download className="w-3.5 h-3.5" /> 一键覆盖更新
                              </button>
                            )}
                            <button
                              disabled={checkingUpdate}
                              onClick={async () => {
                                setCheckingUpdate(true);
                                setUpdateProgress(null);
                                setUpdateText('正在检查 GitHub 最新版本...');
                                try {
                                  const res = await rpc<UpdateCheckResult>('system.checkUpdate');
                                  setUpdateInfo(res);
                                  if (res.hasUpdate) {
                                    const sizeLabel = res.assetSizeBytes ? ` · ${formatBytes(res.assetSizeBytes)}` : '';
                                    setUpdateText(`发现新版本 v${res.latestVersion}${sizeLabel}，支持保留全部数据一键覆盖升级`);
                                    onToast(`发现新版本 v${res.latestVersion}`);
                                  } else {
                                    setUpdateText(`当前已是最新（发布页最新 v${res.latestVersion || version}）`);
                                  }
                                } catch (err: any) {
                                  setUpdateText(`检查失败：${err?.message || '网络异常'}`);
                                } finally {
                                  setCheckingUpdate(false);
                                }
                              }}
                              className="px-3 py-1.5 rounded-lg text-[12px] bg-[var(--bg-hover)] flex items-center gap-1.5 cursor-pointer disabled:opacity-50"
                            >
                              <RefreshCw className={`w-3.5 h-3.5 ${checkingUpdate ? 'animate-spin' : ''}`} />
                              {checkingUpdate ? '检查中...' : '检查更新'}
                            </button>
                          </>
                        )}
                      </div>
                    </div>

                    {updateProgress && (updateProgress.phase === 'downloading' || updateProgress.phase === 'extracting' || updateProgress.phase === 'restarting') && (
                      <div className="space-y-1.5 pt-0.5">
                        <div className="h-1.5 w-full rounded-full bg-[var(--bg-hover)] overflow-hidden">
                          <div
                            className="h-full rounded-full bg-[var(--accent)] transition-[width] duration-150"
                            style={{ width: `${Math.max(4, Math.min(100, updateProgress.percent || 0))}%` }}
                          />
                        </div>
                        <div className="flex items-center justify-between text-[11px] text-[var(--text-secondary)] tnum">
                          <span>
                            {updateProgress.phase === 'downloading'
                              ? `${updateProgress.sourceLabel || '下载中'} · ${formatBytes(updateProgress.downloadedBytes)}${updateProgress.totalBytes > 0 ? ` / ${formatBytes(updateProgress.totalBytes)}` : ''}`
                              : updateProgress.message}
                          </span>
                          <span>
                            {updateProgress.phase === 'downloading' && updateProgress.speedBytesPerSec > 0
                              ? `${formatBytes(updateProgress.speedBytesPerSec)}/s · ${Math.round(updateProgress.percent)}%`
                              : `${Math.round(updateProgress.percent)}%`}
                          </span>
                        </div>
                      </div>
                    )}

                    {updateInfo?.hasUpdate && (
                      <div className="flex items-center justify-between gap-2 pt-1 border-t border-[var(--border-subtle)] text-[11px] text-[var(--text-secondary)]">
                        <span>覆盖安装会自动保留登录态、设置与本地曲库</span>
                        <button
                          onClick={() => send('system.openExternalUrl', { url: updateInfo.releasePageUrl })}
                          className="text-[var(--accent)] hover:underline cursor-pointer shrink-0"
                        >
                          手动打开发布页
                        </button>
                      </div>
                    )}
                  </div>

                  <div className="p-4 rounded-xl bg-[var(--bg-surface)] border border-[var(--border-subtle)] space-y-2">
                    <div className="text-[13px] font-semibold">
                      PureTune v{version} · suma-bot 分支 · BASS 无缝高解析播放
                    </div>
                    <div className="text-[11.5px] text-[var(--text-secondary)]">
                      包含网易云音乐云盘上传/删除、跨平台混合歌单、批量选择与关闭到托盘偏好。
                    </div>
                    <div className="flex flex-wrap items-center gap-2.5 text-[12px]">
                      <button
                        onClick={() => send('system.openExternalUrl', { url: 'https://github.com/suma-bot/PureTune' })}
                        className="px-2.5 py-1 rounded-lg bg-[var(--bg-hover)] flex items-center gap-1.5 cursor-pointer"
                      >
                        <ExternalLink className="w-3.5 h-3.5" /> suma-bot/PureTune（当前分支）
                      </button>
                      <button
                        onClick={() => send('system.openExternalUrl', { url: 'https://github.com/i-han9/PureTune' })}
                        className="px-2.5 py-1 rounded-lg bg-[var(--bg-hover)] flex items-center gap-1.5 cursor-pointer"
                      >
                        <ExternalLink className="w-3.5 h-3.5" /> 原项目 i-han9/PureTune
                      </button>
                    </div>
                  </div>
                </section>
              </>
            )}

            {/* ── TAB 5: ACCOUNTS ──────────────────────────────────────── */}
            {tab === 'account' && (
              <>
                <div className="grid grid-cols-2 gap-3">
                  <div className="p-4 rounded-xl bg-[var(--bg-surface)] border border-[var(--border-subtle)] flex flex-col justify-between gap-3">
                    <div className="flex items-center gap-3">
                      {accounts.netease.avatarUrl ? (
                        <img src={accounts.netease.avatarUrl} alt="" className="w-11 h-11 rounded-full object-cover" />
                      ) : (
                        <div className="w-11 h-11 rounded-full bg-[#FA2D48]/18 text-[#FA2D48] flex items-center justify-center font-bold">
                          网
                        </div>
                      )}
                      <div className="min-w-0">
                        <div className="text-[13.5px] font-bold truncate">
                          {accounts.netease.isLoggedIn ? accounts.netease.nickname : '网易云音乐'}
                        </div>
                        <div className="text-[11px] text-[var(--text-secondary)]">
                          {accounts.netease.isLoggedIn ? accounts.netease.vipLabel || '已登录' : '未登录'}
                        </div>
                      </div>
                    </div>
                    <div className="flex items-center gap-2">
                      <button
                        onClick={() => onSwitchSource('Netease')}
                        className={`flex-1 py-1.5 rounded-lg text-[12px] font-semibold cursor-pointer ${
                          activeSource === 'Netease'
                            ? 'bg-[#FA2D48] text-white'
                            : 'bg-[var(--bg-hover)] text-[var(--text-primary)]'
                        }`}
                      >
                        {activeSource === 'Netease' ? '当前音源' : '切换使用'}
                      </button>
                      <button
                        onClick={() => startQr('netease')}
                        className="px-2.5 py-1.5 rounded-lg text-[12px] bg-[var(--bg-hover)] hover:opacity-90 flex items-center gap-1 cursor-pointer"
                      >
                        <QrCode className="w-3.5 h-3.5" /> 扫码
                      </button>
                      {accounts.netease.isLoggedIn && (
                        <button
                          onClick={() => doLogout('Netease')}
                          title="退出网易云"
                          className="p-1.5 rounded-lg text-[var(--text-secondary)] hover:text-[#FA2D48] hover:bg-[var(--bg-hover)] cursor-pointer"
                        >
                          <LogOut className="w-3.5 h-3.5" />
                        </button>
                      )}
                    </div>
                  </div>

                  <div className="p-4 rounded-xl bg-[var(--bg-surface)] border border-[var(--border-subtle)] flex flex-col justify-between gap-3">
                    <div className="flex items-center gap-3">
                      {accounts.qq.avatarUrl ? (
                        <img src={accounts.qq.avatarUrl} alt="" className="w-11 h-11 rounded-full object-cover" />
                      ) : (
                        <div className="w-11 h-11 rounded-full bg-[#1CC466]/18 text-[#1CC466] flex items-center justify-center font-bold">
                          QQ
                        </div>
                      )}
                      <div className="min-w-0">
                        <div className="text-[13.5px] font-bold truncate">
                          {accounts.qq.isLoggedIn ? accounts.qq.nickname : 'QQ 音乐'}
                        </div>
                        <div className="text-[11px] text-[var(--text-secondary)]">
                          {accounts.qq.isLoggedIn ? accounts.qq.vipLabel || '已登录' : '未登录'}
                        </div>
                      </div>
                    </div>
                    <div className="flex items-center gap-1.5">
                      <button
                        onClick={() => onSwitchSource('QQ')}
                        className={`flex-1 py-1.5 rounded-lg text-[12px] font-semibold cursor-pointer ${
                          activeSource === 'QQ'
                            ? 'bg-[#1CC466] text-white'
                            : 'bg-[var(--bg-hover)] text-[var(--text-primary)]'
                        }`}
                      >
                        {activeSource === 'QQ' ? '当前音源' : '切换使用'}
                      </button>
                      <button
                        onClick={() => startQr('qq')}
                        className="px-2 py-1.5 rounded-lg text-[11.5px] bg-[var(--bg-hover)] cursor-pointer"
                      >
                        QQ码
                      </button>
                      <button
                        onClick={() => startQr('wechat')}
                        className="px-2 py-1.5 rounded-lg text-[11.5px] bg-[var(--bg-hover)] cursor-pointer"
                      >
                        微信码
                      </button>
                      {accounts.qq.isLoggedIn && (
                        <button
                          onClick={() => doLogout('QQ')}
                          title="退出 QQ 音乐"
                          className="p-1.5 rounded-lg text-[var(--text-secondary)] hover:text-[#FA2D48] hover:bg-[var(--bg-hover)] cursor-pointer"
                        >
                          <LogOut className="w-3.5 h-3.5" />
                        </button>
                      )}
                    </div>
                  </div>
                </div>

                {qrTarget && (
                  <div className="p-4 rounded-xl bg-[var(--bg-surface)] border border-[var(--border-subtle)] flex flex-col items-center gap-2.5">
                    {qrImg ? (
                      <img src={qrImg} alt="Login QR" className="w-40 h-40 rounded-xl bg-white p-2" />
                    ) : (
                      <div className="w-40 h-40 rounded-xl bg-[var(--bg-hover)] flex items-center justify-center text-xs text-[var(--text-secondary)]">
                        加载中...
                      </div>
                    )}
                    <div className="text-[12.5px] text-[var(--text-secondary)]">{qrStatus}</div>
                  </div>
                )}

                <div className="p-4 rounded-xl bg-[var(--bg-surface)] border border-[var(--border-subtle)] space-y-2.5">
                  <div className="flex items-center justify-between">
                    <span className="text-[12.5px] font-semibold">备用 Cookie 登录</span>
                    <div className="flex gap-1.5">
                      <button
                        onClick={() => setCookieTarget('netease')}
                        className={`px-2 py-0.5 rounded text-[11px] cursor-pointer ${
                          cookieTarget === 'netease' ? 'bg-[#FA2D48] text-white' : 'bg-[var(--bg-hover)]'
                        }`}
                      >
                        网易云
                      </button>
                      <button
                        onClick={() => setCookieTarget('qq')}
                        className={`px-2 py-0.5 rounded text-[11px] cursor-pointer ${
                          cookieTarget === 'qq' ? 'bg-[#1CC466] text-white' : 'bg-[var(--bg-hover)]'
                        }`}
                      >
                        QQ 音乐
                      </button>
                    </div>
                  </div>
                  <div className="flex gap-2">
                    <input
                      value={cookieInput}
                      onChange={(e) => setCookieInput(e.target.value)}
                      placeholder={cookieTarget === 'qq' ? '粘贴包含 uin 与 qm_keyst 的 Cookie' : '粘贴 MUSIC_U=...'}
                      className="flex-1 h-9 px-3 rounded-lg bg-[var(--bg-canvas)] border border-[var(--border-subtle)] text-[12px] outline-none"
                    />
                    <button
                      onClick={submitCookie}
                      className="px-4 h-9 rounded-lg bg-[var(--accent)] text-white text-[12px] font-semibold cursor-pointer hover:opacity-90"
                    >
                      登录
                    </button>
                  </div>
                </div>
              </>
            )}
          </div>
        </div>
      </div>
    </div>
  );
};
