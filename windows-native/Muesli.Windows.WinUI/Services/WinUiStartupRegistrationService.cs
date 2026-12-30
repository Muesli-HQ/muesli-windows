using Muesli.Windows.Core.Contracts;
using Windows.ApplicationModel;

namespace Muesli.Windows.WinUI.Services;

public sealed class WinUiStartupRegistrationService : IStartupRegistrationService
{
    public const string TaskId = "MuesliWinUiStartup";
    private const string DisabledByUser = "Windows has disabled startup for Muesli. Re-enable it in Windows Settings > Apps > Startup.";

    public async Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var task = await StartupTask.GetAsync(TaskId);
        return task.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
    }

    public async Task<string?> GetRestrictionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return (await StartupTask.GetAsync(TaskId)).State switch
        {
            // Turned off in Task Manager or Windows Settings. Only the user can turn it on again, there.
            StartupTaskState.DisabledByUser => DisabledByUser,
            StartupTaskState.DisabledByPolicy => "A policy on this PC keeps startup off for Muesli.",
            StartupTaskState.EnabledByPolicy => "A policy on this PC keeps startup on for Muesli.",
            _ => null
        };
    }

    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var task = await StartupTask.GetAsync(TaskId);
        if (!enabled)
        {
            task.Disable();
            return;
        }

        var state = await task.RequestEnableAsync();
        if (state is not (StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy))
        {
            throw new InvalidOperationException(state == StartupTaskState.DisabledByUser
                ? DisabledByUser
                : $"Windows did not enable the startup task ({state}).");
        }
    }
}
