using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Services;

/// <summary>
/// The app's single source of settings: an immutable in-memory snapshot, read from disk once and
/// replaced atomically on every save.
/// </summary>
/// <remarks>
/// <see cref="Load"/> used to read the JSON file and three Windows Credential Manager entries on every
/// call, and it was called on hotkey events, indicator updates, live-transcript ticks and per model
/// snapshot, often on the UI thread. Reads are now a field access and safe from any thread, because
/// <see cref="MuesliSettings"/> is an immutable record that callers change with <c>with</c>.
/// The app owns the settings file; another process editing it while the app runs is not picked up
/// until restart.
/// </remarks>
public sealed class WinUiSettingsContext
{
    private readonly SettingsStore _store;
    private readonly ISecretStore _secrets;
    private readonly object _gate = new();
    private MuesliSettings? _snapshot;

    public WinUiSettingsContext(WinUiLibraryContext library, ISecretStore? secrets = null)
    {
        _secrets = secrets ?? new WindowsCredentialSecretStore(library.Profile.RootDirectory);
        _store = new SettingsStore(library.Profile.SettingsPath, _secrets);
    }

    public event EventHandler<MuesliSettings>? Changed;

    public event Action<string>? SaveFailed;

    /// <summary>The profile's protected credential store.</summary>
    public ISecretStore Secrets => _secrets;

    /// <summary>The current settings snapshot. No I/O after the first call.</summary>
    public MuesliSettings Load() => Volatile.Read(ref _snapshot) ?? LoadFromDisk();

    public bool TrySave(Func<MuesliSettings, MuesliSettings> change, Action<string>? showProblem = null)
    {
        try
        {
            Save(change(Load()));
            return true;
        }
        catch (Exception exception) when (IsSaveFailure(exception))
        {
            new AppLogService().Error("Settings could not be saved.", exception);
            (showProblem ?? SaveFailed)?.Invoke(exception is InvalidOperationException
                ? exception.Message
                : $"That change could not be saved: {exception.Message}");
            return false;
        }
    }

    public static bool IsSaveFailure(Exception exception) =>
        exception is InvalidOperationException or IOException or UnauthorizedAccessException;

    public void Save(MuesliSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        MuesliSettings snapshot;
        lock (_gate)
        {
            var current = CurrentForWrite();
            // Save is only suppressed together with LastWarning, which was rejected above.
            var persisted = _store.Save(settings) ?? settings;
            // Secrets never round-trip through the JSON file, so the snapshot keeps the resolved keys.
            snapshot = persisted with
            {
                ResolvedOpenAIApiKey = current.ResolvedOpenAIApiKey,
                ResolvedOpenRouterApiKey = current.ResolvedOpenRouterApiKey,
                ResolvedCustomLlmApiKey = current.ResolvedCustomLlmApiKey,
                ResolvedAnthropicApiKey = current.ResolvedAnthropicApiKey,
                ResolvedGeminiApiKey = current.ResolvedGeminiApiKey
            };
            Publish(snapshot);
        }

        Changed?.Invoke(this, snapshot);
    }

    public void SaveProviderKeys(string openAI, string openRouter, string? customLlm = null)
    {
        lock (_gate)
        {
            var current = CurrentForWrite();
            var resolvedOpenAI = openAI.Trim();
            var resolvedOpenRouter = openRouter.Trim();
            var resolvedCustom = current.ResolvedCustomLlmApiKey;
            try
            {
                _secrets.Write(SettingsStore.OpenAISecretKey, resolvedOpenAI);
                _secrets.Write(SettingsStore.OpenRouterSecretKey, resolvedOpenRouter);
                if (customLlm is not null)
                {
                    resolvedCustom = customLlm.Trim();
                    if (resolvedCustom.Length == 0)
                    {
                        _secrets.Delete(SettingsStore.CustomLlmSecretKey);
                    }
                    else
                    {
                        _secrets.Write(SettingsStore.CustomLlmSecretKey, resolvedCustom);
                    }
                }
            }
            catch
            {
                // Some keys may already be written; re-read so the snapshot matches the credential store.
                ReloadFromDisk();
                throw;
            }

            Publish(current with
            {
                ResolvedOpenAIApiKey = resolvedOpenAI,
                ResolvedOpenRouterApiKey = resolvedOpenRouter,
                ResolvedCustomLlmApiKey = resolvedCustom
            });
        }
    }

    /// <summary>
    /// Writes one provider key, leaving the other credentials untouched. An empty value removes it.
    /// </summary>
    public void SaveProviderKey(string secretKey, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (_gate)
        {
            var current = CurrentForWrite();
            var resolved = value.Trim();
            var updated = secretKey switch
            {
                SettingsStore.OpenAISecretKey => current with { ResolvedOpenAIApiKey = resolved },
                SettingsStore.OpenRouterSecretKey => current with { ResolvedOpenRouterApiKey = resolved },
                SettingsStore.CustomLlmSecretKey => current with { ResolvedCustomLlmApiKey = resolved },
                SettingsStore.AnthropicSecretKey => current with { ResolvedAnthropicApiKey = resolved },
                SettingsStore.GeminiSecretKey => current with { ResolvedGeminiApiKey = resolved },
                _ => throw new ArgumentOutOfRangeException(nameof(secretKey), secretKey, "Unknown provider key.")
            };
            if (resolved.Length == 0)
            {
                _secrets.Delete(secretKey);
            }
            else
            {
                _secrets.Write(secretKey, resolved);
            }

            Publish(updated);
        }
    }

    /// <summary>
    /// The snapshot to base a write on. A load can leave a one-off warning (a file recovered from
    /// its backup, a transient Credential Manager failure). Before the snapshot, every save re-read
    /// the file first, which cleared such warnings; re-read here the same way so they cannot block
    /// saves for the rest of the session. A persistent condition (a newer schema) still refuses.
    /// </summary>
    private MuesliSettings CurrentForWrite()
    {
        var current = Load();
        if (_store.LastWarning is not null)
        {
            current = ReloadFromDisk();
        }

        if (_store.LastWarning is { } warning)
            throw new InvalidOperationException(warning);
        return current;
    }

    private MuesliSettings ReloadFromDisk()
    {
        lock (_gate)
        {
            var settings = _store.Load();
            Publish(settings);
            return settings;
        }
    }

    private MuesliSettings LoadFromDisk()
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _snapshot) is { } loaded) return loaded;
            var settings = _store.Load();
            // A load that falls back to defaults is otherwise invisible: the app just behaves
            // as if it had never been set up.
            new AppLogService().Info(
                $"Settings loaded. onboardingCompleted={settings.OnboardingCompleted}; " +
                $"hotkey={settings.Hotkey}; dictationModel={settings.DictationModelId}; " +
                $"warning={_store.LastWarning ?? "none"}");
            Publish(settings);
            return settings;
        }
    }

    private void Publish(MuesliSettings snapshot)
    {
        // Keep the native recognizer language selection in step with the saved choices.
        TranscriptionLanguageSelection.Apply(snapshot.ModelLanguages);
        BodhanModels.OutputModeSetting = snapshot.BodhanOutputMode;
        Volatile.Write(ref _snapshot, snapshot);
    }
}
