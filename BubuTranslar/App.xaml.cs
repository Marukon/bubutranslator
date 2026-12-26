using System;
using System.IO;
using System.Linq;
using System.Windows;
using BubuTranslar.Models;
using BubuTranslar.Services;

namespace BubuTranslar;

public partial class App : Application
{
    private static bool? _enableLogging;
    public static bool IsLoggingEnabled
    {
        get
        {
            _enableLogging ??= TranslationConfig.Load().EnableLogging;
            return _enableLogging.Value;
        }
        set => _enableLogging = value;
    }

    public App()
    {
        DispatcherUnhandledException += (s, e) =>
        {
            if (IsLoggingEnabled)
            {
                try
                {
                    string log = $"[DispatcherUnhandledException] {DateTime.Now}: {e.Exception}";
                    File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "crash.log"), log + Environment.NewLine);
                }
                catch { }
            }
            e.Handled = false;
        };

        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            if (IsLoggingEnabled)
            {
                try
                {
                    string log = $"[AppDomain.UnhandledException] {DateTime.Now}: {e.ExceptionObject}";
                    File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "crash.log"), log + Environment.NewLine);
                }
                catch { }
            }
        };
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        if (IsLoggingEnabled)
        {
            try { File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app.log"), $"[App] OnStartup called at {DateTime.Now}{Environment.NewLine}"); } catch { }
        }
        base.OnStartup(e);

        try
        {
            var cfg = TranslationConfig.Load();
            ThemeManager.ApplyTheme(cfg.IsDarkTheme);
        }
        catch { }

        if (e.Args.Contains("--gen-icon"))
        {
            string target = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "app.ico");
            IconBuilder.Generate(target);
            Shutdown(0);
            return;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (IsLoggingEnabled)
        {
            try { File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app.log"), $"[App] OnExit called with code {e.ApplicationExitCode} at {DateTime.Now}{Environment.NewLine}"); } catch { }
        }
        base.OnExit(e);
    }
}
