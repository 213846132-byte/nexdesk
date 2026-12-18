using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using NexDesk.Stream.Core;
using Xunit;
using Xunit.Abstractions;

namespace NexDesk.Stream.Tests;

public sealed class LoopbackTransportTests
{
    private readonly ITestOutputHelper _output;

    public LoopbackTransportTests(ITestOutputHelper output) => _output = output;

    private static readonly byte[] SessionKey =
    {
        0x4E, 0x58, 0x53, 0x54, 0x52, 0x45, 0x41, 0x4D, 0x2D, 0x4B, 0x45, 0x59, 0x2D, 0x30, 0x31, 0x21,
        0xA5, 0x5A, 0xC3, 0x3C, 0x96, 0x69, 0xF0, 0x0F, 0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC, 0xDE, 0xF1,
    };

    private static IPEndPoint Loopback(int port) => new IPEndPoint(IPAddress.Loopback, port);

    private static ulong Fnv1a(ReadOnlySpan<byte> data)
    {
        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= 1099511628211UL;
        }
        return hash;
    }

    private static double Percentile(long[] sorted, double percentile)
    {
        if (sorted.Length == 0)
            return 0;
        int rank = (int)Math.Ceiling(percentile / 100.0 * sorted.Length) - 1;
        rank = Math.Clamp(rank, 0, sorted.Length - 1);
        return sorted[rank];
    }

    private static string F(double value, string format = "F1") => value.ToString(format, CultureInfo.InvariantCulture);

    [Fact]
    public void Loopback_ControlPingPong_VerifiesSessionAndLearnsPeer()
    {
        const uint sessionId = 0x11223344;
        UdpStreamTransport? host = null;
        UdpStreamTransport? client = null;
        try
        {
            var hostSignal = new ManualResetEventSlim(false);
            var clientSignal = new ManualResetEventSlim(false);
            PacketHeader hostHeader = default;
            byte[]? hostPayload = null;
            IPAddress? hostRemoteAddress = null;
            int hostRemotePort = -1;
            int hostReplyOk = 0;

            PacketHeader clientHeader = default;
            byte[]? clientPayload = null;
            byte[] expectedPong = Array.Empty<byte>();

            host = UdpStreamTransport.CreateHost(0);
            host.RegisterSession(sessionId, SessionKey);
            host.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) =>
            {
                hostHeader = header;
                hostPayload = payload.ToArray();
                hostRemoteAddress = address;
                hostRemotePort = port;
                var pong = new PongMessage
                {
                    ClientTimestampUs = 0x0102030405060708UL,
                    ServerTimestampUs = 0x1112131415161718UL,
                };
                byte[] pongBytes = pong.Serialize();
                expectedPong = pongBytes;
                hostReplyOk = host!.SendToSession(header.SessionId, StreamChannel.Control, pongBytes, flags: 0x02) ? 1 : 0;
                hostSignal.Set();
            };

            client = UdpStreamTransport.CreateClient(Loopback(host.LocalPort), sessionId, SessionKey);
            client.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) =>
            {
                clientHeader = header;
                clientPayload = payload.ToArray();
                clientSignal.Set();
            };

            byte[] pingBytes = new PingMessage { ClientTimestampUs = 0xFEDCBA9876543210UL }.Serialize();
            Assert.True(client.Send(StreamChannel.Control, pingBytes, flags: 0x5A));

            Assert.True(hostSignal.Wait(3000), "Host did not receive the ping datagram.");
            Assert.True(clientSignal.Wait(3000), "Client did not receive the pong datagram.");

            Assert.Equal(1, hostReplyOk);
            Assert.Equal(StreamChannel.Control, hostHeader.Channel);
            Assert.Equal(sessionId, hostHeader.SessionId);
            Assert.Equal((uint)1, hostHeader.Sequence);
            Assert.Equal((byte)0x5A, hostHeader.Flags);
            Assert.Equal((ushort)pingBytes.Length, hostHeader.PayloadLength);
            Assert.Equal(pingBytes, hostPayload);
            Assert.Equal(IPAddress.Loopback, hostRemoteAddress); // IPv4-mapped addresses are normalized for callers
            Assert.Equal(client.LocalPort, hostRemotePort);

            Assert.Equal(StreamChannel.Control, clientHeader.Channel);
            Assert.Equal(sessionId, clientHeader.SessionId);
            Assert.Equal((uint)1, clientHeader.Sequence);
            Assert.Equal((byte)0x02, clientHeader.Flags);
            Assert.Equal((ushort)expectedPong.Length, clientHeader.PayloadLength);
            Assert.Equal(expectedPong, clientPayload);
            Assert.True(ControlCodec.TryDeserialize(clientPayload, out ControlMessage? decodedPong));
            var pongMessage = Assert.IsType<PongMessage>(decodedPong);
            Assert.Equal(0x0102030405060708UL, pongMessage.ClientTimestampUs);
            Assert.Equal(0x1112131415161718UL, pongMessage.ServerTimestampUs);

            Assert.True(host.TryGetSessionPeerEndPoint(sessionId, out IPEndPoint? peer));
            Assert.NotNull(peer);
            Assert.Equal(client.LocalPort, peer!.Port);

            Assert.Equal(1, host.AcceptedPackets);
            Assert.Equal(0, host.RejectedPackets);
            Assert.Equal(1, client.AcceptedPackets);
            Assert.Equal(0, client.RejectedPackets);
            Assert.Equal(0, host.HandlerErrors);
            Assert.Equal(0, client.HandlerErrors);

            // Large socket buffers as required (OS may round up the configured size).
            Assert.True(host.ReceiveBufferSize >= UdpStreamTransport.ReceiveBufferBytes, $"host rx buffer {host.ReceiveBufferSize}");
            Assert.True(host.SendBufferSize >= UdpStreamTransport.SendBufferBytes, $"host tx buffer {host.SendBufferSize}");
            Assert.True(client.ReceiveBufferSize >= UdpStreamTransport.ReceiveBufferBytes, $"client rx buffer {client.ReceiveBufferSize}");
            Assert.True(client.SendBufferSize >= UdpStreamTransport.SendBufferBytes, $"client tx buffer {client.SendBufferSize}");
            Assert.Equal(host.IsDualModeIPv6, client.IsDualModeIPv6);
            Assert.True(host.LocalPort > 0);

            string socketInfo = $"dualModeIPv6={host.IsDualModeIPv6} hostLocalPort={host.LocalPort} hostRxBuffer={host.ReceiveBufferSize} hostTxBuffer={host.SendBufferSize} clientRxBuffer={client.ReceiveBufferSize} clientTxBuffer={client.SendBufferSize}";
            _output.WriteLine("Socket: " + socketInfo);
            Metrics.Record("udp.socket", socketInfo);

            // Dispose is idempotent and sends after disposal fail cleanly.
            client.Dispose();
            client.Dispose();
            Assert.False(client.Send(StreamChannel.Control, pingBytes));
            host.Dispose();
            host.Dispose();
            Assert.False(host.SendToSession(sessionId, StreamChannel.Control, pingBytes));
        }
        finally
        {
            client?.Dispose();
            host?.Dispose();
        }
    }

    [Fact]
    public void Loopback_RejectsWrongKeyAndUnknownSession_AndSupportsMultipleSessions()
    {
        const uint sessionA = 0x000000A1;
        const uint sessionB = 0x000000B2;
        const uint sessionC = 0x000000C3;
        byte[] keyA = SessionKey;
        byte[] keyB = SessionKey.Select((b, i) => (byte)(b ^ 0x55 ^ i)).ToArray();
        byte[] keyC = SessionKey.Select((b, i) => (byte)(b ^ 0xAA)).ToArray();
        byte[] wrongKey = SessionKey.Select((b, i) => (byte)(b ^ 0xFF)).ToArray();

        UdpStreamTransport? host = null;
        UdpStreamTransport? clientA = null;
        UdpStreamTransport? clientBad = null;
        UdpStreamTransport? clientB = null;
        UdpStreamTransport? clientC = null;
        try
        {
            var receivedByHost = new ConcurrentQueue<string>();
            int hostReplyFailures = 0;

            host = UdpStreamTransport.CreateHost(0);
            host.RegisterSession(sessionA, keyA);
            host.RegisterSession(sessionB, keyB);
            host.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) =>
            {
                if (header.Channel != StreamChannel.Control)
                    return;
                receivedByHost.Enqueue($"{header.SessionId:X8}:{Encoding.ASCII.GetString(payload)}");
                byte[] reply = { 0x52, (byte)header.SessionId };
                if (!host!.SendToSession(header.SessionId, StreamChannel.Control, reply))
                    Interlocked.Increment(ref hostReplyFailures);
            };

            clientA = UdpStreamTransport.CreateClient(Loopback(host.LocalPort), sessionA, keyA);
            clientBad = UdpStreamTransport.CreateClient(Loopback(host.LocalPort), sessionA, wrongKey);
            clientB = UdpStreamTransport.CreateClient(Loopback(host.LocalPort), sessionB, keyB);

            var repliesA = new ConcurrentQueue<byte[]>();
            var repliesB = new ConcurrentQueue<byte[]>();
            int badReceives = 0;
            clientA.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) => repliesA.Enqueue(payload.ToArray());
            clientB.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) => repliesB.Enqueue(payload.ToArray());
            clientBad.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) => Interlocked.Increment(ref badReceives);

            // 1) Wrong key for a registered session: silently rejected, never dispatched.
            Assert.True(clientBad.Send(StreamChannel.Control, Encoding.ASCII.GetBytes("BAD")));
            Assert.True(SpinWait.SpinUntil(() => host.RejectedPackets >= 1, 3000), "Wrong-key packet was not counted as rejected.");
            Assert.Equal(0, host.AcceptedPackets);
            Assert.Empty(receivedByHost);
            Assert.Equal(0, badReceives);

            // 2) Valid session A gets its reply.
            Assert.True(clientA.Send(StreamChannel.Control, Encoding.ASCII.GetBytes("PING-A")));
            Assert.True(SpinWait.SpinUntil(() => !repliesA.IsEmpty && host.AcceptedPackets >= 1, 3000), "Session A echo did not complete.");
            Assert.True(repliesA.TryDequeue(out byte[]? replyA));
            Assert.Equal(new byte[] { 0x52, (byte)sessionA }, replyA);
            Assert.True(host.TryGetSessionPeerEndPoint(sessionA, out IPEndPoint? peerA));
            Assert.Equal(clientA.LocalPort, peerA!.Port);

            // 3) Valid session B gets its own reply; sessions are isolated by SessionId.
            Assert.True(clientB.Send(StreamChannel.Control, Encoding.ASCII.GetBytes("PING-B")));
            Assert.True(SpinWait.SpinUntil(() => !repliesB.IsEmpty && host.AcceptedPackets >= 2, 3000), "Session B echo did not complete.");
            Assert.True(repliesB.TryDequeue(out byte[]? replyB));
            Assert.Equal(new byte[] { 0x52, (byte)sessionB }, replyB);
            Assert.Empty(repliesA);
            Assert.True(host.TryGetSessionPeerEndPoint(sessionB, out IPEndPoint? peerB));
            Assert.Equal(clientB.LocalPort, peerB!.Port);
            Assert.NotEqual(peerA.Port, peerB.Port);

            // 4) Unknown session is rejected until it is registered, then works immediately.
            clientC = UdpStreamTransport.CreateClient(Loopback(host.LocalPort), sessionC, keyC);
            int repliesC = 0;
            clientC.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) => Interlocked.Increment(ref repliesC);
            Assert.True(clientC.Send(StreamChannel.Control, Encoding.ASCII.GetBytes("PING-C1")));
            Assert.True(SpinWait.SpinUntil(() => host.RejectedPackets >= 2, 3000), "Unregistered session was not rejected.");
            Assert.Equal(2, host.AcceptedPackets);
            Assert.Equal(0, repliesC);

            host.RegisterSession(sessionC, keyC);
            Assert.True(clientC.Send(StreamChannel.Control, Encoding.ASCII.GetBytes("PING-C2")));
            Assert.True(SpinWait.SpinUntil(() => repliesC >= 1 && host.AcceptedPackets >= 3, 3000), "Registered session C echo did not complete.");

            Assert.Equal(3, host.AcceptedPackets);
            Assert.Equal(2, host.RejectedPackets);
            Assert.Equal(0, badReceives);
            Assert.Equal(0, hostReplyFailures);
            Assert.Equal(0, host.HandlerErrors);
            Assert.Equal(0, clientA.HandlerErrors);
            Assert.Equal(0, clientB.HandlerErrors);
            Assert.Equal(0, clientBad.HandlerErrors);
            Assert.Contains($"{sessionA:X8}:PING-A", receivedByHost);
            Assert.Contains($"{sessionB:X8}:PING-B", receivedByHost);
            Assert.Contains($"{sessionC:X8}:PING-C2", receivedByHost);
            Assert.DoesNotContain($"{sessionC:X8}:PING-C1", receivedByHost);

            // Unregistering a session stops its traffic.
            Assert.True(host.UnregisterSession(sessionB));
            Assert.False(host.UnregisterSession(sessionB));
            Assert.True(clientB.Send(StreamChannel.Control, Encoding.ASCII.GetBytes("PING-B2")));
            Assert.True(SpinWait.SpinUntil(() => host.RejectedPackets >= 3, 3000), "Unregistered session B packet was not rejected.");
            Assert.Equal(3, host.AcceptedPackets);
        }
        finally
        {
            clientC?.Dispose();
            clientB?.Dispose();
            clientBad?.Dispose();
            clientA?.Dispose();
            host?.Dispose();
        }
    }

    [Fact]
    public void Loopback_InputRoundTrip_200Packets_P99Under10ms()
    {
        const uint sessionId = 0x0A0B0C0D;
        const int warmup = 10;
        const int measured = 200;

        UdpStreamTransport? host = null;
        UdpStreamTransport? client = null;
        try
        {
            int hostReplyFailures = 0;
            int hostParseFailures = 0;

            host = UdpStreamTransport.CreateHost(0);
            host.RegisterSession(sessionId, SessionKey);
            host.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) =>
            {
                if (header.Channel != StreamChannel.Input)
                    return;
                if (!InputProtocol.TryParse(payload, out InputPacketView _))
                {
                    Interlocked.Increment(ref hostParseFailures);
                    return;
                }
                if (!host!.SendToSession(header.SessionId, StreamChannel.Input, payload, flags: 0))
                    Interlocked.Increment(ref hostReplyFailures);
            };

            client = UdpStreamTransport.CreateClient(Loopback(host.LocalPort), sessionId, SessionKey);
            var echoEvent = new ManualResetEventSlim(false);
            long echoTicks = 0;
            uint echoSeq = 0;
            int echoPayloadMismatch = 0;
            byte[] expectedPayload = Array.Empty<byte>();

            client.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) =>
            {
                if (header.Channel != StreamChannel.Input)
                    return;
                if (!InputProtocol.TryParse(payload, out InputPacketView view))
                {
                    echoSeq = uint.MaxValue;
                    Interlocked.Exchange(ref echoTicks, Stopwatch.GetTimestamp());
                    echoEvent.Set();
                    return;
                }
                echoSeq = view.InputSeq;
                if (!payload.SequenceEqual(expectedPayload))
                    echoPayloadMismatch++;
                Interlocked.Exchange(ref echoTicks, Stopwatch.GetTimestamp());
                echoEvent.Set();
            };

            double Exchange(uint seq, int ordinal)
            {
                // Realistic compact input packet: key transitions + relative mouse motion + held snapshot.
                bool keyDown = (ordinal & 1) == 0;
                var events = new[]
                {
                    InputEvent.Key(0x1E, false, keyDown, repeat: !keyDown && (ordinal % 5 == 0)),
                    InputEvent.MouseMoveRel((short)((ordinal % 41) - 20), (short)((ordinal % 27) - 13)),
                    InputEvent.MouseWheel(0, (short)(((ordinal % 7) - 3) * 30)),
                };
                var packet = new InputPacket
                {
                    InputSeq = seq,
                    HeldMouseButtons = (byte)((ordinal & 1) == 0 ? MouseButtonMask.Left : MouseButtonMask.None),
                    HeldScanCodes = keyDown ? new[] { InputKeyCode.Pack(0x1E, false) } : Array.Empty<ushort>(),
                    Events = events,
                };
                byte[] payload = InputProtocol.Serialize(packet);
                expectedPayload = payload;
                echoEvent.Reset();
                long sendTicks = Stopwatch.GetTimestamp();
                Assert.True(client!.Send(StreamChannel.Input, payload));
                Assert.True(echoEvent.Wait(5000), $"Echo for input seq {seq} timed out.");
                long receiveTicks = Interlocked.Read(ref echoTicks);
                Assert.Equal(seq, echoSeq);
                Assert.Equal(0, echoPayloadMismatch);
                return (receiveTicks - sendTicks) * 1_000_000.0 / Stopwatch.Frequency;
            }

            // Warm up JIT/HMAC/socket paths before measuring (not part of the 200 recorded samples).
            for (uint i = 1; i <= warmup; i++)
                Exchange(i, (int)i);

            var rttUs = new long[measured];
            for (int i = 0; i < measured; i++)
            {
                double rtt = Exchange((uint)(warmup + 1 + i), warmup + 1 + i);
                rttUs[i] = (long)Math.Round(rtt);
            }

            long[] sorted = rttUs.OrderBy(v => v).ToArray();
            double avg = rttUs.Average();
            double p50 = Percentile(sorted, 50);
            double p95 = Percentile(sorted, 95);
            double p99 = Percentile(sorted, 99);
            long min = sorted[0];
            long max = sorted[^1];

            Assert.Equal(0, hostParseFailures);
            Assert.Equal(0, hostReplyFailures);
            Assert.Equal(0, host.HandlerErrors);
            Assert.Equal(0, client.HandlerErrors);
            Assert.Equal(0, host.RejectedPackets);
            Assert.Equal(0, client.RejectedPackets);
            Assert.Equal(warmup + measured, host.AcceptedPackets);
            Assert.Equal(warmup + measured, client.AcceptedPackets);

            // Hard acceptance gate: P99 loopback RTT for Input packets must stay below 10 ms.
            Assert.True(p99 < 10_000.0, $"Input loopback P99 RTT {F(p99)} us exceeds 10 ms.");

            string summary = $"samples={measured} warmup={warmup} minUs={min} avgUs={F(avg)} p50Us={F(p50)} p95Us={F(p95)} p99Us={F(p99)} maxUs={max} " +
                             $"socket={(host.IsDualModeIPv6 ? "IPv6DualMode" : "IPv4")}";
            _output.WriteLine("Input loopback RTT: " + summary);
            Metrics.Record("input.loopbackRtt", summary);
        }
        finally
        {
            client?.Dispose();
            host?.Dispose();
        }
    }

    [Fact]
    public void Loopback_Video60FramesOf64KB_FecReassemblyThroughputAndLatency()
    {
        const uint sessionId = 0x0C0D0E0F;
        const int frameCount = 60;
        const int frameSize = 65536;
        const int mtu = 1200;
        const int groupSize = 4;

        UdpStreamTransport? host = null;
        UdpStreamTransport? client = null;
        try
        {
            var frameData = new byte[frameSize];
            new Random(20261218).NextBytes(frameData);
            var packetizer = new VideoFecPacketizer(mtu, groupSize);
            var reassembler = new VideoFrameReassembler();
            var frameDone = new ManualResetEventSlim(false);
            long rxOrigin = Stopwatch.GetTimestamp();

            uint completedFrameId = 0;
            int completedLength = 0;
            ulong completedHash = 0;
            uint completedFirstWord = 0;
            VideoFrameFlags completedFlags = 0;
            int completedActiveFrames = -1;
            long completedAtTicks = 0;
            int completedTotal = 0;
            int hostDrops = 0;
            int hostRejectedShards = 0;

            reassembler.OnFrameCompleted = frame =>
            {
                completedFrameId = frame.FrameId;
                completedLength = frame.Length;
                completedHash = Fnv1a(frame.Data);
                completedFirstWord = frame.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(frame.Data.Slice(0, 4)) : 0;
                completedFlags = frame.Flags;
                completedActiveFrames = reassembler.ActiveFrames;
                completedAtTicks = Stopwatch.GetTimestamp();
                Interlocked.Increment(ref completedTotal);
                frameDone.Set();
            };
            reassembler.OnFrameDropped = (id, needsKeyframe) => Interlocked.Increment(ref hostDrops);

            host = UdpStreamTransport.CreateHost(0);
            host.RegisterSession(sessionId, SessionKey);
            host.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) =>
            {
                if (header.Channel != StreamChannel.Video)
                    return;
                if (!VideoShardCodec.TryRead(payload, out VideoShardHeader shardHeader, out ReadOnlySpan<byte> shardData))
                {
                    Interlocked.Increment(ref hostRejectedShards);
                    return;
                }
                long nowMs = (long)((Stopwatch.GetTimestamp() - rxOrigin) * 1000.0 / Stopwatch.Frequency);
                reassembler.AddShard(in shardHeader, shardData, nowMs);
            };

            client = UdpStreamTransport.CreateClient(Loopback(host.LocalPort), sessionId, SessionKey);
            byte[] shardPayloadBuffer = new byte[PacketCodec.MaxPayloadLength];
            var latenciesUs = new long[frameCount];
            long totalShardsSent = 0;
            int sendFailures = 0;
            long loopStart = Stopwatch.GetTimestamp();

            for (int i = 0; i < frameCount; i++)
            {
                uint frameId = (uint)(i + 1);
                VideoFrameFlags flags = i % 10 == 0 ? VideoFrameFlags.KeyFrame : VideoFrameFlags.None;
                uint timestampUs = (uint)(i * 16667);
                BinaryPrimitives.WriteUInt32LittleEndian(frameData.AsSpan(0, 4), frameId);
                ulong expectedHash = Fnv1a(frameData);

                frameDone.Reset();
                completedFrameId = 0;
                completedLength = 0;
                completedHash = 0;
                completedFirstWord = 0;
                completedFlags = VideoFrameFlags.None;
                completedActiveFrames = -1;

                long frameStartTicks = Stopwatch.GetTimestamp();
                int sentForFrame = 0;
                int sendFailuresBefore = sendFailures;
                packetizer.EmitShards(frameId, flags, timestampUs, frameData, (in VideoShardHeader shardHeader, ReadOnlySpan<byte> shardData) =>
                {
                    int payloadLength = VideoShardCodec.WritePacketPayload(shardPayloadBuffer, in shardHeader, shardData);
                    if (client!.Send(StreamChannel.Video, shardPayloadBuffer.AsSpan(0, payloadLength)))
                        sentForFrame++;
                    else
                        sendFailures++;
                });

                Assert.True(frameDone.Wait(5000), $"Frame {frameId} was not reassembled within 5 s.");
                long frameDoneTicks = completedAtTicks;
                latenciesUs[i] = (frameDoneTicks - frameStartTicks) * 1_000_000L / Stopwatch.Frequency;

                Assert.Equal(sendFailuresBefore, sendFailures);
                Assert.Equal(frameId, completedFrameId);
                Assert.Equal(frameSize, completedLength);
                Assert.Equal(expectedHash, completedHash);
                Assert.Equal(frameId, completedFirstWord);
                Assert.Equal(flags, completedFlags);
                Assert.Equal(0, completedActiveFrames); // slot released immediately, zero backlog

                totalShardsSent += sentForFrame;
                Assert.Equal(packetizer.GetTotalShardCount(frameSize), sentForFrame);
            }

            long loopElapsedTicks = Stopwatch.GetTimestamp() - loopStart;
            double loopElapsedMs = loopElapsedTicks * 1000.0 / Stopwatch.Frequency;
            double totalMiB = frameCount * (double)frameSize / (1024 * 1024);
            double throughputMiBs = totalMiB / (loopElapsedMs / 1000.0);

            long[] sorted = latenciesUs.OrderBy(v => v).ToArray();
            double avgLatency = latenciesUs.Average();
            double p50 = Percentile(sorted, 50);
            double p99 = Percentile(sorted, 99);
            long minLatency = sorted[0];
            long maxLatency = sorted[^1];

            const int expectedShardsPerFrame = 55 + 14; // ceil(65536/1200) data + ceil(55/4) parity
            Assert.Equal(frameCount * expectedShardsPerFrame, totalShardsSent);
            Assert.Equal(frameCount, completedTotal);
            Assert.Equal(frameCount, reassembler.CompletedFrames);
            Assert.Equal(0, reassembler.DroppedFrames);
            Assert.Equal(0, reassembler.RecoveredShards);
            Assert.Equal(0, reassembler.RejectedShards);
            Assert.Equal(0, reassembler.ActiveFrames);
            Assert.Equal(0, hostDrops);
            Assert.Equal(0, hostRejectedShards);
            Assert.Equal(0, host.HandlerErrors);
            Assert.Equal(0, host.RejectedPackets);
            Assert.Equal(totalShardsSent, host.AcceptedPackets);

            // Latency gates (loopback with per-frame wait; generous against CI scheduling noise).
            Assert.True(avgLatency < 50_000, $"Average single-frame latency {F(avgLatency)} us exceeds 50 ms.");
            Assert.True(maxLatency < 200_000, $"Max single-frame latency {maxLatency} us exceeds 200 ms.");

            string summary = $"frames={frameCount} frameBytes={frameSize} shardsPerFrame=69 totalShards={totalShardsSent} " +
                             $"totalMiB={F(totalMiB, "F2")} elapsedMs={F(loopElapsedMs)} throughputMiBps={F(throughputMiBs, "F2")} " +
                             $"minFrameUs={minLatency} avgFrameUs={F(avgLatency)} p50FrameUs={F(p50)} p99FrameUs={F(p99)} maxFrameUs={maxLatency}";
            _output.WriteLine("Video loopback: " + summary);
            Metrics.Record("video.loopback", summary);
        }
        finally
        {
            client?.Dispose();
            host?.Dispose();
        }
    }

    [Fact]
    public void Loopback_FragmentedCursorShape_RoundTripsOutOfOrder()
    {
        const uint sessionId = 0x0E0F1011;
        UdpStreamTransport? host = null;
        UdpStreamTransport? client = null;
        try
        {
            var pixels = new byte[20000];
            new Random(123).NextBytes(pixels);
            var shape = new CursorShapeMessage
            {
                CursorHash = 0xDEADBEEF,
                Width = 100,
                Height = 50,
                HotspotX = -5,
                HotspotY = 7,
                Format = CursorFormat.Color,
                Visible = true,
                PixelData = pixels,
            };

            var reassembler = new ControlReassembler(maxInFlight: 4, maxAgeMs: 5000);
            var done = new ManualResetEventSlim(false);
            ControlMessage? completed = null;
            int fragmentCount = 0;
            int hostFragmentErrors = 0;

            host = UdpStreamTransport.CreateHost(0);
            host.RegisterSession(sessionId, SessionKey);
            host.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) =>
            {
                if (header.Channel != StreamChannel.Control)
                    return;
                if (!ControlCodec.TryDeserialize(payload, out ControlMessage? message) || message is not FragmentMessage fragment)
                {
                    Interlocked.Increment(ref hostFragmentErrors);
                    return;
                }
                fragmentCount++;
                if (reassembler.TryAdd(fragment, Environment.TickCount64, out ControlMessage? assembled))
                {
                    completed = assembled;
                    done.Set();
                }
            };

            client = UdpStreamTransport.CreateClient(Loopback(host.LocalPort), sessionId, SessionKey);
            List<FragmentMessage> fragments = ControlFragmentation.Fragment(shape, messageId: 0x00010203);
            Assert.True(fragments.Count >= 15); // 20019 bytes / 1389 per fragment

            // Send out of order: reverse fragment order.
            for (int i = fragments.Count - 1; i >= 0; i--)
            {
                byte[] wire = fragments[i].Serialize();
                Assert.True(wire.Length <= PacketCodec.MaxPayloadLength);
                Assert.True(client.Send(StreamChannel.Control, wire));
            }

            Assert.True(done.Wait(3000), "Fragmented cursor shape was not reassembled.");
            var decoded = Assert.IsType<CursorShapeMessage>(completed);
            Assert.Equal(shape.CursorHash, decoded.CursorHash);
            Assert.Equal(shape.Width, decoded.Width);
            Assert.Equal(shape.Height, decoded.Height);
            Assert.Equal(shape.HotspotX, decoded.HotspotX);
            Assert.Equal(shape.HotspotY, decoded.HotspotY);
            Assert.Equal(shape.Format, decoded.Format);
            Assert.Equal(shape.Visible, decoded.Visible);
            Assert.Equal(pixels, decoded.PixelData);
            Assert.Equal(0, Interlocked.CompareExchange(ref hostFragmentErrors, 0, 0));
            Assert.Equal(fragments.Count, fragmentCount);
            Assert.Equal(0, host.RejectedPackets);
            Assert.Equal(0, host.HandlerErrors);
        }
        finally
        {
            client?.Dispose();
            host?.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // WP-01-FIX: replay-hijack defense and hot-path allocation regression
    // ------------------------------------------------------------------

    [Fact]
    public void Replay_ValidPacketFromSocketA_ReplayedBySocketB_IsRejected_AndHostPeerStaysOnA()
    {
        const uint sessionId = 0x51525354;
        UdpStreamTransport? host = null;
        Socket? socketA = null;
        Socket? socketB = null;
        try
        {
            host = UdpStreamTransport.CreateHost(0);
            host.RegisterSession(sessionId, SessionKey);
            int handled = 0;
            host.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) =>
            {
                Interlocked.Increment(ref handled);
            };

            socketA = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socketA.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            socketB = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socketB.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            int portA = ((IPEndPoint)socketA.LocalEndPoint!).Port;
            int portB = ((IPEndPoint)socketB.LocalEndPoint!).Port;
            Assert.NotEqual(portA, portB);

            IPEndPoint hostTarget = Loopback(host.LocalPort);
            byte[] payload = { 0x10, 0x20, 0x30, 0x40, 0x50 };
            byte[] packet = new byte[PacketCodec.MaxPacketSize];
            int length = PacketCodec.WritePacket(packet, new PacketHeader
            {
                Channel = StreamChannel.Control,
                SessionId = sessionId,
                Sequence = 1,
                TimestampUs = 0x11223344,
            }, payload, SessionKey);
            Assert.Equal(PacketCodec.HeaderSize + payload.Length, length);

            // Socket A sends a valid authenticated packet; host learns A as the peer.
            socketA.SendTo(packet, 0, length, SocketFlags.None, hostTarget);
            Assert.True(SpinWait.SpinUntil(() => host.AcceptedPackets >= 1 && Volatile.Read(ref handled) >= 1, 3000), "Host did not accept socket A's initial packet.");
            Assert.True(host.TryGetSessionPeerEndPoint(sessionId, out IPEndPoint? peerA));
            Assert.Equal(portA, peerA!.Port);
            Assert.Equal(1, host.AcceptedPackets);
            Assert.Equal(0, host.RejectedPackets);

            // Socket B replays the exact same valid datagram bytes; it must be rejected and never migrate Peer.
            socketB.SendTo(packet, 0, length, SocketFlags.None, hostTarget);
            Assert.True(SpinWait.SpinUntil(() => host.RejectedPackets >= 1, 3000), "Replayed packet from socket B was not rejected.");
            Assert.Equal(1, host.AcceptedPackets);
            Assert.Equal(1, Volatile.Read(ref handled));
            Assert.True(host.TryGetSessionPeerEndPoint(sessionId, out IPEndPoint? peerAfterReplay));
            Assert.Equal(portA, peerAfterReplay!.Port);
            Assert.NotEqual(portB, peerAfterReplay.Port);

            // Advance the sequence from A and replay that newer packet from B: still rejected, peer stays A.
            int length2 = PacketCodec.WritePacket(packet, new PacketHeader
            {
                Channel = StreamChannel.Control,
                SessionId = sessionId,
                Sequence = 2,
                TimestampUs = 0x11223345,
            }, payload, SessionKey);
            socketA.SendTo(packet, 0, length2, SocketFlags.None, hostTarget);
            Assert.True(SpinWait.SpinUntil(() => host.AcceptedPackets >= 2 && Volatile.Read(ref handled) >= 2, 3000));
            socketB.SendTo(packet, 0, length2, SocketFlags.None, hostTarget);
            Assert.True(SpinWait.SpinUntil(() => host.RejectedPackets >= 2, 3000));
            Assert.Equal(2, host.AcceptedPackets);
            Assert.Equal(2, Volatile.Read(ref handled));
            Assert.True(host.TryGetSessionPeerEndPoint(sessionId, out IPEndPoint? peerAfterSecondReplay));
            Assert.Equal(portA, peerAfterSecondReplay!.Port);

            // TryGetSessionPeerEndPoint returns a snapshot; mutating it must not affect internal state.
            peerAfterSecondReplay.Port = portB;
            Assert.True(host.TryGetSessionPeerEndPoint(sessionId, out IPEndPoint? peerSnapshot2));
            Assert.Equal(portA, peerSnapshot2!.Port);

            Assert.Equal(0, host.HandlerErrors);
        }
        finally
        {
            socketB?.Dispose();
            socketA?.Dispose();
            host?.Dispose();
        }
    }

    [Fact]
    public void ReplayWindow_Transport_AcceptsInWindowOutOfOrder_RejectsDuplicatesAndOld_HandlesWrap()
    {
        const uint sessionId = 0x61626364;
        UdpStreamTransport? host = null;
        Socket? sender = null;
        try
        {
            host = UdpStreamTransport.CreateHost(0);
            host.RegisterSession(sessionId, SessionKey);
            int handled = 0;
            host.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) => Interlocked.Increment(ref handled);
            sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sender.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            IPEndPoint hostTarget = Loopback(host.LocalPort);
            byte[] payload = { 0x01, 0x02 };
            byte[] packet = new byte[PacketCodec.MaxPacketSize];

            void SendSeq(uint seq)
            {
                int len = PacketCodec.WritePacket(packet, new PacketHeader
                {
                    Channel = StreamChannel.Control,
                    SessionId = sessionId,
                    Sequence = seq,
                    TimestampUs = seq,
                }, payload, SessionKey);
                sender.SendTo(packet, 0, len, SocketFlags.None, hostTarget);
            }

            void ExpectAccepted(uint seq)
            {
                long acceptedBefore = host.AcceptedPackets;
                SendSeq(seq);
                Assert.True(SpinWait.SpinUntil(() => host.AcceptedPackets > acceptedBefore, 3000), $"Sequence {seq} was not accepted.");
            }

            void ExpectRejected(uint seq)
            {
                long rejectedBefore = host.RejectedPackets;
                SendSeq(seq);
                Assert.True(SpinWait.SpinUntil(() => host.RejectedPackets > rejectedBefore, 3000), $"Sequence {seq} was not rejected.");
            }

            ExpectAccepted(10);         // established
            ExpectAccepted(8);          // out-of-order unseen within window
            ExpectRejected(8);          // duplicate in-window
            ExpectRejected(10);         // duplicate of newest
            ExpectAccepted(200);        // big advance
            ExpectRejected(72);         // 128 behind newest -> outside 128-bit window
            ExpectAccepted(73);         // 127 behind newest -> still inside window
            ExpectRejected(73);         // duplicate at left edge
            ExpectAccepted(199);        // unseen inside window after advance
            ExpectRejected(72);         // still out of window

            Assert.Equal(5, host.AcceptedPackets);
            Assert.Equal(5, host.RejectedPackets);
            Assert.Equal(5, Volatile.Read(ref handled));

            // Fresh registration resets the replay window; uint wrap-around works across max -> 0.
            host.RegisterSession(sessionId, SessionKey);
            ExpectAccepted(uint.MaxValue - 1);
            ExpectAccepted(uint.MaxValue);
            ExpectAccepted(0);          // wraps to newest
            ExpectRejected(0);          // duplicate after wrap
            ExpectRejected(uint.MaxValue); // duplicate after wrap
            ExpectRejected(uint.MaxValue - 130); // far too old across wrap
            Assert.Equal(0, host.HandlerErrors);
        }
        finally
        {
            sender?.Dispose();
            host?.Dispose();
        }
    }

    [Fact]
    public void HotPath_AlternatingTwoSessionsAndSingleSessionSend_HaveMinimalPerPacketAllocations()
    {
        const int warmup = 300;
        const int iterations = 3000;
        byte[] keyB = SessionKey.Select((b, i) => (byte)(b ^ 0x55 ^ i)).ToArray();
        byte[] payload = new byte[96];
        new Random(20261218).NextBytes(payload);
        byte[] packetA = new byte[PacketCodec.MaxPacketSize];
        byte[] packetB = new byte[PacketCodec.MaxPacketSize];
        PacketHeader headerA = new PacketHeader { Channel = StreamChannel.Video, SessionId = 0x11111111, Sequence = 1, TimestampUs = 100 };
        PacketHeader headerB = new PacketHeader { Channel = StreamChannel.Video, SessionId = 0x22222222, Sequence = 2, TimestampUs = 200 };
        int lenA = PacketCodec.WritePacket(packetA, in headerA, payload, SessionKey);
        int lenB = PacketCodec.WritePacket(packetB, in headerB, payload, keyB);

        using var authA = new PacketAuthContext(SessionKey);
        using var authB = new PacketAuthContext(keyB);

        bool ok = true;
        // Warmup all paths (thread-static keyed-HMAC cache, contexts, JIT, socket send).
        for (int i = 0; i < warmup; i++)
        {
            if (!PacketCodec.TryVerify(packetA.AsSpan(0, lenA), SessionKey, out _)) ok = false;
            if (!PacketCodec.TryVerify(packetB.AsSpan(0, lenB), keyB, out _)) ok = false;
            if (!authA.TryVerify(packetA.AsSpan(0, lenA), out _)) ok = false;
            if (!authB.TryVerify(packetB.AsSpan(0, lenB), out _)) ok = false;
            if (PacketCodec.WritePacket(packetA, in headerA, payload, SessionKey) != lenA) ok = false;
            if (PacketCodec.WritePacket(packetB, in headerB, payload, keyB) != lenB) ok = false;
            if (authA.WritePacket(packetA, in headerA, payload) != lenA) ok = false;
            if (authB.WritePacket(packetB, in headerB, payload) != lenB) ok = false;
        }
        Assert.True(ok);

        // 1) Span-key PacketCodec.TryVerify alternating two sessions.
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            if (!PacketCodec.TryVerify(packetA.AsSpan(0, lenA), SessionKey, out _)) ok = false;
            if (!PacketCodec.TryVerify(packetB.AsSpan(0, lenB), keyB, out _)) ok = false;
        }
        long end = GC.GetAllocatedBytesForCurrentThread();
        double spanVerifyBytesPerPacket = (end - start) / (iterations * 2.0);

        // 2) Per-session PacketAuthContext.TryVerify alternating two sessions.
        start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            if (!authA.TryVerify(packetA.AsSpan(0, lenA), out _)) ok = false;
            if (!authB.TryVerify(packetB.AsSpan(0, lenB), out _)) ok = false;
        }
        end = GC.GetAllocatedBytesForCurrentThread();
        double contextVerifyBytesPerPacket = (end - start) / (iterations * 2.0);

        // 3) PacketCodec.WritePacket alternating two sessions.
        start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            if (PacketCodec.WritePacket(packetA, in headerA, payload, SessionKey) != lenA) ok = false;
            if (PacketCodec.WritePacket(packetB, in headerB, payload, keyB) != lenB) ok = false;
        }
        end = GC.GetAllocatedBytesForCurrentThread();
        double spanWriteBytesPerPacket = (end - start) / (iterations * 2.0);

        // 4) Per-session PacketAuthContext.WritePacket alternating two sessions.
        start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            if (authA.WritePacket(packetA, in headerA, payload) != lenA) ok = false;
            if (authB.WritePacket(packetB, in headerB, payload) != lenB) ok = false;
        }
        end = GC.GetAllocatedBytesForCurrentThread();
        double contextWriteBytesPerPacket = (end - start) / (iterations * 2.0);

        // 5) Single-session transport send AND host receive thread allocations.
        UdpStreamTransport? host = null;
        UdpStreamTransport? client = null;
        try
        {
            host = UdpStreamTransport.CreateHost(0);
            host.RegisterSession(headerA.SessionId, SessionKey);
            int receivedByHost = 0;
            long rxAllocStart = 0;
            long rxAllocEnd = 0;
            int rxMeasuredStartCount = warmup;
            int rxMeasuredEndCount = warmup + iterations - 50;
            host.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> p, IPAddress address, int port) =>
            {
                int count = Interlocked.Increment(ref receivedByHost);
                if (count == rxMeasuredStartCount)
                    Volatile.Write(ref rxAllocStart, GC.GetAllocatedBytesForCurrentThread());
                else if (count == rxMeasuredEndCount)
                    Volatile.Write(ref rxAllocEnd, GC.GetAllocatedBytesForCurrentThread());
            };
            client = UdpStreamTransport.CreateClient(Loopback(host.LocalPort), headerA.SessionId, SessionKey);
            for (int i = 0; i < warmup; i++)
            {
                if (!client.Send(StreamChannel.Control, payload)) ok = false;
            }
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref receivedByHost) >= warmup, 3000));

            start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < iterations; i++)
            {
                if (!client.Send(StreamChannel.Control, payload)) ok = false;
            }
            end = GC.GetAllocatedBytesForCurrentThread();
            double sendBytesPerPacket = (end - start) / (double)iterations;
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref receivedByHost) >= rxMeasuredEndCount, 3000));
            double recvBytesPerPacket = (Volatile.Read(ref rxAllocEnd) - Volatile.Read(ref rxAllocStart)) / (double)(rxMeasuredEndCount - rxMeasuredStartCount);

            Assert.True(ok);
            Assert.True(spanVerifyBytesPerPacket <= 8.0, $"Span-key alternating verify allocated {F(spanVerifyBytesPerPacket, "F2")} B/packet.");
            Assert.True(contextVerifyBytesPerPacket <= 8.0, $"Context alternating verify allocated {F(contextVerifyBytesPerPacket, "F2")} B/packet.");
            Assert.True(spanWriteBytesPerPacket <= 8.0, $"Span-key alternating write allocated {F(spanWriteBytesPerPacket, "F2")} B/packet.");
            Assert.True(contextWriteBytesPerPacket <= 8.0, $"Context alternating write allocated {F(contextWriteBytesPerPacket, "F2")} B/packet.");
            Assert.True(sendBytesPerPacket <= 16.0, $"Single-session send allocated {F(sendBytesPerPacket, "F2")} B/packet.");
            Assert.True(recvBytesPerPacket <= 16.0, $"Host receive thread allocated {F(recvBytesPerPacket, "F2")} B/packet.");

            string summary = $"iterations={iterations} spanAlternatingVerify={F(spanVerifyBytesPerPacket, "F2")}B/pkt " +
                             $"contextAlternatingVerify={F(contextVerifyBytesPerPacket, "F2")}B/pkt " +
                             $"spanAlternatingWrite={F(spanWriteBytesPerPacket, "F2")}B/pkt " +
                             $"contextAlternatingWrite={F(contextWriteBytesPerPacket, "F2")}B/pkt " +
                             $"clientSendSingleSession={F(sendBytesPerPacket, "F2")}B/pkt " +
                             $"hostRecvSingleSession={F(recvBytesPerPacket, "F2")}B/pkt hostReceived={host.AcceptedPackets}";
            _output.WriteLine("Hot-path allocations: " + summary);
            Metrics.Record("alloc.hotpath", summary);
        }
        finally
        {
            client?.Dispose();
            host?.Dispose();
        }
    }
}
