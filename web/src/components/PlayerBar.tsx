import {BufferedCover} from './BufferedCover';
import { HeartGlyph } from './HeartGlyph';
import { ArtistLinks } from './ArtistLinks';
import { MarqueeText } from './MarqueeText';
import { resizeCoverUrl } from '../cover';
import { TransportGlyph } from './TransportGlyph';
import React, { useEffect, useRef, useState } from 'react';
import {
  Repeat,
  Repeat1,
  Shuffle,
  Volume2,
  VolumeX,
  ListMusic,
  Activity,
  ChevronUp,
  Music2,
} from 'lucide-react';
import { PlayerStateDto, TrackArtist } from '../types';
import { formatTime, onEvent } from '../bridge';

interface PlayerBarProps {
  player: PlayerStateDto;
  glassEnabled: boolean;
  onTogglePlay: () => void;
  onPrev: () => void;
  onNext: () => void;
  onSeek: (ms: number) => void;
  onVolumeChange: (v: number) => void;
  onToggleMute: () => void;
  onCyclePlayMode: () => void;
  onCollect: () => void;
  onToggleLike: () => void;
  onOpenLyrics: () => void;
  onOpenArtist: (artist: TrackArtist) => void;
  onOpenQueue: () => void;
  onOpenAudioSettings: () => void;
}

