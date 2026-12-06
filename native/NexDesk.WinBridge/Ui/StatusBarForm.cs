using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using NexDesk.WinBridge.Cli;
using NexDesk.WinBridge.Interop;

namespace NexDesk.WinBridge.Ui
{
    /// <summary>
    /// Slim, top-most, never-focus-stealing status capsule. The red button raises
    /// <see cref="DisconnectRequested"/> and the command writes the revoke event and exits.
    /// </summary>
    internal sealed class StatusBarForm : Form
    {
        private const string DefaultActivity = "等待操作...";
        private const int DesignWidth = 560;
        private const int DesignHeight = 36;

        private readonly string _controller;
        private readonly ModernButton _disconnectButton;
        private readonly Timer _breathingTimer;

        private string _activity = DefaultActivity;
        private bool _hasActivity;
        private double _phase;

        public StatusBarForm(string controller)
        {
            _controller = controller;

            Text = "NexDesk 协助中";
            AccessibleName = "NexDesk 协助状态条";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            ShowInTaskbar = false;
            ShowIcon = false;
            MinimizeBox = false;
            MaximizeBox = false;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Theme.BarBg;
            Font = Theme.BodySmall;
            ClientSize = new Size(DesignWidth, DesignHeight);

            SetStyle(
                ControlStyles.OptimizedDoubleBuffer
                    | ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.ResizeRedraw,
                true);

            _disconnectButton = new ModernButton
            {
                Text = "立即断开",
                Font = Theme.SmallButton,
                FillColor = Theme.RedStrong,
                HoverColor = Theme.Red,
                PressedColor = Theme.RedPressed,
                TextColor = Color.White,
                CornerRadius = 12,
                TabStop = false
            };
            _disconnectButton.Click += (_, __) =>
                DisconnectRequested?.Invoke(this, EventArgs.Empty);
            Controls.Add(_disconnectButton);

            _breathingTimer = new Timer { Interval = 50 };
            _breathingTimer.Tick += (_, __) =>
            {
                _phase += 0.09;
                if (_phase > Math.PI * 2)
                {
                    _phase -= Math.PI * 2;
                }

                Invalidate(new Rectangle(0, 0, Px(34), Height));
            };
        }

        public event EventHandler? DisconnectRequested;

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.ExStyle |= NativeMethods.WsExNoActivate | NativeMethods.WsExToolWindow;
                parameters.ClassStyle |= NativeMethods.CsDropShadow;
                return parameters;
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);

            ClientSize = new Size(Px(DesignWidth), Px(DesignHeight));

            _disconnectButton.CornerRadius = Px(12);
            _disconnectButton.Bounds = new Rectangle(
                Width - Px(104),
                (Height - Px(24)) / 2,
                Px(92),
                Px(24));

            UpdateWindowRegion();
            PlaceAtTopCenter();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _breathingTimer.Start();

