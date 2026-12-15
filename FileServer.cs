using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WebFile
{
    public sealed class FileServer : IDisposable
    {
        private readonly object gate = new object();
        private readonly ConcurrentDictionary<TcpClient, byte> clients = new ConcurrentDictionary<TcpClient, byte>();
        private readonly SemaphoreSlim slots = new SemaphoreSlim(32);
        private TcpListener listener;
        private SharedFolder[] folders = new SharedFolder[0];
        private Func<string, bool> authenticate = _ => false;
        private long fileBytesRead;
        public long FileBytesRead { get { return Interlocked.Read(ref fileBytesRead); } }
        public bool Running { get { lock (gate) return listener != null; } }

        // Copy configuration so the UI can update shares without racing request handlers.
        public void Configure(AppSettings settings)
        {
            var verify = settings.PasswordCheck();
            var user = settings.Username ?? "";
            var anonymous = user.Length == 0 && settings.ProtectedPassword == "";
            lock (gate)
            {
                folders = settings.Folders.Select(f => new SharedFolder { Name = f.Name, Path = f.Path }).ToArray();
                authenticate = anonymous ? null : credentials =>
                    credentials.StartsWith(user + ":", StringComparison.Ordinal) &&
                    verify(credentials.Substring(user.Length + 1));
            }
        }

        // Bind directly to TCP to avoid HTTP.sys administrator/URL ACL requirements.
        public void Start(int port)
        {
            lock (gate)
            {
                if (listener != null) return;
                var next = new TcpListener(IPAddress.Any, port);
                next.Start(64);
                listener = next;
                Task.Run(() => AcceptLoop(next));
            }
        }

        // Stop accepting connections and close active downloads when the switch is turned off.
        public void Stop()
        {
            lock (gate)
            {
                if (listener != null) listener.Stop();
                listener = null;
            }
            foreach (var client in clients.Keys) client.Close();
        }

        // Bound parallel requests and retain each connection until its handler has finished.
        private async Task AcceptLoop(TcpListener source)
        {
            while (true)
            {
                TcpClient client;
                try { client = await source.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { break; }
                lock (gate)
                {
                    if (listener != source) { client.Close(); break; }
                    clients.TryAdd(client, 0);
                }
                if (!slots.Wait(0))
                {
                    byte unused;
                    clients.TryRemove(client, out unused);
                    client.Close();
                    continue;
                }
                var pending = client;
                Dispatch(pending);
            }
        }

        // Intentionally run each bounded, exception-contained connection independently.
        private void Dispatch(TcpClient client)
        {
            Task.Run(() => Handle(client));
        }

        // Read one limited HTTP request per connection; file sharing is read-only.
        private void Handle(TcpClient client)
        {
            try
            {
                client.ReceiveTimeout = 10000;
                client.SendTimeout = 30000;
                using (client)
                using (var stream = client.GetStream())
                {
                    var raw = new List<byte>();
                    while (raw.Count < 16384)
                    {
                        var value = stream.ReadByte();
                        if (value < 0) return;
                        raw.Add((byte)value);
                        var n = raw.Count;
                        if (n >= 4 && raw[n - 4] == 13 && raw[n - 3] == 10 && raw[n - 2] == 13 && raw[n - 1] == 10) break;
                    }
                    if (raw.Count >= 16384) { Reply(stream, 431, "Request headers too large", false); return; }
                    var lines = Encoding.ASCII.GetString(raw.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.None);
                    var request = lines[0].Split(' ');
                    if (request.Length != 3 || !request[2].StartsWith("HTTP/1."))
                    { Reply(stream, 400, "Bad request", false); return; }
                    var head = request[0] == "HEAD";
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var line in lines.Skip(1))
                    {
                        var colon = line.IndexOf(':');
                        if (colon > 0) headers[line.Substring(0, colon)] = line.Substring(colon + 1).Trim();
                    }
                    Func<string, bool> check;
                    SharedFolder[] shares;
                    lock (gate) { check = authenticate; shares = folders; }
                    if (!Authorized(headers, check))
                    { Reply(stream, 401, "Authentication required", head, "WWW-Authenticate: Basic realm=\"WebFile\", charset=\"UTF-8\"\r\n"); return; }
                    if (request[0] != "GET" && !head)
                    { Reply(stream, 405, "Read-only server", false, "Allow: GET, HEAD\r\n"); return; }
                    Serve(stream, request[1], headers, head, shares);
                }
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            catch (Exception) { /* A failed request must never terminate the desktop application. */ }
            finally
            {
                byte unused;
                clients.TryRemove(client, out unused);
                client.Close();
                slots.Release();
            }
        }

        // Require Basic authentication unless both fields are empty.
        private static bool Authorized(Dictionary<string, string> headers, Func<string, bool> check)
        {
            if (check == null) return true;
            string value;
            if (!headers.TryGetValue("Authorization", out value) || !value.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;
            try { return check(Encoding.UTF8.GetString(Convert.FromBase64String(value.Substring(6)))); }
            catch (FormatException) { return false; }
        }

        // Resolve virtual shares without allowing traversal, NTFS alternate streams, or reparse-point escapes.
        private void Serve(Stream stream, string target, Dictionary<string, string> headers, bool head, SharedFolder[] shares)
        {
            if (!target.StartsWith("/") || target.StartsWith("//")) { Reply(stream, 400, "Bad request target", head); return; }
            var url = target.Split('?')[0];
            string[] parts;
            try { parts = url.Split('/').Where(p => p.Length != 0).Select(Uri.UnescapeDataString).ToArray(); }
            catch (UriFormatException) { Reply(stream, 400, "Invalid URL", head); return; }
            if (parts.Any(p => p == "." || p == ".." || p.Contains(':') || p.Contains('\\') || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || p.EndsWith(".") || p.EndsWith(" ")))
            { Reply(stream, 403, "Invalid path", head); return; }
            if (parts.Length == 0)
            {
                var rows = new StringBuilder();
                foreach (var share in shares.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
                    rows.Append(Row("/" + Uri.EscapeDataString(share.Name) + "/", share.Name + "/", "共享目录", ""));
                Page(stream, "/", rows.ToString(), head);
                return;
            }
            var folder = shares.FirstOrDefault(f => string.Equals(f.Name, parts[0], StringComparison.OrdinalIgnoreCase));
            if (folder == null) { Reply(stream, 404, "Share not found", head); return; }
            try
            {
                var root = Path.GetFullPath(folder.Path);
                var path = root;
                if (!Directory.Exists(root)) { Reply(stream, 404, "Shared folder is unavailable", head); return; }
                // Reject reparse points in the configured root's ancestry as well as descendants.
                for (var parent = new DirectoryInfo(root); parent != null; parent = parent.Parent)
                    if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) { Reply(stream, 403, "Linked directories are not served", head); return; }
                foreach (var part in parts.Skip(1))
                {
                    path = Path.Combine(path, part);
                    if (!File.Exists(path) && !Directory.Exists(path)) { Reply(stream, 404, "Not found", head); return; }
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    { Reply(stream, 403, "Linked files are not served", head); return; }
                }
                if (Directory.Exists(path))
                {
                    var baseUrl = "/" + string.Join("/", parts.Select(Uri.EscapeDataString)) + "/";
                    if (!url.EndsWith("/"))
                    { Reply(stream, 301, "Moved", head, "Location: " + baseUrl + "\r\n"); return; }
                    var parentUrl = parts.Length == 1 ? "/" : "/" + string.Join("/", parts.Take(parts.Length - 1).Select(Uri.EscapeDataString)) + "/";
                    var rows = new StringBuilder(Row(parentUrl, "../", "返回上级", ""));
                    var entries = new DirectoryInfo(path).GetFileSystemInfos()
                        .Where(e => (e.Attributes & FileAttributes.ReparsePoint) == 0)
                        .OrderByDescending(e => (e.Attributes & FileAttributes.Directory) != 0)
                        .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase);
                    foreach (var entry in entries)
                    {
                        var directory = (entry.Attributes & FileAttributes.Directory) != 0;
                        rows.Append(Row(baseUrl + Uri.EscapeDataString(entry.Name) + (directory ? "/" : ""),
                            entry.Name + (directory ? "/" : ""), directory ? "文件夹" : FormatSize(((FileInfo)entry).Length),
                            entry.LastWriteTime.ToString("yyyy-MM-dd HH:mm")));
                    }
                    Page(stream, "/" + string.Join("/", parts), rows.ToString(), head);
                }
                else SendFile(stream, path, headers, head);
            }
            catch (UnauthorizedAccessException) { Reply(stream, 403, "Access denied", head); }
            catch (PathTooLongException) { Reply(stream, 400, "Path too long", head); }
            catch (FileNotFoundException) { Reply(stream, 404, "Not found", head); }
            catch (DirectoryNotFoundException) { Reply(stream, 404, "Not found", head); }
        }

        // Support HEAD and single byte ranges so large downloads and media seeking work.
        private void SendFile(Stream stream, string path, Dictionary<string, string> headers, bool head)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var size = file.Length;
                long start = 0, end = size - 1;
                var code = 200;
                var extra = "Accept-Ranges: bytes\r\nContent-Disposition: attachment; filename*=UTF-8''" + Uri.EscapeDataString(Path.GetFileName(path)) + "\r\n";
                string range;
                if (!head && headers.TryGetValue("Range", out range) && range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                {
                    var bounds = range.Substring(6).Split('-');
                    long first, last;
                    var valid = bounds.Length == 2 && size > 0;
                    if (valid && bounds[0].Length == 0)
                    {
                        valid = long.TryParse(bounds[1], NumberStyles.None, CultureInfo.InvariantCulture, out last) && last > 0;
                        if (valid) start = Math.Max(0, size - last);
                    }
                    else if (valid)
                    {
                        valid = long.TryParse(bounds[0], NumberStyles.None, CultureInfo.InvariantCulture, out first);
                        if (valid) start = first;
                        if (bounds[1].Length != 0)
                        {
                            valid = valid && long.TryParse(bounds[1], NumberStyles.None, CultureInfo.InvariantCulture, out last);
                            if (valid) { long.TryParse(bounds[1], out last); end = Math.Min(last, size - 1); }
                        }
                    }
                    if (!valid || start >= size || start > end)
                    { Reply(stream, 416, "Invalid byte range", head, "Content-Range: bytes */" + size + "\r\n"); return; }
                    code = 206;
                    extra += "Content-Range: bytes " + start + "-" + end + "/" + size + "\r\n";
                }
                var count = end - start + 1;
                WriteHeaders(stream, code, "application/octet-stream", count, extra);
                if (head) return;
                file.Position = start;
                var buffer = new byte[65536];
                while (count > 0)
                {
                    var read = file.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
                    if (read == 0) break;
                    Interlocked.Add(ref fileBytesRead, read);
                    stream.Write(buffer, 0, read);
                    count -= read;
                }
            }
        }

        // HTML-encode every user-controlled label and URL in the directory browser.
        private static string Row(string url, string name, string size, string time)
        {
            return "<tr><td><a href=\"" + WebUtility.HtmlEncode(url) + "\">" + WebUtility.HtmlEncode(name) +
                "</a></td><td>" + WebUtility.HtmlEncode(size) + "</td><td>" + WebUtility.HtmlEncode(time) + "</td></tr>";
        }

        // Render a small responsive directory index without any external assets.
        private static void Page(Stream stream, string title, string rows, bool head)
        {
            var html = "<!doctype html><html lang=zh-CN><meta charset=utf-8><meta name=viewport content=\"width=device-width,initial-scale=1\">" +
                "<title>WebFile · " + WebUtility.HtmlEncode(title) + "</title><style>body{font:15px system-ui,sans-serif;background:#f5f7fa;color:#233047;margin:0;padding:32px}main{max-width:1100px;margin:auto}header{display:flex;align-items:baseline;gap:20px}h1{font-size:25px}small{color:#68758a}table{width:100%;border-collapse:collapse;background:white;border:1px solid #dde3eb}td,th{padding:13px 16px;text-align:left;border-bottom:1px solid #edf0f4}a{color:#1765bd;text-decoration:none;overflow-wrap:anywhere}a:hover{text-decoration:underline}td:first-child{width:65%}@media(max-width:600px){body{padding:16px}td,th{padding:12px 8px}td:last-child,th:last-child{display:none}}</style>" +
                "<main><header><h1><a href=/ >WebFile</a></h1><small>只读文件共享</small></header><p>" + WebUtility.HtmlEncode(title) +
                "</p><table><thead><tr><th>名称</th><th>大小</th><th>修改时间</th></tr></thead><tbody>" + rows + "</tbody></table></main></html>";
            var data = Encoding.UTF8.GetBytes(html);
            WriteHeaders(stream, 200, "text/html; charset=utf-8", data.Length,
                "Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; frame-ancestors 'none'\r\n");
            if (!head) stream.Write(data, 0, data.Length);
        }

        // Emit a correctly sized UTF-8 error response, including HEAD semantics.
        private static void Reply(Stream stream, int code, string text, bool head, string extra = "")
        {
            var body = Encoding.UTF8.GetBytes(text);
            WriteHeaders(stream, code, "text/plain; charset=utf-8", body.Length, extra);
            if (!head) stream.Write(body, 0, body.Length);
        }

        // Close each response explicitly and prevent content sniffing and stale authorization caching.
        private static void WriteHeaders(Stream stream, int code, string type, long length, string extra)
        {
            var reasons = new Dictionary<int, string> { { 200, "OK" }, { 206, "Partial Content" }, { 301, "Moved Permanently" },
                { 400, "Bad Request" }, { 401, "Unauthorized" }, { 403, "Forbidden" }, { 404, "Not Found" },
                { 405, "Method Not Allowed" }, { 416, "Range Not Satisfiable" }, { 431, "Request Header Fields Too Large" } };
            var header = "HTTP/1.1 " + code + " " + reasons[code] + "\r\nContent-Type: " + type + "\r\nContent-Length: " +
                length.ToString(CultureInfo.InvariantCulture) + "\r\nConnection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n" + extra + "\r\n";
            var data = Encoding.ASCII.GetBytes(header);
            stream.Write(data, 0, data.Length);
        }

        // Format file sizes for the web listing without loading file contents.
        private static string FormatSize(long bytes)
        {
            var units = new[] { "B", "KB", "MB", "GB", "TB" };
            var value = (double)bytes;
            var unit = 0;
            while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
            return value.ToString("0.##", CultureInfo.InvariantCulture) + " " + units[unit];
        }

        // Release server sockets when the desktop app exits.
        public void Dispose() { Stop(); }
    }
}
