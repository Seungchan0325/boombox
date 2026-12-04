# Boombox — Windows 11 네이티브 오디오 재생 및 미디어 통합 설계서

> **대상 플랫폼**: Windows 11 22H2 (Build 22621+) · `x64` / `ARM64` · MSIX 패키지  
> **기술 스택**: WinUI 3 · Windows App SDK · C# (.NET 11 SDK 환경) · CsWinRT · NativeAOT / ReadyToRun 호환  
> **설계 기준 문서**: [00-design-spec.md](./00-design-spec.md)

---

## 1. 오디오 전용 네이티브 재생 아키텍처

### 1.1 `Windows.Media.Playback.MediaPlayer` (Media Foundation) 채택 근거

Boombox는 Chromium/Electron 또는 상시 WebView2의 `<audio>` 태그를 배제하고, Windows 11 OS에 내장된 **`Windows.Media.Playback.MediaPlayer`** (하부 파이프라인: **Windows Media Foundation + WASAPI**)를 단일 오디오 엔진으로 채택한다.

| 비교 항목 | `Windows.Media.Playback.MediaPlayer` (채택) | LibVLC / FFmpeg 래퍼 | NAudio / CSCore (직접 WASAPI) | WebView2 `<audio>` |
| :--- | :--- | :--- | :--- | :--- |
| **패키지 크기 추가** | **0 MB** (OS 내장 WinRT/MF) | +40~90 MB (x64+ARM64 네이티브 DLL) | +2~5 MB + 별도 AAC/Opus 디코더 번들 필요 | WebView2 런타임 의존 |
| **재생 시 추가 메모리** | **~8~18 MB** (오디오 전용 파이프라인) | ~35~70 MB | ~15~30 MB | ~150~350 MB (다중 프로세스) |
| **ARM64 네이티브 지원** | **완벽 (OS 인박스 ARM64 바이너리)** | 별도 ARM64 빌드 관리 필요 | 코덱 네이티브 DLL별 관리 필요 | 프로세스 오버헤드 큼 |
| **갭리스 재생 (Gapless)** | **`MediaPlaybackList` OS 내장 지원** | 직접 파이프라인 구성 필요 | 수동 샘플링/버퍼 이어붙이기 필요 | MSE 수동 세그먼트 연결 필요 |
| **SMTC / 하드웨어 미디어 키** | **네이티브 통합 (`CommandManager` / `SystemMediaTransportControls`)** | 별도 SMTC 브릿지 구현 필요 | 별도 SMTC 브릿지 구현 필요 | 브라우저 프로세스 단위 제어 |
| **출력 장치 전환** | **`MediaPlayer.AudioDevice` 1줄 바인딩** | 엔진별 장치 재열거 필요 | 직접 `MMDevice` 세션 재생성 | OS 기본 장치 고정 |
| **백그라운드 초절전 호환** | **Agile/MTA 객체 — UI 스레드 완전 무의존** | 스레드 수명 직접 관리 | 스레드 수명 직접 관리 | 렌더러 프로세스 상시 점유 |
| **NativeAOT 친화성** | **높음** (CsWinRT 정적 프로젝션) | P/Invoke 래퍼 유지보수 필요 | 일부 COM/리플렉션 손질 필요 | 해당 없음 |

> [!IMPORTANT]
> **`MediaPlayer`의 스레딩 모델**: Microsoft 공식 WinRT 메타데이터 기준 `Windows.Media.Playback.MediaPlayer`, `MediaPlaybackList`, `MediaSource`, `MediaBinder`, `SystemMediaTransportControls`는 모두 `[MarshalingBehavior(MarshalingType.Agile)]` 및 `ThreadingModel.Both` / `MTA`로 정의되어 있다. 즉, XAML `Window`나 `DispatcherQueue` 없이도 백그라운드 MTA 스레드에서 안전하게 생성·제어·곡 전환이 가능하다.

### 1.2 비디오 파이프라인 제거에 따른 리소스 절감

Boombox는 오디오 전용 클라이언트로서 XAML 트리에 `MediaPlayerElement`를 배치하지 않으며, 비디오 트랙이 포함된 스트림(`video/*`)을 애초에 요청하지 않는다(`adaptiveFormats` 중 `audio/*` 전용 `itag`만 선택).

비디오 파이프라인을 완전히 배제함으로써 다음 OS 리소스가 전혀 할당되지 않는다:

1. **Direct3D 11 / DXGI 비디오 스왑체인 미생성**: `MediaPlayerElement`나 `MediaPlayer.GetSurface()`를 사용하지 않으므로 `ID3D11Device` 비디오 디코딩 컨텍스트, `SwapChainPanel`, DWM MPO(Multi-Plane Overlay) 서페이스가 할당되지 않는다.
2. **GPU/DXVA 하드웨어 디코더 세션 미점유**: GPU 메모리(VRAM) 사용량이 오디오 재생 중 **0 MB**에 가깝게 유지되며, 노트북 환경에서 dGPU(외장 GPU) 웨이크업을 유발하지 않는다.
3. **오디오 전용 스트림 카테고리 최적화**:
   - `mediaPlayer.AudioCategory = MediaPlayerAudioCategory.Media;` — 게임 오디오(`GameMedia`) 대비 우선권을 확보하고 Windows 오디오 정책(절전/포커스/덕킹)에 정상 참여한다.
   - `mediaPlayer.AudioDeviceType = MediaPlayerAudioDeviceType.Media;` — 통신용(Communications) 장치가 아닌 미디어 출력 파이프라인으로 라우팅한다.
   - `mediaPlayer.RealTimePlayback = false;` — 초저지연 VoIP 버퍼링 대신 전력 효율적인 오디오 오프로드/버퍼링(배터리 절약)을 허용한다.
   - `mediaPlayer.AudioStateMonitor.SoundLevelChanged` — Windows 시스템 알람·통화 등으로 인한 시스템 덕킹(`SoundLevel.Low`) 또는 음소거(`SoundLevel.Muted`) 상태를 감지해 필요 시 일시정지/복구 정책을 적용한다.

### 1.3 전체 오디오 서브시스템 컴포넌트 다이어그램

```mermaid
flowchart TD
    subgraph UILayer["UI 계층 - STA UI Thread (2단계 트레이 절전 시 언로드 가능)"]
        PlayerBar["PlayerBarViewModel / NowPlaying UI"]
        Taskbar["TaskbarThumbnailBridge (ITaskbarList3 / Subclass WndProc)"]
    end

    subgraph EngineLayer["백그라운드 오디오 엔진 - MTA / UI 무의존 싱글톤"]
        Engine["AudioPlaybackEngine (상태 머신 / 스냅샷 발행)"]
        QueueCtrl["DeferredPlaybackQueueController (MediaPlaybackList + MediaBinder)"]
        VolNorm["VolumeNormalizationPolicy (loudnessDb 감쇠 계산)"]
        DeviceMgr["AudioOutputDeviceManager (DeviceWatcher + DefaultChanged)"]
        SmtcBridge["SmtcIntegrationBridge (MediaPlayer.CommandManager + SMTC)"]
        Notifier["BackgroundTrackNotifier (AppNotificationManager)"]
    end

    subgraph StreamLayer["3계층 스트림 해결 및 커스텀 스트림 브릿지"]
        TierResolver["ThreeTierStreamResolver"]
        OfflineTier["Tier 1: Offline Store (LocalAppData/offline)"]
        CacheTier["Tier 2: Smart LRU Cache (LocalAppData/cache + SQLite)"]
        RemoteTier["Tier 3: CachingRandomAccessStream (IRandomAccessStream)"]
        InnerTube["IStreamResolver (Pure C# InnerTube + URL 403 갱신)"]
    end

    subgraph OSLayer["Windows 11 네이티브 미디어 런타임"]
        MP["Windows.Media.Playback.MediaPlayer"]
        MF["Windows Media Foundation (MP4/AAC Inbox, WebM/Opus Ext)"]
        WASAPI["WASAPI Audio Render Endpoint"]
        WinShell["Windows 11 Shell (SMTC / Quick Settings / Action Center)"]
    end

    PlayerBar -. "Weak 구독 / 복원 시 스냅샷 동기화" .-> Engine
    Taskbar -. "HWND 활성 시에만 동기화" .-> Engine

    Engine --> QueueCtrl
    Engine --> VolNorm
    Engine --> DeviceMgr
    Engine --> SmtcBridge
    Engine --> Notifier

    QueueCtrl --> TierResolver
    TierResolver --> OfflineTier
    TierResolver --> CacheTier
    TierResolver --> RemoteTier
    RemoteTier --> InnerTube
    RemoteTier --> CacheTier

    QueueCtrl --> MP
    VolNorm --> MP
    DeviceMgr --> MP
    SmtcBridge --> MP
    MP --> MF
    MF --> WASAPI
    SmtcBridge --> WinShell
    Notifier --> WinShell
```

---

## 2. 커스텀 스트림 브릿지 (`CachingRandomAccessStream`) 설계

### 2.1 `MediaSource.CreateFromStream` 채택 및 대안 기술 비교

YouTube Music의 원격 스트림 URL(`*.googlevideo.com/videoplayback?...`)은 다음 제약을 가진다:
- 발급 후 **약 6시간** 뒤 만료(HTTP `403 Forbidden` / `410 Gone`).
- 특정 `User-Agent`, 쿠키/PO 토큰 연계 파라미터 및 적절한 HTTP `Range` 청크 요청 패턴이 필요(무제한 단일 GET 요청 시 YouTube CDN 대역폭 스로틀링 유발 가능).
- 재생과 동시에 디스크 LRU 스마트 캐시에 기록해야 하며, 사용자가 이미 들은 구간을 되감거나 재재생할 때 네트워크를 재사용하지 않아야 한다.

| 방식 | 6시간 URL 투명 갱신 | 재생 동시 캐시 기록 | 커스텀 HTTP 헤더/Range 제어 | 방화벽/보안/포트 이슈 | 구현 복잡도 | Boombox 채택 여부 |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| **`MediaSource.CreateFromStream(IRandomAccessStream, contentType)`** | **가능** (내부 `IStreamResolver` 재발급) | **완벽** (Write-Through 청크 캐시) | **완벽** (`SocketsHttpHandler` 직접 제어) | **없음** (인프로세스 COM/WinRT) | 중간 | **1순위 주력 채택** |
| **`MediaSource.CreateFromUri(Uri)`** | 불가 (만료 시 `MediaFailed` 후 처음부터 재연결) | 불가 (OS 내부 비공개 캐시) | 제한적 (커스텀 헤더 불가, OS WinINet/MF 스택 고정) | 없음 | 매우 낮음 | 비채택 |
| **`AdaptiveMediaSource` (DASH/HLS)** | 매니페스트 갱신 필요 (YouTube는 표준 MPD 대신 `adaptiveFormats` JSON 제공) | 불가 (세그먼트 캐시 가로채기 난이도 높음) | `Windows.Web.Http.HttpClient` 경유 가능 | 없음 | 높음 | 비채택 (오디오 단일 비트레이트에 과설계) |
| **`MediaStreamSource`** | 가능 | 가능 | 가능 | 없음 | **매우 높음** (MP4/WebM 디먹서 직접 구현 필요) | 비상 폴백 후보 (fMP4 Seek 장애 시에만 검토) |
| **로컬 Loopback HTTP 프록시 (`127.0.0.1`)** | 가능 | 가능 | 가능 | **주의** (로컬 포트 점유, 백신/기업 방화벽 간섭, MSIX Loopback 격리 고려) | 중간 | 비채택 (최후 보류 대안) |

> [!TIP]
> **로컬 오프라인 파일(Tier 1) 및 완전 캐시 히트(Tier 2 완료 파일)의 예외 최적화**: 이미 로컬 디스크에 100% 저장된 파일은 `CachingRandomAccessStream`을 거칠 필요 없이 `StorageFile.GetFileFromPathAsync(path)` → `MediaSource.CreateFromStorageFile(file)` (또는 `MediaBindingEventArgs.SetStorageFile(file)`)로 OS에 직접 전달한다. 이 경로는 Media Foundation이 Win32 파일 핸들을 네이티브로 읽어 관리 힙(Managed Heap) 복사와 CsWinRT 마샬링 오버헤드를 **완전히 제거**한다.

### 2.2 C#/CsWinRT에서 `IRandomAccessStream` 구현 상세

#### 2.2.1 왜 `.AsRandomAccessStream()`을 사용하면 안 되는가?

.NET의 `System.IO.Stream`을 `stream.AsRandomAccessStream()` 확장 메서드로 감싸 `MediaSource.CreateFromStream`에 전달하면, Media Foundation의 `MFCreateMFByteStreamOnStreamEx` 및 컨테이너 파서가 내부적으로 **`CloneStream()`**을 호출하는 순간 **`NotSupportedException`**이 발생한다(`.NET`의 `NetFxToWinRTStreamAdapter`는 `CloneStream`을 지원하지 않음).  
따라서 Boombox는 `Windows.Storage.Streams.IRandomAccessStream`을 **직접 C#으로 구현**한다.

#### 2.2.2 NativeAOT / CsWinRT 2.1+ 필수 규약

1. **`partial class` + `[GeneratedWinRTExposedType]` (Phase 5 NativeAOT 기본 배포 규약)**:
   - NativeAOT 및 IL 트리밍 환경에서는 런타임 리플렉션 기반 COM Callable Wrapper(CCW) vtable 생성이 동작하지 않는다.
   - `IRandomAccessStream`과 `IInputStream` 구현 클래스에 반드시 `partial` 키워드와 `[WinRT.GeneratedWinRTExposedType]` 어트리뷰트를 선언해 CsWinRT 소스 생성기가 컴파일 타임에 정적 vtable 및 마샬링 코드를 생성하도록 보장한다.
   - 또한 Phase 5에서 Release 기본 배포를 NativeAOT로 확정하면서 앱 프로젝트에 `CsWinRTAotWarningLevel=2`와 트리밍/AOT 분석기를 상시 활성화했다. CsWinRT가 `Windows.Foundation.IClosable`로 투영하는 `IDisposable` 구현 클래스 역시 `partial`로 선언해야 `CsWinRT1028` 경고 없이 정적 vtable이 생성된다.
2. **정확한 WinRT 프로젝션 시그니처 준수**:
   - `Position`은 **읽기 전용(`ulong Position { get; }`)**이다. 위치 이동은 오직 `void Seek(ulong position)`으로 수행한다.
   - `Seek(ulong position)`은 공식 문서 규약상 범위 초과 시 즉시 예외를 던지지 않고 커서만 갱신하며, 실제 `ReadAsync` 호출 시 `position >= Size`이면 0바이트(`buffer.Length = 0`)를 반환한다.
   - WinRT `IClosable.Close()`는 C# CsWinRT에서 `IDisposable.Dispose()`로 프로젝션되므로 `Dispose()`만 구현한다.
   - `ReadAsync(IBuffer buffer, uint count, InputStreamOptions options)`는 `System.Runtime.InteropServices.WindowsRuntime.AsyncInfo.Run<IBuffer, uint>(...)`로 반환한다.
   - **치명적 주의사항 (`IBuffer.Length`)**: `WindowsRuntimeBufferExtensions.CopyTo(byte[], int, IBuffer, uint, int)`는 대상 `IBuffer`의 `Length` 속성을 **자동으로 갱신하지 않는다**(Microsoft 공식 문서 명시). 복사 직후 반드시 `buffer.Length = (uint)bytesRead;`를 명시적으로 설정해야 하며, 그렇지 않으면 Media Foundation이 EOF(0바이트)로 오인하고 재생을 즉시 중단한다.

