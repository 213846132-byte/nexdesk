import React, { useCallback, useEffect, useRef, useState } from 'react';
import {
  Clipboard,
  EyeOff,
  Keyboard,
  Maximize2,
  Minimize2,
  Monitor,
  Pause,
  Play,
  RefreshCw,
  Zap,
} from 'lucide-react';
import { CanvasInputQueue } from './CanvasInputQueue';
import type { DisplayInfo } from '@nexdesk/protocol';
import { DEFAULT_GATEWAY_URL, type ActiveSessionView, type GatewayApi } from '../api';

interface QualityProfile {
  id: 'smooth' | 'balanced' | 'sharp' | 'game' | 'game120';
  label: string;
  fps: number;
  bitrateKbps: number;
  relayBitrateKbps: number;
  relayWidth: number;
  maxWidth: number;
  quality: number;
  intervalMs: number;
}

const QUALITY_PROFILES: QualityProfile[] = [
  { id: 'smooth', label: '流畅', fps: 30, bitrateKbps: 5000, relayBitrateKbps: 2000, relayWidth: 960, maxWidth: 1280, quality: 50, intervalMs: 33 },
  { id: 'balanced', label: '高清', fps: 60, bitrateKbps: 8500, relayBitrateKbps: 6000, relayWidth: 1600, maxWidth: 1920, quality: 68, intervalMs: 45 },
  { id: 'game120', label: '游戏', fps: 120, bitrateKbps: 20000, relayBitrateKbps: 6000, relayWidth: 1600, maxWidth: 1920, quality: 60, intervalMs: 33 },
  { id: 'game', label: '高刷', fps: 144, bitrateKbps: 24000, relayBitrateKbps: 6000, relayWidth: 1600, maxWidth: 1920, quality: 60, intervalMs: 33 },
  { id: 'sharp', label: '超清', fps: 60, bitrateKbps: 14000, relayBitrateKbps: 12000, relayWidth: 2560, maxWidth: 0, quality: 85, intervalMs: 66 },
];

const NXV1_HEADER_BYTES = 17;
// Windows set-1 make codes. 0x100 denotes the E0 prefix.
const scanCodes = new Map<string, number>();
for (const [start, names] of [
  [0x01, 'Escape Digit1 Digit2 Digit3 Digit4 Digit5 Digit6 Digit7 Digit8 Digit9 Digit0 Minus Equal Backspace Tab'],
  [0x10, 'KeyQ KeyW KeyE KeyR KeyT KeyY KeyU KeyI KeyO KeyP BracketLeft BracketRight Enter ControlLeft'],
  [0x1e, 'KeyA KeyS KeyD KeyF KeyG KeyH KeyJ KeyK KeyL Semicolon Quote Backquote ShiftLeft Backslash'],
  [0x2c, 'KeyZ KeyX KeyC KeyV KeyB KeyN KeyM Comma Period Slash ShiftRight NumpadMultiply AltLeft Space CapsLock'],
  [0x3b, 'F1 F2 F3 F4 F5 F6 F7 F8 F9 F10 NumLock ScrollLock'],
  [0x47, 'Numpad7 Numpad8 Numpad9 NumpadSubtract Numpad4 Numpad5 Numpad6 NumpadAdd Numpad1 Numpad2 Numpad3 Numpad0 NumpadDecimal'],
  [0x64, 'F13 F14 F15 F16 F17 F18 F19 F20 F21 F22 F23'], [0x76, 'F24'],
  [0x56, 'IntlBackslash F11 F12'], [0x11c, 'NumpadEnter ControlRight'],
  [0x135, 'NumpadDivide'], [0x137, 'PrintScreen AltRight'],
  [0x147, 'Home ArrowUp PageUp'], [0x14b, 'ArrowLeft'], [0x14d, 'ArrowRight'],
  [0x14f, 'End ArrowDown PageDown Insert Delete'], [0x15b, 'MetaLeft MetaRight ContextMenu'],
] as const) {
  names.split(' ').forEach((code, i) => scanCodes.set(code, start + i));
}

export function selectDisplay(previous: DisplayInfo | undefined, next: DisplayInfo[]) {
  return next.find(d => previous && d.name === previous.name)
    ?? next.find(d => d.primary) ?? next[0];
}

interface ClickRipple {
  id: number;
  xPct: number;
  yPct: number;
  button: 'left' | 'right' | 'middle';
}

interface ActiveNativeView {
  streamId: string;
  host: string;
  port: number;
  codec: string;
  encryption: string;
  audio?: string;
  allowInput?: boolean;
}

interface Props {
  api: GatewayApi;
  session: ActiveSessionView;
  privacyEnabled: boolean;
  onTogglePrivacy: () => void;
  onOpenHighRefresh: () => void;
  onNotice: (message: string) => void;
}

function extractH264CodecFromAnnexB(data: Uint8Array): string | null {
  for (let i = 0; i + 3 < data.length; i++) {
    let startLen = 0;
    if (data[i] === 0 && data[i + 1] === 0 && data[i + 2] === 1) {
      startLen = 3;
    } else if (
      data[i] === 0 &&
      data[i + 1] === 0 &&
      data[i + 2] === 0 &&
      data[i + 3] === 1
    ) {
      startLen = 4;
    }
    if (startLen === 0) continue;
    const nalHeader = data[i + startLen];
    if (nalHeader !== undefined && (nalHeader & 0x1f) === 7) {
      const p = data[i + startLen + 1];
      const c = data[i + startLen + 2];
      const l = data[i + startLen + 3];
      if (p !== undefined && c !== undefined && l !== undefined) {
        const hex = (n: number) => n.toString(16).padStart(2, '0').toUpperCase();
        return `avc1.${hex(p)}${hex(c)}${hex(l)}`;
      }
    }
  }
  return null;
}

function mapKeyToHotkeyToken(key: string): string | null {
  switch (key) {
    case 'Enter':
      return 'enter';
    case 'Backspace':
      return 'backspace';
    case 'Tab':
      return 'tab';
    case 'Escape':
      return 'esc';
    case 'Delete':
      return 'delete';
    case 'ArrowUp':
      return 'up';
    case 'ArrowDown':
      return 'down';
    case 'ArrowLeft':
      return 'left';
    case 'ArrowRight':
      return 'right';
    case 'Home':
      return 'home';
    case 'End':
      return 'end';
    case 'PageUp':
      return 'pageup';
    case 'PageDown':
      return 'pagedown';
    case ' ':
      return 'space';
    default:
      if (/^F([1-9]|1[0-2])$/i.test(key)) return key.toLowerCase();
      if (key.length === 1) return key.toLowerCase();
      return null;
  }
}

