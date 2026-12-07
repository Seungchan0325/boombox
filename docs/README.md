# Boombox 기술 설계 문서 인덱스

Windows 11 네이티브(WinUI 3 + C#) YouTube Music 클라이언트 **Boombox Deck**(프로젝트/바이너리명 `boombox`)의 아키텍처 및 핵심 기술 명세 모음입니다.

---

## 문서 목록

| 문서 | 핵심 범위 | 대상 네임스페이스 (`boombox.csproj`) |
| :--- | :--- | :--- |
| **[00-design-spec.md](./00-design-spec.md)** | 제품 목표, WinUI 3 + MSIX + Windows 11 22H2+ 제약, v1 기능 범위, 2단계 초절전 정책 등 전체 합의 기준 | 전체 |
| **[01-innertube-api.md](./01-innertube-api.md)** | `WEB_REMIX` 프로토콜, v1 전체 읽기/쓰기 엔드포인트, 가사(YTM + LRCLIB 300 ms 헤지 조회 및 비음원 영상 제한), `IStreamResolver`, `base.js` C# 복호화(`Acornima` + `Jint`), 2025–2026 PO Token & SABR 대응 | `Boombox.InnerTube` |
| **[02-native-playback.md](./02-native-playback.md)** | `Windows.Media.Playback.MediaPlayer`(Media Foundation), CsWinRT `CachingRandomAccessStream`, 3계층(오프라인/LRU 캐시/HTTP Range) 스트리밍, 2항목 `MediaPlaybackList` 선행 프리페치 갭리스, `CodecQuery`, `loudnessDb` 평준화, SMTC·`ITaskbarList3`·2단계 초절전 백그라운드 재생 | `Boombox.Playback`, `Boombox.Integration` |
| **[03-authentication.md](./03-authentication.md)** | 일회성 WebView2 로그인 & `BrowserProcessExited` Zero Residual RAM 회수, `SAPISIDHASH`/`_u` 서명, Windows DPAPI(`LOCAL=user`) 암호화 저장소, 2025–2026 `PSIDTS` 쿠키 로테이션, PO 토큰 헤드리스 WebView2 쿠키 역수집(Write-back), YouTube Premium 2중 검증 | `Boombox.Auth` |
| **[04-app-architecture.md](./04-app-architecture.md)** | 루트 단일 프로젝트(`boombox.csproj`) 폴더·네임스페이스·DI 아키텍처, `Program.cs` 단일 인스턴스/StartupTask, SQLite v4 스키마·오프라인 참조 카운팅, Fluent 2 UI/UX·Compact Overlay 단일 창 전환·이미지 디코드 예산, 2단계 초절전 상태 머신 및 Phase 1–5 구현·`winapp` 검증 로드맵 | `Boombox.Core`, `Boombox.Storage`, `Boombox.ViewModels`, `Boombox.Views`, `Boombox.Integration` |
| **[store/](./store/submission-checklist.md)** | Microsoft Store 제출 체크리스트(`submission-checklist.md`), 정책 검토(`policy-review.md`), 개인정보 처리방침(`privacy-policy.md`), 한/영 스토어 등록 초안(`listing.md`) | Store 배포/심사 문서 |

---

## 문서 간 통합 인터페이스 계약 (`Boombox.Core`)

세 기술 문서가 교차하는 지점의 공통 계약은 `Boombox.Core`에 아래와 같이 단일 이름으로 통합 정의합니다.

| 계약 (Interface / DTO) | 제공 모듈 | 소비 모듈 | 통합 합의 규칙 |
| :--- | :--- | :--- | :--- |
| `IAuthSessionProvider` (`01`의 `IAuthProvider` + `03`의 `AuthSessionManager`) | `Boombox.Auth` (`03`) | `Boombox.InnerTube` (`01`) | `InnerTubeAuthHandler` (`DelegatingHandler`, `SocketsHttpHandler.UseCookies = false`)가 쿠키/`SAPISIDHASH` 헤더를 주입하고 응답 `Set-Cookie` 로테이션을 원자적으로 병합 |
| `IPoTokenProvider` (`01` · `03`) | `Boombox.Auth` (`03`, `AuthenticatedEphemeralWebViewRunner`) | `Boombox.InnerTube` (`01`, `IStreamResolver`) | 헤드리스 `HWND_MESSAGE` WebView2에 쿠키 주입 → BotGuard PO Token 발급 → **종료 전 회전 쿠키 역수집(Write-back)** → `BrowserProcessExited` 대기 및 임시 UDF 삭제 |
| `IStreamResolver` & `ResolvedAudioStream` (`01`의 `ResolvedAudioStream` = `02`의 `ResolvedStreamInfo`) | `Boombox.InnerTube` (`01`) | `Boombox.Playback` (`02`, `ThreeTierStreamResolver` / `CachingRandomAccessStream`) | `VideoId`, `Itag`, `MimeType`, `ContentLength`, `InitRange`, `IndexRange`, `LoudnessDb`, `ExpiresAtUtc` 및 스트림 소스 유니온(`DirectHttp` / `LocalFile` / 향후 `SabrUmp`) 포함. 선행 URL 갱신 마진은 **만료 15분 전**으로 통일 |
| `AudioFormatPriority` (`CodecCapabilityProbe` 연계) | `Boombox.InnerTube.Streaming`, `Boombox.Playback` (`01`, `02`) | `Boombox.InnerTube`, `Boombox.Playback` | 기동 시 `CodecQuery` 결과로 Opus 가용성 결정. Media Foundation이 YouTube 단편화 MP4 AAC(`141`/`140`/`139`) 재생 직후 즉시 EOF를 내는 한계 때문에 설정의 코덱 우선순위 선택은 제거되었으며, Opus 지원 PC에서는 **항상 Opus 전순위 → AAC 폴백**(`High: 774→251→250→249→141→140→139`, `Normal: 251→250→249→140→139`, `Low: 250→249→251→139→140`)을 사용하고, Opus 미지원 환경에서만 AAC(`141`/`140`/`139`) 사용 |
| `IPremiumEntitlementVerifier` | `Boombox.Auth` (`03`) | `Boombox.App` | `account/account_menu` + `FEmusic_home` 2중 판정 + 12시간 온라인 캐시 + 오프라인 7일 유예 |

---

## 구현 전 반드시 유의할 핵심 리스크 Top 5

1. **`FEmusic_liked_videos` 절단 버그** (`01`): 상위 ~13곡만 반환하므로 전체 좋아요 목록 및 오프라인 동기화에는 반드시 **`browseId: "VLLM"`** 사용.
2. **2025–2026 SABR(UMP) 전환 추세** (`01`): `adaptiveFormats` 직접 URL 없이 `serverAbrStreamingUrl`만 내려오는 실험 계정에 대비해 `IStreamResolver`와 스트림 소스 타입을 전략 패턴으로 격리.
3. **CsWinRT `IRandomAccessStream` 함정** (`02`): `.AsRandomAccessStream()`은 `CloneStream()`에서 `NotSupportedException` 발생 → `[GeneratedWinRTExposedType]` 기반 직접 구현 필수, `CopyTo` 후 **`buffer.Length` 수동 갱신 필수**.
4. **WinUI 3 WinRT `CoreWebView2Cookie.Expires` & 쿠키 역수집** (`03`): WinUI 3 프로젝션의 `Expires`는 `DateTime`이 아닌 **`double`(Unix 초, 세션 쿠키 `-1.0`)**. 또한 PO Token용 헤드리스 WebView2 종료 직전 회전된 `PSIDTS` 쿠키를 회수해 병합하지 않으면 C# `HttpClient` 세션이 깨짐.
5. **NativeAOT 기본 채택 및 `Jint` ILC 경고 관리** (`01` · `00` · `02`): Phase 5 벤치마크(5회 중앙값 — 시작 2–3× 단축, `--play-query`→재생 `1634 → 1118 ms`, Working Set 15–45% 절감, 런타임 `61.9 → 33.5 MB`, MSIX `62.4 → 13.8 MB`)에 따라 **Release 기본 배포를 NativeAOT로 확정**(`-p:BoomboxAot=false`로 R2R 폴백 유지). 앱 코드 및 `CsWinRT1028` 경고는 0건이며, NativeAOT 게시 시 서드파티 `Jint` CLR 인터롭 경로의 ILC 경고 110건(`AllowClr` 비활성화로 런타임 무해)만 남음.