#### 2.2.3 공유 백엔드(`CachingStreamBacking`)와 독립 커서(`CloneStream` / `GetInputStreamAt`) 분리

Media Foundation의 `IMFByteStream` 어댑터는 컨테이너 헤더 파싱, 인덱스 탐색, 백그라운드 프리버퍼링을 위해 **다수의 MF Work Queue 스레드**에서 동시에 `CloneStream()`과 `GetInputStreamAt(ulong position)`을 호출한다.

따라서 **공유 데이터 계층**과 **스트림 뷰(커서) 계층**을 엄격히 분리한다:

- **`CachingStreamBacking` (공유 백엔드, 참조 카운팅)**:
  - 특정 `(videoId, itag)`의 전체 `contentLength`, 고정 크기 청크(예: `256 KiB`), 다운로드 완료 비트맵(`BitArray` 또는 `byte[]`), `ConcurrentDictionary<int, Task<byte[]>>` (동일 청크 중복 HTTP 요청 방지를 위한 Single-Flight), 디스크 스파스 임시 파일(`SafeFileHandle` + `RandomAccess.ReadAsync`/`WriteAsync` — 오프셋 기반 락-프리 OS 파일 I/O)을 소유한다.
  - `AddRef()` / `Release()`를 `Interlocked.Increment`/`Decrement`로 관리하여, 원본 `CachingRandomAccessStream`이 Dispose되더라도 Media Foundation이 `CloneStream()`으로 복제한 인스턴스가 살아 있는 동안 백엔드 파일 핸들이 닫히지 않도록 보장한다.
- **`CachingRandomAccessStream` (경량 뷰, `IRandomAccessStream`)**:
  - `long _position` (개별 커서)와 `_backing` 참조만 보유한다.
  - `CloneStream()`은 **`_position = 0`인 새 `CachingRandomAccessStream(_backing)`**을 반환하며 `_backing.AddRef()`를 호출한다. (공식 `IRandomAccessStream.CloneStream` 규약: 초기 위치는 반드시 `0`, 위치와 수명은 원본과 완전히 독립적.)
  - `GetInputStreamAt(ulong position)`은 `position`을 시작 오프셋으로 가지는 경량 `OffsetInputStream` (`IInputStream`, `[GeneratedWinRTExposedType]`)을 반환한다.
- **`InputStreamOptions.Partial` 처리**:
  - Media Foundation이 `count = 262144` (256 KiB) 등을 요청하면서 `InputStreamOptions.Partial` 플래그를 전달한 경우, 첫 번째 청크가 캐시/네트워크에서 도착하는 즉시 가용 바이트를 반환해도 되므로 초기 재생 시작 지연(Time-To-First-Audio)을 단축할 수 있다. 반대로 `InputStreamOptions.None`인 경우 요청된 `count` 또는 EOF에 도달할 때까지 청크를 연속 조립해 채운다.

#### 2.2.4 Media Foundation의 읽기 패턴과 청크 정렬·프리워밍 전략

Media Foundation이 `IRandomAccessStream`을 열 때 발생하는 실제 I/O 패턴은 컨테이너에 따라 매우 특징적이다:

1. **초기 프로빙(Header Probe)**: 오프셋 `0`에서 4 KiB ~ 64 KiB를 읽어 `ftyp`+`moov` (MP4) 또는 `EBML`+`Segment`+`SeekHead`+`Tracks` (WebM)를 판별한다.
2. **인덱스 탐색(Index / Tail Probe)**:
   - MP4(`itag 141`/`140`): `moov` 직후의 `sidx` 박스(`indexRange`)를 읽거나, 구형/비표준 MP4의 경우 파일 말단(`Size - 64 KiB ~ Size`)으로 점프해 `moov` 유무를 검사한다.
   - WebM(`itag 774`/`251`): `SeekHead`가 가리키는 파일 말단의 `Cues` 박스(`indexRange`)로 즉시 `Seek` 후 읽는다.
3. **순차 스트리밍 읽기**: 인덱스 확보 후 오디오 페이로드(`moof`/`mdat` 또는 `Cluster`)를 16 KiB ~ 64 KiB 단위로 순차 읽기한다.

**Boombox 최적화 규칙**:
- **헤더 + 인덱스 사전 프리워밍 (Pre-warm)**: `IStreamResolver`가 반환하는 YouTube `adaptiveFormats` 메타데이터의 `initRange`와 `indexRange`를 확인하여, 스트림 생성 직후(또는 프리페치 시점) 해당 청크들을 선제적으로 확보한다.
  - MP4(`itag 141`/`140`)는 대부분 `initRange` (`0..740`)와 `indexRange` (`741..1200`)가 연속되어 있어 **단 1회의 첫 256 KiB Range 요청(`bytes=0-262143`)**만으로 초기화 세그먼트 + `sidx` + 앞부분 수 초의 오디오 데이터까지 한 번에 캐싱된다!
  - WebM(`itag 774`/`251`)은 `indexRange` (`Cues`)가 파일 말단에 위치하는 경우가 있으므로, `0..262143` 요청과 동시에 말단 `indexRange` 포함 청크를 병렬 1회 요청하면 `MediaOpened` 및 즉시 Seek 준비 시간이 수백 ms 단축된다.
- **256 KiB ~ 512 KiB 청크 정렬 및 YouTube 스로틀링 회피**:
  - Media Foundation의 소형 읽기(4 KiB ~ 32 KiB)를 그대로 HTTP Range로 전달하면 매번 HTTP 왕복 지연이 발생한다.
  - 반대로 전체 파일을 단일 `Range` 없는 GET으로 열면 YouTube CDN의 대역폭 스로틀링 대상이 되거나 Seek 시 커넥션을 끊고 재연결해야 한다.
  - 따라서 모든 네트워크 페치는 **`ChunkSize = 262_144` (256 KiB) 또는 `524_288` (512 KiB) 경계에 정렬**해 `Range: bytes={start}-{end}`로 요청하고, 백그라운드에서 **현재 재생 청크 + 2개 청크(Read-Ahead)**를 비동기 선행 다운로드한다. (YouTube 모바일/웹 클라이언트가 사용하는 `range=` 쿼리 또는 HTTP `Range` 헤더 정책은 `IStreamResolver` 계층의 전송 어댑터에서 격리 관리한다.)

### 2.3 3계층 스트림 해결 및 6시간 만료·403 투명 갱신

```mermaid
sequenceDiagram
    participant Q as "MediaPlaybackList / MediaBinder"
    participant R as "ThreeTierStreamResolver"
    participant DB as "SQLite Metadata & Cache Index"
    participant FS as "LocalAppData FileSystem"
    participant CS as "CachingRandomAccessStream"
    participant YT as "IStreamResolver (InnerTube)"
    participant CDN as "YouTube CDN (googlevideo)"

    Q->>R: ResolveStreamAsync(videoId, qualityPolicy, ct)
    R->>DB: 1. Offline 저장 여부 조회
    alt Tier 1: 오프라인 파일 존재 및 무결성 확인
        DB-->>R: offline/{videoId}.{ext}
        R-->>Q: SetStorageFile(StorageFile) - 네트워크 0
    else Tier 2: 스마트 LRU 캐시 완전 히트
        R->>DB: 2. cache_entries 조회 (complete = 1)
        DB-->>R: cache/streams/{videoId}_{itag}.bin
        R->>DB: last_accessed_utc 갱신 (LRU Touch)
        R-->>Q: SetStorageFile(StorageFile) - 네트워크 0
    else Tier 3: 미스 또는 부분 캐시 (Partial Hit)
        R->>YT: ResolveAsync(videoId, preferredItags, forceRefresh: false)
        YT-->>R: ResolvedStreamInfo (Url, Itag, MimeType, ContentLength, ExpiresAt, InitRange, IndexRange, LoudnessDb)
        R->>CS: Create(ResolvedStreamInfo, partialCacheFile)
        CS->>CDN: HTTP Range bytes=0-262143 (Pre-warm)
        CDN-->>CS: 206 Partial Content
        CS->>FS: 비동기 Write-Through 기록 (.part)
        R-->>Q: SetStream(CS, mimeType)
    end

    Note over CS,CDN: 재생 도중 6시간 경과 또는 IP 변동으로 HTTP 403/410 발생
    CS->>CDN: HTTP Range bytes=1572864-1835007
    CDN-->>CS: 403 Forbidden (URL 만료)
    CS->>CS: _refreshGate.WaitAsync() (Single-Flight 락)
    CS->>YT: ResolveAsync(videoId, exactItag, forceRefresh: true)
    YT-->>CS: 새 Url (동일 Itag & ContentLength 검증)
    CS->>CDN: 새 Url로 동일 Range bytes=1572864-1835007 재요청
    CDN-->>CS: 206 Partial Content (재생 끊김 없이 투명 복구)

    Note over CS,DB: 모든 청크 다운로드 완료 시
    CS->>FS: 원자적 Rename (.part -> .bin)
    CS->>DB: cache_entries 커밋 & 용량 상한 초과 시 LRU Eviction 실행
```

#### URL 만료·403 투명 갱신 시 불변 조건(Invariant) 검증

동일한 `videoId`라도 재해석 시점에 YouTube가 다른 `itag` 또는 미세하게 다른 `contentLength`를 반환하면 기존 오프셋 바이트와 이어 붙일 때 컨테이너 파손(디코딩 오류)이 발생한다.

1. **사전 예방 갱신**: `ResolvedStreamInfo.ExpiresAtUtc - DateTimeOffset.UtcNow < TimeSpan.FromMinutes(10)`이면 HTTP 403을 기다리지 않고 다음 청크 요청 전에 백그라운드로 새 URL을 선행 갱신한다.
2. **동일 스트림 불변성 검증**: 갱신된 `ResolvedStreamInfo`의 `Itag == _current.Itag` 및 `ContentLength == _current.ContentLength`가 모두 일치할 때만 투명 URL 교체를 수행한다.
3. **불일치 시 안전한 상위 폴백**: 만약 `itag`나 `contentLength`가 변경되었다면(예: YouTube가 해당 포맷을 일시 철회), `CachingStreamBacking`은 특정 예외(`StreamTopologyChangedException`)를 엔진에 통지하고, `AudioPlaybackEngine`이 현재 `PlaybackSession.Position`을 저장한 뒤 해당 항목의 `MediaSource`를 새 포맷으로 재오픈하고 저장된 위치로 자동 Seek한다.

---

## 3. Windows 11 22H2+ 코덱 및 컨테이너 전략

### 3.1 YouTube Music Premium 오디오 포맷 매트릭스 (2025–2026 기준)

> [!WARNING]
> **역공학 영역 격리 주의**: 아래 `itag` 번호, MIME 문자열, `initRange`/`indexRange`, 그리고 YouTube의 점진적 **SABR(Server-Side Adaptive Bitrate)** 전송 전환 여부는 Google이 사전 예고 없이 변경할 수 있는 영역이다. Boombox는 모든 포맷 선택 규칙과 프로토콜 세부사항을 `IStreamResolver` 및 `AudioFormatPolicy` 뒤에 격리하여, 재생 엔진(`AudioPlaybackEngine` / `CachingRandomAccessStream`)이 특정 `itag` 번호에 하드코딩 의존하지 않도록 설계한다.

| `itag` | 컨테이너 | 코덱 | 비트레이트 / 샘플레이트 | 구독 요구 | Windows 11 22H2+ Media Foundation 지원 | 비고 |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| **`141`** | MP4/M4A (`audio/mp4`) | AAC-LC (`mp4a.40.2`) | **256 kbps CBR/ABR · 44.1 kHz** | **Premium 전용** | **100% Inbox (OS 기본 내장)** | 최고 호환성·안정적 갭리스·즉시 Seek |
| **`774`** | WebM (`audio/webm`) | Opus (`opus`) | **~256 kbps VBR · 48 kHz** | **Premium 전용** | 조건부 (Matroska 소스 + Opus 디코더 필요) | 최신 YTM 고음질 포맷, 투명 음질 |
| **`251`** | WebM (`audio/webm`) | Opus (`opus`) | ~128–160 kbps VBR · 48 kHz | 무료/Premium | 조건부 (Opus 디코더 필요) | 일반 음질 표준 포맷 |
| **`140`** | MP4/M4A (`audio/mp4`) | AAC-LC (`mp4a.40.2`) | 128 kbps · 44.1 kHz | 무료/Premium | **100% Inbox (OS 기본 내장)** | 보편적 안전 폴백 포맷 |
| **`250` / `249`** | WebM (`audio/webm`) | Opus (`opus`) | ~70 kbps / ~50 kbps VBR | 무료/Premium | 조건부 (Opus 디코더 필요) | 데이터 절약(저음질) 모드 |
| **`139`** | MP4/M4A (`audio/mp4`) | HE-AAC v1 (`mp4a.40.5`) | ~48 kbps | 무료/Premium | **100% Inbox (OS 기본 내장)** | 저음질 AAC 폴백 |

### 3.2 `itag 141` (AAC 256kbps) vs `itag 774`/`251` (WebM Opus) 비교 및 선택 정책

1. **MP4/AAC (`itag 141` / `140`)의 강점**:
   - Windows 11 22H2+ 모든 에디션(Home, Pro, Enterprise, LTSC, ARM64)에 `MPEG-4 Media Source`와 `AAC Decoder MFT`가 **Inbox 기본 내장**되어 있어 외부 Store 확장 패키지 설치 여부에 전혀 영향받지 않는다.
   - Microsoft 공식 `MediaPlaybackList` 문서는 **MP3와 AAC의 딜레이/패딩 메타데이터 기반 갭리스 보정(및 메타데이터 부재 시 휴리스틱 보정)**을 명시적으로 보증한다.
   - 로컬 오프라인 저장(`.m4a`) 시 Windows 파일 탐색기/시스템 호환성과 메타데이터 처리가 가장 깔끔하다.
2. **WebM/Opus (`itag 774` / `251`)의 강점과 주의점**:
   - 동일 비트레이트에서 심리음향 효율이 우수하며, 48 kHz 네이티브 샘플레이트가 Windows 11 기본 WASAPI 공유 모드(48 kHz)와 일치해 OS 리샘플링을 최소화한다.
   - **주의점 1 (Web Media Extensions 의존성)**: Windows 11 소비자 에디션에는 대개 `Microsoft.WebMediaExtensions` (또는 OS 통합 Matroska/Opus 구성 요소)가 사전 탑재되지만, 사용자가 Store 확장을 삭제했거나 Windows 11 LTSC/N 에디션/커스텀 이미지 환경에서는 WebM/Opus 디코더가 누락되어 `MF_E_TOPO_CODEC_NOT_FOUND` (`0xC00D5212`) 또는 `MF_E_UNSUPPORTED_BYTESTREAM` (`0xC00D36C4`) 오류가 발생할 수 있다.
   - **주의점 2 (MIME 문자열 전달)**: Media Foundation에서 `MediaSource.CreateFromStream(stream, contentType)` 호출 시 WebM 컨테이너의 경우 일부 시스템 구성에서 `"audio/webm"`보다 `"video/webm"`으로 Byte Stream Handler가 등록되어 있을 수 있으므로, MIME 문자열 전달 및 프로브 검증이 중요하다.
   - **주의점 3 (트랙별 제공 여부)**: 모든 YouTube Music 트랙에 `itag 774`가 항상 제공되지는 않으며, 구형/특정 카탈로그 음원은 `itag 141`만 제공되거나 `itag 251`+`140`만 제공될 수 있다.

