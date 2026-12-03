# 04. Boombox 애플리케이션 아키텍처 · 데이터베이스 · UI/UX 및 구현 설계서

> [!NOTE]
> 본 문서는 루트 단일 프로젝트([boombox.csproj](../boombox.csproj))와 `winapp` CLI 개발 워크플로우를 기준으로, 앞서 작성된 3개 핵심 기술 명세([01-innertube-api.md](./01-innertube-api.md), [02-native-playback.md](./02-native-playback.md), [03-authentication.md](./03-authentication.md))를 하나로 통합하는 **전체 애플리케이션 청사진**입니다.

---

## 1. 단일 프로젝트 모듈 · 네임스페이스 아키텍처

`winapp new`로 루트에 생성된 단일 WinUI 3 MSIX 프로젝트(`boombox.csproj`, 출력 실행 파일 및 사용자 표시 앱 이름: 소문자 **`boombox`**, C# 네임스페이스: **`Boombox`**)를 유지하면서, 코드베이스 내부는 **엄격한 단방향 폴더·네임스페이스 경계**로 모듈화합니다. 이 구조는 `winapp run`, `winapp ui`, `winapp perf`, `winapp package` 명령을 프로젝트 루트에서 인자 없이 바로 실행할 수 있고, MSIX 단일 패키지 빌드 속도 및 AOT 트리밍 분석도 단순하게 유지합니다.

### 1.1 디렉터리 및 네임스페이스 구조

```text
c:\Users\seungchan\projects\boombox\
├── boombox.csproj                 # WinUI 3 MSIX 앱 (AssemblyName=boombox, RootNamespace=Boombox, x64/ARM64)
├── Package.appxmanifest           # MSIX 매니페스트 (StartupTask, internetClient, runFullTrust)
├── app.manifest                   # Win32 DPI 인식 · OS 호환성 매니페스트
├── NativeMethods.txt              # CsWin32 생성 대상 Win32 API 목록 (Shell_NotifyIcon 등)
├── Program.cs                     # 단일 인스턴스(AppInstance) + StartupTask 진입점
├── App.xaml / App.xaml.cs         # DI 컨테이너 부트스트랩 · 전역 예외 · 앱 수명주기
├── MainWindow.xaml / .cs          # 단일 HWND 셸 (Mica Alt, CompactOverlay, 트레이 서브클래싱)
│
├── Core/                          # [계층 0] 순수 도메인 모델 · 공통 인터페이스 (외부/UI 무의존)
│   ├── Models/                    # Track, Playlist, Album, Artist, ResolvedAudioStream, LyricsDocument, AppSettings
│   └── Abstractions/              # IAuthSessionProvider, IPoTokenProvider, IInnerTubeClient, IStreamResolver,
│                                  # IAudioPlaybackEngine, IQueueService, ILyricsService, ICacheStore, IOfflineSyncService
│
├── Auth/                          # [계층 1] 03-authentication.md 구현체
│   ├── EphemeralWebViewLoginService.cs
│   ├── AuthenticatedEphemeralWebViewRunner.cs  # IPoTokenProvider 기반 헤드리스 WebView2 (HWND_MESSAGE)
│   ├── SapisidHashGenerator.cs                 # SAPISIDHASH / 1PHASH / 3PHASH + _u 서명
│   ├── DpapiSessionStore.cs                    # DPAPI 암호화 + 원자적 파일 교체
│   ├── AuthSessionManager.cs                   # IAuthSessionProvider + 쿠키 로테이션 병합
│   ├── InnerTubeAuthHandler.cs                 # DelegatingHandler (UseCookies=false)
│   └── CompositePremiumVerifier.cs             # 3중 Premium 검증 + 오프라인 7일 유예
│
├── InnerTube/                     # [계층 2] 01-innertube-api.md 구현체
│   ├── InnerTubeClient.cs                      # HTTP/2, Retry/Backoff, Continuation, hl/gl
│   ├── InnerTubeJsonContext.cs                 # System.Text.Json Source Generator 컨텍스트
│   ├── Parsers/                                # JsonDocument 방어적 파서 (Home, Explore, Search, Library, Playlist, Lyrics)
│   ├── Streaming/                              # WebRemixStreamResolver, PlayerScriptProvider, AcornimaJintDecipher
│   ├── Lyrics/                                 # CompositeLyricsService (YTM + LRCLIB)
│   └── Telemetry/                              # PlaybackTelemetryReporter (stats/playback & watchtime)
│
├── Storage/                       # [계층 2] SQLite · 스마트 LRU 캐시 · 오프라인 동기화 · 설정
│   ├── BoomboxDatabase.cs                      # Microsoft.Data.Sqlite 연결 풀 · WAL · 마이그레이션
│   ├── SettingsStore.cs                        # settings.json (Source Gen) 로드/저장
│   ├── StreamCacheRepository.cs                # LRU 캐시 메타데이터 & 용량 상한 Eviction
│   ├── OfflineRepository.cs                    # 오프라인 트랙/재생목록 · 참조 카운팅 · 자동 동기화 큐
│   ├── LyricsCacheRepository.cs                # 가사 + 네거티브 캐싱
│   ├── PlaybackStateRepository.cs              # 종료 시 대기열·재생 위치 저장 및 복원
│   └── ArtworkDiskCache.cs                     # 디스크 썸네일 캐시 (상한 제한)
│
├── Playback/                      # [계층 3] 02-native-playback.md 구현체 (MTA / UI 무의존)
│   ├── AudioPlaybackEngine.cs                  # Windows.Media.Playback.MediaPlayer 코어
│   ├── CachingRandomAccessStream.cs            # [GeneratedWinRTExposedType] IRandomAccessStream + 403 투명 갱신
│   ├── ThreeTierStreamResolver.cs              # Tier1(오프라인) -> Tier2(LRU) -> Tier3(원격 Range)
│   ├── DeferredPlaybackQueueController.cs      # MediaPlaybackList + MediaBinder 갭리스 큐
│   ├── CodecCapabilityProbe.cs                 # CodecQuery + 무음 WebM 스모크 프로브
│   ├── AudioOutputDeviceManager.cs             # MediaDevice + DeviceWatcher 핫플러그
│   └── VolumeNormalizationPolicy.cs            # loudnessDb 감쇠 계산
│
├── Integration/                   # [계층 3] Windows 11 네이티브 통합 · 2단계 초절전
│   ├── WindowSubclassHost.cs                   # 단일 MainWindow HWND 서브클래싱 (트레이/작업표시줄 통합)
│   ├── SmtcIntegrationBridge.cs                # SystemMediaTransportControls + CommandManager
│   ├── TrayIconService.cs                      # CsWin32 Shell_NotifyIconW + 컨텍스트 메뉴
│   ├── TaskbarThumbnailService.cs              # CsWin32 ITaskbarList3 (이전/재생·일시정지/다음)
│   ├── JumpListService.cs                      # Windows.UI.StartScreen.JumpList 동적 갱신
│   ├── StartupTaskService.cs                   # Windows.ApplicationModel.StartupTask 토글
│   ├── TrackToastNotificationService.cs        # AppNotificationManager 백그라운드 무음 토스트
│   └── IdleMemoryController.cs                 # 2단계 트레이 초절전 (Stage 1 숨김 -> Stage 2 언로드/트림)
│
├── ViewModels/                    # [계층 4] CommunityToolkit.Mvvm (ObservableObject / RelayCommand)
│   ├── ShellViewModel.cs                       # 네비게이션, 검색 자동완성, 우측 패널, 미니플레이어 상태
│   ├── PlayerBarViewModel.cs                   # 재생 상태 스냅샷 구독, 시크, 볼륨, 출력장치
│   ├── AuthGateViewModel.cs                    # 로그인 / Premium 검증 / 미구독 차단 화면 상태
│   ├── HomeViewModel.cs / ExploreViewModel.cs / SearchViewModel.cs
│   ├── LibraryViewModel.cs / PlaylistDetailViewModel.cs / OfflineViewModel.cs
│   ├── QueueViewModel.cs / LyricsViewModel.cs / SettingsViewModel.cs
│   └── NavigationStateStore.cs                 # Stage 2 언로드 시 현재 페이지·스크롤 위치 보존
│
├── Views/                         # [계층 5] WinUI 3 XAML 페이지 · 뷰
│   ├── AuthGateView.xaml / .cs                 # 로그인 & Premium 검증 게이트
│   ├── ShellView.xaml / .cs                    # 메인 Fluent 2 셸 (NavView + Frame + RightPanel + PlayerBar)
│   ├── MiniPlayerView.xaml / .cs               # CompactOverlay 전용 초소형 UI
│   ├── FullscreenNowPlayingView.xaml / .cs     # 전체 화면 앨범 아트 + 싱크 가사 오버레이
│   └── Pages/                                  # HomePage, ExplorePage, SearchPage, LibraryPage,
│                                               # PlaylistDetailPage, AlbumDetailPage, ArtistDetailPage,
│                                               # OfflinePage, SettingsPage
│
├── Controls/                      # 재사용 WinUI 3 커스텀 컨트롤
│   ├── PlayerBarControl.xaml / .cs
│   ├── QueueLyricsPanelControl.xaml / .cs
│   ├── TrackListRowControl.xaml / .cs
│   └── CachedArtworkImage.cs                   # DecodePixelWidth 강제 + 디스크 캐시 연동 이미지 컨트롤
│
├── Strings/                       # 다국어 리소스 (.resw)
│   ├── en-US/Resources.resw
│   └── ko-KR/Resources.resw
└── Assets/                        # MSIX 앱 아이콘, 트레이 .ico, 썸네일 툴바 아이콘, 무음 WebM 프로브 샘플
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
> 3. 단위 테스트가 필요해지는 시점에 `tests/Boombox.Tests/Boombox.Tests.csproj`를 추가해 `Core/`·`InnerTube/`·`Storage/`의 순수 C# 로직을 테스트할 수 있습니다.

### 1.3 최소 NuGet 패키지 매니페스트 (AOT-친화)

| 패키지 | 용도 | 채택 근거 (저리소스 · AOT 관점) |
| :--- | :--- | :--- |
| `Microsoft.WindowsAppSDK` (`2.7.0`) | WinUI 3 · `AppWindow` · `AppNotificationManager` · `AppInstance` | 프로젝트 기본 포함 |
| `Microsoft.Windows.SDK.BuildTools` / `.WinApp` (`0.8.0`) | MSIX 빌드 · `winapp run` 통합 | 프로젝트 기본 포함 |
| `CommunityToolkit.Mvvm` | `[ObservableProperty]`, `[RelayCommand]`, `WeakReferenceMessenger` | 100% Source Generator 기반, 리플렉션 0, 약한 참조로 메모리 누수 방지 |
| `CommunityToolkit.WinUI.Controls.SettingsControls` | `SettingsPage`의 `SettingsCard` · `SettingsExpander` | Windows 11 설정 앱과 같은 카드 · 좁은 폭 줄바꿈 · 접근성 기본 제공. Release 트리밍 게시에서 이 패키지의 경고 없음 |
| `Microsoft.Extensions.DependencyInjection` | 경량 DI 컨테이너 | 명시적 팩토리/타입 등록 시 AOT-safe |
| `Microsoft.Data.Sqlite` | 로컬 SQLite 접근 (WAL) | EF Core의 리플렉션·메모리 오버헤드(~25MB+)를 완전히 제거 |
| `Microsoft.Windows.CsWin32` | `Shell_NotifyIconW`, `ITaskbarList3`, `SetWindowSubclass`, `EmptyWorkingSet`, `HWND_MESSAGE` | 컴파일 타임 P/Invoke 소스 생성, 서드파티 트레이 라이브러리 의존성 0 |
| `Acornima` + `Jint` | `base.js` AST 서브트리 추출 및 `n-sig`/`cipher` 샌드박스 복호화 | 외부 `yt-dlp`/Node 바이너리 불필요 (`01-innertube-api.md` §3.3). Phase 1에서 AOT 트리밍 검증 |

---

## 2. 앱 진입점 · 단일 인스턴스 · DI 컨테이너 설계

### 2.1 커스텀 `Program.cs` (단일 인스턴스 & `StartupTask` 조용한 시작)

WinUI 3 앱은 기본적으로 다중 인스턴스로 실행됩니다. 음악 플레이어에서 점프 리스트나 시작 메뉴를 다시 눌렀을 때 프로세스가 중복 기동되면 안 되므로, `Boombox.csproj`에 `DISABLE_XAML_GENERATED_MAIN`을 추가하고 `Program.cs`에서 XAML 초기화 **이전**에 인스턴스를 판별합니다.

```xml
<!-- Boombox.csproj PropertyGroup -->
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

        var activationArgs = AppInstance.GetCurrent().GetActivatedEventArgs();
        var mainInstance = AppInstance.FindOrRegisterForKey(InstanceKey);

        if (!mainInstance.IsCurrent)
        {
            // XAML / GPU 초기화 전에 기존 인스턴스로 즉시 활성화 전달 후 종료
            mainInstance.RedirectActivationToAsync(activationArgs).AsTask().GetAwaiter().GetResult();
            return 0;
        }

        // 부팅 자동 실행(StartupTask) 여부 판별 -> 창을 띄우지 않고 트레이 시작
        bool startMinimizedToTray = activationArgs.Kind == ExtendedActivationKind.StartupTask;

        Application.Start(_ =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App(startMinimizedToTray, activationArgs);
        });

        return 0;
    }
}
```

### 2.2 DI 서비스 수명 및 스레드 친화성 맵 (`App.xaml.cs`)

| 서비스 | 수명 | 스레드 모델 | 역할 |
| :--- | :---: | :---: | :--- |
| `SettingsStore`, `BoomboxDatabase` | Singleton | MTA (Thread-safe) | 설정·SQLite WAL 접근 |
| `DpapiSessionStore`, `AuthSessionManager`, `InnerTubeAuthHandler` | Singleton | MTA | DPAPI 쿠키 저장, `SAPISIDHASH`, `Set-Cookie` 로테이션 |
| `EphemeralWebViewLoginService`, `AuthenticatedEphemeralWebViewRunner` | Singleton | UI STA 호출 경유 | 일회성 WebView2 직렬화 게이트(`SemaphoreSlim(1,1)`) |
| `CompositePremiumVerifier` | Singleton | MTA | Premium 3중 검증 및 7일 오프라인 유예 |
| `InnerTubeClient`, `WebRemixStreamResolver`, `CompositeLyricsService`, `PlaybackTelemetryReporter` | Singleton | MTA | InnerTube 통신·복호화·가사·시청 기록 |
| `StreamCacheRepository`, `OfflineRepository`, `OfflineSyncWorker`, `ArtworkDiskCache` | Singleton | MTA | LRU 캐시·오프라인 다운로드 워커·디스크 아트워크 |
| `CodecCapabilityProbe`, `AudioOutputDeviceManager`, `ThreeTierStreamResolver`, `AudioPlaybackEngine` | Singleton | MTA (`Agile`) | Windows 네이티브 오디오 재생 코어 |
| `SmtcIntegrationBridge`, `TrackToastNotificationService`, `JumpListService`, `StartupTaskService` | Singleton | MTA / WinRT | Windows 11 OS 통합 |
| `WindowSubclassHost`, `TrayIconService`, `TaskbarThumbnailService`, `IdleMemoryController` | Singleton | UI STA (HWND 바인딩) | 단일 `MainWindow` HWND 통합 및 2단계 절전 |
| `ShellViewModel`, `PlayerBarViewModel`, `NavigationStateStore` | Singleton | UI STA | 셸·플레이어 바 상시 상태 및 Stage 2 복원 스냅샷 |
| `HomeViewModel`, `ExploreViewModel`, `SearchViewModel`, `LibraryViewModel`, `PlaylistDetailViewModel`, `OfflineViewModel`, `SettingsViewModel` | Transient | UI STA | 페이지 언로드(Stage 2) 시 함께 GC 회수 |

---

## 3. 로컬 스토리지 및 SQLite 데이터베이스 설계 (`Storage/`)

### 3.1 MSIX AppData 디렉터리 레이아웃

Windows 11의 저장소 센스(Storage Sense)와 백업 정책에 부합하도록 영구 데이터(`LocalFolder`)와 재생성 가능한 캐시(`LocalCacheFolder`)를 엄격히 분리합니다.

```text
%LOCALAPPDATA%\Packages\<BoomboxPFN>\
├── LocalState\                         # ApplicationData.Current.LocalFolder (영구 사용자 데이터)
│   ├── auth\
│   │   └── session.dat                 # DPAPI 암호화 쿠키 + ytcfg (BMBX 봉투, 03-authentication.md)
│   ├── settings.json                   # AppSettings (Source Gen JSON, 기동 시 1회 읽기)
│   ├── data\
│   │   ├── boombox.db                  # SQLite WAL 메인 DB
│   │   ├── boombox.db-wal
│   │   └── boombox.db-shm
│   └── offline\                        # 사용자가 명시적으로 오프라인 저장한 영구 파일 (LRU 제외)
│       ├── audio\{videoId}_{itag}.{m4a|webm}
│       └── art\{videoId}.jpg
│
└── LocalCache\                         # ApplicationData.Current.LocalCacheFolder (캐시 · 임시)
    ├── streams\                        # 스마트 LRU 스트림 캐시 (사용자 용량 상한 내 자동 정리)
    │   ├── {videoId}_{itag}.bin        # 완전 캐시 히트 (Tier 2 -> StorageFile 직접 재생)
    │   └── {videoId}_{itag}.part       # 다운로드 중 부분 캐시 (비트맵 메타 동반)
    ├── art\                            # 디스크 썸네일 캐시 (최대 150 MB LRU)
    │   └── {sha256_prefix}.jpg
    ├── scripts\
    │   ├── player_{hash}.js            # base.js 캐시 (최대 2개 유지)
    │   ├── decipher_{hash}.json        # 추출된 서명/n 스니펫 (다음 실행은 base.js를 파싱하지 않음)
    │   └── current.txt                 # 마지막으로 찾은 스크립트 해시와 URL
    └── WebView2Ephemeral\              # 로그인 / PO Token 일시 UDF (종료 및 기동 시 sweep 삭제)
        └── {purpose}-{guid}\
