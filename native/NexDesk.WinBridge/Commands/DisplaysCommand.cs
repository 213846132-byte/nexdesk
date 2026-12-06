using System.Collections.Generic;
using System.Windows.Forms;
using NexDesk.WinBridge.Cli;
using NexDesk.WinBridge.Interop;

namespace NexDesk.WinBridge.Commands
{
    internal static class DisplaysCommand
    {
        public static void Run(CommandLine commandLine)
        {
            commandLine.EnsureOnly();

            Screen[] screens = DisplayLayout.OrderedScreens();
            var displays = new List<DisplayDto>(screens.Length);

            for (int index = 0; index < screens.Length; index++)
            {
                Screen screen = screens[index];
                DisplayProbe probe = DisplayProbe.Read(screen.DeviceName);

                string name = probe.FriendlyName;
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = screen.DeviceName;
                }
                else if (name.IndexOf("DISPLAY", System.StringComparison.OrdinalIgnoreCase) < 0)
                {
                    name = $"{name} ({screen.DeviceName})";
                }

                displays.Add(new DisplayDto
                {
                    Index = index,
                    Name = name,
                    Primary = screen.Primary,
                    X = screen.Bounds.X,
                    Y = screen.Bounds.Y,
                    Width = screen.Bounds.Width,
                    Height = screen.Bounds.Height,
                    RefreshRate = DisplayProbe.ReadRefreshRate(screen.DeviceName),
                    IsVirtual = probe.IsVirtual
                });
            }

            JsonOut.Write(new { displays });
        }

        private sealed class DisplayDto
        {
            public int Index { get; set; }

            public string Name { get; set; } = string.Empty;

            public bool Primary { get; set; }

            public int X { get; set; }

            public int Y { get; set; }

            public int Width { get; set; }

            public int Height { get; set; }

            public int RefreshRate { get; set; }

            public bool IsVirtual { get; set; }
        }
    }
}