### 3.3 런타임 코덱 가용성 탐지 (`CodecQuery`) 및 2단계 안전 폴백

앱 최초 초기화 시 백그라운드에서 **`Windows.Media.Core.CodecQuery`**를 1회 실행해 시스템의 실제 Opus 디코더 가용성을 캐싱한다.

- **1차 정적 탐지**: `CodecQuery.FindAllAsync(CodecKind.Audio, CodecCategory.Decoder, CodecSubtypes.AudioFormatOpus)` 반환 컬렉션이 1개 이상인지 확인한다.
- **2차 실제 컨테이너 스모크 프로브 (선택적 보강)**: `CodecQuery`는 MFT 디코더 존재만 확인하며 Matroska/WebM Byte Stream Handler 등록 여부는 별개일 수 있다. 앱 패키지 내부에 포함된 ~1 KB 무음 WebM/Opus 샘플을 `MediaSource.CreateFromStream(sampleStream, "audio/webm")` → `await source.OpenAsync()`로 1회 검증(실패 시 `"video/webm"` 재확인)하면 **거짓 양성(False Positive)을 100% 차단**할 수 있다.

#### 음질 설정별 우선순위 폴백 체인

| 사용자 음질 설정 | 기본 권장 (`Opus 우선`, Windows 11 실측 기본값) | 폴백 / 설정 선택 (`AAC 우선` / Opus 미지원 시) |
| :--- | :--- | :--- |
| **최고음질 (Premium 256kbps)** | **`774` → `141` → `251` → `140`** | `141` → `774`(가능 시) → `140` → `251`(가능 시) |
| **보통음질 (~128kbps)** | **`251` → `140`** | `140` → `251`(가능 시) |
| **데이터 절약 (~50–70kbps)** | **`250` → `249` → `139`** | `139` → `250`(가능 시) → `249`(가능 시) |

> [!NOTE]
> **Windows 11 실측 검증 반영 (Phase 1)**:
> - YouTube의 `itag 141`/`140`은 `ftypdash` 분할 MP4(`moov` 내 `stco`/`stsz`가 비어 있음)로 전달되어 Windows Media Foundation 기본 `audio/mp4` 바이트 스트림 소스가 `MediaOpened` 직후 0 ms 만에 `MediaEnded`(즉시 EOF)로 종료되는 현상이 확인되었다.
> - 반면 **WebM Opus (`itag 774` 256kbps 48kHz / `itag 251` 128kbps)**는 `CachingRandomAccessStream` + `MediaSource.CreateFromStream`으로 Time-to-First-Audio ~125 ms, `CanSeek == true`, 리샘플링 없는 48 kHz 재생이 검증되었다.
> - 따라서 기본 정책은 **`CodecPreference.OpusFirst`**로 운영하며, `audio/mp4`에서 1.5초 미만 즉시 EOF가 감지되면 자동으로 `OpusFirst`로 재시도하거나(Opus 지원 시), Opus 미설치 PC에서는 직접 URI 재시도 후 `Web Media Extensions` 설치 안내 오류를 표출한다. 반대로 WebM/Opus가 `SourceNotSupported`를 반환하면 세션 내 `IsOpusSupported = false`로 전환해 AAC로 폴백한다.

> [!IMPORTANT]
> **"선호 스트리밍 코덱" 설정 제거 (2026-12-04)**:
> - 설정 화면에 있던 `Opus 우선 / AAC 우선` 선택을 없앴다. 2026-12-04 QA에서 `AAC 우선`을 골라도 모든 음질에서 Opus(`774`/`251`/`250`)로 재생되는 것이 확인됐고, 원인은 위의 즉시 EOF다. 네트워크 스트림에서도, 파일을 끝까지 받은 뒤에도 같은 증상이었다. 결국 `AAC 우선`은 곡마다 AAC 파일(5–7 MB)을 헛받은 뒤 Opus로 다시 받을 뿐이었다.
> - 현재 동작: 앱은 시작할 때 저장된 값과 상관없이 항상 `CodecPreference.OpusFirst`로 재생한다(`App.xaml.cs`). `AppSettings.CodecPreference` 필드는 예전 `settings.json` 호환을 위해 남겨 두었다. Opus 디코더가 없는 PC에서는 `AudioFormatPriority`가 여전히 AAC(`141`/`140`/`139`)를 고르고, 위 폴백 규칙이 그대로 적용된다.
> - 다시 AAC 재생을 지원하려면 fMP4(`moof`/`mdat`) 조각을 직접 풀어 `MediaStreamSource`에 샘플로 넘기는 MP4 디먹서가 필요하다. 그때 이 설정을 되살린다.

### 3.4 MP4 `moov`/`sidx` 및 WebM `Cues` 기반 즉시 탐색 (Instant Seek)

YouTube의 `adaptiveFormats` 오디오 스트림은 일반 진행형(Progressive) 파일이 아니라 **DASH 세그먼트형 단일 파일**로 제공된다.

1. **Fragmented MP4 (`itag 141` / `140`) 구조**:
   - `[ftyp + moov (mvex)]` (`initRange`, 보통 `0 ~ 740 bytes`)
   - `[sidx (Segment Index)]` (`indexRange`, 보통 `741 ~ 1,200 bytes` — 각 `moof+mdat` 서브세그먼트의 시간 길이와 바이트 크기 테이블 포함)
   - `[moof + mdat] × N` (오디오 프래그먼트 연속체)
   - Media Foundation의 `MPEG-4 Media Source`는 `IRandomAccessStream`이 랜덤 시크를 지원하고 앞단 `ftyp`+`moov`+`sidx`를 읽을 수 있으면, `sidx` 테이블을 파싱해 전체 파일 다운로드 없이도 `PlaybackSession.CanSeek == true` 상태로 임의 시간 위치로 즉시 바이트 오프셋을 계산해 점프한다.
   - 만약 특정 비표준 MP4에서 `moov`가 파일 말단에 배치된 경우에도, `CachingRandomAccessStream.Seek()`가 말단 청크를 HTTP Range로 즉시 서빙하므로 탐색이 정상 동작한다.
2. **WebM (`itag 774` / `251`) 구조**:
   - `[EBML + Segment + SeekHead + Info + Tracks]` (`initRange`, 파일 선두 수백 바이트)
   - `[Cluster × N]` (Opus 패킷 블록)
   - `[Cues]` (`indexRange`, 타임코드 ↔ Cluster 바이트 오프셋 인덱스 — 주로 파일 말단에 배치)
   - `CachingRandomAccessStream`이 스트림 초기화 시 선두 청크(`0..262143`)와 함께 `indexRange`(`Cues`)가 포함된 말단 청크를 미리 프리워밍해 두면, Media Foundation Matroska 파서가 `SeekHead` → `Cues`를 읽을 때 추가 네트워크 RTT 없이 **즉시 탐색 테이블을 완성**한다.

---

## 4. 갭리스 재생 및 지연 스트림 해석 (`MediaPlaybackList` + `MediaBinder`)

### 4.1 왜 대기열 전체를 미리 해석하면 안 되는가?

사용자가 200곡짜리 재생목록이나 무한 라디오를 재생할 때 모든 곡의 `MediaSource`를 미리 생성하면 다음 문제가 발생한다:
- 200회의 불필요한 InnerTube `/youtubei/v1/player` API 호출 → Google Rate Limit(HTTP 429) 및 봇 탐지 유발.
- 스트림 URL은 6시간 후 만료되므로 장시간 대기열 뒷곡의 URL이 재생 전 이미 만료됨.
- 열린 `MediaSource`·소켓·파일 핸들·네이티브 MF 파이프라인 객체가 대량 누적되어 메모리 급증.

### 4.2 `MediaBinder` + `MediaPlaybackList` 지연 바인딩 및 갭리스 프리페치 패턴

Windows Media Foundation의 **`MediaPlaybackList`**는 목록 내 연속된 `MediaPlaybackItem`들을 OS 오디오 파이프라인 내부에서 **네이티브 갭리스(Gapless)**로 연결 재생한다. 여기에 **`MediaBinder`**를 결합하면 다음 곡이 실제로 필요해지는 순간(현재 곡 종료 직전)에만 스트림 해석과 프리페치를 수행할 수 있다.

#### 핵심 설정값
- **`playbackList.MaxPrefetchTime = TimeSpan.FromSeconds(15);`**  
  현재 트랙 종료 **약 15초 전**에 Windows가 다음 `MediaPlaybackItem`의 `MediaBinder.Binding` 이벤트를 자동 호출한다. 15초는 InnerTube `player` 호출(~300ms) + 첫 256 KiB 프리워밍(~200ms) + MF 디코더 파이프라인 프리롤을 여유롭게 끝내면서도, 사용자가 곡을 초반에 스킵할 때 불필요한 대역폭 낭비를 막는 최적 균형점이다.
- **`playbackList.MaxPlayedItemsToKeepOpen = 1;`**  
  재생이 끝난 직전 1곡만 열린 상태로 유지(사용자가 "이전 곡"을 바로 눌렀을 때 즉시 재생)하고, 그보다 이전 곡은 Windows가 자동으로 닫아 메모리를 회수한다. (초절전 메모리 우선 설정 시 `0`으로 조정 가능.)
- **`item.AutoLoadedDisplayProperties = AutoLoadedDisplayPropertyKind.None;`**  
  Media Foundation이 원격 스트림 내부 ID3/MP4 메타데이터 태그를 불필요하게 스캔하지 못하도록 차단하고, 앱이 이미 보유한 InnerTube 메타데이터를 `GetDisplayProperties()` / `ApplyDisplayProperties()`로 직접 주입한다.

```mermaid
sequenceDiagram
    participant Engine as "AudioPlaybackEngine"
    participant List as "MediaPlaybackList"
    participant Binder as "MediaBinder (Track N+1)"
    participant Resolver as "ThreeTierStreamResolver"
    participant MP as "MediaPlayer / MF"

    Engine->>List: Queue 100곡 추가 (경량 MediaBinder + DisplayProperties만 설정)
    Engine->>MP: Source = playbackList; Play()
    List->>MP: Track N 재생 중 (0:00 ~ 3:15)

    Note over List,Binder: 종료 15초 전 (MaxPrefetchTime = 15s 도달)
    List->>Binder: Binding 이벤트 발생 (args)
    Binder->>Binder: deferral = args.GetDeferral()
    Binder->>Binder: args.Canceled 구독 -> cts.Cancel() 연결
    Binder->>Resolver: ResolveStreamAsync(trackId, cts.Token)
    Resolver-->>Binder: StorageFile 또는 CachingRandomAccessStream + Pre-warm 완료
    Binder->>Binder: args.SetStorageFile(...) 또는 args.SetStream(stream, mime)
    Binder->>Binder: deferral.Complete()
    List->>MP: Track N+1 디코더 사전 오픈 & 오디오 파이프라인 프리롤

    Note over MP: Track N 마지막 샘플 직후 0ms 공백으로 Track N+1 출력 (Gapless)
    List->>Engine: CurrentItemChanged(OldItem: N, NewItem: N+1)
    Engine->>MP: Track N+1 loudnessDb 기반 Volume 갱신
    Engine->>Engine: 윈도우 밖 과거 아이템 Source.Reset() & 스트림 Dispose
    Engine->>Engine: 백그라운드 상태 시 토스트 알림 발송
```

### 4.3 `MediaPlaybackItem` / `MediaSource` 수명 관리 및 메모리 누수 방지

WinUI 3 / UWP 미디어 앱에서 가장 흔한 네이티브 메모리 누수 원인은 `MediaPlaybackList`에 쌓인 오래된 `MediaPlaybackItem`과 `MediaBinder` 이벤트 핸들러의 순환 참조이다.

1. **슬라이딩 윈도우 기반 명시적 `Reset()`**:
   - `CurrentItemChanged`가 발생할 때마다 현재 인덱스 $i$를 기준으로 $[i - 1,\; i + 2]$ 범위를 벗어난 항목 중 `item.Source.State != MediaSourceState.Initial`인 항목을 찾아 **`item.Source.Reset()`**을 호출한다.
   - `MediaSource.Reset()`은 내부의 열려 있던 `IMFMediaSource`와 바인딩된 `CachingRandomAccessStream`을 닫고 `MediaBinder`를 초기 상태로 되돌린다. 이후 사용자가 목록에서 그 곡으로 다시 이동하면 `Binding` 이벤트가 정상적으로 재발생한다.
2. **`MediaBinder.Binding` 취소(`args.Canceled`) 완벽 대응**:
   - 프리페치가 시작된 직후 사용자가 빠르게 다른 곡으로 건너뛰거나 대기열을 비우면 Windows가 `MediaBindingEventArgs.Canceled`를 발생시킨다.
   - 반드시 `args.Canceled` 핸들러에서 `CancellationTokenSource.Cancel()`을 호출해 진행 중인 InnerTube/HTTP 요청을 즉시 중단하고, 이미 생성된 `CachingRandomAccessStream`이 있다면 `Dispose()`한 뒤 `deferral.Complete()`를 호출해야 한다(`Deferral` 미완료 시 MF 내부 상태 머신 교착 위험).
3. **항목 제거 / 대기열 교체 시 정리 순서**:
   - `playbackList.Items.Remove(item)` 또는 `Clear()` 전에 각 항목의 `MediaBinder.Binding -= OnBinderBinding;` 구독을 반드시 해제한다.
   - 바인딩 추적 딕셔너리에서 해당 항목의 `CachingRandomAccessStream`을 제거 및 `Dispose()`하고 `item.Source.Dispose()`를 호출한다.
   - **주의**: `MediaPlayer.Source`를 완전히 새 `MediaPlaybackList`로 교체할 때는 먼저 `mediaPlayer.Pause(); mediaPlayer.Source = null;` 후 기존 `MediaPlaybackList`의 이벤트(`CurrentItemChanged`, `ItemOpened`, `ItemFailed`)와 모든 항목을 해제한다.
4. **도메인 대기열과 `MediaPlaybackList`의 동기화**:
   - 앱의 단일 진실 공급원(SSOT)은 순수 C# 도메인 모델인 `PlaybackQueue`이며, 각 항목은 불변 `Guid QueueEntryId`를 가진다(동일 `videoId`가 큐에 여러 번 들어갈 수 있으므로 `MediaBinder.Token`에는 `videoId` 대신 `QueueEntryId`를 사용한다).
   - 셔플은 `MediaPlaybackList.ShuffleEnabled`에 맡기지 않고 **앱 도메인 `PlaybackQueue`가 셔플 순서를 직접 소유**한 뒤 `MediaPlaybackList.Items`에 현재 재생 중인 아이템을 유지한 채 앞/뒤 항목만 델타 동기화한다. 이렇게 하면 "다음에 재생(Play Next)", 드래그 앤 드롭 재정렬, YouTube 라디오 무한 추가 시 UI 대기열 순서와 OS 재생 순서가 100% 일치한다.

