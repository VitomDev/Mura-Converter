using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Mura_Converter;

public partial class App : Application
{
    private SingleInstance? instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Software rendering: the window is simple, and Direct3D would load the
        // graphics driver (~45 MB with NVIDIA) and keep a render thread busier.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        instance = SingleInstance.TryAcquire(e.Args);
        if (instance == null)
        {
            Shutdown();
            return;
        }

        var launch = LaunchArgs.Parse(e.Args);
        var window = new MainWindow(launch);
        instance.Listen(args => Dispatcher.BeginInvoke(() => window.HandleLaunch(LaunchArgs.Parse(args), fromOtherInstance: true)));
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }
}
