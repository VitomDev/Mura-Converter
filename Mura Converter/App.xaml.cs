using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Mura_Converter;

public partial class App : Application
{
    private SingleInstance? instance;
    private bool showingError;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, error) => ErrorLog.Write(error.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, error) => ErrorLog.Write(error.Exception);

        if (LaunchArgs.IsQuit(e.Args))
        {
            SingleInstance.QuitRunning();
            Shutdown();
            return;
        }

        // Software rendering: the window is simple, and Direct3D would load the
        // graphics driver (~45 MB with NVIDIA) and keep a render thread busier.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        instance = SingleInstance.TryAcquire(LaunchArgs.WithFullFolder(e.Args));
        if (instance == null)
        {
            Shutdown();
            return;
        }

        var launch = LaunchArgs.Parse(e.Args);
        var window = new MainWindow(launch);
        instance.Listen(args => Dispatcher.BeginInvoke(() =>
        {
            if (LaunchArgs.IsQuit(args))
                window.Quit();
            else
                window.HandleLaunch(LaunchArgs.Parse(args), fromOtherInstance: true);
        }));
        window.Show();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        (MainWindow as MainWindow)?.EndSession();
        base.OnSessionEnding(e);
    }

    /// <summary>Mura stays open so that the other downloads can go on, but never hides that something failed.</summary>
    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var log = ErrorLog.Write(e.Exception);
        // Without a window there is nothing to go back to: let it end.
        if (MainWindow is not { IsLoaded: true })
            return;

        e.Handled = true;
        if (showingError)
            return;
        showingError = true;
        try
        {
            MessageBox.Show(
                "Something went wrong, and what Mura was doing may be unfinished: check your downloads and settings.\n\n" +
                e.Exception.Message + (log == null ? "" : "\n\nDetails: " + log),
                "Mura Converter", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            showingError = false;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }
}
