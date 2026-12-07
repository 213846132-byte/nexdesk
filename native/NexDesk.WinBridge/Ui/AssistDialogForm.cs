using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;
using NexDesk.WinBridge.Interop;

namespace NexDesk.WinBridge.Ui
{
    internal sealed class AssistDialogResult
    {
        public AssistDialogResult(bool approved, string[] grantedScopes, string reason, bool trustController = false)
        {
            Approved = approved;
            GrantedScopes = grantedScopes;
            Reason = reason;
            TrustController = trustController;
        }

        public bool Approved { get; }

        public string[] GrantedScopes { get; }

        public string Reason { get; }
        public bool TrustController { get; }
    }

    /// <summary>
    /// Native, top-most, dark consent sheet. Starts from the controller's requested scopes;
    /// the user can only remove permissions, never silently add new ones.
    /// </summary>
    internal sealed class AssistDialogForm : Form
    {
        private const int DesignWidth = 560;
        private const int DesignHeight = 642;

        private readonly string _controller;
        private readonly int _requestedCount;
        private readonly int _timeoutSeconds;
        private readonly List<ScopeRow> _rows = new List<ScopeRow>();
        private readonly CheckBox _trustController;
        private readonly ModernButton _approveButton;
        private readonly ModernButton _denyButton;
        private readonly ModernButton _closeButton;
        private readonly Timer _timer;
        private readonly Stopwatch _clock = new Stopwatch();

        private bool _decided;
        private int _remainingSeconds;

        public AssistDialogForm(string controller, IReadOnlyList<string> requestedScopes, int timeoutSeconds)
        {
            _controller = controller;
            _timeoutSeconds = timeoutSeconds;
            _remainingSeconds = timeoutSeconds;
            _requestedCount = requestedScopes.Count;

            var requested = new HashSet<string>(requestedScopes, StringComparer.OrdinalIgnoreCase);

            Text = "NexDesk 远程协助授权请求";
            AccessibleName = "NexDesk 远程协助授权请求";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            ShowInTaskbar = true;
            ShowIcon = false;
            MinimizeBox = false;
            MaximizeBox = false;
            KeyPreview = true;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Theme.WindowBg;
            Font = Theme.Body;
            ClientSize = new Size(DesignWidth, DesignHeight);

            SetStyle(
                ControlStyles.OptimizedDoubleBuffer
                    | ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.ResizeRedraw,
                true);

            for (int i = 0; i < PermissionScopes.All.Length; i++)
            {
                ScopeDefinition definition = PermissionScopes.All[i];
                var row = new ScopeRow(definition, requested.Contains(definition.Id))
                {
                    TabIndex = i
                };
                row.CheckedChanged += (_, __) => InvalidateFooter();
                _rows.Add(row);
                Controls.Add(row);
            }

            _trustController = new CheckBox
            {
                Text = "将此次连接固定为长期信任（后续该主控端免发码直连，随时可撤销）",
                Checked = false,
                BackColor = Theme.PanelHover,
                ForeColor = Theme.Text,
                Font = Theme.BodySmall,
                FlatStyle = FlatStyle.Flat,
                TextAlign = ContentAlignment.MiddleLeft,
                TabIndex = 5,
                UseVisualStyleBackColor = false
            };
            _trustController.FlatAppearance.BorderColor = Theme.Border;
            _trustController.FlatAppearance.CheckedBackColor = Theme.Cyan;
            Controls.Add(_trustController);

            _approveButton = new ModernButton
            {
                Text = "同意协助",
                Font = Theme.Button,
                FillColor = Theme.Green,
                HoverColor = Theme.GreenHover,
                PressedColor = Theme.GreenPressed,
                TextColor = Color.White,
                CornerRadius = 10,
                TabIndex = 7
            };
            _approveButton.Click += (_, __) => Approve();

            _denyButton = new ModernButton
            {
                Text = "拒绝",
                Font = Theme.Button,
                FillColor = ColorTranslator.FromHtml("#1B2431"),
                HoverColor = ColorTranslator.FromHtml("#222D3D"),
                PressedColor = ColorTranslator.FromHtml("#151C26"),
                BorderColor = ColorTranslator.FromHtml("#452B33"),
                BorderWidth = 1f,
                TextColor = ColorTranslator.FromHtml("#FCA5A5"),
                CornerRadius = 10,
                TabIndex = 6
            };
            _denyButton.Click += (_, __) => Deny();

            _closeButton = new ModernButton
            {
                Text = "✕",
                Font = Theme.CloseGlyph,
                FillColor = Theme.WindowBg,
                HoverColor = Theme.PanelHover,
                PressedColor = Theme.Border,
                TextColor = Theme.TextMuted,
                CornerRadius = 8,
                TabStop = false
            };
            _closeButton.Click += (_, __) => CloseWithReason("window_closed");

            Controls.Add(_approveButton);
            Controls.Add(_denyButton);
            Controls.Add(_closeButton);

            CancelButton = _denyButton;

            _timer = new Timer { Interval = 250 };
            _timer.Tick += OnTimerTick;

            Result = new AssistDialogResult(false, Array.Empty<string>(), "window_closed");
        }

