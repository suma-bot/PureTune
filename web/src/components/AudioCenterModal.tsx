import { useEffect, useRef, useState } from 'react';
import {useModalPresence} from './useModalPresence';
import {QualityLabel, hasQualityAccess, qualityStyle, ToggleRow, NETEASE_QUALITIES, QQ_QUALITIES} from './SettingControls';
import {Check, ChevronDown, RefreshCw, Volume2, X} from 'lucide-react';
import type {AccountsState, AppSettingsDto, AudioDeviceDto, AudioStatusDto, EqPresetDto, MusicSource, TrackItem} from '../types';

interface Props {
  accounts: AccountsState;
  open: boolean;
  track: TrackItem | null;
  activeSource: MusicSource;
  settings: AppSettingsDto;
  audioStatus: AudioStatusDto;
  audioDevices: AudioDeviceDto[];
  eqPresets: EqPresetDto[];
  eqFrequencies: number[];
  onClose: () => void;
  onSwitchDevice: (index: number, name: string) => void;
  onRefreshDevices: () => void;
  onSetExclusive: (enabled: boolean) => void;
  onSetQualityForSource: (source: 'Netease' | 'QQ', q: number) => void;
  onSetEqualizer: (enabled: boolean, preset: string, bands: number[]) => void;
  onSetSpatial: (mode: string, depth: number, clarity: number, loudnessNorm: boolean) => void;
}

