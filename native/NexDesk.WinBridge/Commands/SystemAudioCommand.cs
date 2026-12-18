using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using NexDesk.WinBridge.Cli;
using NexDesk.WinBridge.Interop;
using NexDesk.WinBridge.Ui;
using Timer = System.Windows.Forms.Timer;

namespace NexDesk.WinBridge.Commands
{
    internal static class SystemAudioCommand
    {
        private const int ApprovalMilliseconds = 20_000;
        private const int ShareMilliseconds = 5 * 60_000;

        public static void Run(CommandLine commandLine)
        {
            commandLine.EnsureOnly("controller", "probe", "mode", "rate");
            bool owned = commandLine.OptionalString("mode") == "owned";
            int rate = commandLine.OptionalInt("rate", 24000);
            if (rate != 24000 && rate != 48000) throw new UsageException("Invalid audio rate.");
            bool available = Environment.UserInteractive && Console.IsInputRedirected;
            if (commandLine.OptionalBool("probe", false))
            {
                JsonOut.Write(new { available });
                return;
            }
            if (!available) throw new BridgeException("需要在被控端的交互式 Windows 桌面确认。", "audio_unavailable");

            string controller = TextSanitizer.SingleLine(commandLine.RequireString("controller"), 60, "远程控制端");
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);

            using var cancel = new CancellationTokenSource();
            using var form = new AudioShareForm(controller, owned);
            using var timer = new Timer { Interval = ApprovalMilliseconds };
            Thread? capture = null;
            string reason = "denied";

            void End(string why)
            {
                reason = why;
                cancel.Cancel();
                form.Close();
            }

            void Post(Action action)
            {
                try { form.BeginInvoke(action); }
                catch (InvalidOperationException) { /* The window already closed. */ }
            }

            timer.Tick += (_, _) => End("expired");
            void StartCapture()
            {
                if (capture != null || cancel.IsCancellationRequested) return;
                reason = "stopped";
                timer.Stop();
                if (!owned)
                {
                    timer.Interval = ShareMilliseconds;
                    timer.Start();
                    form.ShowSharing();
                }
                capture = new Thread(() =>
                {
                    try
                    {
                        LoopbackAudio.Capture(cancel.Token,
                            () => JsonOut.Write(new { @event = "ready" }),
                            pcm => JsonOut.Write(new { @event = "pcm", data = Convert.ToBase64String(pcm) }), rate);
                    }
                    catch (Exception error) when (!cancel.IsCancellationRequested)
                    {
                        ConsoleSetup.Log("audio-loopback: " + error.Message);
                        Post(() => End("unavailable"));
                    }
                    catch (Exception) when (cancel.IsCancellationRequested)
                    {
                        // Closing the controller pipe can interrupt a write.
                    }
                }) { IsBackground = true, Name = "NexDesk.WasapiLoopback" };
                capture.SetApartmentState(ApartmentState.STA);
                capture.Start();
            }
            if (owned)
            {
                // Keep the hidden message window for lock/disconnect notifications.
                form.ShowInTaskbar = false;
                form.Opacity = 0;
                form.TopMost = false;
            }
            else form.Approved += (_, _) => StartCapture();
            form.FormClosing += (_, _) => cancel.Cancel();
            form.Shown += (_, _) =>
            {
                if (!form.WatchWindowsSession())
                {
                    End("unavailable");
                    return;
                }
                if (owned) { form.Hide(); StartCapture(); }
                else timer.Start();
                new Thread(() =>
                {
                    try { Console.In.ReadLine(); }
                    catch (IOException) { /* A broken pipe also ends the lease. */ }
                    finally { Post(() => End("stopped")); }
                }) { IsBackground = true, Name = "NexDesk.AudioLeasePipe" }.Start();
            };

            Application.Run(form);
            cancel.Cancel();
            // A blocked stdout must never keep the Windows capture process alive.
            if (capture?.Join(500) != false) JsonOut.Write(new { @event = "ended", reason });
        }

        private sealed class AudioShareForm : Form
        {
            private readonly Label description;
            private readonly LocalApprovalButton grant;
            private readonly Button stop;
            private readonly string controller;
            private bool watching;

            private readonly bool background;
            protected override bool ShowWithoutActivation => background;

