using System.Runtime.InteropServices;
using Avalonia;
using LibreHaptics.Player.Core.Abstractions;
using LibreHaptics.Player.Desktop.Services;

namespace LibreHaptics.Player.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        bool headless = false;
        bool minimized = false;
        bool estop = false;
        bool showHelp = false;

        foreach (string arg in args)
        {
            switch (arg.Trim())
            {
                case "--headless":
                    headless = true;
                    break;
                case "--minimized":
                    minimized = true;
                    break;
                case "--estop":
                    estop = true;
                    break;
                case "-h":
                case "--help":
                    showHelp = true;
                    break;
            }
        }

        if (showHelp)
        {
            Console.WriteLine("LibreHaptics Player PC (v0.5.6)");
            Console.WriteLine("Usage: LibreHaptics [options]");
            Console.WriteLine("  --minimized   Start silently in the system tray");
            Console.WriteLine("  --headless    Run headless engine + SHM/UDP/emulator ingress without GUI");
            Console.WriteLine("  --estop       Trigger Emergency Stop on the running LibreHaptics instance");
            Console.WriteLine("  -h, --help    Show this help message");
            return 0;
        }

        if (estop)
        {
            bool sent = DesktopControlPipeServer.TrySendCommand("ESTOP", 1500, out string? reply);
            if (sent && string.Equals(reply, "OK", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Emergency Stop sent to running LibreHaptics instance.");
                return 0;
            }

            Console.Error.WriteLine("No running LibreHaptics instance responded on control pipe.");
            return 1;
        }

        var paths = new DesktopAppPaths();
        string lockFilePath = Path.Combine(paths.RuntimeDirectory, "librehaptics.lock");
        FileStream? lockStream = TryAcquireSingleInstanceLock(lockFilePath);

        if (lockStream == null)
        {
            if (headless)
            {
                Console.Error.WriteLine("Another LibreHaptics Player instance is already running.");
                return 1;
            }

            _ = DesktopControlPipeServer.TrySendCommand("SHOW", 1500, out _);
            return 0;
        }

        if (headless)
        {
            try
            {
                return RunHeadless(paths);
            }
            finally
            {
                ReleaseLockFile(lockStream, lockFilePath);
            }
        }

        var bootstrap = new DesktopBootstrapContext(paths, minimized, lockStream, lockFilePath);
        DesktopApp.ConfigureBootstrap(bootstrap);

        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            bootstrap.ReleaseLock();
        }
    }

    private static int RunHeadless(DesktopAppPaths paths)
    {
        var capabilities = PlatformCapabilities.CreateDesktop(OperatingSystem.IsWindows(), paths.DefaultPacksDirectory);
        using var controller = new InProcessLoomController(paths, capabilities);
        using var pipeServer = new DesktopControlPipeServer();
        using var shutdownEvent = new ManualResetEventSlim(false);

        pipeServer.EmergencyStopRequested += () => controller.SendCommand(LibreHaptics.Player.Core.LoomIpcContract.ActionKillSwitch);
        pipeServer.QuitRequested += () => shutdownEvent.Set();

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            shutdownEvent.Set();
        };

        using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
        {
            ctx.Cancel = true;
            shutdownEvent.Set();
        });

        using var sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
        {
            ctx.Cancel = true;
            shutdownEvent.Set();
        });

        pipeServer.Start();
        controller.Start();

        Console.WriteLine($"LibreHaptics headless engine started ({capabilities.PlatformSummaryName}).");
        shutdownEvent.Wait();

        Console.WriteLine("LibreHaptics headless shutting down...");
        return 0;
    }

    private static FileStream? TryAcquireSingleInstanceLock(string lockFilePath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(lockFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var fs = new FileStream(
                lockFilePath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);

            fs.SetLength(0);
            byte[] pidBytes = System.Text.Encoding.UTF8.GetBytes($"{Environment.ProcessId}\n");
            fs.Write(pidBytes, 0, pidBytes.Length);
            fs.Flush();
            return fs;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static void ReleaseLockFile(FileStream? lockStream, string lockFilePath)
    {
        try { lockStream?.Dispose(); } catch { }
        try
        {
            if (File.Exists(lockFilePath))
                File.Delete(lockFilePath);
        }
        catch
        {
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<DesktopApp>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
