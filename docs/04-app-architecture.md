# 04. Boombox Deck 애플리케이션 아키텍처 · 데이터베이스 · UI/UX 및 구현 설계서

> [!NOTE]
> 본 문서는 루트 단일 프로젝트([boombox.csproj](../boombox.csproj))와 `winapp` CLI 개발 워크플로우를 기준으로, 앞서 작성된 3개 핵심 기술 명세([01-innertube-api.md](./01-innertube-api.md), [02-native-playback.md](./02-native-playback.md), [03-authentication.md](./03-authentication.md))를 하나로 통합하는 **전체 애플리케이션 아키텍처 개요**입니다.

---

## 1. 단일 프로젝트 모듈 · 네임스페이스 아키텍처

루트에 위치한 단일 WinUI 3 MSIX 프로젝트(`boombox.csproj`, 출력 실행 파일: **`boombox.exe`**, Store 패키지 ID: **`seungchan.BoomboxDeck`**, 사용자 표시 앱 이름: **`Boombox Deck`**, C# 네임스페이스: **`Boombox`**)를 유지하면서, 코드베이스 내부는 **엄격한 단방향 폴더·네임스페이스 경계**로 모듈화합니다. 이 구조는 `dotnet build`·`winapp run`·`winapp ui`·`winapp package` 명령을 프로젝트 루트에서 바로 실행할 수 있고, MSIX 단일 패키지 빌드 속도 및 NativeAOT 트리밍 분석도 단순하게 유지합니다.

### 1.1 디렉터리 및 네임스페이스 구조

```text
boombox/
├── boombox.csproj                 # WinUI 3 MSIX 앱 (net11.0-windows10.0.26100.0, Release NativeAOT 기본)
├── Package.appxmanifest           # MSIX 매니페스트 (seungchan.BoomboxDeck, StartupTask, internetClient, runFullTrust)
├── app.manifest                   # Win32 DPI 인식 · OS 호환성 매니페스트
├── NativeMethods.txt              # CsWin32 생성 대상 Win32 API (GetDpiForWindow, SetWindowSubclass, Shell_NotifyIcon 등)
├── Program.cs                     # 조기 토스트 등록, 단일 인스턴스(AppInstance), StartupTask·언어 선적용 진입점
├── App.xaml / App.xaml.cs         # DI 컨테이너 부트스트랩 · 전역 예외 · 서비스 수명주기
├── MainWindow.xaml / .cs          # 단일 HWND 셸 (Mica, CompactOverlay, Stage 2 언로드/트레이 호스트)
│
├── Core/                          # [계층 0] 순수 도메인 모델 · 공통 인터페이스 (외부/UI 무의존)
│   ├── Models/                    # DomainModels, AuthAndPlaybackModels, OfflineModels, PlaybackFailure
│   ├── Abstractions/              # ServiceContracts.cs (IAuthSessionProvider, IPoTokenProvider, IPremiumEntitlementVerifier,
│   │                              # IInnerTubeClient, IInnerTubeWriteClient, IStreamResolver, IAudioPlaybackEngine,
│   │                              # IQueueService, ILyricsService, ICacheStore, IOfflineSyncService, IIdleMemoryController)
│   └── AppLanguage.cs / AppLanguageSetting.cs / ArtworkUrl.cs / BackdropBlur.cs / BrowsePages.cs
│       CollectionPaging.cs / DiagLog.cs / Loc.cs / PerfLog.cs / SpringValue.cs / UiActivityGate.cs / UiFormat.cs
│
├── Auth/                          # [계층 1] 03-authentication.md 구현체
│   ├── EphemeralWebViewLoginService.cs         # 520×700 DIP 일회성 로그인 창 + Shutdown/sweep 회수
│   ├── AuthenticatedEphemeralWebViewRunner.cs  # IPoTokenProvider (HWND_MESSAGE STATIC 호스트)
│   ├── SapisidHashGenerator.cs                 # SAPISIDHASH / 1PHASH / 3PHASH + _u 서명
│   ├── DpapiSessionStore.cs                    # DataProtectionProvider("LOCAL=user") + File.Replace 원자적 교체
│   ├── AuthSessionManager.cs                   # IAuthSessionProvider + 쿠키 로테이션 병합 + 루프 감지
│   ├── InnerTubeAuthHandler.cs                 # DelegatingHandler (UseCookies=false, 5홉 수동 리다이렉트)
│   └── CompositePremiumVerifier.cs             # 2중 Premium 신호 검증 + 12시간 캐시 + 오프라인 7일 유예
│
├── InnerTube/                     # [계층 2] 01-innertube-api.md 구현체
│   ├── InnerTubeClient.cs / InnerTubeWriteClient.cs / InnerTubeJsonContext.cs / FeedMemoryCache.cs
│   ├── Parsers/                                # BootstrapParser, BrowseFeedParser, FeedbackParser, LibraryAndDetailParsers,
│   │                                           # QueueParser, RendererParsers, SearchParser (+ Parsing/JsonElementExtensions.cs)
│   ├── Streaming/                              # WebRemixStreamResolver, AudioFormatPriority, PlayerScriptProvider,
│   │                                           # PlayerScriptBundle, PlayerScriptMemo, DecipherSnippetCache, AcornimaJintDecipher, PlayabilityReader
│   ├── Lyrics/                                 # CompositeLyricsService, LyricsPipeline, LrcLibClient, LrcParser, YtmLyricsParser,
│   │                                           # LyricsMatching, LyricsLookupTiming (YTM + 300ms 헤지 LRCLIB)
│   └── Telemetry/                              # PlaybackTelemetryReporter (stats/playback & watchtime)
│
├── Storage/                       # [계층 2] SQLite · 스마트 LRU 캐시 · 오프라인 저장 · 설정
│   ├── BoomboxDatabase.cs                      # Microsoft.Data.Sqlite (Private 캐시 · WAL · busy_timeout 5000 · v4)
│   ├── StorageJsonContext.cs                   # AppDataPaths & AOT Source Gen JSON 컨텍스트
│   ├── SettingsStore.cs                        # settings.json 로드/저장
│   ├── StreamCacheRepository.cs                # LRU 스트림 캐시 메타데이터 & 85% 목표 일괄 Eviction
│   ├── OfflineRepository.cs                    # 오프라인 트랙/재생목록 · 참조 카운팅 · 7일 유예 정리
│   ├── LyricsCacheRepository.cs                # 가사 + 네거티브 캐싱
│   └── PlaybackStateRepository.cs              # SQLite playback_state(id=1) 대기열(최대 500곡)·위치 저장 및 복원
│
├── Playback/                      # [계층 3] 02-native-playback.md 구현체 (MTA / UI 무의존)
│   ├── AudioPlaybackEngine.cs                  # Windows.Media.Playback.MediaPlayer 코어
│   ├── CachingRandomAccessStream.cs            # [GeneratedWinRTExposedType] IRandomAccessStream + 403/Range 복구
│   ├── ThreeTierStreamResolver.cs              # Tier1(오프라인) -> Tier2(LRU) -> Tier3(원격 Range)
│   ├── DeferredPlaybackQueueController.cs      # 2-항목 MediaPlaybackList 갭리스 큐 + PrefetchLeadTime 18초
│   ├── OfflineDownloader.cs / OfflineSyncService.cs  # 동시 2트랙 다운로드 · 자동 동기화 워커
│   ├── CodecCapabilityProbe.cs / CodecFallbackPolicy.cs  # CodecQuery 기반 Opus/AAC 프로브 및 재생 중 폴백
│   ├── AudioOutputDeviceManager.cs / MediaDeviceAudioOutputPresence.cs / AudioDeviceRecoveryPolicy.cs
│   └── VolumeNormalizationPolicy.cs / UnsupportedSourcePolicy.cs / PlaybackFailurePolicy.cs
│       RangeFetchRetryPolicy.cs / StreamRangeRequest.cs / PlaybackWarmup.cs / LyricsPrefetcher.cs / QueueOrderState.cs
│
├── Integration/                   # [계층 3] Windows 11 네이티브 통합 · 2단계 초절전
│   ├── WindowSubclassHost.cs / WindowsShellIntegration.cs / WindowLifecyclePolicy.cs
│   ├── SmtcIntegrationBridge.cs                # SystemMediaTransportControls + CommandManager
│   ├── TrayIconService.cs / TrayLifecycle.cs / NativeIcon.cs
│   ├── TaskbarThumbnailService.cs              # Raw COM vtable ITaskbarList3 (이전/재생·일시정지/다음)
│   ├── JumpListService.cs                      # Windows.UI.StartScreen.JumpList 동적 갱신 + jumplist.json
│   ├── StartupTaskService.cs                   # Windows.ApplicationModel.StartupTask 토글
│   ├── TrackToastNotificationService.cs / PlaybackErrorToastPolicy.cs
│   ├── IdleMemoryController.cs                 # 2단계 트레이 초절전 (Stage 1 숨김 -> Stage 2 언로드/트림)
│   └── ActivationData.cs / ActivationRequest.cs / QueueCommandRunner.cs / ShellTextFormat.cs
│
├── ViewModels/                    # [계층 4] CommunityToolkit.Mvvm (ObservableObject / RelayCommand)
│   ├── ShellViewModel.cs / PlayerBarViewModel.cs / AuthGateViewModel.cs
│   ├── HomeViewModel.cs / ExploreViewModel.cs / SearchViewModel.cs / LibraryViewModel.cs
│   ├── CollectionDetailViewModel.cs / ArtistDetailViewModel.cs / OfflineViewModel.cs / SettingsViewModel.cs
│   ├── QueueViewModel.cs / RelatedViewModel.cs / LyricsViewModel.cs
│   └── NavigationStateStore.cs / TrackItemViewModel.cs / TrackLikeService.cs / SeekSliderPolicy.cs
│       LibraryMembership.cs / SearchNavigationRequest.cs / SearchSuggestionItem.cs
│
├── Views/                         # [계층 5] WinUI 3 XAML 페이지 · 뷰 · 헬퍼
│   ├── AuthGateView.xaml / .cs                 # 로그인 & Premium 검증 게이트
│   ├── ShellView.xaml / .cs                    # 메인 Fluent 2 셸 (NavView + Frame + RightPanel + PlayerBar)
│   ├── MiniPlayerView.xaml / .cs               # CompactOverlay(360×156 DIP) 전용 초소형 UI
│   ├── NowPlayingView.xaml / .cs / .Transition.cs  # 전체 화면 / 창 오버레이 지금 재생 + 싱크 가사 (F11)
│   ├── Pages/                                  # HomePage, ExplorePage, SearchPage, LibraryPage,
│   │                                           # CollectionDetailPage, ArtistDetailPage, OfflinePage, SettingsPage
│   └── Helpers/                                # ArtworkBackdrop, ShelfKeyboardNavigation, TrackContextMenuBuilder 등 20개 헬퍼
│
├── Controls/                      # 재사용 WinUI 3 커스텀 컨트롤 & 레이아웃 패널
│   ├── PlayerBarControl.xaml / .cs
│   ├── LyricsPanelControl.xaml / .cs / SyncedLyricsControl.xaml / .cs
│   ├── QueueRowControl.xaml / .cs / TrackRowControl.xaml / .cs / MediaCardControl.xaml / .cs
│   ├── CarouselShelfControl.xaml / .cs / CategoryShelfControl.xaml / .cs / TrackListCarouselControl.xaml / .cs
│   ├── FeedSkeletonControl.xaml / .cs
│   ├── CachedArtworkImage.xaml / .cs           # DecodePixelWidth 강제 + LocalCache\artwork 디스크 캐시 연동
│   └── CardFlowLayout.cs / CardRows.cs / ColumnFillLayout.cs / SectionStackLayout.cs / WrapRowLayout.cs / WrapRowPanel.cs
│
├── Themes/BoomboxThemeResources.xaml
├── Strings/                       # 다국어 리소스 (.resw, en-US / ko-KR 각 598개)
├── Assets/                        # MSIX 앱 아이콘, AppIcon.ico, Thumbbar/ 테마 아이콘 8종
├── scripts/                       # package.ps1, set-store-identity.ps1
└── tests/Boombox.Tests/           # xUnit 단위 테스트 프로젝트 (35개 테스트 파일, 메인 .csproj에서 제외)
```

### 1.2 계층 간 단방향 의존성 규칙

```mermaid
flowchart TD
    Views["Views & Controls (WinUI 3 XAML / STA)"]
    VMs["ViewModels (CommunityToolkit.Mvvm)"]
    Int["Integration (SMTC, Tray, Taskbar, JumpList, Idle)"]
    Play["Playback (MediaPlayer, CachingStream / MTA)"]
    IT["InnerTube (Client, IStreamResolver, Lyrics)"]
    Auth["Auth (WebView2 Ephemeral, DPAPI, SAPISIDHASH)"]
    Store["Storage (SQLite, LRU Cache, Offline, Settings)"]
    Core["Core (Domain Models & Abstractions)"]

    Views --> VMs
    Views --> Int
    VMs --> Core
    VMs --> Int
    Int --> Core
    Int --> Play
    Play --> Core
    Play --> Store
    IT --> Core
    IT --> Store
    Auth --> Core
    Store --> Core
```

> [!IMPORTANT]
> **의존성 금지 규칙**:
> 1. `Core/`는 `Microsoft.UI.*`나 `Windows.Media.*`를 일절 참조하지 않는 순수 C# 타입만 포함합니다.
> 2. `Playback/`, `InnerTube/`, `Auth/`, `Storage/`는 **`Views/` 및 `ViewModels/`를 절대 참조하지 않습니다.** (2단계 초절전으로 UI 트리를 언로드해도 백그라운드 서비스가 100% 독립 생존하도록 강제)
> 3. `tests/Boombox.Tests/Boombox.Tests.csproj`(xUnit `2.9.3`, 35개 테스트 파일)는 메인 `boombox.csproj`에서 `DefaultItemExcludes`로 제외되며, 링크된 소스를 통해 `Core/`·`Auth/`·`InnerTube/`·`Storage/`·`Playback/`·`Integration/`·`ViewModels/`·`Views/Helpers/`·`Controls/`의 순수 C# 로직을 검증합니다.

### 1.3 최소 NuGet 패키지 매니페스트 (AOT-친화)

| 패키지 | 용도 | 채택 근거 (저리소스 · AOT 관점) |
| :--- | :--- | :--- |
| `Microsoft.WindowsAppSDK` (`2.7.0`) | WinUI 3 · `AppWindow` · `AppNotificationManager` · `AppInstance` | 프로젝트 기본 포함 (`AI`/`ML`/`Search`/`Widgets` 등 미사용 메타패키지 및 `Microsoft.Windows.AI.MachineLearning`은 `ExcludeAssets="all"`로 제외) |
| `Microsoft.Windows.SDK.BuildTools` (`10.0.28000.2957`) / `.WinApp` (`0.8.0`) / `.WinUIAnalyzer` (`0.8.0`) | MSIX 빌드 · `winapp` 통합 · WinUI 정적 분석 | 빌드·패키징 및 WinUI AOT 분석 통합 |
| `CommunityToolkit.Mvvm` (`8.4.2`) | `[ObservableProperty]`, `[RelayCommand]`, `WeakReferenceMessenger` | 100% Source Generator 기반, 리플렉션 0, 약한 참조로 메모리 누수 방지 |
| `CommunityToolkit.WinUI.Controls.SettingsControls` (`8.2.251219`) | `SettingsPage`의 `SettingsCard` · `SettingsExpander` | Windows 11 설정 앱과 같은 카드 · 좁은 폭 줄바꿈 · 접근성 기본 제공 |
| `Microsoft.Extensions.DependencyInjection` (`11.0.0`) | 경량 DI 컨테이너 | 명시적 팩토리/타입 등록 시 AOT-safe (`EnableTrimAnalyzer`/`EnableAotAnalyzer`/`CsWinRTAotWarningLevel=2`) |
| `Microsoft.Data.Sqlite` (`11.0.0`) | 로컬 SQLite 접근 (WAL) | EF Core의 리플렉션·메모리 오버헤드를 완전히 제거 |
| `Microsoft.Windows.CsWin32` (`0.3.371`) | `GetDpiForWindow`, `CreateWindowExW`, `SetWindowSubclass`, `Shell_NotifyIcon`, `K32EmptyWorkingSet`, `SetWindowLongPtr` 등 | 컴파일 타임 P/Invoke 소스 생성 (`ITaskbarList3`는 raw COM vtable로 직접 호출) |
| `Acornima` (`1.9.2`) + `Jint` (`4.18.1`) | `base.js` AST 서브트리 추출 및 `n-sig`/`cipher` 샌드박스 복호화 | 외부 `yt-dlp`/Node 바이너리 불필요 (`01-innertube-api.md` §3.3), Release NativeAOT 트리밍 검증 완료 |

---

## 2. 앱 진입점 · 단일 인스턴스 · DI 컨테이너 설계

### 2.1 커스텀 `Program.cs` (단일 인스턴스 · 조기 토스트 · 언어 선적용)

WinUI 3 앱은 기본적으로 다중 인스턴스로 실행됩니다. 점프 리스트나 시작 메뉴에서 재실행할 때 중복 기동을 막기 위해 `boombox.csproj`에 `DISABLE_XAML_GENERATED_MAIN`을 정의하고, `Program.cs`에서 XAML 초기화 **이전**에 토스트 핸들러 등록, 단일 인스턴스 판별, `--play-query` 전달 및 표시 언어 선적용을 처리합니다.

```xml
<!-- boombox.csproj PropertyGroup -->
<DefineConstants>$(DefineConstants);DISABLE_XAML_GENERATED_MAIN</DefineConstants>
```

```csharp
// Program.cs (핵심 흐름 스케치)
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using WinRT;

namespace Boombox;

public static class Program
{
    private const string InstanceKey = "Boombox.MainInstance.v1";

    [STAThread]
    public static int Main(string[] args)
    {
        ComWrappersSupport.InitializeComWrappers();
        TrackToastNotificationService.RegisterEarly(); // COM 활성화 전 백그라운드 토스트 핸들러 등록

        var activationArgs = AppInstance.GetCurrent().GetActivatedEventArgs();
        var mainInstance = AppInstance.FindOrRegisterForKey(InstanceKey);

        if (!mainInstance.IsCurrent)
        {
            // --play-query 등이 있으면 기존 인스턴스가 종료 전에 읽을 수 있게 전달
            mainInstance.RedirectActivationToAsync(activationArgs).AsTask().GetAwaiter().GetResult();
            return 0;
        }

        // XAML/ResourceLoader 초기화 전에 settings.json의 표시 언어를 적용
        Boombox.Core.AppLanguage.ApplyAtStartup(new Boombox.Storage.SettingsStore().Current.Language);

        var startMinimizedToTray = activationArgs.Kind == ExtendedActivationKind.StartupTask;
        var initialPlayQuery = ParsePlayQuery(args);

        Application.Start(_ =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App(mainInstance, startMinimizedToTray, activationArgs, initialPlayQuery);
        });

        // 로그인 WebView2 등 잔여 자식 프로세스 정리 대기
        EphemeralWebViewLoginService.CleanUpAfterShutdown(TimeSpan.FromSeconds(3));
        return 0;
    }
}
```

### 2.2 DI 서비스 수명 및 스레드 친화성 맵 (`App.xaml.cs`)

| 서비스 | 수명 | 스레드 모델 | 역할 |
| :--- | :---: | :---: | :--- |
| `BoomboxDatabase`, `SettingsStore`, `StreamCacheRepository`, `OfflineRepository`, `LyricsCacheRepository`, `PlaybackStateRepository` | Singleton | MTA (Thread-safe) | SQLite WAL(`SqliteCacheMode.Private`), `settings.json`, LRU 캐시, 오프라인 DB, 가사 캐시, 재생 상태 복원 |
| `SapisidHashGenerator`, `DpapiSessionStore`, `AuthSessionManager`, `InnerTubeAuthHandler` | Singleton | MTA | DPAPI 쿠키 저장, `SAPISIDHASH`, `Set-Cookie` 로테이션, 5홉 수동 리다이렉트 |
| `EphemeralWebViewLoginService`, `AuthenticatedEphemeralWebViewRunner` (`IPoTokenProvider`) | Singleton | UI STA / `HWND_MESSAGE` 호출 경유 | 일회성 WebView2 로그인 창 및 PO Token 발급 게이트 |
| `CompositePremiumVerifier` (`IPremiumEntitlementVerifier`) | Singleton | MTA | Premium 2중 신호 검증(`account_menu` + `FEmusic_home`), 12시간 캐시, 7일 오프라인 유예 |
| `FeedMemoryCache`, `InnerTubeClient`, `InnerTubeWriteClient`, `PlayerScriptProvider`, `AcornimaJintDecipher`, `WebRemixStreamResolver`, `CompositeLyricsService`, `PlaybackTelemetryReporter` | Singleton | MTA | InnerTube 읽기/쓰기 API, `base.js` AST/Jint 복호화, YTM+LRCLIB 가사, 시청 기록 텔레메트리 |
| `CodecCapabilityProbe`, `AudioOutputDeviceManager`, `ThreeTierStreamResolver`, `AudioPlaybackEngine`, `DeferredPlaybackQueueController`, `OfflineSyncService`, `PlaybackWarmup`, `LyricsPrefetcher` | Singleton | MTA (`Agile`) | Windows 네이티브 2-항목 `MediaPlaybackList` 재생, 3계층 스트림 해결, 오프라인 동기화, 워밍업/프리페치 |
| `SmtcIntegrationBridge`, `TrackToastNotificationService`, `JumpListService`, `StartupTaskService`, `UiActivityGate` | Singleton | MTA / WinRT | Windows 11 SMTC·무음 토스트·점프 리스트·StartupTask·UI 유휴 게이트 |
| `TrayIconService`, `WindowSubclassHost`, `TaskbarThumbnailService`, `IdleMemoryController` | Singleton | UI STA (HWND 바인딩) | 단일 `MainWindow` HWND 통합 및 2단계 트레이 초절전 |
| `ShellViewModel`, `PlayerBarViewModel`, `QueueViewModel`, `RelatedViewModel`, `LyricsViewModel`, `AuthGateViewModel`, `NavigationStateStore`, `TrackLikeService` | Singleton | UI STA | 셸·플레이어 바·우측 패널·게이트 상시 상태 및 Stage 2 복원 스냅샷 |
| `HomeViewModel`, `ExploreViewModel`, `SearchViewModel`, `LibraryViewModel`, `CollectionDetailViewModel`, `ArtistDetailViewModel`, `OfflineViewModel`, `SettingsViewModel` | Transient | UI STA | 페이지 언로드(Stage 2) 시 함께 GC 회수 |

---

## 3. 로컬 스토리지 및 SQLite 데이터베이스 설계 (`Storage/`)

### 3.1 MSIX AppData 디렉터리 레이아웃

Windows 11의 저장소 센스(Storage Sense)와 백업 정책에 부합하도록 영구 데이터(`LocalFolder`)와 재생성 가능한 캐시(`LocalCacheFolder`)를 엄격히 분리합니다.

```text
%LOCALAPPDATA%\Packages\<BoomboxDeckPFN>\
├── LocalState\                         # ApplicationData.Current.LocalFolder (영구 사용자 데이터)
│   ├── auth\
│   │   └── session.dat                 # DPAPI 암호화 쿠키 + ytcfg (BMBX\x01 봉투, 03-authentication.md)
│   ├── settings.json                   # AppSettings (Source Gen JSON, 기동 시 1회 읽기)
│   ├── jumplist.json                   # JumpListService 최근 재생목록/앨범 목록
│   ├── data\
│   │   ├── boombox.db                  # SQLite WAL 메인 DB (스키마 v4)
│   │   ├── boombox.db-wal
│   │   └── boombox.db-shm
│   ├── offline\                        # 사용자가 명시적으로 오프라인 저장한 영구 파일 (LRU 제외)
│   │   ├── audio\{videoId}_{itag}_{guid}.{m4a|webm}
│   │   └── art\{sha256}.img
│   └── perf-log                        # (선택적 빈 마커 파일) Release 빌드에서 perf.log 활성화 트리거
│
└── LocalCache\                         # ApplicationData.Current.LocalCacheFolder (캐시 · 임시)
    ├── streams\                        # 스마트 LRU 스트림 캐시 (사용자 용량 상한 내 85% 목표 Eviction)
    │   ├── {videoId}_{itag}.{webm|m4a} # 완전 캐시 히트 (Tier 2 -> LocalFileStreamSource 직접 재생)
    │   └── active_{guid}.part          # 스트리밍 중 임시 파일 (DeleteOnClose)
    ├── artwork\                        # CachedArtworkImage 디스크 캐시 (최대 256 MB 또는 4,000 파일 LRU)
    │   └── {sha256}.img
    ├── scripts\
    │   ├── player_{hash}.js            # base.js 캐시 (최대 2개 유지)
    │   ├── decipher_{hash}.json        # 추출된 서명/n 스니펫 (다음 실행은 base.js를 파싱하지 않음)
    │   └── current.txt                 # 마지막으로 찾은 스크립트 해시와 URL
    ├── perf.log                        # 재생·가사·기동 타이밍 로그 (Debug 상시 / Release 조건부)
    ├── diag.log                        # [Conditional("DEBUG")] 진단 로그 (Release 빌드 미기록)
    └── WebView2Ephemeral\              # 로그인 일시 UDF (종료 및 기동 시 sweep 삭제)
        └── {purpose}-{guid}\
```

> [!TIP]
> **`settings.json` vs `boombox.db` 분리 이유**: 테마·언어·음질·캐시·트레이 설정 같은 소형 구성은 `LocalFolder\settings.json`에 두어 앱 기동 시 XAML·SQLite 엔진 초기화 전에도 즉시 `AppLanguage.ApplyAtStartup`으로 표시 언어를 적용할 수 있습니다. 반면 트랙·캐시·가사·오프라인 관계형 인덱스와 재생 대기열은 `boombox.db`가 담당합니다.

### 3.2 SQLite 스키마 (`boombox.db`, v4)

연결 풀은 `SqliteCacheMode.Private`를 사용하며, 초기화(`RunMigrations`)와 연결 생성 시 다음 PRAGMA를 적용하여 쓰기 경합과 디스크 I/O를 최소화합니다.

```sql
PRAGMA journal_mode = WAL;         -- 초기화 시 1회 적용
PRAGMA synchronous = NORMAL;
PRAGMA foreign_keys = ON;
PRAGMA temp_store = MEMORY;
PRAGMA cache_size = -4000;         -- 약 4 MB로 SQLite 페이지 캐시 상한 제한 (저메모리 목표)
PRAGMA busy_timeout = 5000;
```

```sql
-- 스키마 버전 관리 (현재 CurrentSchemaVersion = 4)
CREATE TABLE IF NOT EXISTS schema_migrations (
    version         INTEGER PRIMARY KEY,
    applied_utc     TEXT NOT NULL
);

-- 1. 정규화된 트랙 메타데이터
CREATE TABLE IF NOT EXISTS tracks (
    video_id        TEXT PRIMARY KEY,
    title           TEXT NOT NULL,
    artists_json    TEXT NOT NULL,
    album_title     TEXT,
    album_browse_id TEXT,
    duration_ms     INTEGER NOT NULL DEFAULT 0,
    thumbnail_url   TEXT,
    loudness_db     REAL,
    is_liked        INTEGER NOT NULL DEFAULT 0, -- 0: neutral, 1: liked, -1: disliked
    updated_utc     TEXT NOT NULL
);

-- 2. 명시적 오프라인 저장 트랙 (v3 재구성, Tier 1, LRU 대상 제외)
CREATE TABLE IF NOT EXISTS offline_tracks (
    video_id        TEXT PRIMARY KEY,
    track_json      TEXT NOT NULL,
    is_manual_pin   INTEGER NOT NULL DEFAULT 0, -- 1이면 개별 트랙 수동 고정 (재생목록 삭제되어도 유지)
    state           INTEGER NOT NULL DEFAULT 0, -- 0:Queued, 1:Downloading, 2:Completed, 3:Failed, 4:Unavailable
    retry_count     INTEGER NOT NULL DEFAULT 0,
    last_error      TEXT,
    added_order     INTEGER NOT NULL,
    queued_order    INTEGER NOT NULL,
    file_name       TEXT,                       -- offline/audio/{videoId}_{itag}_{guid}.{m4a|webm}
    itag            INTEGER,
    mime_type       TEXT,
    size_bytes      INTEGER NOT NULL DEFAULT 0,
    loudness_db     REAL,
    bitrate_bps     INTEGER,
    quality         INTEGER,
    codec           INTEGER,
    opus            INTEGER
);
CREATE INDEX idx_offline_tracks_queue ON offline_tracks (state, queued_order);

-- 3. 오프라인 지정 재생목록·앨범 및 자동 동기화 상태 (v3 + v4)
CREATE TABLE IF NOT EXISTS offline_playlists (
    playlist_id     TEXT PRIMARY KEY,           -- 'VLLM' (좋아요), 'VL...' 또는 'MPREb_...'
    title           TEXT NOT NULL,
    thumbnail_url   TEXT,
    auto_sync       INTEGER NOT NULL DEFAULT 0,
    account_key     TEXT,                       -- VLLM 계정 고정 (다른 계정 로그인 시 덮어쓰기 방지)
    last_synced_utc INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS offline_playlist_items (
    playlist_id     TEXT NOT NULL REFERENCES offline_playlists (playlist_id),
    video_id        TEXT NOT NULL REFERENCES offline_tracks (video_id),
    position        INTEGER NOT NULL,
    missing_since_utc INTEGER,                  -- v4: 동기화에서 처음 누락된 시각 (7일 유예 후 정리)
    PRIMARY KEY (playlist_id, video_id)
);
CREATE INDEX idx_offline_items_video ON offline_playlist_items (video_id);

-- 4. 스마트 스트림 캐시 (v2 재구성, Tier 2, 용량 상한 LRU)
CREATE TABLE IF NOT EXISTS stream_cache (
    video_id        TEXT NOT NULL,
    itag            INTEGER NOT NULL,
    profile         TEXT NOT NULL,
    mime_type       TEXT NOT NULL,
    file_name       TEXT NOT NULL,              -- streams/{videoId}_{itag}.{webm|m4a}
    size_bytes      INTEGER NOT NULL,
    loudness_db     REAL,
    bitrate_bps     INTEGER,
    last_accessed_utc INTEGER NOT NULL,
    PRIMARY KEY (video_id, itag)
);
CREATE INDEX idx_stream_cache_lru ON stream_cache (last_accessed_utc);

-- 5. 실시간 싱크 가사 캐시 (YTM + LRCLIB + 네거티브 캐싱)
CREATE TABLE IF NOT EXISTS lyrics_cache (
    video_id        TEXT PRIMARY KEY,
    source          TEXT NOT NULL,              -- 'ytm_synced' | 'ytm_plain' | 'lrclib_synced' | 'lrclib_plain' | 'none'
    synced_lrc      TEXT,
    plain_text      TEXT,
    attribution     TEXT,
    expires_utc     TEXT NOT NULL               -- 'none'은 7일, 일반 가사는 90일
);

-- 6. 마지막 재생 세션 상태 (싱글톤 행 id = 1, 재실행 시 즉시 복원)
CREATE TABLE IF NOT EXISTS playback_state (
    id              INTEGER PRIMARY KEY CHECK (id = 1),
    current_video_id TEXT,
    position_ms     INTEGER NOT NULL DEFAULT 0,
    volume          REAL NOT NULL DEFAULT 0.8,
    is_muted        INTEGER NOT NULL DEFAULT 0,
    is_shuffle      INTEGER NOT NULL DEFAULT 0,
    repeat_mode     INTEGER NOT NULL DEFAULT 0, -- 0:Off, 1:All, 2:One
    current_index   INTEGER NOT NULL DEFAULT -1,
    queue_json      TEXT NOT NULL DEFAULT '[]', -- 최대 500곡 직렬화
    updated_utc     TEXT NOT NULL
);
```

### 3.3 오프라인 재생목록 자동 동기화 & 참조 카운팅 정책

1. **참조 카운팅 & 7일 누락 유예 (고아 파일 방지)**:
   - 사용자가 오프라인 재생목록을 해제하거나 YouTube Music에서 곡이 제거되었을 때, 일시적인 API 불완전 응답으로 오프라인 파일이 즉시 소실되는 것을 막기 위해 누락된 항목은 먼저 `missing_since_utc`를 기록하고 `OfflineRepository.MissingGracePeriod`(**7일**) 유예 기간을 둡니다.
   - 유예 기간이 경과해 참조가 완전히 제거된 곡 중 `is_manual_pin = 0`이고 어떤 `offline_playlist_items`에도 속하지 않는 항목만 `offline/audio/` 파일과 `offline_tracks` 행을 정리합니다.
2. **백그라운드 동기화 주기 및 트리거 (`OfflineSyncService` + `OfflineDownloader`)**:
   - **트리거**: 앱 기동 완료 15초 후(`_startupSyncDelay`), 네트워크 오프라인→온라인 복구 시, 사용자가 오프라인 재생목록 편집 직후, 수동 동기화 실행 시.
   - **경량 차분(Diff) & 워커**: 컬렉션을 전체 페이지 조회(`MaxPages = 500`, 불완전 스킵 항목이 없을 때만 정리 수행, `VLLM`은 `account_key` 일치 시만 동기화) → `OfflineDownloader`가 동시 **최대 2트랙**(`MaxConcurrentDownloads = 2`), 트랙당 최대 **3회**(`MaxAttempts = 3`, 실패 시 5초 지연 / 네트워크 오류 시 1분 대기) 청크(`1 MB`) 스트리밍으로 `.part` 임시 파일을 받아 원자적 이동(`offline/audio/{videoId}_{itag}_{guid}.{m4a|webm}`) 및 아트워크(`offline/art/{sha256}.img`)·가사 프리페치를 수행합니다.
3. **스마트 캐시 승격 & LRU Eviction (`StreamCacheRepository`)**:
   - 다운로드 대상 곡이 `stream_cache`(Tier 2, 동일 `StreamProfile`)에 이미 존재하면 `OfflineDownloader.TryCopyAsync`가 네트워크 재다운로드 없이 파일 복사로 즉시 오프라인 저장을 완료합니다.
   - 스마트 캐시는 사용자 설정 상한(기본 `2 GB`, 선택지 `512 MB / 1 GB / 2 GB / 5 GB / 10 GB`)을 초과하면 `last_accessed_utc ASC` 순으로 현재 재생 중이 아닌 항목을 상한의 **85%**(`EvictionTargetRatio = 0.85`) 수준까지 일괄 정리합니다.

---

## 4. UI/UX 화면 아키텍처 및 리소스 최적화 설계

### 4.1 진입 게이트 & 화면 전환 흐름

```mermaid
flowchart TD
    Launch["App.OnLaunched"] --> CheckStartup{"StartupTask 실행?"}
    CheckStartup -- "예" --> TraySilent["창 미표시 -> TrayIcon 등록 (Stage 1)"]
    CheckStartup -- "아니오" --> ShowWin["MainWindow.Activate()"]

    TraySilent --> LoadAuth["DpapiSessionStore 세션 로드"]
    ShowWin --> LoadAuth

    LoadAuth --> HasSession{"저장된 세션 존재?"}
    HasSession -- "아니오" --> AuthGate["AuthGateView (Google 로그인 안내)"]
    HasSession -- "예" --> CheckPrem["CompositePremiumVerifier 검증 (12시간 캐시 / 오프라인 7일 유예)"]

    AuthGate --> LoginWV["Ephemeral WebView2 로그인 -> Shutdown/sweep 회수"]
    LoginWV --> CheckPrem

    CheckPrem -- "Premium 확인" --> MainShell["ShellView 진입 + 마지막 재생 상태 복원"]
    CheckPrem -- "미구독 / 만료" --> Blocked["AuthGateView (YouTube Premium 필수 안내 + 계정 전환/다시 확인)"]
    CheckPrem -- "세션 만료(401)" --> AuthGate
```

### 4.2 Windows 11 Fluent 2 메인 셸 와이어프레임 (`MainWindow.xaml` · `ShellView.xaml`)

`MainWindow`는 `<MicaBackdrop />`(기본 Base)를 사용하고, `ShellView`는 확장 커스텀 `TitleBar`(`Title="Boombox Deck"`, 높이 `48px`)를 포함한 3행 루트 그리드로 구성됩니다.

```text
+----------------------------------------------------------------------------------------------------------+
| [≡] [🎵] Boombox Deck         [ 🔍 곡, 앨범, 아티스트 검색...                   ]             [👤] ─ □ × |  Row 0: TitleBar (48px)
+--------------------+-------------------------------------------------------------+-----------------------+
|  🏠 홈             |                                                             | [가사][대기열][관련][×]|
|  🧭 탐색           |   <Frame x:Name="NavFrame" />                               |-----------------------|
|  📚 보관함         |                                                             |  ▶ 현재 재생 곡       |
|  📥 오프라인       |   • HomePage: 맞춤 믹스 / 다시 듣기 캐러셀                  |    다음 곡 1 (드래그) |
|  ----------------  |   • ExplorePage: 차트 / 분위기·장르(색상 띠) / 신곡         |    다음 곡 2          |
|  재생목록          |   • SearchPage: 필터 탭 + 맞춤법 교정 배너                  |    ...                |  Row 1: Main Content (*)
|   + 새 재생목록    |   • LibraryPage: 탭(플리/좋아요/앨범/아티스트)              |  (또는 실시간 싱크    |
|   ♥ 좋아요 표시한  |   • CollectionDetailPage: 앨범·플리 상세 + 편집/순서 변경   |   가사, 클릭 시 Seek /|
|   ♫ 작업용 Lo-Fi   |   • ArtistDetailPage: 아티스트 상세 + 인기곡·앨범           |   관련 트랙 추천)     |
|                    |   • OfflinePage: 동기화 상태 + 저장 곡/플리                 |                       |
|  ⚙ 설정            |                                                             |  [폭에 따라 인라인/오버레이] |
+--------------------+-------------------------------------------------------------+-----------------------+
| ──────────────●────────────────────────────────────────────────────────────────────────────────────────  |  Row 2: Player Bar (Auto+68px)
| [52x52 아트] 곡 제목 (♡)(👎)(⋯)   [🔀] [⏮] [ ▶ ] [⏭] [🔁]   1:24 / 3:48    [📝] [☰] [🎧] [🔊] [⧉] [⤢] |  (상단 시크바 행 + 68px 컨트롤)
+----------------------------------------------------------------------------------------------------------+
```

#### 주요 UI/UX 설계 세부사항
- **타이틀바 통합 검색 (`AutoSuggestBox`)**: 300ms 디바운스로 `/music/get_search_suggestions`를 호출해 일반 제안(최대 7개) + 직접 이동 엔티티 제안(아티스트/앨범/곡/재생목록 최대 4개, 아트워크 썸네일 및 기록 삭제 버튼 포함)을 표시하고, Enter 제출 시 `SearchPage`로 이동.
- **우측 패널 (`356px`, 인라인/오버레이 자동 전환)**: `SelectorBar`로 **실시간 가사(`LyricsPanelControl`)**, **대기열(`QueueRowControl`)**, **관련 항목** 3개 탭을 전환. 넓은 창에서는 인라인 열로, 좁은 창에서는 콘텐츠 위 오버레이(`RightPanelOverlay`)로 표시하며 `TabFocusNavigation="Cycle"` 포커스 트랩 적용. 대기열은 `ListView` 드래그 순서 변경·`Delete` 삭제·컨텍스트 메뉴 지원. 가사 탭은 현재 재생 위치에 맞춰 활성 가사 줄을 강조·중앙 스크롤하며 줄 클릭 시 즉시 Seek.
- **지금 재생 / 전체 화면 오버레이 (`NowPlayingView`)**: 플레이어 바의 지금 재생 화면 열기 버튼 또는 `F11` 키로 진입(창 오버레이 / `F11` 전체 화면 전환). 좌측 대형 앨범 아트(`DecodePixelWidth="600"`, URL `ArtworkUrl.ForSize(..., 1080)`) + 우측 대형 타이포그래피 싱크 가사. `Esc` 키로 즉시 복귀.
- **페이지 캐싱 정책 (`NavigationCacheMode="Disabled"`)**: XAML `Page` 인스턴스 자체를 `Frame`에 캐싱하면 `ListView`/`Image` 비주얼 트리가 메모리에 누적되므로, 페이지 UI는 항상 해제하고 각 피드의 경량 DTO만 `FeedMemoryCache`(TTL 5분, 최대 **16개** 항목)에 보관해 Back/Forward 시 가볍게 복원합니다.

### 4.3 Compact Overlay 미니 플레이어 (단일 윈도우 프레젠터 전환)

별도의 `MiniPlayerWindow`를 생성하면 XAML 컴포지터와 DXGI 스왑체인이 2중으로 할당되어 RAM/GPU가 추가 소모됩니다. `Boombox Deck`은 **단일 `MainWindow`의 프레젠터 전환**으로 이를 해결합니다.

1. **진입 (`EnterMiniPlayer`)**:
   - 현재 `OverlappedPresenter`의 창 위치·크기(`_overlappedBounds`)와 최대화 여부(`_overlappedWasMaximized`)를 메모리에 저장.
   - `_shellView`를 언로드하고 `RootHost.Content`를 경량 `MiniPlayerView`로 교체.
   - `var compact = CompactOverlayPresenter.Create(); compact.InitialSize = CompactOverlaySize.Small; AppWindow.SetPresenter(compact);`
   - `GetDpiForWindow`로 계산한 DPI 스케일을 곱한 물리 픽셀 크기로 `AppWindow.Resize(new SizeInt32((int)Math.Round(360 * scale), (int)Math.Round(156 * scale)))` 호출 (`56×56` 앨범 아트 `DecodePixelWidth="112"` + 곡명/아티스트 + 한 줄 싱크 가사 `MiniPlayerLyricLine` + 좋아요/이전/재생·일시정지 버튼 + 마우스 휠 볼륨 조절).
2. **복귀 (`ExitMiniPlayer`)**:
   - `AppWindow.SetPresenter(OverlappedPresenter.Create())` → 저장된 위치·크기/최대화 상태 복원 → `ShellView` 복귀 및 마지막 페이지 복원.

### 4.4 이미지 디코딩 메모리 예산 (`CachedArtworkImage`)

고해상도 썸네일(`w1200-h1200`)을 `BitmapImage`에 그대로 디코딩해 GPU 텍스처 RAM이 급증하는 것을 막기 위해 두 가지 방어선을 둡니다.

1. **YouTube URL 썸네일 리사이즈 정규화 (`ArtworkUrl.ForSize`)**: `lh3.googleusercontent.com` 등 URL의 크기 파라미터를 슬롯별 적정 해상도(예: `NowPlayingView`는 `1080`)로 요청.
2. **`BitmapImage` `DecodePixelType.Logical` + `DecodePixelWidth` 강제 상한** (`CachedArtworkImage`, 기본값 `120`, 최소 `32`, `LocalCache\artwork\{sha256}.img` 최대 256 MB / 4,000 파일 LRU):

| UI 슬롯 | XAML 컨트롤 / 페이지 | `DecodePixelWidth` (Logical DIP) |
| :--- | :--- | :---: |
| 타이틀바 검색 제안 / 지금 재생 상단바 | `ShellView.xaml` / `NowPlayingView.xaml` | `64` / `72` |
| 대기열 행 / 트랙 리스트 행 · 오프라인 | `QueueRowControl.xaml` / `TrackRowControl.xaml` / `OfflinePage.xaml` | `80` / `96` |
| 하단 플레이어 바 / 미니 플레이어 | `PlayerBarControl.xaml` / `MiniPlayerView.xaml` | `104` / `112` |
| 홈 · 탐색 · 보관함 카드 · 상세 헤더 | `MediaCardControl.xaml`(일반 `320` / 비디오 `568`), `ArtistDetailPage` `296`, `CollectionDetailPage` `336` | `296`–`568` |
| 지금 재생 대형 앨범 아트 | `NowPlayingView.xaml` | `600` |

### 4.5 다국어 (`.resw`) 및 설정 페이지 구조

- **현지화**: `Strings/en-US/Resources.resw` + `Strings/ko-KR/Resources.resw` (각 598개 키). `Program.cs`에서 `AppLanguage.ApplyAtStartup`으로 `ApplicationLanguages.PrimaryLanguageOverride`를 XAML 초기화 전 선적용하며, `x:Uid` 정적 바인딩과 `Loc` 리소스 로더를 사용합니다. 설정에서 언어 변경 시 재시작 안내 `InfoBar`(`SettingsLanguageRestartInfoBar`)와 즉시 재시작 버튼(`AppInstance.Restart`)을 표시합니다.
- **`SettingsPage` 6개 섹션 구성** (`CommunityToolkit.WinUI.Controls.SettingsControls`의 `SettingsCard`/`SettingsExpander`, 1열 · 최대 1000px):
  1. **계정**: 로그인된 Google 계정 아바타·이름, Premium 요약(`PremiumSummary`), 다시 확인(`SettingsReverifyButton`), 로그아웃(`SettingsSignOutButton`)
  2. **오디오 및 재생**: 오디오 출력 장치 선택(`PreferredAudioDeviceId`), 출력 장치 제거 시 일시정지(`PauseOnAudioDeviceRemoval`), 스트리밍 음질(높음/보통/낮음), 볼륨 평준화(`EnableLoudnessNormalization`) 토글 *(Opus 우선·AAC 자동 폴백 정책(`AudioFormatPriority`)으로 별도 코덱 선택 UI 없음)*
  3. **저장소 및 오프라인**: 오프라인 저장 음질, 오프라인 재생목록 자동 동기화 토글, 스마트 캐시 `Expander`(용량 상한 `512 MB ~ 10 GB` · 사용량 표시 · "캐시 비우기")
  4. **Windows 통합**: Windows 시작 시 자동 실행(`StartupTask`), 닫기(X) 시 트레이로 최소화, 백그라운드 곡 변경 알림
  5. **모양 및 언어**: 앱 테마(시스템 설정 따름/라이트/다크), 표시 언어(시스템 설정 따름/한국어/English) + 재시작 안내 `InfoBar`
  6. **정보**: `Boombox Deck` 버전

---

## 5. Windows 11 통합 & 2단계 초절전 상태 머신 (`Integration/`)

### 5.1 단일 HWND 서브클래싱 (`WindowSubclassHost`)

`MainWindow`의 단일 Win32 `HWND`에 `SetWindowSubclass`(`CsWin32`)를 한 번만 등록하여 OS 셸 메시지를 통합 라우팅합니다.

- **`WM_APP_TRAYICON` (`WM_APP + 1`)**: 트레이 아이콘 좌클릭(창 복원/전면 활성화) 및 우클릭(Win32 `CreatePopupMenu` + `TrackPopupMenuEx` — 현재 곡 정보, 재생/일시정지, 다음/이전 곡, 미니 플레이어, `Boombox Deck 열기`, 완전 종료). 창 닫기(X) 시 `WindowLifecyclePolicy.ShouldHideToTrayOnClose`는 미로그인 상태이거나 트레이 최소화가 꺼져 있으면 트레이로 숨기지 않고 즉시 종료합니다.
- **`WM_COMMAND` (`THBN_CLICKED`)**: 작업 표시줄 호버 썸네일 툴바(`TaskbarThumbnailService` — NativeAOT 트리밍 안전을 위해 `ITaskbarList3` raw COM vtable 직접 호출, `Assets/Thumbbar/` 테마별 아이콘)의 이전·재생/일시정지·다음 버튼 클릭을 `IAudioPlaybackEngine`으로 전달.
- **`WM_TASKBARCREATED` / `TaskbarButtonCreated`** (`RegisterWindowMessage`): `explorer.exe`가 재시작되거나 창이 다시 표시될 때 트레이 아이콘과 `ITaskbarList3` 썸네일 툴바 버튼을 자동 재등록.

### 5.2 점프 리스트 (`JumpListService`) 및 활성화 라우팅

- `LocalState\jumplist.json`에 최근 항목을 영속화하고 `JumpList.LoadCurrentAsync()`로 "좋아요 표시한 음악"(`--jump playlist:VLLM`) 고정 항목과 최근 재생한 재생목록/앨범 최대 5개(`--jump playlist:{browseId}`)를 갱신합니다.
- 사용자가 점프 리스트 항목을 클릭하면 `Program.cs`의 `RedirectActivationToAsync`를 통해 실행 중인 메인 인스턴스의 `AppInstance.Activated` 이벤트로 인수가 전달되고, `MainWindow.HandleJump` / `ShellViewModel`이 해당 컬렉션 페이지로 이동하며 창을 전면 표시합니다.

### 5.3 2단계 트레이 초절전 상태 머신 (`IdleMemoryController`)

```mermaid
stateDiagram-v2
    [*] --> Active : 앱 일반 실행
    [*] --> TrayStage1_Hidden : StartupTask 조용한 시작

    Active --> CompactOverlay : 미니 플레이어 버튼
    CompactOverlay --> Active : 복귀 버튼

    Active --> TrayStage1_Hidden : 창 닫기(X, 로그인+트레이 ON) -> Closing 취소 + AppWindow.Hide()
    CompactOverlay --> TrayStage1_Hidden : 창 닫기(X) -> AppWindow.Hide()

    state TrayStage1_Hidden {
        [*] --> SuspendTimers : 시크바·가사 타이머 및 애니메이션 중지
        SuspendTimers --> WaitIdle : 60초 유휴 타이머 시작 (재오픈 < 50ms)
    }

    TrayStage1_Hidden --> Active : 트레이 클릭 / SingleInstance 재활성화
    TrayStage1_Hidden --> TrayStage2_Unloaded : 60초 경과

    state TrayStage2_Unloaded {
        [*] --> SnapshotNav : NavigationStateStore에 페이지·스크롤 저장
        SnapshotNav --> ClearVisualTree : MainWindow.UnloadVisualTree() -> Shell/MiniPlayer/NavFrame/TitleBar 분리
        ClearVisualTree --> TrimMemory : AcornimaJintDecipher.ReleaseEngines() + GC.Collect + K32EmptyWorkingSet
    }

    TrayStage2_Unloaded --> Active : 트레이 클릭 -> AppWindow.Show() + 페이지·스냅샷 즉시 복원
    TrayStage2_Unloaded --> [*] : 트레이 [종료] -> 상태 저장 후 완전 종료
    TrayStage1_Hidden --> [*] : 트레이 [종료] -> 상태 저장 후 완전 종료
    Active --> [*] : 명시적 종료 / 미로그인 창 닫기
```

> [!IMPORTANT]
> **목표 리소스 예산 (Windows 11 x64 기준)**:
> - 일반 포그라운드 탐색·재생: RAM **~65–110 MB**, GPU **< 2%**
> - `CompactOverlay` 미니 플레이어: RAM **~45–75 MB**
> - `TrayStage2_Unloaded` 백그라운드 재생: RAM **~25–45 MB**, GPU **~0%**, CPU **< 1%**, 잔류 `msedgewebview2.exe` **0개 (0 MB)**

---

## 6. 단계별 구현 로드맵 및 패키징·검증 기준

각 Phase는 수직 슬라이스(Vertical Slice)로 구현되었으며, 빌드·패키징·UI 검증은 `AGENTS.md`의 `dotnet` 및 `winapp` CLI 워크플로우를 기준으로 합니다.

| Phase | 구현 범위 (핵심 파일) | 완료 검증 기준 (`dotnet` / `winapp` CLI) |
| :--- | :--- | :--- |
| **Phase 1 — 코어 셸 · 인증 · 첫 재생** | • NuGet 구성 (`CommunityToolkit.Mvvm`, `DI`, `Sqlite`, `CsWin32`, `Acornima`, `Jint`)<br>• `Core/` 모델·인터페이스, `Program.cs`(단일 인스턴스·조기 토스트·언어 선적용), `App.xaml.cs`(DI)<br>• `Strings/ko-KR`·`en-US` `.resw`, `MainWindow.xaml`(`<MicaBackdrop />`, `ShellView`)<br>• `Auth/`: 일회성 WebView2 로그인·`Shutdown`/`sweep` 회수·`DataProtectionProvider`·`SAPISIDHASH`·2중 Premium 검증<br>• `InnerTube/`: `InnerTubeClient`, `search`, `player`, `WebRemixStreamResolver` + `Acornima/Jint` + `IPoTokenProvider`<br>• `Playback/`: `CodecCapabilityProbe`, `CachingRandomAccessStream`, `AudioPlaybackEngine`, `SmtcIntegrationBridge` | • `dotnet build -p:Platform=x64` 오류·경고 0<br>• `winapp run`: 로그인 완료 직후 잔여 `msedgewebview2.exe` 정리 확인<br>• 검색 → 곡 클릭 → Opus 우선(AAC 폴백) 네이티브 재생 + SMTC 제어 동작 확인<br>• `winapp ui inspect -a boombox` + `winapp ui screenshot`으로 셸 레이아웃 확인 |
| **Phase 2 — 탐색 · 보관함 · 재생목록 · 대기열** | • `HomePage`, `ExplorePage`(차트·분위기 색상 띠·신곡), `SearchPage`(자동완성+필터+맞춤법 교정)<br>• `LibraryPage`(보관함 4탭 — 좋아요는 `VLLM`), `CollectionDetailPage`, `ArtistDetailPage`<br>• 쓰기 API: 좋아요/싫어요 토글, 아티스트 구독, 재생목록 생성·편집·순서 변경·삭제<br>• `DeferredPlaybackQueueController`(2-항목 `MediaPlaybackList` 갭리스 + 18초 프리페치), 자동 라디오, `PlaybackTelemetryReporter`(`stats/playback` & `watchtime`), `PlaybackStateRepository`(SQLite `playback_state` 복원) | • 갭리스 곡 전환 및 `VLLM` 전체 좋아요 페이지네이션 확인<br>• 재생목록 곡 추가/순서 변경 후 YouTube Music 웹과 동기화 일치 확인<br>• `dotnet test tests/Boombox.Tests/Boombox.Tests.csproj` 및 `winapp ui` 자동 검증 |
| **Phase 3 — Windows 11 심층 통합 & 2단계 초절전** | • `WindowSubclassHost`, `TrayIconService`, `IdleMemoryController`(Stage 1 → 60초 → Stage 2 언로드·엔진 해제·트림)<br>• `TaskbarThumbnailService`(`ITaskbarList3` raw vtable), `JumpListService`, `StartupTaskService`, `TrackToastNotificationService`(이전/다음 버튼·오류 토스트)<br>• `MiniPlayerView` (`CompactOverlayPresenter` 360×156 DIP 단일 윈도우 전환)<br>• `AudioOutputDeviceManager`(출력 장치 선택 + 핫플러그 + 제거 시 일시정지), `VolumeNormalizationPolicy`(`loudnessDb`) | • 트레이 최소화 60초 후 작업 관리자 RAM(<45MB)·GPU(~0%) 실측<br>• 트레이 복원 시 마지막 페이지·스크롤 복구 확인<br>• 작업 표시줄 호버 버튼·점프 리스트·Compact Overlay 전환·무음 토스트 동작 확인 |
| **Phase 4 — 싱크 가사 · 스마트 캐시 · 오프라인 동기화** | • `CompositeLyricsService`(YTM + 300ms 헤지 LRCLIB, 뮤직비디오 타임스탬프 제외) + `LyricsCacheRepository` + 우측 3탭 패널 & `NowPlayingView`(클릭 시 Seek, `F11` 전체 화면)<br>• `BoomboxDatabase` v4 테이블, `ThreeTierStreamResolver`, `StreamCacheRepository`(LRU 85% 목표 Eviction)<br>• `OfflineRepository` & `OfflineSyncService` + `OfflineDownloader`(수동 저장 + 재생목록 자동 동기화 + 7일 누락 유예)<br>• `SettingsPage` 6섹션 옵션(음질 분리, 캐시/오프라인 관리, 언어/테마, Windows 통합) | • 네트워크 차단 상태에서 오프라인 저장 곡·가사·앨범 아트 재생 확인<br>• 스마트 캐시 상한 초과 시 LRU Eviction 정상 동작 확인<br>• 재재생 곡 네트워크 요청 0건(Tier 2 `LocalFileStreamSource` 직접 재생) 확인 |
| **Phase 5 — 프로파일링 · NativeAOT · MSIX 패키징** | • Release 빌드 성능 측정 및 **NativeAOT를 Release 기본 프로필로 확정** (`-p:BoomboxAot=false`로 R2R 폴백 유지; 벤치마크·빌드 명령은 `00-design-spec.md` 참조)<br>• `scripts\package.ps1` 및 `scripts\set-store-identity.ps1`로 `x64`/`ARM64` MSIX(`Boombox Deck_*.msix` / `.msixbundle` / `.msixupload`) 패키징 및 서명 | • `dotnet test tests/Boombox.Tests/Boombox.Tests.csproj` 통과<br>• `pwsh -File scripts/package.ps1 -Store`로 Store 제출용 `.msixupload` 생성 및 WACK / 클린 설치 검증 |
