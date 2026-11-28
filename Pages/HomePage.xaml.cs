using System.Collections.ObjectModel;
using Boombox.Auth;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.Playback;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Boombox.Pages;

public sealed partial class HomePage : Page
{
    private readonly AuthSessionManager _authSession;
    private readonly EphemeralWebViewLoginService _loginService;
    private readonly IPremiumEntitlementVerifier _premiumVerifier;
    private readonly IInnerTubeClient _innerTube;
    private readonly IAudioPlaybackEngine _playbackEngine;
    private readonly CodecCapabilityProbe _codecProbe;

    private readonly ObservableCollection<Track> _results = [];
    private bool _isUpdatingSeekSlider;

    public HomePage()
    {
        InitializeComponent();

        var services = App.CurrentApp.Services;
        _authSession = services.GetRequiredService<AuthSessionManager>();
        _loginService = services.GetRequiredService<EphemeralWebViewLoginService>();
        _premiumVerifier = services.GetRequiredService<IPremiumEntitlementVerifier>();
        _innerTube = services.GetRequiredService<IInnerTubeClient>();
        _playbackEngine = services.GetRequiredService<IAudioPlaybackEngine>();
        _codecProbe = services.GetRequiredService<CodecCapabilityProbe>();

        ResultsListView.ItemsSource = _results;

        Loaded += HomePage_Loaded;
        Unloaded += HomePage_Unloaded;
    }

    private async void HomePage_Loaded(object sender, RoutedEventArgs e)
    {
        _playbackEngine.SnapshotChanged += OnPlaybackSnapshotChanged;
        ApplySnapshot(_playbackEngine.CurrentSnapshot);

        await _codecProbe.ProbeAsync();
        var restored = await _authSession.TryRestoreSessionAsync();
        UpdateStatus(restored
            ? $"세션 복원됨 ({_authSession.Metadata?.AccountName ?? "로그인됨"}) · Opus={_codecProbe.IsOpusSupported}"
            : $"로그인 필요 · Opus={_codecProbe.IsOpusSupported}");

        if (restored)
        {
            await VerifyPremiumInternalAsync(forceNetwork: false);
        }

        if (!string.IsNullOrWhiteSpace(App.CurrentApp.InitialPlayQuery))
        {
            SearchBox.Text = App.CurrentApp.InitialPlayQuery;
            await RunSearchAsync();
            if (_results.Count > 0)
            {
                await PlayTrackInternalAsync(_results[0]);
            }
        }
    }

    private void HomePage_Unloaded(object sender, RoutedEventArgs e)
    {
        _playbackEngine.SnapshotChanged -= OnPlaybackSnapshotChanged;
    }