```

> [!TIP]
> **`settings.json` vs `boombox.db` 분리 이유**: 테마·언어·창 크기·음질 설정 같은 소형 구성은 `LocalFolder\settings.json`에 두어 앱 기동 시 SQLite 엔진을 열기 전(<5ms)에도 즉시 테마와 언어를 적용할 수 있습니다. 반면 수천 건의 트랙·캐시·가사·오프라인 관계형 인덱스는 `boombox.db`가 담당합니다.

### 3.2 SQLite 스키마 (`boombox.db`)

DB 초기화 시 다음 PRAGMA를 적용하여 쓰기 경합과 디스크 I/O를 최소화합니다.

```sql
PRAGMA journal_mode = WAL;
PRAGMA synchronous = NORMAL;
PRAGMA foreign_keys = ON;
PRAGMA temp_store = MEMORY;
PRAGMA cache_size = -4000; -- 약 4 MB로 SQLite 페이지 캐시 상한 제한 (저메모리 목표)
```

```sql
-- 스키마 버전 관리
CREATE TABLE IF NOT EXISTS schema_migrations (
    version         INTEGER PRIMARY KEY,
    applied_utc     INTEGER NOT NULL
);

-- 1. 정규화된 트랙 메타데이터 (오프라인·캐시·대기열·가사가 공통 참조)
CREATE TABLE IF NOT EXISTS tracks (
    video_id        TEXT PRIMARY KEY,
    title           TEXT NOT NULL,
    artists_json    TEXT NOT NULL,          -- [{"name":"...","browseId":"UC..."}]
    album_id        TEXT,
    album_title     TEXT,
    duration_ms     INTEGER NOT NULL DEFAULT 0,
    thumbnail_url   TEXT,
    loudness_db     REAL,
    is_liked        INTEGER NOT NULL DEFAULT 0, -- 0: neutral, 1: liked, -1: disliked
    updated_utc     INTEGER NOT NULL
);

