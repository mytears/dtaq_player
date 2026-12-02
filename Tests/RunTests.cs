using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace dtaq_player
{
    // Tests compile the network/configuration classes directly; production
    // deployment tests below execute the real, embedded-assembly application.
    internal static class PlayerLog
    {
        public static void Write(string message, Exception error = null)
        {
            Console.WriteLine("  log: " + message);
        }
    }

    internal static class TestRunner
    {
        private static int _passed;
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly string Root = Path.Combine(Path.GetTempPath(), "dtaq-player-tests-" + Guid.NewGuid().ToString("N"));

        private static int Main(string[] args)
        {
            Directory.CreateDirectory(Root);
            Console.WriteLine("Test workspace: " + Root);
            try
            {
                RunAsync(args[0]).GetAwaiter().GetResult();
                Console.WriteLine("PASS: " + _passed + " checks");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }

        private static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception("FAIL: " + name);
            _passed++;
            Console.WriteLine("PASS: " + name);
        }

        private static async Task RunAsync(string executable)
        {
            TestSettings();
            await TestHttpAsync();
            await TestUdpAsync();
            await TestDeploymentAsync(executable);
        }

        private static void TestSettings()
        {
            string path = Path.Combine(Root, "settings.ini");
            File.WriteAllText(path, "[SERVER]\nwebPort=4444\nudpPort=5555\nudpReceive=false\nudPTargetIP=127.0.0.1\n[PLAYER]\nleft=-1920\nwebViewZoom=0.5\n", Encoding.UTF8);
            CultureInfo previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
                PlayerSettings settings = PlayerSettings.Load(path);
                Check(settings.WebViewZoom == 0.5 && settings.Left == -1920 && !settings.UdpReceive
                    && settings.UdpTargetIP.Equals(IPAddress.Loopback), "INI: invariant zoom, negative monitor position, unicast target");
            }
            finally { CultureInfo.CurrentCulture = previous; }
            File.WriteAllText(path, "[SERVER]\nwebPort=4444\nudpPort=5555\nudpReceive=true\n");
            Check(PlayerSettings.Load(path).UdpTargetIP == null, "INI: receiver does not need sender IP");
            foreach (string invalid in new[] {
                "[SERVER]\nwebPort=0\nudpPort=5555", "[SERVER]\nwebPort=4444\nudpPort=",
                "[SERVER]\nwebPort=4444\nudpPort=5555\nudpReceive=maybe",
                "[SERVER]\nwebPort=4444\nudpPort=5555\nudpReceive=false",
                "[SERVER]\nwebPort=4444\nudpPort=5555\nudpReceive=false\nudPTargetIP=255.255.255.255",
                "[SERVER]\nwebPort=4444\nudpPort=5555\nudpReceive=false\nudPTargetIP=not-an-ip",
                "[SERVER]\nwebPort=4444\nudpPort=5555\nudpReceive=false\nudPTargetIP=192.168.1",
                "[SERVER]\nwebPort=4444\nudpPort=5555\nudpReceive=false\nudPTargetIP=192.168.0.020",
                "[SERVER]\nwebPort=4444\nudpPort=5555\nudpReceive=false\nudPTargetIP=0.1.2.3",
                "[SERVER]\nwebPort=4444\nudpPort=5555\nudpReceive=false\nudPTargetIP=224.0.0.1",
                "[SERVER]\nwebPort=4444\nudpPort=5555\nudPTargetIP=127.0.0.1\n[PLAYER]\nwebViewZoom=NaN",
                "[SERVER]\nwebPort=4444\nwebPort=4445\nudpPort=5555\nudPTargetIP=127.0.0.1" })
            {
                File.WriteAllText(path, invalid);
                bool failed = false;
                try { PlayerSettings.Load(path); }
                catch (FormatException) { failed = true; }
                Check(failed, "INI: reject invalid or duplicated setting");
            }
        }

        private static int FreeTcpPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static int FreeUdpPort()
        {
            using (var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)))
                return ((IPEndPoint)udp.Client.LocalEndPoint).Port;
        }

        private static async Task TestHttpAsync()
        {
            string root = Path.Combine(Root, "http", "htdocs");
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "index.html"), "<h1>hello</h1>");
            File.WriteAllText(Path.Combine(Root, "http", "secret.txt"), "secret");
            byte[] media = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
            File.WriteAllBytes(Path.Combine(root, "movie.mp4"), media);
            File.WriteAllBytes(Path.Combine(root, "empty.mp4"), new byte[0]);
            File.WriteAllText(Path.Combine(root, "한 글.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>", Encoding.UTF8);
            foreach (string extension in new[] { "pdf", "json", "png", "woff2", "webm", "ogg", "vtt", "unknown" })
                File.WriteAllBytes(Path.Combine(root, "file." + extension), media);
            int port = FreeTcpPort();
            using (var server = new StaticWebServer(root, port))
            {
                server.Start();
                Response response = await Request(port, "GET", "/");
                Check(response.Status == 200 && Encoding.UTF8.GetString(response.Body) == "<h1>hello</h1>", "HTTP: document root index");
                response = await Request(port, "GET", "/movie.mp4");
                Check(response.Body.SequenceEqual(media) && response.Headers["Content-Type"] == "video/mp4", "HTTP: binary MP4 is byte-exact");
                string etag = response.Headers["ETag"];
                response = await Request(port, "HEAD", "/movie.mp4");
                Check(response.Status == 200 && response.Body.Length == 0 && response.Headers["Content-Length"] == "256", "HTTP: HEAD reports size without body");
                foreach (var range in new[] { new { Value = "bytes=10-19", First = 10, Count = 10 },
                    new { Value = "bytes=250-", First = 250, Count = 6 }, new { Value = "bytes=-4", First = 252, Count = 4 },
                    new { Value = "bytes=250-999", First = 250, Count = 6 } })
                {
                    response = await Request(port, "GET", "/movie.mp4", "Range: " + range.Value);
                    Check(response.Status == 206 && response.Body.SequenceEqual(media.Skip(range.First).Take(range.Count)), "HTTP: " + range.Value);
                }
                response = await Request(port, "GET", "/movie.mp4", "Range: bytes=999-");
                Check(response.Status == 416 && response.Headers["Content-Range"] == "bytes */256", "HTTP: unsatisfiable range");
                response = await Request(port, "GET", "/movie.mp4", "Range: bytes=0-1,4-5");
                Check(response.Status == 200 && response.Body.SequenceEqual(media), "HTTP: multipart range falls back to full response");
                response = await Request(port, "GET", "/empty.mp4", "Range: bytes=0-");
                Check(response.Status == 416, "HTTP: range on empty file");
                response = await Request(port, "GET", "/movie.mp4", "If-None-Match: " + etag);
                Check(response.Status == 304 && response.Body.Length == 0, "HTTP: ETag cache validation");
                response = await Request(port, "GET", "/movie.mp4", "Accept: */*\r\nAccept: video/mp4\r\nIf-None-Match: \"other\"\r\nIf-None-Match: " + etag);
                Check(response.Status == 304 && response.Body.Length == 0, "HTTP: duplicate multi-value headers combined");
                response = await Request(port, "GET", "/movie.mp4", "Range: bytes=0-1\r\nRange: bytes=2-3");
                Check(response.Status == 400, "HTTP: duplicate single-value header rejected");
                response = await Request(port, "GET", "/movie.mp4", "Range: bytes=0-3\r\nIf-Range: \"old\"");
                Check(response.Status == 200 && response.Body.Length == 256, "HTTP: stale If-Range requests full file");
                response = await Request(port, "GET", "/" + Uri.EscapeDataString("한 글.svg") + "?v=1");
                Check(response.Status == 200 && response.Headers["Content-Type"] == "image/svg+xml", "HTTP: Korean / space / query path and SVG type");
                foreach (var item in new[] { new { Ext = "pdf", Type = "application/pdf" }, new { Ext = "json", Type = "application/json" },
                    new { Ext = "png", Type = "image/png" }, new { Ext = "woff2", Type = "font/woff2" },
                    new { Ext = "webm", Type = "video/webm" }, new { Ext = "ogg", Type = "audio/ogg" },
                    new { Ext = "vtt", Type = "text/vtt" }, new { Ext = "unknown", Type = "application/octet-stream" } })
                {
                    response = await Request(port, "GET", "/file." + item.Ext);
                    Check(response.Status == 200 && response.Headers["Content-Type"].StartsWith(item.Type), "HTTP: MIME " + item.Ext);
                }
                foreach (string invalid in new[] { "/../secret.txt", "/%2e%2e/secret.txt", "/%5c..%5csecret.txt", "/movie.mp4:stream" })
                {
                    response = await Request(port, "GET", invalid);
                    Check(response.Status == 403, "HTTP: reject traversal " + invalid);
                }
                response = await Request(port, "GET", "/missing.json");
                Check(response.Status == 404, "HTTP: missing file");
                response = await Request(port, "POST", "/");
                Check(response.Status == 405, "HTTP: unsupported method");
                Response[] simultaneous = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Request(port, "GET", "/movie.mp4", "Range: bytes=0-7")));
                Check(simultaneous.All(r => r.Status == 206 && r.Body.Length == 8), "HTTP: concurrent media requests");
            }
            using (var restarted = new StaticWebServer(root, port))
            {
                restarted.Start();
                Check((await Request(port, "GET", "/")).Status == 200, "HTTP: port released on shutdown");
            }
        }

        private static async Task TestUdpAsync()
        {
            int port = FreeUdpPort();
            var messages = new List<string>();
            using (var receiver = new UdpTransport(port, IPAddress.Loopback))
            using (var sender = new UdpTransport(port, IPAddress.Loopback))
            {
                receiver.MessageReceived += text => { lock (messages) messages.Add(text); };
                receiver.StartReceiving();
                string payload = "한글|\"따옴표\"\\경로\n줄바꿈 😀";
                await sender.SendAsync(payload);
                await Until(() => { lock (messages) return messages.Contains(payload); }, "UDP unicast on same PC");
                Check(true, "UDP: raw UTF-8 payload including pipes / quotes / newline / emoji");
                using (var noTarget = new UdpTransport(port, null))
                {
                    bool missingTarget = false;
                    try { await noTarget.SendAsync("no-target"); }
                    catch (InvalidOperationException) { missingTarget = true; }
                    Check(missingTarget, "UDP: receiver without target cannot broadcast on send");
                }
                int before;
                lock (messages) before = messages.Count;
                await receiver.SendAsync("self-message");
                await Task.Delay(250);
                Check(messages.Count == before, "UDP: a receiving instance ignores its own outgoing message");
                using (var other = new UdpTransport(port, null))
                {
                    bool blocked = false;
                    try { other.StartReceiving(); }
                    catch (IOException) { blocked = true; }
                    Check(blocked, "UDP: duplicate receiver port reports conflict");
                }
                bool oversized = false;
                try { await sender.SendAsync(new string('a', 65508)); }
                catch (ArgumentException) { oversized = true; }
                Check(oversized, "UDP: oversized datagram rejected");
            }
            using (var next = new UdpTransport(port, null))
            {
                next.StartReceiving();
                Check(true, "UDP: receive port released on shutdown");
            }
        }

        private static async Task TestDeploymentAsync(string executable)
        {
            using (var reports = new ReportServer())
            {
                int udpPort = FreeUdpPort(), receiverPort = FreeTcpPort(), senderPort = FreeTcpPort();
                string receiverDir = CreateDeployment(executable, "receiver", receiverPort, udpPort, true, reports.Port);
                string senderDir = CreateDeployment(executable, "sender", senderPort, udpPort, false, reports.Port);
                Check(!Directory.Exists(Path.Combine(receiverDir, "runtimes")) && Directory.GetFiles(receiverDir, "*.dll").Length == 0,
                    "Deployment: no runtimes folder or external managed/native DLLs");
                Process receiver = null, sender = null;
                try
                {
                    receiver = Launch(receiverDir);
                    await Until(() => reports.Has("receiver", "ready"), "receiver WebView2 ready");
                    var metrics = reports.Find("receiver", "ready");
                    Check(Equals(metrics["targetUrl"], "https://example.com/ai?q=a=b&lang=ko"),
                        "WebView2: EXE-relative PLAYER.targetUrl injected before page scripts");
                    Check(Convert.ToInt32(metrics["width"]) == 1920 && Convert.ToInt32(metrics["height"]) == 1080
                        && Math.Abs(Convert.ToDouble(metrics["dpr"], CultureInfo.InvariantCulture) - 0.5) < 0.001,
                        "WebView2: 960x540 physical borderless window displays 1920x1080 CSS px at zoom 0.5");
                    string early = "before SetRevMsg exists";
                    using (var raw = new UdpClient())
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes(early);
                        await raw.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, udpPort));
                    }
                    await Until(() => reports.HasMessage("receiver", early), "queued UDP before web callback ready");
                    Check(true, "WebView2: UDP queued until delayed SetRevMsg is assigned");
                    sender = Launch(senderDir);
                    await Until(() => reports.Has("sender", "ready"), "sender WebView2 ready");
                    foreach (string payload in Payloads)
                        await Until(() => reports.HasMessage("receiver", payload), "end-to-end payload " + payload);
                    await Task.Delay(250);
                    Check(Payloads.All(p => reports.CountMessage("receiver", p) == 1), "Two EXEs: SetUDPMsg -> unicast -> SetRevMsg exactly once");
                    Check(!reports.Has("sender", "received"), "Two EXEs: udpReceive=false never invokes sender SetRevMsg");
                    Check(!reports.Has("receiver", "injected"), "WebView2: received strings remain data, not executable script");
                    Check(!reports.Has("receiver", "error") && !reports.Has("sender", "error"), "WebView2: no JavaScript / bridge error");
                    Check(!receiver.HasExited && !sender.HasExited, "Two EXEs run concurrently with distinct webPort values");
                }
                finally
                {
                    Stop(sender);
                    Stop(receiver);
                }
            }
        }

        private static readonly string[] Payloads = { "안녕하세요|\"따옴표\"\\경로\n줄바꿈 😀", "", "\");window.injected=true;//</script>", "MSG|AI|https://example.com/ai?q=a=b&lang=ko" };

        private static string CreateDeployment(string executable, string id, int webPort, int udpPort, bool receive, int reportPort)
        {
            string directory = Path.Combine(Root, id);
            Directory.CreateDirectory(Path.Combine(directory, "htdocs"));
            File.Copy(executable, Path.Combine(directory, "dtaq_player.exe"));
            File.Copy(executable + ".config", Path.Combine(directory, "dtaq_player.exe.config"));
            File.WriteAllText(Path.Combine(directory, "config.ini"), "[SERVER]\nwebPort=" + webPort + "\nudpPort=" + udpPort
                + "\nudpReceive=" + receive.ToString().ToLowerInvariant()
                + (receive ? "" : "\nudPTargetIP=127.0.0.1")
                + "\n[PLAYER]\ntop=40\nleft=40\nwidth=960\nheight=540\nwebViewZoom=0.5\nfullscreen=true\nalwaysTop=true\ntargetUrl=https://example.com/ai?q=a=b&lang=ko\n");
            string script = @"
const id = __ID__;
const endpoint = 'http://127.0.0.1:__REPORT__/';
const report = (kind, more = {}) => fetch(endpoint, {method:'POST', mode:'no-cors', body:JSON.stringify({id,kind,...more})});
window.addEventListener('error', e => report('error', {message:e.message}));
window.addEventListener('udp-error', e => report('error', {message:e.detail}));
// Deliberately initialize the callback later than NavigationCompleted.
setTimeout(() => {
  window.SetRevMsg = message => report('received', {message});
}, 2000);
window.addEventListener('load', () => {
  report('ready', {width:innerWidth,height:innerHeight,dpr:devicePixelRatio,targetUrl:window.DTAQ_PLAYER_SETTINGS.targetUrl});
  if (id === 'sender') {
    for (const [i, message] of __PAYLOADS__.entries()) setTimeout(() => SetUDPMsg('SEND|' +
      (message.startsWith('MSG|AI|') ? 'MSG|AI|' + window.DTAQ_PLAYER_SETTINGS.targetUrl : message)), 200 + i*100);
  }
});";
            script = script.Replace("__ID__", Json.Serialize(id)).Replace("__REPORT__", reportPort.ToString(CultureInfo.InvariantCulture))
                .Replace("__PAYLOADS__", Json.Serialize(Payloads).Replace("<", "\\u003c"));
            File.WriteAllText(Path.Combine(directory, "htdocs", "index.html"),
                "<!doctype html><meta charset=\"utf-8\"><title>Player integration " + id + "</title><body>Player integration " + id
                + "<script>" + script + "</script>", Encoding.UTF8);
            return directory;
        }

        private static Process Launch(string directory)
        {
            return Process.Start(new ProcessStartInfo(Path.Combine(directory, "dtaq_player.exe"))
            {
                // Deliberately use a different working directory to check EXE-relative paths.
                WorkingDirectory = Path.GetTempPath(), UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden
            });
        }

        private static void Stop(Process process)
        {
            if (process == null) return;
            if (!process.HasExited)
            {
                process.CloseMainWindow();
                if (!process.WaitForExit(5000)) { process.Kill(); process.WaitForExit(); }
            }
            process.Dispose();
        }

        private static async Task Until(Func<bool> predicate, string label)
        {
            var timer = Stopwatch.StartNew();
            while (!predicate())
            {
                if (timer.Elapsed.TotalSeconds > 25) throw new TimeoutException(label);
                await Task.Delay(50);
            }
        }

        private sealed class Response
        {
            public int Status;
            public Dictionary<string, string> Headers;
            public byte[] Body;
        }

        private static async Task<Response> Request(int port, string method, string path, string extra = "")
        {
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port);
                NetworkStream stream = client.GetStream();
                byte[] request = Encoding.ASCII.GetBytes(method + " " + path + " HTTP/1.1\r\nHost: 127.0.0.1:" + port
                    + "\r\n" + (extra.Length == 0 ? "" : extra + "\r\n") + "Connection: close\r\n\r\n");
                await stream.WriteAsync(request, 0, request.Length);
                var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer);
                byte[] bytes = buffer.ToArray();
                int split = -1;
                for (int i = 0; i + 3 < bytes.Length; i++)
                    if (bytes[i] == 13 && bytes[i + 1] == 10 && bytes[i + 2] == 13 && bytes[i + 3] == 10) { split = i; break; }
                if (split < 0) throw new IOException("HTTP response has no headers");
                string[] lines = Encoding.ASCII.GetString(bytes, 0, split).Split(new[] { "\r\n" }, StringSplitOptions.None);
                var result = new Response { Status = int.Parse(lines[0].Split(' ')[1]), Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    Body = bytes.Skip(split + 4).ToArray() };
                foreach (string line in lines.Skip(1))
                {
                    int colon = line.IndexOf(':');
                    result.Headers.Add(line.Substring(0, colon), line.Substring(colon + 1).Trim());
                }
                return result;
            }
        }

        private sealed class ReportServer : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly List<Dictionary<string, object>> _reports = new List<Dictionary<string, object>>();
            private bool _stopped;
            public int Port { get; private set; }
            public ReportServer()
            {
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                Accept();
            }
            private async void Accept()
            {
                while (!_stopped)
                {
                    try { Handle(await _listener.AcceptTcpClientAsync()); }
                    catch (ObjectDisposedException) { return; }
                    catch (SocketException) { if (_stopped) return; throw; }
                }
            }
            private async void Handle(TcpClient client)
            {
                try
                {
                    using (client)
                    {
                        NetworkStream stream = client.GetStream();
                        var header = new List<byte>();
                        byte[] one = new byte[1];
                        while (header.Count < 32768)
                        {
                            if (await stream.ReadAsync(one, 0, 1) == 0) return;
                            header.Add(one[0]);
                            int n = header.Count;
                            if (n >= 4 && header[n-4] == 13 && header[n-3] == 10 && header[n-2] == 13 && header[n-1] == 10) break;
                        }
                        string text = Encoding.ASCII.GetString(header.ToArray());
                        int length = 0;
                        foreach (string line in text.Split(new[] { "\r\n" }, StringSplitOptions.None))
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line.Substring(15).Trim());
                        byte[] body = new byte[length];
                        int read = 0;
                        while (read < length)
                        {
                            int count = await stream.ReadAsync(body, read, length - read);
                            if (count == 0) return;
                            read += count;
                        }
                        if (length > 0)
                        {
                            var report = Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(body));
                            lock (_reports) _reports.Add(report);
                        }
                        byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(response, 0, response.Length);
                    }
                }
                catch (Exception error) { if (!_stopped) Console.WriteLine("Report error: " + error.Message); }
            }
            public bool Has(string id, string kind) { return Find(id, kind) != null; }
            public Dictionary<string, object> Find(string id, string kind)
            {
                lock (_reports) return _reports.FirstOrDefault(r => Equals(r["id"], id) && Equals(r["kind"], kind));
            }
            public bool HasMessage(string id, string message) { return CountMessage(id, message) > 0; }
            public int CountMessage(string id, string message)
            {
                lock (_reports) return _reports.Count(r => Equals(r["id"], id) && Equals(r["kind"], "received") && Equals(r["message"], message));
            }
            public void Dispose() { _stopped = true; _listener.Stop(); }
        }
    }
}
