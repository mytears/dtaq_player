using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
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
        private readonly Timer _receiveTimer;
        private readonly object _pendingSync = new object();
        private readonly Queue<string> _pendingMessages = new Queue<string>();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private StaticWebServer _server;
        private UdpTransport _udp;
        private CoreWebView2Controller _controller;
        private CoreWebView2 _web;
        private bool _pageReady;
        private volatile bool _stopping;
        private bool _recovering;
        private ulong _activeNavigationId;
        private int _droppedPendingCount;
        private DateTime _lastDropLogUtc;
        private int _recoveryAttempts;
        private DateTime _recoveryWindowStartUtc;
        private const int PendingLimit = 1024;
        private const int ReceiveBatchSize = 64;
        private const int MaxRecoveryAttempts = 5;
        private static readonly TimeSpan RecoveryWindow = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan DropLogInterval = TimeSpan.FromSeconds(10);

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
            // A UI timer yields to input/paint between batches. Repeated
            // BeginInvoke calls can fill (or continuously drain) the UI queue.
            _receiveTimer = new Timer(components) { Interval = 16 };
            _receiveTimer.Tick += (sender, args) => FlushPendingMessages();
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
                _receiveTimer.Start();
                if (_settings.UdpReceive) _udp.StartReceiving();
                PlayerLog.Write("시작: webPort=" + _settings.WebPort + ", udpPort=" + _settings.UdpPort
                    + ", udpReceive=" + _settings.UdpReceive
                    + ", udPTargetIP=" + (_settings.UdpTargetIP == null ? "(없음)" : _settings.UdpTargetIP.ToString()));

                var options = new CoreWebView2EnvironmentOptions
                {
                    AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required --disable-direct-composition"
                };
                await InitializeWebViewAsync(options);
                if (_stopping) return;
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

        private async Task InitializeWebViewAsync(CoreWebView2EnvironmentOptions options = null)
        {
            if (options == null)
            {
                options = new CoreWebView2EnvironmentOptions
                {
                    AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required --disable-direct-composition"
                };
            }
            CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(null,
                Path.Combine(AppPaths.DataDirectory, "WebView2"), options);
            if (_stopping) return;
            CoreWebView2Controller controller = await environment.CreateCoreWebView2ControllerAsync(_webHost.Handle);
            if (_stopping) { controller.Close(); return; }
            _controller = controller;
            _web = controller.CoreWebView2;
            _pageReady = false;
            _activeNavigationId = 0;
            // Host the controller directly: WinForms' WebView2 wrapper would
            // otherwise replace these values when Windows DPI changes.
            controller.BoundsMode = CoreWebView2BoundsMode.UseRawPixels;
            controller.ShouldDetectMonitorScaleChanges = false;
            controller.RasterizationScale = 1.0;
            controller.ZoomFactor = _settings.WebViewZoom;
            controller.IsVisible = true;
            controller.ZoomFactorChanged += (sender, e) =>
            {
                if (!_stopping && _controller == controller
                    && Math.Abs(controller.ZoomFactor - _settings.WebViewZoom) > 0.000001)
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
            _web.Settings.AreDefaultContextMenusEnabled = false;
            _web.Settings.IsStatusBarEnabled = false;
            _web.WebMessageReceived += OnWebMessage;
            _web.NavigationStarting += (sender, e) =>
            {
                if (!IsPlayerOrigin(e.Uri)) { e.Cancel = true; return; }
                _activeNavigationId = e.NavigationId;
                _pageReady = false;
            };
            _web.NewWindowRequested += (sender, e) =>
            {
                e.Handled = true;
                if (IsPlayerOrigin(e.Uri)) _web.Navigate(e.Uri);
            };
            _web.NavigationCompleted += (sender, e) =>
            {
                if (e.NavigationId != _activeNavigationId) return;
                if (e.IsSuccess)
                {
                    _pageReady = IsPlayerOrigin(_web.Source);
                    if (_pageReady) FlushPendingMessages();
                    return;
                }
                PlayerLog.Write("페이지 로딩 실패: " + e.WebErrorStatus);
                if (e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled && IsPlayerOrigin(_web.Source))
                {
                    _pageReady = true;
                    FlushPendingMessages();
                }
                else
                {
                    _pageReady = false;
                }
            };
            _web.ProcessFailed += OnProcessFailed;
            string bridge;
            using (var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("dtaq_player.WebBridge.js")))
                bridge = reader.ReadToEnd();
            await _web.AddScriptToExecuteOnDocumentCreatedAsync(bridge
                .Replace("__PLAYER_ORIGIN__", "http://127.0.0.1:" + _settings.WebPort)
                .Replace("__PLAYER_SETTINGS__", _json.Serialize(new { targetUrl = _settings.TargetUrl })));
            if (_stopping) return;
            ResizeWebView();
            _web.Navigate("http://127.0.0.1:" + _settings.WebPort + "/index.html");
            controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
        }

        private async void OnProcessFailed(object sender, CoreWebView2ProcessFailedEventArgs e)
        {
            if (_stopping) return;
            PlayerLog.Write("WebView2 프로세스 오류: " + e.ProcessFailedKind + ", " + e.Reason);
            if (_recovering) return;
            bool browserExited = e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited;
            bool renderFailed = e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited
                || e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive;
            if (!browserExited && !renderFailed) return;

            DateTime now = DateTime.UtcNow;
            if (now - _recoveryWindowStartUtc > RecoveryWindow)
            {
                _recoveryWindowStartUtc = now;
                _recoveryAttempts = 0;
            }
            if (_recoveryAttempts >= MaxRecoveryAttempts)
            {
                PlayerLog.Write("WebView2 자동 복구 한도를 초과하여 복구를 중단했습니다.");
                return;
            }
            _recoveryAttempts++;
            _recovering = true;
            _pageReady = false;
            try
            {
                if (browserExited)
                {
                    CloseWebViewController();
                    await Task.Delay(1000);
                    if (_stopping || IsDisposed) return;
                    await InitializeWebViewAsync();
                    PlayerLog.Write("WebView2 브라우저 프로세스 복구 완료");
                }
                else if (_web != null)
                {
                    await Task.Delay(500);
                    if (_stopping || IsDisposed || _web == null) return;
                    _web.Reload();
                    PlayerLog.Write("WebView2 렌더러 페이지 새로고침 요청");
                }
            }
            catch (Exception error)
            {
                if (!_stopping) PlayerLog.Write("WebView2 복구 실패", error);
            }
            finally
            {
                _recovering = false;
            }
        }

        private void CloseWebViewController()
        {
            if (_controller == null) return;
            try { _controller.Close(); }
            catch (COMException error) { PlayerLog.Write("WebView2 종료 오류", error); }
            _controller = null;
            _web = null;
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
                TryPostWebMessage(new { type = "udp-error", value = error.Message });
            }
        }

        private void ReceiveUdpMessage(string message)
        {
            lock (_pendingSync)
            {
                if (_stopping) return;
                if (_pendingMessages.Count >= PendingLimit)
                {
                    _pendingMessages.Dequeue();
                    _droppedPendingCount++;
                }
                _pendingMessages.Enqueue(message);
            }
        }

        private void FlushPendingMessages()
        {
            if (_stopping) return;
            int dropped = 0;
            lock (_pendingSync)
            {
                DateTime now = DateTime.UtcNow;
                if (_droppedPendingCount > 0 && now - _lastDropLogUtc >= DropLogInterval)
                {
                    dropped = _droppedPendingCount;
                    _droppedPendingCount = 0;
                    _lastDropLogUtc = now;
                }
            }
            if (dropped > 0)
                PlayerLog.Write("UDP 수신 대기 큐 초과로 오래된 메시지 " + dropped + "개를 제거했습니다.");
            for (int i = 0; i < ReceiveBatchSize && _pageReady && !_stopping; i++)
            {
                string message;
                lock (_pendingSync)
                {
                    if (_pendingMessages.Count == 0) break;
                    message = _pendingMessages.Dequeue();
                }
                // WebView2 and logging must not hold up the receive thread.
                PostReceived(message);
            }
        }

        private void PostReceived(string message)
        {
            TryPostWebMessage(new { type = "udp-receive", value = message });
        }

        private void TryPostWebMessage(object payload)
        {
            if (_web == null || _stopping) return;
            try
            {
                if (IsPlayerOrigin(_web.Source))
                    _web.PostWebMessageAsJson(_json.Serialize(payload));
            }
            catch (Exception error)
            {
                if (!_stopping) PlayerLog.Write("웹 메시지 전달 오류", error);
            }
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
            if (!_stopping && _settings.AlwaysTop && WindowState != FormWindowState.Minimized
                && NativeMethods.IsWindowEnabled(Handle))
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
            lock (_pendingSync)
            {
                if (_stopping) return;
                _stopping = true;
                _pendingMessages.Clear();
                _droppedPendingCount = 0;
            }
            if (_topTimer != null) _topTimer.Stop();
            if (_receiveTimer != null) _receiveTimer.Stop();
            if (_udp != null) { _udp.MessageReceived -= ReceiveUdpMessage; _udp.Dispose(); }
            if (_server != null) _server.Dispose();
            CloseWebViewController();
        }
    }
}
