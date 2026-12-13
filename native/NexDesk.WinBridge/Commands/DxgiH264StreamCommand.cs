using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using NexDesk.WinBridge.Cli;
using NexDesk.WinBridge.Interop;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;
using static Vortice.Direct3D11.D3D11;
using static Vortice.DXGI.DXGI;
using static Vortice.MediaFoundation.MediaFactory;

namespace NexDesk.WinBridge.Commands
{
    internal static class DxgiH264StreamCommand
    {
        private const int AccessLost = unchecked((int)0x887A0026);
        private const int WaitTimeout = unchecked((int)0x887A0027);
        private const int MaxPayload = 8 * 1024 * 1024;
        private static readonly byte[] StartCode = { 0, 0, 0, 1 };

        public static void Run(CommandLine args)
        {
            args.EnsureOnly("display", "fps", "bitrate", "max-width", "test-pattern");
            bool testPattern = args.OptionalBool("test-pattern", false);
            int display = args.OptionalInt("display", 0);
            int fps = args.OptionalInt("fps", 60);
            int bitrate = args.OptionalInt("bitrate", 8_000_000);
            int maxWidth = args.OptionalInt("max-width", 0);
            if (fps is < 1 or > 144 || bitrate is < 100_000 or > 100_000_000 ||
                maxWidth is < 0 or 1 or > 16_384)
                throw new UsageException("Invalid fps, bitrate, or maximum width.");
            if (testPattern && (args.Has("display") || args.Has("max-width")))
                throw new UsageException("The offscreen test pattern is fixed at 1920x1080. Omit --display and --max-width.");

            var control = new StreamControl();
            var watch = new Stopwatch();
            // The stream owns a synchronous capture thread. Read commands on a worker so
            // stdin and DXGI acquisition cannot block each other.
            _ = Task.Run(() =>
            {
                try
                {
                    while (Console.ReadLine() is string command && command.Trim() != "stop")
                    {
                        if (command.Trim() == "keyframe") Interlocked.Exchange(ref control.Keyframe, 1);
                        if (testPattern && command.Trim() == "bench-clock")
                            Console.Error.WriteLine(JsonSerializer.Serialize(new { benchClockMs = watch.Elapsed.TotalMilliseconds }));
                    }
                }
                finally { control.Stopped = true; }
            });

            using Stream stdout = Console.OpenStandardOutput();
            MFStartup().CheckError();
            try
            {
                watch.Start();
                bool ready = false;
                while (!control.Stopped)
                {
                    try
                    {
                        Capture(display, fps, bitrate, maxWidth, testPattern, control, stdout, watch, ref ready);
                    }
                    catch (SharpGenException error) when (!testPattern && ready && IsTemporaryDuplicationFailure(error.ResultCode.Code))
                    {
                        Thread.Sleep(200);
                    }
                }
            }
            finally { MFShutdown(); }
        }

        private static bool IsTemporaryDuplicationFailure(int code) => code is AccessLost
            or unchecked((int)0x887A0028) // DXGI_ERROR_SESSION_DISCONNECTED
            or unchecked((int)0x80070005); // Secure desktop

        // Avoid rounding a short wait to the next scheduler tick on high-refresh
        // streams. This timer is private to the encoder and doesn't change the system clock.
        private sealed class FrameTimer : WaitHandle
        {
            private const uint HighResolution = 0x00000002;
            private const uint SynchronizeAndModify = 0x00100002;

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            private static extern SafeWaitHandle CreateWaitableTimerExW(IntPtr attributes, IntPtr name,
                uint flags, uint desiredAccess);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            private static extern bool SetWaitableTimer(SafeWaitHandle handle, ref long dueTime, int period,
                IntPtr callback, IntPtr argument, bool resume);

            public FrameTimer()
            {
                SafeWaitHandle = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, HighResolution, SynchronizeAndModify);
            }

