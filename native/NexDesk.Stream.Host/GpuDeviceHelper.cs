using System;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Vortice.Direct3D11.D3D11;
using static Vortice.DXGI.DXGI;

namespace NexDesk.Stream.Host;

/// <summary>Shared D3D11 device helpers for capture, offscreen pattern and tests.</summary>
internal static class GpuDeviceHelper
{
    /// <summary>Selects the non-software DXGI adapter with the largest dedicated video memory.</summary>
    public static IDXGIAdapter1 FindBestHardwareAdapter()
    {
        using IDXGIFactory1 factory = CreateDXGIFactory1<IDXGIFactory1>();
        int selectedIndex = -1;
        long largestMemory = 0;
        for (int i = 0; factory.EnumAdapters1(i, out IDXGIAdapter1 adapter).Success; i++)
        {
            using (adapter)
            {
                AdapterDescription1 description = adapter.Description1;
                if ((description.Flags & AdapterFlags.Software) != 0)
                    continue;
                long memory = description.DedicatedVideoMemory;
                if (selectedIndex >= 0 && memory <= largestMemory)
                    continue;
                selectedIndex = i;
                largestMemory = memory;
            }
        }
        if (selectedIndex < 0)
            throw new InvalidOperationException("No hardware DXGI adapter is available.");
        factory.EnumAdapters1(selectedIndex, out IDXGIAdapter1 selected).CheckError();
        return selected;
    }

    public static void CreateDevice(IDXGIAdapter1 adapter, out ID3D11Device device, out ID3D11DeviceContext context)
    {
        if (adapter is null) throw new ArgumentNullException(nameof(adapter));
        D3D11CreateDevice(adapter, DriverType.Unknown,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            null!, out device, out context).CheckError();
    }

    /// <summary>
    /// Enumerates desktop-attached DXGI outputs in adapter order and returns the requested display.
    /// The caller owns both returned interfaces.
    /// </summary>
    public static (IDXGIAdapter1 Adapter, IDXGIOutput1 Output) FindAttachedOutput(int displayIndex)
    {
        if (displayIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(displayIndex));

        using IDXGIFactory1 factory = CreateDXGIFactory1<IDXGIFactory1>();
        int current = 0;
        for (int i = 0; factory.EnumAdapters1(i, out IDXGIAdapter1 adapter).Success; i++)
        {
            using (adapter)
            {
                for (int j = 0; adapter.EnumOutputs(j, out IDXGIOutput output).Success; j++)
                {
                    using (output)
                    {
                        OutputDescription description = output.Description;
                        if (!description.AttachedToDesktop)
                            continue;
                        if (current == displayIndex)
                            return (adapter.QueryInterface<IDXGIAdapter1>(), output.QueryInterface<IDXGIOutput1>());
                        current++;
                    }
                }
            }
        }
        throw new InvalidOperationException($"Display index {displayIndex} has no attached DXGI output.");
    }

    public static int AlignToEven(int value) => value & ~1;
}
