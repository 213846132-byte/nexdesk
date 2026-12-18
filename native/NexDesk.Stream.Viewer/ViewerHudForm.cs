using System;
using System.Drawing;
using System.Windows.Forms;

namespace NexDesk.Stream.Viewer;

/// <summary>
/// Lightweight floating HUD: a borderless layered window (real translucency via Form.Opacity)
/// owned by the main viewer window, positioned top-center. Collapsible to a tiny chip so it never
/// blocks the remote desktop. Reserves a status line for WP-05 (keyboard/mouse takeover, mouse lock).
/// </summary>
internal sealed class ViewerHudForm : Form
{
    private const int WsExNoActivate = 0x08000000;
    private const int WmMouseActivate = 0x0021;
    private const int MaNoActivate = 3;

    private static readonly Color PanelBack = Color.FromArgb(16, 18, 24);
    private static readonly Color TextPrimary = Color.FromArgb(236, 239, 246);
    private static readonly Color TextSecondary = Color.FromArgb(158, 170, 188);
    private static readonly Color TextError = Color.FromArgb(255, 122, 122);
    private static readonly Color TextSecure = Color.FromArgb(120, 230, 160);
    private static readonly Color TextInsecure = Color.FromArgb(255, 196, 110);
    private static readonly Color ButtonBack = Color.FromArgb(42, 48, 64);
    private static readonly Color ButtonHover = Color.FromArgb(62, 72, 96);

    private readonly NativeViewerWindow _owner;
    private readonly FlowLayoutPanel _panel;
    private readonly Label _statsLabel;
    private readonly Label _securityLabel;
    private readonly Label _hookLabel;
    private readonly Label _errorLabel;
    private readonly Button _audioButton;
    private readonly Button _takeoverButton;
    private readonly Button _mouseLockButton;
    private readonly Button _fullscreenButton;
    private readonly Button _keyframeButton;
    private readonly Button _disconnectButton;
    private readonly Button _collapseButton;
    private readonly Button _expandButton;
    private readonly System.Windows.Forms.Timer _timer;
    private bool _collapsed;

