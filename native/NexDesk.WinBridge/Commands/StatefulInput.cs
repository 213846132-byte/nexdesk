using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using NexDesk.WinBridge.Cli;
using NexDesk.WinBridge.Interop;

namespace NexDesk.WinBridge.Commands
{
    // A lost controller must never leave modifiers or mouse buttons pressed.
    // Run the expiry check independently of the STA command loop (including screen capture).
    internal sealed class StatefulInput : IDisposable
    {
        private static readonly object Gate = new();
        private static readonly List<int> Keys = new();
        private static readonly List<MouseButtonKind> Buttons = new();
        private static string? owner;
        private static long expiresAt;
        private readonly Timer watchdog = new(_ => Expire(), null, 500, 500);

        public static StatefulInput Start() => new();

        public static void Apply(string? session, string? json)
        {
            if (string.IsNullOrEmpty(session) || string.IsNullOrEmpty(json) || json.Length > 32768)
                throw new UsageException("Invalid input-state request.");
            using var document = JsonDocument.Parse(json);
            var events = document.RootElement;
            if (events.ValueKind != JsonValueKind.Array || events.GetArrayLength() is < 1 or > 128)
                throw new UsageException("Invalid input batch length.");
            lock (Gate)
            {
                foreach (var item in events.EnumerateArray())
                {
                    string? kind = item.GetProperty("kind").GetString();
                    if (kind == "probe") continue;
                    if (kind == "release")
                    {
                        if (owner == session) Release();
                        continue;
                    }
                    if (owner != null && owner != session)
                        throw new BridgeException("Another controller holds an input.", "input_busy");
                    expiresAt = Environment.TickCount64 + 6500;
                    if (kind == "keepalive") continue;
                    try
                    {
                        ApplyEvent(item, kind);
                        owner = Keys.Count + Buttons.Count == 0 ? null : session;
                    }
                    catch
                    {
                        // A later invalid/rejected event must not strand an earlier press.
                        owner = session;
                        Release();
                        throw;
                    }
                }
            }
        }

        private static void ApplyEvent(JsonElement item, string? kind)
        {
            if (kind == "move_rel")
            {
                int dx = item.GetProperty("dx").GetInt32();
                int dy = item.GetProperty("dy").GetInt32();
                if (dx is < -4096 or > 4096 || dy is < -4096 or > 4096)
                    throw new UsageException("Invalid relative motion.");
                InputInjector.MoveRelative(dx, dy);
                return;
            }
            if (kind == "move")
            {
                InputInjector.Move(item.GetProperty("x").GetInt32(), item.GetProperty("y").GetInt32());
                return;
            }
            if (kind == "button")
            {
                var button = item.GetProperty("button").GetString() switch
                {
                    "left" => MouseButtonKind.Left,
                    "right" => MouseButtonKind.Right,
                    "middle" => MouseButtonKind.Middle,
                    "x1" => MouseButtonKind.X1,
                    "x2" => MouseButtonKind.X2,
                    _ => throw new UsageException("Unknown mouse button.")
                };
                bool down = item.GetProperty("down").GetBoolean();
                if (item.TryGetProperty("x", out var x) != item.TryGetProperty("y", out var y))
                    throw new UsageException("Both coordinates are required.");
                if (x.ValueKind != JsonValueKind.Undefined) InputInjector.Move(x.GetInt32(), y.GetInt32());
                if (Buttons.Contains(button) == down) return;
                InputInjector.SetButton(button, down);
                if (down) Buttons.Add(button); else Buttons.Remove(button);
                return;
            }
            if (kind != "key") throw new UsageException("Unknown input event.");
            int scan = item.GetProperty("scan").GetInt32();
            if (scan is < 1 or > 0x17f || (scan & 0xff) is 0 or > 0x7f)
                throw new UsageException("Invalid scan code.");
            bool pressed = item.GetProperty("down").GetBoolean();
            bool held = Keys.Contains(scan);
            if (held == pressed && !(held && item.TryGetProperty("repeat", out var repeat) && repeat.GetBoolean()))
                return;
            InputInjector.SetScanCode(scan, pressed);
            if (!pressed) Keys.Remove(scan);
            else if (!held) Keys.Add(scan);
        }

        private static void Release()
        {
            // Try all releases even if Windows temporarily rejects one (e.g. secure desktop).
            foreach (var button in Buttons.ToArray())
            {
                try { InputInjector.SetButton(button, false); Buttons.Remove(button); }
                catch (BridgeException) { }
            }
            foreach (var scan in Enumerable.Reverse(Keys.ToArray()))
            {
                try { InputInjector.SetScanCode(scan, false); Keys.Remove(scan); }
                catch (BridgeException) { }
            }
            expiresAt = 0;
            if (Keys.Count + Buttons.Count == 0) owner = null;
        }

        private static void Expire()
        {
            lock (Gate)
                if (owner != null && Environment.TickCount64 >= expiresAt) Release();
        }

        public void Dispose()
        {
            watchdog.Dispose();
            lock (Gate) Release();
        }
    }
}