export function AudioCenterModal({
  accounts, open, track, activeSource, settings, audioStatus, audioDevices, eqPresets, eqFrequencies,
  onClose, onSwitchDevice, onRefreshDevices, onSetExclusive, onSetQualityForSource, onSetEqualizer, onSetSpatial,
}: Props) {
  const modal = useModalPresence(open ? true : null);
  const [deviceMenuOpen, setDeviceMenuOpen] = useState(false);
  const deviceBoxRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (!open) setDeviceMenuOpen(false);
  }, [open]);

  useEffect(() => {
    if (!deviceMenuOpen) return;
    const onPointerDown = (e: MouseEvent) => {
      if (deviceBoxRef.current && !deviceBoxRef.current.contains(e.target as Node)) {
        setDeviceMenuOpen(false);
      }
    };
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        e.stopPropagation();
        setDeviceMenuOpen(false);
      }
    };
    window.addEventListener('mousedown', onPointerDown);
    window.addEventListener('keydown', onKey, true);
    return () => {
      window.removeEventListener('mousedown', onPointerDown);
      window.removeEventListener('keydown', onKey, true);
    };
  }, [deviceMenuOpen]);

  if (!modal.content) return null;
  const source = track?.source ?? activeSource;
  const quality = source === 'QQ' ? settings.qqQuality : settings.neteaseQuality;
  const currentDevice = audioDevices.find((d) => d.isCurrent) ?? audioDevices[0] ?? null;
  return (
    <div {...modal.props} onClick={onClose} className="fixed inset-0 z-[56] bg-black/50 backdrop-blur-sm flex items-center justify-center p-6">
      <section role="dialog" aria-modal="true" aria-label="音频与音效中心" onClick={e => e.stopPropagation()}
        className="w-full max-w-[568px] max-h-[calc(100dvh-48px)] rounded-[24px] flex flex-col overflow-hidden glass-panel bg-[var(--panel-bg,var(--bg-modal))] border border-[var(--border-strong)] shadow-2xl">
        <header className="flex items-center justify-between pl-[26px] pr-[22px] pt-[22px] pb-3">
          <h2 className="text-[20px] font-bold">音频与音效中心</h2>
          <button onClick={onClose} aria-label="关闭音频与音效中心" className="size-[34px] grid place-items-center rounded-full hover:bg-[var(--bg-hover)] cursor-pointer"><X size={14} /></button>
        </header>
        <div className="overflow-y-auto pl-[26px] pr-[22px] pb-6 space-y-5">
          <div className="p-3.5 rounded-xl bg-[var(--bg-surface)] border border-[var(--border-subtle)] text-[12px]">
            <div className="text-[var(--text-secondary)]">当前音频管线</div>
            <div className="font-semibold text-[var(--accent)] mt-1">{audioStatus.summary}</div>
            {audioStatus.deviceName && (
              <div className="text-[11px] text-[var(--text-muted)] mt-0.5">输出设备：{audioStatus.deviceName}</div>
            )}
          </div>

          <section className="space-y-2.5">
            <div className="flex items-center justify-between">
              <span className="text-[12px] font-semibold text-[var(--text-secondary)]">输出设备与独占模式</span>
              <button
                onClick={onRefreshDevices}
                className="text-[11px] text-[var(--text-secondary)] hover:text-[var(--text-primary)] flex items-center gap-1 cursor-pointer"
              >
                <RefreshCw className="w-3 h-3" /> 刷新设备
              </button>
            </div>
            <div ref={deviceBoxRef} className="relative">
              <button
                type="button"
                aria-expanded={deviceMenuOpen}
                onClick={() => setDeviceMenuOpen((v) => !v)}
                style={{ background: 'var(--bg-surface-strong)' }}
                className="w-full h-9 px-3 rounded-lg border border-[var(--border-subtle)] hover:border-[var(--border-strong)] text-[12.5px] text-[var(--text-primary)] flex items-center justify-between gap-2 transition-colors cursor-pointer"
              >
                <span className="flex items-center gap-2 min-w-0">
                  <Volume2 className="w-3.5 h-3.5 text-[var(--text-secondary)] shrink-0" />
                  <span className="truncate">{currentDevice?.name || '跟随系统默认设备'}</span>
                </span>
                <ChevronDown
                  className={`w-3.5 h-3.5 text-[var(--text-secondary)] shrink-0 transition-transform duration-200 ${
                    deviceMenuOpen ? 'rotate-180' : ''
                  }`}
                />
              </button>

              {deviceMenuOpen && (
                <div
                  style={{
                    background: 'var(--panel-bg, var(--bg-modal))',
                    border: '1px solid var(--border-strong)',
                    boxShadow: '0 16px 36px rgba(0,0,0,0.42)',
                  }}
                  className="popover-enter glass-panel absolute left-0 right-0 top-[calc(100%+6px)] z-30 max-h-[220px] overflow-y-auto rounded-[12px] p-1 space-y-0.5"
                >
                  {audioDevices.map((d) => (
                    <button
                      key={d.index}
                      type="button"
                      onClick={() => {
                        setDeviceMenuOpen(false);
                        onSwitchDevice(d.index, d.name);
                      }}
                      className={`w-full px-2.5 py-2 rounded-lg text-left text-[12.5px] flex items-center justify-between gap-2 transition-colors cursor-pointer ${
                        d.isCurrent
                          ? 'bg-[var(--accent-soft)] text-[var(--accent)] font-medium'
                          : 'text-[var(--text-primary)] hover:bg-[var(--bg-hover)]'
                      }`}
                    >
                      <span className="truncate flex items-center gap-2 min-w-0">
                        <span className="truncate">{d.name}</span>
                        {d.isDefault && (
                          <span className="px-1.5 py-[1px] rounded text-[10px] bg-[var(--bg-surface)] border border-[var(--border-subtle)] text-[var(--text-secondary)] shrink-0">
                            默认
                          </span>
                        )}
                      </span>
                      {d.isCurrent && <Check className="w-3.5 h-3.5 shrink-0" />}
                    </button>
                  ))}
                </div>
              )}
            </div>

            <ToggleRow
              label="WASAPI 独占模式（Bit-Perfect 原码直出）"
              desc="绕过 Windows 系统混音器，自动对齐曲目原生采样率"
              checked={settings.exclusiveMode}
              onToggle={() => onSetExclusive(!settings.exclusiveMode)}
            />
          </section>

          {source !== 'Local' && !track?.cloudSongId && (
            <section className="space-y-2">
              <h3 className="text-[12px] font-semibold text-[var(--text-secondary)]">当前音质</h3>
              <div className="flex flex-wrap gap-1.5">
                {(source === 'QQ' ? QQ_QUALITIES : NETEASE_QUALITIES).map(q => {
                  const account = source === 'QQ' ? accounts.qq : accounts.netease;
                  const allowed = hasQualityAccess(q, account);
                  return (
                    <button
                      key={q.val}
                      disabled={!allowed}
                      title={!allowed ? `需要 ${q.tier} 会员权限` : undefined}
                      onClick={() => onSetQualityForSource(source, q.val)}
                      className={`${qualityStyle(q, account)} rounded-lg border px-2.5 py-1 text-[11.5px] transition-colors ${
                        quality === q.val
                          ? 'border-[var(--accent)] bg-[var(--accent-soft)] text-[var(--accent)]'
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
            </section>
          )}
          <section className="space-y-2.5">
            <div className="text-[12px] font-semibold text-[var(--text-secondary)]">64 位 3D 丽音 & 智能响度平衡</div>
            <div className="flex flex-wrap gap-2">
              {[
                { id: 'Off', label: '关闭直通' },
                { id: 'Wide3D', label: '3D 丽音宽声场' },
                { id: 'Orbit3D', label: '环绕律动' },
                { id: 'Crossfeed', label: '双耳自然声场' },
              ].map((s) => (
                <button
                  key={s.id}
                  onClick={() =>
                    onSetSpatial(s.id, settings.spatialDepth, settings.spatialClarity, settings.loudnessNormEnabled)
                  }
                  className={`px-3 py-1.5 rounded-lg text-[12px] font-medium border cursor-pointer transition-colors ${
                    settings.spatialMode === s.id
                      ? 'border-[var(--accent)] bg-[var(--accent-soft)] text-[var(--accent)]'
                      : 'border-[var(--border-subtle)] bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)]'
                  }`}
                >
                  {s.label}
                </button>
              ))}
            </div>

            {settings.spatialMode !== 'Off' && (
              <div className="p-3.5 rounded-xl bg-[var(--bg-surface)] space-y-2.5">
                <div className="flex items-center justify-between gap-3">
                  <span className="text-[12px] text-[var(--text-secondary)]">声场深度</span>
                  <input
                    type="range"
                    min={0}
                    max={1}
                    step={0.05}
                    value={settings.spatialDepth}
                    onChange={(e) =>
                      onSetSpatial(
                        settings.spatialMode,
                        parseFloat(e.target.value),
                        settings.spatialClarity,
                        settings.loudnessNormEnabled
                      )
                    }
                    className="flex-1 max-w-[220px] h-1 accent-[var(--accent)] cursor-pointer"
                  />
                  <span className="text-[11px] tnum w-9 text-right">{Math.round(settings.spatialDepth * 100)}%</span>
                </div>
                <div className="flex items-center justify-between gap-3">
                  <span className="text-[12px] text-[var(--text-secondary)]">人声清晰度</span>
                  <input
                    type="range"
                    min={0}
                    max={1}
                    step={0.05}
                    value={settings.spatialClarity}
                    onChange={(e) =>
                      onSetSpatial(
                        settings.spatialMode,
                        settings.spatialDepth,
                        parseFloat(e.target.value),
                        settings.loudnessNormEnabled
                      )
                    }
                    className="flex-1 max-w-[220px] h-1 accent-[var(--accent)] cursor-pointer"
                  />
                  <span className="text-[11px] tnum w-9 text-right">{Math.round(settings.spatialClarity * 100)}%</span>
                </div>
              </div>
            )}

            <ToggleRow
              label="智能响度平衡（优先官方 ReplayGain）"
              desc="拉齐不同专辑之间的音量落差，切歌不炸耳"
              checked={settings.loudnessNormEnabled}
              onToggle={() =>
                onSetSpatial(
                  settings.spatialMode,
                  settings.spatialDepth,
                  settings.spatialClarity,
                  !settings.loudnessNormEnabled
                )
              }
            />
          </section>

          <section className="space-y-2.5">
            <div className="flex items-center justify-between">
              <span className="text-[12px] font-semibold text-[var(--text-secondary)]">64 位双精度 10 段均衡器</span>
              <button
                onClick={() => onSetEqualizer(!settings.eqEnabled, settings.eqPreset, settings.eqBands)}
                className={`px-2.5 py-1 rounded-md text-[11px] font-semibold cursor-pointer ${
                  settings.eqEnabled ? 'bg-[var(--accent)] text-white' : 'bg-[var(--bg-surface)] text-[var(--text-secondary)]'
                }`}
              >
                {settings.eqEnabled ? '已开启' : '已关闭'}
              </button>
            </div>

            <div className="flex flex-wrap gap-1.5">
              <button className="px-2 py-1 text-[11px] rounded-lg bg-[var(--bg-hover)] cursor-pointer" onClick={() => onSetEqualizer(settings.eqEnabled, 'Custom', Array(10).fill(0))}>重置</button>
              {eqPresets.map((p) => (
                <button
                  key={p.key}
                  onClick={() => onSetEqualizer(true, p.key, [...p.bands])}
                  className={`px-2.5 py-1 rounded-md text-[11px] border cursor-pointer ${
                    settings.eqEnabled && settings.eqPreset === p.key
                      ? 'border-[var(--accent)] bg-[var(--accent-soft)] text-[var(--accent)] font-semibold'
                      : 'border-[var(--border-subtle)] bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)]'
                  }`}
                >
                  {p.name}
                </button>
              ))}
            </div>

            <div className="grid grid-cols-10 gap-1.5 p-3 rounded-xl bg-[var(--bg-surface)]">
              {settings.eqBands.map((db, idx) => (
                <div key={idx} className="flex flex-col items-center gap-1.5">
                  <span className="text-[9.5px] tnum text-[var(--text-muted)]">
                    {db > 0 ? `+${db.toFixed(0)}` : db.toFixed(0)}
                  </span>
                  <input
                    type="range"
                    min={-12}
                    max={12}
                    step={0.5}
                    value={db}
                    onChange={(e) => {
                      const next = [...settings.eqBands];
                      next[idx] = parseFloat(e.target.value);
                      onSetEqualizer(true, 'Custom', next);
                    }}
                    style={{ writingMode: 'vertical-lr', direction: 'rtl' }}
                    className="h-20 w-4 accent-[var(--accent)] cursor-pointer"
                  />
                  <span className="text-[9.5px] text-[var(--text-secondary)]">
                    {eqFrequencies[idx] >= 1000 ? `${eqFrequencies[idx] / 1000}k` : `${eqFrequencies[idx]}`}
                  </span>
                </div>
              ))}
            </div>
          </section>
        </div>
      </section>
    </div>
  );
}