-- 2. 명시적 오프라인 저장 트랙 (Tier 1, LRU 대상 제외)
CREATE TABLE IF NOT EXISTS offline_tracks (
    video_id        TEXT PRIMARY KEY REFERENCES tracks(video_id) ON DELETE CASCADE,
    itag            INTEGER NOT NULL,
    mime_type       TEXT NOT NULL,
    file_rel_path   TEXT NOT NULL,          -- offline/audio/{videoId}_{itag}.m4a
    art_rel_path    TEXT,                   -- offline/art/{videoId}.jpg
    size_bytes      INTEGER NOT NULL DEFAULT 0,
    is_manual_pin   INTEGER NOT NULL DEFAULT 0, -- 1이면 개별 트랙 수동 고정 (재생목록 삭제되어도 유지)
    state           INTEGER NOT NULL DEFAULT 0, -- 0:Queued, 1:Downloading, 2:Completed, 3:Failed
    retry_count     INTEGER NOT NULL DEFAULT 0,
    last_error      TEXT,
    downloaded_utc  INTEGER
);
CREATE INDEX IF NOT EXISTS idx_offline_tracks_state ON offline_tracks(state);

-- 3. 오프라인 지정 재생목록 및 자동 동기화 상태
CREATE TABLE IF NOT EXISTS offline_playlists (
    playlist_id     TEXT PRIMARY KEY,       -- 'VLLM' (좋아요) 또는 순수 ID 'PL...'
    title           TEXT NOT NULL,
    subtitle        TEXT,
    thumbnail_url   TEXT,
    auto_sync       INTEGER NOT NULL DEFAULT 1,
    snapshot_hash   TEXT,                   -- 마지막 동기화 트랙 목록 해시 (변경 없으면 스킵)
    last_synced_utc INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS offline_playlist_items (
    playlist_id     TEXT NOT NULL REFERENCES offline_playlists(playlist_id) ON DELETE CASCADE,
    video_id        TEXT NOT NULL REFERENCES tracks(video_id) ON DELETE CASCADE,
    set_video_id    TEXT,
    position        INTEGER NOT NULL,
    PRIMARY KEY (playlist_id, position)
);
CREATE INDEX IF NOT EXISTS idx_offline_pl_items_video ON offline_playlist_items(video_id);

-- 4. 스마트 스트림 캐시 (Tier 2, 용량 상한 LRU)
CREATE TABLE IF NOT EXISTS stream_cache (
    video_id        TEXT NOT NULL,
    itag            INTEGER NOT NULL,
    mime_type       TEXT NOT NULL,
    file_rel_path   TEXT NOT NULL,          -- streams/{videoId}_{itag}.bin
    content_length  INTEGER NOT NULL,
    size_bytes      INTEGER NOT NULL,
    is_complete     INTEGER NOT NULL DEFAULT 0,
    last_accessed_utc INTEGER NOT NULL,
    created_utc     INTEGER NOT NULL,
    PRIMARY KEY (video_id, itag)
);
CREATE INDEX IF NOT EXISTS idx_stream_cache_lru ON stream_cache(last_accessed_utc ASC);

-- 5. 실시간 싱크 가사 캐시 (YTM + LRCLIB + 네거티브 캐싱)
CREATE TABLE IF NOT EXISTS lyrics_cache (
    video_id        TEXT PRIMARY KEY,
    source          TEXT NOT NULL,          -- 'ytm_synced' | 'ytm_plain' | 'lrclib_synced' | 'lrclib_plain' | 'none'
    synced_lrc      TEXT,                   -- LRC 타임스탬프 원문
    plain_text      TEXT,
    attribution     TEXT,                   -- 가사 출처 표기 (예: Musixmatch / LyricFind / LRCLIB)
    fetched_utc     INTEGER NOT NULL,
    expires_utc     INTEGER NOT NULL        -- 'none'은 7일, 일반 가사는 90일
);

-- 6. 마지막 재생 세션 상태 (싱글톤 행 id = 1, 재실행 시 즉시 복원)
CREATE TABLE IF NOT EXISTS playback_state (
    id              INTEGER PRIMARY KEY CHECK (id = 1),
    current_video_id TEXT,
    position_ms     INTEGER NOT NULL DEFAULT 0,
    volume          REAL NOT NULL DEFAULT 0.8,
    is_muted        INTEGER NOT NULL DEFAULT 0,
    shuffle_enabled INTEGER NOT NULL DEFAULT 0,
    repeat_mode     INTEGER NOT NULL DEFAULT 0, -- 0:Off, 1:All, 2:One
    queue_json      TEXT NOT NULL DEFAULT '[]', -- 최대 500곡 직렬화
    updated_utc     INTEGER NOT NULL
);
```

### 3.3 오프라인 재생목록 자동 동기화 & 참조 카운팅 정책

1. **참조 카운팅 (고아 파일 방지)**:
   - 사용자가 오프라인 재생목록 A를 해제하거나 YouTube Music에서 곡이 제거되었을 때, 해당 `video_id`의 삭제 가능 조건은 다음과 같습니다:
     $$\text{CanDelete}(v) \iff \text{is\_manual\_pin} = 0 \;\land\; \text{COUNT}(\text{offline\_playlist\_items where video\_id}=v) = 0$$
   - 조건을 만족하는 곡만 `offline/audio/` 파일과 `offline_tracks` 행을 원자적으로 삭제합니다.
2. **백그라운드 동기화 주기 및 트리거**:
   - **트리거**: 앱 기동 완료 15초 후(UI 초기 렌더 방해 금지), 네트워크 오프라인→온라인 복구 시, 사용자가 오프라인 재생목록 편집 직후, 수동 "지금 동기화" 버튼 클릭.
   - **경량 차분(Diff)**: `VLLM` 또는 `VL{playlistId}` 전체를 `InnerTubeClient`로 조회 → 기존 `offline_playlist_items`와 차집합 계산 → 추가된 곡만 `Channel<OfflineDownloadJob>`에 적재(동시 다운로드 최대 2개, 청크 단위 스트리밍 저장 + 가사·앨범 아트 함께 오프라인 저장).
   - **스마트 캐시 승격(Promotion)**: 다운로드 대상 곡이 이미 `stream_cache`(Tier 2, 동일/상위 음질, `is_complete = 1`)에 존재하면 네트워크 재다운로드 없이 파일 이동/복사로 즉시 오프라인 저장을 완료합니다.
3. **LRU 스마트 캐시 Eviction**:
   - 사용자 설정 상한(기본 `2 GB`, 선택지 `512 MB / 1 GB / 2 GB / 5 GB / 10 GB`).
   - 새 캐시 파일 커밋 시 `SUM(size_bytes) > maxBytes`이면 `last_accessed_utc ASC` 순으로 현재 재생 중이 아닌 항목을 상한의 85% 수준까지 일괄 정리하여 빈번한 Eviction 스래싱을 방지합니다.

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
    HasSession -- "예" --> CheckPrem["CompositePremiumVerifier 검증 (오프라인 시 7일 유예)"]

    AuthGate --> LoginWV["Ephemeral WebView2 로그인 -> BrowserProcessExited 회수"]
    LoginWV --> CheckPrem

    CheckPrem -- "Premium 확인" --> MainShell["ShellView 진입 + 마지막 재생 상태 복원"]
    CheckPrem -- "미구독 / 만료" --> Blocked["AuthGateView (YouTube Premium 필수 안내 + 로그아웃)"]
    CheckPrem -- "세션 만료(401)" --> AuthGate
```

### 4.2 Windows 11 Fluent 2 메인 셸 와이어프레임 (`MainWindow.xaml`)

`MainWindow`는 `MicaBackdrop Kind="BaseAlt"`와 확장 커스텀 `TitleBar`(`TitleBarHeightOption.Tall`, 48px)를 사용하며, 3행 루트 그리드로 구성됩니다.

```text
+---------------------------------------------------------------------------------------------------+
| [≡] [🎵] Boombox           [ 🔍 곡, 앨범, 아티스트 검색...                ]        [📌] [👤]  ─ □ × |  Row 0: TitleBar (48px)
+--------------------+------------------------------------------------------+-----------------------+
|  🏠 홈             |                                                      | [대기열]  [가사]  [⤢] |
|  🧭 탐색           |   <Frame x:Name="NavFrame" />                        |-----------------------|
|  📚 보관함         |                                                      |  ▶ 현재 재생 곡       |
|  📥 오프라인       |   • HomePage: 맞춤 믹스 / 다시 듣기 캐러셀           |    다음 곡 1 (드래그) |
|  ----------------  |   • ExplorePage: 차트 / 분위기·장르 / 신곡           |    다음 곡 2          |
|  내 재생목록       |   • SearchPage: 필터 탭(곡/앨범/아티스트/플리)       |    ...                |  Row 1: Main Content (*)
|   ♥ 좋아요 표시한  |   • LibraryPage: 탭(플리/좋아요/앨범/아티스트)       |  (또는 실시간 싱크    |
|   ♫ 작업용 Lo-Fi   |   • PlaylistDetailPage: 헤더 + 트랙 편집/순서 변경   |   가사 자동 스크롤,   |
|   ♫ 드라이브       |   • OfflinePage: 동기화 상태 + 저장 곡/플리          |   클릭 시 Seek)       |
|                    |                                                      |                       |
|  ⚙ 설정            |                                                      |  [토글 숨김 가능]     |
+--------------------+------------------------------------------------------+-----------------------+
| [56x56 아트] 곡 제목 (♡) [↓]      [🔀] [⏮] [ ▶ ] [⏭] [🔁]                [🔊 ───●] [🎧] [📝] [☰] [⧉] |  Row 2: Player Bar (84px)
|              아티스트 · 앨범      1:24 ────────●──────────── 3:48                                   |
+---------------------------------------------------------------------------------------------------+
```

#### 주요 UI/UX 설계 세부사항
- **타이틀바 통합 검색 (`AutoSuggestBox`)**: 300ms 디바운스로 `/music/get_search_suggestions`를 호출해 자동완성 제안 표시, Enter 제출 시 `SearchPage`로 이동.
- **우측 슬라이드 패널 (360px, 기본 닫힘/상태 기억)**: `대기열(Up Next)`과 `실시간 가사(Synced Lyrics)` 두 탭을 전환. 대기열은 `ListView` `CanReorderItems="True"`로 드래그 순서 변경·삭제 지원. 가사 탭은 현재 재생 위치에 맞춰 활성 가사 줄을 강조·중앙 스크롤하며, 줄 클릭 시 해당 타임스탬프로 즉시 Seek.
- **전체 화면 지금 재생 / 가사 오버레이 (`FullscreenNowPlayingView`)**: 우측 패널의 `[⤢]` 또는 플레이어 바 앨범 아트 클릭 시 `ShellView` 위에 부드럽게 표시. 좌측 대형 앨범 아트(640px 디코드) + 우측 대형 타이포그래피 싱크 가사. `Esc` 키로 즉시 복귀.
- **페이지 캐싱 정책 (`NavigationCacheMode="Disabled"`)**: XAML `Page` 인스턴스 자체를 `Frame`에 캐싱하면 여러 페이지의 `ListView`/`Image` 비주얼 트리가 메모리에 누적됩니다. 대신 페이지 UI는 항상 해제하고, 각 피드의 경량 데이터 DTO만 `FeedMemoryCache`(TTL 5분, 최대 8개 항목)에 보관해 재방문 시 네트워크 대기 없이 가볍게 렌더링합니다.

### 4.3 Compact Overlay 미니 플레이어 (단일 윈도우 프레젠터 전환)

별도의 `MiniPlayerWindow`를 생성하면 XAML 컴포지터와 DXGI 스왑체인이 2중으로 할당되어 RAM/GPU가 20~30 MB 추가 소모됩니다. Boombox는 **단일 `MainWindow`의 프레젠터 전환**으로 이를 해결합니다.

1. **진입 (`EnterCompactOverlay`)**:
   - 현재 `OverlappedPresenter`의 창 위치(`AppWindow.Position`)와 크기(`AppWindow.Size`)를 메모리에 저장.
   - `ShellView`의 무거운 페이지 콘텐츠(`NavFrame`)를 일시 분리하고 `RootContent`를 경량 `MiniPlayerView`로 교체.
   - `var compact = CompactOverlayPresenter.Create(); compact.InitialSize = CompactOverlaySize.Small; AppWindow.SetPresenter(compact);`
   - `XamlRoot.RasterizationScale`을 곱한 물리 픽셀 크기로 `AppWindow.Resize(new SizeInt32((int)(340 * scale), (int)(136 * scale)))` 호출 (항상 위 초소형 가로 바 형태: 72px 앨범 아트 + 곡명/아티스트 + 한 줄 현재 싱크 가사 + 이전/재생·일시정지/다음/좋아요/복귀 버튼).
2. **복귀 (`ExitCompactOverlay`)**:
   - `AppWindow.SetPresenter(OverlappedPresenter.Create())` → 저장된 위치·크기 복원 → `ShellView` 복귀 및 마지막 페이지 복원.

### 4.4 이미지 디코딩 메모리 예산 (`CachedArtworkImage`)

WinUI 3 음악 앱에서 메모리 급증의 가장 큰 원인은 YouTube Music의 고해상도 썸네일(`w1200-h1200`)을 `BitmapImage`에 그대로 바인딩해 GPU 텍스처로 디코딩하는 것입니다. Boombox는 두 가지 방어선을 강제합니다.

1. **YouTube URL 썸네일 리사이즈 정규화**: `lh3.googleusercontent.com` URL의 `=w1200-h1200` 접미사를 슬롯별 적정 해상도(`w120-h120`, `w360-h360`, `w640-h640`)로 요청해 네트워크 트래픽부터 절감.
2. **`BitmapImage.DecodePixelWidth` 강제 상한**:

| UI 슬롯 | 논리 크기 (epx) | `DecodePixelWidth` (물리 px) | 장당 디코딩 RAM |
| :--- | :---: | :---: | :---: |
| 트랙 리스트 행 썸네일 | `40 × 40` | `80` (`DecodePixelType.Logical` 시 `40`) | ~25 KB |
| 하단 플레이어 바 / 미니 플레이어 | `56 × 56` / `72 × 72` | `144` | ~80 KB |
| 홈 · 탐색 · 보관함 앨범 카드 | `180 × 180` | `360` | ~500 KB |
| 전체 화면 지금 재생 / 상세 헤더 | `320 × 320` | `640` | ~1.6 MB |

### 4.5 다국어 (`.resw`) 및 설정 페이지 구조

- **현지화**: `Strings/en-US/Resources.resw`(기본 폴백) + `Strings/ko-KR/Resources.resw`. `x:Uid` 기반 XAML 정적 바인딩과 `Microsoft.Windows.ApplicationModel.Resources.ResourceLoader` 사용. 설정에서 언어 변경 시 `Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride` 저장 + InnerTube `hl` 갱신 + 재시작 안내 배너 표시.
- **`SettingsPage` 섹션 구성** (`CommunityToolkit.WinUI.Controls.SettingsControls`의 `SettingsCard`/`SettingsExpander`, 1열 · 최대 1000px):
  1. **계정**: 로그인된 Google 계정 아바타·이름, YouTube Premium 상태 배지, 로그아웃 버튼
  2. **오디오 및 재생**: 스트리밍 음질(`Premium 256kbps` / `보통 128kbps` / `절약`), 오프라인 저장 음질(개별 선택), 코덱 우선순위(`AAC 우선(권장)` / `Opus 우선`), 오디오 출력 장치 선택, 볼륨 평준화(`loudnessDb`) 토글
  3. **저장소 및 오프라인**: 스마트 캐시 용량 상한(`512MB~10GB`), 현재 캐시 사용량 표시 및 "캐시 비우기", 오프라인 저장 용량 표시 및 재생목록 자동 동기화 토글
  4. **Windows 통합**: Windows 시작 시 트레이로 자동 실행(`StartupTask` 실시간 상태 반영 — 작업 관리자에서 비활성화된 경우 안내 표시), 창 닫기 시 트레이 최소화 토글, 백그라운드 곡 변경 토스트 알림 토글
  5. **모양 및 언어**: 테마(`시스템 설정` / `라이트` / `다크`), 표시 언어(`시스템` / `한국어` / `English`)
  6. **정보**: 앱 버전

---

## 5. Windows 11 통합 & 2단계 초절전 상태 머신 (`Integration/`)

### 5.1 단일 HWND 서브클래싱 (`WindowSubclassHost`)

`MainWindow`의 단일 Win32 `HWND`에 `SetWindowSubclass`(`CsWin32`)를 한 번만 등록하여 OS 셸 메시지를 통합 라우팅합니다.

- **`WM_APP_TRAYICON` (`WM_APP + 1`)**: 트레이 아이콘 좌클릭(창 복원/전면 활성화) 및 우클릭(Win32 `CreatePopupMenu` + `TrackPopupMenuEx` — 재생/일시정지, 다음/이전 곡, 미니 플레이어, Boombox 열기, 완전 종료).
- **`WM_COMMAND` (`THBN_CLICKED`)**: 작업 표시줄 호버 썸네일 툴바(`ITaskbarList3`)의 이전·재생/일시정지·다음 버튼 클릭을 `IAudioPlaybackEngine`으로 전달.
- **`WM_TASKBARCREATED`** (`RegisterWindowMessageW("TaskbarCreated")`): `explorer.exe`가 재시작될 때 트레이 아이콘과 `ITaskbarList3` 썸네일 툴바 버튼을 자동 재등록.

### 5.2 점프 리스트 (`JumpListService`) 및 활성화 라우팅

- `JumpList.LoadCurrentAsync()`로 "좋아요 표시한 음악"(`--jump playlist:VLLM`) 고정 항목과 최근 재생한 재생목록 최대 5개(`--jump playlist:{id}`)를 갱신합니다.
- 사용자가 점프 리스트 항목을 클릭하면 `Program.cs`의 `RedirectActivationToAsync`를 통해 실행 중인 메인 인스턴스의 `AppInstance.Activated` 이벤트로 인수가 전달되고, `ShellViewModel`이 해당 재생목록 페이지로 이동(또는 즉시 재생)하며 창을 전면 표시합니다.

### 5.3 2단계 트레이 초절전 상태 머신 (`IdleMemoryController`)

```mermaid
stateDiagram-v2
    [*] --> Active : 앱 일반 실행
    [*] --> TrayStage1_Hidden : StartupTask 조용한 시작

    Active --> CompactOverlay : 미니 플레이어 버튼
    CompactOverlay --> Active : 복귀 버튼

    Active --> TrayStage1_Hidden : 창 닫기(X) -> Closing 취소 + AppWindow.Hide()
    CompactOverlay --> TrayStage1_Hidden : 창 닫기(X) -> AppWindow.Hide()

    state TrayStage1_Hidden {
        [*] --> SuspendTimers : 시크바·가사 타이머 및 애니메이션 중지
        SuspendTimers --> WaitIdle : 60초 유휴 타이머 시작 (재오픈 < 50ms)
    }

    TrayStage1_Hidden --> Active : 트레이 클릭 / SingleInstance 재활성화
    TrayStage1_Hidden --> TrayStage2_Unloaded : 60초 경과

    state TrayStage2_Unloaded {
        [*] --> SnapshotNav : NavigationStateStore에 페이지·스크롤 저장
        SnapshotNav --> ClearVisualTree : NavFrame.Content=null / BackStack 비우기 / 우측 패널 해제
        ClearVisualTree --> TrimMemory : ArtworkMemoryCache 정리 + GC.Collect + EmptyWorkingSet
    }

    TrayStage2_Unloaded --> Active : 트레이 클릭 -> AppWindow.Show() + 페이지·스냅샷 즉시 복원
    TrayStage2_Unloaded --> [*] : 트레이 [종료] -> 상태 저장 후 완전 종료
    TrayStage1_Hidden --> [*] : 트레이 [종료] -> 상태 저장 후 완전 종료
    Active --> [*] : 명시적 종료
```

> [!IMPORTANT]
> **목표 리소스 예산 (Windows 11 x64 기준)**:
> - 일반 포그라운드 탐색·재생: RAM **~65–110 MB**, GPU **< 2%**
> - `CompactOverlay` 미니 플레이어: RAM **~45–75 MB**
> - `TrayStage2_Unloaded` 백그라운드 재생: RAM **~25–45 MB**, GPU **~0%**, CPU **< 1%**, 잔류 `msedgewebview2.exe` **0개 (0 MB)**

---

## 6. 단계별 구현 로드맵 및 `winapp` 검증 기준

각 Phase는 독립적으로 빌드·실행·검증 가능한 수직 슬라이스(Vertical Slice)로 구성하며, 매 단계 완료 시 `AGENTS.md`의 `winapp` CLI 워크플로우로 실동작을 검증합니다.

| Phase | 구현 범위 (핵심 파일) | 완료 검증 기준 (`winapp` CLI) |
| :--- | :--- | :--- |
| **Phase 1 — 코어 셸 · 인증 · 첫 재생** | • NuGet 추가 (`CommunityToolkit.Mvvm`, `DI`, `Sqlite`, `CsWin32`, `Acornima`, `Jint`)<br>• `Core/` 모델·인터페이스, `Program.cs`(단일 인스턴스), `App.xaml.cs`(DI)<br>• `Strings/ko-KR`·`en-US` `.resw`, `MainWindow.xaml`(`Mica Alt`, Fluent 2 셸 골격)<br>• `Auth/`: 일회성 WebView2 로그인·`BrowserProcessExited` 회수·DPAPI·`SAPISIDHASH`·Premium 검증<br>• `InnerTube/`: `InnerTubeClient`, `search`, `player`, `WebRemixStreamResolver` + `Acornima/Jint` + `IPoTokenProvider`<br>• `Playback/`: `CodecCapabilityProbe`, `CachingRandomAccessStream`, `AudioPlaybackEngine`, `SmtcIntegrationBridge` | • `dotnet build -p:Platform=x64` 오류·경고 0<br>• `winapp run`: 로그인 완료 직후 작업 관리자에서 `msedgewebview2.exe` 0개 확인<br>• 검색 → 곡 클릭 → Premium 256kbps 네이티브 재생 + Windows 빠른 설정(SMTC) 제어 정상 동작<br>• `winapp ui inspect -a Boombox` + `winapp ui screenshot`으로 셸 레이아웃 확인 |
| **Phase 2 — 탐색 · 보관함 · 재생목록 · 대기열** | • `HomePage`, `ExplorePage`(차트·분위기·신곡), `SearchPage`(자동완성+필터)<br>• `LibraryPage`(보관함 4탭 — 좋아요는 `VLLM`), `PlaylistDetailPage`, `AlbumDetailPage`, `ArtistDetailPage`<br>• 쓰기 API: 좋아요 토글, 아티스트 구독, 재생목록 생성·편집·순서 변경·삭제<br>• `DeferredPlaybackQueueController`(`MediaPlaybackList` + `MediaBinder` 갭리스), 자동 라디오, `PlaybackTelemetryReporter`(`stats/playback` & `watchtime`), `PlaybackStateRepository`(종료 후 대기열 복원) | • 갭리스 곡 전환 및 `VLLM` 전체 좋아요 페이지네이션 확인<br>• 재생목록 곡 추가/순서 변경 후 YouTube Music 웹과 동기화 일치 확인<br>• `winapp ui`로 주요 탭 네비게이션 및 검색 플로우 자동 검증 |
| **Phase 3 — Windows 11 심층 통합 & 2단계 초절전** | • `WindowSubclassHost`, `TrayIconService`, `IdleMemoryController`(Stage 1 → 60초 → Stage 2 언로드·트림)<br>• `TaskbarThumbnailService`(`ITaskbarList3`), `JumpListService`, `StartupTaskService`, `TrackToastNotificationService`<br>• `MiniPlayerView` (`CompactOverlayPresenter` 단일 윈도우 전환)<br>• `AudioOutputDeviceManager`(출력 장치 선택 + 핫플러그), `VolumeNormalizationPolicy`(`loudnessDb`) | • 트레이 최소화 60초 후 작업 관리자 RAM(<45MB)·GPU(~0%) 실측<br>• 트레이 복원 시 마지막 페이지·스크롤 복구 확인<br>• 작업 표시줄 호버 버튼·점프 리스트·Compact Overlay 전환·무음 토스트 동작 확인 |
| **Phase 4 — 싱크 가사 · 스마트 캐시 · 오프라인 동기화** | • `CompositeLyricsService`(YTM + LRCLIB) + `LyricsCacheRepository` + 우측 가사 패널 & `FullscreenNowPlayingView`(클릭 시 Seek)<br>• `BoomboxDatabase` 전체 테이블, `ThreeTierStreamResolver`, `StreamCacheRepository`(LRU 상한 Eviction)<br>• `OfflineRepository` & `OfflineSyncWorker`(수동 저장 + 재생목록 자동 동기화 + 참조 카운팅)<br>• `SettingsPage` 전체 옵션(음질 분리, 캐시/오프라인 관리, 언어/테마, Windows 통합) | • 네트워크 차단 상태에서 오프라인 저장 곡·싱크 가사·앨범 아트 재생 확인<br>• 스마트 캐시 상한 초과 시 LRU Eviction 정상 동작 확인<br>• 재재생 곡 네트워크 요청 0건(Tier 2 `StorageFile` 직접 재생) 확인 |
| **Phase 5 — 프로파일링 · AOT 벤치마크 · MSIX 패키징** | • `winapp run --profile` + `winapp perf analyze`로 시작 시간·레이아웃·GC·메모리 프로파일링<br>• **NativeAOT (`--aot`) vs CoreCLR ReadyToRun(R2R)** 5회 벤치마크 결과 **NativeAOT를 Release 기본 프로필로 확정** (`-p:BoomboxAot=false`로 R2R 폴백 유지; 벤치마크·빌드 명령은 `00-design-spec.md` 참조)<br>• `x64` + `ARM64` MSIX 패키징 및 로컬 인증서 서명 테스트 | • `winapp perf analyze` 병목 해소<br>• `winapp package boombox.csproj -c Release --arch x64`로 NativeAOT `.msix`(13.8 MB) 생성 및 클린 설치 검증 |