    public ViewerHudForm(NativeViewerWindow owner)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        bool allowInput = owner.AllowInput;
        SuspendLayout();

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        MinimizeBox = false;
        MaximizeBox = false;
        ControlBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = PanelBack;
        ForeColor = TextPrimary;
        Opacity = 0.88;
        TopMost = false;
        Padding = new Padding(8, 5, 8, 5);
        Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular, GraphicsUnit.Point);
        Text = "NexDesk HUD";

        _panel = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight,
            BackColor = PanelBack,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };

        _statsLabel = CreateLabel("连接中…", TextPrimary);
        _securityLabel = CreateLabel("🔒 等待加密协商…", TextSecondary);
        _hookLabel = CreateLabel(
            allowInput ? "键鼠接管：关 | 锁鼠：关" : NativeViewerWindow.ReadOnlyStatusText,
            TextSecondary);
        _errorLabel = CreateLabel(string.Empty, TextError);
        _errorLabel.Visible = false;

        _audioButton = CreateButton("声音", (_, _) =>
        {
            _owner.ToggleAudioMute();
            _owner.FocusVideoWindow();
        });
        _takeoverButton = CreateButton(allowInput ? "接管键鼠(Ctrl+Alt+Home)" : "只读观看", (_, _) =>
        {
            _owner.ToggleKeyboardMouseTakeover();
            _owner.FocusVideoWindow();
        });
        // Watch-only sessions disable both takeover and mouse-lock toggles so a stray click can
        // never request Ch1 input injection.
        _takeoverButton.Enabled = allowInput;
        _mouseLockButton = CreateButton("游戏锁鼠(Ctrl+Alt+G)", (_, _) =>
        {
            _owner.ToggleGameMouseLock();
            _owner.FocusVideoWindow();
        });
        _mouseLockButton.Enabled = allowInput;
        _fullscreenButton = CreateButton("全屏 (F11)", (_, _) =>
        {
            _owner.ToggleFullscreen();
            _owner.FocusVideoWindow();
        });
        _keyframeButton = CreateButton("刷新 IDR", (_, _) =>
        {
            _owner.RequestKeyframe();
            _owner.FocusVideoWindow();
        });
        _disconnectButton = CreateButton("断开", (_, _) => _owner.RequestDisconnect());
        _collapseButton = CreateButton("收起", (_, _) =>
        {
            SetCollapsed(true);
            _owner.FocusVideoWindow();
        });
        _expandButton = CreateButton("NexDesk HUD ▸", (_, _) =>
        {
            SetCollapsed(false);
            _owner.FocusVideoWindow();
        });
        _expandButton.Visible = false;

        _panel.Controls.Add(_statsLabel);
        _panel.Controls.Add(_securityLabel);
        _panel.Controls.Add(_hookLabel);
        _panel.Controls.Add(_errorLabel);
        _panel.Controls.Add(_audioButton);
        _panel.Controls.Add(_takeoverButton);
        _panel.Controls.Add(_mouseLockButton);
        _panel.Controls.Add(_fullscreenButton);
        _panel.Controls.Add(_keyframeButton);
        _panel.Controls.Add(_disconnectButton);
        _panel.Controls.Add(_collapseButton);
        _panel.Controls.Add(_expandButton);
        Controls.Add(_panel);

        _timer = new System.Windows.Forms.Timer { Interval = 200 };
        _timer.Tick += (_, _) => _owner.RefreshHud();
        Shown += (_, _) =>
        {
            _timer.Start();
            _owner.RepositionHud();
        };
        FormClosed += (_, _) => _timer.Stop();

        ResumeLayout(performLayout: true);
    }

    private static Label CreateLabel(string text, Color color) => new Label
    {
        AutoSize = true,
        Text = text,
        ForeColor = color,
        BackColor = PanelBack,
        Margin = new Padding(4, 4, 8, 4),
        TextAlign = ContentAlignment.MiddleLeft,
        UseMnemonic = false,
    };

    private static Button CreateButton(string text, EventHandler onClick)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlatStyle = FlatStyle.Flat,
            BackColor = ButtonBack,
            ForeColor = TextPrimary,
            Margin = new Padding(3, 1, 3, 1),
            Padding = new Padding(6, 2, 6, 2),
            TabStop = false,
            UseVisualStyleBackColor = false,
            Cursor = Cursors.Hand,
        };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = ButtonHover;
        button.FlatAppearance.MouseDownBackColor = ButtonHover;
        button.Click += onClick;
        return button;
    }

    public bool Collapsed => _collapsed;

    internal bool TakeoverButtonEnabled => _takeoverButton.Enabled;

    internal bool MouseLockButtonEnabled => _mouseLockButton.Enabled;

    internal string HookLabelText => _hookLabel.Text;

    // Never let the floating HUD become the active window: clicking its buttons must not steal
    // focus / keyboard takeover away from the video window.
    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WsExNoActivate;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmMouseActivate)
        {
            // Still deliver the mouse click to the button, but do not activate the HUD.
            m.Result = (IntPtr)MaNoActivate;
            return;
        }
        base.WndProc(ref m);
    }

    public void UpdateContent(string statsText, string hookText, string? errorText)
    {
        if (IsDisposed)
            return;
        bool layoutDirty = false;
        if (_statsLabel.Text != statsText)
        {
            _statsLabel.Text = statsText;
            layoutDirty = true;
        }
        if (_hookLabel.Text != hookText)
        {
            _hookLabel.Text = hookText;
            layoutDirty = true;
        }
        string error = errorText ?? string.Empty;
        bool showError = !_collapsed && error.Length > 0;
        if (_errorLabel.Text != error)
        {
            _errorLabel.Text = error;
            layoutDirty = true;
        }
        if (_errorLabel.Visible != showError)
        {
            _errorLabel.Visible = showError;
            layoutDirty = true;
        }
        if (layoutDirty)
            PerformLayout();
    }

    /// <summary>
    /// Updates the WP-07 security lock indicator and live ABR bitrate readout:
    /// "🔒 AES-256-GCM 加密 | 码率 8640 kbps | 丢包 0.42%" or the unencrypted HMAC-only warning.
    /// </summary>
    public void UpdateSecurityState(bool isEncrypted, int targetBitrateKbps, int lossPerMyriad)
    {
        if (IsDisposed)
            return;
        string lossText = lossPerMyriad > 0 ? $"{(lossPerMyriad / 100.0).ToString("F2", System.Globalization.CultureInfo.InvariantCulture)}%" : "0.00%";
        string text = isEncrypted
            ? $"🔒 AES-256-GCM | 码率 {targetBitrateKbps} kbps | 丢包 {lossText}"
            : $"⚠ 未加密(HMAC) | 码率 {targetBitrateKbps} kbps | 丢包 {lossText}";
        Color color = isEncrypted ? TextSecure : TextInsecure;
        bool dirty = false;
        if (_securityLabel.Text != text)
        {
            _securityLabel.Text = text;
            dirty = true;
        }
        if (_securityLabel.ForeColor != color)
        {
            _securityLabel.ForeColor = color;
            dirty = true;
        }
        if (dirty)
            PerformLayout();
    }

    /// <summary>Updates the one-click audio mute toggle: 声音 / 已静音 (or 声音：关 when audio is disabled).</summary>
    public void UpdateAudioState(bool available, bool muted)
    {
        if (IsDisposed)
            return;
        string text = !available ? "声音：关" : (muted ? "已静音" : "声音");
        bool dirty = false;
        if (_audioButton.Text != text)
        {
            _audioButton.Text = text;
            dirty = true;
        }
        if (_audioButton.Enabled != available)
        {
            _audioButton.Enabled = available;
            dirty = true;
        }
        if (dirty)
            PerformLayout();
    }

    public void SetCollapsed(bool collapsed)
    {
        if (_collapsed == collapsed || IsDisposed)
            return;
        _collapsed = collapsed;
        _statsLabel.Visible = !collapsed;
        _securityLabel.Visible = !collapsed;
        _hookLabel.Visible = !collapsed;
        _errorLabel.Visible = !collapsed && _errorLabel.Text.Length > 0;
        _audioButton.Visible = !collapsed;
        _takeoverButton.Visible = !collapsed;
        _mouseLockButton.Visible = !collapsed;
        _fullscreenButton.Visible = !collapsed;
        _keyframeButton.Visible = !collapsed;
        _disconnectButton.Visible = !collapsed;
        _collapseButton.Visible = !collapsed;
        _expandButton.Visible = collapsed;
        _panel.PerformLayout();
        PerformLayout();
        _owner.RepositionHud();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.F11)
        {
            _owner.ToggleFullscreen();
            _owner.FocusVideoWindow();
            return true;
        }
        if (keyData == Keys.Escape && _owner.IsFullscreen)
        {
            _owner.SetFullscreen(false);
            _owner.FocusVideoWindow();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}
