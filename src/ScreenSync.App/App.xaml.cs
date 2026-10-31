using System.Windows;
using ScreenSync.App.Services;
using Serilog;
namespace ScreenSync.App;
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        AppLogging.Initialize();
        DispatcherUnhandledException += (_, args) => Log.Fatal(args.Exception, "Unhandled UI exception");
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Log.Fatal(args.ExceptionObject as Exception, "Unhandled application exception; terminating {IsTerminating}", args.IsTerminating);
            AppLogging.ShutdownAsync().GetAwaiter().GetResult();
        };
        TaskScheduler.UnobservedTaskException += (_, args) => Log.Error(args.Exception, "Unobserved background task exception");
        base.OnStartup(e);
    }
    protected override void OnExit(ExitEventArgs e)
    {
        AppLogging.ShutdownAsync().GetAwaiter().GetResult();
        base.OnExit(e);
    }
}
