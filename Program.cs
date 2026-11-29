using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using WinRT;

namespace Boombox;

public static class Program
{
    private const string InstanceKey = "Boombox.MainInstance.v1";

    [STAThread]
    public static int Main(string[] args)
    {
        ComWrappersSupport.InitializeComWrappers();

        // Windows App SDK rule: register for toast activation before reading the activation arguments.
        Boombox.Integration.TrackToastNotificationService.RegisterEarly();

        var activationArgs = AppInstance.GetCurrent().GetActivatedEventArgs();
        var mainInstance = AppInstance.FindOrRegisterForKey(InstanceKey);

        if (!mainInstance.IsCurrent)
        {
            // Redirect activation (e.g. Start menu re-launch or JumpList) before initializing XAML/GPU.
            mainInstance.RedirectActivationToAsync(activationArgs).AsTask().GetAwaiter().GetResult();
            return 0;
        }

        var startMinimizedToTray = activationArgs.Kind == ExtendedActivationKind.StartupTask;
        string? initialPlayQuery = null;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--play-query", StringComparison.OrdinalIgnoreCase))
            {
                initialPlayQuery = args[i + 1];
                break;
            }
        }

        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App(mainInstance, startMinimizedToTray, activationArgs, initialPlayQuery);
        });

        return 0;
    }
}