        public AssistDialogResult Result { get; private set; }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.ClassStyle |= NativeMethods.CsDropShadow;
                return parameters;
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);

            ClientSize = new Size(Px(DesignWidth), Px(DesignHeight));

            int rowX = Px(24);
            int rowWidth = Px(512);
            int rowHeight = Px(50);
            int gap = Px(6);
            int y = Px(204);

            foreach (ScopeRow row in _rows)
            {
                row.Bounds = new Rectangle(rowX, y, rowWidth, rowHeight);
                y += rowHeight + gap;
            }

            _closeButton.CornerRadius = Px(8);
            _closeButton.Bounds = new Rectangle(Px(504), Px(20), Px(32), Px(32));

            _trustController.Bounds = new Rectangle(Px(24), Px(514), Px(512), Px(34));
            _trustController.Padding = new Padding(Px(10), 0, Px(8), 0);

            _denyButton.CornerRadius = Px(10);
            _denyButton.Bounds = new Rectangle(Px(272), Px(568), Px(104), Px(42));

            _approveButton.CornerRadius = Px(10);
            _approveButton.Bounds = new Rectangle(Px(388), Px(568), Px(148), Px(42));

            UpdateWindowRegion();
            CenterOnPrimaryScreen();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _clock.Start();
            _timer.Start();
            Activate();
            BringToFront();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_decided)
            {
                _decided = true;
                _timer.Stop();
                Result = new AssistDialogResult(false, Array.Empty<string>(), "window_closed");
            }

            base.OnFormClosing(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                Deny();
                e.Handled = true;
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                NativeMethods.ReleaseCapture();
                NativeMethods.SendMessage(
                    Handle,
                    NativeMethods.WmNcLButtonDown,
                    new IntPtr(NativeMethods.HtCaption),
                    IntPtr.Zero);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);

            Graphics graphics = e.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;

            int S(double value) => (int)Math.Round(value * DeviceDpi / 96.0);

            using (var background = new SolidBrush(Theme.WindowBg))
            {
                graphics.FillRectangle(background, ClientRectangle);
            }

            // Top accent.
            var accentRect = new RectangleF(
                S(24),
                Math.Max(1f, S(1)),
                Math.Max(1, Width - S(48)),
                Math.Max(1f, S(2)));

            using (GraphicsPath accentPath = Draw.RoundedPath(accentRect, Math.Max(1f, S(1))))
            using (var accentBrush = new LinearGradientBrush(
                       accentRect,
                       Theme.Cyan,
                       Theme.Blue,
                       LinearGradientMode.Horizontal))
            {
                graphics.FillPath(accentBrush, accentPath);
            }

            // Frame.
            Draw.StrokeRounded(
                graphics,
                new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f),
                S(16),
                Theme.Border,
                1f);

            // Brand mark.
            var iconRect = new RectangleF(S(24), S(24), S(40), S(40));
            Draw.FillRounded(graphics, iconRect, S(12), ColorTranslator.FromHtml("#0E2833"));
            Draw.StrokeRounded(graphics, iconRect, S(12), ColorTranslator.FromHtml("#1D4C5C"), 1f);
            TextRenderer.DrawText(
                graphics,
                "N",
                Theme.BrandLarge,
                Rectangle.Round(iconRect),
                Theme.Cyan,
                TextFormatFlags.HorizontalCenter
                    | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.SingleLine
                    | TextFormatFlags.NoPrefix);

            const TextFormatFlags headerFlags = TextFormatFlags.Left
                | TextFormatFlags.VerticalCenter
                | TextFormatFlags.SingleLine
                | TextFormatFlags.EndEllipsis
                | TextFormatFlags.NoPrefix;

            TextRenderer.DrawText(
                graphics,
                "NexDesk 远程协助授权请求",
                Theme.Title,
                new Rectangle(S(76), S(18), S(410), S(32)),
                Theme.Text,
                headerFlags);

            TextRenderer.DrawText(
                graphics,
                "来源控制端",
                Theme.BodySmall,
                new Rectangle(S(76), S(47), S(80), S(18)),
                Theme.TextMuted,
                headerFlags);

            int labelX = S(76) + Draw.MeasureText(graphics, "来源控制端", Theme.BodySmall) + S(8);
            TextRenderer.DrawText(
                graphics,
                _controller,
                Theme.RowTitle,
                new Rectangle(labelX, S(45), Math.Max(S(20), S(504) - labelX), S(22)),
                Theme.Cyan,
                headerFlags);

            using (var dividerPen = new Pen(Theme.BorderSoft, 1f))
            {
                graphics.DrawLine(dividerPen, S(24), S(104), Width - S(24), S(104));
            }

            // Security note card.
            var noteRect = new RectangleF(S(24), S(118), S(512), S(46));
            Draw.FillRounded(graphics, noteRect, S(10), ColorTranslator.FromHtml("#0F1722"));
            Draw.StrokeRounded(graphics, noteRect, S(10), ColorTranslator.FromHtml("#1B2837"), 1f);

            var warningRect = new RectangleF(S(38), S(133), S(16), S(16));
            Draw.FillRounded(graphics, warningRect, S(8), ColorTranslator.FromHtml("#2A2010"));
            Draw.StrokeRounded(graphics, warningRect, S(8), Theme.AmberDim, 1f);
            TextRenderer.DrawText(
                graphics,
                "!",
                Theme.Tiny,
                Rectangle.Round(warningRect),
                Theme.Amber,
                TextFormatFlags.HorizontalCenter
                    | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.SingleLine
                    | TextFormatFlags.NoPrefix);

            TextRenderer.DrawText(
                graphics,
                "仅授权给您信任的控制端，可在被控端随时断开会话。",
                Theme.BodySmall,
                new Rectangle(S(62), S(118), S(512) - S(62) - S(12), S(46)),
                Theme.TextMuted,
                TextFormatFlags.Left
                    | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.SingleLine
                    | TextFormatFlags.EndEllipsis
                    | TextFormatFlags.NoPrefix);

            // Section heading.
            TextRenderer.DrawText(
                graphics,
                "允许此次协助",
                Theme.Section,
                new Rectangle(S(24), S(177), S(200), S(20)),
                Theme.Text,
                TextFormatFlags.Left
                    | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.SingleLine
                    | TextFormatFlags.NoPrefix);

            TextRenderer.DrawText(
                graphics,
                "按需勾选",
                Theme.BodySmall,
                new Rectangle(Width - S(124), S(177), S(100), S(20)),
                Theme.TextFaint,
                TextFormatFlags.Right
                    | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.SingleLine
                    | TextFormatFlags.NoPrefix);

            // Selection summary.
            int checkedCount = _rows.Count(row => row.Checked);
            string summary = _requestedCount == 0
                ? "控制端未请求任何权限"
                : $"已选择 {checkedCount} / {_requestedCount} 项权限";

            TextRenderer.DrawText(
                graphics,
                summary,
                Theme.BodySmall,
                new Rectangle(S(24), S(486), S(300), S(20)),
                _requestedCount == 0 ? Theme.Amber : Theme.TextMuted,
                TextFormatFlags.Left
                    | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.SingleLine
                    | TextFormatFlags.NoPrefix);

            using (var footerPen = new Pen(Theme.BorderSoft, 1f))
            {
                graphics.DrawLine(footerPen, S(24), S(556), Width - S(24), S(556));
            }

            // Countdown: "将在 60 秒 后自动拒绝" with the number highlighted.
            int x = S(24);
            int countdownTop = S(568);
            int countdownHeight = S(42);
            Color numberColor = _remainingSeconds <= 10 ? Theme.Red : Theme.Cyan;

            void DrawSegment(string text, Font font, Color color)
            {
                int width = Draw.MeasureText(graphics, text, font) + S(1);
                TextRenderer.DrawText(
                    graphics,
                    text,
                    font,
                    new Rectangle(x, countdownTop, width, countdownHeight),
                    color,
                    TextFormatFlags.Left
                        | TextFormatFlags.VerticalCenter
                        | TextFormatFlags.SingleLine
                        | TextFormatFlags.NoPrefix);
                x += width;
            }

            DrawSegment("将在 ", Theme.BodySmall, Theme.TextMuted);
            DrawSegment($"{_remainingSeconds} 秒", Theme.Countdown, numberColor);
            DrawSegment(" 后自动拒绝", Theme.BodySmall, Theme.TextMuted);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _timer.Stop();
                _timer.Dispose();
            }

            base.Dispose(disposing);
        }

        private void OnTimerTick(object? sender, EventArgs e)
        {
            int remaining = Math.Max(
                0,
                (int)Math.Ceiling(_timeoutSeconds - _clock.Elapsed.TotalSeconds));

            if (remaining != _remainingSeconds)
            {
                _remainingSeconds = remaining;
                Invalidate(new Rectangle(0, Px(556), Width, Height - Px(556)));
            }

            if (remaining <= 0)
            {
                Finish(false, "timeout");
            }
        }

        private void Approve()
        {
            string[] granted = _rows
                .Where(row => row.Checked)
                .Select(row => row.ScopeId)
                .ToArray();

            Finish(true, "user_approved", granted);
        }

        private void Deny()
        {
            Finish(false, "user_denied");
        }

        private void CloseWithReason(string reason)
        {
            Finish(false, reason);
        }

        private void Finish(bool approved, string reason, string[]? grantedScopes = null)
        {
            if (_decided)
            {
                return;
            }

            _decided = true;
            _timer.Stop();
            Result = new AssistDialogResult(
                approved,
                grantedScopes ?? Array.Empty<string>(),
                reason,
                approved && _trustController.Checked);

            Close();
        }

        private void InvalidateFooter()
        {
            Invalidate(new Rectangle(0, Px(480), Width, Height - Px(480)));
        }

        private void UpdateWindowRegion()
        {
            if (Width <= 0 || Height <= 0)
            {
                return;
            }

            Region? previous = Region;
            Region = Draw.CreateRoundedRegion(new Size(Width, Height), Px(16));
            previous?.Dispose();
        }

        private void CenterOnPrimaryScreen()
        {
            Screen? primary = Screen.PrimaryScreen;
            if (primary == null)
            {
                return;
            }

            Rectangle area = primary.WorkingArea;
            Location = new Point(
                area.Left + (area.Width - Width) / 2,
                area.Top + (area.Height - Height) / 2);
        }

        private int Px(double value)
        {
            return (int)Math.Round(value * DeviceDpi / 96.0);
        }
    }
}
