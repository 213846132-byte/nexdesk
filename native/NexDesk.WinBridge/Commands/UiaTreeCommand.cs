using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows.Automation;
using NexDesk.WinBridge.Cli;
using NexDesk.WinBridge.Interop;

namespace NexDesk.WinBridge.Commands
{
    internal static class UiaTreeCommand
    {
        private const int MaxNodes = 250;
        private const long TimeBudgetMilliseconds = 12_000;

        public static void Run(CommandLine commandLine)
        {
            commandLine.EnsureOnly("handle", "max-depth");

            int maxDepth = Math.Clamp(commandLine.OptionalInt("max-depth", 3), 0, 24);
            long handleValue = commandLine.OptionalHandle("handle", 0);
            if (handleValue < 0)
            {
                throw new UsageException("--handle must be a non-negative window handle.");
            }

            AutomationElement rootElement;
            if (handleValue != 0)
            {
                try
                {
                    rootElement = AutomationElement.FromHandle(new IntPtr(handleValue));
                }
                catch (Exception exception)
                {
                    throw new BridgeException(
                        $"UI Automation could not attach to window 0x{handleValue:X}: {exception.Message}",
                        "uia_attach_failed",
                        exception);
                }
            }
            else
            {
                IntPtr foreground = NativeMethods.GetForegroundWindow();
                if (foreground == IntPtr.Zero)
                {
                    throw new BridgeException(
                        "No foreground window is available. Pass --handle 0x... explicitly.",
                        "no_foreground_window");
                }

                try
                {
                    rootElement = AutomationElement.FromHandle(foreground);
                }
                catch (Exception exception)
                {
                    throw new BridgeException(
                        $"UI Automation could not attach to the foreground window: {exception.Message}",
                        "uia_attach_failed",
                        exception);
                }
            }

            var builder = new TreeBuilder(maxDepth);
            UiNodeDto root = builder.Build(rootElement, 0);

            if (builder.HitLimit)
            {
                ConsoleSetup.Log(
                    $"uia-tree truncated at {builder.NodeCount} nodes / {maxDepth} levels " +
                    "(safety limits: 250 nodes, 12 s).");
            }

            JsonOut.Write(new { root });
        }

        private sealed class TreeBuilder
        {
            private readonly int _maxDepth;
            private readonly Stopwatch _clock = Stopwatch.StartNew();
            private int _nodeCount;
            private bool _hitLimit;

            public TreeBuilder(int maxDepth)
            {
                _maxDepth = maxDepth;
            }

            public int NodeCount => _nodeCount;

            public bool HitLimit => _hitLimit;

            public UiNodeDto Build(AutomationElement element, int depth)
            {
                _nodeCount++;

                var node = new UiNodeDto
                {
                    Id = Safe(() => MakeId(element), $"node-{_nodeCount}"),
                    Name = Clamp(Safe(() => element.Current.Name, string.Empty), 300),
                    ControlType = Clamp(Safe(() => ReadControlType(element), string.Empty), 80),
                    AutomationId = Clamp(Safe(() => element.Current.AutomationId, string.Empty), 200),
                    ClassName = Clamp(Safe(() => element.Current.ClassName, string.Empty), 200),
                    IsEnabled = Safe(() => element.Current.IsEnabled, true)
                };

                Bounds bounds = Safe(() => ReadBounds(element), default);
                node.X = bounds.X;
                node.Y = bounds.Y;
                node.Width = bounds.Width;
                node.Height = bounds.Height;

                bool isPassword = Safe(() => element.Current.IsPassword, true);
                if (!isPassword)
                {
                    node.Value = Clamp(Safe(() => ReadValue(element), string.Empty), 1000);
                }

                if (depth >= _maxDepth)
                {
                    return node;
                }

                if (AtLimit())
                {
                    _hitLimit = true;
                    return node;
                }

                TreeWalker walker = TreeWalker.ControlViewWalker;
                AutomationElement? child;
                try
                {
                    child = walker.GetFirstChild(element);
                }
                catch
                {
                    return node;
                }

                while (child != null)
                {
                    if (AtLimit())
                    {
                        _hitLimit = true;
                        break;
                    }

                    try
                    {
                        node.Children.Add(Build(child, depth + 1));
                    }
                    catch
                    {
                        // A control can disappear while we walk it. Skip and continue.
                    }

                    try
                    {
                        child = walker.GetNextSibling(child);
                    }
                    catch
                    {
                        break;
                    }
                }

                return node;
            }

            private bool AtLimit()
            {
                return _nodeCount >= MaxNodes
                    || _clock.ElapsedMilliseconds >= TimeBudgetMilliseconds;
            }

            private string MakeId(AutomationElement element)
            {
                int[]? runtimeId = element.GetRuntimeId();
                if (runtimeId != null && runtimeId.Length > 0)
                {
                    return string.Join(".", runtimeId);
                }

                return $"node-{_nodeCount}";
            }

            private static string ReadControlType(AutomationElement element)
            {
                string programmaticName = element.Current.ControlType.ProgrammaticName;
                const string prefix = "ControlType.";
                if (programmaticName.StartsWith(prefix, StringComparison.Ordinal))
                {
                    programmaticName = programmaticName.Substring(prefix.Length);
                }

                return programmaticName;
            }

            private static Bounds ReadBounds(AutomationElement element)
            {
                System.Windows.Rect rect = element.Current.BoundingRectangle;
                if (rect.IsEmpty)
                {
                    return default;
                }

                return new Bounds(
                    ToPixel(rect.X),
                    ToPixel(rect.Y),
                    Math.Max(0, ToPixel(rect.Width)),
                    Math.Max(0, ToPixel(rect.Height)));
            }

            private static string ReadValue(AutomationElement element)
            {
                if (!element.TryGetCurrentPattern(ValuePattern.Pattern, out object? pattern)
                    || pattern is not ValuePattern valuePattern)
                {
                    return string.Empty;
                }

                return valuePattern.Current.Value ?? string.Empty;
            }

            private static T Safe<T>(Func<T> read, T fallback)
            {
                try
                {
                    return read();
                }
                catch
                {
                    return fallback;
                }
            }

            private static int ToPixel(double value)
            {
                if (double.IsNaN(value) || double.IsInfinity(value))
                {
                    return 0;
                }

                return (int)Math.Round(value);
            }

            private static string Clamp(string? value, int maxLength)
            {
                if (string.IsNullOrEmpty(value))
                {
                    return string.Empty;
                }

                if (value!.Length <= maxLength)
                {
                    return value;
                }

                int cut = maxLength;
                if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
                {
                    cut--;
                }

                return value.Substring(0, cut) + "…";
            }
        }

        private readonly struct Bounds
        {
            public Bounds(int x, int y, int width, int height)
            {
                X = x;
                Y = y;
                Width = width;
                Height = height;
            }

            public int X { get; }

            public int Y { get; }

            public int Width { get; }

            public int Height { get; }
        }

        private sealed class UiNodeDto
        {
            public string Id { get; set; } = string.Empty;

            public string Name { get; set; } = string.Empty;

            public string ControlType { get; set; } = string.Empty;

            public string AutomationId { get; set; } = string.Empty;

            public string ClassName { get; set; } = string.Empty;

            public int X { get; set; }

            public int Y { get; set; }

            public int Width { get; set; }

            public int Height { get; set; }

            public bool IsEnabled { get; set; }

            public string Value { get; set; } = string.Empty;

            public List<UiNodeDto> Children { get; set; } = new List<UiNodeDto>();
        }
    }
}
