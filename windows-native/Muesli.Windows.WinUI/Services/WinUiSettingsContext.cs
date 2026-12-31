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
    private int _privacyChanges;

    public WinUiSettingsContext(WinUiLibraryContext library, ISecretStore? secrets = null)
    {
        _secrets = secrets ?? new WindowsCredentialSecretStore(library.Profile.RootDirectory);
        _store = new SettingsStore(library.Profile.SettingsPath, _secrets);
    }

    /// <summary>
    /// Raised after every save, on the saving thread. This is where a setting's live effects belong:
    /// an observer runs for every surface that can change a setting, including Chat.
    /// </summary>
    public event EventHandler<MuesliSettings>? Changed;

    /// <summary>The current settings snapshot. No I/O after the first call.</summary>
    public MuesliSettings Load() => Volatile.Read(ref _snapshot) ?? LoadFromDisk();

    /// <summary>A point in time to pass to <see cref="WasPrivateSince"/>. Take it before reading the settings.</summary>
    public int PrivacyMark
    {
        // Start between complete settings writes, never between the counter and snapshot in Publish.
        get { lock (_gate) return _privacyChanges; }
    }

    /// <summary>
    /// Whether privacy mode is on, or was on at any moment since <paramref name="mark"/>, however
    /// briefly. Every published change counts, in either direction, so this depends neither on when
    /// it is asked nor on when <see cref="Changed"/> is delivered. No I/O after the first load, and no lock.
    /// </summary>
    // The snapshot is read first: Publish counts a change before it makes the change visible.
    public bool WasPrivateSince(int mark) => Load().PrivateMode || Volatile.Read(ref _privacyChanges) != mark;

    /// <summary>
    /// Runs <paramref name="save"/> unless privacy mode was on since <paramref name="mark"/>, and
    /// returns whether it ran. This holds the write lock, so privacy mode cannot come on between the
    /// check and the end of the save. <paramref name="save"/> must be brief and not change settings.
    /// </summary>
    public bool SaveUnlessPrivateSince(int mark, Action save)
    {
        ArgumentNullException.ThrowIfNull(save);
        lock (_gate)
        {
            if (WasPrivateSince(mark)) return false;
            save();
            return true;
        }
    }

    public void Save(MuesliSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        MuesliSettings snapshot;
        lock (_gate)
        {
            snapshot = Write(settings, CurrentForWrite());
        }

        Changed?.Invoke(this, snapshot);
    }

    /// <summary>
    /// Changes individual settings: <paramref name="change"/> gets the latest snapshot, so a setting
    /// saved elsewhere in the meantime is never put back to an older value. A change that leaves
    /// everything as it was writes nothing and raises nothing. Returns the settings now in effect.
    /// </summary>
    /// <remarks>
    /// <paramref name="change"/> runs under the write lock and may run twice, so it must only
    /// describe the edit (<c>settings => settings with { … }</c>).
    /// </remarks>
    public MuesliSettings Update(Func<MuesliSettings, MuesliSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        MuesliSettings snapshot;
        lock (_gate)
        {
            var seen = Load();
            if (change(seen) == seen) return seen;
            var current = CurrentForWrite();
            snapshot = Write(change(current), current);
        }

        Changed?.Invoke(this, snapshot);
        return snapshot;
    }

    /// <summary>Persists and publishes <paramref name="settings"/>. Called under the lock.</summary>
    private MuesliSettings Write(MuesliSettings settings, MuesliSettings current)
    {
        // Save is only suppressed together with LastWarning, which CurrentForWrite rejected.
        var persisted = _store.Save(settings) ?? settings;
        // Secrets never round-trip through the JSON file, so the snapshot keeps the resolved keys.
        var snapshot = persisted with
        {
            ResolvedOpenAIApiKey = current.ResolvedOpenAIApiKey,
            ResolvedOpenRouterApiKey = current.ResolvedOpenRouterApiKey,
            ResolvedCustomLlmApiKey = current.ResolvedCustomLlmApiKey,
            ResolvedAnthropicApiKey = current.ResolvedAnthropicApiKey
        };
        Publish(snapshot);
        return snapshot;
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

    /// <summary>The only place the snapshot changes. Called under the lock.</summary>
    private void Publish(MuesliSettings snapshot)
    {
        if (_snapshot is { } previous && previous.PrivateMode != snapshot.PrivateMode)
            Interlocked.Increment(ref _privacyChanges);
        // Keep the native recognizer language selection in step with the saved choices.
        TranscriptionLanguageSelection.Apply(snapshot.ModelLanguages);
        Volatile.Write(ref _snapshot, snapshot);
    }
}
