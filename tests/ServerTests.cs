using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using WebFile;

internal static class ServerTests
{
    private static int checks;

    // Exercise the real TCP server with isolated temporary shares and raw HTTP requests.
    private static int Main()
    {
        var root = Path.Combine(OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), "WebFile-Test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "sample.txt"), "0123456789", Encoding.ASCII);
            File.WriteAllBytes(Path.Combine(root, "empty.bin"), new byte[0]);
            File.WriteAllText(Path.Combine(root, "中文 & test.txt"), "unicode");
            Directory.CreateDirectory(Path.Combine(root, "sub"));
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var config = new AppSettings();
            config.Folders.Add(new SharedFolder { Name = "TD", Path = root });
            using (var server = new FileServer())
            {
                server.Configure(config);
                server.Start(port);
                Check("root share", Request(port, "GET", "/").Contains("href=\"/TD/\""));
                Check("listing", Request(port, "GET", "/TD/").Contains("sample.txt"));
                Check("escaped HTML", Request(port, "GET", "/TD/").Contains("中文 &amp; test.txt"));
                Check("file bytes", Request(port, "GET", "/TD/sample.txt").EndsWith("0123456789"));
                Check("file read accounting", server.FileBytesRead == 10);
                Check("unicode filename", Request(port, "GET", "/TD/" + Uri.EscapeDataString("中文 & test.txt")).EndsWith("unicode"));
                Check("directory redirect", Request(port, "GET", "/TD/sub").Contains("Location: /TD/sub/"));
                Check("missing share", Request(port, "GET", "/missing/").StartsWith("HTTP/1.1 404"));
                Check("missing file", Request(port, "GET", "/TD/missing.txt").StartsWith("HTTP/1.1 404"));
                Check("parent traversal", Request(port, "GET", "/TD/%2e%2e/secret").StartsWith("HTTP/1.1 403"));
                Check("encoded slash", Request(port, "GET", "/TD/sub%2f..%2fsample.txt").StartsWith("HTTP/1.1 403"));
                Check("alternate stream", Request(port, "GET", "/TD/sample.txt:stream").StartsWith("HTTP/1.1 403"));
                Check("backslash", Request(port, "GET", "/TD/..%5csample.txt").StartsWith("HTTP/1.1 403"));
                Check("read only", Request(port, "POST", "/TD/new").StartsWith("HTTP/1.1 405"));
                var bytesBeforeHead = server.FileBytesRead;
                var head = Request(port, "HEAD", "/TD/sample.txt");
                Check("HEAD", head.Contains("Content-Length: 10\r\n") && head.EndsWith("\r\n\r\n"));
                Check("HEAD does not read file contents", server.FileBytesRead == bytesBeforeHead);
                var range = Request(port, "GET", "/TD/sample.txt", "Range: bytes=2-5\r\n");
                Check("range", range.StartsWith("HTTP/1.1 206") && range.EndsWith("2345"));
                Check("suffix range", Request(port, "GET", "/TD/sample.txt", "Range: bytes=-3\r\n").EndsWith("789"));
                Check("invalid range", Request(port, "GET", "/TD/sample.txt", "Range: bytes=999-\r\n").StartsWith("HTTP/1.1 416"));
                Check("empty file", Request(port, "GET", "/TD/empty.bin").Contains("Content-Length: 0\r\n"));
                config.Username = "test";
                config.SetPassword("秘密");
                Check("password check", config.PasswordCheck()("秘密") && !config.PasswordCheck()("bad") && !config.ProtectedPassword.Contains("秘密"));
                var serializer = new System.Xml.Serialization.XmlSerializer(typeof(AppSettings));
                using var xml = new MemoryStream();
                serializer.Serialize(xml, config);
                xml.Position = 0;
                var loaded = AppSettings.Read(xml);
                Check("saved credentials", loaded.Username == "test" && loaded.PasswordCheck()("秘密"));
                Check("legacy folders", loaded.Folders[0].Path == root && loaded.Folders[0].Name == "TD");
                loaded.StartServer = false;
                loaded.Port = 7788;
                loaded.Folders.Add(new SharedFolder { Name = "中文 & <共享>", Path = root });
                using var saved = new MemoryStream();
                loaded.Write(saved);
                saved.Position = 0;
                var legacy = (AppSettings)serializer.Deserialize(saved);
                Check("legacy reader", !legacy.StartServer && legacy.Port == 7788 && legacy.PasswordCheck()("秘密"));
                saved.Position = 0;
                var restored = AppSettings.Read(saved);
                Check("XML round trip", restored.Folders[1].Name == "中文 & <共享>" && restored.PasswordCheck()("秘密"));
                loaded.ProtectedPassword = "broken!";
                var rejected = false;
                try { server.Configure(loaded); }
                catch (Exception e) when (e is FormatException or InvalidDataException) { rejected = true; }
                Check("reject malformed credentials", rejected);
                server.Configure(config);
                Check("auth required", Request(port, "GET", "/").StartsWith("HTTP/1.1 401"));
                var auth = "Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test:秘密")) + "\r\n";
                Check("auth accepted", Request(port, "GET", "/", auth).StartsWith("HTTP/1.1 200"));
                Check("wrong auth", Request(port, "GET", "/", "Authorization: Basic dGVzdDpiYWQ=\r\n").StartsWith("HTTP/1.1 401"));
                Check("malformed auth", Request(port, "GET", "/", "Authorization: Basic !\r\n").StartsWith("HTTP/1.1 401"));
                config.Username = "";
                server.Configure(config);
                Check("password-only protected", Request(port, "GET", "/").StartsWith("HTTP/1.1 401"));
                config.SetPassword("");
                server.Configure(config);
                Check("anonymous restored", Request(port, "GET", "/").StartsWith("HTTP/1.1 200"));
                var pending = new TcpClient("127.0.0.1", port);
                pending.GetStream().WriteByte((byte)'G');
                System.Threading.Thread.Sleep(80);
                server.Stop();
                Check("stopped", !server.Running);
                pending.Close();
                server.Start(port);
                Check("restart", Request(port, "GET", "/").StartsWith("HTTP/1.1 200"));
                config.Folders.Clear();
                server.Configure(config);
                Check("removed share unavailable", Request(port, "GET", "/TD/sample.txt").StartsWith("HTTP/1.1 404"));
            }
            Console.WriteLine("PASS: " + checks + " integration checks");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { Directory.Delete(root, true); }
    }

    // Send a raw target without URL normalization so traversal tests reach the server unchanged.
    private static string Request(int port, string method, string path, string headers = "")
    {
        using (var client = new TcpClient("127.0.0.1", port))
        {
            client.ReceiveTimeout = 5000;
            using (var stream = client.GetStream())
            {
                var bytes = Encoding.ASCII.GetBytes(method + " " + path + " HTTP/1.1\r\nHost: localhost\r\n" + headers + "\r\n");
                stream.Write(bytes, 0, bytes.Length);
                using (var memory = new MemoryStream())
                {
                    stream.CopyTo(memory);
                    return Encoding.UTF8.GetString(memory.ToArray());
                }
            }
        }
    }

    // Fail immediately with a named check so regressions are easy to locate.
    private static void Check(string name, bool result)
    {
        if (!result) throw new Exception("FAILED: " + name);
        checks++;
        Console.WriteLine("OK " + name);
    }
}