---

## 5. 출력 장치 전환 및 무부하 볼륨 평준화

### 5.1 출력 장치 열거, 전환 및 핫플러그 (`DeviceWatcher` + `MediaDevice`)

Boombox는 앱 내에서 출력 장치(스피커, 유선 헤드폰, USB DAC, 블루투스 이어폰 등)를 즉시 전환할 수 있어야 하며, 재생 중 블루투스 배터리 방전이나 USB DAC 케이블 분리 같은 핫플러그 이벤트를 안전하게 처리해야 한다.

#### 5.1.1 장치 감시 구성

- **장치 셀렉터**: `string selector = Windows.Media.Devices.MediaDevice.GetAudioRenderSelector();`
- **동적 감시자**: `DeviceWatcher watcher = DeviceInformation.CreateWatcher(selector);`
  - **필수 주의 (공식 문서 규약)**: `DeviceWatcher`는 **`Added`, `Removed`, `Updated` 3개 이벤트를 모두 구독**해야 초기 열거(`EnumerationCompleted`) 이후의 실시간 핫플러그 이벤트를 정상적으로 수신한다.
- **시스템 기본 장치 변경 감시**: `Windows.Media.Devices.MediaDevice.DefaultAudioRenderDeviceChanged` 이벤트를 구독하고 `args.Role == AudioDeviceRole.Default`인 경우만 처리한다(`Communications` 역할 변경은 무시).

#### 5.1.2 출력 장치 바인딩 정책 (2가지 모드)

| 사용자 선택 모드 | `MediaPlayer.AudioDevice` 설정 | 시스템 기본 장치 변경 시 동작 | 장치 분리(`Removed`) 시 동작 |
| :--- | :--- | :--- | :--- |
| **시스템 기본값 따름 (기본)** | `null` | Windows OS가 자동으로 새 기본 출력 장치로 라우팅 | OS 자동 전환(또는 사용자 옵션 시 일시정지) |
| **특정 장치 고정 (예: USB DAC)** | 해당 `DeviceInformation` 객체 | 무시 (선택한 장치 유지) | **안전 폴백 절차 실행** (아래 참조) |

#### 5.1.3 블루투스 / USB DAC 연결 해제 시 안전 복구 시퀀스

고정 출력 장치(`MediaPlayer.AudioDevice != null`)로 재생 중 장치가 갑자기 분리되면 두 경로 중 하나(또는 동시)로 이벤트가 도착한다:
1. `DeviceWatcher.Removed` (장치 ID 소멸 감지)
2. `MediaPlayer.MediaFailed` (`ExtendedErrorCode.HResult`가 `0x88890004` `AUDCLNT_E_DEVICE_INVALIDATED`, `0xC00D4E86` `MF_E_AUDIO_PLAYBACK_DEVICE_INVALIDATED`, 또는 `MediaPlayerError.Unknown` / `Aborted` 계열)

**복구 절차**:
1. **상태 스냅샷 저장**: 현재 `PlaybackSession.Position`과 `wasPlaying` 상태를 즉시 캡처한다.
2. **안전 일시정지 (기본 UX 정책)**: 헤드폰/블루투스가 끊겼을 때 노트북 내장 스피커로 음악이 갑자기 크게 울리는 사고를 막기 위해 `mediaPlayer.Pause()`를 기본 수행한다(설정에서 "장치 분리 시 기본 장치로 계속 재생" 토글 제공 가능).
3. **고정 장치 해제**: `mediaPlayer.AudioDevice = null;`로 설정해 시스템 기본 장치 모드로 폴백하고 UI 장치 선택 상태를 동기화한다.
4. **오디오 그래프 손상 시 파이프라인 재초기화**: `MediaFailed`로 인해 내부 WASAPI 세션이 오류 상태에 빠졌다면, `var currentSource = mediaPlayer.Source; mediaPlayer.Source = null; mediaPlayer.Source = currentSource;` 후 저장된 `Position`으로 복원한다(필요 시 `CurrentItem.Source.Reset()` 후 재바인딩).
5. **장치 재연결 시 편의 기능 (선택)**: 사용자가 직전에 선택했던 고정 장치 ID가 `DeviceWatcher.Added`로 다시 연결되면(예: 블루투스 일시 끊김 후 30초 이내 재연결), 사용자가 다른 장치로 명시적 변경을 하지 않은 경우에 한해 해당 장치로 자동 복귀할 수 있다.

> [!CAUTION]
> **블루투스 HFP(핸즈프리) 프로필 전환 주의**: 통화·디스코드·마이크 사용으로 블루투스 헤드셋이 A2DP(스테레오)에서 HFP(모노 핸즈프리)로 전환될 때 Windows가 기존 A2DP 엔드포인트에 `Removed` 또는 `Updated` 이벤트를 발생시킬 수 있다. `Removed` 직후 300ms 디바운스(Debounce)를 두어 일시적 드라이버 재열거와 실제 물리적 분리를 구분하면 불필요한 재생 끊김을 크게 줄일 수 있다.

### 5.2 무부하 볼륨 평준화 (`loudnessDb`) 공식 및 클리핑 방지

Boombox는 별도의 소프트웨어 DSP(`AudioGraph` / PCM 버퍼 변환 / 리샘플링)를 끼워 넣지 않고, `MediaPlayer.Volume` (WASAPI 세션 스칼라 볼륨)을 조절하여 **CPU 부하 0%**로 볼륨 평준화를 달성한다.

#### 5.2.1 YouTube InnerTube `loudnessDb` 부호 검증

YouTube InnerTube `/youtubei/v1/player` 응답의 `playerConfig.audioConfig`는 다음 구조를 가진다:

```json
{
  "playerConfig": {
    "audioConfig": {
      "loudnessDb": -4.2566547,
      "perceptualLoudnessDb": -18.256655,
      "enablePerFormatLoudness": true
    }
  }
}
```

- YouTube의 기준 음량 타겟은 **`-14.0 LUFS`**이다.
- `perceptualLoudnessDb`는 ITU-R BS.1770 기반 측정 통합 라우드니스(예: `-18.26 LUFS`)이며, **`loudnessDb`는 기준치 대비 초과분(상대 dB)**이다:
  $$\text{loudnessDb} = \text{perceptualLoudnessDb} - (-14.0) = \text{perceptualLoudnessDb} + 14.0$$
  - 예 1) 마스터링 음압이 강한 팝 트랙 (`-8.0 LUFS`): $\text{loudnessDb} = -8.0 + 14.0 = \mathbf{+6.0\text{ dB}}$ (기준보다 6 dB 큼 → **감쇠 대상**).
  - 예 2) 다이나믹 레인지가 넓은 클래식/어쿠스틱 트랙 (`-18.26 LUFS`): $\text{loudnessDb} = -18.26 + 14.0 = \mathbf{-4.26\text{ dB}}$ (기준보다 4.26 dB 작음 → **증폭 금지**).
- `enablePerFormatLoudness == true`이고 선택된 `adaptiveFormats[i]` 객체에 포맷별 `loudnessDb`가 존재하면 포맷별 값을 우선 사용하고, 없으면 `playerConfig.audioConfig.loudnessDb`를 사용한다.

#### 5.2.2 선형 게인 변환 및 클리핑 방지 공식

`Windows.Media.Playback.MediaPlayer.Volume`의 허용 범위는 **`[0.0, 1.0]`**이다(범위 밖 값은 무시됨). 또한 디지털 증폭(Positive Gain > 1.0)은 트루 피크(True Peak) 클리핑과 다이나믹 왜곡을 유발하므로, YouTube 공식 플레이어와 동일하게 **단방향 감쇠(Attenuation-Only)** 원칙을 적용한다:

1. **트랙 평준화 게인 ($\text{normalizeGain}$)**:
   $$\text{clampedDb} = \text{Clamp}(\text{loudnessDb},\; -30.0,\; +30.0)$$
   $$\text{normalizeGain} = \begin{cases} 10^{-\text{clampedDb} / 20}, & \text{if } \text{clampedDb} > 0 \\ 1.0, & \text{if } \text{clampedDb} \le 0 \end{cases}$$
   *(단, `loudnessDb`가 `null`, `NaN`, `Infinity`이거나 평준화 설정이 꺼져 있으면 `1.0`)*

   | 트랙 측정 음량 (LUFS) | `loudnessDb` | `normalizeGain` | 실제 감쇠량 |
   | :--- | :--- | :--- | :--- |
   | `-5.0 LUFS` (매우 시끄러움) | `+9.0 dB` | `0.3548` | `-9.0 dB` |
   | `-8.0 LUFS` (일반 K-Pop/Pop) | `+6.0 dB` | `0.5012` | `-6.0 dB` |
   | `-11.0 LUFS` (약간 큼) | `+3.0 dB` | `0.7079` | `-3.0 dB` |
   | `-14.0 LUFS` (기준 일치) | `0.0 dB` | `1.0000` | `0.0 dB` |
   | `-18.3 LUFS` (조용함) | `-4.3 dB` | `1.0000` (상한 클램프) | `0.0 dB` (클리핑 방지) |

2. **사용자 볼륨 슬라이더와의 지각적(Perceptual) 조합**:
   - 인간의 청각은 음량을 로그 스케일로 인지하므로, UI 슬라이더 값 $v_{\text{ui}} \in [0.0, 1.0]$을 선형으로 `MediaPlayer.Volume`에 그대로 넣으면 0~20% 구간 변화가 너무 급격하고 50~100% 구간이 둔감하게 느껴진다.
   - 가벼운 거듭제곱 지각 곡선(Power Curve, 지수 $\gamma = 2.0$, 즉 $v_{\text{ui}}^2$, 또는 $10^{(v_{\text{ui}} - 1) \cdot 2}$ 변형)을 적용해 자연스러운 볼륨 감각을 제공한다:
   $$\text{userLinear} = v_{\text{ui}}^{2.0}$$
   $$\text{effectiveVolume} = \text{Clamp}\!\left(\text{userLinear} \times \text{normalizeGain},\; 0.0,\; 1.0\right)$$
   - `MediaPlaybackList.CurrentItemChanged` 직후 새 트랙의 `loudnessDb`로 `MediaPlayer.Volume`을 즉시 갱신한다. (트랙 간 볼륨 급변 시 팝 노이즈가 우려되는 경우에만 20ms 이내 4스텝 선형 램프를 백그라운드 타이머로 선택 적용.)

---

## 6. Windows 11 미디어 통합 & 2단계 초절전 백그라운드 재생

### 6.1 SMTC (`SystemMediaTransportControls`) — WinUI 3 Desktop 필수 규칙 및 제어 전략

#### 6.1.1 WinUI 3 Desktop에서의 SMTC 획득 경로

> [!CAUTION]
> **WinUI 3 Desktop 금지 API**: UWP용 정적 메서드인 `SystemMediaTransportControls.GetForCurrentView()`는 CoreWindow가 없는 WinUI 3 Desktop (MSIX 포함) 환경에서 **`COMException (0x80070578: Invalid window handle)`**을 던지며 즉시 실패한다.  
> Boombox는 반드시 **`mediaPlayer.SystemMediaTransportControls`** 속성을 통해 `MediaPlayer`가 소유한 SMTC 인스턴스를 사용한다. 이 인스턴스는 WinUI 3 Desktop MSIX 앱에서 `HWND` 유무나 창 숨김 여부와 무관하게 Windows 11 Quick Settings 미디어 카드, 잠금 화면, 하드웨어 미디어 키, 블루투스 AVRCP와 완벽하게 연동된다.

#### 6.1.2 `MediaPlayer.CommandManager` 자동(하이브리드) vs 완전 수동 제어 비교

| 비교 항목 | **하이브리드 자동 제어 (권장 채택)** (`CommandManager.IsEnabled = true` + 개별 커맨드 오버라이드) | 완전 수동 제어 (`CommandManager.IsEnabled = false` + `smtc.ButtonPressed`) |
| :--- | :--- | :--- |
| **재생/일시정지 상태 동기화** | OS가 `MediaPlayer` 상태와 자동 동기화 | 앱이 `PlaybackStateChanged`마다 `smtc.PlaybackStatus` 수동 설정 |
| **갭리스 전환 시 메타데이터 교체** | 각 `MediaPlaybackItem.ApplyDisplayProperties()`에 미리 넣어두면 **트랙 전환 프레임에 맞춰 OS가 즉시 교체** | `CurrentItemChanged` 수신 후 `DisplayUpdater.Update()` 수동 호출 (미세 지연 가능) |
| **타임라인(진행 바) 동기화** | **`MediaPlayer`가 자동 동기화** (Seek 포함) | 앱이 5초 주기 + 상태 변경마다 `UpdateTimelineProperties()` 수동 호출 |
| **커스텀 동작 (Smart Previous, 라디오 자동 연장)** | `CommandManager.PreviousReceived` / `NextReceived`에서 `args.GetDeferral()` + `args.Handled = true`로 깔끔하게 오버라이드 | `smtc.ButtonPressed`에서 전부 직접 구현 |
| **코드 복잡도 / 오류 여지** | **낮음** (OS와 상태 불일치 위험 최소) | 높음 (상태·타임라인·버튼 활성화 수동 관리) |

**Boombox 권장 구현 세부 사항**:
1. **`CommandManager.IsEnabled = true` 유지**: 기본 Play/Pause/Seek/Timeline/Display 동기화를 OS에 위임한다.
2. **Smart Previous 오버라이드**: `CommandManager.PreviousReceived`에서 `PlaybackSession.Position > TimeSpan.FromSeconds(3)`이면 `args.Handled = true;` 후 `PlaybackSession.Position = TimeSpan.Zero;`로 현재 곡 처음으로 되감고, 3초 이하일 때만 `args.Handled = false` (또는 커스텀 이전 곡 이동)로 이전 트랙으로 이동한다.
3. **다음 곡(Next) & 무한 라디오 오버라이드**: `CommandManager.NextBehavior.EnablingRule = MediaCommandEnablingRule.Always` (라디오/자동재생 활성화 시)로 설정하고, 마지막 곡에서 `NextReceived`가 들어오면 `args.GetDeferral()`을 열어 InnerTube `/youtubei/v1/next`로 연관 트랙을 비동기 확장한 뒤 이동한다.
4. **SMTC 메타데이터 및 앨범 아트**:
   - `MediaPlaybackItem` 생성 시점에 `props = item.GetDisplayProperties(); props.Type = MediaPlaybackType.Music;` 설정 (**공식 문서 주의**: `Type`을 반드시 명시해야 Windows가 음악 재생으로 인식해 화면 보호기/전원 정책을 올바르게 처리한다).
   - `props.MusicProperties.Title`, `Artist`, `AlbumTitle`, `AlbumArtist`, `TrackNumber` 채움.
   - **앨범 아트 썸네일(`props.Thumbnail`)**: 원격 URL을 `RandomAccessStreamReference.CreateFromUri(uri)`로 넘기지 말고, Boombox의 디스크 이미지 캐시(`LocalAppData\Boombox\cache\thumbs\{id}.jpg`)에 저장된 로컬 `StorageFile`을 **`RandomAccessStreamReference.CreateFromFile(storageFile)`**로 전달한다. 이렇게 하면 오프라인 재생 시에도 SMTC 앨범 아트가 깨지지 않으며, Windows Shell 프로세스가 외부 인터넷으로 중복 요청하는 지연·프라이버시 문제를 차단한다.
