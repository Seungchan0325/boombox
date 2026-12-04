using Boombox.Core;
using Windows.ApplicationModel;

namespace Boombox.Integration;

public sealed record StartupTaskStatus(bool IsAvailable, bool IsEnabled, bool CanToggle, string Description);

/// <summary>
/// "Start with Windows" via the manifest's <c>windows.startupTask</c> (<c>BoomboxStartupTask</c>).
/// A startup launch is quiet: Program.cs routes it straight to the tray (Stage 1).
/// </summary>
public sealed class StartupTaskService
{
    public const string TaskId = "BoomboxStartupTask";

    public async Task<StartupTaskStatus> GetStatusAsync()
    {
        try
        {
            var task = await StartupTask.GetAsync(TaskId);
            return Describe(task.State);
        }
        catch (Exception ex)
        {
            Core.DiagLog.Write("Startup", $"StartupTask.GetAsync failed: {ex.Message}");
            return new StartupTaskStatus(false, false, false, Loc.Get("Startup_Unavailable"));
        }
    }

    public async Task<StartupTaskStatus> SetEnabledAsync(bool enabled)
    {
        try
        {
            var task = await StartupTask.GetAsync(TaskId);
            if (enabled)
            {
                if (task.State is StartupTaskState.Disabled)
                {
                    return Describe(await task.RequestEnableAsync());
                }
            }
            else if (task.State is StartupTaskState.Enabled)
            {
                task.Disable();
            }

            return Describe(task.State);
        }
        catch (Exception ex)
        {
            Core.DiagLog.Write("Startup", $"StartupTask toggle failed: {ex.Message}");
            return new StartupTaskStatus(false, false, false, Loc.Get("Startup_ToggleFailed"));
        }
    }

    private static StartupTaskStatus Describe(StartupTaskState state) => state switch
    {
        StartupTaskState.Enabled => new(true, true, true, Loc.Get("Startup_Enabled")),
        StartupTaskState.EnabledByPolicy => new(true, true, false, Loc.Get("Startup_EnabledByPolicy")),
        StartupTaskState.DisabledByPolicy => new(true, false, false, Loc.Get("Startup_DisabledByPolicy")),
        StartupTaskState.DisabledByUser => new(true, false, false, Loc.Get("Startup_DisabledByUser")),
        // Disabled (off, and the user may turn it on): describe the off state, not what "on" does.
        _ => new(true, false, true, Loc.Get("Startup_Disabled"))
    };
}
