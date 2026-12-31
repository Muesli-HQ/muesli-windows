using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.ViewModels;

// "Bring your setup over". It is a step of its own only when another app's dictionary is on this
// PC; everyone else can open it from the Ready checklist.
public partial class OnboardingViewModel
{
    private bool _importOpened;

    public SetupImportViewModel Import { get; }
    public bool ShowImport => Step == OnboardingSteps.Import;

    private bool IncludeImport => Import.HasDetected || _importOpened;
    private IReadOnlyList<int> SetupSteps => OnboardingUseCases.Steps(UseCase, IncludeImport);

    /// <summary>An import that is running finishes on the step that shows its result.</summary>
    private bool ImportIsRunning => ShowImport && Import.IsBusy;

    [RelayCommand]
    private void OpenImport()
    {
        _importOpened = true;
        GoToStep(OnboardingSteps.Import.ToString());
    }

    private void OnImportChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(Import.IsBusy) or nameof(Import.WouldSkip))) return;
        OnPropertyChanged(nameof(NextLabel));
        NextCommand.NotifyCanExecuteChanged();
        BackCommand.NotifyCanExecuteChanged();
    }
}
