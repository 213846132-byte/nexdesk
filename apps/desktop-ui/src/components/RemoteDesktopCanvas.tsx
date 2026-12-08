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
import type { DisplayInfo } from '@nexdesk/protocol';
import type { ActiveSessionView, GatewayApi } from '../api';

interface QualityProfile {
  id: 'smooth' | 'balanced' | 'sharp';
  label: string;
  maxWidth: number;
  quality: number;
  intervalMs: number;
}

const QUALITY_PROFILES: QualityProfile[] = [
  // Capture cost is dominated by GDI + JPEG, and scaling costs more than a
  // higher JPEG quality. Native resolution avoids the bicubic pass entirely:
  // ~42 ms/frame on a 2560x1440 display, i.e. ~22 fps end to end.
  { id: 'smooth', label: '流畅', maxWidth: 0, quality: 50, intervalMs: 33 },
  { id: 'balanced', label: '高清', maxWidth: 0, quality: 68, intervalMs: 45 },
  { id: 'sharp', label: '超清', maxWidth: 0, quality: 85, intervalMs: 66 },
];

interface ClickRipple {
  id: number;
  xPct: number;
  yPct: number;
  button: 'left' | 'right' | 'middle';
}

interface Props {
  api: GatewayApi;
  session: ActiveSessionView;
  privacyEnabled: boolean;
  onTogglePrivacy: () => void;
  onOpenHighRefresh: () => void;
  onNotice: (message: string) => void;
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

export function RemoteDesktopCanvas({
  api,
  session,
  privacyEnabled,
  onTogglePrivacy,
  onOpenHighRefresh,
  onNotice,
}: Props) {
  const [streaming, setStreaming] = useState(true);
  const [profileId, setProfileId] = useState<QualityProfile['id']>('balanced');
  const [displayIndex, setDisplayIndex] = useState(0);
  const [displays, setDisplays] = useState<DisplayInfo[]>([]);
  const [hasFrame, setHasFrame] = useState(false);
  const [frameSize, setFrameSize] = useState<{ width: number; height: number } | null>(null);
  const [fps, setFps] = useState<number>(0);
  const [frameMs, setFrameMs] = useState<number>(0);
  const [streamError, setStreamError] = useState<string | null>(null);
  const [keyboardFocused, setKeyboardFocused] = useState(false);
  const [isFullscreen, setIsFullscreen] = useState(false);
  const [ripples, setRipples] = useState<ClickRipple[]>([]);
  const [quickTypeOpen, setQuickTypeOpen] = useState(false);
  const [quickTypeText, setQuickTypeText] = useState('');

  const stageRef = useRef<HTMLDivElement | null>(null);
  const imgRef = useRef<HTMLImageElement | null>(null);
  const hasFrameRef = useRef(false);
  const frameTimestamps = useRef<number[]>([]);
  const lastStatsAt = useRef(0);
  const profileRef = useRef<QualityProfile>(QUALITY_PROFILES[1]);
  const streamingRef = useRef(streaming);
  const displayRef = useRef(displayIndex);

  useEffect(() => {
    profileRef.current = QUALITY_PROFILES.find((p) => p.id === profileId) ?? QUALITY_PROFILES[1];
  }, [profileId]);

  useEffect(() => {
    streamingRef.current = streaming;
  }, [streaming]);

  useEffect(() => {
    displayRef.current = displayIndex;
  }, [displayIndex]);

  // Query displays once per session
  useEffect(() => {
    let cancelled = false;
    hasFrameRef.current = false;
    setHasFrame(false);
    setStreamError(null);
    setDisplayIndex(0);
    void api
      .rpc(session.sessionId, 'sys.info', {})
      .then((info) => {
        if (!cancelled && Array.isArray(info.displays)) {
          setDisplays(info.displays);
        }
      })
      .catch(() => {});
    return () => {
      cancelled = true;
    };
  }, [api, session.sessionId]);

  // Continuous adaptive frame loop. Frames are written straight into the <img>
  // element so React does not re-render the whole pane 20 times per second.
  useEffect(() => {
    let alive = true;
    let timerId: number | undefined;
    const isRelay = session.transport === 'relay';

    const captureOnce = async () => {
      if (!alive || !streamingRef.current) return;
      const profile = profileRef.current;
      const started = performance.now();
      try {
        const shot = await api.rpc(session.sessionId, 'screen.capture', {
          displayIndex: displayRef.current,
          format: 'jpeg',
          quality: isRelay ? Math.min(profile.quality, 55) : profile.quality,
          maxWidth: isRelay ? Math.min(profile.maxWidth || 1280, 1280) : profile.maxWidth,
        });
        if (!alive) return;

        const elapsed = Math.round(performance.now() - started);
        const image = imgRef.current;
        if (image) {
          image.src = `data:${shot.mimeType};base64,${shot.base64}`;
        }
        if (!hasFrameRef.current) {
          hasFrameRef.current = true;
          setHasFrame(true);
        }
        setFrameSize((prev) =>
          prev && prev.width === shot.width && prev.height === shot.height
            ? prev
            : { width: shot.width, height: shot.height },
        );
        setStreamError(null);

        const now = performance.now();
        const stamps = frameTimestamps.current;
        stamps.push(now);
        while (stamps.length > 0 && now - (stamps[0] as number) > 2000) {
          stamps.shift();
        }
        if (now - lastStatsAt.current > 500) {
          lastStatsAt.current = now;
          setFps(Number((stamps.length / 2).toFixed(1)));
          setFrameMs(elapsed);
        }
      } catch (err) {
        if (!alive) return;
        setStreamError(err instanceof Error ? err.message : String(err));
      }

      if (alive && streamingRef.current) {
        const period = profileRef.current.intervalMs;
        const waitMs = Math.max(0, period - (performance.now() - started));
        timerId = window.setTimeout(() => void captureOnce(), waitMs);
      }
    };

    if (streaming) {
      void captureOnce();
    }

    return () => {
      alive = false;
      if (timerId !== undefined) window.clearTimeout(timerId);
    };
  }, [api, session.sessionId, session.transport, streaming]);

  useEffect(() => {
    const onFsChange = () => setIsFullscreen(Boolean(document.fullscreenElement));
    document.addEventListener('fullscreenchange', onFsChange);
    return () => document.removeEventListener('fullscreenchange', onFsChange);
  }, []);

  const canControl = session.grantedScopes.includes('input_control');

  const resolveRemoteCoords = useCallback(
    (clientX: number, clientY: number): { x: number; y: number; xPct: number; yPct: number } | null => {
      const img = imgRef.current;
      if (!img || !frameSize) return null;
      const rect = img.getBoundingClientRect();
      if (rect.width <= 0 || rect.height <= 0) return null;

      // Account for object-fit: contain letterboxing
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

      const relX = (clientX - rect.left - offsetX) / renderW;
      const relY = (clientY - rect.top - offsetY) / renderH;
      if (relX < 0 || relX > 1 || relY < 0 || relY > 1) return null;

      const activeDisplay = displays.find((d) => d.index === displayIndex);
      const dispX = activeDisplay?.x ?? 0;
      const dispY = activeDisplay?.y ?? 0;
      const dispW = activeDisplay?.width ?? frameSize.width;
      const dispH = activeDisplay?.height ?? frameSize.height;

      return {
        x: Math.round(dispX + relX * dispW),
        y: Math.round(dispY + relY * dispH),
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

  // Coalesce hover movement to ~33 Hz so a fast mouse cannot flood the RPC channel.
  const moveState = useRef<{ timer?: number; x: number; y: number }>({ x: 0, y: 0 });
  useEffect(
    () => () => {
      if (moveState.current.timer !== undefined) {
        window.clearTimeout(moveState.current.timer);
      }
    },
    [],
  );

  const handleMouseMove = (e: React.MouseEvent<HTMLImageElement>) => {
    if (!canControl) return;
    const pos = resolveRemoteCoords(e.clientX, e.clientY);
    if (!pos) return;
    const state = moveState.current;
    state.x = pos.x;
    state.y = pos.y;
    if (state.timer !== undefined) return;
    state.timer = window.setTimeout(() => {
      state.timer = undefined;
      void api.rpc(session.sessionId, 'input.move', { x: state.x, y: state.y }).catch(() => {});
    }, 30);
  };

  const handleMouseClick = async (e: React.MouseEvent<HTMLImageElement>, doubleClick = false) => {
    stageRef.current?.focus();
    if (!canControl) {
      onNotice('当前会话无键鼠权限');
      return;
    }
    const pos = resolveRemoteCoords(e.clientX, e.clientY);
    if (!pos) return;
    const button: 'left' | 'right' | 'middle' = e.button === 2 ? 'right' : e.button === 1 ? 'middle' : 'left';
    pushRipple(pos.xPct, pos.yPct, button);
    try {
      await api.rpc(session.sessionId, 'input.click', {
        x: pos.x,
        y: pos.y,
        button,
        doubleClick,
      });
    } catch (err) {
      onNotice(`远端点击失败：${err instanceof Error ? err.message : String(err)}`);
    }
  };

  const handleWheel = async (e: React.WheelEvent<HTMLImageElement>) => {
    if (!canControl) return;
    e.preventDefault();
    const pos = resolveRemoteCoords(e.clientX, e.clientY);
    try {
      await api.rpc(session.sessionId, 'input.scroll', {
        deltaY: e.deltaY > 0 ? -3 : 3,
        ...(pos ? { x: pos.x, y: pos.y } : {}),
      });
    } catch {
      // ignore transient scroll errors
    }
  };

  const handleKeyDown = async (e: React.KeyboardEvent<HTMLDivElement>) => {
    if (!canControl || !keyboardFocused) return;
    if (['Shift', 'Control', 'Alt', 'Meta'].includes(e.key)) return;
    e.preventDefault();

    const modifiers: string[] = [];
    if (e.ctrlKey) modifiers.push('ctrl');
    if (e.altKey) modifiers.push('alt');
    if (e.shiftKey) modifiers.push('shift');
    if (e.metaKey) modifiers.push('win');

    try {
      if (modifiers.length === 0 && e.key.length === 1 && !e.ctrlKey && !e.altKey && !e.metaKey) {
        await api.rpc(session.sessionId, 'input.type', { text: e.key, pressEnter: false });
        return;
      }
      const token = mapKeyToHotkeyToken(e.key);
      if (!token) return;
      await api.rpc(session.sessionId, 'input.hotkey', { keys: [...modifiers, token] });
    } catch (err) {
      onNotice(`键盘发送失败：${err instanceof Error ? err.message : String(err)}`);
    }
  };

  const sendHotkey = async (keys: string[], label: string) => {
    if (!canControl) {
      onNotice('当前会话未授予键鼠操控权限');
      return;
    }
    try {
      await api.rpc(session.sessionId, 'input.hotkey', { keys });
      onNotice(`已发送快捷键：${label}`);
    } catch (err) {
      onNotice(`发送快捷键失败：${err instanceof Error ? err.message : String(err)}`);
    }
  };

  const pushClipboardToRemote = async () => {
    try {
      const text = await navigator.clipboard.readText();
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
    try {
      const res = await api.rpc(session.sessionId, 'clipboard.get', {});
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
    try {
      await api.rpc(session.sessionId, 'input.type', { text: quickTypeText, pressEnter: false });
      setQuickTypeText('');
      setQuickTypeOpen(false);
      onNotice('已将文字输入到远端焦点位置');
    } catch (err) {
      onNotice(`文字输入失败：${err instanceof Error ? err.message : String(err)}`);
    }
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
      {/* Control Toolbar */}
      <div className="live-toolbar">
        <div className="live-toolbar-group">
          <button
            className={`btn ${streaming ? 'primary' : ''}`}
            onClick={() => setStreaming((v) => !v)}
          >
            {streaming ? <Pause size={14} /> : <Play size={14} />}
            {streaming ? '实时画面' : '已暂停'}
          </button>

          <select
            className="select"
            value={profileId}
            onChange={(e) => setProfileId(e.target.value as QualityProfile['id'])}
          >
            {QUALITY_PROFILES.map((p) => (
              <option key={p.id} value={p.id}>
                {p.label}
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
                  屏幕 #{d.index} ({d.width}×{d.height}{d.isVirtual ? ' 虚拟屏' : ''})
                </option>
              ))}
            </select>
          )}

          <span className="pill cyan mono">
            {fps > 0 ? `${fps} FPS · ${frameMs}ms` : '连接中…'}
          </span>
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
            onClick={onTogglePrivacy}
          >
            <EyeOff size={14} />
            {privacyEnabled ? '恢复屏幕' : '隐私黑屏'}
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

      {/* Hotkey bar */}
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

      {/* Live Interactive Stage */}
      <div
        ref={stageRef}
        tabIndex={0}
        className={`live-stage ${keyboardFocused ? 'focused' : ''}`}
        onFocus={() => setKeyboardFocused(true)}
        onBlur={() => setKeyboardFocused(false)}
        onKeyDown={(e) => void handleKeyDown(e)}
        onContextMenu={(e) => e.preventDefault()}
      >
        <div className="live-img-holder">
          <img
            ref={imgRef}
            alt="远端实时画面"
            draggable={false}
            style={hasFrame ? undefined : { visibility: 'hidden' }}
            onMouseMove={handleMouseMove}
            onMouseDown={(e) => {
              if (e.button === 2 || e.button === 1) {
                void handleMouseClick(e, false);
              }
            }}
            onClick={(e) => void handleMouseClick(e, false)}
            onDoubleClick={(e) => void handleMouseClick(e, true)}
            onWheel={(e) => void handleWheel(e)}
          />
          {ripples.map((r) => (
            <span
              key={r.id}
              className={`click-ripple ${r.button}`}
              style={{ left: `${r.xPct}%`, top: `${r.yPct}%` }}
            />
          ))}
          {!hasFrame && (
            <div className="live-placeholder">
              <RefreshCw size={22} className="spin" color="#34e8c6" />
              <div>正在拉取远端实时桌面画面...</div>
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
