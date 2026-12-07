using Avalonia;
using System;

namespace FinanceTracker.Mac;

internal sealed class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash(e.ExceptionObject?.ToString() ?? "Unknown exception");
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            LogCrash(ex.ToString());
            Environment.ExitCode = 1;
        }
    }

    private static void LogCrash(string message)
    {
        Console.Error.WriteLine(message);
        try
        {
            var directory = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", "FinanceTracker");
            System.IO.Directory.CreateDirectory(directory);
            System.IO.File.AppendAllText(System.IO.Path.Combine(directory, "crash.log"), $"{DateTimeOffset.Now:O}\n{message}\n\n");
        }
        catch { /* Preserve the original exception on stderr. */ }
    }
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}
