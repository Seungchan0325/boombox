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

        // Only for the instance that stays running, and before XAML loads any resource.
        Boombox.Core.AppLanguage.ApplyAtStartup(new Boombox.Storage.SettingsStore().Current.Language);

        var startMinimizedToTray = activationArgs.Kind == ExtendedActivationKind.StartupTask;
        var initialPlayQuery = ParsePlayQuery(args);

        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App(mainInstance, startMinimizedToTray, activationArgs, initialPlayQuery);
        });

        // The UI thread has ended. A sign-in that was open when the app quit leaves its profile
        // folder; delete it once its browser has exited (the rest is swept at the next start).
        Boombox.Auth.EphemeralWebViewLoginService.CleanUpAfterShutdown(TimeSpan.FromSeconds(3));
        return 0;
    }

    /// <summary>Value of <c>--play-query &lt;text&gt;</c>, if present.</summary>
    internal static string? ParsePlayQuery(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (args[i].Equals("--play-query", StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrWhiteSpace(args[i + 1]) ? null : args[i + 1];
            }
        }

        return null;
    }

    /// <summary>
    /// Splits a launch argument string (as delivered to a redirected activation) into arguments,
    /// honouring double quotes, then reads <c>--play-query</c>.
    /// </summary>
    internal static string? ParsePlayQuery(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        var args = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        var hasToken = false;
        foreach (var ch in commandLine)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
            }
            else if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (hasToken)
                {
                    args.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
            }
            else
            {
                current.Append(ch);
                hasToken = true;
            }
        }

        if (hasToken)
        {
            args.Add(current.ToString());
        }

        return ParsePlayQuery(args);
    }
}
