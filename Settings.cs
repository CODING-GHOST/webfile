using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Linq;
using System.Xml.Linq;

namespace WebFile
{
    public sealed class SharedFolder
    {
        public string Name { get; set; }
        public string Path { get; set; }
    }

    public sealed class AppSettings
    {
        public int Port { get; set; }
        public string Username { get; set; }
        public string ProtectedPassword { get; set; }
        public bool StartServer { get; set; }
        public List<SharedFolder> Folders { get; set; }

        public AppSettings()
        {
            Port = 6688;
            Username = "";
            ProtectedPassword = "";
            StartServer = true;
            Folders = new List<SharedFolder>();
        }

        // Keep existing Windows DPAPI settings readable. Other platforms store only a salted verifier.
        public void SetPassword(string value)
        {
            if (string.IsNullOrEmpty(value)) ProtectedPassword = "";
            else if (OperatingSystem.IsWindows())
                ProtectedPassword = Convert.ToBase64String(ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
            else
            {
                var salt = RandomNumberGenerator.GetBytes(16);
                ProtectedPassword = "v1:" + Convert.ToBase64String(salt) + ":" +
                    Convert.ToBase64String(Derive(value, salt));
            }
        }

        // Derive a fixed-length password verifier without retaining the original text.
        private static byte[] Derive(string value, byte[] salt) =>
            Rfc2898DeriveBytes.Pbkdf2(value, salt, 600000, HashAlgorithmName.SHA256, 32);

        // Validate stored data before starting and capture an immutable check for the server.
        public Func<string, bool> PasswordCheck()
        {
            if (ProtectedPassword == "") return value => value == "";
            if (OperatingSystem.IsWindows())
            {
                var bytes = ProtectedData.Unprotect(Convert.FromBase64String(ProtectedPassword),
                    null, DataProtectionScope.CurrentUser);
                return value => CryptographicOperations.FixedTimeEquals(bytes, Encoding.UTF8.GetBytes(value));
            }
            var parts = ProtectedPassword.Split(':');
            if (parts.Length != 3 || parts[0] != "v1") throw new InvalidDataException("密码格式错误");
            var salt = Convert.FromBase64String(parts[1]);
            var hash = Convert.FromBase64String(parts[2]);
            if (salt.Length != 16 || hash.Length != 32) throw new InvalidDataException("密码数据无效");
            return value => CryptographicOperations.FixedTimeEquals(hash, Derive(value, salt));
        }

        public static readonly string SettingsPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WebFile", "settings.xml");

        // 从当前用户的配置文件加载设置。
        public static AppSettings Load()
        {
            if (!File.Exists(SettingsPath)) return new AppSettings();
            using var stream = File.OpenRead(SettingsPath);
            return Read(stream);
        }

        // 显式读取旧版 XML 字段，避免原生编译时依赖反射生成序列化代码。
        public static AppSettings Read(Stream stream)
        {
            var root = XElement.Load(stream);
            if (root.Name != "AppSettings") throw new InvalidDataException("配置根节点无效。");
            var settings = new AppSettings
            {
                Port = (int)root.Element("Port"),
                Username = root.Element("Username")?.Value ?? throw new InvalidDataException("缺少用户名字段。"),
                ProtectedPassword = root.Element("ProtectedPassword")?.Value ?? throw new InvalidDataException("缺少密码字段。"),
                StartServer = (bool)root.Element("StartServer")
            };
            if (settings.Port is < 1 or > 65535) throw new InvalidDataException("配置端口无效。");
            var folders = root.Element("Folders") ?? throw new InvalidDataException("缺少共享目录列表。");
            foreach (var folder in folders.Elements("SharedFolder"))
            {
                var name = folder.Element("Name")?.Value;
                var path = folder.Element("Path")?.Value;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(path))
                    throw new InvalidDataException("共享目录的名称或路径无效。");
                settings.Folders.Add(new SharedFolder { Name = name, Path = path });
            }
            settings.PasswordCheck();
            return settings;
        }

        // 保持旧版字段名称和层级，供新旧程序互相读取。
        public void Write(Stream stream)
        {
            new XElement("AppSettings",
                new XElement("Port", Port),
                new XElement("Username", Username),
                new XElement("ProtectedPassword", ProtectedPassword),
                new XElement("StartServer", StartServer),
                new XElement("Folders", Folders.Select(folder => new XElement("SharedFolder",
                    new XElement("Name", folder.Name), new XElement("Path", folder.Path)))))
                .Save(stream);
        }

        // Replace the settings atomically so interruptions do not truncate the previous configuration.
        public void Save()
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(SettingsPath));
            var temporary = SettingsPath + ".tmp";
            using (var stream = File.Create(temporary))
                Write(stream);
            if (File.Exists(SettingsPath)) File.Replace(temporary, SettingsPath, null);
            else File.Move(temporary, SettingsPath);
        }
    }
}
