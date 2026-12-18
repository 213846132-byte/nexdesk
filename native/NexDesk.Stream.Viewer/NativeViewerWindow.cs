using System;
using System.Drawing;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NexDesk.Stream.Core;
using Vortice.Direct3D11;

namespace NexDesk.Stream.Viewer;

/// <summary>
/// Standalone native WinForms/Win32 viewer window (no WebView2): dark borderless-capable window
/// hosting a D3D11 flip-model swap chain, connected to a native UDP host session.
/// <list type="bullet">
/// <item>F11 toggles borderless fullscreen (Escape leaves fullscreen); the swap chain resizes with
/// the client area and the video is aspect-fit with black bars.</item>
/// <item>A translucent top-center floating HUD shows RTT / decode ms / render ms / FPS / resolution
/// / codec and offers 全屏, 请求刷新(IDR), 断开 and collapse controls.</item>
/// <item>WP-05 mounting points: <see cref="NativeMessageInterceptor"/>, <see cref="VideoHandle"/>,
/// <see cref="VideoContentRect"/> / <see cref="ContentRectChanged"/>, <see cref="VideoClient"/>,
/// <see cref="RemoteCursorPosition"/> / <see cref="RemoteCursorShape"/>, <see cref="SetInputHookStatus"/>.</item>
/// </list>
/// </summary>
public sealed class NativeViewerWindow : Form
{
    private readonly ViewerCliOptions _options;
    private readonly object _mailGate = new();
    private readonly object _contentGate = new();
    private readonly ManualResetEventSlim _frameSignal = new(false);
    private readonly System.Windows.Forms.Timer _uiTimer;
    private IAudioPlaybackSink? _audioSink;

    // Zero-allocation latest-frame mailbox (transport receive thread -> render thread).
    private byte[] _pendingBuffer = Array.Empty<byte>();
    private byte[] _spareBuffer = Array.Empty<byte>();
    private byte[] _renderBuffer = Array.Empty<byte>();
    private bool _hasPendingFrame;
    private int _pendingLength;
    private bool _pendingIsKeyFrame;
    private bool _pendingIsHevc;
    private uint _pendingTimestampUs;

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private string _adapterName = string.Empty;
    private D3D11VideoRenderer? _renderer;
    private HardwareVideoDecoder? _decoder;
    private VideoCodecKind _decoderCodec;
    private volatile NativeStreamViewerClient? _client;
    private ViewerHudForm? _hud;
    private Thread? _renderThread;
    private volatile bool _closing;
    private int _needsDecoderSync;
    private bool _started;

    internal const string ReadOnlyStatusText = "只读观看：本机键鼠保持透传";

    // WP-05 input & cursor subsystem.
    private readonly bool _allowInput;
    private ViewerInputSender? _inputSender;
    private KeyboardTakeoverRouter? _keyboardRouter;
    private LowLevelKeyboardHook? _keyboardHook;
    private RawMouseInputController? _rawMouse;
    private SmartMouseLockArbiter? _mouseLockArbiter;
    private RemoteCursorManager? _cursorManager;
    private volatile bool _takeoverDesired = true;
    private volatile bool _windowFocused;
    private volatile bool _takeoverActive;
    private volatile bool _lastRemoteCursorVisible = true;
    private string _inputDetail = string.Empty;

    private volatile string? _lastError;
    private volatile string? _connectStatus;
    private string _hookStatusText = "键鼠接管：未挂载 | 锁鼠：关";
    private ContentRect _videoContentRect;
    private ContentRect _publishedContentRect;

    private bool _fullscreen;
    private FormBorderStyle _savedBorderStyle;
    private FormWindowState _savedWindowState;
    private Rectangle _savedBounds;

    public NativeViewerWindow(ViewerCliOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _allowInput = options.AllowInput;
        _takeoverDesired = _allowInput;
        if (!_allowInput)
        {
            _takeoverActive = false;
            _hookStatusText = ReadOnlyStatusText;
        }
        Text = options.Title;
        BackColor = Color.Black;
        ForeColor = Color.White;
        ClientSize = new Size(1280, 720);
        MinimumSize = new Size(320, 200);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        DoubleBuffered = false;
        SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
        UpdateStyles();

        _uiTimer = new System.Windows.Forms.Timer { Interval = 200 };
        _uiTimer.Tick += (_, _) => RefreshHud();
    }

    // ---------------------------------------------------------------------
    // Public surface / WP-05 mounting points
    // ---------------------------------------------------------------------

    public int ExitCode => 0;

    /// <summary>Active UDP viewer session (for WP-05 SendInputPacket / keyframe / bitrate calls).</summary>
    public NativeStreamViewerClient? VideoClient => _client;

    /// <summary>Native window handle (HWND) that receives input messages / raw input in WP-05.</summary>
    public IntPtr VideoHandle => IsHandleCreated ? Handle : IntPtr.Zero;

    /// <summary>Current aspect-fit video rectangle inside the window client area (video pixels).</summary>
    public ContentRect VideoContentRect
    {
        get { lock (_contentGate) return _videoContentRect; }
    }

    public bool IsFullscreen => _fullscreen;
    public string? LastError => _lastError;

    /// <summary>Whether this viewer may take over the local keyboard/mouse for out-of-band remote injection.</summary>
    public bool AllowInput => _allowInput;

