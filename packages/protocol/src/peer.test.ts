import test from 'node:test';
import assert from 'node:assert/strict';
import {PeerLink} from './peer.js';
import {randomUUID} from 'node:crypto';

test('ICE pair round-trips fragmented control and NXV1 frames without public STUN', {timeout: 25000}, async t => {
  const negotiation = randomUUID();
  let a!: PeerLink, b!: PeerLink;
  t.after(() => { a?.close(); b?.close(); });
  const packet = Buffer.alloc(70000, 7);
  packet.write('NXV1');
  packet[4] = 1;
  packet.writeUInt32LE(packet.length - 17, 13);
  const text = 'NexDesk'.repeat(10000);
  await new Promise<void>((resolve, reject) => {
    let ready = 0;
    const open = () => { if (++ready === 2) a.send(text); };
    const closed = () => reject(Error('unexpected close'));
    a = new PeerLink('id', negotiation, undefined, {
      signal: signal => void b.accept(signal).catch(reject), ready: open, closed,
      data: data => { try { assert.deepEqual(data, packet); resolve(); } catch (e) { reject(e); } }
    });
    b = new PeerLink('id', negotiation, undefined, {
      signal: signal => void a.accept(signal).catch(reject), ready: open, closed,
      data: data => { try { assert.equal(data, text); b.send(packet); } catch (e) { reject(e); } }
    });
    void a.offer().catch(reject);
  });
});