            public void Pace(long remaining)
            {
                // Also wake regularly to drain encoded output and take new input credits.
                long delay = remaining <= 0 ? 3500 :
                    Math.Clamp((long)(remaining * (10_000_000.0 / Stopwatch.Frequency)), 1500, 12000);
                long due = -delay;
                if (!SafeWaitHandle.IsInvalid &&
                    SetWaitableTimer(SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
                    WaitOne(4);
                else Thread.Sleep(1);
            }
        }

        private sealed class StreamControl
        {
            public volatile bool Stopped;
            public int Keyframe = 1;
        }

        private static (IDXGIAdapter1 Adapter, IDXGIOutput1 Output) FindOutput(int display)
        {
            var (screen, _) = DisplayLayout.Resolve(display);
            using var factory = CreateDXGIFactory1<IDXGIFactory1>();
            for (int i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
            {
                using (adapter)
                {
                    for (int j = 0; adapter.EnumOutputs(j, out var output).Success; j++)
                    {
                        using (output)
                        {
                            if (output.Description.AttachedToDesktop &&
                                string.Equals(output.Description.DeviceName, screen.DeviceName, StringComparison.OrdinalIgnoreCase))
                            {
                                return (adapter.QueryInterface<IDXGIAdapter1>(), output.QueryInterface<IDXGIOutput1>());
                            }
                        }
                    }
                }
            }
            throw new InvalidOperationException($"Display {display} has no attached DXGI output.");
        }

        private static void Capture(int display, int fps, int bitrate, int maxWidth, bool testPattern, StreamControl control,
            Stream stdout, Stopwatch watch, ref bool ready)
        {
            var (adapter, output) = testPattern ? (OffscreenVideoPattern.FindAdapter(), null) : FindOutput(display);
            using var adapterOwner = adapter;
            using var outputOwner = output;
            D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                null!, out var device, out var context).CheckError();
            using var deviceOwner = device;
            using var contextOwner = context;
            using (var multithread = context.QueryInterface<ID3D11Multithread>())
                multithread.SetMultithreadProtected(true);
            using var duplication = output?.DuplicateOutput(device);
            var mode = duplication?.Description.ModeDescription;
            var bounds = output?.Description.DesktopCoordinates;
            int sourceWidth = mode?.Width ?? OffscreenVideoPattern.Width;
            int sourceHeight = mode?.Height ?? OffscreenVideoPattern.Height;
            int displayWidth = bounds.HasValue ? bounds.Value.Right - bounds.Value.Left : sourceWidth;
            int displayHeight = bounds.HasValue ? bounds.Value.Bottom - bounds.Value.Top : sourceHeight;
            int width = (maxWidth > 0 ? Math.Min(displayWidth, maxWidth) : displayWidth) & ~1;
            int height = Math.Max(2, (int)Math.Round(displayHeight * (double)width / displayWidth) & ~1);
            if (width < 2 || width > ushort.MaxValue || height > ushort.MaxValue)
                throw new InvalidOperationException("Display dimensions cannot be encoded.");

            using var videoDevice = device.QueryInterface<ID3D11VideoDevice>();
            using var videoContext = context.QueryInterface<ID3D11VideoContext>();
            var rate = new Rational(fps, 1);
            using var enumerator = videoDevice.CreateVideoProcessorEnumerator(new VideoProcessorContentDescription
            {
                InputFrameFormat = VideoFrameFormat.Progressive, InputFrameRate = rate, OutputFrameRate = rate,
                InputWidth = sourceWidth, InputHeight = sourceHeight, OutputWidth = width, OutputHeight = height,
                Usage = VideoUsage.PlaybackNormal
            });
            using var processor = videoDevice.CreateVideoProcessor(enumerator, 0);
            videoContext.VideoProcessorSetStreamAutoProcessingMode(processor, 0, false);
            videoContext.VideoProcessorSetStreamSourceRect(processor, 0, true, new RawRect(0, 0, sourceWidth, sourceHeight));
            videoContext.VideoProcessorSetStreamDestRect(processor, 0, true, new RawRect(0, 0, width, height));
            videoContext.VideoProcessorSetOutputTargetRect(processor, true, new RawRect(0, 0, width, height));
            var rotation = output?.Description.Rotation ?? ModeRotation.Identity;
            if (rotation is ModeRotation.Rotate90 or ModeRotation.Rotate180 or ModeRotation.Rotate270)
                videoContext.VideoProcessorSetStreamRotation(processor, 0, true, (Vortice.Direct3D11.VideoProcessorRotation)((int)rotation - 1));

            using var rgb = device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm,
                sourceWidth, sourceHeight, 1, 1, BindFlags.None));
            using var input = videoDevice.CreateVideoProcessorInputView(rgb, enumerator,
                new VideoProcessorInputViewDescription { ViewDimension = VideoProcessorInputViewDimension.Texture2D });
            var streams = new[] { new VideoProcessorStream { Enable = true, InputSurface = input } };
            using var encoder = Encoder.Open(device, width, height, fps, bitrate, stdout, hardwareOnly: testPattern);
            using var staging = encoder.UsesGpu ? null : device.CreateTexture2D(new Texture2DDescription(
                Format.NV12, width, height, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
            using var pattern = testPattern ? new OffscreenVideoPattern(device, context) : null;

            if (!ready)
            {
                if (testPattern)
                    Console.Error.WriteLine(JsonSerializer.Serialize(new { ok = true, encoder = encoder.Name, width, height, fps,
                        source = "offscreen-pattern", adapter = adapter.Description1.Description, hardwareMft = true,
                        dxgiSurfaceInput = encoder.UsesGpu }));
                else
                    Console.Error.WriteLine(JsonSerializer.Serialize(new { ok = true, encoder = encoder.Name, width, height, fps }));
                ready = true;
            }

            bool hasDesktop = false;
            long nextFrame = 0;
            long frameTicks = Stopwatch.Frequency / fps;
            using var pacer = fps > 60 ? new FrameTimer() : null;
            Interlocked.Exchange(ref control.Keyframe, 1);
            while (!control.Stopped)
            {
                encoder.Pump();
                long remainingTicks = nextFrame - watch.ElapsedTicks;
                if (!encoder.CanAcceptInput || remainingTicks > 0)
                {
                    if (pacer != null) pacer.Pace(remainingTicks);
                    else Thread.Sleep(1);
                    continue;
                }

                long timestamp;
                if (pattern != null)
                {
                    timestamp = watch.ElapsedTicks;
                    pattern.CopyNext(context, rgb);
                }
                else
                {
                    bool forceKey = Volatile.Read(ref control.Keyframe) != 0;
                    var acquired = duplication!.AcquireNextFrame(forceKey && hasDesktop ? 0 : 8, out _, out var resource);
                    if (acquired.Success)
                    {
                        try
                        {
                            using (resource)
                            using (var source = resource.QueryInterface<ID3D11Texture2D>())
                                context.CopyResource(rgb, source);
                            hasDesktop = true;
                        }
                        finally { duplication.ReleaseFrame().CheckError(); }
                    }
                    else if (acquired.Code != WaitTimeout) acquired.CheckError();
                    else if (!forceKey || !hasDesktop) continue;
                    timestamp = watch.ElapsedTicks;
                }

                if (control.Stopped) break;
                // Each sample owns its surface until Media Foundation drops its reference.
                // Reusing the same texture would race the asynchronous hardware encoder.
                using var nv12 = device.CreateTexture2D(new Texture2DDescription(
                    Format.NV12, width, height, 1, 1, BindFlags.RenderTarget));
                using var target = videoDevice.CreateVideoProcessorOutputView(nv12, enumerator,
                    new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D });
                videoContext.VideoProcessorBlt(processor, target, 0, 1, streams);

                using var sample = MFCreateSample();
                using var buffer = staging == null
                    ? MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, nv12, 0, false)
                    : ReadNv12(context, nv12, staging, width, height);
                if (staging == null) buffer.CurrentLength = width * height * 3 / 2;
                sample.AddBuffer(buffer);
                sample.SampleTime = (long)(timestamp * (10_000_000.0 / Stopwatch.Frequency));
                sample.SampleDuration = 10_000_000 / fps;
                encoder.Submit(sample, Interlocked.Exchange(ref control.Keyframe, 0) != 0);
                nextFrame = Math.Max(nextFrame + frameTicks, timestamp + frameTicks / 2);
            }
        }

