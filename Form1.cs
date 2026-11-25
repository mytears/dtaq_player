using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

namespace dtaq_player
{
    public partial class Form1 : Form
    {
        private readonly PlayerSettings _settings;
        private readonly Panel _webHost;
        private readonly Timer _topTimer;
        private readonly Queue<string> _pendingMessages = new Queue<string>();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private StaticWebServer _server;
        private UdpTransport _udp;
        private CoreWebView2Controller _controller;
        private CoreWebView2 _web;
        private bool _pageReady;
        private bool _stopping;
        private const int PendingLimit = 1024;

        public Form1()
        {
            // Keep the Visual Studio WinForms designer independent of config.ini.
            InitializeComponent();
        }

        internal Form1(PlayerSettings settings)
            : this()
        {
            _settings = settings;
            Text = "dtaq_player";
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            BackColor = Color.Black;
            StartPosition = FormStartPosition.Manual;
            FormBorderStyle = settings.Fullscreen ? FormBorderStyle.None : FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            AutoScaleMode = AutoScaleMode.None;
            TopMost = settings.AlwaysTop;
            SetBounds(settings.Left, settings.Top, settings.Width, settings.Height);
            _webHost = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black, TabStop = true };
            _webHost.Resize += (sender, args) => ResizeWebView();
            _webHost.GotFocus += (sender, args) =>
            {
                if (_controller != null && !_stopping) _controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
            };
            Controls.Add(_webHost);
            _topTimer = new Timer(components) { Interval = 1000 };
            _topTimer.Tick += (sender, args) => MaintainTopMost();
        }

        protected override async void OnShown(EventArgs args)
        {
            base.OnShown(args);
            if (_settings == null) return;
            try
            {
                ApplyPhysicalBounds(_settings.Left, _settings.Top);
                _server = new StaticWebServer(Path.Combine(AppPaths.BaseDirectory, "htdocs"), _settings.WebPort);
                _server.Start();
                _udp = new UdpTransport(_settings.UdpPort, _settings.UdpTargetIP);
                _udp.MessageReceived += ReceiveUdpMessage;
                if (_settings.UdpReceive) _udp.StartReceiving();
                PlayerLog.Write("시작: webPort=" + _settings.WebPort + ", udpPort=" + _settings.UdpPort
                    + ", udpReceive=" + _settings.UdpReceive
                    + ", udPTargetIP=" + (_settings.UdpTargetIP == null ? "(없음)" : _settings.UdpTargetIP.ToString()));

                var options = new CoreWebView2EnvironmentOptions
                {
                    AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required"
                };
                CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(null,
                    Path.Combine(AppPaths.DataDirectory, "WebView2"), options);
                if (_stopping) return;
                CoreWebView2Controller controller = await environment.CreateCoreWebView2ControllerAsync(_webHost.Handle);
                if (_stopping) { controller.Close(); return; }
                _controller = controller;
                _web = controller.CoreWebView2;
                // Host the controller directly: WinForms' WebView2 wrapper would
                // otherwise replace these values when Windows DPI changes.
                controller.BoundsMode = CoreWebView2BoundsMode.UseRawPixels;
                controller.ShouldDetectMonitorScaleChanges = false;
                controller.RasterizationScale = 1.0;
                controller.ZoomFactor = _settings.WebViewZoom;
                controller.IsVisible = true;
                controller.ZoomFactorChanged += (sender, e) =>
                {
                    if (!_stopping && Math.Abs(controller.ZoomFactor - _settings.WebViewZoom) > 0.000001)
                        controller.ZoomFactor = _settings.WebViewZoom;
                };
                controller.AcceleratorKeyPressed += (sender, e) =>
                {
                    if (e.VirtualKey == 0x73 && NativeMethods.GetKeyState(0x12) < 0
                        && (e.KeyEventKind == CoreWebView2KeyEventKind.KeyDown || e.KeyEventKind == CoreWebView2KeyEventKind.SystemKeyDown))
                    {
                        e.Handled = true;
                        BeginInvoke(new Action(Close));
                    }
                };
                _web.Settings.IsZoomControlEnabled = false;
                _web.Settings.IsPinchZoomEnabled = false;
                _web.Settings.AreHostObjectsAllowed = false;
                _web.WebMessageReceived += OnWebMessage;
                _web.NavigationStarting += (sender, e) =>
                {
                    if (!IsPlayerOrigin(e.Uri)) { e.Cancel = true; return; }
                    _pageReady = false;
                };
                _web.NewWindowRequested += (sender, e) =>
                {
                    e.Handled = true;
                    if (IsPlayerOrigin(e.Uri)) _web.Navigate(e.Uri);
                };
                _web.NavigationCompleted += (sender, e) =>
                {
                    _pageReady = e.IsSuccess && IsPlayerOrigin(_web.Source);
                    if (!_pageReady)
                    {
                        PlayerLog.Write("페이지 로딩 실패: " + e.WebErrorStatus);
                        return;
                    }
                    while (_pendingMessages.Count > 0) PostReceived(_pendingMessages.Dequeue());
                };
                _web.ProcessFailed += (sender, e) =>
                    PlayerLog.Write("WebView2 프로세스 오류: " + e.ProcessFailedKind + ", " + e.Reason);
                string bridge;
                using (var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("dtaq_player.WebBridge.js")))
                    bridge = reader.ReadToEnd();
                await _web.AddScriptToExecuteOnDocumentCreatedAsync(bridge.Replace("__PLAYER_ORIGIN__", "http://127.0.0.1:" + _settings.WebPort));
                if (_stopping) return;
                ResizeWebView();
                _web.Navigate("http://127.0.0.1:" + _settings.WebPort + "/index.html");
                controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
                if (_settings.AlwaysTop)
                {
                    MaintainTopMost();
                    _topTimer.Start();
                }
            }
            catch (Exception error)
            {
                if (_stopping) return;
                PlayerLog.Write("플레이어 초기화 실패", error);
                string message = error is WebView2RuntimeNotFoundException
                    ? "WebView2 Runtime이 설치되어 있지 않습니다. 수동으로 설치한 다음 다시 실행하세요."
                    : error.Message;
                MessageBox.Show(this, message + "\r\n\r\n로그: " + PlayerLog.FilePath,
                    "dtaq_player", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
            }
        }

