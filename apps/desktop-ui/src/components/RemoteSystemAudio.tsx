import { useEffect, useRef, useState } from 'react';
import {
  SYSTEM_AUDIO_MAX_READ_BYTES,
  SYSTEM_AUDIO_SAMPLE_RATE,
  type SystemAudioReadResult,
} from '@nexdesk/protocol/audio';
import type { ActiveSessionView, GatewayApi } from '../api';

interface RemoteSystemAudioProps {
  api: GatewayApi;
  session: ActiveSessionView;
}

const END_MESSAGE: Record<Extract<SystemAudioReadResult, { state: 'ended' }>['reason'], string> = {
  stopped: '被控端已停止共享系统声音',
  denied: '被控端未同意共享系统声音',
  expired: '系统声音共享已到期',
  unavailable: '被控端无法共享默认播放设备的声音',
};

export function scheduleSystemAudio(audio: BaseAudioContext, pcmBase64: string, scheduledUntil: number): number {
  if (!pcmBase64) return scheduledUntil;
  const bytes = atob(pcmBase64);
  if (bytes.length > SYSTEM_AUDIO_MAX_READ_BYTES || bytes.length % 2 !== 0) {
    throw new Error('系统声音分片格式无效');
  }
  const now = audio.currentTime;
  if (scheduledUntil > now + 0.15) return scheduledUntil;

  const buffer = audio.createBuffer(1, bytes.length / 2, SYSTEM_AUDIO_SAMPLE_RATE);
  const samples = buffer.getChannelData(0);
  for (let i = 0; i < samples.length; i++) {
    const value = bytes.charCodeAt(i * 2) | (bytes.charCodeAt(i * 2 + 1) << 8);
    samples[i] = (value < 32768 ? value : value - 65536) / 32768;
  }
  const node = audio.createBufferSource();
  node.buffer = buffer;
  node.connect(audio.destination);
  node.onended = () => node.disconnect();
  const start = scheduledUntil > now ? scheduledUntil : now + 0.04;
  node.start(start);
  return start + buffer.duration;
}

export function RemoteSystemAudio({ api, session }: RemoteSystemAudioProps) {
  const { sessionId } = session;
  const canRequest = session.device.platform === 'win32' && session.grantedScopes.includes('view_screen') &&
    typeof AudioContext !== 'undefined';
  const [supportedSession, setSupportedSession] = useState<string>();
  const [state, setState] = useState<'off' | 'pending' | 'playing'>('off');
  const [notice, setNotice] = useState('');
  const stopRef = useRef<(message?: string) => void>(undefined);

  useEffect(() => {
    setSupportedSession(undefined);
    setState('off');
    setNotice('');
    if (!canRequest) return;
    const probe = new AbortController();
    void api.rpc(sessionId, 'audio.status', {}, undefined, AbortSignal.any([
      probe.signal, AbortSignal.timeout(3_000),
    ])).then(({ available }) => {
      if (available && !probe.signal.aborted) setSupportedSession(sessionId);
    }).catch(() => { /* Older agents, bridges and relays have no audio capability. */ });

    const onPageHide = () => stopRef.current?.('');
    window.addEventListener('pagehide', onPageHide);
    return () => {
      probe.abort();
      window.removeEventListener('pagehide', onPageHide);
      stopRef.current?.();
    };
  }, [api, sessionId, canRequest]);

  function start() {
    if (stopRef.current) return;
    let audio: AudioContext;
    try {
      audio = new AudioContext();
    } catch {
      setNotice('当前浏览器无法播放系统声音');
      return;
    }
    const lifetime = new AbortController();
    let streamId: string | undefined;
    let timer: number | undefined;
    let scheduledUntil = 0;
    let markedPlaying = false;
    const callDeadline = () => AbortSignal.timeout(2_500);

    function stop(message?: string) {
      if (lifetime.signal.aborted) return;
      lifetime.abort();
      stopRef.current = undefined;
      window.clearTimeout(timer);
      void audio.close().catch(() => {});
      if (streamId) release(streamId);
      if (message !== undefined) {
        setState('off');
        setNotice(message);
      }
    }

    function release(id: string) {
      void api.rpc(sessionId, 'audio.stop', { streamId: id }, undefined, callDeadline()).catch(() => {});
    }

    function fail(error: unknown) {
      stop(error instanceof Error ? error.message : '系统声音连接中断');
    }

    async function read(id: string) {
      const started = performance.now();
      try {
        const result = await api.rpc(sessionId, 'audio.read', { streamId: id }, undefined, AbortSignal.any([
          lifetime.signal, callDeadline(),
        ]));
        if (lifetime.signal.aborted) return;
        if (result.state === 'ended') {
          streamId = undefined;
          stop(END_MESSAGE[result.reason]);
          return;
        }
        if (result.state === 'playing') {
          if (!markedPlaying) {
            markedPlaying = true;
            setState('playing');
          }
          scheduledUntil = scheduleSystemAudio(audio, result.pcmBase64, scheduledUntil);
        }
        const interval = result.state === 'pending' ? 250 : 50;
        timer = window.setTimeout(() => void read(id), Math.max(0, interval - (performance.now() - started)));
      } catch (error) {
        fail(error);
      }
    }

    stopRef.current = stop;
    setState('pending');
    setNotice('');
    // Resume while the browser still recognizes the initiating click.
    void audio.resume().then(async () => {
      if (lifetime.signal.aborted) return;
      // Keep the start reply alive after cancellation so that a late grant can
      // still be stopped immediately. The host also has a short no-read timeout.
      const stream = await api.rpc(sessionId, 'audio.start', {}, undefined, callDeadline());
      if (lifetime.signal.aborted) {
        release(stream.streamId);
        return;
      }
      streamId = stream.streamId;
      void read(streamId);
    }).catch(fail);
  }

  if (!canRequest || supportedSession !== sessionId) return null;
  return (
    <div className="remote-system-audio">
      <button type="button" onClick={() => state === 'off' ? start() : stopRef.current?.('')}>
        {state === 'off' ? '请求系统声音' : state === 'pending' ? '取消声音请求' : '停止系统声音'}
      </button>
      <span className="muted" role="status">
        {state === 'pending' ? ' 等待被控端在本机确认' : state === 'playing' ? ' 正在接收系统声音' : notice}
      </span>
    </div>
  );
}
