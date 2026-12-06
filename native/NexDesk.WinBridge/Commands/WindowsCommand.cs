using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using NexDesk.WinBridge.Cli;
using NexDesk.WinBridge.Interop;

namespace NexDesk.WinBridge.Commands
{
    internal static class WindowsCommand
    {
        public static void Run(CommandLine commandLine)
        {
            commandLine.EnsureOnly();

            var windows = new List<WindowDto>();
            var processNames = new Dictionary<uint, string>();
            IntPtr foreground = NativeMethods.GetForegroundWindow();
            IntPtr foregroundRoot = foreground == IntPtr.Zero
                ? IntPtr.Zero
                : NativeMethods.GetAncestor(foreground, NativeMethods.GaRoot);

            NativeMethods.EnumWindows(
                (window, _) =>
                {
                    try
                    {
                        CollectWindow(window, foreground, foregroundRoot, processNames, windows);
                    }
                    catch
                    {
                        // One broken window must not abort the whole enumeration.
                    }

                    return true;
                },
                IntPtr.Zero);

            JsonOut.Write(new { windows });
        }

        private static void CollectWindow(
            IntPtr window,
            IntPtr foreground,
            IntPtr foregroundRoot,
            Dictionary<uint, string> processNames,
            List<WindowDto> windows)
        {
            if (!NativeMethods.IsWindowVisible(window))
            {
                return;
            }

            int titleLength = NativeMethods.GetWindowTextLength(window);
            if (titleLength <= 0)
            {
                return;
            }

            var titleBuilder = new StringBuilder(titleLength + 1);
            if (NativeMethods.GetWindowText(window, titleBuilder, titleBuilder.Capacity) <= 0)
            {
                return;
            }

            string title = titleBuilder.ToString();
            if (string.IsNullOrWhiteSpace(title))
            {
                return;
            }

            if (IsCloaked(window))
            {
                return;
            }

            NativeMethods.GetWindowThreadProcessId(window, out uint processId);
            string processName = ResolveProcessName(processId, processNames);

            NativeMethods.GetWindowRect(window, out NativeMethods.Rect rect);
            int width = Math.Max(0, rect.Width);
            int height = Math.Max(0, rect.Height);

            windows.Add(new WindowDto
            {
                Handle = "0x" + window.ToInt64().ToString("X"),
                Title = title,
                ProcessName = processName,
                Pid = unchecked((int)processId),
                X = rect.Left,
                Y = rect.Top,
                Width = width,
                Height = height,
                IsActive = window == foreground || window == foregroundRoot,
                IsMinimized = NativeMethods.IsIconic(window)
            });
        }

        private static bool IsCloaked(IntPtr window)
        {
            try
            {
                int result = NativeMethods.DwmGetWindowAttribute(
                    window,
                    NativeMethods.DwmwaCloaked,
                    out int cloaked,
                    sizeof(int));

                return result == 0 && cloaked != 0;
            }
            catch (DllNotFoundException)
            {
                return false;
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
        }

        private static string ResolveProcessName(uint processId, Dictionary<uint, string> cache)
        {
            if (cache.TryGetValue(processId, out string? cached))
            {
                return cached;
            }

            string name;
            try
            {
                using Process process = Process.GetProcessById(unchecked((int)processId));
                name = process.ProcessName;
            }
            catch
            {
                name = "unknown";
            }

            cache[processId] = name;
            return name;
        }

        private sealed class WindowDto
        {
            public string Handle { get; set; } = string.Empty;

            public string Title { get; set; } = string.Empty;

            public string ProcessName { get; set; } = string.Empty;

            public int Pid { get; set; }

            public int X { get; set; }

            public int Y { get; set; }

            public int Width { get; set; }

            public int Height { get; set; }

            public bool IsActive { get; set; }

            public bool IsMinimized { get; set; }
        }
    }
}
