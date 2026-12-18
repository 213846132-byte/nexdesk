using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace NexDesk.WinBridge.Interop
{
    internal static class LoopbackAudio
    {
        private const int Render = 0;
        private const int Multimedia = 1;
        private const uint Loopback = 0x00020000;
        private const uint NoPersist = 0x00080000;
        private const uint Silent = 0x2;
        private const uint Discontinuity = 0x1;
        private const uint ClassContextAll = 23;

        public static void Capture(CancellationToken cancel, Action ready, Action<byte[]> output, int rate = 24000)
        {
            var enumerator = (IDeviceEnumerator)new DeviceEnumerator();
            IDevice? endpoint = null;
            IAudioClient? client = null;
            ICaptureClient? capture = null;
            IntPtr format = IntPtr.Zero;
            bool started = false;
            try
            {
                enumerator.GetDefaultAudioEndpoint(Render, Multimedia, out endpoint);
                Guid audioClientId = typeof(IAudioClient).GUID;
                endpoint.Activate(ref audioClientId, ClassContextAll, IntPtr.Zero, out object audioClient);
                client = (IAudioClient)audioClient;
                client.GetMixFormat(out format);
                var mixer = new LoopbackPcm(LoopbackPcm.MixFormat.FromWaveFormat(format), output, rate);
                // Shared-mode loopback on the default playback endpoint. Polling also
                // works on drivers without loopback event notifications.
                client.Initialize(0, Loopback | NoPersist, 1_000_000, 0, format, IntPtr.Zero);
                Guid captureId = typeof(ICaptureClient).GUID;
                client.GetService(ref captureId, out object captureClient);
                capture = (ICaptureClient)captureClient;
                cancel.ThrowIfCancellationRequested();
                client.Start();
                started = true;
                ready();

                byte[] packet = Array.Empty<byte>();
                while (!cancel.IsCancellationRequested)
                {
                    capture.GetNextPacketSize(out uint available);
                    if (available == 0)
                    {
                        // Flush a partial chunk as soon as the native queue empties.
                        mixer.Flush();
                        if (cancel.WaitHandle.WaitOne(10)) break;
                        continue;
                    }

                    capture.GetBuffer(out IntPtr samples, out uint frames, out uint flags, out _, out _);
                    try
                    {
                        int bytes = checked((int)frames * mixer.BlockAlign);
                        if ((flags & Silent) == 0 && bytes != 0)
                        {
                            if (packet.Length < bytes) packet = new byte[bytes];
                            Marshal.Copy(samples, packet, 0, bytes);
                        }
                    }
                    finally
                    {
                        capture.ReleaseBuffer(frames);
                    }
                    if (cancel.IsCancellationRequested) break;
                    if ((flags & Discontinuity) != 0) mixer.Reset();
                    mixer.Append(packet, (int)frames, (flags & Silent) != 0);
                }
            }
            finally
            {
                if (started)
                {
                    try { client!.Stop(); }
                    catch (COMException) { /* The endpoint can be unplugged while stopping. */ }
                }
                if (format != IntPtr.Zero) Marshal.FreeCoTaskMem(format);
                if (capture != null) Marshal.ReleaseComObject(capture);
                if (client != null) Marshal.ReleaseComObject(client);
                if (endpoint != null) Marshal.ReleaseComObject(endpoint);
                Marshal.ReleaseComObject(enumerator);
            }
        }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class DeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDeviceEnumerator
        {
            void EnumAudioEndpoints(int dataFlow, uint stateMask, out IntPtr devices);
            void GetDefaultAudioEndpoint(int dataFlow, int role, out IDevice endpoint);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDevice
        {
            void Activate(ref Guid iid, uint context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioClient
        {
            void Initialize(int shareMode, uint flags, long duration, long periodicity, IntPtr format, IntPtr sessionGuid);
            void GetBufferSize(out uint frames);
            void GetStreamLatency(out long latency);
            void GetCurrentPadding(out uint frames);
            void IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestFormat);
            void GetMixFormat(out IntPtr format);
            void GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
            void Start();
            void Stop();
            void Reset();
            void SetEventHandle(IntPtr handle);
            void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        }

        [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ICaptureClient
        {
            void GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong position, out ulong counter);
            void ReleaseBuffer(uint frames);
            void GetNextPacketSize(out uint frames);
        }
    }
}