        private bool IsPlayerOrigin(string source)
        {
            Uri uri;
            return Uri.TryCreate(source, UriKind.Absolute, out uri) && uri.Scheme == "http"
                && uri.Host == "127.0.0.1" && uri.Port == _settings.WebPort;
        }

        private async void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            if (_stopping || !IsPlayerOrigin(args.Source)) return;
            try
            {
                var data = _json.DeserializeObject(args.WebMessageAsJson) as Dictionary<string, object>;
                object type, value;
                if (data == null || !data.TryGetValue("type", out type) || !Equals(type, "udp-send")
                    || !data.TryGetValue("value", out value) || !(value is string)) return;
                string message = (string)value;
                if (!message.StartsWith("SEND|", StringComparison.Ordinal)) return;
                await _udp.SendAsync(message.Substring(5));
            }
            catch (Exception error)
            {
                if (_stopping) return;
                PlayerLog.Write("UDP 송신 실패", error);
                if (_web != null && IsPlayerOrigin(_web.Source))
                    _web.PostWebMessageAsJson(_json.Serialize(new { type = "udp-error", value = error.Message }));
            }
        }

        private void ReceiveUdpMessage(string message)
        {
            if (_stopping || !IsHandleCreated) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (_stopping) return;
                    if (_pageReady) PostReceived(message);
                    else
                    {
                        if (_pendingMessages.Count == PendingLimit)
                        {
                            _pendingMessages.Dequeue();
                            PlayerLog.Write("웹 준비 대기 큐가 가득 차 가장 오래된 UDP 메시지를 제거했습니다.");
                        }
                        _pendingMessages.Enqueue(message);
                    }
                }));
            }
            catch (InvalidOperationException) { } // The window can be closing.
        }

        private void PostReceived(string message)
        {
            if (_web != null && !_stopping && IsPlayerOrigin(_web.Source))
                _web.PostWebMessageAsJson(_json.Serialize(new { type = "udp-receive", value = message }));
        }

        private void ResizeWebView()
        {
            if (_controller == null || _stopping) return;
            _controller.Bounds = new Rectangle(Point.Empty, _webHost.ClientSize);
            _controller.NotifyParentWindowPositionChanged();
        }

        protected override void OnLocationChanged(EventArgs e)
        {
            base.OnLocationChanged(e);
            if (_controller != null && !_stopping) _controller.NotifyParentWindowPositionChanged();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (_controller != null && !_stopping) _controller.IsVisible = Visible;
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == NativeMethods.WmDpiChanged && _settings != null)
            {
                NativeMethods.Rect before;
                NativeMethods.GetWindowRect(Handle, out before);
                base.WndProc(ref message);
                ApplyPhysicalBounds(before.Left, before.Top);
                ResizeWebView();
                return;
            }
            base.WndProc(ref message);
        }

        private void ApplyPhysicalBounds(int left, int top)
        {
            NativeMethods.SetWindowPos(Handle, IntPtr.Zero, left, top, _settings.Width, _settings.Height,
                NativeMethods.NoActivate | 0x0004 /* SWP_NOZORDER */);
        }

        private void MaintainTopMost()
        {
            if (!_stopping && _settings.AlwaysTop && WindowState != FormWindowState.Minimized)
                NativeMethods.SetWindowPos(Handle, NativeMethods.TopMost, 0, 0, 0, 0,
                    NativeMethods.NoMove | NativeMethods.NoSize | NativeMethods.NoActivate);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            StopPlayer();
            base.OnFormClosed(e);
        }

        private void StopPlayer()
        {
            if (_stopping) return;
            _stopping = true;
            if (_topTimer != null) _topTimer.Stop();
            if (_udp != null) { _udp.MessageReceived -= ReceiveUdpMessage; _udp.Dispose(); }
            if (_server != null) _server.Dispose();
            if (_controller != null)
            {
                try { _controller.Close(); }
                catch (COMException error) { PlayerLog.Write("WebView2 종료 오류", error); }
                _controller = null;
                _web = null;
            }
            _pendingMessages.Clear();
        }
    }
}