        private static IMFMediaBuffer ReadNv12(ID3D11DeviceContext context, ID3D11Texture2D source,
            ID3D11Texture2D staging, int width, int height)
        {
            context.CopyResource(staging, source);
            var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                int rows = height * 3 / 2;
                var buffer = MFCreateMemoryBuffer(width * rows);
                try
                {
                    buffer.Lock(out var destination, out _, out _);
                    try
                    {
                        var row = new byte[width];
                        for (int y = 0; y < rows; y++)
                        {
                            Marshal.Copy(mapped.DataPointer + y * mapped.RowPitch, row, 0, width);
                            Marshal.Copy(row, 0, destination + y * width, width);
                        }
                    }
                    finally { buffer.Unlock(); }
                    buffer.CurrentLength = width * rows;
                    return buffer;
                }
                catch { buffer.Dispose(); throw; }
            }
            finally { context.Unmap(staging, 0); }
        }

        private sealed class Encoder : IDisposable
        {
            private const int NoEvents = unchecked((int)0xC00D3E80);
            private const int NeedMoreInput = unchecked((int)0xC00D6D72);
            private const int StreamChange = unchecked((int)0xC00D6D61);
            private const int ProvidesOrCanProvideSamples = 0x100 | 0x200;
            private static readonly Guid CodecApiId = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
            private static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
            private static readonly Guid RateControl = new("1c0608e9-370c-4710-8a58-cb6181c42423");
            private static readonly Guid BFrames = new("8d390aac-dc5c-4200-b57f-814d04babab2");
            private static readonly Guid Gop = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
            private static readonly Guid ForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate int SetCodecValue(IntPtr self, ref Guid property, ref VariantValue value);

            [StructLayout(LayoutKind.Explicit, Size = 24)]
            private struct VariantValue
            {
                [FieldOffset(0)] public ushort Type;
                [FieldOffset(8)] public uint Value;
            }

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate int GetAllocatedBlob(IntPtr self, ref Guid key, out IntPtr data, out uint size);

            private readonly IMFTransform transform;
            private readonly Stream stdout;
            private readonly int width, height;
            private IMFMediaEventGenerator? events;
            private IMFDXGIDeviceManager? manager;
            private IntPtr codec;
            private SetCodecValue? setCodec;
            private int credits;
            private int nalLengthSize = 4;
            private byte[]? sps, pps;
            private bool sentKeyframe;
            private bool streaming;

            private Encoder(IMFTransform transform, string name, int width, int height, Stream stdout)
            {
                this.transform = transform;
                this.width = width;
                this.height = height;
                this.stdout = stdout;
                Name = name;
            }

            public string Name { get; }
            public bool UsesGpu => manager != null;
            public bool CanAcceptInput => events == null || credits > 0;

            public static Encoder Open(ID3D11Device device, int width, int height, int fps, int bitrate, Stream stdout,
                bool hardwareOnly)
            {
                Exception? last = null;
                var output = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.H264 };
                foreach (var flags in new[] { EnumFlag.EnumFlagHardware, EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagAsyncmft })
                {
                    if (hardwareOnly && flags != EnumFlag.EnumFlagHardware) break;
                    MFTEnumEx(TransformCategoryGuids.VideoEncoder, (uint)(flags | EnumFlag.EnumFlagSortandfilter),
                        null, output, out var list, out uint count);
                    try
                    {
                        for (int i = 0; i < count; i++)
                        {
                            IntPtr activation = Marshal.ReadIntPtr(list, i * IntPtr.Size);
                            Marshal.WriteIntPtr(list, i * IntPtr.Size, IntPtr.Zero);
                            using var activate = new IMFActivate(activation);
                            Encoder? encoder = null;
                            try
                            {
                                string name = activate.GetString(TransformAttributeKeys.MftFriendlyNameAttribute);
                                encoder = new Encoder(activate.ActivateObject<IMFTransform>(), name, width, height, stdout);
                                encoder.Initialize(device, fps, bitrate);
                                return encoder;
                            }
                            catch (Exception error)
                            {
                                last = error;
                                encoder?.Dispose();
                                Console.Error.WriteLine($"H.264 MFT initialization failed: {error.Message}");
                            }
                        }
                    }
                    finally
                    {
                        for (int i = 0; i < count; i++)
                        {
                            IntPtr activation = Marshal.ReadIntPtr(list, i * IntPtr.Size);
                            if (activation != IntPtr.Zero) Marshal.Release(activation);
                        }
                        Marshal.FreeCoTaskMem(list);
                    }
                }
                string kind = hardwareOnly ? " hardware" : "";
                throw new InvalidOperationException($"No Media Foundation{kind} H.264 encoder could be initialized.", last);
            }

            private void Initialize(ID3D11Device device, int fps, int bitrate)
            {
                using var attributes = GetAttributes();
                if (attributes != null && attributes.GetUInt32(TransformAttributeKeys.TransformAsync, out uint async).Success && async != 0)
                {
                    attributes.SetUInt32(TransformAttributeKeys.TransformAsyncUnlock, 1).CheckError();
                    events = transform.QueryInterface<IMFMediaEventGenerator>();
                }
                if (attributes != null && attributes.GetUInt32(TransformAttributeKeys.D3D11Aware, out uint aware).Success && aware != 0)
                {
                    manager = MFCreateDXGIDeviceManager();
                    manager.ResetDevice(device).CheckError();
                    transform.ProcessMessage(TMessageType.MessageSetD3DManager, (UIntPtr)(ulong)manager.NativePointer.ToInt64());
                }

                Guid codecId = CodecApiId;
                if (Marshal.QueryInterface(transform.NativePointer, ref codecId, out codec) >= 0)
                    setCodec = Method<SetCodecValue>(codec, 9);
                Set(LowLatency, 0xffff, 11); // VT_BOOL / VARIANT_TRUE
                Set(RateControl, 0); // eAVEncCommonRateControlMode_CBR
                bool zeroBFrames = Set(BFrames, 0);
                Set(Gop, (uint)(fps * 2));

                using var output = CreateType(VideoFormatGuids.H264, fps);
                output.SetUInt32(MediaTypeAttributeKeys.AvgBitrate, (uint)bitrate).CheckError();
                output.SetUInt32(MediaTypeAttributeKeys.Mpeg2Profile, zeroBFrames ? 77u : 66u).CheckError(); // Main or Baseline
                transform.SetOutputType(0, output, 0);
                using var input = CreateType(VideoFormatGuids.NV12, fps);
                transform.SetInputType(0, input, 0);
                ReadParameterSets();
                transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
                transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
                streaming = true;
            }

            private IMFAttributes? GetAttributes()
            {
                try { return transform.Attributes; }
                catch (SharpGenException error) when (error.ResultCode.Code == unchecked((int)0x80004001))
                {
                    return null; // A synchronous MFT may omit its global attribute store.
                }
            }

            private IMFMediaType CreateType(Guid format, int fps)
            {
                var type = MFCreateMediaType();
                type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
                type.Set(MediaTypeAttributeKeys.Subtype, format).CheckError();
                type.SetUInt64(MediaTypeAttributeKeys.FrameSize, ((ulong)width << 32) | (uint)height).CheckError();
                type.SetUInt64(MediaTypeAttributeKeys.FrameRate, ((ulong)fps << 32) | 1).CheckError();
                type.SetUInt64(MediaTypeAttributeKeys.PixelAspectRatio, (1UL << 32) | 1).CheckError();
                type.SetUInt32(MediaTypeAttributeKeys.InterlaceMode, 2).CheckError(); // Progressive
                return type;
            }

            private bool Set(Guid property, uint value, ushort type = 19)
            {
                var variant = new VariantValue { Type = type, Value = value };
                return setCodec != null && setCodec(codec, ref property, ref variant) >= 0;
            }

            public void Submit(IMFSample sample, bool forceKeyframe)
            {
                if (forceKeyframe) Set(ForceKeyFrame, 1);
                transform.ProcessInput(0, sample, 0);
                if (events != null) credits--;
                Pump();
            }

            public void Pump()
            {
                if (events == null)
                {
                    while (ReadOutput()) { }
                    return;
                }
                while (true)
                {
                    IMFMediaEvent mediaEvent;
                    try { mediaEvent = events.GetEvent(1); } // MF_EVENT_FLAG_NO_WAIT
                    catch (SharpGenException error) when (error.ResultCode.Code == NoEvents) { return; }
                    using (mediaEvent)
                    {
                        mediaEvent.Status.CheckError();
                        if (mediaEvent.Type == MediaEventTypes.TransformNeedInput) credits++;
                        if (mediaEvent.Type == MediaEventTypes.TransformHaveOutput) ReadOutput();
                    }
                }
            }

            private bool ReadOutput()
            {
                var info = transform.GetOutputStreamInfo(0);
                using var supplied = (info.Flags & ProvidesOrCanProvideSamples) != 0 ? null : MFCreateSample();
                if (supplied != null)
                {
                    using var memory = MFCreateMemoryBuffer(Math.Max(info.Size, width * height));
                    supplied.AddBuffer(memory);
                }
                var result = new OutputDataBuffer { Sample = supplied };
                try
                {
                    var status = transform.ProcessOutput(0, 1, ref result, out _);
                    if (status.Code == NeedMoreInput) return false;
                    if (status.Code == StreamChange)
                    {
                        using var type = transform.GetOutputAvailableType(0, 0);
                        transform.SetOutputType(0, type, 0);
                        ReadParameterSets();
                        return true;
                    }
                    status.CheckError();
                    if (result.Sample != null) WriteSample(result.Sample);
                    return true;
                }
                finally
                {
                    result.Events?.Dispose();
                    // SharpGen wraps returned COM pointers again even for a caller-provided sample.
                    if (result.Sample != null && !ReferenceEquals(result.Sample, supplied))
                    {
                        if (supplied != null && result.Sample.NativePointer == supplied.NativePointer)
                            result.Sample.NativePointer = IntPtr.Zero;
                        result.Sample.Dispose();
                    }
                }
            }

            private static T Method<T>(IntPtr instance, int slot) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

            private void ReadParameterSets()
            {
                using var output = transform.GetOutputCurrentType(0);
                Guid key = MediaTypeAttributeKeys.MpegSequenceHeader;
                var getBlob = Method<GetAllocatedBlob>(output.NativePointer, 16);
                if (getBlob(output.NativePointer, ref key, out var data, out uint length) < 0) return;
                try
                {
                    if (length == 0 || length > MaxPayload) return;
                    var bytes = new byte[length];
                    Marshal.Copy(data, bytes, 0, bytes.Length);
                    if (bytes[0] == 1 && bytes.Length >= 7) ReadAvcConfig(bytes);
                    else CacheParameterSets(SplitNals(bytes, nalLengthSize));
                }
                finally { Marshal.FreeCoTaskMem(data); }
            }

            private void ReadAvcConfig(byte[] bytes)
            {
                nalLengthSize = (bytes[4] & 3) + 1;
                int offset = 6;
                int count = bytes[5] & 31;
                for (int group = 0; group < 2; group++)
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (offset + 2 > bytes.Length) return;
                        int size = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset, 2));
                        offset += 2;
                        if (size == 0 || size > bytes.Length - offset) return;
                        CacheParameterSet(bytes.AsMemory(offset, size));
                        offset += size;
                    }
                    if (offset >= bytes.Length) return;
                    count = bytes[offset++];
                }
            }

            private void CacheParameterSets(List<ReadOnlyMemory<byte>> nals)
            {
                foreach (var nal in nals) CacheParameterSet(nal);
            }

            private void CacheParameterSet(ReadOnlyMemory<byte> nal)
            {
                if (nal.IsEmpty) return;
                int type = nal.Span[0] & 31;
                if (type == 7) sps = nal.ToArray();
                if (type == 8) pps = nal.ToArray();
            }

            private void WriteSample(IMFSample sample)
            {
                using var buffer = sample.ConvertToContiguousBuffer();
                int length = buffer.CurrentLength;
                if (length <= 0 || length > MaxPayload) return;
                var bytes = new byte[length];
                buffer.Lock(out var data, out _, out _);
                try { Marshal.Copy(data, bytes, 0, length); }
                finally { buffer.Unlock(); }

                var nals = SplitNals(bytes, nalLengthSize);
                CacheParameterSets(nals);
                bool idr = nals.Exists(nal => (nal.Span[0] & 31) == 5);
                if (idr && (sps == null || pps == null)) ReadParameterSets();
                if (idr)
                {
                    if (sps == null || pps == null) return;
                    nals.RemoveAll(nal => (nal.Span[0] & 31) is 7 or 8);
                    nals.Insert(0, pps);
                    nals.Insert(0, sps);
                    sentKeyframe = true;
                }
                else if (!sentKeyframe || !nals.Exists(nal => (nal.Span[0] & 31) is >= 1 and <= 5)) return;

                int payloadSize = 0;
                foreach (var nal in nals) payloadSize += StartCode.Length + nal.Length;
                if (payloadSize > MaxPayload) return;
                var packet = new byte[17 + payloadSize];
                packet[0] = (byte)'N'; packet[1] = (byte)'X'; packet[2] = (byte)'V'; packet[3] = (byte)'1';
                packet[4] = idr ? (byte)1 : (byte)0;
                BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(5), (ushort)width);
                BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(7), (ushort)height);
                BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(9), unchecked((uint)(sample.SampleTime / 10_000)));
                BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(13), (uint)payloadSize);
                int offset = 17;
                foreach (var nal in nals)
                {
                    StartCode.CopyTo(packet, offset);
                    offset += StartCode.Length;
                    nal.CopyTo(packet.AsMemory(offset));
                    offset += nal.Length;
                }
                stdout.Write(packet);
            }

            private static List<ReadOnlyMemory<byte>> SplitNals(byte[] bytes, int lengthSize)
            {
                var nals = new List<ReadOnlyMemory<byte>>();
                int start = FindStart(bytes, 0, out int prefix);
                if (start >= 0 && start <= 1)
                {
                    while (start >= 0)
                    {
                        int payload = start + prefix;
                        start = FindStart(bytes, payload, out prefix);
                        int end = start < 0 ? bytes.Length : start;
                        if (end > payload) nals.Add(bytes.AsMemory(payload, end - payload));
                    }
                    return nals;
                }
                int offset = 0;
                while (offset + lengthSize <= bytes.Length)
                {
                    uint count = 0;
                    for (int i = 0; i < lengthSize; i++) count = (count << 8) | bytes[offset++];
                    if (count == 0 || count > bytes.Length - offset) break;
                    nals.Add(bytes.AsMemory(offset, (int)count));
                    offset += (int)count;
                    if (offset == bytes.Length) return nals;
                }
                nals.Clear();
                return nals;
            }

            private static int FindStart(ReadOnlySpan<byte> bytes, int start, out int prefix)
            {
                for (int i = start; i + 2 < bytes.Length; i++)
                {
                    if (bytes[i] != 0 || bytes[i + 1] != 0) continue;
                    if (bytes[i + 2] == 1) { prefix = 3; return i; }
                    if (bytes[i + 2] == 0 && i + 3 < bytes.Length && bytes[i + 3] == 1)
                    { prefix = 4; return i; }
                }
                prefix = 0;
                return -1;
            }

            public void Dispose()
            {
                try
                {
                    if (streaming)
                    {
                        transform.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero);
                        transform.ProcessMessage(TMessageType.MessageCommandFlush, UIntPtr.Zero);
                        transform.ProcessMessage(TMessageType.MessageNotifyEndStreaming, UIntPtr.Zero);
                    }
                }
                catch (SharpGenException) { /* Transform may have failed during initialization. */ }
                if (codec != IntPtr.Zero) Marshal.Release(codec);
                events?.Dispose();
                MFShutdownObject(transform);
                transform.Dispose();
                manager?.Dispose();
            }
        }
    }
}