    private async void SignInButton_Click(object sender, RoutedEventArgs e)
    {
        SignInButton.IsEnabled = false;
        ShowInfo(InfoBarSeverity.Informational, "로그인", "일회성 WebView2 창에서 Google 계정으로 로그인해 주세요.");
        try
        {
            var result = await _loginService.SignInAsync(DispatcherQueue);
            if (result is null)
            {
                ShowInfo(InfoBarSeverity.Warning, "로그인 취소", "로그인이 완료되지 않았습니다.");
                return;
            }

            await _authSession.SaveNewSessionAsync(result.Cookies, result.Metadata);
            ShowInfo(InfoBarSeverity.Success, "로그인 성공", $"쿠키 {result.Cookies.Count}개 DPAPI 저장 완료. WebView2 프로세스 종료됨.");
            await VerifyPremiumInternalAsync(forceNetwork: true);
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, "로그인 오류", ex.Message);
        }
        finally
        {
            SignInButton.IsEnabled = true;
        }
    }

    private async void VerifyPremiumButton_Click(object sender, RoutedEventArgs e)
    {
        await VerifyPremiumInternalAsync(forceNetwork: true);
    }

    private async Task VerifyPremiumInternalAsync(bool forceNetwork)
    {
        try
        {
            var result = await _premiumVerifier.VerifyAsync(forceNetwork);
            var account = _authSession.Metadata?.AccountName ?? "계정";
            UpdateStatus($"{account} · Premium={result.Status} · Opus={_codecProbe.IsOpusSupported}");

            if (result.Status == PremiumStatus.NotSubscribed)
            {
                ShowInfo(InfoBarSeverity.Warning, "YouTube Premium 필요", "boombox는 YouTube Premium 구독 계정이 필요합니다.");
            }
            else if (result.Status == PremiumStatus.Active)
            {
                ShowInfo(InfoBarSeverity.Success, "Premium 확인 완료", result.Reason ?? "활성 구독 확인됨.");
            }
            else
            {
                ShowInfo(InfoBarSeverity.Informational, $"Premium 상태: {result.Status}", result.Reason ?? string.Empty);
            }
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, "Premium 검증 오류", ex.Message);
        }
    }

    private async void SignOutButton_Click(object sender, RoutedEventArgs e)
    {
        await _playbackEngine.StopAsync();
        await _authSession.SignOutAsync();
        _results.Clear();
        UpdateStatus($"로그아웃됨 · Opus={_codecProbe.IsOpusSupported}");
        ShowInfo(InfoBarSeverity.Informational, "로그아웃 완료", "DPAPI 세션 파일이 안전하게 삭제되었습니다.");
    }

    private async void SearchButton_Click(object sender, RoutedEventArgs e)
    {
        await RunSearchAsync();
    }

    private async void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            await RunSearchAsync();
        }
    }

    private async Task RunSearchAsync()
    {
        var query = SearchBox.Text;
        if (string.IsNullOrWhiteSpace(query))
        {
            return;
        }

        SearchButton.IsEnabled = false;
        try
        {
            var tracks = await _innerTube.SearchSongsAsync(query);
            _results.Clear();
            foreach (var track in tracks)
            {
                _results.Add(track);
            }

            ShowInfo(InfoBarSeverity.Informational, "검색 완료", $"'{query}' 결과 {tracks.Count}곡");
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, "검색 실패", ex.Message);
        }
        finally
        {
            SearchButton.IsEnabled = true;
        }
    }

    private async void ResultsListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not Track track)
        {
            return;
        }

        await PlayTrackInternalAsync(track);
    }

    private async Task PlayTrackInternalAsync(Track track)
    {
        try
        {
            ShowInfo(InfoBarSeverity.Informational, "스트림 해석 중", $"{track.Title} ({track.VideoId})");
            await _playbackEngine.PlayTrackAsync(track);

            if (_playbackEngine is AudioPlaybackEngine engine && engine.CurrentResolvedStream is { } stream)
            {
                ShowInfo(
                    InfoBarSeverity.Success,
                    "스트림 연결됨",
                    $"itag={stream.Itag} · {stream.MimeType} · {stream.ContentLength / 1024} KiB · loudness={stream.LoudnessDb?.ToString("F1") ?? "n/a"} dB");
            }
            else
            {
                DiagnosticInfoBar.IsOpen = false;
            }
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, "재생 실패", ex.ToString());
        }
    }

    private async void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        await _playbackEngine.PlayPauseToggleAsync();
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        await _playbackEngine.StopAsync();
    }

    private async void SeekSlider_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_isUpdatingSeekSlider)
        {
            return;
        }

        await _playbackEngine.SeekAsync(TimeSpan.FromSeconds(SeekSlider.Value));
    }

    private async void VolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_playbackEngine is not null)
        {
            await _playbackEngine.SetVolumeAsync(e.NewValue / 100.0);
        }
    }

    private void OnPlaybackSnapshotChanged(object? sender, PlaybackSnapshot snapshot)
    {
        DispatcherQueue.TryEnqueue(() => ApplySnapshot(snapshot));
    }

    private void ApplySnapshot(PlaybackSnapshot snapshot)
    {
        NowPlayingTitle.Text = snapshot.CurrentTrack?.Title ?? "재생 중인 곡 없음";
        NowPlayingMeta.Text = snapshot.CurrentTrack is { } track
            ? $"{track.ArtistsDisplay} · {snapshot.Status}"
            : $"상태: {snapshot.Status}";

        PositionText.Text = FormatTime(snapshot.Position);
        DurationText.Text = FormatTime(snapshot.Duration);

        _isUpdatingSeekSlider = true;
        try
        {
            SeekSlider.Maximum = Math.Max(1.0, snapshot.Duration.TotalSeconds);
            SeekSlider.Value = Math.Min(SeekSlider.Maximum, snapshot.Position.TotalSeconds);
        }
        finally
        {
            _isUpdatingSeekSlider = false;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.ErrorMessage))
        {
            ShowInfo(InfoBarSeverity.Error, "오디오 엔진 오류", snapshot.ErrorMessage);
        }
    }

    private void UpdateStatus(string text)
    {
        StatusText.Text = text;
    }

    private void ShowInfo(InfoBarSeverity severity, string title, string message)
    {
        DiagnosticInfoBar.Severity = severity;
        DiagnosticInfoBar.Title = title;
        DiagnosticInfoBar.Message = message;
        DiagnosticInfoBar.IsOpen = true;
    }

    private static string FormatTime(TimeSpan time)
        => time.TotalHours >= 1
            ? time.ToString(@"h\:mm\:ss")
            : time.ToString(@"m\:ss");
}
