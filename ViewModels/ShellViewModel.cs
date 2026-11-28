using System.Collections.ObjectModel;
using Boombox.Auth;
using Boombox.Core;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.ViewModels;

public sealed partial class ShellViewModel : ObservableObject
{
    private readonly AuthSessionManager _authSession;
    private readonly IInnerTubeClient _innerTube;
    private readonly IAudioPlaybackEngine _playbackEngine;

    private CancellationTokenSource? _suggestCts;

    public PlayerBarViewModel PlayerBar { get; }

    public ObservableCollection<string> SearchSuggestions { get; } = [];

    [ObservableProperty]
    public partial string SelectedNavTag { get; set; }

    [ObservableProperty]
    public partial string SearchQuery { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLyricsPanelActive))]
    [NotifyPropertyChangedFor(nameof(IsQueuePanelActive))]
    public partial bool IsRightPanelOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLyricsTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsQueueTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsLyricsPanelActive))]
    [NotifyPropertyChangedFor(nameof(IsQueuePanelActive))]
    public partial string RightPanelTab { get; set; }

    [ObservableProperty]
    public partial string AccountName { get; set; }

    [ObservableProperty]
    public partial string AccountInitials { get; set; }

    [ObservableProperty]
    public partial string PremiumStatusText { get; set; }

    [ObservableProperty]
    public partial bool IsBannerOpen { get; set; }

    [ObservableProperty]
    public partial string BannerTitle { get; set; }

    [ObservableProperty]
    public partial string BannerMessage { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity BannerSeverity { get; set; }

    public bool IsLyricsTabSelected => string.Equals(RightPanelTab, "lyrics", StringComparison.Ordinal);
    public bool IsQueueTabSelected => string.Equals(RightPanelTab, "queue", StringComparison.Ordinal);
    public bool IsLyricsPanelActive => IsRightPanelOpen && IsLyricsTabSelected;
    public bool IsQueuePanelActive => IsRightPanelOpen && IsQueueTabSelected;

    public ShellViewModel(
        AuthSessionManager authSession,
        IInnerTubeClient innerTube,
        IAudioPlaybackEngine playbackEngine,
        PlayerBarViewModel playerBar)
    {
        _authSession = authSession;
        _innerTube = innerTube;
        _playbackEngine = playbackEngine;
        PlayerBar = playerBar;

        SelectedNavTag = "home";
        SearchQuery = string.Empty;
        RightPanelTab = "lyrics";
        AccountName = "boombox 사용자";
        AccountInitials = "B";
        PremiumStatusText = "YouTube Premium";
        BannerTitle = string.Empty;
        BannerMessage = string.Empty;
        BannerSeverity = InfoBarSeverity.Informational;

        PlayerBar.PropertyChanged += OnPlayerBarPropertyChanged;
        RefreshAccountSummary();
    }

    private void OnPlayerBarPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(PlayerBarViewModel.ErrorMessage), StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(PlayerBar.ErrorMessage))
        {
            ShowBanner(InfoBarSeverity.Error, "재생 오류", PlayerBar.ErrorMessage);
        }
    }

    public event EventHandler<(string PageTag, object? Parameter)>? NavigationRequested;
    public event EventHandler? SignedOutRequested;

    public void RefreshAccountSummary()
    {
        var meta = _authSession.Metadata;
        var displayName = !string.IsNullOrWhiteSpace(meta?.AccountName)
            ? meta.AccountName
            : "boombox 사용자";

        AccountName = displayName;
        AccountInitials = UiFormat.GetInitials(displayName);

        var verification = _authSession.LastPremiumVerification;
        PremiumStatusText = verification?.Status switch
        {
            PremiumStatus.Active => "YouTube Premium · 활성",
            PremiumStatus.GracePeriodOffline => "YouTube Premium · 오프라인 유예",
            PremiumStatus.NotSubscribed => "YouTube 무료 계정",
            _ => "YouTube Music"
        };
    }

    public void NavigateTo(string pageTag, object? parameter = null)
    {
        if (pageTag is "home" or "explore" or "library" or "offline" or "settings")
        {
            SelectedNavTag = pageTag;
        }

        NavigationRequested?.Invoke(this, (pageTag, parameter));
    }

    public void SubmitSearch(string? query)
    {
        var trimmed = query?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return;
        }

        SearchQuery = trimmed;
        NavigationRequested?.Invoke(this, ("search", trimmed));
    }

    public async Task UpdateSearchSuggestionsAsync(string? input)
    {
        var previous = Interlocked.Exchange(ref _suggestCts, null);
        previous?.Cancel();
        previous?.Dispose();

        var trimmed = input?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length < 2)
        {
            SearchSuggestions.Clear();
            return;
        }

        var cts = new CancellationTokenSource();
        _suggestCts = cts;

        try
        {
            await Task.Delay(300, cts.Token);
            var suggestions = await _innerTube.GetSearchSuggestionsAsync(trimmed, cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            SearchSuggestions.Clear();
            foreach (var item in suggestions.Take(6))
            {
                SearchSuggestions.Add(item);
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore superseded suggestion debounce.
        }
        catch
        {
            // Keep typing responsive if suggestions fail.
        }
    }

    [RelayCommand]
    private void ToggleRightPanel(string? tab)
    {
        var normalized = string.IsNullOrWhiteSpace(tab) ? RightPanelTab : tab;
        if (IsRightPanelOpen && string.Equals(RightPanelTab, normalized, StringComparison.Ordinal))
        {
            IsRightPanelOpen = false;
            return;
        }

        RightPanelTab = normalized;
        IsRightPanelOpen = true;
    }

    [RelayCommand]
    private void CloseRightPanel()
    {
        IsRightPanelOpen = false;
    }

    [RelayCommand]
    private void OpenSettings()
    {
        NavigateTo("settings");
    }

    [RelayCommand]
    private async Task SignOutAsync()
    {
        IsRightPanelOpen = false;
        await _playbackEngine.StopAsync();
        await _authSession.SignOutAsync();
        SignedOutRequested?.Invoke(this, EventArgs.Empty);
    }

    public void ShowBanner(InfoBarSeverity severity, string title, string message)
    {
        BannerSeverity = severity;
        BannerTitle = title;
        BannerMessage = message;
        IsBannerOpen = true;
    }
}
