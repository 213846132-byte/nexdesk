using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using NexDesk.WinBridge.Cli;

namespace NexDesk.WinBridge.Interop
{
    internal enum MouseButtonKind
    {
        Left,
        Right,
        Middle, X1, X2
    }

    /// <summary>
    /// SendInput based injection. Coordinates are physical virtual-desktop pixels and are
    /// normalized into the 0..65535 absolute space Windows expects.
    /// </summary>
    internal static class InputInjector
    {
        private const int WheelDelta = 120;

        // Virtual-key codes used here (not all of them; only what the CLI exposes).
        private const int VkTab = 0x09;
        private const int VkReturn = 0x0D;
        private const int VkShift = 0xA0;
        private const int VkControl = 0xA2;
        private const int VkMenu = 0xA4;
        private const int VkLWin = 0x5B;

        private static readonly HashSet<int> ExtendedKeys = new HashSet<int>
        {
            0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, // page/home/end/arrows
            0x2C, // print screen
            0x2D, // insert
            0x2E, // delete
            0x5C, // right windows
            0x6F, // numpad divide
            0x90, // num lock
            0xA3, // right control
            0xA5 // right alt
        };

        public static void Move(int x, int y)
        {
            Send(new[] { CreateAbsoluteMove(x, y) });
        }

        internal static void MoveRelative(int dx, int dy)
        {
            if (dx == 0 && dy == 0) return;
            Send(new[] { CreateRelative(dx, dy) });
        }

        internal static NativeMethods.Input CreateRelative(int dx, int dy)
        {
            return new NativeMethods.Input
            {
                type = NativeMethods.InputMouse,
                u = new NativeMethods.InputUnion
                {
                    mi = new NativeMethods.MouseInput { dx = dx, dy = dy, dwFlags = NativeMethods.MouseEventMove }
                }
            };
        }

        internal static void SetButton(MouseButtonKind button, bool down)
        {
            Send(new[] { CreateButton(button, down) });
        }

        internal static void SetScanCode(int scan, bool down)
        {
            var input = new NativeMethods.Input
            {
                type = NativeMethods.InputKeyboard,
                u = new NativeMethods.InputUnion
                {
                    ki = new NativeMethods.KeyboardInput
                    {
                        wScan = (ushort)(scan & 0xff),
                        dwFlags = 0x0008u // KEYEVENTF_SCANCODE
                            | ((scan & 0x100) != 0 ? NativeMethods.KeyEventExtendedKey : 0)
                            | (down ? 0 : NativeMethods.KeyEventKeyUp)
                    }
                }
            };
            Send(new[] { input });
        }

        public static void Click(int x, int y, MouseButtonKind button, bool doubleClick)
        {
            NativeMethods.Input move = CreateAbsoluteMove(x, y);
            NativeMethods.Input down = CreateButton(button, true);
            NativeMethods.Input up = CreateButton(button, false);

            Send(new[] { move, down, up });

            if (doubleClick)
            {
                // Two distinct down/up pairs within the system double-click time.
                Thread.Sleep(80);
                Send(new[] { down, up });
            }
        }

        /// <summary>dx/dy are wheel notches (positive dy scrolls up), not raw 120-unit deltas.</summary>
        public static void Scroll(int deltaX, int deltaY, int? x, int? y)
        {
            var inputs = new List<NativeMethods.Input>(3);

            if (x.HasValue && y.HasValue)
            {
                inputs.Add(CreateAbsoluteMove(x.Value, y.Value));
            }

            if (deltaY != 0)
            {
                inputs.Add(CreateWheel(deltaY, horizontal: false));
            }

            if (deltaX != 0)
            {
                inputs.Add(CreateWheel(deltaX, horizontal: true));
            }

            if (inputs.Count > 0)
            {
                Send(inputs.ToArray());
            }
        }

        /// <summary>
        /// KEYEVENTF_UNICODE injection. Newlines/tabs are translated into real VK_RETURN /
        /// VK_TAB presses because some controls ignore Unicode CR/LF events.
        /// </summary>
        public static void TypeText(string text, bool pressEnter)
        {
            var buffer = new List<NativeMethods.Input>(512);

            for (int i = 0; i < text.Length; i++)
            {
                char character = text[i];
                if (character == '\0')
                {
                    continue;
                }

                if (character == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        continue;
                    }

                    AddVirtualKey(buffer, VkReturn);
                }
                else if (character == '\n')
                {
                    AddVirtualKey(buffer, VkReturn);
                }
                else if (character == '\t')
                {
                    AddVirtualKey(buffer, VkTab);
                }
                else
                {
                    AddUnicode(buffer, character);
                }

                if (buffer.Count >= 400)
                {
                    Send(buffer.ToArray());
                    buffer.Clear();
                    Thread.Sleep(1);
                }
            }

