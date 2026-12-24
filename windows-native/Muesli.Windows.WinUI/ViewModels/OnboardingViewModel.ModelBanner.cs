using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public partial class OnboardingViewModel
{
    private static readonly TimeSpan ReadyNoticeDuration = TimeSpan.FromSeconds(6);
    private DispatcherQueueTimer? _readyNoticeTimer;
    private string _downloadingModel = "";
    private string _readyModel = "";

    [ObservableProperty] public partial string ModelBannerText { get; private set; } = "";
    [ObservableProperty] public partial double ModelBannerProgress { get; private set; }
    [ObservableProperty] public partial bool IsModelBannerBusy { get; private set; }
    [ObservableProperty] public partial bool IsModelBannerIndeterminate { get; private set; }
    [ObservableProperty] public partial bool IsModelBannerFailed { get; private set; }
    [ObservableProperty] public partial bool IsModelBannerReady { get; private set; }

    public bool ShowModelBanner =>
        ModelBannerText.Length > 0 && Step is not (OnboardingSteps.Model or OnboardingSteps.Test);

    partial void OnModelBannerTextChanged(string value) => OnPropertyChanged(nameof(ShowModelBanner));

    private void RefreshModelBanner()
    {
        var busy = _modelRoles.FirstOrDefault(role => role.IsBusy);
        var failed = busy is null ? _modelRoles.FirstOrDefault(role => role.CanRetry) : null;
        if (busy is not null)
        {
            StopReadyNotice();
            _downloadingModel = ModelName(busy);
        }
        else
        {
            if (_downloadingModel.Length > 0 && _modelRoles.All(role => role.IsReady)) ShowReadyNotice(_downloadingModel);
            _downloadingModel = "";
        }

        IsModelBannerBusy = busy is not null;
        IsModelBannerIndeterminate = busy?.IsProgressIndeterminate == true;
        ModelBannerProgress = busy?.ProgressValue ?? 0;
        IsModelBannerFailed = failed is not null;
        IsModelBannerReady = busy is null && failed is null && _readyModel.Length > 0;
        ModelBannerText = (busy ?? failed)?.StatusText ?? (_readyModel.Length > 0 ? $"{_readyModel} ready" : "");
        OnPropertyChanged(nameof(ShowModelBanner));
    }

    private void ShowReadyNotice(string model)
    {
        _readyModel = model;
        _readyNoticeTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _readyNoticeTimer.Interval = ReadyNoticeDuration;
        _readyNoticeTimer.IsRepeating = false;
        _readyNoticeTimer.Tick += (_, _) =>
        {
            StopReadyNotice();
            RefreshModelBanner();
        };
        _readyNoticeTimer.Start();
    }

    private void StopReadyNotice()
    {
        _readyNoticeTimer?.Stop();
        _readyNoticeTimer = null;
        _readyModel = "";
    }
}
