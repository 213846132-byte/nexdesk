// A single, compact wire format for system playback. Each read carries at most 120 ms.
export const SYSTEM_AUDIO_SAMPLE_RATE = 24_000;
export const SYSTEM_AUDIO_MAX_READ_BYTES = systemAudioReadLimit(SYSTEM_AUDIO_SAMPLE_RATE);

export function systemAudioReadLimit(sampleRate: number): number {
  return (sampleRate === 48000 ? 48000 : SYSTEM_AUDIO_SAMPLE_RATE) * 2 * 120 / 1000;
}

export interface SystemAudioStreamParams {
  streamId: string;
  sampleRate?: 48000;
}

export type SystemAudioReadResult =
  | { state: 'pending' }
  | { state: 'playing'; pcmBase64: string }
  | { state: 'ended'; reason: 'stopped' | 'denied' | 'expired' | 'unavailable' };