export function RemoteDesktopCanvas(props: Props) {
  return <DesktopSession key={props.session.sessionId} {...props} />;
}

function DesktopSession({
  api,
  session,
  privacyEnabled,
  onTogglePrivacy,
  onOpenHighRefresh,
  onNotice,
}: Props) {
  const canUseWebCodecs = typeof VideoDecoder !== 'undefined' && session.device.platform === 'win32';
  const [videoMode, setVideoMode] = useState<'h264' | 'jpeg'>(canUseWebCodecs ? 'h264' : 'jpeg');
  // Keep JPEG flowing during later H.264 reconnect attempts until a decoded frame is drawn.
  const [jpegBackup, setJpegBackup] = useState(false);
  const jpegActive = useRef(false);
  const [encoderLabel, setEncoderLabel] = useState<string>('');
  const [streaming, setStreaming] = useState(true);
  const [qualityChoice, setQualityChoice] = useState<'auto' | QualityProfile['id']>('auto');
  const [autoProfile, setAutoProfile] = useState<QualityProfile['id']>('balanced');
  const [game, setGame] = useState(false);
  const [locked, setLocked] = useState(false);
  const [hint, setHint] = useState(false);
  const [caps, setCaps] = useState<{ relativeMove: boolean; xButtons: boolean }>();
  const [highRateFailed, setHighRateFailed] = useState(false);
  const preferGame = game && !highRateFailed && session.transport?.startsWith('direct-') && canUseWebCodecs &&
    (qualityChoice === 'auto' || qualityChoice === 'balanced');
  const profileId = preferGame ? 'game120' : qualityChoice === 'auto' ? autoProfile : qualityChoice;
  const [displayIndex, setDisplayIndex] = useState(0);
  const [displays, setDisplays] = useState<DisplayInfo[]>([]);
  const [hasFrame, setHasFrame] = useState(false);
  const [frameSize, setFrameSize] = useState<{ width: number; height: number } | null>(null);
  const [fps, setFps] = useState<number>(0);
  const displayRoundTrip = useRef<{ elapsed: number; at: number } | null>(null);
  const [rttSource, setRttSource] = useState('回显');
  const [rtt, setRtt] = useState<number | null>(null);
  const [streamError, setStreamError] = useState<string | null>(null);
  const [keyboardFocused, setKeyboardFocused] = useState(false);
  const [isFullscreen, setIsFullscreen] = useState(false);
  const [ripples, setRipples] = useState<ClickRipple[]>([]);
  const [quickTypeOpen, setQuickTypeOpen] = useState(false);
  const [quickTypeText, setQuickTypeText] = useState('');
  const canUseNativeStream = session.device.platform === 'win32';
  const [nativeStreamView, setNativeStreamView] = useState<ActiveNativeView | null>(null);
  const [nativeBusy, setNativeBusy] = useState(false);
  const [nativeViewerAvailable, setNativeViewerAvailable] = useState<boolean | null>(null);
  const nativeActiveRef = useRef<string | null>(null);

  const stageRef = useRef<HTMLDivElement | null>(null);
  const canvasRef = useRef<HTMLCanvasElement | null>(null);
  const frameCount = useRef(0);
  const congestion = useRef(false);
  const retryDelay = useRef(5000);
  const [topologyVersion, setTopologyVersion] = useState(0);
  const selectedDisplay = displays.find(d => d.index === displayIndex);
  const profile = QUALITY_PROFILES.find(p => p.id === profileId) ?? QUALITY_PROFILES[1];

  const gamingFps = Math.min(144, selectedDisplay?.refreshRate || 60);
  const gameSupported = canUseWebCodecs && session.transport?.startsWith('direct-') && gamingFps > 60;
  const targetFps = profile.fps > 60 ? (gameSupported ? Math.min(profile.fps, gamingFps) : 60) : profile.fps;

  useEffect(() => {
    if (preferGame || profile.fps <= 60) return;
    if (!gameSupported) setQualityChoice('balanced');
    else if (profile.id === 'game' && gamingFps <= 120) setQualityChoice('game120');
  }, [gameSupported, gamingFps, profile, preferGame]);

  const drawFrame = useCallback((source: CanvasImageSource, width: number, height: number) => {
    const canvas = canvasRef.current;
    const ctx = canvas?.getContext('2d', { alpha: false });
    if (!canvas || !ctx) return false;
    if (canvas.width !== width || canvas.height !== height) {
      canvas.width = width;
      canvas.height = height;
    }
    ctx.drawImage(source, 0, 0, width, height);
    frameCount.current++;
    setHasFrame(true);
    setFrameSize(prev => prev?.width === width && prev.height === height ? prev : { width, height });
    setStreamError(null);
    return true;
  }, []);

  useEffect(() => {
    setHasFrame(false);
    setFrameSize(null);
  }, [displayIndex, topologyVersion]);

  useEffect(() => {
    frameCount.current = 0;
    setFps(0);
    if (!streaming) return;
    let last = performance.now();
    const timer = window.setInterval(() => {
      const now = performance.now();
      setFps(Math.round(frameCount.current * 10000 / Math.max(now - last, 1)) / 10);
      frameCount.current = 0;
      last = now;
    }, 1000);
    return () => clearInterval(timer);
  }, [streaming, displayIndex, topologyVersion, videoMode]);

  // Keep the same monitor across re-indexing and follow the primary on removal.
  const selectedRef = useRef<DisplayInfo | undefined>(undefined);
  selectedRef.current = selectedDisplay;
  useEffect(() => {
    let live = true;
    let timer: number;
    const refresh = async () => {
      try {
        const started = performance.now();
        const { displays: next } = await api.rpc(session.sessionId, 'screen.displays', {});
        if (!live) return;
        const now = performance.now();
        displayRoundTrip.current = { elapsed: Math.round(now - started), at: now };
        const previous = selectedRef.current;
        const display = selectDisplay(previous, next);
        if (previous && JSON.stringify(previous) !== JSON.stringify(display)) setTopologyVersion(v => v + 1);
        setDisplays(prev => JSON.stringify(prev) === JSON.stringify(next) ? prev : next);
        setDisplayIndex(display?.index ?? 0);
      } catch { if (live) displayRoundTrip.current = null; }
      if (live) timer = window.setTimeout(refresh, 5000);
    };
    void refresh();
    return () => { live = false; clearTimeout(timer); };
  }, [api, session.sessionId]);

  useEffect(() => {
    if (!streaming) return;
    let live = true;
    let timer: number;
    let echoSupported = true;
    let good = 0;
    let poor = 0;
    const sample = async () => {
      const start = performance.now();
      let elapsed: number | null = null;
      try {
        if (echoSupported) {
          await api.rpc(session.sessionId, 'net.ping', {});
          elapsed = Math.round(performance.now() - start);
        }
      } catch (error) {
        if (/method|unknown|unsupported|未知|不支持|未实现/i.test(String(error))) echoSupported = false;
      }
      const echo = elapsed !== null;
      const fallback = displayRoundTrip.current;
      if (!echo && fallback && performance.now() - fallback.at < 10000) elapsed = fallback.elapsed;
      if (!live) return;
      setRtt(elapsed);
      setRttSource(echo ? '回显' : '显示器枚举');
      const bad = congestion.current || (elapsed !== null && elapsed > 180);
      poor = bad ? poor + 1 : 0;
      good = !bad && elapsed !== null && elapsed < 85 ? good + 1 : 0;
      congestion.current = false;
      if (poor >= 2) {
        setAutoProfile(id => id === 'sharp' ? 'balanced' : 'smooth');
        poor = 0;
      } else if (good >= 6) {
        setAutoProfile(id => id === 'smooth' ? 'balanced' : 'sharp');
        good = 0;
      }
      timer = window.setTimeout(sample, 2500);
    };
    void sample();
    return () => { live = false; clearTimeout(timer); setRtt(null); };
  }, [api, session.sessionId, session.transport, streaming]);

  const pressed = useRef(new Set<number>());
  const buttons = useRef(0);
  const pointer = useRef<number | null>(null);
  const inputQueue = useRef<CanvasInputQueue | null>(null);
  const [inputMode, setInputMode] = useState<'pending' | 'legacy' | 'stateful'>('pending');
  const notice = useRef(onNotice);
  notice.current = onNotice;

  // Reconcile the native viewer state when the canvas mounts (e.g. UI reloaded while the
  // independent D3D11 window is still running) or when switching remote sessions.
  useEffect(() => {
    if (!canUseNativeStream) {
      nativeActiveRef.current = null;
      setNativeStreamView(null);
      return;
    }
    let live = true;
    void (async () => {
      try {
        const status = await api.getNativeStreamStatus();
        if (!live) return;
        setNativeViewerAvailable(status.available);
        const active = status.activeSessions.find((item) => item.sessionId === session.sessionId);
        if (active) {
          nativeActiveRef.current = active.streamId;
          setNativeStreamView({
            streamId: active.streamId,
            host: active.host,
            port: active.port,
            codec: active.codec,
            encryption: active.encryption,
          });
          // A native window is already streaming: keep the WebView2 canvas idle to avoid double GPU load.
          setStreaming(false);
        }
      } catch {
        // Older gateways without /api/native-stream/* keep the WebView2 canvas as the default path.
      }
    })();
    return () => { live = false; };
  }, [api, session.sessionId, canUseNativeStream]);

  const activeNativeStreamId = nativeStreamView?.streamId;
  // While a native window is active, detect when the user closes it so the UI drops the stale state.
  useEffect(() => {
    if (!canUseNativeStream || !activeNativeStreamId) return;
    let live = true;
    let timer: number | undefined;
    const poll = async () => {
      try {
        const status = await api.getNativeStreamStatus();
        if (!live) return;
        setNativeViewerAvailable(status.available);
        const active = status.activeSessions.find((item) => item.sessionId === session.sessionId);
        if (!active) {
          if (nativeActiveRef.current === activeNativeStreamId) {
            nativeActiveRef.current = null;
            setNativeStreamView(null);
            notice.current('原生极速窗口已关闭，远端 Host 已自动释放；网页画布已暂停，点「已暂停」按钮即可继续实时画面。');
          }
          return;
        }
        if (active.streamId !== activeNativeStreamId) {
          nativeActiveRef.current = active.streamId;
          setNativeStreamView({
            streamId: active.streamId,
            host: active.host,
            port: active.port,
            codec: active.codec,
            encryption: active.encryption,
          });
          return;
        }
      } catch {
        // Transient gateway hiccup: keep polling while the window is believed to be active.
      }
      if (live) timer = window.setTimeout(() => { void poll(); }, 2500);
    };
    timer = window.setTimeout(() => { void poll(); }, 2500);
    return () => {
      live = false;
      if (timer !== undefined) window.clearTimeout(timer);
    };
  }, [api, session.sessionId, canUseNativeStream, activeNativeStreamId]);

  const launchNativeStream = async () => {
    if (nativeBusy) return;
    setNativeBusy(true);
    try {
      const result = await api.launchNativeStream(session.sessionId, {
        displayIndex,
        fps: targetFps,
        bitrateKbps: profile.bitrateKbps,
        codec: 'hevc',
        audio: 'pcm16',
        fullscreen: false,
      });
      nativeActiveRef.current = result.streamId;
      setNativeStreamView({
        streamId: result.streamId,
        host: result.host,
        port: result.port,
        codec: result.codec,
        encryption: result.encryption,
        audio: result.audio,
        allowInput: result.allowInput,
      });
      // Pause the WebView2 canvas to release browser H.264/JPEG GPU + bandwidth on both ends.
      setStreaming(false);
      const encryptionLabel = result.encryption === 'gcm' ? 'AES-256-GCM' : 'HMAC-SHA256';
      onNotice(
        `已打开原生极速窗口（${result.host}:${result.port} · ${result.codec.toUpperCase()} · ${encryptionLabel}）：` +
        (result.allowInput
          ? '按 Ctrl+Alt+Home 切换键鼠接管，Ctrl+Alt+G 锁鼠，F11 全屏。'
          : '只读观看，本机键鼠保持透传（未启用键鼠接管），F11 全屏。'),
      );
    } catch (error) {
      onNotice(`原生极速窗口启动失败：${error instanceof Error ? error.message : String(error)}`);
    } finally {
      setNativeBusy(false);
    }
  };

  const stopNativeStreamWindow = async () => {
    if (nativeBusy) return;
    setNativeBusy(true);
    try {
      await api.stopNativeStream(session.sessionId);
      nativeActiveRef.current = null;
      setNativeStreamView(null);
      onNotice('已关闭原生极速窗口并释放远端 Host；网页画布已暂停，点「已暂停」按钮即可继续实时画面。');
    } catch (error) {
      onNotice(`关闭原生极速窗口失败：${error instanceof Error ? error.message : String(error)}`);
    } finally {
      setNativeBusy(false);
    }
  };

  const resumeWebCanvas = async () => {
    if (nativeBusy) return;
    setNativeBusy(true);
    try {
      await api.stopNativeStream(session.sessionId).catch(() => undefined);
      nativeActiveRef.current = null;
      setNativeStreamView(null);
      setStreaming(true);
      onNotice('已关闭原生极速窗口并切回网页实时画面。');
    } finally {
      setNativeBusy(false);
    }
  };

  const closingInput = useRef(Promise.resolve());
  const resetHeld = useCallback(() => {
    pressed.current.clear();
    buttons.current = 0;
    pointer.current = null;
  }, []);
  const releaseInput = useCallback(() => {
    resetHeld();
    inputQueue.current?.release();
  }, [resetHeld]);

  useEffect(() => {
    if (videoMode !== 'h264' || !streaming) return;
    let live = true;
    let decoder: VideoDecoder | undefined;
    let codec = '';
    let needKey = true;
    let lastDraw = performance.now();
    let firstDraw: number | undefined;
    let lastRequest = -Infinity;
    const relay = session.transport === 'relay';
    const url = new URL(`/api/sessions/${encodeURIComponent(session.sessionId)}/video`, DEFAULT_GATEWAY_URL);
    url.protocol = url.protocol === 'https:' ? 'wss:' : 'ws:';
    const accessPin = new URLSearchParams(window.location.search).get('accessPin') || window.localStorage.getItem('nexdesk_access_pin');
    if (accessPin) url.searchParams.set('pin', accessPin);
    url.searchParams.set('displayIndex', String(displayIndex));
    url.searchParams.set('fps', String(targetFps));
    url.searchParams.set('bitrateKbps', String(relay ? profile.relayBitrateKbps : profile.bitrateKbps));
    url.searchParams.set('maxWidth', String(relay ? profile.relayWidth : profile.maxWidth));
    const ws = new WebSocket(url);
    ws.binaryType = 'arraybuffer';

    const fallback = () => {
      if (!live) return;
      live = false;
      releaseInput();
      if (targetFps > 60) {
        if (targetFps <= 120) setHighRateFailed(true);
        setQualityChoice(targetFps > 120 ? 'game120' : 'balanced');
        setStreamError(targetFps > 120 ? '高刷出画中断，正在以 120 fps 重试' : '高刷出画中断，正在以 60 fps 重试');
        return;
      }
      jpegActive.current = true;
      setJpegBackup(true);
      setVideoMode('jpeg');
      setEncoderLabel('');
      setStreamError('H.264 中断，正在接入截图画面');
    };
    const requestKey = () => {
      const now = performance.now();
      if (ws.readyState === WebSocket.OPEN && now - lastRequest >= 1000) {
        lastRequest = now;
        ws.send('{"type":"keyframe"}');
      }
    };
    // DXGI sends changes only. A keyframe request asks for the current desktop
    // even when it is static. Fail over only if the host cannot redraw it.
    const watchdog = window.setInterval(() => {
      const idle = performance.now() - lastDraw;
      if (idle > (firstDraw === undefined ? 12000 : 8000)) fallback();
      else if (idle > 3500) requestKey();
    }, 1000);

    ws.onmessage = (event) => {
      if (!live) return;
      if (typeof event.data === 'string') {
        try {
          const msg = JSON.parse(event.data);
          if (msg.type === 'video.ready') setEncoderLabel(msg.encoder || 'H.264');
          else if (msg.type === 'video.unavailable') fallback();
        } catch { /* Ignore unrelated control messages. */ }
        return;
      }
      if (!(event.data instanceof ArrayBuffer) || event.data.byteLength <= NXV1_HEADER_BYTES) return;
      const view = new DataView(event.data);
      const length = view.getUint32(13, true);
      if (view.getUint32(0) !== 0x4e585631 || length === 0 || length !== view.byteLength - NXV1_HEADER_BYTES) return;
      const key = Boolean(view.getUint8(4) & 1);
      if (!key && (needKey || (decoder?.decodeQueueSize ?? 0) > 3)) {
        if (!needKey) congestion.current = true;
        needKey = true;
        requestKey();
        return;
      }
      try {
        const data = new Uint8Array(event.data, NXV1_HEADER_BYTES);
        if (key) {
          const next = extractH264CodecFromAnnexB(data) ?? (codec || 'avc1.42E01F');
          if (!decoder || next !== codec) {
            if (decoder && decoder.state !== 'closed') decoder.close();
            decoder = new VideoDecoder({
              output: frame => {
                try {
                  if (!live || !drawFrame(frame, frame.displayWidth, frame.displayHeight)) return;
                  if (jpegActive.current) {
                    jpegActive.current = false;
                    setJpegBackup(false);
                  }
                  lastDraw = performance.now();
                  firstDraw ??= lastDraw;
                  if (lastDraw - firstDraw > 8000) retryDelay.current = 5000;
                } catch { fallback(); }
                finally { frame.close(); }
              },
              error: fallback,
            });
            decoder.configure({ codec: next, optimizeForLatency: true, hardwareAcceleration: 'prefer-hardware' });
            codec = next;
          }
          needKey = false;
        }
        decoder?.decode(new EncodedVideoChunk({
          type: key ? 'key' : 'delta', timestamp: view.getUint32(9, true) * 1000, data,
        }));
      } catch { fallback(); }
    };
    ws.onerror = fallback;
    ws.onclose = fallback;
    return () => {
      live = false;
      clearInterval(watchdog);
      ws.onmessage = ws.onclose = ws.onerror = null;
      ws.close();
      if (decoder && decoder.state !== 'closed') decoder.close();
    };
  }, [videoMode, streaming, session.sessionId, session.transport, displayIndex, topologyVersion, profile, targetFps, drawFrame, releaseInput]);

  useEffect(() => {
    if (!streaming || videoMode !== 'jpeg' || !canUseWebCodecs) return;
    const timer = window.setTimeout(() => {
      retryDelay.current = Math.min(60000, retryDelay.current * 2);
      setVideoMode('h264');
    }, retryDelay.current);
    return () => clearTimeout(timer);
  }, [streaming, videoMode, canUseWebCodecs]);

  useEffect(() => {
    if ((!jpegBackup && videoMode !== 'jpeg') || !streaming) return;
    let live = true;
    let timer: number;
    const relay = session.transport === 'relay';
    const capture = async () => {
      const start = performance.now();
      try {
        const shot = await api.rpc(session.sessionId, 'screen.capture', {
          displayIndex, format: 'jpeg', quality: relay ? profile.quality - 8 : profile.quality,
          maxWidth: relay ? profile.relayWidth : profile.maxWidth,
        });
        if (!live) return;
        const image = new Image();
        image.src = `data:${shot.mimeType};base64,${shot.base64}`;
        await image.decode();
        if (!live) return;
        if (videoMode === 'h264' && !jpegActive.current) return;
        drawFrame(image, image.naturalWidth, image.naturalHeight);
        if (performance.now() - start > 300) congestion.current = true;
      } catch (error) {
        if (live && (videoMode === 'jpeg' || jpegActive.current)) {
          releaseInput();
          setStreamError(error instanceof Error ? error.message : String(error));
        }
      }
      if (live) timer = window.setTimeout(capture, Math.max(0, profile.intervalMs - (performance.now() - start)));
    };
    void capture();
    return () => { live = false; clearTimeout(timer); };
  }, [api, session.sessionId, session.transport, streaming, videoMode, displayIndex, topologyVersion, profile, drawFrame, jpegBackup, releaseInput]);

  useEffect(() => {
    const onFsChange = () => {
      const active = document.fullscreenElement === stageRef.current;
      setIsFullscreen(active);
      if (!active) {
        gameFullscreen.current = false;
        releaseInput();
        if (document.pointerLockElement === canvasRef.current) document.exitPointerLock();
      }
    };
    document.addEventListener('fullscreenchange', onFsChange);
    return () => document.removeEventListener('fullscreenchange', onFsChange);
  }, []);

  const canControl = session.grantedScopes.includes('input_control');

  const resolveRemoteCoords = useCallback(
    (clientX: number, clientY: number, clamp = false): { x: number; y: number; xPct: number; yPct: number } | null => {
      const surface = canvasRef.current;
      if (!surface || !frameSize) return null;
      const rect = surface.getBoundingClientRect();
      if (rect.width <= 0 || rect.height <= 0) return null;

      const imgRatio = frameSize.width / frameSize.height;
      const boxRatio = rect.width / rect.height;
      let renderW = rect.width;
      let renderH = rect.height;
      let offsetX = 0;
      let offsetY = 0;

      if (boxRatio > imgRatio) {
        renderW = rect.height * imgRatio;
        offsetX = (rect.width - renderW) / 2;
      } else {
        renderH = rect.width / imgRatio;
        offsetY = (rect.height - renderH) / 2;
      }

      let relX = (clientX - rect.left - offsetX) / renderW;
      let relY = (clientY - rect.top - offsetY) / renderH;
      if (!clamp && (relX < 0 || relX > 1 || relY < 0 || relY > 1)) return null;
      relX = Math.max(0, Math.min(1, relX));
      relY = Math.max(0, Math.min(1, relY));

      const activeDisplay = displays.find((d) => d.index === displayIndex);
      const dispX = activeDisplay?.x ?? 0;
      const dispY = activeDisplay?.y ?? 0;
      const dispW = activeDisplay?.width ?? frameSize.width;
      const dispH = activeDisplay?.height ?? frameSize.height;

      return {
        x: Math.round(dispX + relX * (dispW - 1)),
        y: Math.round(dispY + relY * (dispH - 1)),
        xPct: ((clientX - rect.left) / rect.width) * 100,
        yPct: ((clientY - rect.top) / rect.height) * 100,
      };
    },
    [displayIndex, displays, frameSize],
  );

  const pushRipple = (xPct: number, yPct: number, button: 'left' | 'right' | 'middle') => {
    const id = Date.now() + Math.random();
    setRipples((prev) => [...prev.slice(-4), { id, xPct, yPct, button }]);
    window.setTimeout(() => {
      setRipples((prev) => prev.filter((r) => r.id !== id));
    }, 450);
  };

  const gameReady = canControl && streaming && inputMode === 'stateful' && caps?.relativeMove;
  const gameActive = useRef(false);
  const gameFullscreen = useRef(false);
  const requestLock = async () => {
    const canvas = canvasRef.current;
    if (!canvas || !gameActive.current) return;
    stageRef.current?.focus();
    try {
      await canvas.requestPointerLock({ unadjustedMovement: true });
    } catch {
      if (!gameActive.current) return;
      try { await canvas.requestPointerLock(); }
      catch { notice.current('锁鼠失败，请点击画面重试，或按 Ctrl+Alt+G 退出游戏模式'); }
    }
  };
  const toggleGame = () => {
    releaseInput();
    if (gameActive.current) {
      gameActive.current = false;
      setGame(false);
      if (document.pointerLockElement === canvasRef.current) document.exitPointerLock();
      if (gameFullscreen.current && document.fullscreenElement === stageRef.current)
        void document.exitFullscreen().catch(() => {});
      gameFullscreen.current = false;
    } else if (gameReady) {
      gameActive.current = true;
      setHighRateFailed(false);
      setGame(true);
      // Fullscreen consumes transient activation. Request pointer lock first.
      void requestLock();
      const stage = stageRef.current;
      if (stage?.requestFullscreen && !document.fullscreenElement) {
        gameFullscreen.current = true;
        void stage.requestFullscreen().catch(() => { gameFullscreen.current = false; });
      }
    }
  };

  useEffect(() => {
    const canvas = canvasRef.current;
    let held = false;
    let timer: number;
    const changed = () => {
      const active = !!canvas && document.pointerLockElement === canvas;
      if (active && !gameActive.current) { document.exitPointerLock(); return; }
      if (held && !active) {
        resetHeld();
        inputQueue.current?.release(true);
      }
      held = active;
      setLocked(active);
      setHint(active);
      clearTimeout(timer);
      if (active) timer = window.setTimeout(() => setHint(false), 3000);
    };
    document.addEventListener('pointerlockchange', changed);
    return () => {
      clearTimeout(timer);
      document.removeEventListener('pointerlockchange', changed);
      if (canvas && document.pointerLockElement === canvas) document.exitPointerLock();
    };
  }, [resetHeld]);

  useEffect(() => {
    if (!game || !locked || !isFullscreen) return;
    const keyboard = (navigator as Navigator & { keyboard?: {
      lock?(keys: string[]): Promise<void>; unlock?(): void;
    } }).keyboard;
    void keyboard?.lock?.(['Tab','AltLeft','AltRight','MetaLeft','MetaRight','Space']).catch(() => {});
    return () => { keyboard?.unlock?.(); releaseInput(); };
  }, [game, locked, isFullscreen, releaseInput]);

  useEffect(() => {
    if (game && (!canControl || !streaming || (inputMode !== 'pending' && !gameReady))) toggleGame();
  }, [game, canControl, streaming, inputMode, gameReady]);
  useEffect(() => {
    if (!canControl) return;
    let live = true;
    let queue: CanvasInputQueue | undefined;
    let modern = false;
    setInputMode('pending');
    setCaps(undefined);
    const setup = closingInput.current.then(async () => {
      if (!live) return;
      if (session.device.platform === 'win32') {
        modern = await api.rpc(session.sessionId, 'input.state', { events: [{ kind: 'probe' }] })
          .then(result => {
            if (live) setCaps(result?.capabilities);
            return result?.ok === true;
          }, () => false);
      }
      if (!live) return;
      queue = new CanvasInputQueue(api, session.sessionId, modern, error => {
        if (!live) return;
        resetHeld();
        notice.current(`远端输入失败：${error instanceof Error ? error.message : String(error)}`);
      });
      if (modern) await queue.connect();
      if (!live) return;
      inputQueue.current = queue;
      setInputMode(modern ? 'stateful' : 'legacy');
    });
    const timer = window.setInterval(() => {
      if (modern && (pressed.current.size || buttons.current)) inputQueue.current?.push({ kind: 'keepalive' });
    }, 1500);
    const hidden = () => { if (document.hidden) releaseInput(); };
    window.addEventListener('blur', releaseInput);
    window.addEventListener('pagehide', releaseInput);
    document.addEventListener('visibilitychange', hidden);
    return () => {
      live = false;
      window.removeEventListener('blur', releaseInput);
      window.removeEventListener('pagehide', releaseInput);
      document.removeEventListener('visibilitychange', hidden);
      clearInterval(timer);
      resetHeld();
      inputQueue.current = null;
      closingInput.current = queue ? queue.close() : setup;
    };
  }, [api, canControl, session.sessionId, session.device.platform, session.transport, releaseInput, resetHeld]);

  useEffect(() => { releaseInput(); }, [displayIndex, topologyVersion, streaming, releaseInput]);

  const handlePointer = (e: React.PointerEvent<HTMLCanvasElement>) => {
    const down = e.type === 'pointerdown';
    if (down) {
      stageRef.current?.focus();
      if (!canControl) { onNotice('当前会话无键鼠权限'); return; }
    }
    const queue = inputQueue.current;
    if (!canControl || !streaming || !queue || !e.isPrimary) return;
    if (pointer.current !== null && pointer.current !== e.pointerId) return;
    const relative = document.pointerLockElement === e.currentTarget;
    if (e.button === 3 || e.button === 4) e.preventDefault();
    if (game && !relative) {
      if (down) { e.preventDefault(); void requestLock(); }
      return;
    }
    const next = e.buttons & 31;
    const changed = buttons.current ^ next;
    if (relative) {
      e.preventDefault();
      if (e.type === 'pointermove') {
        let dx = Math.round(e.movementX), dy = Math.round(e.movementY);
        while (dx || dy) {
          const x = Math.max(-4096, Math.min(4096, dx));
          const y = Math.max(-4096, Math.min(4096, dy));
          queue.push({ kind: 'move_rel', dx: x, dy: y });
          dx -= x;
          dy -= y;
        }
      }
    }
    const pos = relative ? null : resolveRemoteCoords(e.clientX, e.clientY, pointer.current !== null);
    if (!relative && !pos) return;
    if (!relative && down) {
      e.preventDefault();
      pointer.current = e.pointerId;
      e.currentTarget.setPointerCapture(e.pointerId);
    }
    if (pos && pointer.current === null) {
      if (e.type === 'pointermove' && !e.buttons) queue.push({ kind: 'move', x: pos.x, y: pos.y });
      return;
    }
    buttons.current = next;
    for (const [mask, button] of [[1, 'left'], [2, 'right'], [4, 'middle'], [8, 'x1'], [16, 'x2']] as const) {
      if (!(changed & mask)) continue;
      const held = Boolean(next & mask);
      const side = button === 'x1' || button === 'x2';
      if (side && !caps?.xButtons) continue;
      if (held && pos && !side) pushRipple(pos.xPct, pos.yPct, button);
      if (queue.modern) queue.push({ kind: 'button', button, down: held, ...(pos && { x: pos.x, y: pos.y }) });
      else if (!held && pos && !side) queue.push({ kind: 'click', button, x: pos.x, y: pos.y });
    }
    if (pos && !changed && e.type === 'pointermove') queue.push({ kind: 'move', x: pos.x, y: pos.y });
    if (!next) pointer.current = null;
  };

  useEffect(() => {
    const canvas = canvasRef.current;
    if (!canvas || !canControl || !streaming) return;
    const wheel = (e: WheelEvent) => {
      const relative = document.pointerLockElement === canvas;
      const pos = relative ? null : resolveRemoteCoords(e.clientX, e.clientY);
      if ((!relative && !pos) || !inputQueue.current) return;
      e.preventDefault();
      inputQueue.current.push({ kind: 'wheel', ...(pos && { x: pos.x, y: pos.y }),
        deltaY: -3 * Math.sign(e.deltaY), deltaX: 3 * Math.sign(e.deltaX) });
    };
    canvas.addEventListener('wheel', wheel, { passive: false });
    return () => canvas.removeEventListener('wheel', wheel);
  }, [canControl, streaming, resolveRemoteCoords]);

  const handleKey = (e: React.KeyboardEvent<HTMLDivElement>) => {
    if (!canControl || !streaming || !inputQueue.current || e.nativeEvent.isComposing) return;
    const down = e.type === 'keydown';
    if (e.code === 'KeyG' && e.ctrlKey && e.altKey && (game || gameReady)) {
      e.preventDefault();
      if (down && !e.repeat) toggleGame();
      return;
    }
    if (game && e.code === 'Escape') {
      if (down && document.pointerLockElement) document.exitPointerLock();
      return;
    }
    const scan = scanCodes.get(e.code);
    if (inputQueue.current.modern && scan !== undefined) {
      e.preventDefault();
      if ((!down || e.repeat) && !pressed.current.has(scan)) return;
      if (down) pressed.current.add(scan);
      else pressed.current.delete(scan);
      inputQueue.current.push({ kind: 'key', scan, down, repeat: e.repeat });
      return;
    }
    if (!down || ['Shift', 'Control', 'Alt', 'Meta'].includes(e.key)) return;
    e.preventDefault();
    if (e.key.length === 1 && !e.ctrlKey && !e.altKey && !e.metaKey) {
      inputQueue.current.push({ kind: 'text', text: e.key });
      return;
    }
    const token = mapKeyToHotkeyToken(e.key);
    if (!token) return;
    const keys: string[] = [];
    if (e.ctrlKey) keys.push('ctrl');
    if (e.altKey) keys.push('alt');
    if (e.shiftKey) keys.push('shift');
    if (e.metaKey) keys.push('win');
    inputQueue.current.push({ kind: 'hotkey', keys: [...keys, token] });
  };

  const sendHotkey = async (keys: string[], label: string) => {
    if (!canControl) {
      onNotice('当前会话未授予键鼠操控权限');
      return;
    }
    if (!inputQueue.current) return onNotice('输入通道尚未就绪');
    inputQueue.current.push({ kind: 'hotkey', keys, sent: () => onNotice(`已发送快捷键：${label}`) });
  };

  const clipboardEpoch = useRef(0);
  useEffect(() => {
    const cancel = () => { clipboardEpoch.current++; };
    window.addEventListener('blur', cancel);
    return () => { cancel(); window.removeEventListener('blur', cancel); };
  }, [session.sessionId]);

  const pushClipboardToRemote = async () => {
    const epoch = ++clipboardEpoch.current;
    try {
      const text = await navigator.clipboard.readText();
      if (epoch !== clipboardEpoch.current) return;
      if (!text) {
        onNotice('本机剪贴板为空');
        return;
      }
      await api.rpc(session.sessionId, 'clipboard.set', { text });
      onNotice(`已推送本机剪贴板到远端（${text.length} 字）`);
    } catch (err) {
      onNotice(`推送剪贴板失败：${err instanceof Error ? err.message : String(err)}`);
    }
  };

  const pullClipboardFromRemote = async () => {
    const epoch = ++clipboardEpoch.current;
    try {
      const res = await api.rpc(session.sessionId, 'clipboard.get', {});
      if (epoch !== clipboardEpoch.current) return;
      if (!res.text) {
        onNotice('远端剪贴板为空');
        return;
      }
      await navigator.clipboard.writeText(res.text);
      onNotice(`已拉取远端剪贴板到本机（${res.text.length} 字）`);
    } catch (err) {
      onNotice(`拉取剪贴板失败：${err instanceof Error ? err.message : String(err)}`);
    }
  };

  const handleSendQuickText = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!quickTypeText) return;
    if (!canControl || !inputQueue.current) return onNotice('输入通道不可用');
    inputQueue.current.push({ kind: 'text', text: quickTypeText, sent: () => {
      setQuickTypeText('');
      setQuickTypeOpen(false);
      onNotice('已将文字输入到远端焦点位置');
    } });
  };

  const toggleFullscreen = async () => {
    if (!stageRef.current) return;
    if (document.fullscreenElement) {
      await document.exitFullscreen();
    } else {
      await stageRef.current.requestFullscreen();
    }
  };

  return (
    <div className="live-desk-wrap">
      <div className="live-toolbar">
        <div className="live-toolbar-group">
          {canUseNativeStream && (nativeStreamView ? (
            <button
              className="btn primary"
              onClick={() => void stopNativeStreamWindow()}
              disabled={nativeBusy}
              title="原生极速窗口正在运行；关闭它将同时停止远端 Host，释放采集与编码资源"
            >
              <Zap size={14} />
              {nativeBusy ? '正在关闭…' : '关闭原生窗口'}
            </button>
          ) : (
            <button
              className="btn primary"
              onClick={() => void launchNativeStream()}
              disabled={nativeBusy || nativeViewerAvailable === false}
              title={nativeViewerAvailable === false
                ? '本机未找到 NexDesk.Stream.Viewer.exe（原生串流组件未安装），无法打开原生极速窗口；网页实时画面仍可正常使用'
                : '一键打开原生极速窗口：自动协商一次性 AES-256-GCM 密钥、选出最快直连 IP，并暂停网页画布释放 GPU'}
            >
              <Zap size={14} />
              {nativeBusy ? '正在打开原生窗口…' : '原生极速窗口'}
            </button>
          ))}
          {canUseNativeStream && nativeViewerAvailable === false && !nativeStreamView && (
            <span className="pill" title="本机未找到 NexDesk.Stream.Viewer.exe（原生串流组件未安装），请重新安装完整发行包">
              原生窗口不可用：缺少 NexDesk.Stream.Viewer.exe
            </span>
          )}
          <button
            className={`btn ${streaming ? 'primary' : ''}`}
            onClick={() => {
              if (streaming) setStreaming(false);
              else if (nativeStreamView) void resumeWebCanvas();
              else setStreaming(true);
            }}
            disabled={!streaming && Boolean(nativeStreamView) && nativeBusy}
            title={streaming
              ? '暂停网页实时画面以释放带宽与 GPU'
              : nativeStreamView ? '继续网页实时画面' : '网页画面已暂停，点击继续实时画面'}
          >
            {streaming ? <Pause size={14} /> : <Play size={14} />}
            {streaming ? '实时画面' : nativeStreamView ? '继续实时画面' : '已暂停'}
          </button>

          {canControl && <button className={game ? 'btn primary' : 'btn'} aria-pressed={game}
            title="Ctrl+Alt+G 开关游戏模式，Esc 解锁" disabled={!game && !gameReady} onClick={toggleGame}>
            游戏模式{game ? (locked ? ' · 已锁鼠' : ' · 点击画面锁鼠') : ''}
          </button>}
          <select
            className="select"
            aria-label="画质"
            value={qualityChoice}
            onChange={(e) => setQualityChoice(e.target.value as typeof qualityChoice)}
          >
            <option value="auto">自动（{profile.label}）</option>
            {QUALITY_PROFILES.map((p) => (
              <option key={p.id} value={p.id} disabled={p.fps > 60 && (!gameSupported || (p.id === 'game' && gamingFps <= 120))}>
                {p.id === 'game120' ? (gameSupported ? '游戏 · ' + Math.min(120, gamingFps) + ' fps' : '游戏 · 需直连和高刷屏') :
                  p.id === 'game' ? (gameSupported && gamingFps > 120 ? '高刷 · 最高 ' + gamingFps + ' fps' : '高刷 · 需直连和 120 Hz 以上屏幕') : p.label}
              </option>
            ))}
          </select>

          {displays.length > 1 && (
            <select
              className="select mono"
              value={displayIndex}
              onChange={(e) => setDisplayIndex(Number(e.target.value))}
            >
              {displays.map((d) => (
                <option key={d.index} value={d.index}>
                  屏幕 #{d.index} ({d.width}×{d.height}{d.refreshRate ? ' · ' + d.refreshRate + ' Hz' : ''}{d.isVirtual ? ' 虚拟屏' : ''})
                </option>
              ))}
            </select>
          )}

          <span className="pill cyan mono" title={`控制端到被控端的 RPC 往返时间（${rttSource}），包含请求处理时间`}>
            {streaming ? `${fps} FPS · RTT ${rtt === null ? '—' : rtt + ' ms'} · ${videoMode === 'h264' && !jpegBackup ? 'H.264' : 'JPEG'}` : '已暂停'}
          </span>
          {nativeStreamView && (
            <span
              className="pill cyan mono"
              title="原生 D3D11 零拷贝直连窗口正在运行；关闭该窗口会自动释放远端 Host"
            >
              原生极速运行中 · {nativeStreamView.host}:{nativeStreamView.port} · {nativeStreamView.codec.toUpperCase()} · {nativeStreamView.encryption === 'gcm' ? 'AES-256-GCM' : 'HMAC'}
            </span>
          )}
          {canControl && inputMode === 'legacy' && <span className="pill" title="旧版被控端支持点击、文本和快捷键">兼容输入</span>}
          {videoMode === 'h264' && encoderLabel && (
            <span className="pill mono">{encoderLabel}</span>
          )}
          {frameSize && (
            <span className="pill mono">
              <Monitor size={11} />
              {frameSize.width}×{frameSize.height}
            </span>
          )}
        </div>

        <div className="live-toolbar-group">
          <button className="btn" onClick={() => setQuickTypeOpen((v) => !v)}>
            <Keyboard size={14} />
            输入文本
          </button>
          <button className="btn" onClick={() => void pushClipboardToRemote()}>
            <Clipboard size={14} />
            推剪贴板
          </button>
          <button className="btn" onClick={() => void pullClipboardFromRemote()}>
            拉剪贴板
          </button>
          <button
            className={`btn ${privacyEnabled ? 'danger' : ''}`}
            title="上次请求仅代表已发送指令，键鼠活动可唤醒显示器"
            onClick={onTogglePrivacy}
          >
            <EyeOff size={14} />
            {privacyEnabled ? '请求唤醒显示器' : '请求显示器熄屏'}
          </button>
          <button className="btn" onClick={onOpenHighRefresh}>
            <Zap size={14} color="#34e8c6" />
            高刷串流
          </button>
          <button className="btn" onClick={() => void toggleFullscreen()}>
            {isFullscreen ? <Minimize2 size={14} /> : <Maximize2 size={14} />}
          </button>
        </div>
      </div>

      <div className="hotkey-strip">
        <button className="pill clickable" onClick={() => void sendHotkey(['win', 'd'], 'Win+D')}>
          Win+D
        </button>
        <button className="pill clickable" onClick={() => void sendHotkey(['alt', 'tab'], 'Alt+Tab')}>
          Alt+Tab
        </button>
        <button className="pill clickable" onClick={() => void sendHotkey(['ctrl', 'c'], 'Ctrl+C')}>
          Ctrl+C
        </button>
        <button className="pill clickable" onClick={() => void sendHotkey(['ctrl', 'v'], 'Ctrl+V')}>
          Ctrl+V
        </button>
        <button
          className="pill clickable"
          onClick={() => void sendHotkey(['ctrl', 'shift', 'esc'], '任务管理器')}
        >
          任务管理器
        </button>
      </div>

      {quickTypeOpen && (
        <form className="quick-type-bar" onSubmit={handleSendQuickText}>
          <input
            className="input"
            placeholder="输入要发送到远端的文本…"
            value={quickTypeText}
            onChange={(e) => setQuickTypeText(e.target.value)}
            autoFocus
          />
          <button className="btn primary" type="submit">
            发送
          </button>
        </form>
      )}

      <div
        ref={stageRef}
        tabIndex={0}
        className={`live-stage ${keyboardFocused ? 'focused' : ''}`}
        onFocus={() => setKeyboardFocused(true)}
        onBlur={() => { setKeyboardFocused(false); releaseInput(); }}
        onKeyDown={handleKey}
        onKeyUp={handleKey}
        onContextMenu={(e) => e.preventDefault()}
      >
        <div className="live-img-holder">
          <canvas
            ref={canvasRef}
            aria-label="远端实时画面"
            style={{ visibility: hasFrame ? 'visible' : 'hidden', touchAction: 'none', cursor: locked ? 'none' : undefined }}
            onAuxClick={e => e.preventDefault()}
            onMouseDown={e => { if (e.button >= 3) e.preventDefault(); }}
            onMouseUp={e => { if (e.button >= 3) e.preventDefault(); }}
            onPointerDown={handlePointer}
            onPointerMove={handlePointer}
            onPointerUp={handlePointer}
            onPointerCancel={releaseInput}
            onLostPointerCapture={() => { if (pointer.current !== null) releaseInput(); }}
          />
          {game && <span className="live-overlay-warn" style={{ pointerEvents: 'none',
            opacity: !locked || hint ? 1 : 0, transition: 'opacity .3s' }}>
            {locked ? '已锁鼠，按 Esc 解锁' : '点击画面重新锁鼠'} · Ctrl+Alt+G 开关游戏模式
          </span>}
          {ripples.map((r) => (
            <span
              key={r.id}
              className={`click-ripple ${r.button}`}
              style={{ left: `${r.xPct}%`, top: `${r.yPct}%` }}
            />
          ))}
          {!hasFrame && (
            <div className="live-placeholder">
              {streaming
                ? <RefreshCw size={22} className="spin" color="#34e8c6" />
                : <Pause size={22} color="#34e8c6" />}
              <div>
                {streaming
                  ? '正在启动远端视频流...'
                  : nativeStreamView
                    ? '已切换到原生极速窗口，网页画布已暂停以释放 GPU 与带宽。'
                    : '网页画面已暂停。点「已暂停」按钮继续实时画面。'}
              </div>
              {streamError && <div className="banner-error">{streamError}</div>}
            </div>
          )}
        </div>

        {streamError && hasFrame && (
          <div className="live-overlay-warn">
            画面传输中断：{streamError}（正在自动重连...）
          </div>
        )}
      </div>
    </div>
  );
}