5. **타임라인 수동 보강이 필요한 경우**: 만약 스트림 오픈 직후 `NaturalDuration`이 아직 확정되지 않아 SMTC 탐색 바가 늦게 뜬다면, `SystemMediaTransportControlsTimelineProperties`의 5개 필수 속성(`StartTime = TimeSpan.Zero`, `EndTime = trackDuration`, `MinSeekTime = TimeSpan.Zero`, `MaxSeekTime = trackDuration`, `Position = session.Position`)을 채워 `smtc.UpdateTimelineProperties(timeline)`을 보조 호출할 수 있다(공식 문서 규약: `MinSeekTime`/`MaxSeekTime` 미설정 시 `PlaybackPositionChangeRequested`가 발생하지 않음).

### 6.2 작업 표시줄 썸네일 툴바 (`ITaskbarList3`) 연동

Windows 11 작업 표시줄 아이콘에 마우스를 올렸을 때 표시되는 썸네일 미리보기 하단에 **이전 곡 / 재생·일시정지 / 다음 곡** 3개 툴바 버튼을 제공한다.

#### 6.2.1 AOT-친화 Win32/COM 설계

- 레거시 `[ComImport]` + `Marshal.ReleaseComObject` 대신 **`Microsoft.Windows.CsWin32`** (또는 .NET 8+ `[GeneratedComInterface]`)를 사용하여 NativeAOT 호환성을 확보한다.
- `NativeMethods.txt` 등록 심볼:
  ```text
  ITaskbarList3
  CLSID_TaskbarList
  CoCreateInstance
  RegisterWindowMessage
  SetWindowSubclass
  RemoveWindowSubclass
  DefSubclassProc
  ```
- **WinUI 3 창 서브클래싱**: `WindowNative.GetWindowHandle(mainWindow)`로 `HWND`를 얻고 `ComCtl32`의 `SetWindowSubclass`를 연결한다(콜백 `SUBCLASSPROC` delegate는 GC 수집 방지를 위해 필드에 강참조 보관, `WM_NCDESTROY` 시 `RemoveWindowSubclass`로 정리).

#### 6.2.2 필수 라이프사이클 규칙 (Microsoft 공식 문서 기준)

1. **`TaskbarButtonCreated` 메시지 대기 (필수)**:
   - `uint _taskbarCreatedMsg = PInvoke.RegisterWindowMessage("TaskbarButtonCreated");`
   - 해당 메시지를 수신하기 전에 `ITaskbarList3` 메서드를 호출하면 무시되거나 실패(`E_INVALIDARG`)한다.
   - **Windows Explorer 재시작 대응**: `explorer.exe`가 크래시 후 재시작되거나, 창이 트레이로 숨겨졌다가 다시 표시(`AppWindow.Show()`)되면 `TaskbarButtonCreated`가 **다시 전송**된다. 따라서 메시지 수신 시마다 `ThumbBarAddButtons`를 멱등하게 재등록한다.
2. **버튼 영구 구성 & 상태 업데이트**:
   - `ThumbBarAddButtons`로 추가한 버튼은 창이 파괴되기 전까지 **추가·삭제·순서 변경이 불가능**하다.
   - 초기 등록 시 3개 버튼(`Prev = 1001`, `PlayPause = 1002`, `Next = 1003`)을 등록하고, 이후 재생 상태·이전/다음 가능 여부가 바뀔 때마다 **`ThumbBarUpdateButtons`**로 `PlayPause` 버튼의 아이콘(`hIcon` 또는 `iBitmap`), 툴팁(`szTip`, 로컬라이즈 문자열), 활성/비활성 플래그(`THBF_ENABLED` / `THBF_DISABLED`)만 갱신한다.
   - 공간 부족 시 오른쪽부터 버튼이 잘리므로 중요도 순으로 배치한다.
3. **클릭 이벤트 수신**:
   - 서브클래스 `WndProc`에서 `msg == WM_COMMAND (0x0111)`이고 `HIWORD(wParam) == THBN_CLICKED (0x1800)`이면 `LOWORD(wParam)`의 버튼 ID를 판별해 `AudioPlaybackEngine`에 명령을 위임한다.
4. **트레이 숨김 시 동작**:
   - 창이 숨겨져 작업 표시줄 버튼이 사라진 상태(`_isTaskbarButtonReady = false`)에서는 `ThumbBarUpdateButtons` 호출을 건너뛰어 불필요한 COM 호출 및 UI 스레드 깨움을 방지한다.

### 6.3 2단계 초절전 백그라운드 재생 스레딩 & 상태 전이 아키텍처

[00-design-spec.md](./00-design-spec.md)에 정의된 **2단계 초절전 모드** 중에도 오디오 재생, 다음 곡 갭리스 전환, SMTC 제어, 백그라운드 토스트 알림이 100% 끊김 없이 동작하도록 **UI 스레드와 백그라운드 오디오 엔진을 완전히 분리**한다.

```mermaid
stateDiagram-v2
    [*] --> ForegroundActive: 앱 실행 (메인 Window 활성화)

    ForegroundActive --> TrayStage1Hidden: 닫기(X) 또는 트레이 숨김 (AppWindow.Hide)
    note right of TrayStage1Hidden
        - XAML 렌더링/레이아웃 중지
        - UI 진행바/가사 폴링 타이머 정지
        - ITaskbarList3 업데이트 일시 중단
        - 60초 유휴 타이머 시작
    end note

    TrayStage1Hidden --> ForegroundActive: 트레이 클릭 / SMTC / 토스트 클릭 (60초 타이머 취소)

    TrayStage1Hidden --> TrayStage2Suspended: 60초 유휴 경과 (UI 초절전 서스펜드 진입)
    note right of TrayStage2Suspended
        - MainFrame.Content = null 및 BackStack 정리
        - UI BitmapImage 캐시 해제 및 ViewModel 구독 분리
        - GC.Collect(2, Aggressive, Compacting) + EmptyWorkingSet
        - 유지: MTA AudioPlaybackEngine / MediaPlayer / SMTC / AppNotification
    end note

    TrayStage2Suspended --> ForegroundActive: 트레이 복원 / 점프리스트 / 토스트 클릭 (스냅샷으로 UI 재구성)

    ForegroundActive --> [*]: 트레이 메뉴 "종료" (MediaPlayer & 리소스 Dispose)
    TrayStage1Hidden --> [*]: 트레이 메뉴 "종료"
    TrayStage2Suspended --> [*]: 트레이 메뉴 "종료"
```

#### UI 스레드 무의존(UI-Thread-Free) 보장 규칙

1. **오디오 엔진 이벤트의 UI 스레드 비차단**:
   - `MediaPlayer`, `MediaPlaybackList`, `MediaBinder`, `DeviceWatcher`, `SystemMediaTransportControls`의 모든 콜백은 WinRT MTA 스레드풀에서 실행된다.
   - `AudioPlaybackEngine` 내부 상태 전이, `MediaBinder` 스트림 해결, `loudnessDb` 볼륨 조정, SMTC 메타데이터 적용, 재생 기록(Scrobble/History) 보고는 **절대 `DispatcherQueue.TryEnqueue`를 거치지 않는다**.
2. **UI 브릿지의 조건부 발행 (Suspended 시 0-Cost)**:
   - UI 계층(`PlayerBarViewModel`, `LyricsViewModel`, `TaskbarThumbnailBridge`)은 `AudioPlaybackEngine.StateChanged`에 연결할 때 UI가 `ForegroundActive`일 때만 `DispatcherQueue.TryEnqueue`로 마샬링한다.
   - Stage 1/2에 진입하면 UI 바인딩 리스너를 비활성화하므로, 백그라운드에서 10곡이 넘어가도 **UI 스레드가 단 한 번도 깨어나지 않는다(0 Wakeups)**.
3. **백그라운드 곡 변경 토스트 알림 (`AppNotificationManager`)**:
   - Stage 1 또는 Stage 2(창 비가시 상태)에서 `CurrentItemChanged`가 발생하고 사용자 설정에서 "백그라운드 곡 변경 알림"이 켜져 있으면, MTA 백그라운드 스레드에서 직접 Windows App SDK의 **`Microsoft.Windows.AppNotifications.AppNotificationManager.Default.Show(...)`**를 호출한다.
   - **필수 알림 설계 규칙**:
     - `.MuteAudio()` — 음악 감상 중 Windows 기본 알림음("띠링")이 섞이지 않도록 반드시 무음 처리한다.
     - `.SetTag("now-playing").SetGroup("playback")` — 고정 Tag/Group을 부여해 다음 곡 알림이 이전 알림을 **덮어쓰기(Replace)** 하도록 하여 알림 센터(Notification Center)가 스팸으로 쌓이지 않게 한다.
     - `.SetAppLogoOverride(new Uri(localCachedThumbPath))` — 디스크에 캐시된 로컬 앨범 아트 파일을 좌측 정사각 썸네일로 표시한다.
     - 알림 본문 클릭 시 `AppNotificationManager.Default.NotificationInvoked` 핸들러가 UI `DispatcherQueue`로 창 복원을 트리거한다. (`App.OnLaunched`에서 `AppNotificationManager.Default.Register()`를 `AppInstance.GetActivatedEventArgs()` **이전**에 호출해야 함은 Windows App SDK 공식 필수 규칙이다.)

---

## 7. AOT-친화 C# 핵심 코드 스캐치

> 아래 코드는 .NET 11 / WinUI 3 / CsWinRT 2.1+ / NativeAOT 환경을 전제로 작성된 구현 청사진이다. 리플렉션·`dynamic`·레거시 `[ComImport]`를 배제하고 정적 소스 생성기 기반 API만 사용한다.

### 7.1 `CachingRandomAccessStream` (CsWinRT AOT-친화 커스텀 스트림 브릿지)