            if (pressEnter)
            {
                AddVirtualKey(buffer, VkReturn);
            }

            if (buffer.Count > 0)
            {
                Send(buffer.ToArray());
            }
        }

        /// <summary>keys is e.g. "ctrl+shift+s" or "ctrl, shift, s".</summary>
        public static void Hotkey(string keys)
        {
            if (string.IsNullOrWhiteSpace(keys))
            {
                throw new UsageException("--keys must not be empty.");
            }

            string normalized = keys
                .Replace('，', ',')
                .Replace('＋', '+');

            string[] tokens = normalized.Split(
                new[] { ',', '+' },
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (tokens.Length == 0)
            {
                throw new UsageException(
                    "No keys were found in --keys. Use names like ctrl+shift+s (write 'plus' for the + key).");
            }

            var virtualKeys = new List<int>(tokens.Length);
            foreach (string token in tokens)
            {
                if (!TryMapKey(token, out int virtualKey))
                {
                    throw new UsageException(
                        $"Unknown key '{token}' in --keys. Try ctrl, shift, alt, win, a-z, 0-9, f1-f24, " +
                        "or names like enter, tab, space, esc, delete, home, left, pageup.");
                }

                virtualKeys.Add(virtualKey);
            }

            int mainKey = virtualKeys[virtualKeys.Count - 1];
            var held = new List<int>();
            for (int i = 0; i < virtualKeys.Count - 1; i++)
            {
                if (!held.Contains(virtualKeys[i]))
                {
                    held.Add(virtualKeys[i]);
                }
            }

            var inputs = new List<NativeMethods.Input>(held.Count * 2 + 2);
            foreach (int key in held)
            {
                inputs.Add(CreateKey(key, keyUp: false));
            }

            inputs.Add(CreateKey(mainKey, keyUp: false));
            inputs.Add(CreateKey(mainKey, keyUp: true));

            for (int i = held.Count - 1; i >= 0; i--)
            {
                inputs.Add(CreateKey(held[i], keyUp: true));
            }

            Send(inputs.ToArray());
        }

        private static void Send(NativeMethods.Input[] inputs)
        {
            uint sent = NativeMethods.SendInput(
                (uint)inputs.Length,
                inputs,
                Marshal.SizeOf<NativeMethods.Input>());

            if (sent != inputs.Length)
            {
                int error = Marshal.GetLastWin32Error();
                throw new BridgeException(
                    $"SendInput injected {sent} of {inputs.Length} events (Win32 error {error}). " +
                    "The target may be elevated, on the secure desktop, or input may be blocked.",
                    "input_failed");
            }
        }

        private static NativeMethods.Input CreateAbsoluteMove(int x, int y)
        {
            (int absoluteX, int absoluteY) = ToAbsolute(x, y);

            return new NativeMethods.Input
            {
                type = NativeMethods.InputMouse,
                u = new NativeMethods.InputUnion
                {
                    mi = new NativeMethods.MouseInput
                    {
                        dx = absoluteX,
                        dy = absoluteY,
                        mouseData = 0,
                        dwFlags = NativeMethods.MouseEventMove
                            | NativeMethods.MouseEventAbsolute
                            | NativeMethods.MouseEventVirtualDesk,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            };
        }

        internal static NativeMethods.Input CreateButton(MouseButtonKind button, bool down)
        {
            uint flag;
            switch (button)
            {
                case MouseButtonKind.X1:
                case MouseButtonKind.X2:
                    flag = down ? NativeMethods.MouseEventXDown : NativeMethods.MouseEventXUp;
                    break;
                case MouseButtonKind.Right:
                    flag = down ? NativeMethods.MouseEventRightDown : NativeMethods.MouseEventRightUp;
                    break;
                case MouseButtonKind.Middle:
                    flag = down ? NativeMethods.MouseEventMiddleDown : NativeMethods.MouseEventMiddleUp;
                    break;
                default:
                    flag = down ? NativeMethods.MouseEventLeftDown : NativeMethods.MouseEventLeftUp;
                    break;
            }

            return new NativeMethods.Input
            {
                type = NativeMethods.InputMouse,
                u = new NativeMethods.InputUnion
                {
                    mi = new NativeMethods.MouseInput
                    {
                        dx = 0,
                        dy = 0,
                        mouseData = button == MouseButtonKind.X1 ? 1u : button == MouseButtonKind.X2 ? 2u : 0u,
                        dwFlags = flag,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            };
        }

        private static NativeMethods.Input CreateWheel(int notches, bool horizontal)
        {
            long amount = (long)notches * WheelDelta;
            amount = Math.Clamp(amount, int.MinValue, int.MaxValue);

            return new NativeMethods.Input
            {
                type = NativeMethods.InputMouse,
                u = new NativeMethods.InputUnion
                {
                    mi = new NativeMethods.MouseInput
                    {
                        dx = 0,
                        dy = 0,
                        mouseData = unchecked((uint)(int)amount),
                        dwFlags = horizontal ? NativeMethods.MouseEventHWheel : NativeMethods.MouseEventWheel,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            };
        }

        private static void AddUnicode(List<NativeMethods.Input> buffer, char character)
        {
            buffer.Add(CreateUnicode(character, keyUp: false));
            buffer.Add(CreateUnicode(character, keyUp: true));
        }

        private static NativeMethods.Input CreateUnicode(char character, bool keyUp)
        {
            return new NativeMethods.Input
            {
                type = NativeMethods.InputKeyboard,
                u = new NativeMethods.InputUnion
                {
                    ki = new NativeMethods.KeyboardInput
                    {
                        wVk = 0,
                        wScan = character,
                        dwFlags = NativeMethods.KeyEventUnicode
                            | (keyUp ? NativeMethods.KeyEventKeyUp : 0),
                        time = 0,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            };
        }

        private static void AddVirtualKey(List<NativeMethods.Input> buffer, int virtualKey)
        {
            buffer.Add(CreateKey(virtualKey, keyUp: false));
            buffer.Add(CreateKey(virtualKey, keyUp: true));
        }

        private static NativeMethods.Input CreateKey(int virtualKey, bool keyUp)
        {
            uint flags = keyUp ? NativeMethods.KeyEventKeyUp : 0;
            if (ExtendedKeys.Contains(virtualKey))
            {
                flags |= NativeMethods.KeyEventExtendedKey;
            }

            return new NativeMethods.Input
            {
                type = NativeMethods.InputKeyboard,
                u = new NativeMethods.InputUnion
                {
                    ki = new NativeMethods.KeyboardInput
                    {
                        wVk = (ushort)virtualKey,
                        wScan = 0,
                        dwFlags = flags,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            };
        }

        private static (int X, int Y) ToAbsolute(int x, int y)
        {
            int left = NativeMethods.GetSystemMetrics(NativeMethods.SmXVirtualScreen);
            int top = NativeMethods.GetSystemMetrics(NativeMethods.SmYVirtualScreen);
            int width = NativeMethods.GetSystemMetrics(NativeMethods.SmCxVirtualScreen);
            int height = NativeMethods.GetSystemMetrics(NativeMethods.SmCyVirtualScreen);

            if (width <= 1 || height <= 1)
            {
                throw new BridgeException(
                    "The virtual desktop has no usable dimensions.",
                    "input_failed");
            }

            long normalizedX = (long)Math.Round((x - left) * 65535.0 / (width - 1));
            long normalizedY = (long)Math.Round((y - top) * 65535.0 / (height - 1));

            return (
                (int)Math.Clamp(normalizedX, 0, 65535),
                (int)Math.Clamp(normalizedY, 0, 65535));
        }

        private static bool TryMapKey(string token, out int virtualKey)
        {
            string key = token.Trim().ToLowerInvariant();
            virtualKey = 0;

            if (key.Length == 1)
            {
                char character = key[0];
                if (character >= 'a' && character <= 'z')
                {
                    virtualKey = 'A' + (character - 'a');
                    return true;
                }

                if (character >= '0' && character <= '9')
                {
                    virtualKey = '0' + (character - '0');
                    return true;
                }

                switch (character)
                {
                    case '`': virtualKey = 0xC0; return true;
                    case '-': virtualKey = 0xBD; return true;
                    case '=': virtualKey = 0xBB; return true;
                    case '[': virtualKey = 0xDB; return true;
                    case ']': virtualKey = 0xDD; return true;
                    case '\\': virtualKey = 0xDC; return true;
                    case ';': virtualKey = 0xBA; return true;
                    case '\'': virtualKey = 0xDE; return true;
                    case ',': virtualKey = 0xBC; return true;
                    case '.': virtualKey = 0xBE; return true;
                    case '/': virtualKey = 0xBF; return true;
                }
            }

            if (key.Length >= 2 && key.Length <= 3 && key[0] == 'f')
            {
                if (int.TryParse(key.Substring(1), out int functionNumber)
                    && functionNumber >= 1
                    && functionNumber <= 24)
                {
                    virtualKey = 0x70 + functionNumber - 1;
                    return true;
                }
            }

            switch (key)
            {
                case "ctrl":
                case "control":
                case "lctrl":
                case "leftctrl":
                    virtualKey = VkControl;
                    return true;
                case "rctrl":
                case "rightctrl":
                    virtualKey = 0xA3;
                    return true;
                case "shift":
                case "lshift":
                case "leftshift":
                    virtualKey = VkShift;
                    return true;
                case "rshift":
                case "rightshift":
                    virtualKey = 0xA1;
                    return true;
                case "alt":
                case "lalt":
                case "leftalt":
                case "menu":
                    virtualKey = VkMenu;
                    return true;
                case "ralt":
                case "rightalt":
                    virtualKey = 0xA5;
                    return true;
                case "win":
                case "windows":
                case "meta":
                case "cmd":
                case "lwin":
                case "leftwin":
                    virtualKey = VkLWin;
                    return true;
                case "rwin":
                case "rightwin":
                    virtualKey = 0x5C;
                    return true;
                case "enter":
                case "return":
                    virtualKey = VkReturn;
                    return true;
                case "tab":
                    virtualKey = VkTab;
                    return true;
                case "space":
                case "spacebar":
                    virtualKey = 0x20;
                    return true;
                case "backspace":
                case "back":
                    virtualKey = 0x08;
                    return true;
                case "esc":
                case "escape":
                    virtualKey = 0x1B;
                    return true;
                case "delete":
                case "del":
                    virtualKey = 0x2E;
                    return true;
                case "insert":
                case "ins":
                    virtualKey = 0x2D;
                    return true;
                case "home":
                    virtualKey = 0x24;
                    return true;
                case "end":
                    virtualKey = 0x23;
                    return true;
                case "pageup":
                case "pgup":
                case "prior":
                    virtualKey = 0x21;
                    return true;
                case "pagedown":
                case "pgdn":
                case "next":
                    virtualKey = 0x22;
                    return true;
                case "up":
                case "arrowup":
                    virtualKey = 0x26;
                    return true;
                case "down":
                case "arrowdown":
                    virtualKey = 0x28;
                    return true;
                case "left":
                case "arrowleft":
                    virtualKey = 0x25;
                    return true;
                case "right":
                case "arrowright":
                    virtualKey = 0x27;
                    return true;
                case "printscreen":
                case "prtsc":
                case "print":
                    virtualKey = 0x2C;
                    return true;
                case "pause":
                    virtualKey = 0x13;
                    return true;
                case "capslock":
                    virtualKey = 0x14;
                    return true;
                case "numlock":
                    virtualKey = 0x90;
                    return true;
                case "scrolllock":
                    virtualKey = 0x91;
                    return true;
                case "apps":
                    virtualKey = 0x5D;
                    return true;
                case "minus":
                    virtualKey = 0xBD;
                    return true;
                case "equal":
                case "equals":
                    virtualKey = 0xBB;
                    return true;
                case "plus":
                    virtualKey = 0xBB;
                    return true;
                case "comma":
                    virtualKey = 0xBC;
                    return true;
                case "period":
                case "dot":
                    virtualKey = 0xBE;
                    return true;
                case "slash":
                    virtualKey = 0xBF;
                    return true;
                case "backslash":
                    virtualKey = 0xDC;
                    return true;
                case "semicolon":
                    virtualKey = 0xBA;
                    return true;
                case "quote":
                case "apostrophe":
                    virtualKey = 0xDE;
                    return true;
                case "backtick":
                case "grave":
                    virtualKey = 0xC0;
                    return true;
                case "bracketleft":
                    virtualKey = 0xDB;
                    return true;
                case "bracketright":
                    virtualKey = 0xDD;
                    return true;
            }

            return false;
        }
    }
}
