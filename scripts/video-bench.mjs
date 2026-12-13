// node scripts/video-bench.mjs <isolated WinBridge.exe> [seconds=30] [report.json]
import { execFile, spawn } from 'node:child_process';
import { once } from 'node:events';
import { mkdir, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { createRequire } from 'node:module';
import { cpus, machine, release, version } from 'node:os';
import { dirname, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';

const uiRequire = createRequire(new URL('../apps/desktop-ui/package.json', import.meta.url));
const agentRequire = createRequire(new URL('../apps/agent/package.json', import.meta.url));
const { chromium } = uiRequire('playwright');
const { WebSocketServer } = agentRequire('ws');
const [, , bridgePath, secondsArg = '30', outputPath] = process.argv;
const seconds = Number(secondsArg);
if (!bridgePath || !Number.isInteger(seconds) || seconds < 5 || seconds > 120) {
  throw new Error('Usage: node scripts/video-bench.mjs <WinBridge.exe> [5–120 seconds] [report.json]');
}
const output = outputPath ? resolve(outputPath) : fileURLToPath(
  new URL('../release/goal-20261213/video-bench.json', import.meta.url));
const targets = [60, 120, 144];
const bitrate = 8_000_000;
const warmupMs = 4000;

function installViewer() {
  if (typeof VideoDecoder === 'undefined') throw new Error('WebCodecs VideoDecoder unavailable');
  const canvas = document.querySelector('canvas');
  const context = canvas.getContext('2d');
  const probe = document.createElement('canvas');
  probe.width = 12;
  probe.height = 8;
  const probeContext = probe.getContext('2d', { willReadFrequently: true });
  const arrivals = new Map();
  const draws = [];
  const errors = [];
  const codecs = [];
  const pixelSignatures = new Set();
  let maxProbeColors = 0;
  let maxDecodeQueue = 0;
  let dimensions;
  let decoder;
  let codec;
  const socket = new WebSocket(`ws://${location.host}/video`);
  socket.binaryType = 'arraybuffer';
  const fail = error => errors.push(String(error));
  socket.onerror = () => fail('Loopback WebSocket error');

  socket.onmessage = event => {
    const receivedMs = performance.now();
    try {
      const packet = new DataView(event.data);
      if (packet.byteLength <= 17 || packet.getUint32(0) !== 0x4e585631 ||
          packet.getUint16(5, true) !== 1920 || packet.getUint16(7, true) !== 1080 ||
          packet.getUint32(13, true) !== packet.byteLength - 17) throw new Error('Invalid NXV1 frame');
      const key = Boolean(packet.getUint8(4) & 1);
      const timestamp = packet.getUint32(9, true) * 1000;
      const data = new Uint8Array(event.data, 17);
      // WinBridge normalizes the stream to four-byte Annex B start codes.
      if (key && data[0] === 0 && data[1] === 0 && data[2] === 0 && data[3] === 1 && (data[4] & 31) === 7) {
        const nextCodec = `avc1.${Array.from(data.subarray(5, 8), byte => byte.toString(16).padStart(2, '0')).join('')}`;
        if (!decoder || nextCodec !== codec) {
          if (decoder && decoder.state !== 'closed') decoder.close();
          decoder = new VideoDecoder({
            output(frame) {
              try {
                const size = [frame.displayWidth, frame.displayHeight];
                if (size[0] !== canvas.width || size[1] !== canvas.height) throw new Error(`Unexpected decoded size ${size}`);
                dimensions = size;
                context.drawImage(frame, 0, 0);
                draws.push({ captureMs: frame.timestamp / 1000, receivedMs: arrivals.get(frame.timestamp),
                  drawnMs: performance.now() });
                arrivals.delete(frame.timestamp);
                // Confirm color and motion during warmup. Avoid readbacks in the measurement window.
                if (draws.length <= 12) {
                  probeContext.drawImage(canvas, 0, 0, probe.width, probe.height);
                  const pixels = probeContext.getImageData(0, 0, probe.width, probe.height).data;
                  const colors = new Set();
                  for (let i = 0; i < pixels.length; i += 4) {
                    colors.add(`${pixels[i] >> 3},${pixels[i + 1] >> 3},${pixels[i + 2] >> 3}`);
                  }
                  pixelSignatures.add(Array.from(pixels).join(','));
                  maxProbeColors = Math.max(maxProbeColors, colors.size);
                }
              } catch (error) { fail(error); }
              finally { frame.close(); }
            },
            error: fail,
          });
          decoder.configure({ codec: nextCodec, optimizeForLatency: true, hardwareAcceleration: 'prefer-hardware' });
          codec = nextCodec;
          codecs.push(codec);
        }
      }
      if (!decoder) throw new Error('First NXV1 frame lacks an SPS/IDR');
      arrivals.set(timestamp, receivedMs);
      decoder.decode(new EncodedVideoChunk({ type: key ? 'key' : 'delta', timestamp, data }));
      maxDecodeQueue = Math.max(maxDecodeQueue, decoder.decodeQueueSize);
    } catch (error) { fail(error); }
  };
  window.videoBench = {
    state: () => ({ count: draws.length, errors, closed: socket.readyState === WebSocket.CLOSED }),
    results: () => ({ draws, errors, codecs, dimensions, maxDecodeQueue, maxProbeColors,
      distinctProbeFrames: pixelSignatures.size }),
  };
}

function startBridge(fps, onPacket) {
  const child = spawn(resolve(bridgePath), ['stream-h264', '--test-pattern', 'true', '--fps', String(fps),
    '--bitrate', String(bitrate)], { windowsHide: true, stdio: 'pipe' });
  const diagnostics = [];
  const packets = [];
  let ready;
  let failure;
  let resolveClock;
  let backlog = Buffer.alloc(0);
  const closed = new Promise(resolveClose => child.once('close', (code, signal) => resolveClose({ code, signal })));
  child.on('error', error => { failure = error; });
  child.stdin.on('error', error => { failure = error; });
  createInterface({ input: child.stderr }).on('line', line => {
    const receivedMs = performance.now();
    let data;
    try { data = JSON.parse(line); }
    catch { diagnostics.push(line); return; }
    if (Number.isFinite(data.benchClockMs)) resolveClock?.({ remoteMs: data.benchClockMs, receivedMs });
    else if (data.ok && data.source === 'offscreen-pattern') ready = data;
    else diagnostics.push(line);
  });
  child.stdout.on('data', chunk => {
    if (failure) return;
    backlog = backlog.length ? Buffer.concat([backlog, chunk]) : chunk;
    while (backlog.length >= 17) {
      const length = backlog.readUInt32LE(13);
      if (backlog.readUInt32BE(0) !== 0x4e585631 || !length || length > 8 * 1024 * 1024) {
        failure = new Error('Invalid NXV1 packet on stdout');
        return;
      }
      if (backlog.length < 17 + length) break;
      const captureMs = backlog.readUInt32LE(9);
      if (packets.length && captureMs <= packets.at(-1).captureMs) {
        failure = new Error('Non-increasing NXV1 timestamps');
        return;
      }
      packets.push({ captureMs, receivedMs: performance.now(), bytes: length });
      onPacket(backlog.subarray(0, 17 + length));
      backlog = backlog.subarray(17 + length);
    }
  });
  return {
    packets, diagnostics,
    get ready() { return ready; },
    check() {
      if (failure) throw failure;
      if (child.exitCode !== null || child.signalCode !== null) throw new Error(`WinBridge exited (${child.exitCode ?? child.signalCode})`);
    },
    async probeClock() {
      const sentMs = performance.now();
      const sample = await withTimeout(new Promise(resolveProbe => {
        resolveClock = resolveProbe;
        child.stdin.write('bench-clock\n');
      }), 1500, 'WinBridge clock probe').finally(() => { resolveClock = undefined; });
      return clockSample(sentMs, sample.remoteMs, sample.receivedMs);
    },
    async stop() {
      if (child.exitCode === null && child.signalCode === null) child.stdin.end('stop\n');
      const watchdog = setTimeout(() => child.kill(), 2500);
      try { return { ...await closed, trailingStdoutBytes: backlog.length }; }
      finally { clearTimeout(watchdog); }
    },
  };
}

async function withTimeout(promise, ms, label) {
  const controller = new AbortController();
  try {
    return await Promise.race([promise, delay(ms, undefined, { signal: controller.signal }).then(() => {
      throw new Error(`${label} timed out`);
    })]);
  } finally { controller.abort(); }
}

const rounded = value => Math.round(value * 1000) / 1000;
const clockSample = (sentMs, remoteMs, receivedMs) => ({
  roundTripMs: receivedMs - sentMs, offsetMs: (sentMs + receivedMs) / 2 - remoteMs,
});
async function calibrate(probe) {
  const samples = [];
  for (let i = 0; i < 12; i++) samples.push(await probe());
  return samples.reduce((best, sample) => sample.roundTripMs < best.roundTripMs ? sample : best);
}

function distribution(values) {
  if (!values.length) return null;
  values.sort((a, b) => a - b);
  const pct = p => rounded(values[Math.ceil(p * values.length) - 1]);
  return { count: values.length, min: rounded(values[0]), p50: pct(0.5), p95: pct(0.95),
    p99: pct(0.99), max: pct(1) };
}

function summarize(result, packets, viewer, window, nativeClock, browserClock) {
  const [first, last] = window;
  const inWindow = value => value >= first && value < last;
  const selected = packets.filter(frame => inWindow(frame.receivedMs));
  const browserToNode = value => value + browserClock.start.offsetMs;
  const selectedDraws = viewer.draws.filter(frame => inWindow(browserToNode(frame.drawnMs)));
  const drawnByCapture = new Map(viewer.draws.map(frame => [frame.captureMs, frame]));
  const countBySecond = values => {
    const bins = Array(seconds).fill(0);
    for (const value of values) bins[Math.floor((value - first) / 1000)]++;
    return bins;
  };
  const inputBySecond = countBySecond(selected.map(frame => frame.receivedMs));
  const drawBySecond = countBySecond(selectedDraws.map(frame => browserToNode(frame.drawnMs)));
  const paired = selected.filter(frame => drawnByCapture.has(frame.captureMs));
  const fromSource = frame => frame.captureMs + nativeClock.start.offsetMs;
  const receivedToDraw = paired.map(frame => drawnByCapture.get(frame.captureMs))
    .map(frame => frame.drawnMs - frame.receivedMs);
  const target = result.requestedFps;
  return {
    ...result, durationSeconds: seconds,
    codecStrings: viewer.codecs, decodedDimensions: viewer.dimensions,
    patternProbe: { distinctFrames: viewer.distinctProbeFrames, maxColorsPerFrame: viewer.maxProbeColors },
    nxv1: { frames: selected.length, fps: rounded(selected.length / seconds), framesPerSecond: inputBySecond,
      h264PayloadMbps: rounded(selected.reduce((sum, frame) => sum + frame.bytes, 0) * 8 / seconds / 1e6),
      outputInterarrivalMs: distribution(selected.slice(1).map((frame, i) => frame.receivedMs - selected[i].receivedMs)) },
    canvas: { draws: selectedDraws.length, fps: rounded(selectedDraws.length / seconds), drawsPerSecond: drawBySecond,
      missingDrawsForReceivedCohort: selected.length - paired.length, maxDecodeQueue: viewer.maxDecodeQueue,
      interdrawMs: distribution(selectedDraws.slice(1).map((frame, i) => frame.drawnMs - selectedDraws[i].drawnMs)),
      errors: viewer.errors },
    latencyMs: {
      sourceToNodeNxv1: distribution(selected.map(frame => frame.receivedMs - fromSource(frame))),
      browserReceiveToCanvasDraw: distribution(receivedToDraw),
      sourceToCanvasDraw: distribution(paired.map(frame => browserToNode(drawnByCapture.get(frame.captureMs).drawnMs) - fromSource(frame))),
    },
    clockCalibration: { native: nativeClock, browser: browserClock },
    meetsTarget: [selected.length, selectedDraws.length].every(count => count >= target * seconds * 0.97) &&
      [...inputBySecond, ...drawBySecond].every(count => count >= target * 0.9) &&
      paired.length >= selected.length * 0.99 && !viewer.errors.length &&
      viewer.distinctProbeFrames > 1 && viewer.maxProbeColors > 1 &&
      !result.socketError && result.bridgeExit.code === 0 && result.bridgeExit.trailingStdoutBytes === 0,
  };
}

async function run(browser, fps) {
  const result = { requestedFps: fps, meetsTarget: false };
  const http = createServer((request, response) => {
    response.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
    response.end('<!doctype html><meta charset="utf-8"><canvas width="1920" height="1080"></canvas>');
  });
  const sockets = new WebSocketServer({ server: http, path: '/video' });
  let bridge;
  let page;
  try {
    http.listen(0, '127.0.0.1');
    await once(http, 'listening');
    page = await browser.newPage({ viewport: { width: 1920, height: 1080 } });
    await page.goto(`http://127.0.0.1:${http.address().port}/`);
    const media = await page.context().newCDPSession(page);
    const decoderProperties = new Map();
    media.on('Media.playerPropertiesChanged', ({ properties }) => {
      for (const { name, value } of properties) {
        if (/VideoDecoder|PlatformVideo/i.test(name)) decoderProperties.set(name, value);
      }
    });
    await media.send('Media.enable');
    const connected = once(sockets, 'connection');
    await page.evaluate(installViewer);
    const [peer] = await withTimeout(connected, 5000, 'Chromium loopback connection');
    peer.on('error', error => { result.socketError = String(error); });
    let maxLoopbackBufferedBytes = 0;
    bridge = startBridge(fps, packet => {
      if (peer.readyState === 1) peer.send(packet);
      maxLoopbackBufferedBytes = Math.max(maxLoopbackBufferedBytes, peer.bufferedAmount);
    });
    result.bridgeDiagnostics = bridge.diagnostics;
    const starting = performance.now();
    while (!bridge.ready || bridge.packets.length < 20) {
      bridge.check();
      if (performance.now() - starting > 10_000) throw new Error('WinBridge did not emit initial NXV1 packets');
      await delay(50);
    }
    result.encoder = bridge.ready;
    if (!bridge.ready.hardwareMft) throw new Error('A hardware Media Foundation transform was not selected');
    await page.waitForFunction(() => {
      const state = window.videoBench.state();
      return state.count >= 12 || state.errors.length || state.closed;
    }, null, { timeout: 8000 });
    const initial = await page.evaluate(() => window.videoBench.state());
    if (initial.errors.length || initial.count < 12) throw new Error(initial.errors[0] ?? 'No initial canvas draws');
    await delay(Math.max(0, starting + warmupMs - performance.now()));

    const browserProbe = async () => {
      const sent = performance.now();
      const remote = await page.evaluate(() => performance.now());
      return clockSample(sent, remote, performance.now());
    };
    const nativeClock = { start: await calibrate(bridge.probeClock) };
    const browserClock = { start: await calibrate(browserProbe) };
    const first = performance.now();
    const last = first + seconds * 1000;
    await delay(seconds * 1000 + 300);
    bridge.check();
    nativeClock.end = await calibrate(bridge.probeClock);
    browserClock.end = await calibrate(browserProbe);
    result.bridgeExit = await bridge.stop();
    await delay(250);
    const viewer = await page.evaluate(() => window.videoBench.results());
    result.decoderProperties = Object.fromEntries(decoderProperties);
    result.maxLoopbackBufferedBytes = maxLoopbackBufferedBytes;
    return summarize(result, bridge.packets, viewer, [first, last], nativeClock, browserClock);
  } catch (error) {
    result.error = error.message;
    return result;
  } finally {
    if (bridge) result.bridgeExit ??= await bridge.stop();
    for (const peer of sockets.clients) peer.terminate();
    sockets.close();
    await new Promise(resolveClose => http.close(resolveClose));
    await page?.close();
  }
}

const attempts = [];
const report = {
  benchmark: '1080p offscreen hardware H.264 to Chromium canvas',
  startedAt: new Date().toISOString(),
  environment: { os: version(), kernel: release(), architecture: machine(), cpu: cpus()[0]?.model,
    node: process.version, playwright: uiRequire('playwright/package.json').version, browserMode: 'Chrome headless' },
  settings: { width: 1920, height: 1080, bitrate, measurementSecondsPerTarget: seconds, warmupMs, targets },
  methodology: {
    source: '24 generated BGRA phases uploaded before timing, then copied from offscreen D3D11 textures. The test selects the non-software adapter with the most dedicated VRAM. No desktop or audio capture.',
    path: 'Shared WinBridge D3D11 BGRA-to-NV12 processor and hardware-only Media Foundation H.264 encoder, NXV1 via stdout and loopback WebSocket, WebCodecs Annex B decode and Canvas2D drawImage.',
    target: 'NXV1 and canvas each at least 97% of target overall and 90% in every one-second bin; at least 99% of received frames matched to draws; dynamic pixels, clean decode and clean bridge exit.',
    clocks: 'Estimate Node offsets from the lowest RTT midpoint of 12 probes to each monotonic clock at both ends. Apply start offsets. NXV1 source timestamps truncate to 1 ms. End samples show calibration drift.',
    endpoints: 'Source time immediately before the offscreen texture copy. Node time when the packet is complete in stdout. Draw time immediately after Canvas2D drawImage returns.',
    limitations: 'Canvas calls do not measure compositor, physical scanout or monitor refresh. Loopback excludes network, signaling and the production viewer congestion policy. The periodic synthetic load excludes desktop acquisition, live applications, audio and inputs.',
  },
  attempts,
};
let browser;
try {
  browser = await chromium.launch({ channel: 'chrome', headless: true, args: ['--mute-audio'] });
  report.environment.chrome = browser.version();
  for (const fps of targets) {
    console.log(`Starting 1080p ${fps} fps (${seconds}s measured)`);
    const attempt = await run(browser, fps);
    attempts.push(attempt);
    console.log(JSON.stringify({ fps, nxv1Fps: attempt.nxv1?.fps, canvasFps: attempt.canvas?.fps,
      meetsTarget: attempt.meetsTarget, error: attempt.error, encoder: attempt.encoder?.encoder,
      decoder: attempt.decoderProperties }));
  }
} catch (error) {
  report.error = error.message;
} finally {
  await browser?.close();
}
report.completedAt = new Date().toISOString();
try {
  const { stdout } = await promisify(execFile)('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command',
    'Get-CimInstance Win32_VideoController | Select-Object Name, DriverVersion | ConvertTo-Json -Compress'],
  { windowsHide: true, timeout: 5000 });
  const used = new Set(attempts.map(attempt => attempt.encoder?.adapter));
  report.environment.encoderAdapters = [JSON.parse(stdout)].flat().filter(adapter => used.has(adapter.Name));
} catch (error) {
  report.environment.adapterDriverLookupError = error.message;
}
report.highestSustainedFps = attempts.filter(attempt => attempt.meetsTarget).at(-1)?.requestedFps ?? null;
report.fallbacks = attempts.filter(attempt => !attempt.meetsTarget).map(attempt => ({
  fromFps: attempt.requestedFps,
  toFps: attempts.filter(other => other.meetsTarget && other.requestedFps < attempt.requestedFps).at(-1)?.requestedFps ?? null,
}));
await mkdir(dirname(output), { recursive: true });
await writeFile(output, `${JSON.stringify(report, null, 2)}\n`);
console.log(`Wrote ${output}`);
if (!report.highestSustainedFps || report.error) process.exitCode = 1;