```csharp
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Windows.Foundation;
using Windows.Storage.Streams;
using WinRT;

namespace Boombox.Playback.Streaming;

public sealed record ResolvedStreamInfo(
    string VideoId,
    int Itag,
    Uri Url,
    string MimeType,
    long ContentLength,
    DateTimeOffset ExpiresAtUtc,
    (long Start, long End)? InitRange,
    (long Start, long End)? IndexRange,
    double? LoudnessDb);

public interface IStreamResolver
{
    ValueTask<ResolvedStreamInfo> ResolveAsync(
        string videoId,
        int? requiredItag = null,
        bool forceRefresh = false,
        CancellationToken ct = default);
}

/// <summary>
/// 공유 청크 캐시 + 스파스 임시 파일 Write-Through + HTTP 403/410 URL 투명 갱신 백엔드.
/// 복제된 모든 IRandomAccessStream / IInputStream 인스턴스가 참조 카운팅으로 수명을 공유한다.
/// </summary>
public sealed class CachingStreamBacking
{
    public const int ChunkSize = 256 * 1024; // 256 KiB 정렬

    private readonly IStreamResolver _streamResolver;
    private readonly HttpClient _httpClient;
    private readonly string _partFilePath;
    private readonly string _finalCachePath;
    private readonly Action<string, int, string, long> _onCacheCommitted;

    private readonly SafeFileHandle _fileHandle;
    private readonly byte[] _chunkBitmap; // 1 = 디스크 기록 완료
    private readonly ConcurrentDictionary<int, Task<byte[]>> _inFlight = new();
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private ResolvedStreamInfo _info;
    private readonly int _totalChunks;
    private int _completedChunks;
    private int _refCount = 1;
    private int _disposed;

    public long ContentLength => _info.ContentLength;
    public string MimeType => _info.MimeType;

    public CachingStreamBacking(
        ResolvedStreamInfo initialInfo,
        IStreamResolver streamResolver,
        HttpClient httpClient,
        string partFilePath,
        string finalCachePath,
        Action<string, int, string, long> onCacheCommitted)
    {
        _info = initialInfo;
        _streamResolver = streamResolver;
        _httpClient = httpClient;
        _partFilePath = partFilePath;
        _finalCachePath = finalCachePath;
        _onCacheCommitted = onCacheCommitted;

        _totalChunks = (int)((initialInfo.ContentLength + ChunkSize - 1) / ChunkSize);
        _chunkBitmap = new byte[_totalChunks];

        // FileOptions.Asynchronous + RandomAccess로 오프셋 기반 동시 I/O 지원
        _fileHandle = File.OpenHandle(
            partFilePath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.Read,
            FileOptions.Asynchronous | FileOptions.RandomAccess,
            preallocationSize: initialInfo.ContentLength);
    }

    public void AddRef()
    {
        if (Interlocked.Increment(ref _refCount) <= 1)
            throw new ObjectDisposedException(nameof(CachingStreamBacking));
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _refCount) == 0 &&
            Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _fileHandle.Dispose();
            _refreshLock.Dispose();
            TryCommitOrCleanup();
        }
    }

    /// <summary>
    /// Media Foundation 초기 파싱 지연 제거를 위한 선두 + 인덱스(Cues/sidx) 청크 사전 확보.
    /// </summary>
    public async Task PrewarmHeadersAsync(CancellationToken ct)
    {
        var tasks = new System.Collections.Generic.List<Task>(2)
        {
            EnsureChunkAsync(0, ct)
        };

        if (_info.IndexRange is { } idx)
        {
            int indexChunk = (int)(idx.Start / ChunkSize);
            if (indexChunk > 0 && indexChunk < _totalChunks)
            {
                tasks.Add(EnsureChunkAsync(indexChunk, ct));
            }
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public async Task<int> ReadAtAsync(
        long offset,
        Memory<byte> destination,
        bool allowPartial,
        CancellationToken ct)
    {
        if (offset >= ContentLength || destination.IsEmpty)
            return 0;

        int maxReadable = (int)Math.Min(destination.Length, ContentLength - offset);
        int totalRead = 0;

        while (totalRead < maxReadable)
        {
            ct.ThrowIfCancellationRequested();

            long curPos = offset + totalRead;
            int chunkIndex = (int)(curPos / ChunkSize);
            int offsetInChunk = (int)(curPos % ChunkSize);
            int chunkLength = GetChunkLength(chunkIndex);
            int toCopy = Math.Min(maxReadable - totalRead, chunkLength - offsetInChunk);

            if (Volatile.Read(ref _chunkBitmap[chunkIndex]) == 1)
            {
                int readFromDisk = await RandomAccess.ReadAsync(
                    _fileHandle,
                    destination.Slice(totalRead, toCopy),
                    curPos,
                    ct).ConfigureAwait(false);

                totalRead += readFromDisk;
            }
            else
            {
                byte[] chunkData = await EnsureChunkAsync(chunkIndex, ct).ConfigureAwait(false);
                chunkData.AsSpan(offsetInChunk, toCopy).CopyTo(destination.Slice(totalRead, toCopy).Span);
                totalRead += toCopy;
            }

            // 백그라운드 Read-Ahead (다음 2청크 선행 확보)
            TriggerReadAhead(chunkIndex + 1);
            TriggerReadAhead(chunkIndex + 2);

            if (allowPartial && totalRead > 0)
                break;
        }

        return totalRead;
    }

    private void TriggerReadAhead(int chunkIndex)
    {
        if (chunkIndex >= _totalChunks || Volatile.Read(ref _chunkBitmap[chunkIndex]) == 1)
            return;

        _ = EnsureChunkAsync(chunkIndex, CancellationToken.None)
            .ContinueWith(static _ => { }, TaskContinuationOptions.OnlyOnFaulted);
    }

    private Task<byte[]> EnsureChunkAsync(int chunkIndex, CancellationToken ct)
    {
        // Single-Flight: 동일 청크에 대한 다중 MF 스레드 중복 요청 병합
        Task<byte[]> sharedTask = _inFlight.GetOrAdd(chunkIndex, FetchAndPersistChunkAsync);
        return ct.CanBeCanceled ? sharedTask.WaitAsync(ct) : sharedTask;
    }

    private async Task<byte[]> FetchAndPersistChunkAsync(int chunkIndex)
    {
        try
        {
            long start = (long)chunkIndex * ChunkSize;
            int expectedLen = GetChunkLength(chunkIndex);
            long end = start + expectedLen - 1;

            byte[] buffer = await DownloadRangeWithAutoRefreshAsync(start, end, expectedLen)
                .ConfigureAwait(false);

            if (Volatile.Read(ref _disposed) == 0)
            {
                await RandomAccess.WriteAsync(_fileHandle, buffer, start).ConfigureAwait(false);
                if (Interlocked.Exchange(ref _chunkBitmap[chunkIndex], 1) == 0)
                {
                    Interlocked.Increment(ref _completedChunks);
                }
            }

            return buffer;
        }
        finally
        {
            _inFlight.TryRemove(chunkIndex, out _);
        }
    }

    private async Task<byte[]> DownloadRangeWithAutoRefreshAsync(long start, long end, int expectedLen)
    {
        // 사전 예방 만료 검사 (만료 10분 전 선행 갱신)
        if (_info.ExpiresAtUtc - DateTimeOffset.UtcNow < TimeSpan.FromMinutes(10))
        {
            await RefreshUrlAsync(_info.Url).ConfigureAwait(false);
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var currentInfo = Volatile.Read(ref _info);
            using var req = new HttpRequestMessage(HttpMethod.Get, currentInfo.Url);
            req.Headers.Range = new RangeHeaderValue(start, end);

            using var resp = await _httpClient.SendAsync(
                req,
                HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);

            if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone && attempt == 0)
            {
                await RefreshUrlAsync(currentInfo.Url).ConfigureAwait(false);
                continue;
            }

            resp.EnsureSuccessStatusCode();

            byte[] data = GC.AllocateUninitializedArray<byte>(expectedLen);
            await using var netStream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            await netStream.ReadExactlyAsync(data).ConfigureAwait(false);
            return data;
        }

        throw new IOException($"HTTP Range {start}-{end} 다운로드 실패 (URL 갱신 재시도 소진)");
    }

    private async Task RefreshUrlAsync(Uri failedUrl)
    {
        await _refreshLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // Double-Check: 다른 스레드가 이미 갱신 완료한 경우 중복 호출 방지
            if (_info.Url != failedUrl)
                return;

            var refreshed = await _streamResolver.ResolveAsync(
                _info.VideoId,
                requiredItag: _info.Itag,
                forceRefresh: true).ConfigureAwait(false);

            if (refreshed.Itag != _info.Itag || refreshed.ContentLength != _info.ContentLength)
            {
                throw new InvalidOperationException(
                    $"스트림 토폴로지 불일치: 기존 itag={_info.Itag}/len={_info.ContentLength}, " +
                    $"갱신 itag={refreshed.Itag}/len={refreshed.ContentLength}");
            }

            Volatile.Write(ref _info, refreshed);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private int GetChunkLength(int chunkIndex)
    {
        long start = (long)chunkIndex * ChunkSize;
        return (int)Math.Min(ChunkSize, ContentLength - start);
    }

    private void TryCommitOrCleanup()
    {
        try
        {
            if (Volatile.Read(ref _completedChunks) == _totalChunks)
            {
                File.Move(_partFilePath, _finalCachePath, overwrite: true);
                _onCacheCommitted(_info.VideoId, _info.Itag, _finalCachePath, ContentLength);
            }
            else if (File.Exists(_partFilePath))
            {
                // 미완료 부분 파일은 정책에 따라 삭제 또는 부분 캐시로 보존
                File.Delete(_partFilePath);
            }
        }
        catch
        {
            // 캐시 커밋 실패는 재생에 치명적이지 않으므로 로깅 후 무시
        }
    }
}

/// <summary>
/// CsWinRT NativeAOT 호환 IRandomAccessStream 구현체.
/// 반드시 partial + [GeneratedWinRTExposedType]를 선언하여 정적 CCW vtable을 생성한다.
/// </summary>
[GeneratedWinRTExposedType]
public sealed partial class CachingRandomAccessStream : IRandomAccessStream
{
    private readonly CachingStreamBacking _backing;
    private long _position;
    private int _disposed;

    public CachingRandomAccessStream(CachingStreamBacking backing, bool addRef = false)
    {
        _backing = backing;
        if (addRef)
            _backing.AddRef();
    }

    public bool CanRead => true;
    public bool CanWrite => false;

    public ulong Position => (ulong)Volatile.Read(ref _position);

    public ulong Size
    {
        get => (ulong)_backing.ContentLength;
        set => throw new NotSupportedException("읽기 전용 스트림의 Size는 변경할 수 없습니다.");
    }

    public void Seek(ulong position)
    {
        // 공식 규약: Seek 단계에서는 범위 초과 예외를 던지지 않고 커서만 갱신
        Volatile.Write(ref _position, (long)Math.Min(position, (ulong)long.MaxValue));
    }

    public IRandomAccessStream CloneStream()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        // 공식 규약: 복제된 스트림은 항상 Position = 0 및 독립 수명을 가짐
        return new CachingRandomAccessStream(_backing, addRef: true);
    }

    public IInputStream GetInputStreamAt(ulong position)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return new OffsetInputStream(_backing, (long)Math.Min(position, (ulong)long.MaxValue));
    }

    public IOutputStream GetOutputStreamAt(ulong position) =>
        throw new NotSupportedException();

    public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(
        IBuffer buffer, uint count, InputStreamOptions options)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(buffer);

        return AsyncInfo.Run<IBuffer, uint>(async (ct, progress) =>
        {
            int toRead = (int)Math.Min(count, buffer.Capacity);
            if (toRead == 0)
            {
                buffer.Length = 0;
                return buffer;
            }

            long readPos = Volatile.Read(ref _position);
            if (readPos >= _backing.ContentLength)
            {
                buffer.Length = 0;
                return buffer;
            }

            byte[] rented = ArrayPool<byte>.Shared.Rent(toRead);
            try
            {
                bool allowPartial = options.HasFlag(InputStreamOptions.Partial);
                int bytesRead = await _backing.ReadAtAsync(
                    readPos,
                    rented.AsMemory(0, toRead),
                    allowPartial,
                    ct).ConfigureAwait(false);

                if (bytesRead > 0)
                {
                    rented.CopyTo(0, buffer, 0, bytesRead);
                }

                // [중요] CopyTo는 buffer.Length를 갱신하지 않으므로 반드시 명시 설정
                buffer.Length = (uint)bytesRead;
                Volatile.Write(ref _position, readPos + bytesRead);
                progress.Report((uint)bytesRead);
                return buffer;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        });
    }

    public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer) =>
        throw new NotSupportedException();

    public IAsyncOperation<bool> FlushAsync() =>
        AsyncInfo.Run(_ => Task.FromResult(true));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _backing.Release();
        }
    }

    [GeneratedWinRTExposedType]
    private sealed partial class OffsetInputStream : IInputStream
    {
        private readonly CachingStreamBacking _backing;
        private long _position;
        private int _disposed;

        public OffsetInputStream(CachingStreamBacking backing, long startPosition)
        {
            _backing = backing;
            _backing.AddRef();
            _position = startPosition;
        }

        public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(
            IBuffer buffer, uint count, InputStreamOptions options)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return AsyncInfo.Run<IBuffer, uint>(async (ct, progress) =>
            {
                int toRead = (int)Math.Min(count, buffer.Capacity);
                long readPos = Volatile.Read(ref _position);
                if (toRead == 0 || readPos >= _backing.ContentLength)
                {
                    buffer.Length = 0;
                    return buffer;
                }

                byte[] rented = ArrayPool<byte>.Shared.Rent(toRead);
                try
                {
                    int bytesRead = await _backing.ReadAtAsync(
                        readPos,
                        rented.AsMemory(0, toRead),
                        options.HasFlag(InputStreamOptions.Partial),
                        ct).ConfigureAwait(false);

                    if (bytesRead > 0)
                        rented.CopyTo(0, buffer, 0, bytesRead);

                    buffer.Length = (uint)bytesRead;
                    Volatile.Write(ref _position, readPos + bytesRead);
                    progress.Report((uint)bytesRead);
                    return buffer;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            });
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _backing.Release();
        }
    }
}
```

### 7.2 런타임 코덱 탐지 (`CodecQuery`) 및 안전 폴백

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Core;

namespace Boombox.Playback.Codecs;

public sealed class CodecCapabilityDetector
{
    private int _initialized;
    public bool IsOpusDecoderAvailable { get; private set; }
    public bool IsAacDecoderAvailable { get; private set; } = true; // Windows 11 Inbox

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0)
            return;

        var query = new CodecQuery();

        var opusDecoders = await query.FindAllAsync(
            CodecKind.Audio,
            CodecCategory.Decoder,
            CodecSubtypes.AudioFormatOpus).AsTask(ct).ConfigureAwait(false);

        var aacDecoders = await query.FindAllAsync(
            CodecKind.Audio,
            CodecCategory.Decoder,
            CodecSubtypes.AudioFormatAac).AsTask(ct).ConfigureAwait(false);

        IsOpusDecoderAvailable = opusDecoders.Count > 0;
        IsAacDecoderAvailable = aacDecoders.Count > 0;
    }

    public void DowngradeOpusSupport() => IsOpusDecoderAvailable = false;
}
```

### 7.3 지연 바인딩 갭리스 큐 (`MediaPlaybackList` + `MediaBinder`) + 볼륨 평준화

```csharp
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Streams;
using Boombox.Playback.Streaming;

namespace Boombox.Playback;

public sealed record QueueTrackEntry(
    Guid EntryId,
    string VideoId,
    string Title,
    string Artist,
    string Album,
    string? LocalThumbPath,
    double? CachedLoudnessDb);

public sealed class DeferredPlaybackQueueController : IDisposable
{
    private readonly MediaPlayer _player;
    private readonly MediaPlaybackList _playbackList;
    private readonly Func<QueueTrackEntry, CancellationToken, Task<(StorageFile? LocalFile, CachingRandomAccessStream? Stream, string MimeType, double? LoudnessDb)>> _resolveTierAsync;

    private readonly ConcurrentDictionary<Guid, QueueTrackEntry> _entries = new();
    private readonly ConcurrentDictionary<Guid, MediaBinder> _binders = new();
    private readonly ConcurrentDictionary<Guid, CachingRandomAccessStream> _activeStreams = new();
    private readonly ConcurrentDictionary<Guid, double?> _trackLoudness = new();

    private double _userSliderVolume = 0.8; // UI [0.0, 1.0]
    private bool _normalizationEnabled = true;
    private Guid? _currentEntryId;

    public DeferredPlaybackQueueController(
        MediaPlayer player,
        Func<QueueTrackEntry, CancellationToken, Task<(StorageFile?, CachingRandomAccessStream?, string, double?)>> resolveTierAsync)
    {
        _player = player;
        _resolveTierAsync = resolveTierAsync;

        _playbackList = new MediaPlaybackList
        {
            MaxPrefetchTime = TimeSpan.FromSeconds(15),
            MaxPlayedItemsToKeepOpen = 1,
            AutoRepeatEnabled = false
        };

        _playbackList.CurrentItemChanged += OnCurrentItemChanged;
        _playbackList.ItemFailed += OnItemFailed;
        _player.Source = _playbackList;
    }

    public void EnqueueTrack(QueueTrackEntry entry)
    {
        _entries[entry.EntryId] = entry;
        _trackLoudness[entry.EntryId] = entry.CachedLoudnessDb;

        var binder = new MediaBinder { Token = entry.EntryId.ToString("N") };
        binder.Binding += OnBinderBinding;
        _binders[entry.EntryId] = binder;

        var source = MediaSource.CreateFromMediaBinder(binder);
        source.CustomProperties["EntryId"] = entry.EntryId; // O(1) 역조회 키

        var item = new MediaPlaybackItem(source)
        {
            // 원격 스트림 태그 스캔 방지: 앱 메타데이터 직접 주입
            AutoLoadedDisplayProperties = AutoLoadedDisplayPropertyKind.None
        };

        ApplyDisplayMetadata(item, entry);
        _playbackList.Items.Add(item);
    }

    private async void OnBinderBinding(MediaBinder sender, MediaBindingEventArgs args)
    {
        var deferral = args.GetDeferral();
        using var cts = new CancellationTokenSource();

        void OnCanceled(MediaBindingEventArgs _, object __) => cts.Cancel();
        args.Canceled += OnCanceled;

        CachingRandomAccessStream? createdStream = null;
        try
        {
            if (!Guid.TryParseExact(sender.Token, "N", out var entryId) ||
                !_entries.TryGetValue(entryId, out var entry))
            {
                return;
            }

            var (localFile, stream, mimeType, loudnessDb) =
                await _resolveTierAsync(entry, cts.Token).ConfigureAwait(false);

            createdStream = stream;
            if (loudnessDb.HasValue)
            {
                _trackLoudness[entryId] = loudnessDb;
                if (_currentEntryId == entryId)
                    ApplyEffectiveVolume(loudnessDb);
            }

            if (cts.IsCancellationRequested)
            {
                createdStream?.Dispose();
                return;
            }

            if (localFile is not null)
            {
                args.SetStorageFile(localFile);
            }
            else if (stream is not null)
            {
                // 기존 잔여 스트림이 있다면 정리 후 등록
                if (_activeStreams.TryRemove(entryId, out var oldStream))
                    oldStream.Dispose();

                _activeStreams[entryId] = stream;
                args.SetStream(stream, mimeType);
            }
        }
        catch (OperationCanceledException)
        {
            createdStream?.Dispose();
        }
        finally
        {
            args.Canceled -= OnCanceled;
            deferral.Complete();
        }
    }

