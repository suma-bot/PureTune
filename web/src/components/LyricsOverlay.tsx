import { startTitleDrag } from '../windowEvents';
import {BufferedCover} from './BufferedCover';
import { MarqueeText } from './MarqueeText';
import { resizeCoverUrl } from '../cover';
import { GalleryTransport } from './TransportGlyph';
import React, { useLayoutEffect, useEffect, useMemo, useRef, useState } from 'react';
import {
  ChevronDown,
  Heart,
  ListMusic,
  Volume1,
  Volume2,
  VolumeX,
  Maximize2,
  Minimize2,
  Repeat,
  Repeat1,
  Shuffle,
  Activity,
  Minus,
  Square,
  X,
  Music2,
} from 'lucide-react';
import { AppSettingsDto, LyricLine, LyricWord, PlayerStateDto, TrackArtist, TrackItem } from '../types';
import { formatTime, onEvent, send } from '../bridge';

interface LyricsOverlayProps {
  open: boolean;
  player: PlayerStateDto;
  settings: AppSettingsDto;
  lyrics: LyricLine[];
  isFullscreen: boolean;
  fsPhase?: 'out' | 'in';
  onToggleMaximize: () => void;
  onClose: () => void;
  onTogglePlay: () => void;
  onPrev: () => void;
  onNext: () => void;
  onSeek: (ms: number) => void;
  onVolumeChange: (v: number) => void;
  onToggleMute: () => void;
  onCyclePlayMode: () => void;
  onToggleLike: () => void;
  onOpenQueue: () => void;
  onOpenAudioSettings: () => void;
  onOpenArtist: (artist: TrackArtist) => void;
  onOpenAlbum: (track: TrackItem) => void;
  onToggleFullscreen: () => void;
  onUpdateSettings: (patch: Partial<AppSettingsDto>) => void;
}

interface BreakCue {
  startMs: number;
  endMs: number;
  targetRow: number;
}

function easeUnit(x: number): number {
  const t = Math.min(1, Math.max(0, x));
  return t * t * (3 - 2 * t);
}

function easeOutBack(x: number): number {
  const t = Math.min(1, Math.max(0, x)) - 1;
  const c1 = 1.70158;
  const c3 = c1 + 1;
  return 1 + c3 * t * t * t + c1 * t * t;
}

function buildBreakCues(lyrics: LyricLine[], preparedWords: LyricWord[][]): BreakCue[] {
  const cues: BreakCue[] = [];
  let prevEndMs = 0;
  for (let i = 0; i < lyrics.length; i++) {
    const line = lyrics[i];
    const words = preparedWords[i];
    if (!line.text?.trim() || words.length === 0) continue;
    const startMs = line.timeMs;
    if (startMs - prevEndMs >= 4000) {
      cues.push({ startMs: prevEndMs, endMs: startMs, targetRow: i });
    }
    let lineEnd = startMs;
    for (const w of words) {
      if (w.text.trim()) {
        lineEnd = Math.max(lineEnd, w.startMs + w.durationMs);
      }
    }
    prevEndMs = Math.max(prevEndMs, lineEnd);
  }
  return cues;
}

function buildFallbackWords(line: LyricLine, nextLineTimeMs: number): LyricWord[] {
  if (line.words && line.words.length > 0) return line.words;
  const text = line.text || '';
  if (!text) return [];
  const totalDur = Math.max(
    400,
    line.durationMs > 0
      ? line.durationMs
      : nextLineTimeMs > line.timeMs
        ? Math.min(8000, (nextLineTimeMs - line.timeMs) * 0.92)
        : 3200
  );
  // Split into CJK characters or space-delimited Latin words
  const tokens = text.match(/[\u4e00-\u9fff\u3040-\u30ff\uac00-\ud7af]|[^\s\u4e00-\u9fff\u3040-\u30ff\uac00-\ud7af]+\s*|\s+/g) ?? [text];
  const step = totalDur / Math.max(1, tokens.length);
  return tokens.map((tok, i) => ({
    startMs: Math.round(line.timeMs + i * step),
    durationMs: Math.max(80, Math.round(step)),
    text: tok,
  }));
}

type FrameSink = React.RefObject<((ms: number) => void) | null>;

function WordSweep({words, sink}: {words: LyricWord[]; sink: FrameSink}) {
  const nodes = useRef<(HTMLSpanElement | null)[]>([]);
  useLayoutEffect(() => {
    const states = new Int8Array(words.length).fill(-1);
    const previous = new Float64Array(words.length).fill(-1);
    sink.current = ms => {
      for (let i = 0; i < words.length; i++) {
        const node = nodes.current[i];
        if (!node) continue;
        const word = words[i];
        const fraction = (ms - word.startMs) / Math.max(60, word.durationMs);
        const state = fraction <= 0 ? 0 : fraction >= 1 ? 2 : 1;
        if (state !== states[i]) {
          states[i] = state;
          node.className = state === 0 ? 'lyric-word-pending' : state === 2 ? 'lyric-word-done' : 'lyric-word';
          previous[i] = -1;
          if (state !== 1) node.style.removeProperty('--w-pct');
        }
        if (state === 1 && Math.abs(fraction - previous[i]) >= .02) {
          previous[i] = fraction;
          node.style.setProperty('--w-pct', (fraction * 100).toFixed(1) + '%');
        }
      }
    };
    return () => { sink.current = null; };
  }, [words, sink]);
  return <>{words.map((w, i) => <span key={i} ref={el => { nodes.current[i] = el; }}>{w.text}</span>)}</>;
}

