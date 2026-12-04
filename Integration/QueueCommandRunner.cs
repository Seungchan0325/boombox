namespace Boombox.Integration;

/// <summary>
/// Runs a queue command (Next / Previous) that came from outside the window: a toast button or a
/// media key. Those handlers can't await, so this observes the task: a failure (stream resolution,
/// network) is logged instead of disappearing as an unobserved exception. A command that arrives
/// before the saved queue is loaded (a cold start from a toast) waits for it first, up to
/// <c>restoreWaitLimit</c>: the sign-in screen may keep it from loading at all.
/// </summary>
public static class QueueCommandRunner
{
    public static readonly TimeSpan DefaultRestoreWaitLimit = TimeSpan.FromSeconds(20);

    /// <returns>True when the command ran and completed.</returns>
    public static async Task<bool> RunAsync(
        string name,
        Func<Task> command,
        Task stateRestored,
        TimeSpan restoreWaitLimit,
        Action<string> log)
    {
        try
        {
            if (!stateRestored.IsCompleted)
            {
                log($"{name}: waiting for the saved queue");
                var finished = await Task.WhenAny(stateRestored, Task.Delay(restoreWaitLimit)).ConfigureAwait(false);
                if (finished != stateRestored)
                {
                    log($"{name}: saved queue not loaded after {restoreWaitLimit.TotalSeconds:F0} s; running anyway");
                }
            }

            await command().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            log($"{name} failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }
}
