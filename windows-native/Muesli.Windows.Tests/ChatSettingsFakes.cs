using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services.Chat;

namespace Muesli.Windows.Tests;

internal static class ChatSettingsCatalogExtensions
{
    /// <summary>For requests that finish without waiting, which is all of them when nobody has to be asked.</summary>
    public static string Execute(this ChatSettingsCatalog catalog, ChatSettingsCall call, CancellationToken cancellationToken = default) =>
        catalog.ExecuteAsync(call, cancellationToken).GetAwaiter().GetResult();
}

/// <summary>The Windows startup task, without Windows.</summary>
internal sealed class FakeStartup : IStartupRegistrationService
{
    public bool Enabled { get; set; }
    public string? Restriction { get; set; }
    /// <summary>What Windows does with a request, in place of accepting it.</summary>
    public Action<bool>? OnSet { get; set; }
    public List<bool> Requests { get; } = [];

    public Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default) => Task.FromResult(Enabled);
    public Task<string?> GetRestrictionAsync(CancellationToken cancellationToken = default) => Task.FromResult(Restriction);

    public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        Requests.Add(enabled);
        if (OnSet is { } act) act(enabled);
        else Enabled = enabled;
        return Task.CompletedTask;
    }
}
