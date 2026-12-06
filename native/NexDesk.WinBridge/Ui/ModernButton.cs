using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace NexDesk.WinBridge.Ui
{
    /// <summary>Flat, rounded, owner-drawn button with hover/pressed states.</summary>
    internal sealed class ModernButton : Button
    {
        private bool _hover;
        private bool _pressed;
        private int _cornerRadius = 10;

        public ModernButton()
        {
            SetStyle(
                ControlStyles.UserPaint
                    | ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.OptimizedDoubleBuffer
                    | ControlStyles.ResizeRedraw,
                true);

            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            UseVisualStyleBackColor = false;
            UseMnemonic = false;
            Cursor = Cursors.Hand;
            TabStop = true;
        }

        public Color FillColor { get; set; } = Theme.PanelBg;

        public Color HoverColor { get; set; } = Theme.PanelHover;

        public Color PressedColor { get; set; } = Theme.Border;

        public Color BorderColor { get; set; } = Color.Empty;

        public float BorderWidth { get; set; }

        public Color TextColor { get; set; } = Theme.Text;

        public Color DisabledTextColor { get; set; } = Theme.TextFaint;

        public int CornerRadius
        {
            get => _cornerRadius;
            set
            {
                _cornerRadius = Math.Max(0, value);
                UpdateRegion();
                Invalidate();
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            UpdateRegion();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics graphics = e.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;

            var rect = new RectangleF(0.5f, 0.5f, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
            float radius = Math.Min(_cornerRadius, Math.Min(rect.Width, rect.Height) / 2f);

            Color fill = !Enabled
                ? Theme.WithAlpha(FillColor, 90)
                : _pressed
                    ? PressedColor
                    : _hover
                        ? HoverColor
                        : FillColor;

            using (GraphicsPath path = Draw.RoundedPath(rect, radius))
            using (var brush = new SolidBrush(fill))
            {
                graphics.FillPath(brush, path);
            }

            if (BorderWidth > 0f && BorderColor.A > 0)
            {
                using GraphicsPath borderPath = Draw.RoundedPath(rect, radius);
                using var pen = new Pen(BorderColor, BorderWidth);
                graphics.DrawPath(pen, borderPath);
            }

            var textRect = new Rectangle(0, 0, Width, Height);
            TextRenderer.DrawText(
                graphics,
                Text,
                Font,
                textRect,
                Enabled ? TextColor : DisabledTextColor,
                TextFormatFlags.HorizontalCenter
                    | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.SingleLine
                    | TextFormatFlags.EndEllipsis
                    | TextFormatFlags.NoPrefix);

            if (Focused && ShowFocusCues)
            {
                var focusRect = new Rectangle(4, 4, Math.Max(1, Width - 8), Math.Max(1, Height - 8));
                ControlPaint.DrawFocusRectangle(graphics, focusRect, TextColor, fill);
            }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hover = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = false;
            _pressed = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                _pressed = true;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _pressed = false;
            Invalidate();
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            Invalidate();
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            Invalidate();
        }

        private void UpdateRegion()
        {
            if (Width <= 0 || Height <= 0)
            {
                return;
            }

            float radius = Math.Min(_cornerRadius, Height / 2f);
            Region? previous = Region;
            Region = Draw.CreateRoundedRegion(new Size(Width, Height), radius);
            previous?.Dispose();
        }
    }
}
