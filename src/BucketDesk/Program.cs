using System.Runtime.InteropServices;
using System.Text;
using BucketDesk.Core;

namespace BucketDesk;

internal static class Program
{
    [DllImport("kernel32.dll")] private static extern bool AttachConsole(int pid);
    [DllImport("kernel32.dll")] private static extern bool AllocConsole();

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && !args[0].StartsWith("-psn"))
            return RunCli(args);

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Ui.ShowError(null, e.Exception, "Lỗi không mong muốn");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppLog.Write("FATAL " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { AppLog.Write("Task: " + e.Exception); e.SetObserved(); };
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
        return 0;
    }

    private static int RunCli(string[] args)
    {
        // Ứng dụng là WinExe: gắn vào cửa sổ console đang mở (cmd/PowerShell), nếu không có thì mở mới.
        if (!AttachConsole(-1)) AllocConsole();
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var stderr = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true };
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        stdout.WriteLine();
        var store = new AccountStore(AppPaths.Accounts, new DpapiProtector());
        store.Load();
        var settings = AppSettings.Load(AppPaths.Settings);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        try
        {
            return new CliRunner(store, settings, stdout, stderr).RunAsync(args, cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Đã huỷ.");
            return 130;
        }
    }
}

/// <summary>Mã hoá bí mật bằng DPAPI theo người dùng Windows hiện tại.</summary>
internal sealed class DpapiProtector : ISecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("BucketDesk.v1.secrets");
    public byte[] Protect(byte[] data) =>
        System.Security.Cryptography.ProtectedData.Protect(data, Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser);
    public byte[] Unprotect(byte[] data) =>
        System.Security.Cryptography.ProtectedData.Unprotect(data, Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser);
}

internal static class AppLog
{
    private static readonly object Lock = new();
    public static event Action<string>? Line;

    public static void Write(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {message}";
        try
        {
            lock (Lock)
            {
                Directory.CreateDirectory(AppPaths.LogDir);
                File.AppendAllText(Path.Combine(AppPaths.LogDir, $"{DateTime.Now:yyyy-MM-dd}.log"), line + Environment.NewLine);
            }
        }
        catch { }
        Line?.Invoke(line);
    }
}
