using System.Windows;
using System.Windows.Threading;
using GMZOpt.Helpers;
using GMZOpt.Services;

namespace GMZOpt;

public partial class App : Application
{
    public static bool StartedWithMinimizedFlag { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        StartedWithMinimizedFlag = e.Args.Any(arg =>
            string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase));

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        base.OnStartup(e);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LocalLogger.Error("Exceção não tratada na interface WPF.", e.Exception);
        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            LocalLogger.Error("Exceção crítica de domínio.", ex);
        }
    }
}