    private void OnCurrentItemChanged(MediaPlaybackList sender, CurrentMediaPlaybackItemChangedEventArgs args)
    {
        int currentIndex = (int)sender.CurrentItemIndex;

        if (args.NewItem is not null &&
            TryGetEntryId(args.NewItem, out var newId))
        {
            _currentEntryId = newId;
            _trackLoudness.TryGetValue(newId, out var loudnessDb);
            ApplyEffectiveVolume(loudnessDb);
        }

        // 슬라이딩 윈도우 [current - 1, current + 2] 밖의 열린 MediaSource 즉시 Reset -> 메모리 누수 차단
        for (int i = 0; i < sender.Items.Count; i++)
        {
            if (i >= currentIndex - 1 && i <= currentIndex + 2)
                continue;

            var item = sender.Items[i];
            if (item.Source.State != MediaSourceState.Initial)
            {
                item.Source.Reset();
                if (TryGetEntryId(item, out var oldId) &&
                    _activeStreams.TryRemove(oldId, out var oldStream))
                {
                    oldStream.Dispose();
                }
            }
        }
    }

    private void OnItemFailed(MediaPlaybackList sender, MediaPlaybackItemFailedEventArgs args)
    {
        // WebM/Opus 디코딩 실패 시 AAC 폴백 재시도 또는 URL 강제 갱신 트리거 지점
    }

    public void SetUserVolume(double sliderValue01)
    {
        _userSliderVolume = Math.Clamp(sliderValue01, 0.0, 1.0);
        double? loudness = _currentEntryId is { } id && _trackLoudness.TryGetValue(id, out var db) ? db : null;
        ApplyEffectiveVolume(loudness);
    }

    public void SetNormalizationEnabled(bool enabled)
    {
        _normalizationEnabled = enabled;
        double? loudness = _currentEntryId is { } id && _trackLoudness.TryGetValue(id, out var db) ? db : null;
        ApplyEffectiveVolume(loudness);
    }

    /// <summary>
    /// YouTube loudnessDb (상대 dB = measuredLUFS + 14.0) 기반 단방향 감쇠 볼륨 계산.
    /// CPU DSP 부하 0%, 클리핑 원천 차단.
    /// </summary>
    private void ApplyEffectiveVolume(double? loudnessDb)
    {
        double normalizeGain = 1.0;

        if (_normalizationEnabled &&
            loudnessDb is double db &&
            double.IsFinite(db) &&
            db > 0.0)
        {
            double clampedDb = Math.Clamp(db, 0.0, 30.0);
            normalizeGain = Math.Min(1.0, Math.Pow(10.0, -clampedDb / 20.0));
        }

        // 인간 청각 지각 곡선 (power 2.0) + 단방향 감쇠 게인 조합
        double perceptualUserVolume = _userSliderVolume * _userSliderVolume;
        _player.Volume = Math.Clamp(perceptualUserVolume * normalizeGain, 0.0, 1.0);
    }

    private static void ApplyDisplayMetadata(MediaPlaybackItem item, QueueTrackEntry entry)
    {
        var props = item.GetDisplayProperties();
        props.Type = MediaPlaybackType.Music; // 필수: 시스템 음악 세션 및 전원 정책 인식
        props.MusicProperties.Title = entry.Title;
        props.MusicProperties.Artist = entry.Artist;
        props.MusicProperties.AlbumTitle = entry.Album;

        if (!string.IsNullOrEmpty(entry.LocalThumbPath))
        {
            // 비동기 StorageFile 로드 후 ApplyDisplayProperties 재호출하거나 캐시 경로 활용
            _ = AttachLocalThumbnailAsync(item, entry.LocalThumbPath);
        }

        item.ApplyDisplayProperties(props);
    }

    private static async Task AttachLocalThumbnailAsync(MediaPlaybackItem item, string filePath)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(filePath).AsTask().ConfigureAwait(false);
            var props = item.GetDisplayProperties();
            props.Thumbnail = RandomAccessStreamReference.CreateFromFile(file);
            item.ApplyDisplayProperties(props);
        }
        catch
        {
            // 캐시 파일 누락 시 기본 아이콘 유지
        }
    }

    private static bool TryGetEntryId(MediaPlaybackItem item, out Guid entryId)
    {
        // MediaSource에서 커스텀 프로퍼티 또는 매핑 테이블로 EntryId 역조회
        if (item.Source.CustomProperties.TryGetValue("EntryId", out var obj) && obj is Guid g)
        {
            entryId = g;
            return true;
        }
        entryId = default;
        return false;
    }

    public void Dispose()
    {
        _playbackList.CurrentItemChanged -= OnCurrentItemChanged;
        _playbackList.ItemFailed -= OnItemFailed;
        _player.Source = null;

        foreach (var binder in _binders.Values)
            binder.Binding -= OnBinderBinding;
        _binders.Clear();

        foreach (var item in _playbackList.Items)
            item.Source.Dispose();
        _playbackList.Items.Clear();

        foreach (var stream in _activeStreams.Values)
            stream.Dispose();
        _activeStreams.Clear();
    }
}
```

> [!TIP]
> 위 `TryGetEntryId`가 즉시 동작하도록 `EnqueueTrack`에서 `source.CustomProperties["EntryId"] = entry.EntryId;`를 함께 기록해 두면 `MediaPlaybackItem` ↔ 도메인 `QueueTrackEntry` 매핑이 O(1)로 단순해진다(`MediaSource.CustomProperties`는 WinRT `ValueSet`으로 `Guid`/`string`을 네이티브 지원).

### 7.4 출력 장치 핫플러그 감시 (`DeviceWatcher` + `MediaDevice`) 및 분리 복구

```csharp
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;
using Windows.Media.Playback;

namespace Boombox.Playback.Devices;

public sealed class AudioOutputDeviceManager : IDisposable
{
    private readonly MediaPlayer _player;
    private readonly DeviceWatcher _watcher;
    private readonly ConcurrentDictionary<string, DeviceInformation> _devices = new();

    private string? _pinnedDeviceId; // null = Windows 기본 출력 장치 추종
    private bool _pauseOnDeviceDisconnect = true;

    public event Action? DevicesChanged;

    public AudioOutputDeviceManager(MediaPlayer player)
    {
        _player = player;
        _watcher = DeviceInformation.CreateWatcher(MediaDevice.GetAudioRenderSelector());

        // [필수] Added, Removed, Updated 3개 이벤트 모두 구독해야 초기 열거 이후 핫플러그 감지 가능
        _watcher.Added += OnDeviceAdded;
        _watcher.Updated += OnDeviceUpdated;
        _watcher.Removed += OnDeviceRemoved;
        _watcher.EnumerationCompleted += (_, _) => DevicesChanged?.Invoke();

        MediaDevice.DefaultAudioRenderDeviceChanged += OnDefaultRenderDeviceChanged;
        _player.MediaFailed += OnMediaFailed;

        _watcher.Start();
    }

    public void SelectSystemDefault()
    {
        _pinnedDeviceId = null;
        _player.AudioDevice = null;
    }

    public void SelectDevice(DeviceInformation device)
    {
        _pinnedDeviceId = device.Id;
        _player.AudioDevice = device;
    }

    private void OnDeviceAdded(DeviceWatcher sender, DeviceInformation args)
    {
        _devices[args.Id] = args;
        DevicesChanged?.Invoke();
    }

    private void OnDeviceUpdated(DeviceWatcher sender, DeviceInformationUpdate args)
    {
        if (_devices.TryGetValue(args.Id, out var existing))
        {
            existing.Update(args);
            DevicesChanged?.Invoke();
        }
    }

    private void OnDeviceRemoved(DeviceWatcher sender, DeviceInformationUpdate args)
    {
        _devices.TryRemove(args.Id, out _);
        DevicesChanged?.Invoke();

        if (_pinnedDeviceId is not null &&
            string.Equals(_pinnedDeviceId, args.Id, StringComparison.OrdinalIgnoreCase))
        {
            _ = HandlePinnedDeviceLostAsync(args.Id);
        }
    }

