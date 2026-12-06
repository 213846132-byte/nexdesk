using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using NexDesk.WinBridge.Cli;

namespace NexDesk.WinBridge.Interop
{
    internal static class DisplayLayout
    {
        /// <summary>
        /// Stable order: primary first, then left-to-right, top-to-bottom. This makes display
        /// index 0 always the primary monitor, which is also the screenshot default.
        /// </summary>
        public static Screen[] OrderedScreens()
        {
            return Screen.AllScreens
                .OrderByDescending(screen => screen.Primary)
                .ThenBy(screen => screen.Bounds.X)
                .ThenBy(screen => screen.Bounds.Y)
                .ToArray();
        }

        public static (Screen Screen, int Index) Resolve(int requestedIndex)
        {
            Screen[] screens = OrderedScreens();
            if (screens.Length == 0)
            {
                throw new BridgeException("No displays were reported by Windows.", "no_displays");
            }

            if (requestedIndex >= 0 && requestedIndex < screens.Length)
            {
                return (screens[requestedIndex], requestedIndex);
            }

            for (int i = 0; i < screens.Length; i++)
            {
                if (screens[i].Primary)
                {
                    return (screens[i], i);
                }
            }

            return (screens[0], 0);
        }
    }

    internal sealed class DisplayProbe
    {
        private static readonly string[] VirtualKeywords =
        {
            "sudomaker", "sudovda", "vdd", "indirect", "virtual", "parsec"
        };

        private DisplayProbe(string deviceName, string monitorString, string monitorId, string adapterString)
        {
            DeviceName = deviceName;
            MonitorString = monitorString;
            MonitorId = monitorId;
            AdapterString = adapterString;
        }

        public string DeviceName { get; }

        public string MonitorString { get; }

        public string MonitorId { get; }

        public string AdapterString { get; }

        public string FriendlyName =>
            !string.IsNullOrWhiteSpace(MonitorString) ? MonitorString : AdapterString;

        public bool IsVirtual
        {
            get
            {
                string haystack = string.Join("|", DeviceName, MonitorString, MonitorId, AdapterString);
                return VirtualKeywords.Any(
                    keyword => haystack.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0);
            }
        }

        public static DisplayProbe Read(string deviceName)
        {
            string monitorString = string.Empty;
            string monitorId = string.Empty;
            string adapterString = string.Empty;

            try
            {
                NativeMethods.DisplayDevice monitor = NativeMethods.DisplayDevice.Create();
                if (NativeMethods.EnumDisplayDevices(deviceName, 0, ref monitor, 0))
                {
                    monitorString = monitor.DeviceString ?? string.Empty;
                    monitorId = monitor.DeviceID ?? string.Empty;
                }
            }
            catch
            {
                // Monitor metadata is optional; Screen.DeviceName still identifies the display.
            }

            try
            {
                for (uint i = 0; i < 64; i++)
                {
                    NativeMethods.DisplayDevice adapter = NativeMethods.DisplayDevice.Create();
                    if (!NativeMethods.EnumDisplayDevices(null, i, ref adapter, 0))
                    {
                        break;
                    }

                    if (string.Equals(adapter.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        adapterString = adapter.DeviceString ?? string.Empty;
                        monitorId = string.IsNullOrEmpty(monitorId)
                            ? adapter.DeviceID ?? string.Empty
                            : monitorId;
                        break;
                    }
                }
            }
            catch
            {
                // Adapter metadata is optional.
            }

            return new DisplayProbe(deviceName, monitorString, monitorId, adapterString);
        }

        public static int ReadRefreshRate(string deviceName)
        {
            try
            {
                var devMode = new NativeMethods.DevMode
                {
                    dmSize = (ushort)Marshal.SizeOf<NativeMethods.DevMode>()
                };

                if (NativeMethods.EnumDisplaySettings(deviceName, NativeMethods.EnumCurrentSettings, ref devMode))
                {
                    // 0/1 means "hardware default"; report 0 instead of inventing a number.
                    return devMode.dmDisplayFrequency > 1 ? (int)devMode.dmDisplayFrequency : 0;
                }
            }
            catch
            {
                // Ignore; refresh rate is optional.
            }

            return 0;
        }
    }
}
