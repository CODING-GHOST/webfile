using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace WebFile;

public partial class MainWindow : Window
{
    private readonly FileServer server = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Process process = Process.GetCurrentProcess();
    private AppSettings settings;
    private long lastBytes;
    private string url;

    // Initialize once, keeping the service alive when the main window is hidden.
    public MainWindow()
    {
        InitializeComponent();
        Closing += (_, e) =>
        {
            if (e.CloseReason != WindowCloseReason.WindowClosing || e.IsProgrammatic) return;
            e.Cancel = true;
            Hide();
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState == WindowState.Minimized) Hide();
        };
        Address.PointerPressed += async (_, e) =>
        {
            if (!e.GetCurrentPoint(Address).Properties.IsRightButtonPressed) return;
            try { await Clipboard.SetTextAsync(url); }
            catch (Exception error) { await Error(error); }
        };
        timer.Tick += UpdateUsage;
    }

    // Refuse to start if the saved credentials are unavailable.
    internal async void Start(bool smokeTest)
    {
        try { settings = smokeTest ? new AppSettings { StartServer = false } : AppSettings.Load(); }
        catch (Exception error)
        {
            await Error(error);
            ((IClassicDesktopStyleApplicationLifetime)Application.Current.ApplicationLifetime).Shutdown();
            return;
        }
        server.Configure(settings);
        timer.Start();
        try { if (settings.StartServer) server.Start(settings.Port); }
        catch (Exception error) { settings.StartServer = false; await Error(error); }
        Refresh();
    }

    // Release the server and process handles when the desktop exits.
    internal void Stop()
    {
        timer.Stop();
        server.Dispose();
        process.Dispose();
    }

    // Bring a hidden or minimized window back to the foreground.
    internal void Restore()
    {
        WindowState = WindowState.Normal;
        Show();
        Activate();
    }

    // Report process memory and actual file bytes read since the previous tick.
    private void UpdateUsage(object sender, EventArgs args)
    {
        process.Refresh();
        var bytes = server.FileBytesRead;
        var rate = (bytes - lastBytes) / clock.Elapsed.TotalSeconds / 1024;
        lastBytes = bytes;
        clock.Restart();
        var speed = rate >= 1024 ? $"{rate / 1024:F1} MB/s" : $"{rate:F1} KB/s";
        Usage.Text = $"内存 {process.WorkingSet64 / 1048576} MB   读取 {speed}";
    }

    // Prefer an IPv4 interface with a default route and show alternatives in the tooltip.
    private void Refresh()
    {
        string[] ips = [];
        try
        {
            ips = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Count > 0)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString()).Where(ip => !ip.StartsWith("169.254.")).Distinct().ToArray();
        }
        catch (NetworkInformationException) { }
        catch (PlatformNotSupportedException) { }
        url = $"http://{ips.FirstOrDefault() ?? "127.0.0.1"}:{settings.Port}/";
        Address.Content = url;
        ToolTip.SetTip(Address, "点击打开，右键复制\n" + string.Join("\n", ips.Select(ip => $"http://{ip}:{settings.Port}/")));
        Toggle.Content = server.Running ? "关闭服务" : "开启服务";
        var anonymous = string.IsNullOrEmpty(settings.Username) && settings.ProtectedPassword == "";
        Status.Text = (server.Running ? "● 服务运行中" : "○ 服务已关闭") + (anonymous ? "   匿名访问" : "   账号验证");
        Shares.Text = $"共享目录 ({settings.Folders.Count})";
        Folders.ItemsSource = settings.Folders.ToArray();
        Empty.IsVisible = settings.Folders.Count == 0;
        Selection(null, null);
    }

    // Edit a detached configuration so failed changes can be discarded.
    private AppSettings Copy() => new()
    {
        Port = settings.Port, Username = settings.Username, ProtectedPassword = settings.ProtectedPassword,
        StartServer = server.Running,
        Folders = settings.Folders.Select(f => new SharedFolder { Name = f.Name, Path = f.Path }).ToList()
    };

    // Apply changes and restore the old listener if binding or persistence fails.
    private void Apply(AppSettings next)
    {
        var running = server.Running;
        var restart = settings.Port != next.Port || running != next.StartServer ||
            settings.Username != next.Username || settings.ProtectedPassword != next.ProtectedPassword;
        if (restart) server.Stop();
        try
        {
            server.Configure(next);
            if (next.StartServer) server.Start(next.Port);
            next.Save();
            settings = next;
        }
        catch
        {
            if (restart) server.Stop();
            server.Configure(settings);
            if (running) server.Start(settings.Port);
            throw;
        }
        finally { Refresh(); }
    }

    // Change the listener state from the toolbar.
    private async void ToggleService(object sender, RoutedEventArgs args)
    {
        var next = Copy();
        next.StartServer = !server.Running;
        try { Apply(next); }
        catch (Exception error) { await Error(error); }
    }

    // Pick local directories and give duplicate names stable numeric suffixes.
    private async void Add(object sender, RoutedEventArgs args)
    {
        try
        {
            var picked = await StorageProvider.OpenFolderPickerAsync(new() { AllowMultiple = true, Title = "选择共享目录" });
            var next = Copy();
            foreach (var folder in picked)
            {
                var path = folder.TryGetLocalPath() ?? throw new IOException("请选择本地目录");
                path = Path.TrimEndingDirectorySeparator(path);
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (next.Folders.Any(f => string.Equals(f.Path, path, comparison))) continue;
                var stem = Path.GetFileName(path).Replace(':', '_').Replace('\\', '_').TrimEnd('.', ' ');
                if (string.IsNullOrWhiteSpace(stem)) stem = "Share";
                var name = stem;
                for (var n = 1; next.Folders.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)); n++)
                    name = stem + n;
                next.Folders.Add(new SharedFolder { Name = name, Path = path });
            }
            if (next.Folders.Count != settings.Folders.Count) Apply(next);
        }
        catch (Exception error) { await Error(error); }
    }

    // Enable actions only for compatible selections.
    private void Selection(object sender, SelectionChangedEventArgs args)
    {
        RenameButton.IsEnabled = Folders.SelectedItems.Count == 1;
        RemoveButton.IsEnabled = Folders.SelectedItems.Count > 0;
    }

    // Remove selected mappings while leaving the files intact.
    private async void Remove(object sender, RoutedEventArgs args)
    {
        var next = Copy();
        next.Folders.RemoveAll(f => Folders.SelectedItems.Cast<SharedFolder>().Any(s => s.Name == f.Name));
        try { Apply(next); }
        catch (Exception error) { await Error(error); }
    }

    // Validate a virtual folder name before publishing it.
    private async void Rename(object sender, RoutedEventArgs args)
    {
        if (Folders.SelectedItems.Count != 1) return;
        var index = Folders.SelectedIndex;
        var edit = new TextBox { Text = settings.Folders[index].Name };
        await Dialog("重命名共享目录", edit, () =>
        {
            var name = edit.Text?.Trim();
            var next = Copy();
            if (string.IsNullOrEmpty(name) || name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name.Contains(':') || name.Contains('\\') ||
                next.Folders.Where((_, i) => i != index).Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("请输入有效且唯一的共享名称");
            next.Folders[index].Name = name;
            Apply(next);
        });
    }

    // Preserve the saved password unless explicitly replaced or cleared.
    private async void Settings(object sender, RoutedEventArgs args)
    {
        var port = new TextBox { Text = settings.Port.ToString() };
        var user = new TextBox { Text = settings.Username, Watermark = "用户名" };
        var password = new TextBox { PasswordChar = '●', Watermark = "留空保留现有密码" };
        var clear = new CheckBox { Content = "清除已保存的密码" };
        clear.IsCheckedChanged += (_, _) => password.IsEnabled = clear.IsChecked != true;
        var panel = new StackPanel { Spacing = 8, Children =
        {
            new TextBlock { Text = "HTTP 端口" }, port, new TextBlock { Text = "访问账号" }, user, password, clear,
            new TextBlock { Text = "账号和密码均为空时允许匿名访问。仅限可信局域网。", TextWrapping = TextWrapping.Wrap }
        }};
        await Dialog("服务设置", panel, () =>
        {
            if (!int.TryParse(port.Text, out var number) || number is < 1 or > 65535)
                throw new ArgumentException("端口范围为 1–65535");
            var next = Copy();
            next.Port = number;
            next.Username = user.Text?.Trim() ?? "";
            if (next.Username.Contains(':')) throw new ArgumentException("用户名不能包含冒号");
            if (clear.IsChecked == true) next.SetPassword("");
            else if (!string.IsNullOrEmpty(password.Text)) next.SetPassword(password.Text);
            Apply(next);
        });
    }

    // Show validation errors inside the modal editor so input is retained.
    private Task Dialog(string title, Control content, Action save = null)
    {
        var dialog = new Window { Title = title, Width = 390, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var message = new TextBlock { Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var ok = new Button { Content = save == null ? "确定" : "保存", IsDefault = true, Classes = { "accent" } };
        var cancel = new Button { Content = "取消", IsCancel = true, IsVisible = save != null };
        cancel.Click += (_, _) => dialog.Close();
        ok.Click += (_, _) =>
        {
            try { save?.Invoke(); dialog.Close(); }
            catch (Exception error) { message.Text = error.Message; message.IsVisible = true; }
        };
        dialog.Content = new StackPanel { Margin = new Thickness(20), Spacing = 14, Children =
        {
            content, message, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } }
        }};
        return dialog.ShowDialog(this);
    }

    // Present system errors without terminating the desktop process.
    private Task Error(Exception error) => Dialog("WebFile", new TextBlock { Text = error.Message, TextWrapping = TextWrapping.Wrap });

    // Launch the platform handler for a URL or directory.
    internal async void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception error) { await Error(error); }
    }

    // Open the advertised service address.
    private void Browse(object sender, RoutedEventArgs args) => Open(url);

    // Reveal the selected local share.
    private void OpenFolder(object sender, RoutedEventArgs args)
    {
        if (Folders.SelectedItem is SharedFolder folder && Directory.Exists(folder.Path)) Open(folder.Path);
    }
}