function Interlude({activeBreak, sink}: {activeBreak: BreakCue; sink: FrameSink}) {
  const interludeGroupRef = useRef<HTMLDivElement>(null);
  useLayoutEffect(() => {
    const group = interludeGroupRef.current!;
    sink.current = smoothPosMs => {
        const duration = Math.max(1, activeBreak.endMs - activeBreak.startMs);
        const elapsed = smoothPosMs - activeBreak.startMs;
        const remaining = activeBreak.endMs - smoothPosMs;
        const progress = Math.min(1, Math.max(0, elapsed / duration));

        const enterT = Math.min(1, Math.max(0, elapsed / 340));
        const enterScale = 0.45 + 0.55 * easeOutBack(enterT);
        const enterAlpha = easeUnit(enterT);

        let exitAlpha = 1;
        let exitScale = 1;
        let exitLift = 0;
        if (remaining < 520) {
          const u = Math.min(1, Math.max(0, 1 - remaining / 520));
          if (u < 0.35) {
            const p = easeUnit(u / 0.35);
            exitScale = 1 + 0.12 * p;
            exitLift = -2.8 * p;
          } else {
            const p = easeUnit((u - 0.35) / 0.65);
            exitScale = 1.12 - 0.72 * p;
            exitAlpha = 1 - p;
            exitLift = -2.8 - 4.0 * p;
          }
        }

        const baseWave = Math.sin(elapsed * ((Math.PI * 2) / 2100));
        const phase = elapsed * ((Math.PI * 2) / 1750);
        group.style.opacity = String(Math.min(1, Math.max(0, enterAlpha * exitAlpha)));
        group.style.transform = `translate3d(0, ${-1.6 * baseWave + exitLift}px, 0) scale(${enterScale * exitScale})`;
        for (let i = 0; i < 3; i++) {
          const ripple = Math.sin(phase - i * 0.72);
          const lit = easeUnit((progress - i * 0.28) / 0.36);
          const dot = group.children[i] as HTMLElement;
          dot.style.opacity = String(Math.min(1, Math.max(0.18, 0.24 + 0.72 * lit + 0.08 * ripple)));
          dot.style.transform = `translate3d(0, ${-2.2 * ripple - 1.1 * lit}px, 0) scale(${0.8 + 0.24 * lit + 0.065 * ripple})`;
        }
    };
    return () => { sink.current = null; };
  }, [activeBreak, sink]);
  return (
    <div ref={interludeGroupRef} style={{transformOrigin: 'left center'}}
      className="absolute left-[14px] -top-[24px] flex items-center gap-[9px] pointer-events-none">
      {[0, 1, 2].map(i => <span key={i} className="w-[11px] h-[11px] rounded-full bg-white block" />)}
    </div>
  );
}

// Sample the unit step of a damped spring once over durationSec. The compositor interpolates the samples.
function spring(stiffness: number, damping: number, durationSec = 0.92) {
  const decay = damping / 2;
  const rate = Math.sqrt(Math.max(0.01, stiffness - decay * decay));
  const steps = 48;
  const dt = durationSec / steps;
  const samples = Array.from({length: steps + 1}, (_, i) => {
    const t = i * dt;
    return i === steps ? 1 : +(1 - Math.exp(-decay * t) *
      (Math.cos(rate * t) + decay / rate * Math.sin(rate * t))).toFixed(5);
  });
  return CSS.supports('transition-timing-function', 'linear(0, 1)')
    ? 'linear(' + samples.join(',') + ')' : 'cubic-bezier(.22,1.08,.36,1)';
}
const followingSpring = spring(88, 14.5, 0.92);
const leadingSpring = spring(112, 17.5, 0.92);

