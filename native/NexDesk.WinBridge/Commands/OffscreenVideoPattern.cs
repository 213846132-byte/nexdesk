using System;
using System.Collections.Generic;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Vortice.DXGI.DXGI;

namespace NexDesk.WinBridge.Commands
{
    // Only used by the local stream-h264 --test-pattern true CLI. The frames are
    // uploaded before streaming so synthesis and CPU upload stay outside the timing window.
    internal sealed class OffscreenVideoPattern : IDisposable
    {
        public const int Width = 1920;
        public const int Height = 1080;
        private const int PhaseCount = 24;
        private readonly List<ID3D11Texture2D> frames = new(PhaseCount);
        private int phase;

        public static IDXGIAdapter1 FindAdapter()
        {
            using var factory = CreateDXGIFactory1<IDXGIFactory1>();
            int selectedIndex = -1;
            long largestMemory = 0;
            for (int i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
            {
                using (adapter)
                {
                    var description = adapter.Description1;
                    if ((description.Flags & AdapterFlags.Software) != 0) continue;
                    long memory = description.DedicatedVideoMemory;
                    if (selectedIndex >= 0 && memory <= largestMemory) continue;
                    selectedIndex = i;
                    largestMemory = memory;
                }
            }
            if (selectedIndex < 0) throw new InvalidOperationException("No hardware DXGI adapter for the test pattern.");
            factory.EnumAdapters1(selectedIndex, out var selected).CheckError();
            return selected;
        }

        public OffscreenVideoPattern(ID3D11Device device, ID3D11DeviceContext context)
        {
            var pixels = new uint[Width * Height];
            try
            {
                for (int frame = 0; frame < PhaseCount; frame++)
                {
                    Fill(pixels, frame);
                    var texture = device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm,
                        Width, Height, 1, 1, BindFlags.None));
                    frames.Add(texture);
                    context.UpdateSubresource(pixels, texture, 0, Width * sizeof(uint));
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void CopyNext(ID3D11DeviceContext context, ID3D11Texture2D destination)
        {
            context.CopyResource(destination, frames[phase]);
            phase = (phase + 1) % PhaseCount;
        }

        private static void Fill(uint[] pixels, int frame)
        {
            int xOffset = frame * 80;
            int yOffset = frame * 45;
            int markerX = frame * 70;
            int markerY = 120 + frame * 28;
            for (int y = 0; y < Height; y++)
            {
                int movedY = (y + yOffset) % Height;
                for (int x = 0; x < Width; x++)
                {
                    int movedX = (x + xOffset) % Width;
                    int checker = ((movedX / 64 + movedY / 48) & 1) * 75;
                    uint red = (uint)(32 + movedX * 145 / Width + checker);
                    uint green = (uint)(25 + movedY * 140 / Height + checker);
                    uint blue = (uint)(35 + (movedX / 160 % 4) * 38 + checker);
                    bool marker = x >= markerX && x < markerX + 180 && y >= markerY && y < markerY + 120;
                    pixels[y * Width + x] = marker ? 0xffffe020u : 0xff000000u | red << 16 | green << 8 | blue;
                }
            }
        }

        public void Dispose()
        {
            foreach (var frame in frames) frame.Dispose();
        }
    }
}
