using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace NexDesk.WinBridge.Ui
{
    /// <summary>
    /// A scope choice row. Only scopes requested by the controller can be toggled; the rest
    /// are shown as "未请求" so the user can see exactly what was asked for and cannot grant
    /// extra permissions that the controller never asked for.
    /// </summary>
    internal sealed class ScopeRow : Control
    {
        private readonly ScopeDefinition _definition;
        private bool _hover;
        private bool _checked;

        public ScopeRow(ScopeDefinition definition, bool requested)
        {
            _definition = definition;
            Requested = requested;
            _checked = requested;

            SetStyle(
                ControlStyles.UserPaint
                    | ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.OptimizedDoubleBuffer
                    | ControlStyles.ResizeRedraw
                    | ControlStyles.Selectable,
                true);

            BackColor = Theme.WindowBg;
            TabStop = requested;
            Cursor = requested ? Cursors.Hand : Cursors.Default;
            AccessibleRole = AccessibleRole.CheckButton;
            AccessibleName = definition.Title;
            AccessibleDescription = definition.Description;
        }

        public event EventHandler? CheckedChanged;

        public string ScopeId => _definition.Id;

        public bool Requested { get; }

        public bool Checked
        {
            get => _checked;
            set
            {
                bool next = Requested && value;
                if (_checked == next)
                {
                    return;
                }

                _checked = next;
                Invalidate();
                CheckedChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public void Toggle()
        {
            if (Requested)
            {
                Checked = !Checked;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics graphics = e.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Theme.WindowBg);

            int P(double value) => (int)Math.Round(value * DeviceDpi / 96.0);

            if (_hover && Requested)
            {
                Draw.FillRounded(
                    graphics,
                    new RectangleF(P(1), P(1), Width - P(2), Height - P(2)),
                    P(9),
                    Theme.PanelHover);
            }

            int boxSize = P(20);
            int boxX = P(14);
            int boxY = (Height - boxSize) / 2;
            var boxRect = new RectangleF(boxX, boxY, boxSize, boxSize);
            float boxRadius = P(5);

            Color fill;
            Color border;
            if (!Requested)
            {
                fill = ColorTranslator.FromHtml("#0C1118");
                border = ColorTranslator.FromHtml("#26313F");
            }
            else if (_checked)
            {
                fill = Theme.Cyan;
                border = Theme.Cyan;
            }
            else
            {
                fill = ColorTranslator.FromHtml("#0C131C");
                border = ColorTranslator.FromHtml("#3E4C60");
            }

            using (GraphicsPath boxPath = Draw.RoundedPath(boxRect, boxRadius))
            using (var fillBrush = new SolidBrush(fill))
            using (var borderPen = new Pen(border, Math.Max(1f, P(1.25f))))
            {
                graphics.FillPath(fillBrush, boxPath);
                graphics.DrawPath(borderPen, boxPath);
            }

            if (Requested && _checked)
            {
                using var checkPen = new Pen(Color.White, Math.Max(1.5f, P(2f)))
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                };

                graphics.DrawLines(
                    checkPen,
                    new[]
                    {
                        new PointF(boxX + P(5), boxY + P(10)),
                        new PointF(boxX + P(9), boxY + P(14)),
                        new PointF(boxX + P(15), boxY + P(6))
                    });
            }
            else if (!Requested)
            {
                using var dashPen = new Pen(Theme.TextFaint, Math.Max(1f, P(1.5f)));
                graphics.DrawLine(
                    dashPen,
                    boxX + P(6),
                    boxY + P(10),
                    boxX + P(14),
                    boxY + P(10));
            }

            int tagWidth = P(54);
            int tagHeight = P(20);
            int tagX = Width - P(14) - tagWidth;
            int tagY = (Height - tagHeight) / 2;

            if (!Requested)
            {
                Draw.FillRounded(
                    graphics,
                    new RectangleF(tagX, tagY, tagWidth, tagHeight),
                    tagHeight / 2f,
                    ColorTranslator.FromHtml("#141C26"));

                TextRenderer.DrawText(
                    graphics,
                    "未请求",
                    Theme.Tiny,
                    new Rectangle(tagX, tagY, tagWidth, tagHeight),
                    Theme.TextFaint,
                    TextFormatFlags.HorizontalCenter
                        | TextFormatFlags.VerticalCenter
                        | TextFormatFlags.SingleLine
                        | TextFormatFlags.NoPrefix);
            }

            int textX = P(46);
            int textWidth = (Requested ? Width - textX - P(14) : tagX - P(8) - textX);
            if (textWidth < P(20))
            {
                textWidth = Math.Max(0, Width - textX - P(6));
            }

            Color titleColor = Requested ? Theme.Text : Theme.TextMuted;
            Color descriptionColor = Requested ? Theme.TextMuted : Theme.TextFaint;

            TextRenderer.DrawText(
                graphics,
                _definition.Title,
                Theme.RowTitle,
                new Rectangle(textX, P(7), textWidth, P(19)),
                titleColor,
                TextFormatFlags.Left
                    | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.SingleLine
                    | TextFormatFlags.EndEllipsis
                    | TextFormatFlags.NoPrefix);

            TextRenderer.DrawText(
                graphics,
                _definition.Description,
                Theme.RowDescription,
                new Rectangle(textX, P(26), textWidth, P(17)),
                descriptionColor,
                TextFormatFlags.Left
                    | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.SingleLine
                    | TextFormatFlags.EndEllipsis
                    | TextFormatFlags.NoPrefix);

            if (Focused)
            {
                using GraphicsPath focusPath = Draw.RoundedPath(
                    new RectangleF(P(2), P(2), Width - P(4), Height - P(4)),
                    P(9));
                using var focusPen = new Pen(Theme.WithAlpha(Theme.Cyan, 150), Math.Max(1f, P(1f)))
                {
                    DashStyle = DashStyle.Dot
                };
                graphics.DrawPath(focusPen, focusPath);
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
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && Requested)
            {
                Focus();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left
                && Requested
                && ClientRectangle.Contains(e.Location))
            {
                Toggle();
            }
        }

        protected override bool IsInputKey(Keys keyData)
        {
            if (keyData == Keys.Space || keyData == Keys.Enter)
            {
                return true;
            }

            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (!Requested)
            {
                return;
            }

            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)
            {
                Toggle();
                e.Handled = true;
            }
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
    }
}
