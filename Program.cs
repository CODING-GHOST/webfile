using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace WebFile;

internal sealed class Program : Application
{
    private const string Channel = "WebFile.26DDF3E5";
    private readonly CancellationTokenSource stop = new();

    // Keep the legacy mutex on Windows and signal an existing Avalonia window over a local pipe.
    [STAThread]
    private static void Main(string[] args)
    {
        var name = OperatingSystem.IsWindows() ? @"Local\" + Channel : Channel;
        using var mutex = new Mutex(true, IsSmokeTest(args) ? null : name, out var first);
        if (!first)
        {
            using var client = new NamedPipeClientStream(".", Channel, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            try { client.Connect(1500); }
            catch (TimeoutException) { }
            catch (IOException) { }
            return;
        }
        AppBuilder.Configure<Program>().UsePlatformDetect().WithInterFont().StartWithClassicDesktopLifetime(args);
    }

    // Run a short desktop check without reading settings or opening a listening socket.
    private static bool IsSmokeTest(string[] args) => args is ["--smoke-test"];

    // Install the same Fluent theme on both desktops.
    public override void Initialize() => Styles.Add(new FluentTheme());

    // Bind the tray lifetime to the desktop, including macOS Dock activation.
    public override void OnFrameworkInitializationCompleted()
    {
        var desktop = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime;
        using var icon = AssetLoader.Open(new Uri("avares://WebFile/assets/WebFile.ico"));
        var window = new MainWindow { Icon = new WindowIcon(icon) };
        var smoke = IsSmokeTest(desktop.Args);
        if (smoke)
        {
            // 在原生发布包中验证配置读写，避免触碰用户的磁盘配置。
            using var stream = new MemoryStream();
            var sample = new AppSettings { StartServer = false };
            sample.SetPassword("测试");
            sample.Write(stream);
            stream.Position = 0;
            var restored = AppSettings.Read(stream);
            if (restored.StartServer || !restored.PasswordCheck()("测试"))
                throw new InvalidDataException("配置读写检查失败。");
        }
        // Only load settings once, even when the tray reopens the window.
        void FirstOpen(object sender, EventArgs args)
        {
            window.Opened -= FirstOpen;
            window.Start(smoke);
        }
        window.Opened += FirstOpen;
        desktop.MainWindow = window;
        var menu = new NativeMenu();
        var show = new NativeMenuItem("显示 WebFile");
        var credit = new NativeMenuItem("图标 · IconsMind");
        var exit = new NativeMenuItem("退出");
        show.Click += (_, _) => window.Restore();
        credit.Click += (_, _) => window.Open("https://iconsmind.com");
        exit.Click += (_, _) => desktop.Shutdown();
        menu.Add(show);
        menu.Add(credit);
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(exit);
        var tray = new TrayIcon { Icon = window.Icon, ToolTipText = "WebFile", Menu = menu, IsVisible = true };
        tray.Clicked += (_, _) => window.Restore();
        TrayIcon.SetIcons(this, new TrayIcons { tray });
        if (this.TryGetFeature<IActivatableLifetime>() is { } lifetime)
            lifetime.Activated += (_, e) => { if (e.Kind == ActivationKind.Reopen) window.Restore(); };
        desktop.Exit += (_, _) =>
        {
            stop.Cancel();
            tray.Dispose();
            window.Stop();
        };
        if (smoke)
            window.Opened += (_, _) => DispatcherTimer.RunOnce(() => desktop.Shutdown(), TimeSpan.FromSeconds(1));
        else
            _ = Listen(window, stop.Token);
        base.OnFrameworkInitializationCompleted();
    }

    // Restore the hidden window when another instance connects.
    private static async Task Listen(MainWindow window, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var pipe = new NamedPipeServerStream(Channel, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                Dispatcher.UIThread.Post(window.Restore);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }
}
