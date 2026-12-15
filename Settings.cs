using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Serialization;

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

        // Load user-scoped settings; malformed settings are reported instead of silently enabling anonymous access.
        public static AppSettings Load()
        {
            if (!File.Exists(SettingsPath)) return new AppSettings();
            using (var stream = File.OpenRead(SettingsPath))
            {
                var settings = (AppSettings)new XmlSerializer(typeof(AppSettings)).Deserialize(stream);
                if (settings.Port < 1 || settings.Port > 65535 || settings.Folders == null)
                    throw new InvalidDataException("配置中的端口或目录无效。");
                settings.PasswordCheck();
                return settings;
            }
        }

        // Replace the settings atomically so interruptions do not truncate the previous configuration.
        public void Save()
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(SettingsPath));
            var temporary = SettingsPath + ".tmp";
            using (var stream = File.Create(temporary))
                new XmlSerializer(typeof(AppSettings)).Serialize(stream, this);
            if (File.Exists(SettingsPath)) File.Replace(temporary, SettingsPath, null);
            else File.Move(temporary, SettingsPath);
        }
    }
}
