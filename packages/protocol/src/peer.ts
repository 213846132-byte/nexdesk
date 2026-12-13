import { RTCPeerConnection, type RTCDataChannel } from 'werift';
import { NXV1_HEADER_BYTES, NXV1_MAX_PAYLOAD_BYTES, readVideoHeader } from './messages.js';

export type PeerSignal = { type: 'session.rtc'; sessionId: string; negotiation: string; kind: 'offer' | 'answer'; sdp: string };
type Callbacks = {
  signal: (value: PeerSignal) => void;
  data: (message: string | Buffer) => void;
  ready: (rtt: number) => void;
  closed: () => void;
};

// A peer is scoped to one signaling-authorized session. SDP is never accepted from an unsigned URL or LAN discovery.
export function iceServer(signaling: string) {
  const value = process.env.NEXDESK_STUN?.trim() ??
    (signaling === process.env.NEXDESK_HOSTED_SERVER?.trim() ? 'stun:stun.l.google.com:19302' : '');
  return /^stun:[a-z0-9.-]+:\d{1,5}$/i.test(value) ? value : undefined;
}

const maxPayload = 16 * 1024 * 1024;
const chunk = 16 * 1024 - 5;
export class PeerLink {
  private readonly pc: RTCPeerConnection;
  private channel?: RTCDataChannel;
  private deadline?: NodeJS.Timeout;
  private interval?: NodeJS.Timeout;
  private stopped = false;
  private receiving?: {kind: number; data: Buffer; offset: number};
  private pingAt = 0;
  private misses = 0;
  private videoNeedsKey = true;
  active = false;
  constructor(private readonly id: string, readonly negotiation: string, stun: string | undefined,
    private readonly cb: Callbacks) {
    this.pc = new RTCPeerConnection({
      iceServers: stun ? [{urls: stun}] : [], iceUseDefaultStunServer: false,
      iceUseIpv6: false, iceUseTcp: false, iceGatheringCompletion: 'blocking',
    });
    this.pc.connectionStateChange.subscribe(state => {
      if (state === 'failed' || state === 'closed' || state === 'disconnected') this.close();
    });
    this.pc.onDataChannel.subscribe(channel => this.attach(channel));
    this.deadline = setTimeout(() => this.close(), 18000);
    this.deadline.unref();
  }

  async offer() {
    this.attach(this.pc.createDataChannel('nexdesk-1', {ordered: true}));
    await this.pc.setLocalDescription(await this.pc.createOffer());
    this.signal('offer');
  }

  private signal(kind: PeerSignal['kind']) {
    const sdp = this.pc.localDescription?.sdp;
    if (this.stopped || !sdp) return;
    this.cb.signal({type: 'session.rtc', sessionId: this.id, negotiation: this.negotiation, kind, sdp});
  }

  async accept(signal: PeerSignal) {
    if (this.stopped || signal.sessionId !== this.id || signal.negotiation !== this.negotiation ||
        signal.sdp.length > 32768 || !/^m=application /m.test(signal.sdp) ||
        (signal.sdp.match(/^m=/gm) ?? []).length !== 1 || (signal.sdp.match(/^a=candidate:/gm) ?? []).length > 32) {
      throw Error('Invalid RTC offer or answer');
    }
    await this.pc.setRemoteDescription({type: signal.kind, sdp: signal.sdp});
    if (signal.kind === 'offer' && !this.stopped) {
      await this.pc.setLocalDescription(await this.pc.createAnswer());
      this.signal('answer');
    }
  }

  private attach(channel: RTCDataChannel) {
    if (this.channel || this.stopped || channel.label !== 'nexdesk-1') { channel.close(); return; }
    this.channel = channel;
    channel.onMessage.subscribe(value => {
      if (this.stopped || !Buffer.isBuffer(value)) return;
      try { this.consume(value); } catch { this.close(); }
    });
    const opened = () => {
      if (this.interval || this.stopped) return;
      const ping = () => {
        if (this.pingAt && ++this.misses >= 3) return this.close();
        this.pingAt = Date.now();
        try { channel.send(Buffer.from([2])); } catch { this.close(); }
      };
      this.interval = setInterval(ping, 3500);
      this.interval.unref();
      ping();
    };
    channel.stateChanged.subscribe(state => {
      if (state === 'open') opened();
      if (state === 'closed' || state === 'closing') this.close();
    });
    if (channel.readyState === 'open') opened();
  }

  private consume(data: Buffer) {
    if (data.length === 1 && data[0] === 2) { this.channel?.send(Buffer.from([3])); return; }
    if (data.length === 1 && data[0] === 3) {
      if (!this.pingAt) return;
      const rtt = Math.max(0, Date.now() - this.pingAt);
      this.pingAt = this.misses = 0;
      clearTimeout(this.deadline);
      if (!this.active) { this.active = true; this.cb.ready(rtt); }
      return;
    }
    if (data.length <= 5 || data.length > chunk + 5) return this.close();
    const kind = data[0]!;
    const total = data.readUInt32BE(1);
    if (kind > 1 || total < 1 || total > (kind ? NXV1_HEADER_BYTES + NXV1_MAX_PAYLOAD_BYTES : maxPayload)) return this.close();
    const message = this.receiving ??= {kind, data: Buffer.allocUnsafe(total), offset: 0};
    if (message.kind !== kind || message.data.length !== total || message.offset + data.length - 5 > total) return this.close();
    message.offset += data.copy(message.data, message.offset, 5);
    if (message.offset !== total) return;
    this.receiving = undefined;
    if (kind) {
      const header = readVideoHeader(message.data);
      if (!header || total !== header.payloadLen + NXV1_HEADER_BYTES) return this.close();
      this.cb.data(message.data);
    } else this.cb.data(message.data.toString());
  }

  send(value: string | Buffer): boolean {
    const dc = this.channel;
    if (!dc || dc.readyState !== 'open' || !this.active || this.stopped) return false;
    const video = Buffer.isBuffer(value);
    if (video) {
      const key = Boolean(value[4]! & 1);
      if (dc.bufferedAmount > (key ? 2_000_000 : 512000)) { this.videoNeedsKey = true; return true; }
      if (!key && this.videoNeedsKey) return true;
      this.videoNeedsKey = false;
    }
    const bytes = video ? value : Buffer.from(value);
    if (!bytes.length || bytes.length > maxPayload || dc.bufferedAmount > maxPayload) return false;
    try {
      for (let i = 0; i < bytes.length; i += chunk) {
        const packet = Buffer.allocUnsafe(5 + Math.min(chunk, bytes.length - i));
        packet[0] = video ? 1 : 0;
        packet.writeUInt32BE(bytes.length, 1);
        bytes.copy(packet, 5, i, i + chunk);
        dc.send(packet);
      }
      return true;
    } catch {
      this.close();
      // Never retry a command whose delivery is indeterminate.
      return true;
    }
  }

  close() {
    if (this.stopped) return;
    this.stopped = true;
    this.active = false;
    clearTimeout(this.deadline);
    clearInterval(this.interval);
    this.receiving = undefined;
    this.cb.closed();
    void this.pc.close().catch(() => {});
  }
}