    private void OnDefaultRenderDeviceChanged(object sender, DefaultAudioRenderDeviceChangedEventArgs args)
    {
        if (args.Role != AudioDeviceRole.Default)
            return;

        // 시스템 기본 장치 추종 모드(_pinnedDeviceId == null)에서는 OS가 자동 전환하나 UI 표시는 갱신
        DevicesChanged?.Invoke();
    }

    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        // AUDCLNT_E_DEVICE_INVALIDATED (0x88890004) / MF_E_AUDIO_PLAYBACK_DEVICE_INVALIDATED (0xC00D4E86)
        int hr = args.ExtendedErrorCode?.HResult ?? 0;
        if (hr is unchecked((int)0x88890004) or unchecked((int)0xC00D4E86))
        {
            _ = RecoverAudioPipelineOnDefaultDeviceAsync();
        }
    }

    private async Task HandlePinnedDeviceLostAsync(string lostDeviceId)
    {
        // 블루투스 A2DP/HFP 일시 재열거 필터링을 위한 300ms 디바운스
        await Task.Delay(300).ConfigureAwait(false);
        if (_devices.ContainsKey(lostDeviceId))
            return;

        if (_pauseOnDeviceDisconnect &&
            _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
        {
            _player.Pause();
        }

        _pinnedDeviceId = null;
        _player.AudioDevice = null; // 시스템 기본 장치로 안전 폴백
    }

    private Task RecoverAudioPipelineOnDefaultDeviceAsync()
    {
        var savedPosition = _player.PlaybackSession.Position;
        var wasPlaying = _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;

        _pinnedDeviceId = null;
        _player.AudioDevice = null;

        var src = _player.Source;
        if (src is not null)
        {
            _player.Source = null;
            _player.Source = src;
            _player.PlaybackSession.Position = savedPosition;

            if (wasPlaying && !_pauseOnDeviceDisconnect)
                _player.Play();
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        MediaDevice.DefaultAudioRenderDeviceChanged -= OnDefaultRenderDeviceChanged;
        _player.MediaFailed -= OnMediaFailed;

        if (_watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
            _watcher.Stop();
    }
}
```

### 7.5 SMTC 하이브리드 오버라이드 & 백그라운드 무음 토스트 알림

```csharp
using System;
using System.Threading.Tasks;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Windows.Media.Playback;

namespace Boombox.Playback.Integration;

public sealed class SmtcAndNotificationBridge : IDisposable
{
    private readonly MediaPlayer _player;
    private readonly Func<Task<bool>> _tryExtendRadioQueueAsync;
    private readonly Func<bool> _isWindowHidden;

    public SmtcAndNotificationBridge(
        MediaPlayer player,
        Func<Task<bool>> tryExtendRadioQueueAsync,
        Func<bool> isWindowHidden)
    {
        _player = player;
        _tryExtendRadioQueueAsync = tryExtendRadioQueueAsync;
        _isWindowHidden = isWindowHidden;

        var cmd = _player.CommandManager;
        cmd.IsEnabled = true; // 자동 SMTC + Timeline 동기화 유지
        cmd.PreviousBehavior.EnablingRule = MediaCommandEnablingRule.Always;
        cmd.NextBehavior.EnablingRule = MediaCommandEnablingRule.Auto;

        cmd.PreviousReceived += OnPreviousReceived;
        cmd.NextReceived += OnNextReceived;
    }

    private void OnPreviousReceived(
        MediaPlaybackCommandManager sender,
        MediaPlaybackCommandManagerPreviousReceivedEventArgs args)
    {
        // Smart Previous: 3초 이상 재생 시 이전 트랙 대신 현재 트랙 0:00으로 되감기
        if (sender.MediaPlayer.PlaybackSession.Position > TimeSpan.FromSeconds(3))
        {
            args.Handled = true;
            sender.MediaPlayer.PlaybackSession.Position = TimeSpan.Zero;
        }
    }

    private async void OnNextReceived(
        MediaPlaybackCommandManager sender,
        MediaPlaybackCommandManagerNextReceivedEventArgs args)
    {
        if (sender.MediaPlayer.Source is not MediaPlaybackList list)
            return;

        // 마지막 곡에서 다음 곡 요청 시 라디오 큐 자동 확장
        if (list.CurrentItemIndex + 1 >= (uint)list.Items.Count)
        {
            var deferral = args.GetDeferral();
            try
            {
                bool extended = await _tryExtendRadioQueueAsync().ConfigureAwait(false);
                if (extended && !args.Handled)
                {
                    args.Handled = true;
                    list.MoveNext();
                }
            }
            finally
            {
                deferral.Complete();
            }
        }
    }

    /// <summary>
    /// 2단계 초절전(UI 언로드) 상태에서도 MTA 스레드에서 직접 호출 가능한 백그라운드 곡 변경 토스트.
    /// </summary>
    public void ShowBackgroundTrackToastIfHidden(string title, string artist, string? localThumbPath)
    {
        if (!_isWindowHidden())
            return;

        var builder = new AppNotificationBuilder()
            .AddText(title)
            .AddText(artist)
            .MuteAudio()                  // 음악 재생 방해 금지
            .SetTag("now-playing")        // 이전 트랙 알림을 덮어쓰기 (알림센터 누적 방지)
            .SetGroup("playback");

        if (!string.IsNullOrEmpty(localThumbPath))
        {
            builder.SetAppLogoOverride(new Uri(localThumbPath));
        }

        AppNotificationManager.Default.Show(builder.BuildNotification());
    }

    public void Dispose()
    {
        _player.CommandManager.PreviousReceived -= OnPreviousReceived;
        _player.CommandManager.NextReceived -= OnNextReceived;
    }
}
```

### 7.6 작업 표시줄 썸네일 툴바 (`ITaskbarList3` + `CsWin32`)

```csharp
using System;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Boombox.Desktop.Taskbar;

public sealed unsafe class TaskbarThumbnailToolbar : IDisposable
{
    private const uint IdPrev = 1001;
    private const uint IdPlayPause = 1002;
    private const uint IdNext = 1003;
    private const uint ThbnClicked = 0x1800;
    private const nuint SubclassId = 0x424F4F4D; // "BOOM"

    private readonly HWND _hwnd;
    private readonly uint _taskbarCreatedMsg;
    private readonly SUBCLASSPROC _subclassProc; // GC 수집 방지 강참조
    private readonly Action<uint> _onCommand;

    private readonly HICON _prevIcon;
    private readonly HICON _playIcon;
    private readonly HICON _pauseIcon;
    private readonly HICON _nextIcon;
    private ITaskbarList3* _taskbarList;
    private bool _isReady;

    public TaskbarThumbnailToolbar(
        nint hwnd,
        HICON prevIcon,
        HICON playIcon,
        HICON pauseIcon,
        HICON nextIcon,
        Action<uint> onCommand)
    {
        _hwnd = new HWND(hwnd);
        _prevIcon = prevIcon;
        _playIcon = playIcon;
        _pauseIcon = pauseIcon;
        _nextIcon = nextIcon;
        _onCommand = onCommand;
        _taskbarCreatedMsg = PInvoke.RegisterWindowMessage("TaskbarButtonCreated");
        _subclassProc = WindowSubclassProc;

        PInvoke.SetWindowSubclass(_hwnd, _subclassProc, SubclassId, 0);
    }

    public void OnWindowHiddenToTray() => _isReady = false;

    public void UpdatePlaybackState(bool isPlaying, string tipText)
    {
        if (!_isReady || _taskbarList is null)
            return;

        THUMBBUTTON btn = default;
        btn.dwMask = THUMBBUTTONMASK.THB_ICON | THUMBBUTTONMASK.THB_TOOLTIP | THUMBBUTTONMASK.THB_FLAGS;
        btn.iId = IdPlayPause;
        btn.hIcon = isPlaying ? _pauseIcon : _playIcon;
        btn.dwFlags = THUMBBUTTONFLAGS.THBF_ENABLED;
        CopyTooltip(tipText, btn.szTip.AsSpan());

        _taskbarList->ThumbBarUpdateButtons(_hwnd, 1, &btn);
    }

    private LRESULT WindowSubclassProc(
        HWND hWnd, uint uMsg, WPARAM wParam, LPARAM lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (uMsg == _taskbarCreatedMsg)
        {
            InitializeToolbarButtons();
        }
        else if (uMsg == PInvoke.WM_COMMAND)
        {
            uint hiWord = ((uint)wParam.Value >> 16) & 0xFFFF;
            uint loWord = (uint)wParam.Value & 0xFFFF;
            if (hiWord == ThbnClicked && loWord is IdPrev or IdPlayPause or IdNext)
            {
                _onCommand(loWord);
                return new LRESULT(0);
            }
        }
        else if (uMsg == PInvoke.WM_NCDESTROY)
        {
            Dispose();
        }

        return PInvoke.DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void InitializeToolbarButtons()
    {
        if (_taskbarList is null)
        {
            Guid clsid = PInvoke.CLSID_TaskbarList;
            Guid iid = ITaskbarList3.IID_Guid;
            void* ppv = null;

            HRESULT hr = PInvoke.CoCreateInstance(
                &clsid, null, CLSCTX.CLSCTX_INPROC_SERVER, &iid, &ppv);
            if (hr.Failed || ppv is null)
                return;

            _taskbarList = (ITaskbarList3*)ppv;
            if (_taskbarList->HrInit().Failed)
                return;
        }

        Span<THUMBBUTTON> buttons = stackalloc THUMBBUTTON[3];
        buttons[0] = CreateButton(IdPrev, _prevIcon, "이전 트랙");
        buttons[1] = CreateButton(IdPlayPause, _playIcon, "재생 / 일시정지");
        buttons[2] = CreateButton(IdNext, _nextIcon, "다음 트랙");

        fixed (THUMBBUTTON* pButtons = buttons)
        {
            if (_taskbarList->ThumbBarAddButtons(_hwnd, 3, pButtons).Succeeded)
                _isReady = true;
        }
    }

    private static THUMBBUTTON CreateButton(uint id, HICON icon, string tooltip)
    {
        THUMBBUTTON btn = default;
        btn.dwMask = THUMBBUTTONMASK.THB_ICON | THUMBBUTTONMASK.THB_FLAGS | THUMBBUTTONMASK.THB_TOOLTIP;
        btn.iId = id;
        btn.hIcon = icon;
        btn.dwFlags = THUMBBUTTONFLAGS.THBF_ENABLED;
        CopyTooltip(tooltip, btn.szTip.AsSpan());
        return btn;
    }

    private static void CopyTooltip(string text, Span<char> dest)
    {
        int len = Math.Min(text.Length, dest.Length - 1);
        text.AsSpan(0, len).CopyTo(dest);
        dest[len] = '\0';
    }

    public void Dispose()
    {
        _isReady = false;
        PInvoke.RemoveWindowSubclass(_hwnd, _subclassProc, SubclassId);
        if (_taskbarList is not null)
        {
            _taskbarList->Release();
            _taskbarList = null;
        }
    }
}
```

---

## 8. 엣지 케이스, 장애 복구 및 메모리·AOT 체크리스트

### 8.1 주요 엣지 케이스 및 장애 복구 매트릭스

| 시나리오 | 원인 / 현상 | Boombox 대응 정책 |
| :--- | :--- | :--- |
| **일시정지 후 6시간 뒤 재개** | `googlevideo` 스트림 URL 만료로 HTTP `403` / `410` 반환 | `CachingStreamBacking`이 `403/410` 감지 → `_refreshLock` 직렬화 후 `IStreamResolver(forceRefresh: true)`로 URL 투명 교체 및 동일 Range 재요청 |
| **네트워크 일시 단절 (Wi-Fi 전환 / 절전 복귀)** | 진행 중 Range 요청 `HttpRequestException` / 타임아웃 | 지수 백오프 3회 재시도(0.5s, 1.5s, 3s) + 이미 캐시된 청크 구간은 무중단 재생. 미복구 시 버퍼링 상태 표시 및 네트워크 복귀(`NetworkInformation.NetworkStatusChanged`) 시 자동 재개 |
| **오프라인 전환 중 대기열 재생** | 네트워크 미연결 상태에서 온라인 곡으로 이동 | `ThreeTierStreamResolver`가 Tier 1(오프라인) → Tier 2(완전 캐시) 우선 확인, 둘 다 미스 시 해당 항목 건너뛰고 오프라인 가능 곡만 연속 재생(옵션) 또는 명확한 오프라인 배너 표시 |
| **단일 곡 반복 vs 전체 목록 반복** | `MediaPlaybackList.AutoRepeatEnabled`는 **목록 전체 반복** | 단일 곡 반복(Repeat One)은 **`MediaPlayer.IsLoopingEnabled = true`**로, 전체 목록 반복(Repeat All)은 **`MediaPlaybackList.AutoRepeatEnabled = true`**로 상호 배타 설정 |
| **절전(Modern Standby) / 최대절전 복귀** | 네트워크 소켓·오디오 세션 무효화 | `SystemEvents.PowerModeChanged` (`PowerModes.Resume`) 수신 시 `ExpiresAtUtc` 즉시 재검사 및 오디오 엔드포인트 상태 확인 |
| **WebM/Opus 런타임 코덱 제거** | 앱 실행 중 사용자가 Store에서 Web Media Extensions 제거 | `ItemFailed` (`SourceNotSupported`) 시 `CodecCapabilityDetector.DowngradeOpusSupport()` 후 AAC(`itag 141`/`140`)로 즉시 재바인딩 |
| **`explorer.exe` 크래시 및 재시작** | 작업 표시줄 썸네일 툴바 및 트레이 아이콘 소실 | `TaskbarButtonCreated` 메시지 재수신 시 `ITaskbarList3` 툴바 및 트레이 아이콘 자동 재등록 |
| **Windows 11 포커스/방해 금지 모드** | 백그라운드 곡 변경 토스트 알림 과다 노출 우려 | 토스트는 항상 `.MuteAudio()` + 고정 `Tag("now-playing")` 덮어쓰기 적용, 설정에서 토글 가능(기본: 창이 숨겨졌을 때만 표시) |

### 8.2 메모리 관리 및 NativeAOT 체크리스트

> **Phase 5 확정 (NativeAOT 기본 배포)**: 5회 실측 벤치마크(R2R → NativeAOT 중앙값) 결과 시작 시간 2–3× 단축(창 표시 `836 → 265 ms`, 셸 표시 `1032 → 435 ms`, `--play-query`→재생 `1634 → 1118 ms`, 복호화 워밍업 `162 → 57 ms`, 곡당 복호화 `125 → 43 ms`), Working Set 15–45% 절감(홈 유휴 `166.7/248.7 → 162.8/213.7 MB`, 트레이 2단계 `142.0/36.4 → 142.9/19.8 MB`, 재생 중 `164.0/246.9 → 155.7/204.5 MB`), 페이로드·패키지 절반 이하 축소(런타임 `61.9 MB/89개 → 33.5 MB/8개`, MSIX `62.4 → 13.8 MB`)가 확인되어 **Release 기본 프로필을 NativeAOT로 확정**했다.
> - **빌드/패키징**: 기본 NativeAOT는 `dotnet publish -c Release -r win-x64`(또는 `-r win-arm64`), `winapp run boombox.csproj --aot -c Release --arch x64`, `winapp package boombox.csproj -c Release --arch x64`. ReadyToRun 폴백은 `-p:BoomboxAot=false`(또는 `winapp`에 `-p BoomboxAot=false`). Debug(`dotnet build -c Debug -p:Platform=x64`)는 프레임워크 종속 JIT를 유지한다.
> - **경고 상태**: 앱 코드(`Boombox`·`CsWinRT1028`) 및 `dotnet build` Debug/Release 경고는 0건. NativeAOT 게시 시 서드파티 `Jint` CLR 인터롭 경로의 ILC 경고 110건(`IL2xxx` 91건, `IL3050` 19건)만 발생하며 `AllowClr` 비활성화 상태로 런타임 무해하다.

- [x] **CsWinRT 정적 노출 검증**: `IRandomAccessStream`, `IInputStream` 구현 클래스의 `partial` + `[GeneratedWinRTExposedType]` 및 모든 `IDisposable` 클래스의 `partial` 선언 완료 (`CsWinRTAotWarningLevel=2` 경고 0건).
- [ ] **`IBuffer.Length` 설정 누락 금지**: `ReadAsync` 내부에서 `CopyTo` 호출 후 반드시 `buffer.Length = (uint)bytesRead;`를 설정했는지 단위 테스트 검증.
- [ ] **참조 카운팅 누수 검증**: `CachingRandomAccessStream.CloneStream()`과 `GetInputStreamAt()`이 생성한 모든 인스턴스가 Media Foundation 종료 시 `Dispose()`되어 `_refCount == 0`에 도달하는지 디버그 카운터로 검증.
- [ ] **`MediaPlaybackList` 윈도우 정리**: `MaxPlayedItemsToKeepOpen = 1` 설정 + `CurrentItemChanged` 슬라이딩 윈도우 `Source.Reset()` 동작으로 500곡 연속 재생 후 워킹셋이 증가하지 않는지 프로파일링(Windows Performance Analyzer / dotMemory).
- [ ] **`ArrayPool<byte>` 대여·반납 짝 맞춤**: `try / finally`로 예외·취소 시에도 100% `Return` 보장 (LOH 단편화 방지).
- [ ] **COM 포인터 / `SafeFileHandle` / `SUBCLASSPROC` 수명**: `ITaskbarList3*`의 `Release()`, `SafeFileHandle`의 `Dispose()`, `SetWindowSubclass` 콜백의 강참조 유지 및 `RemoveWindowSubclass` 해제.
- [x] **2단계 절전 워킹셋 목표 확인**: Phase 5 벤치마크 실측 결과 트레이 Stage 2 Working Set **19.8 MB** (Private 142.9 MB; R2R 36.4 MB 대비 45% 절감) 달성.

---

## 9. 참고 자료 (공식 문서 및 기술 레퍼런스)

- **Windows App SDK / WinUI 3 미디어 재생 개요**: [Media playback (Microsoft Learn)](https://learn.microsoft.com/windows/apps/develop/media-playback/media-playback)
- **`MediaPlayer` API 및 사용 가이드**: [Play audio and video with MediaPlayer](https://learn.microsoft.com/windows/apps/develop/media-playback/play-audio-and-video-with-mediaplayer) · [MediaPlayer Class](https://learn.microsoft.com/uwp/api/windows.media.playback.mediaplayer)
- **`MediaSource`, `MediaBinder`, `MediaPlaybackList` (갭리스·지연 바인딩)**: [Media items, playlists, and tracks](https://learn.microsoft.com/windows/apps/develop/media-playback/media-playback-with-mediasource) · [MediaPlaybackList.MaxPrefetchTime](https://learn.microsoft.com/uwp/api/windows.media.playback.mediaplaybacklist.maxprefetchtime) · [MediaPlaybackList.MaxPlayedItemsToKeepOpen](https://learn.microsoft.com/uwp/api/windows.media.playback.mediaplaybacklist.maxplayeditemstokeepopen) · [MediaSource.Reset](https://learn.microsoft.com/uwp/api/windows.media.core.mediasource.reset)
- **WinRT 스트림 계약 (`IRandomAccessStream` / `IInputStream` / `WindowsRuntimeBufferExtensions`)**: [IRandomAccessStream.CloneStream](https://learn.microsoft.com/uwp/api/windows.storage.streams.irandomaccessstream.clonestream) · [IRandomAccessStream.Seek](https://learn.microsoft.com/uwp/api/windows.storage.streams.irandomaccessstream.seek) · [IInputStream.ReadAsync](https://learn.microsoft.com/uwp/api/windows.storage.streams.iinputstream.readasync) · [WindowsRuntimeBufferExtensions.CopyTo](https://learn.microsoft.com/dotnet/api/system.runtime.interopservices.windowsruntime.windowsruntimebufferextensions.copyto) · [AsyncInfo.Run](https://learn.microsoft.com/dotnet/api/system.runtime.interopservices.windowsruntime.asyncinfo.run)
- **코덱 가용성 조회 (`CodecQuery` / `CodecSubtypes`)**: [Supported codecs](https://learn.microsoft.com/windows/apps/develop/media-authoring-processing/supported-codecs) · [Query for codecs installed on a device](https://learn.microsoft.com/windows/apps/develop/media-authoring-processing/codec-query) · [CodecSubtypes.AudioFormatOpus](https://learn.microsoft.com/uwp/api/windows.media.core.codecsubtypes.audioformatopus)
- **오디오 출력 장치 및 상태 감시**: [MediaPlayer.AudioDevice](https://learn.microsoft.com/uwp/api/windows.media.playback.mediaplayer.audiodevice) · [MediaDevice.GetAudioRenderSelector](https://learn.microsoft.com/uwp/api/windows.media.devices.mediadevice.getaudiorenderselector) · [DeviceWatcher Class](https://learn.microsoft.com/uwp/api/windows.devices.enumeration.devicewatcher) · [Detect and respond to audio state changes (AudioStateMonitor)](https://learn.microsoft.com/windows/apps/develop/media-authoring-processing/detect-and-respond-to-audio-state-changes)
- **SMTC 통합**: [Integrate with the System Media Transport Controls](https://learn.microsoft.com/windows/apps/develop/media-playback/integrate-with-systemmediatransportcontrols) · [Manual control of the System Media Transport Controls](https://learn.microsoft.com/windows/apps/develop/media-playback/system-media-transport-controls)
- **작업 표시줄 썸네일 툴바 (`ITaskbarList3`)**: [Taskbar Extensions — Thumbnail Toolbars](https://learn.microsoft.com/windows/win32/shell/taskbar-extensions#thumbnail-toolbars) · [ITaskbarList3::ThumbBarAddButtons](https://learn.microsoft.com/windows/win32/api/shobjidl_core/nf-shobjidl_core-itaskbarlist3-thumbbaraddbuttons) · [THUMBBUTTON](https://learn.microsoft.com/windows/win32/api/shobjidl_core/ns-shobjidl_core-thumbbutton)
- **Windows App SDK 앱 알림 (`AppNotificationManager`)**: [Quickstart: App notifications](https://learn.microsoft.com/windows/apps/develop/notifications/app-notifications/app-notifications-quickstart) · [AppNotificationBuilder.MuteAudio](https://learn.microsoft.com/windows/windows-app-sdk/api/winrt/microsoft.windows.appnotifications.builder.appnotificationbuilder.muteaudio) · [AppNotificationBuilder.SetTag](https://learn.microsoft.com/windows/windows-app-sdk/api/winrt/microsoft.windows.appnotifications.builder.appnotificationbuilder.settag)
- **CsWinRT NativeAOT 노출 타입**: [CsWinRT AOT Optimization & GeneratedWinRTExposedType (GitHub: microsoft/CsWinRT)](https://github.com/microsoft/CsWinRT)