            public AudioShareForm(string controller, bool background)
            {
                this.background = background;
                this.controller = controller;
                Text = "NexDesk · 系统声音共享";
                Font = new Font("Microsoft YaHei UI", 10);
                ClientSize = new Size(440, 148);
                AutoScaleMode = AutoScaleMode.Dpi;
                FormBorderStyle = FormBorderStyle.FixedDialog;
                MaximizeBox = false;
                MinimizeBox = false;
                TopMost = true;
                StartPosition = FormStartPosition.CenterScreen;
                description = new Label
                {
                    Bounds = new Rectangle(16, 13, 408, 85),
                    Text = $"「{controller}」请求听取此电脑默认扬声器正在播放的声音。\r\n仅共享本次远控会话，最多 5 分钟。使用本机鼠标点击允许，也可聚焦允许按钮后按空格。",
                };
                grant = new LocalApprovalButton { Text = "允许共享", Bounds = new Rectangle(164, 104, 122, 32) };
                grant.ApprovedLocally += (_, _) => Approved?.Invoke(this, EventArgs.Empty);
                stop = new Button { Text = "拒绝", Bounds = new Rectangle(302, 104, 122, 32) };
                stop.Click += (_, _) => Close();
                Controls.AddRange(new Control[] { description, grant, stop });
                CancelButton = stop;
                ActiveControl = stop;
            }

            public event EventHandler? Approved;

            public bool WatchWindowsSession() => watching = WTSRegisterSessionNotification(Handle, 0);

            public void ShowSharing()
            {
                Text = "NexDesk · 正在共享系统声音";
                description.Text = $"系统声音正在共享给「{controller}」。\r\n此窗口关闭后立即停止，5 分钟后自动停止。";
                grant.Visible = false;
                stop.Text = "停止共享";
                ActiveControl = stop;
                Rectangle workArea = Screen.FromControl(this).WorkingArea;
                Location = new Point(Math.Max(workArea.Left, workArea.Right - Width - 12), workArea.Top + 12);
            }

            protected override void WndProc(ref Message message)
            {
                const int WindowsSessionChange = 0x02B1;
                if (message.Msg == WindowsSessionChange && message.WParam.ToInt32() is 2 or 4 or 6 or 7)
                {
                    Close(); // Console/RDP disconnect, logoff or lock.
                    return;
                }
                base.WndProc(ref message);
            }

            protected override void OnFormClosing(FormClosingEventArgs e)
            {
                if (watching) WTSUnRegisterSessionNotification(Handle);
                watching = false;
                base.OnFormClosing(e);
            }
        }

        private sealed class LocalApprovalButton : Button
        {
            private bool localMouseDown;
            private bool localKeyDown;
            public event EventHandler? ApprovedLocally;

            protected override void OnMouseDown(MouseEventArgs e)
            {
                localMouseDown = e.Button == MouseButtons.Left && HardwareInput(MouseDevice);
                base.OnMouseDown(e);
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                bool approved = localMouseDown && e.Button == MouseButtons.Left &&
                    ClientRectangle.Contains(e.Location) && HardwareInput(MouseDevice);
                localMouseDown = false;
                base.OnMouseUp(e);
                if (approved) ApprovedLocally?.Invoke(this, EventArgs.Empty);
            }

            protected override void OnKeyDown(KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Space) localKeyDown = HardwareInput(KeyboardDevice);
                base.OnKeyDown(e);
            }

            protected override void OnKeyUp(KeyEventArgs e)
            {
                bool approved = e.KeyCode == Keys.Space && localKeyDown && HardwareInput(KeyboardDevice);
                localKeyDown = false;
                base.OnKeyUp(e);
                if (approved) ApprovedLocally?.Invoke(this, EventArgs.Empty);
            }

            protected override void OnLostFocus(EventArgs e)
            {
                localMouseDown = false;
                localKeyDown = false;
                base.OnLostFocus(e);
            }
        }

        private const int KeyboardDevice = 1;
        private const int MouseDevice = 2;
        private const int HardwareOrigin = 1;

        // SendInput does not qualify for host consent. Neither does Button.Click,
        // including automation that invokes the button directly.
        private static bool HardwareInput(int device) =>
            GetCurrentInputMessageSource(out InputSource source) &&
            source.Device == device && source.Origin == HardwareOrigin;

        [StructLayout(LayoutKind.Sequential)]
        private struct InputSource
        {
            public int Device;
            public int Origin;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCurrentInputMessageSource(out InputSource source);

        [DllImport("wtsapi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WTSRegisterSessionNotification(IntPtr window, uint flags);

        [DllImport("wtsapi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WTSUnRegisterSessionNotification(IntPtr window);
    }
}
