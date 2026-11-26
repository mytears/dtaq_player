using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace dtaq_player
{
    // A loopback-only HTTP/1.1 static server. Each response closes its connection;
    // files are streamed without buffering the whole video/PDF in memory.
    internal sealed class StaticWebServer : IDisposable
    {
        private readonly string _root;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly HashSet<TcpClient> _clients = new HashSet<TcpClient>();
        private readonly object _sync = new object();
        private Task _acceptTask;
        private int _disposed;

        public StaticWebServer(string root, int port)
        {
            _root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.ExclusiveAddressUse = true;
        }

        public void Start()
        {
            if (!Directory.Exists(_root)) throw new DirectoryNotFoundException("htdocs 폴더가 없습니다: " + _root);
            if (!File.Exists(Path.Combine(_root, "index.html")))
                throw new FileNotFoundException("htdocs 폴더에 index.html이 없습니다.");
            try { _listener.Start(64); }
            catch (SocketException error)
            {
                throw new IOException("웹서버 포트를 열 수 없습니다. 다른 프로그램 또는 플레이어의 webPort와 겹치는지 확인하세요.", error);
            }
            _acceptTask = AcceptAsync();
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    bool accepted;
                    lock (_sync)
                    {
                        accepted = !_stop.IsCancellationRequested && _clients.Count < 64;
                        if (accepted) _clients.Add(client);
                    }
                    if (!accepted) client.Close();
                    else HandleClientAsync(client); // This method catches all errors and owns the client.
                }
                catch (ObjectDisposedException) { break; }
                catch (SocketException error)
                {
                    if (_stop.IsCancellationRequested) break;
                    PlayerLog.Write("HTTP accept 오류", error);
                    try { await Task.Delay(100, _stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }

        private async void HandleClientAsync(TcpClient client)
        {
            try
            {
                client.NoDelay = true;
                using (client)
                using (NetworkStream stream = client.GetStream())
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    using (timeout.Token.Register(() => client.Close()))
                    {
                        string header = await ReadHeadersAsync(stream, timeout.Token).ConfigureAwait(false);
                        timeout.CancelAfter(Timeout.Infinite);
                        if (header == null) return;
                        await RespondAsync(stream, header, timeout.Token).ConfigureAwait(false);
                    }
                }
            }
            catch (HttpFailure error)
            {
                // Parsing errors are sent inside RespondAsync; a header overflow
                // closes the connection before any untrusted data is processed.
                PlayerLog.Write("HTTP 요청 거절: " + error.Status);
            }
            catch (IOException) { } // A browser can cancel an ongoing media request.
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            catch (OperationCanceledException) { }
            catch (Exception error) { PlayerLog.Write("HTTP 처리 오류", error); }
            finally
            {
                client.Close();
                lock (_sync) _clients.Remove(client);
            }
        }

        private static async Task<string> ReadHeadersAsync(NetworkStream stream, CancellationToken token)
        {
            byte[] bytes = new byte[32768];
            int length = 0;
            while (length < bytes.Length)
            {
                int read = await stream.ReadAsync(bytes, length, bytes.Length - length, token).ConfigureAwait(false);
                if (read == 0) return null;
                int oldLength = length;
                length += read;
                for (int i = Math.Max(0, oldLength - 3); i + 3 < length; i++)
                    if (bytes[i] == 13 && bytes[i + 1] == 10 && bytes[i + 2] == 13 && bytes[i + 3] == 10)
                        return Encoding.ASCII.GetString(bytes, 0, i);
            }
            throw new HttpFailure(431, "Request Header Fields Too Large");
        }

        private async Task RespondAsync(NetworkStream stream, string header, CancellationToken token)
        {
            bool head = false;
            try
            {
                string[] lines = header.Split(new[] { "\r\n" }, StringSplitOptions.None);
                string[] request = lines[0].Split(' ');
                if (request.Length != 3 || (request[2] != "HTTP/1.1" && request[2] != "HTTP/1.0"))
                    throw new HttpFailure(400, "Bad Request");
                head = request[0] == "HEAD";
                if (request[0] != "GET" && !head) throw new HttpFailure(405, "Method Not Allowed");
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Length; i++)
                {
                    int colon = lines[i].IndexOf(':');
                    if (colon < 1) throw new HttpFailure(400, "Bad Request");
                    string name = lines[i].Substring(0, colon).Trim();
                    if (name.Length == 0) throw new HttpFailure(400, "Bad Request");
                    string headerValue = lines[i].Substring(colon + 1).Trim();
                    string existing;
                    if (headers.TryGetValue(name, out existing))
                    {
                        if (IsSingleValueHeader(name)) throw new HttpFailure(400, "Bad Request");
                        headers[name] = string.Equals(name, "Cookie", StringComparison.OrdinalIgnoreCase)
                            ? existing + "; " + headerValue
                            : existing + ", " + headerValue;
                    }
                    else
                    {
                        headers.Add(name, headerValue);
                    }
                }
                string file = ResolvePath(request[1]);
                using (var input = new FileStream(file, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    long length = input.Length;
                    DateTime rawModified = File.GetLastWriteTimeUtc(file);
                    DateTime modified = new DateTime(rawModified.Ticks - rawModified.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
                    string etag = "\"" + length.ToString("x", CultureInfo.InvariantCulture) + "-"
                        + rawModified.Ticks.ToString("x", CultureInfo.InvariantCulture) + "\"";
                    var response = new Dictionary<string, string>
                    {
                        { "Content-Type", ContentType(file) },
                        { "Accept-Ranges", "bytes" },
                        { "Cache-Control", "no-cache" },
                        { "Last-Modified", modified.ToString("R", CultureInfo.InvariantCulture) },
                        { "ETag", etag },
                        { "X-Content-Type-Options", "nosniff" }
                    };
                    string value;
                    bool notModified = false;
                    if (headers.TryGetValue("If-None-Match", out value))
                    {
                        foreach (string candidate in value.Split(','))
                        {
                            string match = candidate.Trim();
                            if (match.StartsWith("W/", StringComparison.Ordinal)) match = match.Substring(2);
                            if (match == "*" || match == etag) notModified = true;
                        }
                    }
                    else if (headers.TryGetValue("If-Modified-Since", out value))
                    {
                        DateTime date;
                        notModified = ParseDate(value, out date) && modified <= date;
                    }
                    if (notModified)
                    {
                        await WriteHeadersAsync(stream, 304, "Not Modified", response, token).ConfigureAwait(false);
                        return;
                    }
                    long first = 0, last = length - 1;
                    bool partial = false;
                    // RFC 9110: Range only applies to GET. A multipart range may
                    // legally be ignored and answered with a full 200 response.
                    if (!head && headers.TryGetValue("Range", out value) && !value.Contains(","))
                    {
                        bool useRange = true;
                        string ifRange;
                        if (headers.TryGetValue("If-Range", out ifRange))
                        {
                            DateTime date;
                            useRange = ifRange == etag || (ParseDate(ifRange, out date) && modified <= date);
                        }
                        if (useRange && value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!TryRange(value.Substring(6), length, out first, out last))
                            {
                                response["Content-Range"] = "bytes */" + length.ToString(CultureInfo.InvariantCulture);
                                response["Content-Length"] = "0";
                                await WriteHeadersAsync(stream, 416, "Range Not Satisfiable", response, token).ConfigureAwait(false);
                                return;
                            }
                            partial = true;
                        }
                    }
                    long count = partial ? last - first + 1 : length;
                    response["Content-Length"] = count.ToString(CultureInfo.InvariantCulture);
                    if (partial) response["Content-Range"] = string.Format(CultureInfo.InvariantCulture,
                        "bytes {0}-{1}/{2}", first, last, length);
                    await WriteHeadersAsync(stream, partial ? 206 : 200, partial ? "Partial Content" : "OK", response, token).ConfigureAwait(false);
                    if (head) return;
                    input.Position = first;
                    byte[] buffer = new byte[65536];
                    while (count > 0)
                    {
                        int read = await input.ReadAsync(buffer, 0, (int)Math.Min(buffer.Length, count), token).ConfigureAwait(false);
                        if (read == 0) break;
                        await stream.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
                        count -= read;
                    }
                }
            }
            catch (HttpFailure error) { await WriteErrorAsync(stream, error.Status, error.Message, head, token).ConfigureAwait(false); }
            catch (FileNotFoundException) { await WriteErrorAsync(stream, 404, "Not Found", head, token).ConfigureAwait(false); }
            catch (DirectoryNotFoundException) { await WriteErrorAsync(stream, 404, "Not Found", head, token).ConfigureAwait(false); }
            catch (UnauthorizedAccessException) { await WriteErrorAsync(stream, 403, "Forbidden", head, token).ConfigureAwait(false); }
        }

        private string ResolvePath(string target)
        {
            if (!target.StartsWith("/", StringComparison.Ordinal)) throw new HttpFailure(400, "Bad Request");
            int query = target.IndexOf('?');
            if (query >= 0) target = target.Substring(0, query);
            string decoded;
            try { decoded = Uri.UnescapeDataString(target); }
            catch (UriFormatException) { throw new HttpFailure(400, "Bad Request"); }
            if (decoded.IndexOfAny(new[] { '\\', ':', '\0', '*', '?', '"', '<', '>', '|' }) >= 0)
                throw new HttpFailure(403, "Forbidden");
            foreach (string segment in decoded.Split('/'))
                if (segment == ".." || segment == "." || segment.EndsWith(".") || segment.EndsWith(" "))
                    throw new HttpFailure(403, "Forbidden");
            string path;
            try { path = Path.GetFullPath(Path.Combine(_root, decoded.TrimStart('/').Replace('/', Path.DirectorySeparatorChar))); }
            catch (ArgumentException) { throw new HttpFailure(400, "Bad Request"); }
            catch (NotSupportedException) { throw new HttpFailure(400, "Bad Request"); }
            catch (PathTooLongException) { throw new HttpFailure(414, "URI Too Long"); }
            if (Directory.Exists(path)) path = Path.Combine(path, "index.html");
            if (!path.StartsWith(_root, StringComparison.OrdinalIgnoreCase)) throw new HttpFailure(403, "Forbidden");
            // Do not follow junctions/symlinks out of the document root.
            string current = _root.TrimEnd(Path.DirectorySeparatorChar);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new HttpFailure(403, "Forbidden");
            foreach (string part in path.Substring(_root.Length).Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new HttpFailure(403, "Forbidden");
            }
            return path;
        }

        internal static bool TryRange(string range, long length, out long first, out long last)
        {
            first = 0;
            last = length - 1;
            if (length <= 0) return false;
            string[] parts = range.Split('-');
            if (parts.Length != 2) return false;
            long value;
            if (parts[0].Length == 0)
            {
                if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out value) || value <= 0) return false;
                first = Math.Max(0, length - value);
                return true;
            }
            if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out first) || first >= length) return false;
            if (parts[1].Length > 0)
            {
                if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out value) || value < first) return false;
                last = Math.Min(last, value);
            }
            return true;
        }

        private static bool ParseDate(string text, out DateTime date)
        {
            return DateTime.TryParseExact(text, "R", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out date);
        }

        private static bool IsSingleValueHeader(string name)
        {
            return string.Equals(name, "Host", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Range", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "If-Range", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "If-Modified-Since", StringComparison.OrdinalIgnoreCase);
        }

        private static string ContentType(string path)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".html": case ".htm": return "text/html; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".js": case ".mjs": return "text/javascript; charset=utf-8";
                case ".json": case ".map": return "application/json; charset=utf-8";
                case ".vtt": return "text/vtt; charset=utf-8";
                case ".svg": return "image/svg+xml";
                case ".ico": return "image/x-icon";
                case ".webp": return "image/webp";
                case ".avif": return "image/avif";
                case ".mp4": case ".m4v": return "video/mp4";
                case ".webm": return "video/webm";
                case ".ogv": return "video/ogg";
                case ".ts": return "video/mp2t";
                case ".m3u8": return "application/vnd.apple.mpegurl";
                case ".mp3": return "audio/mpeg";
                case ".m4a": return "audio/mp4";
                case ".wav": return "audio/wav";
                case ".ogg": case ".oga": return "audio/ogg";
                case ".opus": return "audio/opus";
                case ".pdf": return "application/pdf";
                case ".wasm": return "application/wasm";
                case ".woff": return "font/woff";
                case ".woff2": return "font/woff2";
                case ".ttf": return "font/ttf";
                case ".otf": return "font/otf";
                default: return MimeMapping.GetMimeMapping(path);
            }
        }

        private static Task WriteHeadersAsync(NetworkStream stream, int status, string reason,
            Dictionary<string, string> headers, CancellationToken token)
        {
            var text = new StringBuilder("HTTP/1.1 " + status + " " + reason + "\r\n");
            text.Append("Date: ").Append(DateTime.UtcNow.ToString("R", CultureInfo.InvariantCulture)).Append("\r\nConnection: close\r\n");
            foreach (var item in headers) text.Append(item.Key).Append(": ").Append(item.Value).Append("\r\n");
            text.Append("\r\n");
            byte[] bytes = Encoding.ASCII.GetBytes(text.ToString());
            return stream.WriteAsync(bytes, 0, bytes.Length, token);
        }

        private static async Task WriteErrorAsync(NetworkStream stream, int status, string reason, bool head, CancellationToken token)
        {
            byte[] body = Encoding.UTF8.GetBytes(status + " " + reason);
            var headers = new Dictionary<string, string>
            {
                { "Content-Type", "text/plain; charset=utf-8" }, { "Content-Length", body.Length.ToString(CultureInfo.InvariantCulture) }
            };
            if (status == 405) headers["Allow"] = "GET, HEAD";
            await WriteHeadersAsync(stream, status, reason, headers, token).ConfigureAwait(false);
            if (!head) await stream.WriteAsync(body, 0, body.Length, token).ConfigureAwait(false);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _stop.Cancel();
            _listener.Stop();
            lock (_sync) foreach (TcpClient client in _clients) client.Close();
            // The cancellation source stays alive until in-flight requests unwind.
        }

        private sealed class HttpFailure : Exception
        {
            public int Status { get; private set; }
            public HttpFailure(int status, string reason) : base(reason) { Status = status; }
        }
    }
}