            NativeMethods.SetWindowPos(
                Handle,
                NativeMethods.HwndTopMost,
                0,
                0,
                0,
                0,
                NativeMethods.SwpNoMove
                    | NativeMethods.SwpNoSize
                    | NativeMethods.SwpNoActivate
                    | NativeMethods.SwpShowWindow);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);

            Graphics graphics = e.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;

            int S(double value) => (int)Math.Round(value * DeviceDpi / 96.0);

            using (var background = new SolidBrush(Theme.BarBg))
            {
                graphics.FillRectangle(background, ClientRectangle);
            }

            float radius = Height / 2f;
            Draw.StrokeRounded(
                graphics,
                new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f),
                radius,
                Theme.Border,
                1f);

            using (var topHighlight = new Pen(Color.FromArgb(28, 255, 255, 255), 1f))
            {
                graphics.DrawLine(
                    topHighlight,
                    S(16),
                    1.5f,
                    Width - S(16),
                    1.5f);
            }

            // Breathing status dot.
            float pulse = (float)(0.5 + 0.5 * Math.Sin(_phase));
            float centerX = S(17);
            float centerY = Height / 2f;

            float glowRadius = S(8);
            using (var glow = new SolidBrush(Theme.WithAlpha(Theme.Cyan, (int)(14 + 34 * pulse))))
            {
                graphics.FillEllipse(
                    glow,
                    centerX - glowRadius,
                    centerY - glowRadius,
                    glowRadius * 2,
                    glowRadius * 2);
            }

            float haloRadius = S(5.5f);
            using (var halo = new SolidBrush(Theme.WithAlpha(Theme.Cyan, (int)(28 + 52 * pulse))))
            {
                graphics.FillEllipse(
                    halo,
                    centerX - haloRadius,
                    centerY - haloRadius,
                    haloRadius * 2,
                    haloRadius * 2);
            }

            float dotRadius = S(3.4f);
            using (var dot = new SolidBrush(Theme.Cyan))
            {
                graphics.FillEllipse(
                    dot,
                    centerX - dotRadius,
                    centerY - dotRadius,
                    dotRadius * 2,
                    dotRadius * 2);
            }

            float coreRadius = S(1.3f);
            using (var core = new SolidBrush(Color.FromArgb(235, 240, 253, 255)))
            {
                graphics.FillEllipse(
                    core,
                    centerX - coreRadius,
                    centerY - coreRadius,
                    coreRadius * 2,
                    coreRadius * 2);
            }

            const TextFormatFlags titleFlags = TextFormatFlags.Left
                | TextFormatFlags.VerticalCenter
                | TextFormatFlags.SingleLine
                | TextFormatFlags.EndEllipsis
                | TextFormatFlags.NoPrefix;

            int x = S(30);
            void DrawTitleSegment(string text, Font font, Color color, int maxWidth)
            {
                int width = Math.Min(maxWidth, Draw.MeasureText(graphics, text, font) + S(1));
                if (width <= 0)
                {
                    return;
                }

                TextRenderer.DrawText(
                    graphics,
                    text,
                    font,
                    new Rectangle(x, 0, width, Height),
                    color,
                    titleFlags);

                x += width;
            }

            DrawTitleSegment("NexDesk", Theme.Brand, ColorTranslator.FromHtml("#EAF6FF"), S(70));
            DrawTitleSegment(" 协助中", Theme.StatusText, Theme.Cyan, S(70));
            DrawTitleSegment(
                " · " + _controller,
                Theme.StatusText,
                ColorTranslator.FromHtml("#A9B8CC"),
                Math.Max(0, S(250) - x));

            int dividerX = Width - S(114);
            using (var divider = new Pen(Theme.BorderSoft, 1f))
            {
                graphics.DrawLine(divider, dividerX, S(10), dividerX, Height - S(10));
            }

            int activityLeft = S(254);
            int activityRight = Width - S(118);
            if (activityRight > activityLeft)
            {
                TextRenderer.DrawText(
                    graphics,
                    _activity,
                    Theme.BodySmall,
                    new Rectangle(
                        activityLeft,
                        0,
                        activityRight - activityLeft,
                        Height),
                    _hasActivity ? ColorTranslator.FromHtml("#C8D7EA") : Theme.TextFaint,
                    TextFormatFlags.Right
                        | TextFormatFlags.VerticalCenter
                        | TextFormatFlags.SingleLine
                        | TextFormatFlags.EndEllipsis
                        | TextFormatFlags.NoPrefix);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _breathingTimer.Stop();
                _breathingTimer.Dispose();
            }

            base.Dispose(disposing);
        }

        public void UpdateActivityFromAnyThread(string text)
        {
            if (IsDisposed)
            {
                return;
            }

            try
            {
                if (InvokeRequired)
                {
                    BeginInvoke(new Action<string>(UpdateActivity), text);
                }
                else
                {
                    UpdateActivity(text);
                }
            }
            catch (InvalidOperationException)
            {
                // The bar is closing or already disposed.
            }
        }

        public void RequestCloseFromAnyThread()
        {
            if (IsDisposed)
            {
                return;
            }

            try
            {
                if (InvokeRequired)
                {
                    BeginInvoke(new Action(Close));
                }
                else
                {
                    Close();
                }
            }
            catch (InvalidOperationException)
            {
                // Already closing or disposed.
            }
        }

        private void UpdateActivity(string? text)
        {
            if (IsDisposed)
            {
                return;
            }

            string sanitized = TextSanitizer.SingleLine(text, 86, DefaultActivity);

            _activity = sanitized;
            _hasActivity = !string.Equals(sanitized, DefaultActivity, StringComparison.Ordinal);
            Invalidate();
        }

        private void PlaceAtTopCenter()
        {
            Screen? primary = Screen.PrimaryScreen;
            if (primary == null)
            {
                return;
            }

            Rectangle area = primary.WorkingArea;
            Location = new Point(
                area.Left + (area.Width - Width) / 2,
                area.Top + Px(6));
        }

        private void UpdateWindowRegion()
        {
            if (Width <= 0 || Height <= 0)
            {
                return;
            }

            Region? previous = Region;
            Region = Draw.CreateRoundedRegion(new Size(Width, Height), Height / 2f);
            previous?.Dispose();
        }

        private int Px(double value)
        {
            return (int)Math.Round(value * DeviceDpi / 96.0);
        }
    }
}