    /// <summary>True for watch-only mode (--allow-input false / --read-only): local input passes through untouched.</summary>
    public bool IsReadOnly => !_allowInput;

    internal bool KeyboardHookInstalled => _keyboardHook?.IsInstalled ?? false;

    internal bool RawInputRegistered => _rawMouse?.IsRawInputRegistered ?? false;

    internal string HookStatusText => _hookStatusText;

    /// <summary>Whether keyboard/mouse takeover is currently desired while the window is focused.</summary>
    public bool IsKeyboardMouseTakeoverEnabled => _takeoverDesired;

    /// <summary>True while keyboard/mouse takeover is effectively active (focused + desired).</summary>
    public bool IsKeyboardMouseTakeoverActive => _takeoverActive;

    /// <summary>True while the relative game mouse lock (manual or automatic) is engaged.</summary>
    public bool IsMouseLocked => _mouseLockArbiter?.IsLocked ?? false;

    /// <summary>Smart automatic mouse lock switch (default on).</summary>
    public bool IsAutoMouseLockEnabled
    {
        get => _mouseLockArbiter?.AutoLockEnabled ?? false;
        set
        {
            SmartMouseLockArbiter? arbiter = _mouseLockArbiter;
            if (arbiter is null)
                return;
            arbiter.SetAutoLockEnabled(value);
            _rawMouse?.ApplyLockState();
            RefreshInputPresentation();
        }
    }

    /// <summary>Last assigned Ch1 input sequence number (0 before input subsystem init).</summary>
    public uint InputSequence => _inputSender?.InputSeq ?? 0;

    /// <summary>Number of raw-input mouse reports consumed since start (diagnostics / tests).</summary>
    public long RawMouseFramesHandled => _rawMouse?.FramesHandled ?? 0;

    /// <summary>Frame counts and GDI metrics of the native remote cursor cache.</summary>
    public int CursorCacheCount => _cursorManager?.CacheCount ?? 0;

    /// <summary>Ctrl+Alt+Home / HUD: toggles keyboard &amp; mouse takeover (local escape vs remote control).</summary>
    public void ToggleKeyboardMouseTakeover() => SetKeyboardMouseTakeover(!_takeoverDesired);

    /// <summary>
    /// Enables or disables keyboard/mouse takeover. Disabling releases every held remote key and
    /// button (duplicate ReleaseAll), drops any manual/auto mouse lock, and returns input to the
    /// local desktop while the window stays focused. The low-level hook remains installed in
    /// pass-through mode so Ctrl+Alt+Home can re-enable takeover at any time.
    /// </summary>
    public void SetKeyboardMouseTakeover(bool enabled)
    {
        if (_closing)
            return;
        if (!_allowInput)
        {
            // Watch-only sessions can never enable keyboard/mouse takeover.
            _takeoverDesired = false;
            return;
        }
        bool changed = _takeoverDesired != enabled;
        _takeoverDesired = enabled;
        if (!enabled && changed)
        {
            ViewerInputSender? sender = _inputSender;
            if (sender is not null)
            {
                try
                {
                    sender.ReleaseAll(sendDuplicate: true);
                }
                catch
                {
                    // Release failures must not block returning to local control.
                }
            }
            _mouseLockArbiter?.ClearManualLock();
        }
        ApplyTakeoverState();
    }

    /// <summary>Ctrl+Alt+G / HUD: toggles the manual relative game mouse lock.</summary>
    public void ToggleGameMouseLock()
    {
        if (!_allowInput)
            return;
        SmartMouseLockArbiter? arbiter = _mouseLockArbiter;
        if (arbiter is null)
            return;
        arbiter.ToggleManualLock();
        _rawMouse?.ApplyLockState();
        RefreshInputPresentation();
    }

    /// <summary>
    /// WP-05 message hook: invoked at the top of <see cref="WndProc"/> before WinForms default
    /// processing. Return true when the message was handled (for example WM_INPUT).
    /// </summary>
    public Func<Message, bool>? NativeMessageInterceptor { get; set; }

    /// <summary>Raised on the UI thread when fullscreen state changes.</summary>
    public event Action<bool>? FullscreenChanged;

    /// <summary>Raised on the UI thread when the aspect-fit video rectangle changes (resize / new resolution).</summary>
    public event Action<ContentRect>? ContentRectChanged;

    /// <summary>Raised on the transport receive thread for each remote cursor position update (WP-05 cursor rendering).</summary>
    public event Action<CursorPosMessage>? RemoteCursorPosition;

    /// <summary>Raised on the transport receive thread for each remote cursor shape (including fragmented ones).</summary>
    public event Action<CursorShapeMessage>? RemoteCursorShape;

    /// <summary>Latest remote cursor position/shape received (for WP-05 late subscribers).</summary>
    public CursorPosMessage? LastCursorPosition { get; private set; }

    public CursorShapeMessage? LastCursorShape { get; private set; }

