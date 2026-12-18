using System;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Vortice.Direct3D11.D3D11;
using static Vortice.DXGI.DXGI;

namespace NexDesk.Stream.Viewer;

/// <summary>Shared D3D11 device creation helper for the native viewer.</summary>
internal static class ViewerGpu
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

    /// <summary>
    /// Creates a D3D11 device with video support on the best hardware adapter and returns the
    /// adapter description alongside it. The caller owns the returned device/context.
    /// </summary>
    public static void CreateDevice(out ID3D11Device device, out ID3D11DeviceContext context, out string adapterName)
    {
        using IDXGIAdapter1 adapter = FindBestHardwareAdapter();
        adapterName = adapter.Description1.Description;
        CreateDevice(adapter, out device, out context);
    }

    public static void CreateDevice(IDXGIAdapter1 adapter, out ID3D11Device device, out ID3D11DeviceContext context)
    {
        if (adapter is null) throw new ArgumentNullException(nameof(adapter));
        D3D11CreateDevice(adapter, Vortice.Direct3D.DriverType.Unknown,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            null!, out device, out context).CheckError();
        using ID3D11Multithread multithread = context.QueryInterface<ID3D11Multithread>();
        multithread.SetMultithreadProtected(true);
    }
}