export const PlayerBar: React.FC<PlayerBarProps> = ({
  player,
  glassEnabled,
  onTogglePlay,
  onPrev,
  onNext,
  onSeek,
  onVolumeChange,
  onToggleMute,
  onCyclePlayMode,
  onCollect,
  onToggleLike,
  onOpenLyrics,
  onOpenArtist,
  onOpenQueue,
  onOpenAudioSettings,
}) => {
  const progress = useRef<HTMLDivElement>(null);
  const elapsedClock = useRef<HTMLSpanElement>(null);
  const remainingClock = useRef<HTMLSpanElement>(null);
  const lastClock = useRef('');
  const lastFraction = useRef(-1);
  const dragging = useRef(false);
  const [isSeeking, setIsSeeking] = useState(false);
  const [durationMs, setDurationMs] = useState(player.durationMs || 0);
  const [localVol, setLocalVol] = useState<number | null>(null);
  const [isDraggingVol, setIsDraggingVol] = useState(false);
  const [wheelHintActive, setWheelHintActive] = useState(false);
  const wheelHintTimerRef = useRef<number | null>(null);
  const lastVolSendRef = useRef(0);
  const seekHoldRef = useRef<{ targetMs: number; untilPerf: number } | null>(null);

  const paint = React.useCallback((ms: number, duration: number, immediate = false) => {
    const fraction = duration > 0 ? Math.min(1, Math.max(0, ms / duration)) : 0;
    if (progress.current && (immediate || Math.abs(fraction - lastFraction.current) >= .0015 ||
        (fraction !== lastFraction.current && (fraction === 0 || fraction === 1)))) {
      progress.current.style.transform = `translate3d(${(fraction - 1) * 100}%,0,0)`;
      lastFraction.current = fraction;
    }
    const stamp = Math.floor(ms / 1000) + '/' + Math.floor(duration / 1000);
    if (lastClock.current !== stamp) {
      lastClock.current = stamp;
      if (elapsedClock.current) elapsedClock.current.textContent = formatTime(ms);
      if (remainingClock.current) {
        const remMs = Math.max(0, duration - ms);
        remainingClock.current.textContent = duration > 0 ? '-' + formatTime(remMs) : '-00:00';
      }
    }
  }, []);
  const sync = React.useCallback((ms: number, duration: number) => {
    if (dragging.current) return;
    if (duration !== durationMs) setDurationMs(duration);
    const hold = seekHoldRef.current;
    if (hold && performance.now() < hold.untilPerf && Math.abs(ms - hold.targetMs) > 1500) return;
    seekHoldRef.current = null;
    paint(ms, duration);
  }, [durationMs, paint]);
  const syncRef = useRef(sync);
  React.useLayoutEffect(() => { syncRef.current = sync; });
  React.useLayoutEffect(() => {
    seekHoldRef.current = null;
    lastFraction.current = -1;
  }, [player.track?.source, player.track?.id, player.track?.externalId]);
  React.useLayoutEffect(() => {
    syncRef.current(player.positionMs || 0, player.durationMs || 0);
  }, [player.positionMs, player.durationMs, player.track?.source, player.track?.id, player.track?.externalId]);

  useEffect(() => {
    if (!isDraggingVol) setLocalVol(null);
  }, [player.volume, player.isMuted, isDraggingVol]);

  useEffect(() => {
    return onEvent<{ positionMs: number; durationMs: number }>('player.position', (p) => {
      syncRef.current(p.positionMs, p.durationMs);
    });
  }, []);
  const volVal = localVol ?? (player.isMuted ? 0 : player.volume);
  const volPct = Math.min(100, Math.max(0, volVal * 100));

  const commitVolume = (v: number, force = false) => {
    const clamped = Math.min(1, Math.max(0, v));
    setLocalVol(clamped);
    const now = performance.now();
    if (force || now - lastVolSendRef.current >= 24) {
      lastVolSendRef.current = now;
      onVolumeChange(clamped);
    }
  };

  const handleVolumeWheel = (e: React.WheelEvent) => {
    e.preventDefault();
    const step = e.deltaY < 0 ? 0.04 : -0.04;
    const base = localVol ?? (player.isMuted ? 0 : player.volume);
    commitVolume(base + step, true);
    setWheelHintActive(true);
    if (wheelHintTimerRef.current) clearTimeout(wheelHintTimerRef.current);
    wheelHintTimerRef.current = window.setTimeout(() => setWheelHintActive(false), 900);
  };

  const handleVolumeDrag = (e: React.MouseEvent<HTMLDivElement>) => {
    const rect = e.currentTarget.getBoundingClientRect();
    const calc = (clientX: number) => Math.min(1, Math.max(0, (clientX - rect.left) / rect.width));
    setIsDraggingVol(true);
    commitVolume(calc(e.clientX), true);
    const onMove = (ev: MouseEvent) => commitVolume(calc(ev.clientX), false);
    const onUp = (ev: MouseEvent) => {
      commitVolume(calc(ev.clientX), true);
      setIsDraggingVol(false);
      window.removeEventListener('mousemove', onMove);
      window.removeEventListener('mouseup', onUp);
    };
    window.addEventListener('mousemove', onMove);
    window.addEventListener('mouseup', onUp);
  };

  const track = player.track;

  const ModeIcon =
    player.playMode === 1
      ? Repeat1
      : player.playMode === 2
        ? Shuffle
        : player.playMode === 3
          ? Activity
          : Repeat;

  const modeTitle =
    player.playMode === 1
      ? '单曲循环'
      : player.playMode === 2
        ? '随机播放'
        : player.playMode === 3
          ? '心动模式'
          : '顺序循环';

  return (
    <>
      {/* 68px 4-stop top-to-bottom deep-black scrim (aligned to bottom-left avatar & pill) */}
      {!glassEnabled && <div className="fixed bottom-0 left-[68px] right-0 h-[68px] bottom-scrim pointer-events-none z-20" />}

      {/* Floating centered transport pill */}
      <div className="fixed bottom-4 left-[76px] right-[18px] z-30 flex justify-center pointer-events-none">
        <div
          style={{
            background: glassEnabled ? 'var(--bg-pill-glass)' : 'var(--bg-pill)',
            border: '1px solid var(--pill-border)',
            boxShadow: 'var(--pill-shadow)',
          }}
          className={`player-pill pointer-events-auto w-full max-w-[688px] h-[56px] rounded-[28px] px-3 flex items-center gap-2 transition-colors duration-200 ${
            glassEnabled ? 'glass-surface' : ''
          }`}
        >
          {/* Left: Mode + Prev + Play/Pause + Next */}
          <div className="flex items-center gap-0.5 shrink-0">
            <button
              onClick={onCyclePlayMode}
              title={modeTitle}
              className="size-[30px] rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] transition-colors cursor-pointer"
            >
              <ModeIcon className="w-[15px] h-[15px]" strokeWidth={1.9} />
            </button>
            <button
              onClick={onPrev}
              title="上一首"
              className="size-8 rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] text-[var(--text-primary)] transition-transform active:scale-90 cursor-pointer"
            >
              <TransportGlyph kind="prev" />
            </button>
            <button
              onClick={onTogglePlay}
              title={(player.isPlaying || player.isLoading) ? '暂停' : '播放'}
              className="size-9 rounded-full flex items-center justify-center hover:bg-[var(--bg-hover)] text-[var(--text-primary)] transition-transform active:scale-90 cursor-pointer"
            >
              {(player.isPlaying || player.isLoading) ? (
                <TransportGlyph kind="pause" size={17} />
              ) : (
                <TransportGlyph kind="play" size={17} />
              )}
            </button>
            <button
              onClick={onNext}
              title="下一首"
              className="size-8 rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] text-[var(--text-primary)] transition-transform active:scale-90 cursor-pointer"
            >
              <TransportGlyph kind="next" />
            </button>
          </div>

          {/* Center: Seamless Cover + Left-Aligned 2-Line Track Info + Hover Clock + Dotless Capsule Scrubber */}
          <div className="group/track flex-1 min-w-0 flex items-center gap-3">
            <button
              onClick={onOpenLyrics}
              title="打开沉浸歌词页"
              className="group/art relative w-[38px] h-[38px] rounded-[8px] overflow-hidden shrink-0 bg-[var(--bg-surface)] cover-frame cursor-pointer"
            >
              <div className="relative size-full transition-transform duration-300 group-hover/art:scale-105">
                <BufferedCover url={resizeCoverUrl(track?.thumbCoverUrl || track?.coverUrl || '', 120)}
                  fallback={<div className="size-full grid place-items-center text-[var(--text-muted)]"><Music2 className="size-4" /></div>} />
              </div>
              <div className="absolute inset-0 bg-black/45 opacity-0 group-hover/art:opacity-100 transition-opacity flex items-center justify-center text-white">
                <ChevronUp className="w-4 h-4" />
              </div>
            </button>

            <div className="flex-1 min-w-0 flex flex-col justify-center">
              <div
                onClick={onOpenLyrics}
                title={track ? `${track.name} - ${track.artists}` : 'PureTune'}
                className="min-w-0 cursor-pointer group/info select-none"
              >
                <MarqueeText
                  measureKey={`pb-t-${track?.source}-${track?.id}-${track?.name ?? ''}`}
                  active={player.isPlaying}
                  speed={24}
                  center
                  className="text-[13px] font-semibold leading-[1.22] text-[var(--text-primary)] group-hover/info:opacity-85 transition-opacity"
                >
                  {track ? track.name : 'PureTune'}
                </MarqueeText>
                {/* Artist row: centered text with Apple Music hover timestamps flush at left/right corners above the full-width rail */}
                <div className="relative flex items-center mt-[1.5px] leading-none">
                  <span
                    ref={elapsedClock}
                    className={`absolute left-0 text-[10px] leading-none text-[var(--text-muted)] tnum whitespace-nowrap pointer-events-none transition-opacity duration-200 ${
                      isSeeking ? 'opacity-100' : 'opacity-0 group-hover/track:opacity-100'
                    }`}
                  />
                  <div
                    className={`flex-1 min-w-0 transition-[padding] duration-200 ${
                      isSeeking ? 'px-[38px]' : 'px-0 group-hover/track:px-[38px]'
                    }`}
                  >
                    <MarqueeText
                      measureKey={`pb-a-${track?.source}-${track?.id}-${track?.artists ?? ''}`}
                      active={player.isPlaying}
                      speed={24}
                      center
                      className="text-[11.5px] leading-[1.22] text-[var(--text-secondary)]"
                    >
                      {track ? (
                        <ArtistLinks track={track} onOpenArtist={onOpenArtist} />
                      ) : (
                        '选择一首歌曲开始播放'
                      )}
                    </MarqueeText>
                  </div>
                  <span
                    ref={remainingClock}
                    className={`absolute right-0 text-[10px] leading-none text-[var(--text-muted)] tnum whitespace-nowrap pointer-events-none transition-opacity duration-200 ${
                      isSeeking ? 'opacity-100' : 'opacity-0 group-hover/track:opacity-100'
                    }`}
                  />
                </div>
              </div>

              {/* Full-Width Dotless Capsule Progress Bar (100% stationary width — never shrinks or indents on hover) */}
              <div
                className="group/seek relative w-full h-[10px] mt-[2.5px] flex items-center cursor-pointer"
                onMouseDown={(e) => {
                  if (durationMs <= 0) return;
                  const rect = e.currentTarget.getBoundingClientRect();
                  const calc = (clientX: number) =>
                    Math.round(Math.min(1, Math.max(0, (clientX - rect.left) / rect.width)) * durationMs);
                  dragging.current = true;
                  setIsSeeking(true);
                  paint(calc(e.clientX), durationMs, true);
                  const onMove = (ev: MouseEvent) => paint(calc(ev.clientX), durationMs, true);
                  const onUp = (ev: MouseEvent) => {
                    const target = calc(ev.clientX);
                    seekHoldRef.current = { targetMs: target, untilPerf: performance.now() + 950 };
                    dragging.current = false;
                    setIsSeeking(false);
                    paint(target, durationMs, true);
                    onSeek(target);
                    window.removeEventListener('mousemove', onMove);
                    window.removeEventListener('mouseup', onUp);
                  };
                  window.addEventListener('mousemove', onMove);
                  window.addEventListener('mouseup', onUp);
                }}
              >
                <div
                  className={`w-full rounded-full bg-[var(--bg-hover)] overflow-hidden transition-[height] duration-150 ${
                    isSeeking ? 'h-[5px]' : 'h-[3px] group-hover/seek:h-[5px]'
                  }`}
                >
                  <div
                    className="h-full w-full rounded-full bg-[var(--accent)] will-change-transform"
                    ref={progress}
                    style={{ transform: 'translate3d(-100%,0,0)' }}
                  />
                </div>
              </div>
            </div>
          </div>

          {/* Right: Volume + Heart + Quality + Queue */}
          <div className="flex items-center gap-0.5 shrink-0">
            {/* Sleek PureTune  volume bar + live floating tooltip above thumb + mouse wheel */}
            <div
              onWheel={handleVolumeWheel}
              className="flex items-center gap-1 group/vol py-1"
            >
              <button
                onClick={onToggleMute}
                title={player.isMuted ? '取消静音' : '静音'}
                className="w-7 h-7 rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] cursor-pointer"
              >
                {volVal <= 0.001 ? (
                  <VolumeX className="w-[15px] h-[15px]" />
                ) : (
                  <Volume2 className="w-[15px] h-[15px]" />
                )}
              </button>
              <div
                onMouseDown={handleVolumeDrag}
                className="w-[68px] h-5 flex items-center cursor-pointer relative"
              >
                <div className="w-full h-[4px] rounded-full bg-[var(--bg-hover)] relative overflow-hidden">
                  <div
                    className={`h-full rounded-full bg-[var(--accent)] ${
                      isDraggingVol ? '' : 'transition-[width] duration-75 ease-out'
                    }`}
                    style={{ width: `${volPct}%` }}
                  />
                </div>
                {/* Floating percentage badge centered directly above the thumb dot */}
                <span
                  style={{
                    left: `${volPct}%`,
    
    
                  }}
                  className={`absolute -top-[13px] -translate-x-1/2 w-[22px] text-center caption font-semibold tnum text-[var(--text-primary)] pointer-events-none transition-[opacity,transform] duration-150 ${
                    isDraggingVol || wheelHintActive
                      ? 'opacity-100 translate-y-0'
                      : 'opacity-0 translate-y-1 group-hover/vol:opacity-100 group-hover/vol:translate-y-0'
                  }`}
                >
                  {Math.round(volPct)}
                </span>
                <span
                  style={{ left: `${volPct}%` }}
                  className={`absolute -translate-x-1/2 rounded-full bg-[var(--accent)] shadow pointer-events-none ${
                    isDraggingVol
                      ? 'w-3 h-3'
                      : 'w-2.5 h-2.5 group-hover/vol:w-3 group-hover/vol:h-3 transition-[width,height,left] duration-75'
                  }`}
                />
              </div>
            </div>

            <button
              onClick={onToggleLike}
              disabled={!track || track.source === 'Local'}
              title={track?.isLiked ? '取消喜欢' : '喜欢'}
              className="w-7 h-7 rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] transition-transform active:scale-90 cursor-pointer disabled:opacity-35"
            >
              <HeartGlyph
                liked={!!track?.isLiked}
                className={`w-[15px] h-[15px] ${
                  track?.isLiked ? 'fill-[#FA2D48] text-[#FA2D48]' : 'text-[var(--text-secondary)]'
                }`}
              />
            </button>

            <button onClick={onCollect} disabled={!track} title="收藏当前歌曲到歌单或混合歌单"
            className="size-[30px] rounded-full grid place-items-center hover:bg-[var(--bg-hover)] cursor-pointer disabled:opacity-35">
            <svg width="14.5" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round">
              <path d="M4,6.5 H16 M4,12 H12 M4,17.5 H11 M17.5,12 V20 M13.5,16 H21.5" />
            </svg>
          </button>
          <button
              onClick={onOpenAudioSettings}
              title={player.audioStatus.summary}
              className="px-2 py-0.5 rounded-md caption font-semibold bg-[var(--quality-bg)] hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] border border-[var(--quality-border)] cursor-pointer transition-colors inline-flex items-center gap-1"
            >
              <span>{player.qualityBadge}</span>
              {(player.audioStatus.anyDsp || player.audioStatus.isExclusive) && (
                <span className="w-[5px] h-[5px] rounded-full bg-[var(--accent)] shrink-0" />
              )}
            </button>

            <button
              onClick={onOpenQueue}
              title="播放队列"
              className="w-7 h-7 rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] cursor-pointer"
            >
              <ListMusic className="w-[16px] h-[16px]" />
            </button>
          </div>
        </div>
      </div>
    </>
  );
};