    /// <summary>
    /// WP-05 status hook: updates the HUD's reserved takeover / mouse-lock indicator. Safe to call
    /// from any thread.
    /// </summary>
    public void SetInputHookStatus(bool keyboardMouseTakeover, bool mouseLocked, string? detail = null)
    {
        string text = _allowInput
            ? $"键鼠接管：{(keyboardMouseTakeover ? "开" : "关")} | 锁鼠：{(mouseLocked ? "开" : "关")}"
            : ReadOnlyStatusText;
        if (_allowInput && !string.IsNullOrEmpty(detail))
            text += " | " + detail;
        _hookStatusText = text;
        if (!IsHandleCreated || _closing)
            return;
        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(new Action(RefreshHud));
            }
            catch (InvalidOperationException)
            {
                // Window is closing.
            }
        }
        else
        {
            RefreshHud();
        }
    }

    public void ToggleFullscreen() => SetFullscreen(!_fullscreen);

    public void SetFullscreen(bool fullscreen)
    {
        if (_fullscreen == fullscreen)
            return;
        if (fullscreen)
        {
            _savedBorderStyle = FormBorderStyle;
            _savedWindowState = WindowState;
            _savedBounds = Bounds;
            _fullscreen = true;
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.None;
            Bounds = Screen.FromHandle(Handle).Bounds;
        }
        else
        {
            _fullscreen = false;
            WindowState = FormWindowState.Normal;
            FormBorderStyle = _savedBorderStyle;
            Bounds = _savedBounds;
            WindowState = _savedWindowState;
        }
        RepositionHud();
        FullscreenChanged?.Invoke(_fullscreen);
    }

    public void RequestKeyframe() => _client?.RequestKeyframe();

    public void RequestDisconnect() => Close();

    // ---------------------------------------------------------------------
    // WP-06 audio playback sink / HUD mute control
    // ---------------------------------------------------------------------

    /// <summary>
    /// Optional factory for the audio playback sink (defaults to <see cref="WasapiAudioPlayer"/>).
    /// Tests can inject a silent mock <see cref="IAudioPlaybackSink"/> before the window is shown so
    /// no sound is ever played through the local speakers.
    /// </summary>
    public Func<IAudioPlaybackSink>? AudioSinkFactory { get; set; }

    /// <summary>Active local audio playback sink, or null when --audio off / before session start.</summary>
    public IAudioPlaybackSink? AudioPlaybackSink => _audioSink;

    public bool IsAudioAvailable => _audioSink is not null;

    public bool IsAudioMuted => _audioSink?.Muted ?? false;

    /// <summary>HUD button: toggles local playback mute without taking focus from the video window.</summary>
    public void ToggleAudioMute() => SetAudioMuted(!IsAudioMuted);

    public void SetAudioMuted(bool muted)
    {
        IAudioPlaybackSink? sink = _audioSink;
        if (sink is null)
            return;
        try
        {
            sink.Muted = muted;
        }
        catch
        {
            // A playback device failure must never break the viewer UI.
        }
        RefreshHud();
    }

    private void OnAudioFrameReceived(ReadOnlySpan<byte> pcm16Bytes, uint sampleRate, byte channels, uint audioSeq)
    {
        IAudioPlaybackSink? sink = _audioSink;
        if (sink is null)
            return;
        try
        {
            sink.WritePcm16(pcm16Bytes, sampleRate, channels);
        }
        catch
        {
            // Never let a playback sink exception kill the UDP receive thread.
        }
    }

    /// <summary>Returns keyboard focus to the video window after a HUD button click.</summary>
    internal void FocusVideoWindow()
    {
        if (!IsHandleCreated || _closing)
            return;
        try
        {
            if (!Visible)
                return;
            ViewerNativeMethods.SetForegroundWindow(Handle);
            Activate();
            Focus();
        }
        catch (InvalidOperationException)
        {
            // Window is closing.
        }
        if (!_started)
            return;
        bool focused = ActiveForm == this
            || ContainsFocus
            || ViewerNativeMethods.GetForegroundWindow() == Handle;
        if (focused && !_windowFocused)
        {
            _windowFocused = true;
            _keyboardRouter?.ResetState();
            ApplyTakeoverState();
        }
        else if (!focused && _windowFocused)
        {
            _windowFocused = false;
            SuspendTakeover("失焦");
            ApplyTakeoverState();
        }
    }

    // ---------------------------------------------------------------------
    // Form lifecycle
    // ---------------------------------------------------------------------

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        InitializeGraphics();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_started)
            return;
        _started = true;

        if (_options.Fullscreen)
            SetFullscreen(true);

        _hud = new ViewerHudForm(this);
        _hud.Show(this);
        RepositionHud();

        InitializeInputSubsystem();
        StartRenderThread();
        StartSession();
        _uiTimer.Start();
        RefreshHud();

        // The HUD is WS_EX_NOACTIVATE / ShowWithoutActivation, and we explicitly re-activate the
        // video window after showing it so the viewer immediately enters the takeover state.
        FocusVideoWindow();
        if (!_windowFocused)
            UpdateHookStatus();
    }

    // ---------------------------------------------------------------------
    // WP-05 input subsystem lifecycle & state machine
    // ---------------------------------------------------------------------

    internal void InitializeInputSubsystem()
    {
        _cursorManager = new RemoteCursorManager();
        _inputDetail = string.Empty;

        if (!_allowInput)
        {
            // Watch-only mode (--allow-input false / --read-only): never create the input sender,
            // never install WH_KEYBOARD_LL, never register RawInput mouse devices and never create
            // the mouse-lock arbiter. Local keyboard & mouse therefore pass through untouched.
            _inputSender = null;
            _keyboardRouter = null;
            _keyboardHook = null;
            _rawMouse = null;
            _mouseLockArbiter = null;
            _takeoverDesired = false;
            _takeoverActive = false;
            _windowFocused = false;
            _hookStatusText = ReadOnlyStatusText;
            return;
        }

        _inputSender = new ViewerInputSender(payload =>
        {
            NativeStreamViewerClient? client = _client;
            return client is not null && client.SendInputPacket(payload);
        });
        _keyboardRouter = new KeyboardTakeoverRouter();
        _keyboardHook = new LowLevelKeyboardHook(_keyboardRouter, _inputSender)
        {
            // Hook callback stays O(1): ReleaseAll was already sent inside the hook; only post the
            // local action to the UI thread.
            LocalActionRequested = action => PostToUi(() => ExecuteLocalInputAction(action)),
        };
        _mouseLockArbiter = new SmartMouseLockArbiter();
        _rawMouse = new RawMouseInputController(_inputSender, _mouseLockArbiter);
        _rawMouse.MouseLockChanged += _ => RefreshInputPresentation();

        IntPtr hwnd = VideoHandle;
        if (hwnd != IntPtr.Zero)
        {
            if (!_rawMouse.Attach(hwnd, () => VideoContentRect))
                _inputDetail = $"RawInput 注册失败({_rawMouse.LastRegisterError})";
        }
        else
        {
            _inputDetail = "窗口句柄未就绪";
        }
    }

    private void ApplyTakeoverState()
    {
        if (_closing || !_started)
            return;

        if (!_allowInput)
        {
            // Read-only invariant: no takeover, no keyboard hook, no RawInput takeover, no mouse lock.
            _takeoverActive = false;
            _takeoverDesired = false;
            KeyboardTakeoverRouter? readOnlyRouter = _keyboardRouter;
            if (readOnlyRouter is not null)
                readOnlyRouter.TakeoverEnabled = false;
            _keyboardHook?.Uninstall();
            _mouseLockArbiter?.SetActive(false);
            _rawMouse?.SetTakeoverActive(false);
            RefreshInputPresentation();
            return;
        }

        bool minimized = WindowState == FormWindowState.Minimized;
        bool active = _windowFocused && _takeoverDesired && !minimized && !_closing;
        _takeoverActive = active;

        KeyboardTakeoverRouter? router = _keyboardRouter;
        if (router is not null)
            router.TakeoverEnabled = active;

        LowLevelKeyboardHook? hook = _keyboardHook;
        if (hook is not null)
        {
            if (_windowFocused && !minimized && !_closing)
            {
                if (!hook.IsInstalled)
                {
                    bool installed = hook.Install();
                    if (!installed)
                        _inputDetail = $"键盘钩子安装失败({hook.LastWin32Error})";
                    else if (_inputDetail.StartsWith("键盘钩子安装失败", StringComparison.Ordinal))
                        _inputDetail = string.Empty;
                }
            }
            else
            {
                hook.Uninstall();
                router?.ResetState();
            }
        }

        SmartMouseLockArbiter? arbiter = _mouseLockArbiter;
        if (arbiter is not null)
            arbiter.SetActive(active);

        RawMouseInputController? raw = _rawMouse;
        if (raw is not null)
        {
            raw.SetTakeoverActive(active);
            raw.ApplyLockState();
        }

        RefreshInputPresentation();
    }

    /// <summary>
    /// Emergency / focus-loss path: uninstall the low-level hook instantly, clear every held
    /// remote key &amp; mouse button (duplicate ReleaseAll for loss safety) and release ClipCursor.
    /// </summary>
    private void SuspendTakeover(string reason)
    {
        LowLevelKeyboardHook? hook = _keyboardHook;
        if (hook is not null)
        {
            hook.Uninstall();
            _keyboardRouter?.ResetState();
        }

        ViewerInputSender? sender = _inputSender;
        if (sender is not null)
        {
            try
            {
                sender.ReleaseAll(sendDuplicate: true);
            }
            catch
            {
                // Never let a release failure block focus loss handling.
            }
        }

        _rawMouse?.ReleaseSystemLock();
        _mouseLockArbiter?.ClearManualLock();
        if (reason.Length > 0)
            _inputDetail = string.Empty;
    }

    private void TeardownInputSubsystem()
    {
        LowLevelKeyboardHook? hook = _keyboardHook;
        _keyboardHook = null;
        if (hook is not null)
        {
            try { hook.Dispose(); } catch { }
        }

        ViewerInputSender? sender = _inputSender;
        _inputSender = null;
        if (sender is not null)
        {
            try { sender.ReleaseAll(sendDuplicate: true); } catch { }
            try { sender.Dispose(); } catch { }
        }

        RawMouseInputController? raw = _rawMouse;
        _rawMouse = null;
        if (raw is not null)
        {
            try { raw.Dispose(); } catch { }
        }

        RemoteCursorManager? cursors = _cursorManager;
        _cursorManager = null;
        if (cursors is not null)
        {
            try { cursors.Dispose(); } catch { }
        }

        _keyboardRouter = null;
        _mouseLockArbiter = null;
        _takeoverActive = false;
        _windowFocused = false;
    }

    private void ExecuteLocalInputAction(KeyboardLocalAction action)
    {
        if (_closing || IsDisposed)
            return;
        switch (action)
        {
            case KeyboardLocalAction.ToggleTakeover:
                SetKeyboardMouseTakeover(!_takeoverDesired);
                break;
            case KeyboardLocalAction.ToggleMouseLock:
                ToggleGameMouseLock();
                break;
            case KeyboardLocalAction.ToggleFullscreen:
                ToggleFullscreen();
                break;
        }
    }

    private void UpdateHookStatus()
    {
        if (!_allowInput)
        {
            SetInputHookStatus(false, false, null);
            return;
        }
        bool active = _takeoverActive;
        bool locked = _mouseLockArbiter?.IsLocked ?? false;
        string detail;
        if (!_windowFocused)
            detail = "窗口未激活";
        else if (!_takeoverDesired)
            detail = "本地键鼠模式";
        else
            detail = _inputDetail;
        if (locked && (_mouseLockArbiter?.ManualLocked ?? false))
            detail = string.IsNullOrEmpty(detail) ? "手动锁鼠" : detail + " · 手动锁鼠";
        else if (locked)
            detail = string.IsNullOrEmpty(detail) ? "自动锁鼠" : detail + " · 自动锁鼠";
        SetInputHookStatus(active, locked, string.IsNullOrEmpty(detail) ? null : detail);
    }

    private void RefreshInputPresentation()
    {
        if (_closing || IsDisposed)
            return;
        UpdateHookStatus();
        RefreshCursorPresentation();
    }

    /// <summary>
    /// Pushes the current remote / hidden cursor to the OS when the local pointer is inside the
    /// video content area (so shape &amp; visibility changes apply immediately, not on next move).
    /// </summary>
    private void RefreshCursorPresentation()
    {
        if (_closing || !IsHandleCreated || !_takeoverActive)
            return;
        if (!TryGetClientCursorPoint(out Point pt))
            return;
        ContentRect content = VideoContentRect;
        if (content.IsEmpty)
            return;
        if (pt.X < content.X || pt.Y < content.Y || pt.X >= content.Right || pt.Y >= content.Bottom)
            return;
        ApplyCursorForContentArea();
    }

    private void ApplyCursorForContentArea()
    {
        SmartMouseLockArbiter? arbiter = _mouseLockArbiter;
        RemoteCursorManager? cursors = _cursorManager;
        if (arbiter?.IsLocked == true)
        {
            ViewerNativeMethods.SetCursor(IntPtr.Zero);
            return;
        }
        if (cursors is null || !cursors.HasCursor)
            return; // let Windows draw the default arrow until a remote shape arrives
        // Zero when the remote cursor is hidden (CursorPos / CursorShape Visible == false).
        ViewerNativeMethods.SetCursor(cursors.CurrentCursorHandle);
    }

    private bool HandleSetCursorMessage(ref Message m)
    {
        int hitTest = (int)((long)m.LParam & 0xFFFF);
        if (hitTest != ViewerNativeMethods.HTCLIENT)
            return false;
        if (!_takeoverActive)
            return false;
        if (!TryGetClientCursorPoint(out Point pt))
            return false;
        ContentRect content = VideoContentRect;
        if (content.IsEmpty)
            return false;
        if (pt.X < content.X || pt.Y < content.Y || pt.X >= content.Right || pt.Y >= content.Bottom)
            return false;

        bool locked = _mouseLockArbiter?.IsLocked ?? false;
        RemoteCursorManager? cursors = _cursorManager;
        if (locked)
        {
            ViewerNativeMethods.SetCursor(IntPtr.Zero);
            return true;
        }
        if (cursors is null || !cursors.HasCursor)
            return false; // no remote shape yet: default local arrow
        ViewerNativeMethods.SetCursor(cursors.CurrentCursorHandle);
        return true;
    }

    private bool TryGetClientCursorPoint(out Point point)
    {
        point = default;
        if (!IsHandleCreated)
            return false;
        if (!ViewerNativeMethods.GetCursorPos(out ViewerNativeMethods.Point screen))
            return false;
        if (!ViewerNativeMethods.ScreenToClient(Handle, ref screen))
            return false;
        point = new Point(screen.X, screen.Y);
        return true;
    }

    private void PostToUi(Action action)
    {
        if (_closing || !IsHandleCreated)
            return;
        try
        {
            BeginInvoke(action);
        }
        catch (InvalidOperationException)
        {
            // Window is closing / handle destroyed (ObjectDisposedException derives from this).
        }
    }

    private void OnRemoteCursorVisibilityChanged()
    {
        if (_closing)
            return;
        _rawMouse?.ApplyLockState();
        RefreshInputPresentation();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (!_started || _closing)
            return;
        _windowFocused = true;
        _keyboardRouter?.ResetState();
        ApplyTakeoverState();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (!_started || _closing)
            return;
        _windowFocused = false;
        SuspendTakeover("失焦");
        ApplyTakeoverState();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (_inputSender is not null || _keyboardHook is not null)
            SuspendTakeover("关闭");
        _mouseLockArbiter?.SetActive(false);
        _rawMouse?.ReleaseSystemLock();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            TeardownInputSubsystem();
        base.Dispose(disposing);
    }

    private void InitializeGraphics()
    {
        try
        {
            DisposeGraphics();
            ViewerGpu.CreateDevice(out ID3D11Device device, out ID3D11DeviceContext context, out string adapterName);
            _device = device;
            _context = context;
            _adapterName = adapterName;
            int width = Math.Max(2, ClientSize.Width);
            int height = Math.Max(2, ClientSize.Height);
            _renderer = new D3D11VideoRenderer(device, Handle, width, height);
        }
        catch (Exception ex)
        {
            _lastError = "图形初始化失败: " + ex.Message;
            DisposeGraphics();
        }
    }

    private void StartSession()
    {
        try
        {
            IPEndPoint endPoint = ViewerEndpoint.Resolve(_options.Host, _options.Port);
            var clientOptions = new ViewerClientOptions
            {
                Width = 1920,
                Height = 1080,
                Fps = (byte)Math.Clamp(_options.Fps, 1, 240),
                TargetBitrateKbps = (uint)Math.Clamp(_options.BitrateKbps, 500, 100000),
                AudioEnabled = _options.AudioEnabled,
                SecurityMode = _options.SecurityMode,
            };

            IAudioPlaybackSink? audioSink = null;
            if (_options.AudioEnabled)
            {
                try
                {
                    audioSink = AudioSinkFactory is not null ? AudioSinkFactory() : new WasapiAudioPlayer();
                }
                catch (Exception audioError)
                {
                    _lastError = "音频初始化失败: " + audioError.Message;
                }
            }
            _audioSink = audioSink;

            var client = new NativeStreamViewerClient(endPoint, _options.SessionId, _options.SessionKey, clientOptions);
            client.OnVideoFrame = OnVideoFrameReceived;
            client.OnFrameDropped = OnFrameDropped;
            client.OnAudioFrame = OnAudioFrameReceived;
            client.OnCursorPosition = position =>
            {
                LastCursorPosition = position;
                RemoteCursorManager? cursors = _cursorManager;
                SmartMouseLockArbiter? arbiter = _mouseLockArbiter;
                bool wasLocked = arbiter?.IsLocked ?? false;
                cursors?.ApplyCursorPosition(position);
                if (arbiter is not null)
                    arbiter.SetRemoteCursorVisible(position.Visible);
                bool nowLocked = arbiter?.IsLocked ?? false;
                bool visibilityChanged = _lastRemoteCursorVisible != position.Visible;
                _lastRemoteCursorVisible = position.Visible;
                RemoteCursorPosition?.Invoke(position);
                if (nowLocked != wasLocked)
                    PostToUi(OnRemoteCursorVisibilityChanged);
                else if (visibilityChanged)
                    PostToUi(RefreshCursorPresentation);
            };
            client.OnCursorShape = shape =>
            {
                LastCursorShape = shape;
                _cursorManager?.ApplyCursorShape(shape);
                RemoteCursorShape?.Invoke(shape);
                PostToUi(RefreshCursorPresentation);
            };
            _client = client;
            _connectStatus = "连接中…";
            Task.Run(async () =>
            {
                try
                {
                    await client.ConnectAsync().ConfigureAwait(false);
                    _connectStatus = null;
                }
                catch (Exception ex)
                {
                    _connectStatus = null;
                    _lastError = "连接失败: " + ex.Message;
                }
            });
        }
        catch (Exception ex)
        {
            _connectStatus = null;
            _lastError = "连接初始化失败: " + ex.Message;
        }
    }

    private void DisposeGraphics()
    {
        try
        {
            _renderer?.Dispose();
        }
        catch
        {
            // Ignore teardown errors.
        }
        _renderer = null;
        try
        {
            _context?.Dispose();
        }
        catch
        {
            // Ignore teardown errors.
        }
        _context = null;
        try
        {
            _device?.Dispose();
        }
        catch
        {
            // Ignore teardown errors.
        }
        _device = null;
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _closing = true;
        TeardownInputSubsystem();
        _uiTimer.Stop();

        // 1) Stop the network client first: no further video frames can be posted to the render thread.
        NativeStreamViewerClient? client = _client;
        _client = null;
        if (client is not null)
        {
            try
            {
                client.Dispose();
            }
            catch
            {
                // Ignore client teardown errors.
            }
        }

        // Stop the local audio render thread only after the network client can no longer call it.
        IAudioPlaybackSink? audioSink = _audioSink;
        _audioSink = null;
        if (audioSink is not null)
        {
            try
            {
                audioSink.Dispose();
            }
            catch
            {
                // Ignore audio playback teardown errors.
            }
        }

        ViewerHudForm? hud = _hud;
        _hud = null;
        if (hud is not null)
        {
            try
            {
                if (!hud.IsDisposed)
                    hud.Close();
                hud.Dispose();
            }
            catch
            {
                // Ignore HUD teardown errors.
            }
        }

        // 2) Wake the render thread and wait for it to exit before releasing any COM/D3D object it
        //    may still be decoding/rendering with.
        SignalRenderThread();
        bool renderThreadExited = true;
        Thread? renderThread = _renderThread;
        _renderThread = null;
        if (renderThread is not null && renderThread != Thread.CurrentThread)
        {
            try
            {
                renderThreadExited = renderThread.Join(2000);
            }
            catch
            {
                renderThreadExited = false;
            }
        }

        if (renderThreadExited)
        {
            try
            {
                _decoder?.Dispose();
            }
            catch
            {
                // Ignore decoder teardown errors.
            }
            _decoder = null;
            DisposeGraphics();
            try
            {
                _frameSignal.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }
        else
        {
            // The render thread is still alive and may be using the decoder, renderer, device,
            // immediate context or frame signal. Never dispose objects out from under it.
            _decoder = null;
            _renderer = null;
            _context = null;
            _device = null;
        }

        _uiTimer.Dispose();
        base.OnFormClosed(e);
    }

    private void SignalRenderThread()
    {
        try
        {
            _frameSignal.Set();
        }
        catch (ObjectDisposedException)
        {
            // Frame signal already released during teardown.
        }
    }

    // ---------------------------------------------------------------------
    // Window painting / input hooks
    // ---------------------------------------------------------------------

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // The swap chain owns the entire client area; never let GDI+ erase it.
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        // Intentionally empty: D3D11 FlipDiscard presents the only pixels.
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == ViewerNativeMethods.WM_SETCURSOR)
        {
            if (HandleSetCursorMessage(ref m))
                return;
        }
        else if (m.Msg == ViewerNativeMethods.WM_INPUT)
        {
            RawMouseInputController? raw = _rawMouse;
            if (raw is not null && raw.HandleMessage(m))
                return;
        }
        Func<Message, bool>? interceptor = NativeMessageInterceptor;
        if (interceptor is not null && interceptor(m))
            return;
        base.WndProc(ref m);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.F11)
        {
            ToggleFullscreen();
            return true;
        }
        if (keyData == Keys.Escape && _fullscreen)
        {
            SetFullscreen(false);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (_renderer is not null && IsHandleCreated && WindowState != FormWindowState.Minimized)
        {
            int width = ClientSize.Width;
            int height = ClientSize.Height;
            if (width >= 1 && height >= 1)
            {
                try
                {
                    _renderer.Resize(width, height);
                }
                catch (Exception ex)
                {
                    _lastError = "窗口缩放失败: " + ex.Message;
                }
            }
        }
        RepositionHud();
        if (_started && !_closing)
        {
            if (WindowState == FormWindowState.Minimized)
            {
                if (_windowFocused)
                {
                    _windowFocused = false;
                    SuspendTakeover("最小化");
                    ApplyTakeoverState();
                }
            }
            else
            {
                _rawMouse?.OnWindowGeometryChanged();
            }
        }
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        RepositionHud();
        if (_started && !_closing && WindowState != FormWindowState.Minimized)
            _rawMouse?.OnWindowGeometryChanged();
    }

    // ---------------------------------------------------------------------
    // HUD
    // ---------------------------------------------------------------------

    internal void RepositionHud()
    {
        ViewerHudForm? hud = _hud;
        if (hud is null || hud.IsDisposed || !IsHandleCreated)
            return;
        if (WindowState == FormWindowState.Minimized || !Visible)
            return;
        hud.PerformLayout();
        Size size = hud.Size;
        int x = Left + (Width - size.Width) / 2;
        int y = Top + 12;
        hud.Location = new Point(x, y);
    }

    internal void RefreshHud()
    {
        if (_closing || IsDisposed)
            return;

        ContentRect contentRect;
        lock (_contentGate)
            contentRect = _videoContentRect;
        if (contentRect != _publishedContentRect)
        {
            _publishedContentRect = contentRect;
            ContentRectChanged?.Invoke(contentRect);
        }

        NativeStreamViewerClient? client = _client;
        ViewerStats? stats = null;
        try
        {
            stats = client?.GetStats();
        }
        catch
        {
            stats = null;
        }

        string statsText;
        if (stats is null)
        {
            statsText = _lastError is not null ? "未连接" : "准备中…";
        }
        else if (!stats.Connected)
        {
            statsText = _connectStatus ?? "未连接";
        }
        else
        {
            string resolution = stats.Width > 0 && stats.Height > 0 ? $"{stats.Width}×{stats.Height}" : "--";
            string codec = string.Equals(stats.Codec, "hevc", StringComparison.OrdinalIgnoreCase) ? "HEVC" : "H.264";
            statsText = $"RTT {stats.RttMs:F1} ms | 解码 {stats.DecodeLatencyMs:F1} ms | 渲染 {stats.RenderLatencyMs:F1} ms | FPS {stats.Fps:F0} | {resolution} | {codec}";
            if (stats.DroppedFrames > 0)
                statsText += $" | 丢帧 {stats.DroppedFrames}";
            long audioLoss = stats.AudioLateDropped + stats.AudioOverflowDropped + stats.AudioUnderruns;
            if (audioLoss > 0)
                statsText += $" | 音频跳过 {audioLoss}";
        }

        ViewerHudForm? hud = _hud;
        if (hud is not null && !hud.IsDisposed)
        {
            hud.UpdateAudioState(_audioSink is not null, _audioSink?.Muted ?? false);
            if (stats is not null)
                hud.UpdateSecurityState(stats.IsEncrypted, stats.CurrentTargetBitrateKbps, stats.EstimatedLossPerMyriad);
            hud.UpdateContent(statsText, _hookStatusText, _lastError);
            RepositionHud();
        }
    }

    // ---------------------------------------------------------------------
    // Render pipeline (render thread)
    // ---------------------------------------------------------------------

    private void StartRenderThread()
    {
        _renderThread = new Thread(RenderLoop)
        {
            IsBackground = true,
            Name = "NexDesk.Stream.Viewer.Render",
        };
        _renderThread.Start();
    }

    private void OnVideoFrameReceived(ReadOnlySpan<byte> annexB, bool isKeyFrame, bool isHevc, uint timestampUs, uint frameId)
    {
        if (_closing)
            return;
        lock (_mailGate)
        {
            if (_spareBuffer.Length < annexB.Length)
                _spareBuffer = new byte[Math.Max(annexB.Length, 64 * 1024)];
            annexB.CopyTo(_spareBuffer);
            byte[] swap = _pendingBuffer;
            _pendingBuffer = _spareBuffer;
            _spareBuffer = swap;
            _pendingLength = annexB.Length;
            _pendingIsKeyFrame = isKeyFrame;
            _pendingIsHevc = isHevc;
            _pendingTimestampUs = timestampUs;
            _hasPendingFrame = true;
        }
        SignalRenderThread();
    }

    private void OnFrameDropped(uint frameId, bool needsKeyframe)
    {
        if (needsKeyframe)
            Interlocked.Exchange(ref _needsDecoderSync, 1);
    }

    private bool TakePendingFrame(out int length, out bool isKeyFrame, out bool isHevc, out uint timestampUs)
    {
        lock (_mailGate)
        {
            if (!_hasPendingFrame)
            {
                length = 0;
                isKeyFrame = false;
                isHevc = false;
                timestampUs = 0;
                return false;
            }
            byte[] swap = _renderBuffer;
            _renderBuffer = _pendingBuffer;
            _pendingBuffer = swap;
            length = _pendingLength;
            isKeyFrame = _pendingIsKeyFrame;
            isHevc = _pendingIsHevc;
            timestampUs = _pendingTimestampUs;
            _hasPendingFrame = false;
            return true;
        }
    }

    private void RenderLoop()
    {
        try
        {
            while (!_closing)
            {
                bool signaled;
                try
                {
                    signaled = _frameSignal.Wait(100);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                if (!signaled)
                    continue;
                try
                {
                    _frameSignal.Reset();
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                while (!_closing)
                {
                    if (!TakePendingFrame(out int length, out bool isKeyFrame, out bool isHevc, out uint timestampUs))
                        break;
                    RenderOneFrame(length, isKeyFrame, isHevc, timestampUs);
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // The viewer window was torn down while the render thread was waking up.
        }
    }

    private void RenderOneFrame(int length, bool isKeyFrame, bool isHevc, uint timestampUs)
    {
        ID3D11Device? device = _device;
        D3D11VideoRenderer? renderer = _renderer;
        if (device is null || renderer is null || _closing)
            return;

        try
        {
            VideoCodecKind codec = isHevc ? VideoCodecKind.Hevc : VideoCodecKind.H264;
            if (_decoder is null || _decoderCodec != codec)
            {
                _decoder?.Dispose();
                _decoder = null;
                renderer.ClearInputViewCache();
                NativeStreamViewerClient? activeClient = _client;
                _decoder = new HardwareVideoDecoder(device, codec, new HardwareDecoderOptions
                {
                    Width = activeClient?.NegotiatedWidth ?? 0,
                    Height = activeClient?.NegotiatedHeight ?? 0,
                    Fps = activeClient is not null && activeClient.NegotiatedFps > 0 ? activeClient.NegotiatedFps : 60,
                });
                _decoderCodec = codec;
            }
            if (Interlocked.Exchange(ref _needsDecoderSync, 0) != 0)
                _decoder.RequireKeyframe();

            var data = new ReadOnlySpan<byte>(_renderBuffer, 0, length);
            DecodedVideoFrame? frame = _decoder.Decode(data, timestampUs, isKeyFrame);
            if (frame is not null)
            {
                try
                {
                    renderer.RenderFrame(frame);
                }
                finally
                {
                    frame.Dispose();
                }
                PublishContentRect(renderer.ContentRect);
            }
            while (_decoder.TryDequeueFrame(out DecodedVideoFrame? extra) && extra is not null)
            {
                try
                {
                    renderer.RenderFrame(extra);
                }
                finally
                {
                    extra.Dispose();
                }
                PublishContentRect(renderer.ContentRect);
            }
            _client?.ReportPipelineStats(
                _decoder.DecoderName,
                _decoder.UsesGpuSurface,
                _decoder.LastDecodeLatencyMs,
                renderer.LastRenderLatencyMs,
                _decoder.Width,
                _decoder.Height,
                _decoder.SkippedNonKeyFrames);
        }
        catch (Exception ex)
        {
            _lastError = "解码/渲染错误: " + ex.Message;
            try
            {
                _decoder?.Dispose();
            }
            catch
            {
                // Ignore decoder teardown errors during recovery.
            }
            _decoder = null;
            renderer.ClearInputViewCache();
            _client?.RequestKeyframeThrottled(KeyframeRequestReason.DecoderReset);
        }
    }

    private void PublishContentRect(ContentRect contentRect)
    {
        lock (_contentGate)
            _videoContentRect = contentRect;
    }
}