export const LyricsOverlay: React.FC<LyricsOverlayProps> = ({
  open,
  player,
  settings,
  lyrics,
  isFullscreen,
  fsPhase,
  onToggleMaximize,
  onClose,
  onTogglePlay,
  onPrev,
  onNext,
  onSeek,
  onVolumeChange,
  onToggleMute,
  onCyclePlayMode,
  onToggleLike,
  onOpenQueue,
  onOpenAudioSettings,
  onOpenArtist,
  onOpenAlbum,
  onToggleFullscreen,
  onUpdateSettings,
}) => {
  const [durationMs, setDurationMs] = useState(player.durationMs || 0);
  const [draggingMs, setDraggingMs] = useState<number | null>(null);
  const smoothPosRef = useRef(player.positionMs || 0);
  const progressFillRef = useRef<HTMLDivElement>(null);
  const lastProgress = useRef(-1);
  const [blurRadius, setBlurRadius] = useState(6);
  const elapsedTextRef = useRef<HTMLSpanElement>(null);
  const remainingTextRef = useRef<HTMLSpanElement>(null);
  const elapsedSecond = useRef(-1);
  const durationSecond = useRef(-1);
  const wordFrame = useRef<((ms: number) => void) | null>(null);
  const dotFrame = useRef<((ms: number) => void) | null>(null);
  const waveFrame = useRef<((now: number) => void) | null>(null);
  const [visible, setVisible] = useState(!document.hidden);
  const [boundary, setBoundary] = useState<{line: number; cue: BreakCue | null}>({line: -1, cue: null});
  const lastBoundary = useRef(boundary);

  const [localVol, setLocalVol] = useState<number | null>(null);
  const [isDraggingVol, setIsDraggingVol] = useState(false);
  const [wheelHintActive, setWheelHintActive] = useState(false);
  // Keep the subtree alive through the entire closing transition.
  const [parked, setParked] = useState(!open);
  useLayoutEffect(() => { if (open) setParked(false); }, [open]);
  const [controlsHidden, setControlsHidden] = useState(false);
  const [coverFocus, setCoverFocus] = useState(false);
  const [scrollOffsetY, setScrollOffsetY] = useState(0);
  const [manualScrollActive, setManualScrollActive] = useState(false);

  const hasTranslation = useMemo(() => lyrics.some((l) => Boolean(l.translation?.trim())), [lyrics]);
  const hasRomaji = useMemo(() => lyrics.some((l) => Boolean(l.romaji?.trim())), [lyrics]);

  const idleTimerRef = useRef<number | null>(null);
  const wheelHintTimerRef = useRef<number | null>(null);
  const manualScrollTimerRef = useRef<number | null>(null);
  const lastVolSendRef = useRef(0);
  const seekHoldRef = useRef<{ targetMs: number; untilPerf: number } | null>(null);
  const viewportRef = useRef<HTMLDivElement>(null);
  const waveCanvasRef = useRef<HTMLCanvasElement>(null);

  const lineRefs = useRef<(HTMLDivElement | null)[]>([]);
  const lastSyncRef = useRef<{ pos: number; perf: number }>({ pos: player.positionMs || 0, perf: performance.now() });
  const lastMovePosRef = useRef<{ x: number; y: number }>({ x: 0, y: 0 });

  // Pre-compute word lists so both YRC/KRC and standard LRC lines always have crisp word timings
  const renderRows = open || !parked;
  const preparedWords = useMemo(
    () =>
      !renderRows ? [] : lyrics.map((line, i) =>
        buildFallbackWords(line, i + 1 < lyrics.length ? lyrics[i + 1].timeMs : line.timeMs + 4000)
      ),
    [lyrics, renderRows]
  );

  const breakCues = useMemo(() => renderRows ? buildBreakCues(lyrics, preparedWords) : [], [lyrics, preparedWords, renderRows]);
  const effectiveActiveIndex = boundary.line;
  const activeBreak = manualScrollActive || coverFocus ? null : boundary.cue;

  useEffect(() => {
    if (isDraggingVol || localVol === null) return;
    const confirmed = player.isMuted ? 0 : player.volume;
    if (Math.abs(confirmed - localVol) < .001) {
      setLocalVol(null);
      return;
    }
    // Ignore stale bridge updates briefly after releasing the rail.
    const timeout = window.setTimeout(() => setLocalVol(null), 350);
    return () => window.clearTimeout(timeout);
  }, [player.volume, player.isMuted, isDraggingVol, localVol]);

  const paint = React.useCallback((pos: number) => {
    smoothPosRef.current = pos;
    if (!open || document.hidden) return;
    const ms = draggingMs ?? pos;
    let lo = 0, hi = lyrics.length;
    while (lo < hi) {
      const mid = (lo + hi) >>> 1;
      if (lyrics[mid].timeMs <= ms + 60) lo = mid + 1;
      else hi = mid;
    }
    const line = lo - 1;
    lo = 0; hi = breakCues.length;
    while (lo < hi) {
      const mid = (lo + hi) >>> 1;
      if (breakCues[mid].startMs <= ms) lo = mid + 1;
      else hi = mid;
    }
    const cue = lo && ms < breakCues[lo - 1].endMs ? breakCues[lo - 1] : null;
    if (lastBoundary.current.line !== line || lastBoundary.current.cue !== cue) {
      lastBoundary.current = {line, cue};
      setBoundary(lastBoundary.current);
    }
    if (progressFillRef.current) {
      const pct = durationMs > 0 ? Math.min(1, Math.max(0, ms / durationMs)) : 0;
      if (draggingMs !== null || Math.abs(pct - lastProgress.current) >= .0015 ||
          (pct !== lastProgress.current && (pct === 0 || pct === 1))) {
        lastProgress.current = pct;
        progressFillRef.current.style.transform = `translate3d(${(pct - 1) * 100}%,0,0)`;
      }
    }
    const second = Math.floor(ms / 1000);
    const durSec = Math.floor(durationMs / 1000);
    if (elapsedSecond.current !== second || durationSecond.current !== durSec) {
      elapsedSecond.current = second;
      durationSecond.current = durSec;
      if (elapsedTextRef.current) elapsedTextRef.current.textContent = formatTime(ms);
      if (remainingTextRef.current) {
        remainingTextRef.current.textContent =
          durationMs > 0 ? '-' + formatTime(Math.max(0, durationMs - ms)) : '-00:00';
      }
    }
    wordFrame.current?.(ms);
    dotFrame.current?.(ms);
  }, [open, draggingMs, durationMs, lyrics, breakCues]);

  const sync = React.useCallback((position: number, duration: number) => {
    if (duration !== durationMs) setDurationMs(duration);
    const hold = seekHoldRef.current;
    const now = performance.now();
    if (hold && now < hold.untilPerf && Math.abs(position - hold.targetMs) > 1500) return;
    seekHoldRef.current = null;
    lastSyncRef.current = {pos: position, perf: now};
    paint(position);
  }, [durationMs, paint]);
  const paintRef = useRef(paint);
  useLayoutEffect(() => { paintRef.current = paint; });
  const syncRef = useRef(sync);
  useLayoutEffect(() => { syncRef.current = sync; });
  useLayoutEffect(() => {
    seekHoldRef.current = null;
  }, [player.track?.id, player.track?.externalId, player.track?.source]);
  useLayoutEffect(() => {
    syncRef.current(player.positionMs || 0, player.durationMs || 0);
  }, [player.positionMs, player.durationMs, player.isPlaying, player.track?.id, player.track?.externalId, player.track?.source]);

  useLayoutEffect(() => {
    if (open) paintRef.current(smoothPosRef.current);
  }, [open, lyrics, draggingMs]);
  useEffect(() => onEvent<{positionMs: number; durationMs: number}>('player.position',
    p => syncRef.current(p.positionMs, p.durationMs)), []);

  useEffect(() => {
    let raf = 0;
    let nextFrame = 0;
    // 30fps during normal singing/wave (silky smooth, cuts GPU+Renderer CPU ~45%); 60fps when interlude dots or active scrubbing
    const frameInterval =
      coverFocus && !settings.enableLyricsVisualizer
        ? 200
        : activeBreak !== null || draggingMs !== null
          ? 1000 / 60
          : 1000 / 30;
    const tick = (timestamp: number) => {
      if (document.hidden) return;
      raf = requestAnimationFrame(tick);
      if (draggingMs === null && timestamp + .6 < nextFrame) return;
      nextFrame = (timestamp - nextFrame > frameInterval * 2 ? timestamp : nextFrame) + frameInterval;
      const now = performance.now();
      const anchor = lastSyncRef.current;
      paint(anchor.pos + (now - anchor.perf));
      waveFrame.current?.(now);
    };
    const visibility = () => {
      cancelAnimationFrame(raf);
      setVisible(!document.hidden);
      if (!document.hidden && open && player.isPlaying) raf = requestAnimationFrame(tick);
    };
    document.addEventListener('visibilitychange', visibility);
    visibility();
    return () => {
      document.removeEventListener('visibilitychange', visibility);
      cancelAnimationFrame(raf);
    };
  }, [open, player.isPlaying, coverFocus, settings.enableLyricsVisualizer, activeBreak, draggingMs, paint]);

  // Commit new line coordinates before enabling the normal wave transitions.
  useLayoutEffect(() => {
    const viewport = viewportRef.current;
    if (!open || !viewport || !lyrics.length) return;
    viewport.dataset.positioning = 'true';
    setManualScrollActive(false);
    if (manualScrollTimerRef.current) clearTimeout(manualScrollTimerRef.current);
    const frame = requestAnimationFrame(() => {
      void viewport.offsetHeight;
      delete viewport.dataset.positioning;
    });
    return () => {
      cancelAnimationFrame(frame);
      delete viewport.dataset.positioning;
    };
  }, [lyrics, open]);

  const resizing = fsPhase === 'out';
  const wasResizing = useRef(false);
  const pauseWave = useRef(false);
  useLayoutEffect(() => {
    pauseWave.current = !!fsPhase;
    if (fsPhase === 'out') wasResizing.current = true;
  }, [fsPhase]);
  useLayoutEffect(() => {
    const viewport = viewportRef.current;
    const line = lineRefs.current[Math.max(0, effectiveActiveIndex)];
    if (!open || manualScrollActive || !viewport || !line || !lyrics.length) return;
    let resizeFrame = 0, releaseFrame = 0;
    const align = () => {
      const height = viewport.clientHeight;
      const y = height * 0.4 - line.offsetTop - line.offsetHeight / 2;
      setBlurRadius(Math.max(6, Math.ceil(height * .6 / 85)));
      setScrollOffsetY(Math.round(y * devicePixelRatio) / devicePixelRatio);
    };
    const quietAlign = () => {
      viewport.dataset.positioning = 'true';
      align();
      cancelAnimationFrame(releaseFrame);
      releaseFrame = requestAnimationFrame(() => {
        releaseFrame = requestAnimationFrame(() => { delete viewport.dataset.positioning; });
      });
    };
    if (resizing) return;
    if (wasResizing.current) quietAlign();
    else align();
    wasResizing.current = false;
    // 首次通知仅报告已对齐的尺寸，不要截断正常的切行波浪。
    let initial = true;
    const observer = new ResizeObserver(() => {
      if (initial) { initial = false; return; }
      cancelAnimationFrame(resizeFrame);
      resizeFrame = requestAnimationFrame(quietAlign);
    });
    observer.observe(viewport);
    observer.observe(line.parentElement!);
    observer.observe(line);
    return () => {
      cancelAnimationFrame(resizeFrame);
      cancelAnimationFrame(releaseFrame);
      if (releaseFrame) delete viewport.dataset.positioning;
      observer.disconnect();
    };
  }, [resizing, effectiveActiveIndex, open, manualScrollActive, lyrics, settings.showLyricsTranslation, settings.showLyricsRomaji]);

  // Reset cover focus when closing lyrics
  useEffect(() => {
    if (!open) setCoverFocus(false);
  }, [open]);

  useLayoutEffect(() => {
    const canvas = waveCanvasRef.current;
    if (!canvas || !open || !visible || !player.isPlaying || !settings.enableLyricsVisualizer) return;
    const ctx = canvas.getContext('2d');
    if (!ctx) return;
    let bins: number[] | null = null;
    const off = onEvent<number[]>('player.spectrum', data => {
      if (data?.length >= 20) bins = data;
    });
    // Dreamy dual-layer ocean wave matching v1.3.1 (360x54 logical coordinates, 3-pass Gaussian smoothing + crest-anchored gradient)
    const w = 360, h = 54, count = 28;
    ctx.setTransform(canvas.width / w, 0, 0, canvas.height / h, 0, 0);
    const front = new Float64Array(count);
    const back = new Float64Array(count);
    let phase = 0, lastDraw = -Infinity;

    const drawLayer = (
      levels: Float64Array,
      baseHeight: number,
      topAlpha: number,
      midStop: number,
      midAlpha: number,
      botAlpha: number
    ) => {
      const stepX = w / (count - 1);
      let minY = h;
      const ys = new Float64Array(count);
      for (let i = 0; i < count; i++) {
        const y = Math.min(h, Math.max(4, h - baseHeight - levels[i]));
        ys[i] = y;
        if (y < minY) minY = y;
      }

      ctx.beginPath();
      ctx.moveTo(0, h);
      ctx.lineTo(0, ys[0]);
      for (let i = 0; i < count - 1; i++) {
        const x1 = i * stepX;
        const x2 = (i + 1) * stepX;
        ctx.quadraticCurveTo(x1, ys[i], (x1 + x2) * 0.5, (ys[i] + ys[i + 1]) * 0.5);
      }
      ctx.lineTo(w, ys[count - 1]);
      ctx.lineTo(w, h);
      ctx.closePath();

      // Anchor gradient to the actual wave crest (matching WPF RelativeToBoundingBox) so waves stay luminous at any amplitude
      const gradTop = Math.min(minY, h - 6);
      const grad = ctx.createLinearGradient(0, gradTop, 0, h);
      grad.addColorStop(0, `rgba(255, 255, 255, ${topAlpha})`);
      grad.addColorStop(midStop, `rgba(255, 255, 255, ${midAlpha})`);
      grad.addColorStop(1, `rgba(255, 255, 255, ${botAlpha})`);
      ctx.fillStyle = grad;
      ctx.fill();
    };

    waveFrame.current = now => {
      if (pauseWave.current || now - lastDraw < 30) return;
      const dt = lastDraw === -Infinity ? 0.033 : Math.min(0.08, Math.max(0.016, (now - lastDraw) / 1000));
      lastDraw = now;

      const levels = bins;
      let avgEnergy = 0;
      if (levels) {
        for (let i = 0; i < levels.length; i++) avgEnergy += levels[i] || 0;
        avgEnergy /= levels.length;
      }
      phase += dt * (levels ? 1.45 + avgEnergy * 1.85 : 0.62);

      const attack = 1 - Math.exp(-6.8 * dt);
      const decay = 1 - Math.exp(-3.2 * dt);

      for (let i = 0; i < count; i++) {
        const t = i / (count - 1);
        const win = Math.pow(Math.sin(Math.PI * t), 0.78);
        let targetF: number;
        let targetB: number;
        if (levels) {
          const binIdx = Math.min(levels.length - 1, Math.round(t * (levels.length - 1)));
          const energy = levels[binIdx] || 0;
          const swellF = 0.58 + 0.42 * Math.sin(phase * 1.25 + t * Math.PI * 2.8);
          const swellB = 0.58 + 0.42 * Math.cos(phase * 0.92 - t * Math.PI * 2.2 + 0.8);
          targetF = (4.0 + energy * 26.0 * swellF) * win;
          targetB = (5.5 + energy * 33.0 * swellB) * win;
        } else {
          targetF = (2.4 + 1.8 * Math.sin(phase + t * Math.PI * 2.2)) * win;
          targetB = (3.4 + 2.2 * Math.cos(phase * 0.78 - t * Math.PI * 1.8)) * win;
        }
        front[i] += (targetF - front[i]) * (targetF > front[i] ? attack : decay);
        back[i] += (targetB - back[i]) * (targetB > back[i] ? attack * 0.75 : decay * 0.75);
      }

      // 3-pass [1,2,1]/4 spatial Gaussian smoothing for silky liquid wave crests
      for (let pass = 0; pass < 3; pass++) {
        for (let i = 1; i < count - 1; i++) {
          front[i] = (front[i - 1] + front[i] * 2 + front[i + 1]) * 0.25;
          back[i] = (back[i - 1] + back[i] * 2 + back[i + 1]) * 0.25;
        }
      }

      ctx.clearRect(0, 0, w, h);
      drawLayer(back, 4.5, 0.22, 0.55, 0.09, 0);
      drawLayer(front, 2.8, 0.36, 0.52, 0.14, 0.015);
    };
    return () => {
      off();
      waveFrame.current = null;
      ctx.clearRect(0, 0, w, h);
    };
  }, [open, visible, settings.enableLyricsVisualizer, player.isPlaying]);

  // Auto-hide BOTH top bar AND playback controls after 3.5s mouse idle when enabled
  useEffect(() => {
    const autoHideEnabled = coverFocus
      ? settings.autoHideImmersiveControls && settings.autoHideOnCoverFocusPage
      : settings.autoHideImmersiveControls;
    if (!open || !autoHideEnabled) {
      setControlsHidden(false);
      if (idleTimerRef.current) clearTimeout(idleTimerRef.current);
      return;
    }
    const armTimer = () => {
      if (idleTimerRef.current) clearTimeout(idleTimerRef.current);
      idleTimerRef.current = window.setTimeout(() => {
        if (!isDraggingVol && draggingMs === null) setControlsHidden(true);
      }, 3500);
    };
    const onMove = (e: MouseEvent) => {
      const dx = Math.abs(e.clientX - lastMovePosRef.current.x);
      const dy = Math.abs(e.clientY - lastMovePosRef.current.y);
      if (dx < 2 && dy < 2) return;
      lastMovePosRef.current = { x: e.clientX, y: e.clientY };
      setControlsHidden(false);
      armTimer();
    };
    const onInteract = () => {
      setControlsHidden(false);
      armTimer();
    };
    setControlsHidden(false);
    armTimer();
    window.addEventListener('mousemove', onMove);
    window.addEventListener('mousedown', onInteract);
    window.addEventListener('wheel', onInteract, { passive: true });
    window.addEventListener('keydown', onInteract);
    return () => {
      window.removeEventListener('mousemove', onMove);
      window.removeEventListener('mousedown', onInteract);
      window.removeEventListener('wheel', onInteract);
      window.removeEventListener('keydown', onInteract);
      if (idleTimerRef.current) clearTimeout(idleTimerRef.current);
    };
  }, [open, coverFocus, settings.autoHideImmersiveControls, settings.autoHideOnCoverFocusPage, isDraggingVol, draggingMs]);

  const handleLyricsWheel = (e: React.WheelEvent) => {
    e.stopPropagation();
    setManualScrollActive(true);
    setScrollOffsetY((y) => {
      const vp = viewportRef.current;
      const lastEl = lineRefs.current[lyrics.length - 1];
      const minOffset = lastEl && vp ? vp.clientHeight * 0.4 - (lastEl.offsetTop + lastEl.offsetHeight) : -3000;
      const maxOffset = vp ? vp.clientHeight * 0.4 : 300;
      return Math.min(maxOffset, Math.max(minOffset, y - e.deltaY * 0.85));
    });
    if (manualScrollTimerRef.current) clearTimeout(manualScrollTimerRef.current);
    manualScrollTimerRef.current = window.setTimeout(() => setManualScrollActive(false), 2600);
  };

  const track = player.track;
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
    e.stopPropagation();
    const step = e.deltaY < 0 ? 0.04 : -0.04;
    const base = localVol ?? (player.isMuted ? 0 : player.volume);
    commitVolume(base + step, true);
    setWheelHintActive(true);
    if (wheelHintTimerRef.current) clearTimeout(wheelHintTimerRef.current);
    wheelHintTimerRef.current = window.setTimeout(() => setWheelHintActive(false), 900);
  };

  // Measure the stationary hit area so the elastic rail cannot affect the volume.
  const handleVolumeDrag = (e: React.PointerEvent<HTMLDivElement>) => {
    const rail = e.currentTarget;
    if (e.type === 'pointerdown') {
      if (e.button !== 0 || !e.isPrimary) return;
      rail.setPointerCapture(e.pointerId);
      setIsDraggingVol(true);
    } else if (!rail.hasPointerCapture(e.pointerId)) return;
    const {left, width} = rail.getBoundingClientRect();
    const x = e.clientX - left;
    const excess = x - Math.min(width, Math.max(0, x));
    const pull = Math.sign(excess) * (1 - Math.exp(-Math.abs(excess) / 48));
    rail.style.setProperty('--pull-x', `${4 * pull}px`);
    rail.style.setProperty('--pull-scale', String(1 + .035 * Math.abs(pull)));
    commitVolume(x / width, e.type !== 'pointermove');
  };

  const ModeIcon =
    player.playMode === 1
      ? Repeat1
      : player.playMode === 2
        ? Shuffle
        : player.playMode === 3
          ? Activity
          : Repeat;

  const isCinematic = settings.lyricsBackgroundStyle === 'CinematicCover';

  const scrubbing = draggingMs !== null;
  // 离屏行只保留测量所需的排版，复用节点，进入可见范围后再更新扫色和波浪。
  const parkedRows = useMemo(() => !renderRows ? [] : lyrics.map((line, i) => (
    <div key={`${line.timeMs}-${i}`} ref={el => { lineRefs.current[i] = el; }}
      className="lyric-row relative my-[14px] px-[14px] py-[8px] rounded-[10px] w-full shrink-0"
      style={{ visibility: 'hidden', transform: 'translateY(var(--row-offset)) scale(.93)', transformOrigin: 'left top' }}>
      <div className="lyric-ink">
        <div className="lyric-text"><span>{line.text}</span></div>
        {settings.showLyricsRomaji && line.romaji && <div className="lyric-roman mt-[4px]">{line.romaji}</div>}
        {settings.showLyricsTranslation && line.translation && <div className="lyric-translation mt-[5px]">{line.translation}</div>}
      </div>
    </div>
  )), [renderRows, lyrics, settings.showLyricsTranslation, settings.showLyricsRomaji]);

  const lyricRows = useMemo(() => {
    if (!renderRows) return [];
    const rows = parkedRows.slice();
    const center = Math.max(0, effectiveActiveIndex);
    const radius = manualScrollActive ? lyrics.length : Math.max(14, blurRadius + 2);
    const end = Math.min(lyrics.length, center + radius + 1);
    for (let i = Math.max(0, center - radius); i < end; i++) {
      const line = lyrics[i];
      const isActive = i === effectiveActiveIndex;
      const rel = effectiveActiveIndex < 0 ? i : i - effectiveActiveIndex;
      const dist = Math.abs(rel);
      const blurPx =
        isActive || !settings.enableLyricBlur || manualScrollActive || dist > blurRadius
          ? 0
          : Math.min(2.8, dist * 0.58);
      const opacity = isActive
        ? 1
        : manualScrollActive
          ? 0.88
          : Math.max(0.22, 0.56 - dist * 0.075);

      // PureTune top-to-bottom jelly wave: top visible line lifts first, rippling sequentially down each row
      const waveDelayMs = manualScrollActive || scrubbing
        ? 0
        : rel <= -2
          ? 0
          : Math.min((rel + 2) * 58, 520);

      const words = preparedWords[i];
      const useKaraoke = isActive && settings.enableWordByWordLyrics && words.length > 0;
      const showDotsAbove = activeBreak?.targetRow === i;
      rows[i] = (
        <div
          key={`${line.timeMs}-${i}`}
          ref={(el) => {
            lineRefs.current[i] = el;
          }}
          onClick={() => {
            setManualScrollActive(false);
            seekHoldRef.current = { targetMs: line.timeMs, untilPerf: performance.now() + 950 };
            lastSyncRef.current = { pos: line.timeMs, perf: performance.now() };
            smoothPosRef.current = line.timeMs;
            paintRef.current(line.timeMs);
            onSeek(line.timeMs);
          }}
          style={{
            contain: isActive && !showDotsAbove ? 'layout style paint' : undefined,
            isolation: isActive ? 'isolate' : undefined,
            transform: `translate3d(0, ${scrollOffsetY}px, 0) scale(${isActive ? 1 : 0.93})`,
            transformOrigin: 'left top',
            transitionProperty: 'transform, background-color',
            transitionDuration: scrubbing ? '0ms, 150ms' : manualScrollActive ? '180ms, 150ms' : '920ms, 150ms',
            transitionTimingFunction: manualScrollActive
              ? 'ease-out, ease'
              : `${rel > 0 ? followingSpring : leadingSpring}, ease`,
            transitionDelay: `${waveDelayMs}ms, 0ms`,
          }}
          className="group/lrow lyric-row relative my-[14px] px-[14px] py-[8px] rounded-[10px] hover:bg-white/[0.09] cursor-pointer w-full shrink-0"
        >
          {/* PureTune Interlude Breathing 3-Dot Indicator anchored cleanly above the upcoming lyric line */}
          {showDotsAbove && activeBreak && <Interlude sink={dotFrame} activeBreak={activeBreak} />}
          <div
            style={{
              opacity,
              filter: blurPx > 0.1 ? `blur(${blurPx}px)` : 'none',
              transition: 'opacity 320ms ease, filter 320ms ease',
            }}
            className="lyric-ink group-hover/lrow:!opacity-95 group-hover/lrow:!blur-none"
          >
            <div className="lyric-text">
              {useKaraoke ? (
              <WordSweep sink={wordFrame} words={words} />
              ) : (
                <span className={isActive ? 'text-white' : 'text-white/90'}>{line.text}</span>
              )}
            </div>

            {settings.showLyricsRomaji && line.romaji && (
              <div className="lyric-roman mt-[4px]">
                {line.romaji}
              </div>
            )}
            {settings.showLyricsTranslation && line.translation && (
              <div className="lyric-translation mt-[5px]">
                {line.translation}
              </div>
            )}
          </div>
        </div>
      );
    }
    return rows;
  }, [renderRows, parkedRows, lyrics, effectiveActiveIndex, preparedWords, activeBreak, manualScrollActive, scrollOffsetY,
    blurRadius, scrubbing, settings.enableLyricBlur, settings.enableWordByWordLyrics, settings.showLyricsTranslation,
    settings.showLyricsRomaji, onSeek]);

  return (
    <div
      data-parked={!open && parked}
      data-fs-transition={fsPhase}
      onTransitionEnd={e => {
        if (!open && e.target === e.currentTarget && e.propertyName === 'transform') setParked(true);
      }}
      style={{
        backgroundColor: isCinematic
          ? (player.deepBaseColor || player.editorialColor || '#19191c')
          : (player.editorialColor || '#242429'),
        ['--ed-primary' as any]: player.primaryColor || player.editorialColor || '#323238',
        ['--ed-secondary' as any]: player.secondaryColor || player.deepBaseColor || '#1d1d22',
        transform: open ? 'translateY(0)' : 'translateY(100%)',
        opacity: open ? 1 : 0,
        pointerEvents: open ? 'auto' : 'none',
        transition:
          'transform 580ms cubic-bezier(0.22, 1, 0.36, 1), opacity 360ms ease, background-color 1200ms ease-in-out',
      }}
      className={`fixed inset-0 z-50 text-white flex flex-col overflow-hidden select-none immersive-sheet ${
        controlsHidden && open ? 'cursor-none' : ''
      }`}
    >
      {isCinematic && track?.coverUrl ? (
        <div className="silk-field" data-moving={open && player.isPlaying} aria-hidden="true">
          <div className="silk-sheet"><div className="silk-texture"><BufferedCover url={resizeCoverUrl(track.coverUrl, 120)} /></div></div>
          <div className="silk-sheet"><div className="silk-texture"><BufferedCover url={resizeCoverUrl(track.coverUrl, 120)} /></div></div>
        </div>
      ) : (
        <div className="editorial-field" aria-hidden="true" />
      )}
      <div className="backdrop-grain" aria-hidden="true" />

      {/* Top Bar (auto-hides smoothly after 3.5s idle when enabled) */}
      <div
        onMouseDown={startTitleDrag}
        onDoubleClick={e => {
          if (!(e.target as Element).closest('button')) onToggleMaximize();
        }}
        className={`absolute top-1 left-[18px] right-3 z-20 h-12 flex items-center justify-between shrink-0 transition-[opacity,transform] duration-500 ease-out ${
          controlsHidden ? 'opacity-0 -translate-y-2 pointer-events-none' : 'opacity-100 translate-y-0'
        }`}
      >
        <div className="flex items-center gap-2">
          <button
            onClick={onClose}
            className="px-3 h-[30px] rounded-full bg-white/10 hover:bg-white/18 text-[13px] flex items-center gap-1.5 backdrop-blur-md transition-colors cursor-pointer"
          >
            <ChevronDown className="size-[13px]" /> 收起歌词
          </button>
          <button
            onClick={() => onUpdateSettings({ desktopLyricsVisible: !settings.desktopLyricsVisible })}
            className={`px-3 h-[30px] rounded-full text-[12px] transition-colors cursor-pointer ${
              settings.desktopLyricsVisible ? 'bg-white/24 text-white font-medium' : 'bg-white/10 hover:bg-white/18 text-white/75'
            }`}
          >
            桌面歌词 · {settings.desktopLyricsVisible ? '开' : '关'}
          </button>
          {settings.desktopLyricsVisible && (
            <button className="rounded-full border border-white/15 px-[11px] h-7 text-[12px] bg-white/10 hover:bg-white/20 cursor-pointer"
              onClick={() => onUpdateSettings({ desktopLyricsClickThrough: !settings.desktopLyricsClickThrough })}>
              鼠标穿透 · {settings.desktopLyricsClickThrough ? '开' : '关'}
            </button>
          )}
          <button
            onClick={() => onUpdateSettings({ enableWordByWordLyrics: !settings.enableWordByWordLyrics })}
            className={`px-3 h-[30px] rounded-full text-[12px] transition-colors cursor-pointer ${
              settings.enableWordByWordLyrics ? 'bg-white/24 text-white font-medium' : 'bg-white/10 hover:bg-white/18 text-white/75'
            }`}
          >
            逐词 · {settings.enableWordByWordLyrics ? '开' : '关'}
          </button>
        </div>

        <div className="flex items-center bg-black/[0.26] border border-white/15 rounded-[15px] px-1 py-0.5 backdrop-blur-md">
          <button
            onClick={() => send('window.minimize')}
            className="w-[30px] h-[26px] rounded-full flex items-center justify-center hover:bg-white/15 cursor-pointer"
          >
            <Minus className="w-3.5 h-3.5" />
          </button>
          <button
            onClick={onToggleMaximize}
            className="w-[30px] h-[26px] rounded-full flex items-center justify-center hover:bg-white/15 cursor-pointer"
          >
            <Square className="w-3 h-3" />
          </button>
          <button
            onClick={() => send('window.close')}
            className="w-[30px] h-[26px] rounded-full flex items-center justify-center hover:bg-[#FA2D48]/80 cursor-pointer"
          >
            <X className="w-3.5 h-3.5" />
          </button>
        </div>
      </div>

      {/* Main Split Stage (smoothly morphs into Centered Cover-Focus mode when clicking the cover) */}
      <div className="immersive-stage" data-focus={coverFocus} data-idle={controlsHidden}>
        <div className="immersive-left">
          <div className="gallery-stack">
            <div className="art-frame">
              <button
                onClick={() => setCoverFocus(v => !v)}
                title={coverFocus ? '点击返回歌词分栏视图' : '点击进入纯享封面模式'}
                data-paused={!player.isPlaying && settings.enableCoverRhythm}
                className="gallery-art relative grid place-items-center bg-black/25 cursor-pointer"
              >
                <BufferedCover url={resizeCoverUrl(track?.coverUrl || '', 800)} fallback={<Music2 className="size-16 text-white/30" />} />
              </button>
            </div>
            <div className="immersive-controls flex flex-col items-center" inert={controlsHidden}>
              {/* Centered Title + Centered Artist — Album (1:1 macOS Apple Music full-screen lyrics layout) */}
              <div className="mt-5 w-full text-center">
                <h2 className="text-[16px] leading-[1.3] font-semibold tracking-[-0.015em] text-white">
                  <MarqueeText
                    measureKey={`lo-t-${open}-${track?.source}-${track?.id}-${track?.name ?? ''}`}
                    active={open && player.isPlaying && !controlsHidden}
                    speed={24}
                    center
                  >
                    {track?.name ?? '未播放歌曲'}
                  </MarqueeText>
                </h2>
                <div className="text-[13px] leading-[1.32] font-normal text-white/68 mt-1">
                  <MarqueeText
                    measureKey={`lo-a-${open}-${track?.source}-${track?.id}-${track?.artists ?? ''}-${track?.album ?? ''}`}
                    active={open && player.isPlaying && !controlsHidden}
                    speed={24}
                    center
                  >
                    {track ? (
                      <>
                        {(track.artistList?.length
                          ? track.artistList
                          : track.artists.split('/').map((name) => name.trim()).filter(Boolean).map((name, idx) => ({
                              name,
                              source: track.source,
                              id: idx ? 0 : track.primaryArtistId || 0,
                              externalId: idx ? '' : track.externalArtistId || '',
                            }))
                        ).map((artist, idx) => (
                          <React.Fragment key={`${artist.name}-${idx}`}>
                            {idx > 0 && ' / '}
                            {track.source !== 'Local' ? (
                              <button
                                onClick={() => onOpenArtist(artist)}
                                className="hover:text-white transition-colors duration-150 cursor-pointer"
                              >
                                {artist.name}
                              </button>
                            ) : (
                              <span>{artist.name}</span>
                            )}
                          </React.Fragment>
                        ))}
                        {track.album && (
                          <>
                            {' — '}
                            {track.source !== 'Local' && (track.albumId || track.externalAlbumId) ? (
                              <button
                                onClick={() => onOpenAlbum(track)}
                                className="hover:text-white transition-colors duration-150 cursor-pointer"
                              >
                                {track.album}
                              </button>
                            ) : (
                              <span>{track.album}</span>
                            )}
                          </>
                        )}
                      </>
                    ) : (
                      '选择一首歌开始聆听'
                    )}
                  </MarqueeText>
                </div>
              </div>

              {/* Centered Quality Pill right above the slim scrubber (matching Apple Music Lossless badge placement) */}
              <div className="gallery-quality mt-2 flex items-center justify-center text-[10px] leading-[15px] tracking-[0.02em] text-white/70 tnum font-medium">
                <button
                  onClick={onOpenAudioSettings}
                  title={player.audioStatus.summary || '音质与音效设置'}
                  className="px-2 py-[1px] rounded-[5px] bg-white/[0.09] hover:bg-white/[0.17] hover:text-white cursor-pointer inline-flex items-center gap-1 transition-colors"
                >
                  <span>
                    {player.qualityBadge || '音质'}
                    {player.audioStatus.sampleRate > 0 ? ` · ${(player.audioStatus.sampleRate / 1000).toFixed(1)}kHz` : ''}
                  </span>
                  {player.audioStatus.anyDsp && <span className="w-[4.5px] h-[4.5px] rounded-full bg-white/85 shrink-0" />}
                </button>
              </div>

              {/* Slim Rounded Scrubber with Elapsed (left) & Remaining -MM:SS (right) */}
              <div className="mt-2 w-full">
                <div className="gallery-times flex items-center gap-2.5 text-[11px] leading-4 text-white/60 tnum" data-drag={draggingMs !== null}>
                  <span ref={elapsedTextRef} className="w-9 shrink-0 text-right" />
                  <div className="gallery-seek min-w-0 flex-1 h-4 flex items-center cursor-pointer" data-drag={draggingMs !== null}
                    onMouseDown={(e) => {
                      if (durationMs <= 0) return;
                      const rect = e.currentTarget.getBoundingClientRect();
                      const calc = (clientX: number) =>
                        Math.round(Math.min(1, Math.max(0, (clientX - rect.left) / rect.width)) * durationMs);
                      setManualScrollActive(false);
                      setDraggingMs(calc(e.clientX));
                      const onMove = (ev: MouseEvent) => setDraggingMs(calc(ev.clientX));
                      const onUp = (ev: MouseEvent) => {
                        const target = calc(ev.clientX);
                        seekHoldRef.current = { targetMs: target, untilPerf: performance.now() + 950 };
                        lastSyncRef.current = { pos: target, perf: performance.now() };
                        smoothPosRef.current = target;
                        setDraggingMs(null);
                        onSeek(target);
                        window.removeEventListener('mousemove', onMove);
                        window.removeEventListener('mouseup', onUp);
                      };
                      window.addEventListener('mousemove', onMove);
                      window.addEventListener('mouseup', onUp);
                    }}
                  >
                    <div className="gallery-rail">
                      <div ref={progressFillRef} className="w-full will-change-transform" style={{transform: 'translate3d(-100%,0,0)'}} />
                    </div>
                  </div>
                  <span ref={remainingTextRef} className="w-10 shrink-0 text-left" />
                </div>
              </div>

              {/* Centered Transport Trio flanked by Mode + Like (left) and Queue (right) */}
              <div className="mt-2.5 w-full grid grid-cols-[1fr_auto_1fr] items-center">
                <div className="flex items-center gap-0.5">
                  <button onClick={onCyclePlayMode} title="播放模式" className="size-8 rounded-full grid place-items-center text-white/70 hover:text-white hover:bg-white/12 cursor-pointer transition-colors">
                    <ModeIcon size={16} />
                  </button>
                  <div className="gallery-actions flex items-center">
                    <button onClick={onToggleLike} disabled={!track} title={track?.isLiked ? '取消喜欢' : '喜欢'} aria-pressed={!!track?.isLiked}>
                      <Heart className={track?.isLiked ? 'size-[16px] fill-[#FA2D48] text-[#FA2D48]' : 'size-[16px]'} />
                    </button>
                  </div>
                </div>
                <div className="gallery-trio flex items-center gap-3 text-white">
                  <GalleryTransport kind="prev" onClick={onPrev} />
                  <GalleryTransport kind={(player.isPlaying || player.isLoading) ? 'pause' : 'play'} onClick={onTogglePlay} />
                  <GalleryTransport kind="next" onClick={onNext} />
                </div>
                <button onClick={onOpenQueue} title="播放队列" className="justify-self-end size-8 rounded-full grid place-items-center text-white/70 hover:text-white hover:bg-white/12 cursor-pointer transition-colors">
                  <ListMusic size={16} />
                </button>
              </div>

              <div
                onWheel={handleVolumeWheel}
                data-adjusting={isDraggingVol || wheelHintActive}
                data-end={volPct <= 5 ? 'low' : volPct >= 95 ? 'high' : undefined}
                className="gallery-volume mt-2.5 w-[min(248px,100%)] mx-auto flex items-center gap-3 text-white/65 group/lvol"
              >
                <button onClick={onToggleMute} title="静音 / 取消静音" className="size-4 grid place-items-center cursor-pointer hover:text-white shrink-0">
                  {volVal <= 0.001 ? (
                    <VolumeX className="w-3.5 h-3.5" />
                  ) : (
                    <Volume1 className="w-3.5 h-3.5" />
                  )}
                </button>
                <div
                  onPointerDown={handleVolumeDrag}
                  onPointerMove={handleVolumeDrag}
                  onPointerUp={handleVolumeDrag}
                  onLostPointerCapture={e => {
                    e.currentTarget.style.removeProperty('--pull-x');
                    e.currentTarget.style.removeProperty('--pull-scale');
                    setIsDraggingVol(false);
                  }}
                  data-drag={isDraggingVol}
                  className="gallery-level touch-none flex-1 h-5 flex items-center cursor-pointer relative"
                >
                  <span
                    style={{ left: `${volPct}%` }}
                    className={`absolute -top-[24px] -translate-x-1/2 px-1.5 py-[1px] rounded-md text-[10.5px] font-semibold tnum bg-black/55 text-white backdrop-blur-md pointer-events-none transition-[opacity,transform] duration-150 ${
                      isDraggingVol || wheelHintActive
                        ? 'opacity-100 translate-y-0'
                        : 'opacity-0 translate-y-1 group-hover/lvol:opacity-100 group-hover/lvol:translate-y-0'
                    }`}
                  >
                    {Math.round(volPct)}
                  </span>
                  <div className="gallery-rail">
                    <div style={{ width: `${volPct}%` }} />
                  </div>
                </div>
                <Volume2 className="size-4 shrink-0" />
              </div>
            </div>
          </div>
        </div>

        {/* Right: PureTune Wave-Cascade 120Hz Lyrics Stage (exact v1.3.1 font, 28px+16px spacing & hover highlight box) */}
        <div
          ref={viewportRef}
          onWheel={handleLyricsWheel}
          className="lyric-viewport overflow-hidden relative"
          style={{
            maskImage: 'linear-gradient(to bottom, transparent 0%, black 9%, black 80%, transparent 100%)',
            WebkitMaskImage: 'linear-gradient(to bottom, transparent 0%, black 9%, black 80%, transparent 100%)',
          }}
        >
          {lyrics.length === 0 ? (
            <div className="h-full flex items-center text-[20px] font-semibold text-white/45">
              纯音乐或暂无歌词
            </div>
          ) : (
            <div className="relative w-full flex flex-col" style={{ '--row-offset': scrollOffsetY + 'px' } as React.CSSProperties}>
              {lyricRows}
            </div>
          )}
        </div>
      </div>
      {/* Bottom-left fullscreen toggle (auto-hides on idle) */}
      <button
        onClick={onToggleFullscreen}
        aria-hidden={controlsHidden}
        className={`absolute z-20 left-6 bottom-[22px] h-8 px-3 rounded-full border border-white/16 bg-white/12 hover:bg-white/22 backdrop-blur-md flex gap-1.5 items-center text-[12px] text-white/85 hover:text-white cursor-pointer transition-opacity duration-500 ${
          controlsHidden ? 'opacity-0 pointer-events-none' : 'opacity-100'
        }`}
      >
        {isFullscreen ? <Minimize2 className="w-3.5 h-3.5" /> : <Maximize2 className="w-3.5 h-3.5" />}
        {isFullscreen ? '退出全屏' : '全屏'}
      </button>

      {/* Bottom-right conditional Translation / Romaji toggles (only shown when current song has them) */}
      {(hasTranslation || hasRomaji) && (
        <div
          aria-hidden={controlsHidden}
          className={`absolute z-20 right-6 bottom-[22px] flex items-center gap-2 transition-opacity duration-500 ${
            controlsHidden ? 'opacity-0 pointer-events-none' : 'opacity-100'
          }`}
        >
          {hasTranslation && (
            <button
              title="翻译"
              aria-pressed={settings.showLyricsTranslation}
              onClick={() => onUpdateSettings({ showLyricsTranslation: !settings.showLyricsTranslation })}
              className={`size-8 rounded-full text-[12px] backdrop-blur-md border transition-colors cursor-pointer ${
                settings.showLyricsTranslation
                  ? 'bg-white/24 border-white/25 text-white font-medium'
                  : 'bg-white/10 border-white/14 text-white/70 hover:bg-white/18'
              }`}
            >
              译
            </button>
          )}
          {hasRomaji && (
            <button
              title="罗马音"
              aria-pressed={settings.showLyricsRomaji}
              onClick={() => onUpdateSettings({ showLyricsRomaji: !settings.showLyricsRomaji })}
              className={`size-8 rounded-full text-[12px] backdrop-blur-md border transition-colors cursor-pointer ${
                settings.showLyricsRomaji
                  ? 'bg-white/24 border-white/25 text-white font-medium'
                  : 'bg-white/10 border-white/14 text-white/70 hover:bg-white/18'
              }`}
            >
              音
            </button>
          )}
        </div>
      )}
      {/* Bottom Dreamy Dual-Layer Audio Spectrum Ocean Wave Visualizer */}
      {settings.enableLyricsVisualizer && (
        <canvas
          ref={waveCanvasRef}
          width={240}
          height={42}
          style={{ filter: 'blur(3.5px)' }}
          className="fixed bottom-0 left-0 right-0 w-full h-[96px] pointer-events-none z-[5] opacity-95"
        />
      )}
    </div>
  );
};
