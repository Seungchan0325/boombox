# Boombox 인증 및 세션 아키텍처 설계서

- **문서 ID**: `03-authentication.md`
- **상위 명세**: [`00-design-spec.md`](00-design-spec.md)
- **연계 문서**: [01-innertube-api.md](./01-innertube-api.md) (InnerTube 프로토콜 · PO 토큰 발급 연계), [02-native-playback.md](./02-native-playback.md) (네이티브 오디오 재생 · 2단계 초절전)
- **타겟 플랫폼**: Windows 11 22H2 (Build 22621+) · WinUI 3 (Windows App SDK) · .NET 11 · MSIX (`x64` / `ARM64`)
- **계정 정책**: Google 로그인 필수 + YouTube Premium 구독 필수 (단일 기본 계정 고정, 브랜드 계정 전환 미지원)

> [!WARNING]
> **비공개 InnerTube 리버스 엔지니어링 영역 격리 원칙**
> YouTube Music의 `SAPISIDHASH` 접미사(`_u`), 쿠키 이름/회전 규칙(`__Secure-1PSIDTS`/`__Secure-3PSIDTS`), PO 토큰(BotGuard) 바인딩, Premium 검증 신호(`account/account_menu`, `FEmusic_home`, `itag 141`/`774`)는 Google의 비공개 내부 프로토콜에 기반하며 사전 예고 없이 변경될 수 있습니다.
> Boombox는 이러한 변동 가능 영역을 `IAuthHeaderGenerator`, `ICookieJar`, `IEphemeralWebViewBridge`, `IPremiumVerifier` 인터페이스 뒤에 철저히 격리하여, 프로토콜 변경 시 최소 단위 모듈 교체만으로 대응할 수 있도록 설계합니다.

---

## 1. 인증 전략 개요

### 1.1 왜 OAuth TV Device Flow 대신 일회성 WebView2 기반 `WEB_REMIX` 쿠키 인증인가?

YouTube Music 비공식 클라이언트 생태계에는 크게 **OAuth 2.0 TV Device Flow** 방식과 **브라우저 쿠키 기반 `WEB_REMIX` 세션** 방식이 존재합니다. Boombox는 2024~2026년 Google 정책 변화와 `00-design-spec.md`의 요구사항을 종합 검토하여 **일회성(Ephemeral) WebView2 기반 `WEB_REMIX` 쿠키 인증**을 채택합니다.

| 비교 항목 | OAuth 2.0 TV Device Flow (`TVHTML5`) | 일회성 WebView2 `WEB_REMIX` 쿠키 인증 (Boombox 채택) |
| :--- | :--- | :--- |
| **OAuth Client ID 관리** | Google Cloud Console에서 `TVs and Limited Input devices` 전용 Client ID 발급 필수. 공용 ID는 빈번히 차단·할당량 초과되며, 일반 사용자에게 직접 발급을 요구할 수 없음 | **별도 OAuth Client ID/Secret 불필요**. 표준 Chromium/Edge WebView2로 Google 공식 로그인 수행 |
| **2024~2026 안정성** | Google이 TV Device Flow 검증을 강화하면서 `400 Bad Request`, `refresh_token_expires_in` 조기 만료, 비공식 클라이언트 차단이 반복 발생 | 표준 웹 클라이언트(`music.youtube.com`)와 동일한 프로토콜. 단, `Set-Cookie` 로테이션(`PSIDTS`) 자동 추적이 필수 |
| **API 기능 범위 (`v1`)** | `TVHTML5` 클라이언트는 재생목록 순서 변경, 일부 보관함 편집, 개인화 홈/탐색 섹션 등 `WEB_REMIX` 전용 기능이 누락되거나 스키마가 상이 | 홈, 탐색, 검색, 보관함, 좋아요, 재생 기록 동기화, 재생목록 생성·편집·순서 변경, 아티스트 구독 등 **v1 전체 기능 100% 대응** |
| **2FA / Passkey 지원** | 기기 코드 입력 후 별도 기기에서 승인 필요 | Windows 11 네이티브 **Windows Hello Passkey (FIDO2/WebAuthn)**, Google Prompt, 보안 키 즉시 지원 |
| **PO 토큰(BotGuard) 연계** | TV 클라이언트 OAuth 토큰과 웹 BotGuard PO 토큰 간 컨텍스트 불일치 발생 가능 | 저장된 쿠키를 일시적 헤드리스 WebView2에 주입해 **동일 세션 바인딩 PO 토큰** 발급 가능 |
| **메모리 점유 (Zero Residual RAM)** | WebView2 미사용 (0 MB) | 로그인·PO 토큰 발급 순간에만 띄우고 `BrowserProcessExited`까지 완전 종료 → **평시 상주 RAM 0 MB** |
| **쿠키 로테이션 간섭** | 해당 없음 | 사용자의 일상 브라우저와 분리된 **독립 로그인 세션**이므로, 일상 브라우저의 `RotateCookies`가 Boombox 쿠키를 무효화하는 문제(`yt-dlp` 대표 장애 원인)를 원천 차단 |

### 1.2 전체 인증 · 쿠키 갱신 · PO 토큰 연계 시퀀스

```mermaid
sequenceDiagram
    autonumber
    actor User as "사용자"
    participant App as "Boombox App (WinUI 3)"
    participant LoginWV as "일회성 로그인 WebView2"
    participant Store as "DpapiSessionStore (LocalFolder)"
    participant Http as "InnerTubeClient + AuthHandler"
    participant PoWV as "헤드리스 PO WebView2 (HWND_MESSAGE)"
    participant YTM as "Google / YouTube Music"

    rect rgb(235, 245, 255)
        Note over User, YTM: Phase 1 — 최초 로그인 & Zero Residual RAM 회수
        User->>App: 로그인 시작 클릭
        App->>LoginWV: 격리 UDF + InPrivate로 로그인 창 생성
        LoginWV->>YTM: music.youtube.com / accounts.google.com 이동
        User->>LoginWV: Google 계정 인증 (2FA / Passkey)
        YTM-->>LoginWV: 인증 쿠키 발급 & music.youtube.com 리다이렉트
        LoginWV->>App: URL + 필수 쿠키 + ytcfg (DATASYNC_ID) 검증 완료
        App->>LoginWV: GetCookiesAsync (도메인별 추출)
        App->>LoginWV: 이벤트 해제 -> Close() -> BrowserProcessExited 대기
        App->>App: 임시 UserDataFolder 재귀 삭제 (RAM 0 MB)
    end

    rect rgb(240, 255, 240)
        Note over App, YTM: Phase 2 — YouTube Premium 필수 검증 & 영속화
        App->>Http: 임시 메모리 세션으로 account_menu + FEmusic_home 호출
        Http->>YTM: Authorization (SAPISIDHASH) + Cookie 전송
        YTM-->>Http: 계정 메뉴 / 홈 / (필요 시 player itag 774/141) 응답
        alt Premium 확인 성공
            App->>Store: Source Gen JSON -> DPAPI 암호화 -> 원자적 파일 교체
            App->>User: 메인 UI 진입
        else 미구독 계정
            App->>App: 메모리 쿠키 즉시 소거 (디스크 미저장)
            App->>User: Premium 필수 안내 및 진입 차단
        end
    end

    rect rgb(255, 250, 235)
        Note over App, YTM: Phase 3 — 일반 API 호출 & 2025-2026 쿠키 자동 로테이션
        App->>Http: InnerTube API 요청 (browse / search / next / player)
        Http->>Http: SAPISIDHASH / 1PHASH / 3PHASH 계산 및 헤더 주입
        Http->>YTM: HTTPS POST (UseCookies=false, 수동 Cookie 제어)
        YTM-->>Http: 응답 + Set-Cookie (__Secure-1PSIDTS / 3PSIDTS / SIDCC)
        Http->>Store: 변경된 쿠키 병합 후 디바운스 DPAPI 원자적 저장
    end

    rect rgb(245, 240, 255)
        Note over App, YTM: Phase 4 — PO 토큰 발급 연계 (01-innertube-api.md)
        Http->>App: 스트림 재생 시 PO Token 만료/미보유 감지
        App->>PoWV: 격리 UDF + HWND_MESSAGE 헤드리스 컨트롤러 생성
        App->>PoWV: CookieManager.AddOrUpdateCookie (저장 쿠키 주입)
        PoWV->>YTM: BotGuard 챌린지 / PO Token 발급 수행
        YTM-->>PoWV: PO Token + 회전된 쿠키 (선택)
        App->>PoWV: GetCookiesAsync로 회전 쿠키 역수집 -> Store 병합
        App->>PoWV: DeleteAllCookies -> Close() -> BrowserProcessExited 대기
        App->>App: 임시 UDF 삭제 & PO Token 반환
    end
```

---

## 2. 일회성 WebView2 로그인 & 완전 메모리 회수 플로우

`00-design-spec.md`의 핵심 원칙에 따라 Boombox는 **WebView2를 상시 유지하지 않습니다.** 로그인 전용 모달 창이 닫히는 즉시 `msedgewebview2.exe` 프로세스 그룹(브라우저, 렌더러, GPU, 네트워크, 유틸리티 프로세스) 전체가 OS에서 완전히 종료되어야 합니다.

### 2.1 WinUI 3 + MSIX 격리 `CoreWebView2Environment` 생성

MSIX 패키지 앱에서 기본 `UserDataFolder`를 생략하면 WebView2는 실행 파일 디렉터리(`C:\Program Files\WindowsApps\...`)에 쓰기를 시도해 `E_ACCESSDENIED` / `E_UNEXPECTED` 오류로 실패합니다. 반드시 MSIX 쓰기 가능 영역인 `ApplicationData.Current.LocalCacheFolder` 하위에 **세션별 고유 GUID 폴더**를 생성합니다.

#### 필수 환경 옵션 설정 (WinRT `Microsoft.Web.WebView2.Core`)

1. **런타임 사전 확인**: Windows 11 22H2 이상에는 WebView2 Runtime이 기본 탑재되지만 LTSC나 강제 제거 환경을 대비해 `CoreWebView2Environment.GetAvailableBrowserVersionString()`을 먼저 호출하여 빈 문자열/예외 발생 시 사용자에게 설치 안내를 표시합니다.
2. **`CoreWebView2EnvironmentOptions` 구성**:
   - `Language`: 앱 현재 표시 언어(BCP-47, 예: `ko-KR`, `en-US`)를 설정해 Google 로그인 UI 언어 일관성 유지.
   - `ExclusiveUserDataFolderAccess = true`: 동일 `UserDataFolder`를 다른 프로세스나 인스턴스가 공유하지 못하도록 잠가, `Close()` 시 해당 브라우저 프로세스 그룹이 즉시 종료됨을 보장.
   - `AllowSingleSignOnUsingOSPrimaryAccount = false`: Windows OS의 Microsoft/Entra ID(AAD) SSO 토큰이 의도치 않게 개입하는 것을 차단.
   - `IsCustomCrashReportingEnabled = true`: WebView2 크래시 덤프가 Microsoft 외부 서버로 자동 전송되지 않도록 차단(메모리 내 쿠키 유출 예방).
   - `AdditionalBrowserArguments`: `--disable-features=msSmartScreenProtection` 등 최소 보안/프라이버시 스위치만 지정.
3. **`CoreWebView2ControllerOptions` (WinAppSDK 1.5+ 지원)**:
   - `var controllerOptions = env.CreateCoreWebView2ControllerOptions();`
   - `controllerOptions.IsInPrivateModeEnabled = true;`
   - `controllerOptions.ProfileName = "boombox-ephemeral-auth";`
   - `await webView.EnsureCoreWebView2Async(env, controllerOptions);`
   - **설계 의도**: InPrivate(오프더레코드) 프로필을 사용하면 쿠키·로그인 자격 증명·방문 기록이 디스크의 `Cookies`/`Login Data` SQLite DB에 영속 기록되지 않습니다. 단, Microsoft Learn 공식 문서에 명시된 대로 InPrivate 모드에서도 `UserDataFolder` 내 기본 프로필 스캐폴딩·셰이더 캐시는 생성되므로 **종료 후 디렉터리 물리 삭제가 여전히 필수**입니다.
4. **`CoreWebView2Settings` / `CoreWebView2Profile` 잠금**:
   - `Profile.IsPasswordAutosaveEnabled = false`, `Profile.IsGeneralAutofillEnabled = false`
   - `Settings.AreDevToolsEnabled = false`, `Settings.AreDefaultContextMenusEnabled = false`, `Settings.IsStatusBarEnabled = false`, `Settings.AreBrowserAcceleratorKeysEnabled = false`

> [!IMPORTANT]
> **Google "This browser or app may not be secure" 차단 회피 수칙**
> Google은 자동화 도구나 변조된 임베디드 WebView에서의 로그인을 차단합니다. WebView2 로그인 시 다음 규칙을 엄격히 지켜야 합니다.
> 1. `--enable-automation`, `--headless` 같은 자동화 탐지 플래그를 **절대 추가하지 말 것**.
> 2. `CoreWebView2Settings.UserAgent`를 임의로 덮어쓰지 말 것. Edge WebView2 기본 UA는 Chromium 엔진의 TLS 지문(JA3/JA4) 및 `Sec-CH-UA` Client Hints 헤더와 일치하므로, UA만 Chrome 문자열로 바꾸면 오히려 불일치 탐지로 차단됩니다.
> 3. OAuth 엔드포인트(`accounts.google.com/o/oauth2/v2/auth`, RFC 8252 강제 차단 대상)가 아니라 **표준 1st-party 로그인 진입 URL**인 `https://accounts.google.com/ServiceLogin?service=youtube&uilel=3&passive=true&continue=https%3A%2F%2Fmusic.youtube.com%2F&hl=ko` (또는 `https://music.youtube.com` 접속 후 로그인 이동)을 사용합니다.
> 4. 향후 Google이 WebView2 자체를 전면 차단할 경우를 대비해, 로그인 화면에 오류 감지(`NavigationCompleted` + DOM 텍스트 탐지) 및 진단 안내 배너를 배치합니다.

### 2.2 로그인 완료 감지 기준 및 도메인별 쿠키 추출

단순히 `NavigationCompleted`에서 `music.youtube.com` URL만 검사하면 **비로그인 상태의 YouTube Music 홈**이나 **계정 동의(`consent.youtube.com`) / 리다이렉트 중간 단계**에서 오탐(False Positive)이 발생합니다. Boombox는 **3중 완료 판정 게이트**를 적용합니다.

1. **Gate 1 — URL / 도메인 확인**:
   - `Uri.Scheme == Uri.UriSchemeHttps`
   - `Uri.Host.Equals("music.youtube.com", StringComparison.OrdinalIgnoreCase)`
   - 경로가 `/accounts`, `/signin`, `/logout`, `/error` 등이 아닌 정상 서비스 페이지(`/` 등).
2. **Gate 2 — 핵심 인증 쿠키 실존 확인**:
   - `CoreWebView2.CookieManager.GetCookiesAsync("https://music.youtube.com")` 조회 결과에 아래 조건을 **모두** 충족:
     - 서명 키 존재: `__Secure-3PAPISID` **또는** `SAPISID` (비어있지 않음)
     - 세션 토큰 존재: `__Secure-3PSID` **또는** `SID` (비어있지 않음)
     - 로그인 식별자 존재: `LOGIN_INFO` (비어있지 않으며 길이가 충분히 유효, 로그아웃 마커 아님)
3. **Gate 3 — 런타임 부트스트랩 컨텍스트 확인 (`ytcfg`)**:
   - `CoreWebView2.ExecuteScriptAsync(...)`로 페이지 내 `window.ytcfg`에서 로그인 상태 및 필수 메타데이터를 1회 추출:
     - `LOGGED_IN === true` 확인
     - `DATASYNC_ID` (예: `"123456789012345678901||"` → `||` 앞부분이 `SAPISIDHASH`의 `_u` 서명 및 PO 토큰 바인딩에 쓰이는 `userSessionId`)
     - `VISITOR_DATA` (`X-Goog-Visitor-Id` 초기값)
     - `INNERTUBE_CLIENT_VERSION` (예: `"1.20261125.01.00"`, `WEB_REMIX` 최신 버전 동기화)
     - `SESSION_INDEX` (기본 계정 `"0"` 확인)

#### 도메인별 쿠키 추출 전략 및 WinRT API 주의사항

로그인 완료 판정 직후 아래 3개 대표 URI에 대해 `GetCookiesAsync`를 호출하고, `(Name, Domain, Path)` 복합 키로 중복을 제거하며 **허용 도메인 화이트리스트**만 수집합니다.

- 조회 대상 URI:
  1. `"https://music.youtube.com"` → `.youtube.com`, `music.youtube.com` 쿠키 수집
  2. `"https://www.youtube.com"` → `.youtube.com`, `www.youtube.com` 쿠키 보완
  3. `"https://accounts.google.com"` → `.google.com`, `accounts.google.com` 쿠키 수집 (회전 토큰 `__Secure-1PSIDTS`/`__Secure-3PSIDTS` 및 로그인 컨텍스트 보조)
- **허용 도메인 화이트리스트**: `.youtube.com`, `youtube.com`, `music.youtube.com`, `www.youtube.com`, `accounts.youtube.com`, `.google.com`, `google.com`, `accounts.google.com`. (광고/분석용 무관한 서드파티 쿠키는 저장 단계에서 원천 배제)

> [!IMPORTANT]
> **WinUI 3 (WinRT) vs WPF/WinForms (.NET) `CoreWebView2Cookie` 타입 차이**
> WinUI 3에서 사용하는 `Microsoft.Web.WebView2.Core.CoreWebView2Cookie`는 **WinRT 프로젝션**입니다.
> - WPF/WinForms용 .NET 래퍼에서는 `Expires`가 `System.DateTime`이지만, **WinUI 3(WinRT)에서는 `double Expires` (Unix Epoch 초 단위, 세션 쿠키 기본값 `-1.0`)**입니다.
> - `Expires` 설정 시 `double.NaN`, `double.PositiveInfinity`, `-1.0` 이외의 음수를 전달하면 예외가 발생합니다.
> - `SameSite == CoreWebView2CookieSameSiteKind.None`인 쿠키에 `IsSecure = false`가 설정되어 있으면 `AddOrUpdateCookie`에서 거부됩니다.

### 2.3 Zero Residual RAM 회수 절차 (6단계 완전 종료 보장)

WinUI 3에서 `WebView2` 컨트롤을 XAML 트리에서 제거하거나 GC에 맡기는 것만으로는 `msedgewebview2.exe` 프로세스가 즉시 종료되지 않으며, COM 이벤트 핸들러 순환 참조가 있으면 프로세스가 앱 종료 전까지 영구 잔류합니다. Boombox는 아래 **6단계 결정적(Deterministic) 회수 프로토콜**을 강제합니다.

```mermaid
flowchart LR
    S1["1. 초기화 직후: BrowserProcessExited 구독 + PID 기록"] --> S2["2. 추출 완료: CoreWebView2 이벤트 해제 + DeleteAllCookies()"]
    S2 --> S3["3. UI 스레드: WebView2.Close() + 트리 제거 + 창 닫기"]
    S3 --> S4["4. await BrowserProcessExited (5s 타임아웃)"]
    S4 --> S5["5. env 이벤트 해제 + 참조 null (타임아웃 시 PID 검증)"]
    S5 --> S6["6. 임시 UDF 재귀 삭제 -> Residual RAM 0 MB"]
```

1. **사전 구독**: `CoreWebView2Environment` 생성 직후(`WebView2.Close()` 호출 전) 반드시 `env.BrowserProcessExited` 이벤트를 구독하여 `TaskCompletionSource<CoreWebView2BrowserProcessExitedEventArgs>`를 준비합니다. `CoreWebView2` 초기화 완료 후 `uint browserPid = coreWebView2.BrowserProcessId;`를 기록합니다.
2. **이벤트 해제 및 메모리 쿠키 파기**: 추출 완료 즉시 `NavigationStarting`, `NavigationCompleted`, `NewWindowRequested`, `ProcessFailed` 등 `CoreWebView2`의 모든 이벤트 구독을 명시적으로 `-=` 해제합니다. 이어서 `coreWebView2.CookieManager.DeleteAllCookies()`를 호출합니다.
3. **명시적 `WebView2.Close()` 및 창 닫기**: UI 스레드(`DispatcherQueue`)에서 `webView.Close()`를 호출합니다. Microsoft Learn 공식 문서에 따르면 `WebView2.Close()`(내부 `CoreWebView2Controller.Close()`)는 동기적으로 컨트롤러와 이벤트 참조 사이클을 끊고, 해당 `CoreWebView2Environment`를 사용하는 마지막 컨트롤일 때 브라우저 프로세스 종료 시퀀스를 시작합니다. 이어서 XAML 컨테이너에서 `webView`를 분리(`Content = null`)하고 `LoginWindow.Close()`를 호출합니다.
4. **`BrowserProcessExited` 대기 및 검증**: `BrowserProcessExited` 이벤트는 메인 브라우저 프로세스뿐 아니라 **모든 자식 `msedgewebview2.exe`(렌더러·GPU·네트워크)가 완전히 종료되고 `UserDataFolder` 파일 핸들이 해제된 시점**에 발생합니다. 최대 5초 타임아웃으로 대기하며 `e.BrowserProcessId == browserPid` 및 `e.BrowserProcessExitKind`를 확인합니다.
5. **타임아웃 방어**: 드물게 시스템 부하로 5초 내 이벤트가 오지 않더라도 `Process.GetProcessById((int)browserPid)`로 실제 생존 여부를 확인하고, 이미 종료되었으면 정상 진행하며, 만약 비정상 잔류 시 추가 유예(2초) 후 로그 기록 및 UDF 정리를 백그라운드 Sweeper에 위임합니다.
6. **임시 프로필 폴더 물리 삭제 + 앱 시작 고아 폴더 청소(Sweeper)**: `BrowserProcessExited` 수신 후 `Directory.Delete(udfPath, recursive: true)`를 지수 백오프(100ms → 300ms → 700ms, 최대 3회)로 실행합니다. 또한 앱 크래시·전원 차단으로 삭제되지 못한 잔여 폴더를 방지하기 위해, Boombox 시작 시 `LocalCacheFolder\WebView2Ephemeral\*` 중 현재 활성 세션이 아닌 디렉터리를 비동기 청소합니다.

### 2.4 WinUI 3 일회성 WebView2 로그인 & 회수 C# 구현 스케치

```csharp
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.Storage;

namespace Boombox.Auth.WebView;

public sealed record WebViewLoginResult(
    IReadOnlyList<StoredCookie> Cookies,
    string? DataSyncId,
    string? VisitorData,
    string? ClientVersion);

internal sealed record YtCfgBootstrap(
    [property: JsonPropertyName("loggedIn")] bool LoggedIn,
    [property: JsonPropertyName("dataSyncId")] string? DataSyncId,
    [property: JsonPropertyName("visitorData")] string? VisitorData,
    [property: JsonPropertyName("clientVersion")] string? ClientVersion);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(YtCfgBootstrap))]
internal sealed partial class WebViewBridgeJsonContext : JsonSerializerContext;

public sealed class EphemeralWebViewLoginService
{
    private static readonly Uri LoginEntryUri = new(
        "https://accounts.google.com/ServiceLogin?service=youtube&uilel=3&passive=true" +
        "&continue=https%3A%2F%2Fmusic.youtube.com%2F");

    private static readonly string[] CookieQueryUris =
    [
        "https://music.youtube.com",
        "https://www.youtube.com",
        "https://accounts.google.com",
    ];

    private static readonly HashSet<string> AllowedCookieDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        ".youtube.com", "youtube.com", "music.youtube.com", "www.youtube.com", "accounts.youtube.com",
        ".google.com", "google.com", "accounts.google.com",
    };

    // 로그인 세션은 단일 직렬화하여 동시 WebView2 프로세스 스폰 방지
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<WebViewLoginResult?> SignInAsync(
        DispatcherQueue uiDispatcher,
        string bcp47Language,
        CancellationToken cancellationToken)
    {
        // 1. WebView2 Runtime 사전 점검
        if (string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString()))
        {
            throw new InvalidOperationException("Microsoft Edge WebView2 Runtime is not installed.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string udfPath = Path.Combine(
            ApplicationData.Current.LocalCacheFolder.Path,
            "WebView2Ephemeral",
            $"login-{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(udfPath);

            var tcsResult = new TaskCompletionSource<WebViewLoginResult?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var tcsBrowserExited = new TaskCompletionSource<CoreWebView2BrowserProcessExitedEventArgs>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            CoreWebView2Environment? env = null;
            Windows.Foundation.TypedEventHandler<CoreWebView2Environment, CoreWebView2BrowserProcessExitedEventArgs>? exitHandler = null;
            Window? loginWindow = null;
            WebView2? webView = null;
            uint browserProcessId = 0;

            try
            {
                await EnqueueAsync(uiDispatcher, async () =>
                {
                    var envOptions = new CoreWebView2EnvironmentOptions
                    {
                        Language = bcp47Language,
                        ExclusiveUserDataFolderAccess = true,
                        AllowSingleSignOnUsingOSPrimaryAccount = false,
                        IsCustomCrashReportingEnabled = true,
                        AdditionalBrowserArguments = "--disable-features=msSmartScreenProtection",
                    };

                    env = await CoreWebView2Environment.CreateWithOptionsAsync(
                        browserExecutableFolder: string.Empty,
                        userDataFolder: udfPath,
                        options: envOptions);

                    exitHandler = (_, args) => tcsBrowserExited.TrySetResult(args);
                    env.BrowserProcessExited += exitHandler;

                    webView = new WebView2();
                    loginWindow = new Window
                    {
                        Title = "Boombox — Google 계정 로그인",
                        Content = webView,
                    };

                    var controllerOptions = env.CreateCoreWebView2ControllerOptions();
                    controllerOptions.IsInPrivateModeEnabled = true;
                    controllerOptions.ProfileName = "boombox-ephemeral-auth";

                    loginWindow.Closed += OnWindowClosed;
                    loginWindow.Activate();

                    await webView.EnsureCoreWebView2Async(env, controllerOptions);

                    var core = webView.CoreWebView2;
                    browserProcessId = core.BrowserProcessId;

                    // 보안·프라이버시 설정 잠금
                    core.Profile.IsPasswordAutosaveEnabled = false;
                    core.Profile.IsGeneralAutofillEnabled = false;
                    core.Settings.AreDevToolsEnabled = false;
                    core.Settings.AreDefaultContextMenusEnabled = false;
                    core.Settings.IsStatusBarEnabled = false;
                    core.Settings.AreBrowserAcceleratorKeysEnabled = false;

                    core.NavigationCompleted += OnNavigationCompleted;
                    core.NewWindowRequested += OnNewWindowRequested;
                    core.ProcessFailed += OnProcessFailed;

                    core.Navigate(LoginEntryUri.AbsoluteUri);

                    void OnNewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
                    {
                        // 팝업 창 생성을 차단하고 현재 WebView 내부에서 이동 (2FA/SSO 팝업 대응)
                        args.Handled = true;
                        if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var popupUri) &&
                            popupUri.Scheme == Uri.UriSchemeHttps)
                        {
                            sender.Navigate(popupUri.AbsoluteUri);
                        }
                    }

                    void OnProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs args)
                    {
                        if (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
                        {
                            tcsResult.TrySetException(new InvalidOperationException(
                                $"WebView2 browser process crashed: {args.Reason}"));
                        }
                    }

                    void OnWindowClosed(object sender, WindowEventArgs args)
                    {
                        tcsResult.TrySetResult(null); // 사용자 수동 취소
                    }

                    async void OnNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
                    {
                        if (!args.IsSuccess || tcsResult.Task.IsCompleted)
                            return;

                        try
                        {
                            if (!Uri.TryCreate(sender.Source, UriKind.Absolute, out var currentUri) ||
                                currentUri.Scheme != Uri.UriSchemeHttps ||
                                !currentUri.Host.Equals("music.youtube.com", StringComparison.OrdinalIgnoreCase))
                            {
                                return;
                            }

                            // Gate 2: 핵심 인증 쿠키 실존 확인
                            var ytmCookies = await sender.CookieManager.GetCookiesAsync("https://music.youtube.com");
                            if (!HasRequiredAuthCookies(ytmCookies))
                                return;

                            // Gate 3: ytcfg 부트스트랩 상태 확인
                            const string script = """
                                (() => {
                                  try {
                                    const c = window.ytcfg;
                                    if (!c || typeof c.get !== 'function') return null;
                                    return {
                                      loggedIn: Boolean(c.get('LOGGED_IN')),
                                      dataSyncId: c.get('DATASYNC_ID') || null,
                                      visitorData: c.get('VISITOR_DATA') || null,
                                      clientVersion: c.get('INNERTUBE_CLIENT_VERSION') || null
                                    };
                                  } catch { return null; }
                                })();
                                """;

                            string rawJson = await sender.ExecuteScriptAsync(script);
                            var bootstrap = JsonSerializer.Deserialize(
                                rawJson, WebViewBridgeJsonContext.Default.YtCfgBootstrap);

                            if (bootstrap is not { LoggedIn: true })
                                return;

                            // 도메인별 쿠키 추출 및 화이트리스트 필터링
                            var extracted = await ExtractAllowedCookiesAsync(sender.CookieManager);

                            tcsResult.TrySetResult(new WebViewLoginResult(
                                extracted,
                                bootstrap.DataSyncId,
                                bootstrap.VisitorData,
                                bootstrap.ClientVersion));
                        }
                        catch (Exception ex)
                        {
                            tcsResult.TrySetException(ex);
                        }
                    }

                    // 완료 또는 취소 시 UI 스레드에서 즉시 Teardown 실행하도록 등록
                    _ = tcsResult.Task.ContinueWith(_ =>
                    {
                        uiDispatcher.TryEnqueue(() =>
                        {
                            if (webView?.CoreWebView2 is { } coreToClose)
                            {
                                coreToClose.NavigationCompleted -= OnNavigationCompleted;
                                coreToClose.NewWindowRequested -= OnNewWindowRequested;
                                coreToClose.ProcessFailed -= OnProcessFailed;
                                try { coreToClose.CookieManager.DeleteAllCookies(); } catch { /* ignore */ }
                            }

                            if (webView is not null)
                            {
                                webView.Close(); // 핵심: 동기적 Controller 종료 트리거
                                webView = null;
                            }

                            if (loginWindow is not null)
                            {
                                loginWindow.Closed -= OnWindowClosed;
                                loginWindow.Content = null;
                                try { loginWindow.Close(); } catch { /* already closed */ }
                                loginWindow = null;
                            }
                        });
                    }, TaskScheduler.Default);
                });

                using var reg = cancellationToken.Register(() => tcsResult.TrySetCanceled(cancellationToken));
                return await tcsResult.Task.ConfigureAwait(false);
            }
            finally
            {
                // 4. 취소/예외 경로를 포함해 항상 BrowserProcessExited 대기 (모든 msedgewebview2.exe 종료 보장)
                if (browserProcessId != 0)
                {
                    try
                    {
                        var exitArgs = await tcsBrowserExited.Task
                            .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)
                            .ConfigureAwait(false);
                        Debug.Assert(exitArgs.BrowserProcessId == browserProcessId);
                    }
                    catch (TimeoutException)
                    {
                        await VerifyBrowserProcessExitedFallbackAsync(browserProcessId).ConfigureAwait(false);
                    }
                }

                // 5. CoreWebView2Environment 이벤트 해제 및 참조 정리
                if (env is not null && exitHandler is not null)
                {
                    env.BrowserProcessExited -= exitHandler;
                    env = null;
                }
            }
        }
        finally
        {
            // 6. 임시 UserDataFolder 물리 삭제 (재시도 백오프)
            await DeleteDirectoryWithRetryAsync(udfPath).ConfigureAwait(false);
            _gate.Release();
        }
    }

    private static bool HasRequiredAuthCookies(IReadOnlyList<CoreWebView2Cookie> cookies)
    {
        bool hasSapisid = false, hasSid = false, hasLoginInfo = false;
        foreach (var c in cookies)
        {
            if (string.IsNullOrWhiteSpace(c.Value)) continue;
            if (c.Name is "__Secure-3PAPISID" or "SAPISID") hasSapisid = true;
            else if (c.Name is "__Secure-3PSID" or "SID") hasSid = true;
            else if (c.Name == "LOGIN_INFO" && c.Value.Length > 16) hasLoginInfo = true;
        }
        return hasSapisid && hasSid && hasLoginInfo;
    }

    private static async Task<IReadOnlyList<StoredCookie>> ExtractAllowedCookiesAsync(
        CoreWebView2CookieManager manager)
    {
        var map = new Dictionary<(string Name, string Domain, string Path), StoredCookie>();
        foreach (string uri in CookieQueryUris)
        {
            var list = await manager.GetCookiesAsync(uri);
            foreach (var c in list)
            {
                if (!AllowedCookieDomains.Contains(c.Domain))
                    continue;

                // WinRT CoreWebView2Cookie.Expires는 double (Unix 초, -1.0이면 세션 쿠키)
                long? expiresUnix = (!c.IsSession && c.Expires > 0 && double.IsFinite(c.Expires))
                    ? (long)c.Expires
                    : null;

                map[(c.Name, c.Domain, c.Path)] = new StoredCookie(
                    Name: c.Name,
                    Value: c.Value,
                    Domain: c.Domain,
                    Path: c.Path,
                    ExpiresUnixSeconds: expiresUnix,
                    IsHttpOnly: c.IsHttpOnly,
                    IsSecure: c.IsSecure,
                    SameSite: (int)c.SameSite);
            }
        }
        return [.. map.Values];
    }

    private static async Task VerifyBrowserProcessExitedFallbackAsync(uint pid)
    {
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (ArgumentException) { /* 이미 종료됨 */ }
        catch (OperationCanceledException) { /* 고아 폴더 Sweeper에 위임 */ }
    }

    internal static async Task DeleteDirectoryWithRetryAsync(string path)
    {
        if (!Directory.Exists(path)) return;
        int[] delaysMs = [100, 300, 700];
        foreach (int delay in delaysMs)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (IOException) { await Task.Delay(delay).ConfigureAwait(false); }
            catch (UnauthorizedAccessException) { await Task.Delay(delay).ConfigureAwait(false); }
        }
    }

    private static Task EnqueueAsync(DispatcherQueue dispatcher, Func<Task> action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(async () =>
        {
            try { await action(); tcs.TrySetResult(); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }))
        {
            tcs.TrySetException(new InvalidOperationException("Failed to enqueue work on UI DispatcherQueue."));
        }
        return tcs.Task;
    }
}
```

---

## 3. 필수 쿠키 및 `SAPISIDHASH` 서명 알고리즘

### 3.1 핵심 쿠키 분류 및 역할

YouTube Music InnerTube API(`music.youtube.com/youtubei/v1/*`)의 인증 및 세션 유지를 위해 Boombox가 관리해야 하는 핵심 쿠키 목록입니다.

| 분류 | 쿠키 이름 | 주요 도메인 | 보안 속성 | 역할 및 특이사항 |
| :--- | :--- | :--- | :--- | :--- |
| **서명 키 (필수)** | `SAPISID` | `.youtube.com`, `.google.com` | `Secure` | `SAPISIDHASH` 계산의 기본 키 (구형/표준 스킴) |
| **서명 키 (필수)** | `__Secure-1PAPISID` | `.youtube.com`, `.google.com` | `Secure`, `SameSite=Lax` | **1st-party 전용** 서명 키 → `SAPISID1PHASH` 생성 |
| **서명 키 (필수)** | `__Secure-3PAPISID` | `.youtube.com`, `.google.com` | `Secure`, `SameSite=None` | **Cross-site 컨텍스트** 서명 키 → `SAPISID3PHASH` 생성 (`SAPISID` 부재 시 폴백 키로도 사용) |
| **핵심 세션 (필수)** | `SID`, `HSID`, `SSID`, `APISID` | `.youtube.com`, `.google.com` | `HttpOnly`(일부), `Secure` | Google 계정 인증 상태와 암호화된 세션 식별자 조합 |
| **핵심 세션 (필수)** | `__Secure-1PSID`, `__Secure-3PSID` | `.youtube.com`, `.google.com` | `HttpOnly`, `Secure` | 최신 Google 세션의 핵심 1P/3P 인증 토큰 |
| **로그인 상태 (필수)** | `LOGIN_INFO` | `.youtube.com` | `HttpOnly`, `Secure` | YouTube 전용 로그인 계정 식별 정보. 부재/만료 시 YouTube가 비로그인 응답 반환 |
| **단기 회전 (핵심)** | `__Secure-1PSIDTS`, `__Secure-3PSIDTS` | `.youtube.com`, `.google.com` | `HttpOnly`, `Secure` | **2025~2026 단기 타임스탬프 세션 검증 토큰**. 응답 `Set-Cookie`로 주기적 회전되며 누락·구버전 유지 시 세션 무효화(`401`/`LOGIN_REQUIRED`) 유발 |
| **단기 회전 (보조)** | `SIDCC`, `__Secure-1PSIDCC`, `__Secure-3PSIDCC` | `.youtube.com`, `.google.com` | `HttpOnly`(일부), `Secure` | 세션 탈취 방지 및 기기 컨텍스트 검증용 회전 보안 쿠키 |
| **클라이언트 식별** | `VISITOR_INFO1_LIVE` *(및 `__Secure-YNID`)* | `.youtube.com` | `HttpOnly`, `Secure` | 방문자 식별·스트리밍 진단·PO 토큰 컨텍스트 보조 (최근 Google이 일부 역할을 `__Secure-YNID`로 병행 이전) |
| **사용자 환경** | `PREF` | `.youtube.com` | 일반 | 언어(`hl`), 지역(`gl`), 볼륨/반복/재생 환경 설정 값 (`f6=...&tz=...` 등) |

### 3.2 `Authorization` 헤더 생성 규칙 (`SAPISIDHASH` / `SAPISID1PHASH` / `SAPISID3PHASH`)

YouTube Music `WEB_REMIX`의 인증된 InnerTube `POST` 요청은 쿠키 전송만으로 통과되지 않으며, CSRF 방지를 위해 **현재 시각 + 서명 쿠키 + Origin**을 조합한 SHA-1 다이제스트를 `Authorization` 헤더에 실어야 합니다.

#### 스킴별 쿠키 매핑

| Authorization 스킴 | 사용 쿠키 우선순위 |
| :--- | :--- |
| `SAPISIDHASH` | `SAPISID` (부재 시 `__Secure-3PAPISID` 폴백) |
| `SAPISID1PHASH` | `__Secure-1PAPISID` |
| `SAPISID3PHASH` | `__Secure-3PAPISID` |

#### SHA-1 입력 문자열 및 `_u` 접미사 규칙

1. **표준 형식 (`userSessionId` 미사용 시)**:
   - 해시 입력 (UTF-8, 공백 1칸 구분):
     ```text
     {unixTimestampSeconds} {cookieValue} {origin}
     ```
   - 토큰 출력 (소문자 40자리 16진수):
     ```text
     {SCHEME} {unixTimestampSeconds}_{sha1HexLower}
     ```
2. **확장 형식 (`DATASYNC_ID` 기반 `userSessionId` 포함 시 — 최신 2025~2026 웹 클라이언트 표준)**:
   - `ytcfg.DATASYNC_ID` 또는 응답의 `responseContext.mainAppWebResponseContext.dataSyncId`에서 `||` 앞부분(`userSessionId = dataSyncId.Split("||")[0]`)을 추출합니다.
   - 해시 입력 (UTF-8, 공백 1칸 구분 — **`userSessionId`가 타임스탬프 앞에 선행**):
     ```text
     {userSessionId} {unixTimestampSeconds} {cookieValue} {origin}
     ```
   - 토큰 출력 (**`_u` 접미사 부착**):
     ```text
     {SCHEME} {unixTimestampSeconds}_{sha1HexLower}_u
     ```
3. **최종 `Authorization` 헤더 조립**:
   - 보유 중인 쿠키에 해당하는 모든 스킴을 **공백 1칸**으로 이어 붙입니다.
   ```http
   Authorization: SAPISIDHASH 1764320000_a1b2c3..._u SAPISID1PHASH 1764320000_d4e5f6..._u SAPISID3PHASH 1764320000_7890ab..._u
   ```

> [!NOTE]
> **`Origin` 정규화 주의**: 해시 입력의 `{origin}`은 반드시 후행 슬래시(`/`)가 없는 `https://music.youtube.com`이어야 하며, 요청 헤더의 `Origin` 및 `X-Origin`과 바이트 단위로 정확히 일치해야 합니다.

#### 필수 동반 HTTP 요청 헤더

```http
POST /youtubei/v1/browse?prettyPrint=false HTTP/2
Host: music.youtube.com
Origin: https://music.youtube.com
X-Origin: https://music.youtube.com
Referer: https://music.youtube.com/
Authorization: SAPISIDHASH <ts>_<hex>_u SAPISID1PHASH <ts>_<hex>_u SAPISID3PHASH <ts>_<hex>_u
X-Goog-AuthUser: 0
X-Youtube-Bootstrap-Logged-In: true
X-Goog-Visitor-Id: <visitorData>
Cookie: SAPISID=...; __Secure-1PAPISID=...; __Secure-3PAPISID=...; __Secure-1PSID=...; __Secure-3PSID=...; __Secure-1PSIDTS=...; __Secure-3PSIDTS=...; LOGIN_INFO=...; ...
Content-Type: application/json
```

### 3.3 AOT-친화 C# 구현 (`SapisidHashGenerator`)

.NET의 정적 원샷 API `SHA1.HashData(ReadOnlySpan<byte>, Span<byte>)`와 `Convert.ToHexStringLower`를 사용해 불필요한 힙 할당과 리플렉션을 제거하고, 서명 입력 버퍼는 `CryptographicOperations.ZeroMemory`로 즉시 소거합니다.

```csharp
using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Boombox.Auth.Signing;

public interface IAuthHeaderGenerator
{
    string? BuildAuthorizationHeader(
        IReadOnlyDictionary<string, string> cookies,
        string origin = "https://music.youtube.com",
        string? dataSyncId = null);
}

public sealed class SapisidHashGenerator(TimeProvider? timeProvider = null) : IAuthHeaderGenerator
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public string? BuildAuthorizationHeader(
        IReadOnlyDictionary<string, string> cookies,
        string origin = "https://music.youtube.com",
        string? dataSyncId = null)
    {
        ArgumentNullException.ThrowIfNull(cookies);

        string normalizedOrigin = origin.TrimEnd('/');
        long unixSeconds = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        string timestamp = unixSeconds.ToString(CultureInfo.InvariantCulture);

        // DATASYNC_ID 형식 "1234567890||" 에서 첫 번째 세그먼트 추출
        string? userSessionId = ExtractUserSessionId(dataSyncId);

        var tokens = new List<string>(capacity: 3);

        // 1) SAPISIDHASH (SAPISID 우선, 없으면 __Secure-3PAPISID 폴백)
        if ((cookies.TryGetValue("SAPISID", out var sapisid) && !string.IsNullOrEmpty(sapisid)) ||
            (cookies.TryGetValue("__Secure-3PAPISID", out sapisid) && !string.IsNullOrEmpty(sapisid)))
        {
            tokens.Add(ComputeSchemeToken("SAPISIDHASH", timestamp, sapisid, normalizedOrigin, userSessionId));
        }

        // 2) SAPISID1PHASH
        if (cookies.TryGetValue("__Secure-1PAPISID", out var sapisid1p) && !string.IsNullOrEmpty(sapisid1p))
        {
            tokens.Add(ComputeSchemeToken("SAPISID1PHASH", timestamp, sapisid1p, normalizedOrigin, userSessionId));
        }

        // 3) SAPISID3PHASH
        if (cookies.TryGetValue("__Secure-3PAPISID", out var sapisid3p) && !string.IsNullOrEmpty(sapisid3p))
        {
            tokens.Add(ComputeSchemeToken("SAPISID3PHASH", timestamp, sapisid3p, normalizedOrigin, userSessionId));
        }

        return tokens.Count == 0 ? null : string.Join(' ', tokens);
    }

    private static string ComputeSchemeToken(
        string scheme,
        string timestamp,
        string sidCookieValue,
        string origin,
        string? userSessionId)
    {
        bool hasUserSession = !string.IsNullOrEmpty(userSessionId);

        // UTF-8 바이트 길이 상한 계산 후 ArrayPool에서 대여 (임시 문자열 할당 회피)
        int maxCharCount =
            (hasUserSession ? userSessionId!.Length + 1 : 0) +
            timestamp.Length + 1 +
            sidCookieValue.Length + 1 +
            origin.Length;
        int maxByteCount = Encoding.UTF8.GetMaxByteCount(maxCharCount);

        byte[] rented = ArrayPool<byte>.Shared.Rent(maxByteCount);
        Span<byte> hashBytes = stackalloc byte[SHA1.HashSizeInBytes];

        try
        {
            int offset = 0;
            if (hasUserSession)
            {
                offset += Encoding.UTF8.GetBytes(userSessionId!, rented.AsSpan(offset));
                rented[offset++] = (byte)' ';
            }

            offset += Encoding.UTF8.GetBytes(timestamp, rented.AsSpan(offset));
            rented[offset++] = (byte)' ';
            offset += Encoding.UTF8.GetBytes(sidCookieValue, rented.AsSpan(offset));
            rented[offset++] = (byte)' ';
            offset += Encoding.UTF8.GetBytes(origin, rented.AsSpan(offset));

            // Google InnerTube SAPISIDHASH 프로토콜이 SHA-1을 요구하므로 국소적으로 CA5350 억제
#pragma warning disable CA5350
            SHA1.HashData(rented.AsSpan(0, offset), hashBytes);
#pragma warning restore CA5350

            string hexLower = Convert.ToHexStringLower(hashBytes);
            return hasUserSession
                ? $"{scheme} {timestamp}_{hexLower}_u"
                : $"{scheme} {timestamp}_{hexLower}";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rented.AsSpan(0, maxByteCount));
            CryptographicOperations.ZeroMemory(hashBytes);
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static string? ExtractUserSessionId(string? dataSyncId)
    {
        if (string.IsNullOrWhiteSpace(dataSyncId))
            return null;

        int sep = dataSyncId.IndexOf("||", StringComparison.Ordinal);
        string candidate = sep >= 0 ? dataSyncId[..sep] : dataSyncId;
        return string.IsNullOrWhiteSpace(candidate) ? null : candidate.Trim();
    }
}
```

---

## 4. Windows DPAPI 보안 저장소 설계

### 4.1 저장 방식 비교: `PasswordVault` vs DPAPI + MSIX `LocalFolder`

| 평가 기준 | `Windows.Security.Credentials.PasswordVault` | Windows DPAPI + MSIX `LocalFolder` 암호화 파일 (Boombox 채택) |
| :--- | :--- | :--- |
| **페이로드 크기 제한** | 하부 Windows Credential Manager(`CREDENTIALW.CredentialBlobSize`) 상한 **`CRED_MAX_CREDENTIAL_BLOB_SIZE` = `2,560 bytes`** (UTF-16 약 1,280자). 쿠키 번들(보통 3~6 KB) 단일 저장 불가 | **실질적 크기 제한 없음** (수 KB~수 MB JSON 번들을 단일 암호화 블롭으로 원자적 저장) |
| **엔트리 수 제한** | AppContainer/패키지 컨텍스트당 최대 **20개** 제한 (`PasswordVault.Add` 공식 문서 명시) | 단일 파일(`auth\session.dat`)로 관리, 제한 없음 |
| **Microsoft 공식 가이드** | *"Only use the credential locker for passwords and not for larger data blobs."* | 로컬 앱 비밀 데이터 영속화 시 DPAPI(`CryptProtectData` / `DataProtectionProvider`) 사용 권장 |
| **원자성 (Atomicity)** | 쿠키를 여러 엔트리에 분할 저장할 경우 부분 갱신/손상 위험 | 임시 파일 쓰기 → `Flush(true)` → `File.Replace`로 **100% 원자적 교체** |
| **로밍 충돌 방지** | Microsoft 계정 연결 시 Credential Locker가 다른 PC로 로밍되어 `PSIDTS` 회전 토큰 충돌·세션 무효화 유발 | `LocalFolder`는 **로컬 기기 전용**이며, DPAPI 키도 현재 기기의 현재 Windows 사용자 SID에 바인딩됨 |
| **앱 제거 시 정리** | OS Credential Vault에 잔류 가능 | MSIX `LocalFolder`는 앱 제거 시 Windows가 자동 완전 삭제 |

#### DPAPI 구현 API 선택: `ProtectedData` vs `DataProtectionProvider("LOCAL=user")`

두 API 모두 Windows DPAPI(현재 사용자 SID 바인딩)를 사용하지만, 세부 특성에 차이가 있습니다.

| 항목 | `System.Security.Cryptography.ProtectedData` (기본 채택) | `Windows.Security.Cryptography.DataProtection.DataProtectionProvider("LOCAL=user")` |
| :--- | :--- | :--- |
| **하부 엔진** | Win32 DPAPI (`CryptProtectData` / `CryptUnprotectData`) | CNG DPAPI-NG (`NCryptProtectSecret`, `LOCAL=user` 디스크립터) |
| **앱 고유 엔트로피 (`optionalEntropy`)** | **지원** — 동일 사용자 컨텍스트의 타 프로세스가 `Unprotect(blob, null)`만으로는 복호화 불가(심층 방어) | 미지원 |
| **호출 모델 & 오버헤드** | 동기 `byte[]` 직접 처리, COM/WinRT `IBuffer` 마샬링 없음 | 비동기 `IAsyncOperation<IBuffer>`, `CryptographicBuffer` 변환 필요 |
| **NativeAOT / R2R 호환성** | 완전 호환 (`System.Security.Cryptography.ProtectedData` NuGet) | 완전 호환 (CsWinRT 내장, Enterprise Capability 불필요) |

Boombox는 `ISessionCipher` 인터페이스로 암호화 계층을 분리하고, **엔트로피 심층 방어와 제로 COM 마샬링** 이점을 제공하는 `ProtectedData` (`DataProtectionScope.CurrentUser`)를 기본 구현으로 채택합니다.

### 4.2 저장 포맷, 원자적 교체 및 안전한 완전 삭제

```text
%LOCALAPPDATA%\Packages\<Boombox_PFN>\LocalState\auth\
├── session.dat       # [4B Magic "BBXS"][1B SchemaVersion=1][DPAPI Ciphertext]
├── session.dat.bak   # 직전 정상 커밋 백업 (File.Replace 자동 유지, 손상 시 폴백)
└── session.dat.tmp   # 쓰기 중 임시 파일 (동일 NTFS 볼륨)
```

1. **직렬화**: `System.Text.Json` Source Generation (`[JsonSerializable(typeof(StoredAuthSession))]`)으로 UTF-8 `byte[]` 생성 (리플렉션 0%, NativeAOT 완전 호환).
2. **암호화 & 평문 소거**: `ProtectedData.Protect(plainBytes, AppEntropy, DataProtectionScope.CurrentUser)` 직후 `finally`에서 `CryptographicOperations.ZeroMemory(plainBytes)` 실행.
3. **원자적 커밋**:
   - `SemaphoreSlim(1, 1)`으로 동시 쓰기 직렬화.
   - `session.dat.tmp`에 헤더 + 암호문 기록 후 `FileStream.Flush(flushToDisk: true)`로 OS 페이지 캐시 플러시.
   - 기존 `session.dat`이 있으면 `File.Replace(tmpPath, targetPath, backupPath, ignoreMetadataErrors: true)` 호출(Windows Win32 `ReplaceFileW` — 파일 속성/ACL 보존 및 백업 생성). 최초 생성 시 `File.Move(tmpPath, targetPath, overwrite: true)`.
4. **로드 및 복구**: `session.dat` 복호화 또는 JSON 역직렬화 실패(`CryptographicException` / `JsonException`) 시 `session.dat.bak`에서 자동 폴백 복구. 둘 다 손상된 경우 안전하게 `null` 반환하여 재로그인 유도.
5. **로그아웃 시 완전 삭제**:
   - 메모리 내 세션/쿠키 참조 해제.
   - `session.dat`, `session.dat.bak`, `session.dat.tmp`를 파일 길이만큼 `0x00` 바이트로 덮어쓴 뒤 `Flush(true)` 후 `File.Delete` 수행. *(참고: 현대 SSD의 Wear Leveling 특성상 물리 플래시 셀 소거는 OS 레벨에서 보장할 수 없으나, 파일 내용 자체가 이미 DPAPI로 암호화되어 있고 논리 덮어쓰기+삭제를 병행하므로 실무상 복구 불가 수준을 달성합니다.)*

### 4.3 AOT-친화 C# 구현 (`DpapiSessionStore`)

```csharp
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.Storage;

namespace Boombox.Auth.Storage;

[DebuggerDisplay("{Name} ({Domain}, redacted)")]
public sealed record StoredCookie(
    string Name,
    string Value,
    string Domain,
    string Path,
    long? ExpiresUnixSeconds,
    bool IsHttpOnly,
    bool IsSecure,
    int SameSite)
{
    public override string ToString() => $"{Name}@{Domain} [REDACTED]";
}

public sealed record StoredAuthSession(
    int FormatVersion,
    DateTimeOffset SignedInAtUtc,
    DateTimeOffset UpdatedAtUtc,
    string? DataSyncId,
    string? VisitorData,
    string? ClientVersion,
    DateTimeOffset? LastPremiumVerifiedAtUtc,
    IReadOnlyList<StoredCookie> Cookies)
{
    public override string ToString() =>
        $"StoredAuthSession(v{FormatVersion}, Cookies={Cookies.Count}, Updated={UpdatedAtUtc:O})";
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(StoredAuthSession))]
internal sealed partial class AuthStorageJsonContext : JsonSerializerContext;

public interface ISessionCipher
{
    byte[] Protect(byte[] plaintext);
    byte[] Unprotect(byte[] ciphertext);
}

public sealed class DpapiProtectedDataCipher : ISessionCipher
{
    // 앱 고유 엔트로피 (동일 Windows 사용자의 단순 Unprotect(blob, null) 차단용 심층 방어)
    private static readonly byte[] AppEntropy = "Boombox.WinUI3.AuthSession.v1"u8.ToArray();

    public byte[] Protect(byte[] plaintext) =>
        ProtectedData.Protect(plaintext, AppEntropy, DataProtectionScope.CurrentUser);

    public byte[] Unprotect(byte[] ciphertext) =>
        ProtectedData.Unprotect(ciphertext, AppEntropy, DataProtectionScope.CurrentUser);
}

// 대안 구현: 추가 NuGet 없이 WinRT CNG DPAPI-NG만 사용해야 할 경우
// (using Windows.Security.Cryptography.DataProtection; using System.Runtime.InteropServices.WindowsRuntime;)
public sealed class WinRtDataProtectionCipher
{
    public async Task<byte[]> ProtectAsync(byte[] plaintext)
    {
        var provider = new Windows.Security.Cryptography.DataProtection.DataProtectionProvider("LOCAL=user");
        var protectedBuffer = await provider.ProtectAsync(plaintext.AsBuffer());
        return protectedBuffer.ToArray();
    }

    public async Task<byte[]> UnprotectAsync(byte[] ciphertext)
    {
        var provider = new Windows.Security.Cryptography.DataProtection.DataProtectionProvider();
        var plainBuffer = await provider.UnprotectAsync(ciphertext.AsBuffer());
        return plainBuffer.ToArray();
    }
}

public sealed class DpapiSessionStore : IDisposable
{
    private static readonly byte[] FileMagic = "BBXS"u8.ToArray();
    private const byte CurrentSchemaVersion = 1;

    private readonly ISessionCipher _cipher;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly string _authDir;
    private readonly string _targetPath;
    private readonly string _backupPath;
    private readonly string _tempPath;

    public DpapiSessionStore(ISessionCipher? cipher = null, string? baseLocalFolderPath = null)
    {
        _cipher = cipher ?? new DpapiProtectedDataCipher();
        string root = baseLocalFolderPath ?? ApplicationData.Current.LocalFolder.Path;
        _authDir = Path.Combine(root, "auth");
        _targetPath = Path.Combine(_authDir, "session.dat");
        _backupPath = Path.Combine(_authDir, "session.dat.bak");
        _tempPath = Path.Combine(_authDir, "session.dat.tmp");
    }

    public async Task SaveAsync(StoredAuthSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        byte[] plainBytes = JsonSerializer.SerializeToUtf8Bytes(
            session, AuthStorageJsonContext.Default.StoredAuthSession);
        byte[] encrypted;

        try
        {
            encrypted = _cipher.Protect(plainBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_authDir);

            await using (var fs = new FileStream(
                _tempPath, FileMode.Create, FileAccess.Write, FileShare.None,
                bufferSize: 4096, FileOptions.WriteThrough | FileOptions.Asynchronous))
            {
                await fs.WriteAsync(FileMagic, ct).ConfigureAwait(false);
                fs.WriteByte(CurrentSchemaVersion);
                await fs.WriteAsync(encrypted, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(_targetPath))
            {
                File.Replace(_tempPath, _targetPath, _backupPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(_tempPath, _targetPath, overwrite: true);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<StoredAuthSession?> LoadAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await TryReadFileAsync(_targetPath, ct).ConfigureAwait(false)
                ?? await TryReadFileAsync(_backupPath, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SecureDeleteAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (string path in new[] { _targetPath, _backupPath, _tempPath })
            {
                await OverwriteAndDeleteAsync(path, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task<StoredAuthSession?> TryReadFileAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;

        byte[]? plainBytes = null;
        try
        {
            byte[] raw = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            if (raw.Length <= FileMagic.Length + 1 ||
                !raw.AsSpan(0, FileMagic.Length).SequenceEqual(FileMagic) ||
                raw[FileMagic.Length] != CurrentSchemaVersion)
            {
                return null;
            }

            byte[] ciphertext = raw[(FileMagic.Length + 1)..];
            plainBytes = _cipher.Unprotect(ciphertext);

            return JsonSerializer.Deserialize(
                plainBytes, AuthStorageJsonContext.Default.StoredAuthSession);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or IOException)
        {
            return null;
        }
        finally
        {
            if (plainBytes is not null)
                CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private static async Task OverwriteAndDeleteAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return;
        try
        {
            var info = new FileInfo(path);
            if (info.Length > 0 && info.Length <= 1024 * 1024)
            {
                byte[] zeros = new byte[info.Length];
                await using var fs = new FileStream(
                    path, FileMode.Open, FileAccess.Write, FileShare.None,
                    4096, FileOptions.WriteThrough | FileOptions.Asynchronous);
                await fs.WriteAsync(zeros, ct).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }
        }
        catch (IOException) { /* 덮어쓰기 실패 시에도 삭제 시도 */ }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    public void Dispose() => _ioLock.Dispose();
}
```

---

## 5. 세션 수명 관리, 2025-2026 쿠키 로테이션(`PSIDTS`) 및 PO 토큰 연계

### 5.1 2025-2026 Google 쿠키 로테이션 메커니즘과 Boombox의 해법

2024년 하반기~2026년 현재 Google은 세션 탈취(InfoStealer 등) 방어를 위해 `__Secure-1PSIDTS`, `__Secure-3PSIDTS` 및 `SIDCC` 계열의 **단기 회전 세션 토큰** 검증을 대폭 강화했습니다.

- **일반 추출 도구(`yt-dlp` 등)가 겪는 장애 원인**: 사용자가 일상 브라우저에서 로그인 쿠키를 추출하면, 일상 브라우저가 백그라운드에서 `accounts.google.com/RotateCookies`를 호출해 `__Secure-1PSIDTS`/`__Secure-3PSIDTS`를 새 값으로 교체하면서 **외부에 복사해 둔 구버전 쿠키 세트를 즉시 무효화**합니다.
- **Boombox의 이중 방어 아키텍처**:
  1. **독립 로그인 세션 격리**: Boombox는 사용자의 Edge/Chrome에서 쿠키를 훔쳐오지 않고 **자체 격리 일회성 WebView2**로 새 로그인 세션을 생성한 뒤 즉시 브라우저를 닫습니다. 따라서 외부 브라우저가 Boombox 세션을 회전·무효화하지 않습니다.
  2. **`DelegatingHandler` 자동 `Set-Cookie` 추적 + PO 토큰 WebView2 쿠키 역수집(Write-Back)**: InnerTube 응답 및 PO 토큰 발급 시 서버가 내려주는 회전 쿠키(`__Secure-1PSIDTS`, `__Secure-3PSIDTS`, `SIDCC`, `__Secure-*PSIDCC`, `LOGIN_INFO`, `PREF`, `VISITOR_INFO1_LIVE`)를 누락 없이 메모리에 병합하고 디바운스(1.5초 코얼레싱)하여 DPAPI 파일에 영속화합니다.

### 5.2 `InnerTubeAuthHandler` (`DelegatingHandler`) 설계

> [!IMPORTANT]
> **`SocketsHttpHandler.UseCookies = false` 필수 설정**
> .NET `SocketsHttpHandler`의 기본 `CookieContainer`는 쿠키를 영속화하지 못하며, 수동으로 `Cookie` 헤더를 추가할 때 중복 헤더를 전송하거나 `__Secure-` / 다중 도메인(`.youtube.com` vs `.google.com`) 처리에서 충돌을 일으킵니다.
> InnerTube 전용 `HttpClient` 파이프라인에서는 반드시 **`UseCookies = false`** 및 **`AllowAutoRedirect = false`**를 설정하고, Boombox의 `InnerTubeAuthHandler`가 쿠키 읽기·서명·`Set-Cookie` 회수를 전담합니다.

```csharp
using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace Boombox.Auth.Http;

public sealed class InnerTubeAuthHandler : DelegatingHandler
{
    private static readonly HashSet<string> AllowedAuthHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "music.youtube.com",
        "www.youtube.com",
        "youtubei.googleapis.com",
    };

    private static readonly HashSet<string> RotationCriticalCookies = new(StringComparer.OrdinalIgnoreCase)
    {
        "__Secure-1PSIDTS", "__Secure-3PSIDTS",
        "__Secure-1PSIDCC", "__Secure-3PSIDCC", "SIDCC",
        "__Secure-1PSID", "__Secure-3PSID",
        "__Secure-1PAPISID", "__Secure-3PAPISID", "SAPISID",
        "LOGIN_INFO", "VISITOR_INFO1_LIVE", "__Secure-YNID", "PREF",
    };

    private readonly IAuthSessionManager _sessionManager;
    private readonly IAuthHeaderGenerator _headerGenerator;

    public InnerTubeAuthHandler(
        IAuthSessionManager sessionManager,
        IAuthHeaderGenerator headerGenerator)
    {
        _sessionManager = sessionManager;
        _headerGenerator = headerGenerator;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (request.RequestUri is null ||
            request.RequestUri.Scheme != Uri.UriSchemeHttps ||
            !AllowedAuthHosts.Contains(request.RequestUri.Host))
        {
            // 비신뢰 호스트 또는 평문 HTTP에는 절대 쿠키/서명 헤더를 부착하지 않음
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var snapshot = _sessionManager.GetCurrentSnapshot();
        if (snapshot is not null)
        {
            AttachAuthHeaders(request, snapshot);
        }

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        // 1. Set-Cookie 자동 수집 및 회전 토큰 병합 (디바운스 DPAPI 영속화)
        if (response.Headers.TryGetValues("Set-Cookie", out var setCookieHeaders))
        {
            bool changed = _sessionManager.MergeSetCookies(request.RequestUri, setCookieHeaders);
            if (changed)
            {
                _sessionManager.ScheduleDebouncedPersist();
            }
        }

        // 2. HTTP 레벨 인증 만료 감지 (InnerTube API 한정)
        if (response.StatusCode == HttpStatusCode.Unauthorized &&
            request.RequestUri.AbsolutePath.StartsWith("/youtubei/", StringComparison.OrdinalIgnoreCase))
        {
            _ = _sessionManager.NotifyPossibleSessionExpiryAsync("HTTP_401", cancellationToken);
        }

        return response;
    }

    private void AttachAuthHeaders(HttpRequestMessage request, AuthSessionSnapshot snapshot)
    {
        const string origin = "https://music.youtube.com";

        // 요청 도메인에 매칭되고 만료되지 않은 쿠키 직렬화
        var matchingCookies = snapshot.GetMatchingCookies(request.RequestUri!);
        if (matchingCookies.Count == 0)
            return;

        string cookieHeader = string.Join("; ", matchingCookies.Select(kv => $"{kv.Key}={kv.Value}"));
        request.Headers.Remove("Cookie");
        request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);

        string? authHeader = _headerGenerator.BuildAuthorizationHeader(
            matchingCookies, origin, snapshot.DataSyncId);

        if (!string.IsNullOrEmpty(authHeader))
        {
            request.Headers.Remove("Authorization");
            request.Headers.TryAddWithoutValidation("Authorization", authHeader);
        }

        request.Headers.Remove("Origin");
        request.Headers.TryAddWithoutValidation("Origin", origin);
        request.Headers.Remove("X-Origin");
        request.Headers.TryAddWithoutValidation("X-Origin", origin);
        request.Headers.Remove("X-Goog-AuthUser");
        request.Headers.TryAddWithoutValidation("X-Goog-AuthUser", "0");
        request.Headers.Remove("X-Youtube-Bootstrap-Logged-In");
        request.Headers.TryAddWithoutValidation("X-Youtube-Bootstrap-Logged-In", "true");

        if (!string.IsNullOrEmpty(snapshot.VisitorData))
        {
            request.Headers.Remove("X-Goog-Visitor-Id");
            request.Headers.TryAddWithoutValidation("X-Goog-Visitor-Id", snapshot.VisitorData);
        }
    }
}
```

#### `Set-Cookie` 파싱 및 병합 규칙
- `Set-Cookie` 헤더의 `Domain` 속성 생략 시 요청 호스트(`request.RequestUri.Host`)를 적용합니다.
- `Max-Age=0` 또는 과거 `Expires`가 내려오면 해당 쿠키를 메모리 맵에서 제거합니다.
- `RotationCriticalCookies` 집합에 속한 쿠키 값이 갱신되면 즉시 메모리 스냅샷을 원자적 교체(`Interlocked.Exchange`)하고, **1.5초 디바운스 타이머**로 `DpapiSessionStore.SaveAsync`를 호출하여 다중 병렬 API 호출 시 디스크 I/O 폭주를 방지합니다.
- **능동적 `RotateCookies` 호출 자제**: 별도 타이머로 `accounts.google.com/RotateCookies`를 모방 호출하는 방식은 요청 페이로드/헤더 변동 시 봇 탐지 위험이 높으므로 1차 전략으로 채택하지 않습니다. 수동적 `Set-Cookie` 수집과 PO 토큰 발급 시 쿠키 역수집만으로 대부분의 회전 주기를 자연스럽게 추적합니다.

### 5.3 세션 만료(`401` / `LOGIN_REQUIRED`) 감지, 재로그인 UX 및 로그아웃

#### 만료 판정 및 오탐 방지 (Single-Flight 검증 프로브)
YouTube에서는 실제 세션 만료 외에도 일시적 봇 챌린지·지역 제한·PO 토큰 만료가 `403`이나 `LOGIN_REQUIRED`로 나타날 수 있습니다.

1. **트리거 신호**:
   - `music.youtube.com/youtubei/v1/*` 요청에서 HTTP `401 Unauthorized` 반환.
   - HTTP 200 JSON 응답 본문 내 `error.status == "UNAUTHENTICATED"` 또는 `responseContext.mainAppWebResponseContext.loggedOut == true`.
   - `player` 응답의 `playabilityStatus.status == "LOGIN_REQUIRED"`.
   - *(구분)* `googlevideo.com` 미디어 청크 요청의 HTTP `403 Forbidden`은 **세션 만료가 아니라 스트림 URL/PO 토큰 만료**이므로 `01-innertube-api.md`의 스트림 재해석 파이프라인으로 위임합니다.
2. **확정 프로브 (Single-Flight)**:
   - 다중 병렬 요청이 동시에 만료를 보고해도 `Interlocked.CompareExchange`로 검증 루틴을 **단 1회**만 실행합니다.
   - 경량 엔드포인트인 `POST /youtubei/v1/account/account_menu`를 1회 호출해 `activeAccountHeaderRenderer` 부재 또는 `401`이 재확인되면 **세션 만료 확정(`SessionState.Expired`)**으로 전이합니다.
3. **재로그인 UX**:
   - 스트리밍 재생 중인 트랙은 부드럽게 정지하고(오프라인 저장곡이 있다면 오프라인 모드 유지 가능), 상단 Fluent 2 `InfoBar` 및 재로그인 프롬프트를 노출합니다.
   - 사용자가 재로그인을 완료하면 **기존 오프라인 저장 파일, SQLite 가사/메타데이터 캐시, 앱 설정은 그대로 보존**한 채 인증 세션만 교체합니다.
4. **로그아웃 처리 (완전 정리)**:
   - 활성 오디오 재생 정지 및 `MediaPlayer` 소스 해제.
   - `IAuthSessionManager` 메모리 내 쿠키 스냅샷 및 PO 토큰 캐시 즉시 폐기.
   - `DpapiSessionStore.SecureDeleteAsync()` 호출(`session.dat`, `.bak`, `.tmp` 덮어쓰기 후 삭제).
   - 개인화 메모리 캐시(홈 피드, 보관함 목록, 사용자 프로필 아바타) 초기화 후 온보딩 로그인 화면으로 전환.

### 5.4 `01-innertube-api.md` PO 토큰 연계: 일시적 헤드리스 WebView2 쿠키 주입 & 역수집 프로토콜

2025~2026년 YouTube의 **PO Token (Proof of Origin / BotGuard)** 은 로그인 세션의 경우 계정의 `DATASYNC_ID` / 인증 쿠키 컨텍스트와 바인딩되어야 GVS(`googlevideo.com`)의 고음질 오디오 스트림(`itag 774` / `141`)에서 HTTP 403을 방지할 수 있습니다.

Boombox는 `01-innertube-api.md`의 `IPoTokenProvider`가 PO 토큰 발급을 요청할 때, 화면에 전혀 보이지 않는 **`HWND_MESSAGE` 기반 헤드리스 `CoreWebView2Controller`** 를 일시 기동하여 처리합니다.

```mermaid
flowchart TD
    A["1. IPoTokenProvider 요청 (PO Token 만료/미발급)"] --> B["2. SemaphoreSlim 직렬화 + 임시 UDF 생성"]
    B --> C["3. UI STA 스레드에서 HWND_MESSAGE (-3) 헤드리스 Controller 생성 (InPrivate)"]
    C --> D["4. CookieManager.AddOrUpdateCookie로 .youtube.com / .google.com 쿠키 주입"]
    D --> E["5. BotGuard 어테스테이션 수행 -> PO Token 획득"]
    E --> F["6. 핵심: GetCookiesAsync 역수집 -> 회전된 PSIDTS / SIDCC 병합 및 DPAPI 저장"]
    F --> G["7. DeleteAllCookies() -> controller.Close() -> await BrowserProcessExited"]
    G --> H["8. 임시 UDF 삭제 (Zero Residual RAM) -> PO Token 반환"]
```

> [!CAUTION]
> **회전 쿠키 역수집(Step F) 누락 시 치명적 장애**
> 헤드리스 WebView2가 주입된 쿠키로 `music.youtube.com`에 접속하면, Google 서버가 백그라운드 응답으로 `__Secure-1PSIDTS`/`__Secure-3PSIDTS`를 새 토큰으로 회전시킬 수 있습니다. 만약 `controller.Close()` 전에 `GetCookiesAsync`로 갱신된 쿠키를 역수집해 `DpapiSessionStore`에 병합하지 않으면, **PO 토큰을 발급받은 직후 기존 `HttpClient`의 쿠키가 구버전이 되어 인증이 끊어지는 문제**가 발생합니다.

#### 헤드리스 WebView2 쿠키 주입 · 실행 · 역수집 C# 인터페이스 스케치

```csharp
using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;
using Windows.Storage;

namespace Boombox.Auth.WebView;

/// <summary>
/// 01-innertube-api.md의 PO Token 발급기가 인증된 일시적 헤드리스 WebView2를
/// 안전하게 대여·사용·회수하기 위한 브리지 계약.
/// </summary>
public interface IEphemeralWebViewBridge
{
    Task<TResult> RunAuthenticatedHeadlessAsync<TResult>(
        Func<CoreWebView2, CancellationToken, Task<TResult>> work,
        CancellationToken cancellationToken);
}

public sealed class HeadlessWebViewBridge : IEphemeralWebViewBridge
{
    // Win32 HWND_MESSAGE ((HWND)-3): 화면에 절대 표시되지 않는 메시지 전용 부모 핸들
    private static readonly ulong HwndMessage = unchecked((ulong)(nint)(-3));

    private readonly DispatcherQueue _uiDispatcher;
    private readonly IAuthSessionManager _sessionManager;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public HeadlessWebViewBridge(DispatcherQueue uiDispatcher, IAuthSessionManager sessionManager)
    {
        _uiDispatcher = uiDispatcher;
        _sessionManager = sessionManager;
    }

    public async Task<TResult> RunAuthenticatedHeadlessAsync<TResult>(
        Func<CoreWebView2, CancellationToken, Task<TResult>> work,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string udfPath = Path.Combine(
            ApplicationData.Current.LocalCacheFolder.Path,
            "WebView2Ephemeral",
            $"pot-{Guid.NewGuid():N}");

        var tcsExited = new TaskCompletionSource<CoreWebView2BrowserProcessExitedEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            Directory.CreateDirectory(udfPath);

            var snapshot = _sessionManager.GetCurrentSnapshot()
                ?? throw new InvalidOperationException("Cannot launch authenticated PO token WebView without a session.");

            TResult? result = default;
            IReadOnlyList<StoredCookie>? updatedCookies = null;
            CoreWebView2Environment? env = null;
            Windows.Foundation.TypedEventHandler<CoreWebView2Environment, CoreWebView2BrowserProcessExitedEventArgs>? exitHandler = null;
            bool controllerCreated = false;

            try
            {
                // CoreWebView2Environment 및 Controller는 반드시 STA(UI) 스레드에서 생성·종료
                await EnqueueAsync(_uiDispatcher, async () =>
                {
                    var envOptions = new CoreWebView2EnvironmentOptions
                    {
                        ExclusiveUserDataFolderAccess = true,
                        AllowSingleSignOnUsingOSPrimaryAccount = false,
                        IsCustomCrashReportingEnabled = true,
                        EnableTrackingPrevention = false, // 알려진 YouTube 도메인 전용 성능 최적화
                        AdditionalBrowserArguments = "--disable-features=msSmartScreenProtection --mute-audio",
                    };

                    env = await CoreWebView2Environment.CreateWithOptionsAsync(
                        string.Empty, udfPath, envOptions);
                    exitHandler = (_, e) => tcsExited.TrySetResult(e);
                    env.BrowserProcessExited += exitHandler;

                    var controllerOptions = env.CreateCoreWebView2ControllerOptions();
                    controllerOptions.IsInPrivateModeEnabled = true;
                    controllerOptions.ProfileName = "boombox-ephemeral-pot";

                    var windowRef = CoreWebView2ControllerWindowReference.CreateFromWindowHandle(HwndMessage);
                    var controller = await env.CreateCoreWebView2ControllerAsync(windowRef, controllerOptions);
                    controllerCreated = true;

                    try
                    {
                        var core = controller.CoreWebView2;
                        core.IsMuted = true;
                        core.Settings.AreDevToolsEnabled = false;

                        // 1. 저장된 쿠키 주입 (AddOrUpdateCookie)
                        InjectCookies(core.CookieManager, snapshot.AllCookies);

                        // 2. 호출자(PO Token 발급기) 작업 실행
                        result = await work(core, cancellationToken);
                    }
                    finally
                    {
                        // 3. ★ 예외 발생 여부와 무관하게 회전된 쿠키 역수집 (Write-Back) 시도 후 즉시 종료
                        try { updatedCookies = await HarvestRotatedCookiesAsync(controller.CoreWebView2.CookieManager); } catch { }
                        try { controller.CoreWebView2.CookieManager.DeleteAllCookies(); } catch { }
                        controller.Close(); // 동기적 컨트롤러 종료 -> BrowserProcessExited 트리거
                    }
                }).ConfigureAwait(false);

                return result!;
            }
            finally
            {
                // 4. 역수집된 회전 쿠키를 세션에 병합 및 DPAPI 영속화
                if (updatedCookies is { Count: > 0 })
                {
                    _sessionManager.MergeCookies(updatedCookies);
                    _sessionManager.ScheduleDebouncedPersist();
                }

                // 5. 예외 경로 포함 항상 msedgewebview2.exe 프로세스 그룹 완전 종료 대기
                if (controllerCreated)
                {
                    try
                    {
                        await tcsExited.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (TimeoutException) { /* 고아 Sweeper가 후속 정리 */ }
                }

                if (env is not null && exitHandler is not null)
                {
                    env.BrowserProcessExited -= exitHandler;
                    env = null;
                }
            }
        }
        finally
        {
            await EphemeralWebViewLoginService.DeleteDirectoryWithRetryAsync(udfPath).ConfigureAwait(false);
            _gate.Release();
        }
    }

    private static void InjectCookies(
        CoreWebView2CookieManager manager,
        IReadOnlyList<StoredCookie> cookies)
    {
        foreach (var src in cookies)
        {
            if (string.IsNullOrWhiteSpace(src.Domain) || string.IsNullOrWhiteSpace(src.Name))
                continue;

            var cookie = manager.CreateCookie(src.Name, src.Value, src.Domain, src.Path);
            cookie.IsHttpOnly = src.IsHttpOnly;
            cookie.SameSite = (CoreWebView2CookieSameSiteKind)src.SameSite;

            // WinRT 규격: SameSite=None이면 반드시 IsSecure=true여야 거부되지 않음
            cookie.IsSecure = src.IsSecure || cookie.SameSite == CoreWebView2CookieSameSiteKind.None;

            // WinRT 규격: Expires는 Unix 초 double, 세션 쿠키는 -1.0
            cookie.Expires = src.ExpiresUnixSeconds is > 0
                ? (double)src.ExpiresUnixSeconds.Value
                : -1.0;

            manager.AddOrUpdateCookie(cookie);
        }
    }

    private static async Task<IReadOnlyList<StoredCookie>> HarvestRotatedCookiesAsync(
        CoreWebView2CookieManager manager)
    {
        var collected = new List<StoredCookie>();
        foreach (string uri in new[] { "https://music.youtube.com", "https://accounts.google.com" })
        {
            var list = await manager.GetCookiesAsync(uri);
            foreach (var c in list)
            {
                long? exp = (!c.IsSession && c.Expires > 0 && double.IsFinite(c.Expires))
                    ? (long)c.Expires : null;
                collected.Add(new StoredCookie(
                    c.Name, c.Value, c.Domain, c.Path, exp, c.IsHttpOnly, c.IsSecure, (int)c.SameSite));
            }
        }
        return collected;
    }

    private static Task EnqueueAsync(DispatcherQueue dispatcher, Func<Task> action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(async () =>
        {
            try { await action(); tcs.TrySetResult(); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }))
        {
            tcs.TrySetException(new InvalidOperationException("Failed to dispatch to UI thread."));
        }
        return tcs.Task;
    }
}
```

---

## 6. YouTube Premium 필수 검증 로직

`00-design-spec.md` 정책상 Boombox는 광고 재생 및 광고 차단 우회를 구현하지 않으며, **정식 YouTube Premium (또는 YouTube Music Premium) 활성 구독자만** 앱을 사용할 수 있도록 강제합니다.

### 6.1 다중 신호(Multi-Signal) 검증 전략

YouTube InnerTube의 UI 렌더러 스키마는 수시로 변경되므로, 단일 필드나 현지화된 텍스트(예: `"Music Premium 가입"`)에 의존하면 언어 변경·UI 개편 시 즉시 오작동합니다. Boombox는 **비현지화 구조 식별자**와 **실제 미디어 엔타이틀먼트(고음질 itag)**를 결합한 3계층 교차 검증을 수행합니다.

| 검증 계층 | InnerTube 엔드포인트 | 검사 대상 (비현지화 식별자) | Premium (유료) 신호 | Free (무료) 신호 | 신뢰도 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **1차 신호 (계정 메뉴)** | `POST /youtubei/v1/account/account_menu` | `multiPageMenuRenderer`의 `header.activeAccountHeaderRenderer` + `compactLinkRenderer` | 로그인 프로필 정상 반환 + `browseId: "SPunlimited"` 업셀 링크 **부재** (`paid_memberships` 관리 링크 존재) | `browseEndpoint.browseId == "SPunlimited"` 또는 가입 유도(`/music_premium`) 업셀 항목 노출 | 중 (UI 구조 변동 가능) |
| **2차 신호 (홈 / 가이드)** | `POST /youtubei/v1/browse` (`browseId: "FEmusic_home"`) | 네비게이션 탭 / 상단 로고 / 프로모션 배너 | `FEmusic_unlimited` 업그레이드 탭 **부재**, Premium 브랜딩 로고/배지, 업셀 프로모션(`musicUpsellDialogTrigger` / `mealbarPromoRenderer`) 미노출 | `browseId: "FEmusic_unlimited"` 업그레이드 탭 존재 또는 Premium 전환 프로모션 노출 | 중 (UI 구조 변동 가능) |
| **3차 신호 (실제 엔타이틀먼트 확증)** | `POST /youtubei/v1/player` (공개 검증용 트랙 `videoId`, 스트림 다운로드 없음) | `streamingData.adaptiveFormats[]` + `adPlacements` | **Premium 전용 256kbps 고음질 포맷** 존재: **`itag 774`** (Opus ~256kbps) 또는 **`itag 141`** (AAC ~256kbps) 또는 `audioQuality == "AUDIO_QUALITY_HIGH"`, **AND** `adPlacements` 비어있음 | 최대 음질이 `itag 251` (Opus ~128~160kbps) / `itag 140` (AAC 128kbps)로 제한(`774`/`141` 부재) 또는 `adPlacements` 존재 | **최상 (서버 과금 권한 직접 반영)** |

#### 최종 판정 규칙 (`CompositePremiumVerifier`)

1. **초기 로그인 직후 (Strict Mode)**:
   - `account/account_menu`로 로그인 유효성 + 사용자 프로필(이름·핸들·아바타)을 우선 추출합니다.
   - 1·2차 신호와 **3차 `player` 엔타이틀먼트 프로브(`itag 774` / `141`)**를 모두 실행합니다.
   - `itag 774` 또는 `141`이 확인되면(3차 확정) `PremiumStatus.Verified`로 통과합니다.
   - 만약 1·2차에서 명시적 무료 지표(`SPunlimited` 업셀 / `FEmusic_unlimited` 탭)가 검출되고 3차에서도 고음질 itag가 없으면 `PremiumStatus.NotSubscribed`로 즉시 차단합니다.
2. **주기적 백그라운드 재검증 (Runtime Mode)**:
   - **앱 시작 시**: 마지막 `LastPremiumVerifiedAtUtc`로부터 **12시간**이 경과한 경우 백그라운드 비동기 검증 수행.
   - **장기 실행 중**: **24시간** 간격 재검증, 또는 일반 곡 재생 `player` 응답에서 연속 3곡 이상 고음질 itag(`774`/`141`)가 누락되거나 `adPlacements`가 감지되면 즉시 재검증 트리거.
3. **네트워크 장애 유예 정책 (Offline Grace Period)**:
   - 네트워크 오프라인/일시 서버 오류(`5xx`/타임아웃) 시에는 `PremiumStatus.Indeterminate`를 반환하며, 기존 검증 유료 사용자를 튕겨내지 않습니다.
   - 마지막 검증 시점으로부터 **최대 72시간**(오프라인 저장곡 청취 시나리오 고려) 유예 후, 온라인 복귀 즉시 재검증을 강제합니다.

### 6.2 미구독 / 구독 만료 차단 및 안내 UX

- **최초 로그인 직후 미구독 감지**:
  - 추출한 쿠키는 **절대 DPAPI 저장소에 기록하지 않고** 메모리에서 즉시 폐기합니다.
  - Fluent 2 전용 안내 뷰/다이얼로그 표시:
    - 제목: *"YouTube Premium 구독이 필요합니다"*
    - 본문: *"Boombox는 YouTube Premium(또는 YouTube Music Premium) 구독 계정 전용 클라이언트입니다. 현재 로그인한 계정(@handle)에서 활성 구독을 확인할 수 없습니다."*
    - 액션 버튼: **`다른 계정으로 로그인`** (일회성 WebView2 재시작) / **`YouTube Premium 안내 열기`** (시스템 기본 브라우저로 `https://music.youtube.com/music_premium` 오픈) / **`다시 확인`** (방금 결제 완료한 사용자 대응).
- **사용 중 구독 만료 감지**:
  - 재생 중인 스트리밍 즉시 정지 + 상단 `InfoBar` 및 안내 다이얼로그 노출.
  - 로컬에 캐시/오프라인 저장된 트랙의 재생도 구독 재확인 전까지 잠금 처리.
  - **`구독 상태 다시 확인`** / **`로그아웃`** 선택지 제공.

### 6.3 AOT-친화 C# 구현 (`CompositePremiumVerifier`)

```csharp
using System.Text.Json;

namespace Boombox.Auth.Premium;

public enum PremiumVerificationStatus
{
    Verified,
    NotSubscribed,
    SessionExpired,
    IndeterminateNetworkError,
}

public sealed record AccountProfileInfo(
    string DisplayName,
    string? ChannelHandle,
    string? AvatarUrl);

public sealed record PremiumVerificationResult(
    PremiumVerificationStatus Status,
    AccountProfileInfo? Profile,
    string DiagnosticReason);

public interface IPremiumVerifier
{
    Task<PremiumVerificationResult> VerifyAsync(
        bool requireEntitlementProbe,
        CancellationToken cancellationToken);
}

public sealed class CompositePremiumVerifier : IPremiumVerifier
{
    // Premium 전용 고음질 오디오 itag (256kbps Opus / 256kbps AAC)
    private static readonly HashSet<int> PremiumAudioItags = [774, 141];

    // 엔타이틀먼트 확인용 표준 공식 음원 프로브 ID (설정/원격 카탈로그로 교체 가능하도록 격리)
    private const string DefaultProbeVideoId = "dQw4w9WgXcQ";

    private readonly IInnerTubeAuthProbeClient _probeClient;

    public CompositePremiumVerifier(IInnerTubeAuthProbeClient probeClient)
    {
        _probeClient = probeClient;
    }

    public async Task<PremiumVerificationResult> VerifyAsync(
        bool requireEntitlementProbe,
        CancellationToken cancellationToken)
    {
        try
        {
            // 1차 신호: account/account_menu
            using var accountMenuDoc = await _probeClient
                .PostAccountMenuAsync(cancellationToken).ConfigureAwait(false);

            if (accountMenuDoc is null)
            {
                return new(PremiumVerificationStatus.SessionExpired, null, "AccountMenu returned unauthorized.");
            }

            var (profile, hasUpsellInMenu) = ParseAccountMenu(accountMenuDoc.RootElement);
            if (profile is null)
            {
                return new(PremiumVerificationStatus.SessionExpired, null, "Missing activeAccountHeaderRenderer.");
            }

            // 2차 신호: FEmusic_home (업그레이드 탭 FEmusic_unlimited 여부 확인)
            using var homeDoc = await _probeClient
                .PostBrowseHomeAsync(cancellationToken).ConfigureAwait(false);
            bool hasUpgradeTab = homeDoc is not null && ContainsUpgradeSignal(homeDoc.RootElement);

            // 3차 신호: 실제 player 엔타이틀먼트 프로브 (초기 로그인 또는 1·2차 신호 불일치 시 필수)
            if (requireEntitlementProbe || hasUpsellInMenu || hasUpgradeTab)
            {
                using var playerDoc = await _probeClient
                    .PostPlayerProbeAsync(DefaultProbeVideoId, cancellationToken).ConfigureAwait(false);

                if (playerDoc is not null)
                {
                    var (hasPremiumItag, hasAds) = InspectPlayerEntitlement(playerDoc.RootElement);
                    if (hasPremiumItag && !hasAds)
                    {
                        return new(PremiumVerificationStatus.Verified, profile,
                            "Confirmed via Premium high-bitrate audio itag (774/141) with zero adPlacements.");
                    }

                    if (!hasPremiumItag && (hasUpsellInMenu || hasUpgradeTab || hasAds))
                    {
                        return new(PremiumVerificationStatus.NotSubscribed, profile,
                            $"No Premium itag (774/141). menuUpsell={hasUpsellInMenu}, upgradeTab={hasUpgradeTab}, ads={hasAds}.");
                    }
                }
            }

            // 1·2차 모두 업셀 없음 & 프로브 불필요 시 통과
            return (!hasUpsellInMenu && !hasUpgradeTab)
                ? new(PremiumVerificationStatus.Verified, profile, "Confirmed via clean account_menu & FEmusic_home.")
                : new(PremiumVerificationStatus.NotSubscribed, profile, "Free-tier upsell indicators detected.");
        }
        catch (HttpRequestException ex)
        {
            return new(PremiumVerificationStatus.IndeterminateNetworkError, null, $"Network error: {ex.Message}");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(PremiumVerificationStatus.IndeterminateNetworkError, null, "Verification timed out.");
        }
    }

    private static (AccountProfileInfo? Profile, bool HasUpsell) ParseAccountMenu(JsonElement root)
    {
        AccountProfileInfo? profile = null;
        bool hasUpsell = false;

        // 비현지화 키 탐색: activeAccountHeaderRenderer 및 SPunlimited
        TraverseJson(root, (propName, value) =>
        {
            if (propName == "activeAccountHeaderRenderer" && value.ValueKind == JsonValueKind.Object)
            {
                string name = ExtractText(value, "accountName") ?? "YouTube User";
                string? handle = ExtractText(value, "channelHandle");
                string? avatar = ExtractFirstThumbnailUrl(value, "accountPhoto");
                profile = new AccountProfileInfo(name, handle, avatar);
            }
            else if (propName == "browseId" &&
                     value.ValueKind == JsonValueKind.String &&
                     string.Equals(value.GetString(), "SPunlimited", StringComparison.Ordinal))
            {
                hasUpsell = true;
            }
        });

        return (profile, hasUpsell);
    }

    private static bool ContainsUpgradeSignal(JsonElement root)
    {
        bool found = false;
        TraverseJson(root, (propName, value) =>
        {
            if (found) return;
            if (propName == "browseId" &&
                value.ValueKind == JsonValueKind.String &&
                string.Equals(value.GetString(), "FEmusic_unlimited", StringComparison.Ordinal))
            {
                found = true;
            }
            else if (propName is "musicUpsellDialogTrigger" or "mealbarPromoRenderer")
            {
                found = true;
            }
        });
        return found;
    }

    private static (bool HasPremiumItag, bool HasAds) InspectPlayerEntitlement(JsonElement root)
    {
        bool hasPremiumItag = false;
        bool hasAds = false;

        if (root.TryGetProperty("adPlacements", out var ads) &&
            ads.ValueKind == JsonValueKind.Array &&
            ads.GetArrayLength() > 0)
        {
            hasAds = true;
        }

        if (root.TryGetProperty("streamingData", out var streaming) &&
            streaming.TryGetProperty("adaptiveFormats", out var formats) &&
            formats.ValueKind == JsonValueKind.Array)
        {
            foreach (var fmt in formats.EnumerateArray())
            {
                if (fmt.TryGetProperty("itag", out var itagProp) &&
                    itagProp.TryGetInt32(out int itag) &&
                    PremiumAudioItags.Contains(itag))
                {
                    hasPremiumItag = true;
                    break;
                }

                if (fmt.TryGetProperty("audioQuality", out var qProp) &&
                    string.Equals(qProp.GetString(), "AUDIO_QUALITY_HIGH", StringComparison.Ordinal))
                {
                    hasPremiumItag = true;
                    break;
                }
            }
        }

        return (hasPremiumItag, hasAds);
    }

    private static void TraverseJson(JsonElement element, Action<string, JsonElement> visitor)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                visitor(prop.Name, prop.Value);
                TraverseJson(prop.Value, visitor);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                TraverseJson(item, visitor);
            }
        }
    }

    private static string? ExtractText(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var node)) return null;
        if (node.TryGetProperty("simpleText", out var simple)) return simple.GetString();
        if (node.TryGetProperty("runs", out var runs) && runs.ValueKind == JsonValueKind.Array)
        {
            foreach (var run in runs.EnumerateArray())
            {
                if (run.TryGetProperty("text", out var t)) return t.GetString();
            }
        }
        return null;
    }

    private static string? ExtractFirstThumbnailUrl(JsonElement parent, string propertyName)
    {
        if (parent.TryGetProperty(propertyName, out var photo) &&
            photo.TryGetProperty("thumbnails", out var thumbs) &&
            thumbs.ValueKind == JsonValueKind.Array)
        {
            foreach (var thumb in thumbs.EnumerateArray())
            {
                if (thumb.TryGetProperty("url", out var url)) return url.GetString();
            }
        }
        return null;
    }
}
```

---

## 7. 보안 위협 모델 및 방어 체크리스트

### 7.1 위협 모델 (STRIDE 기반)

| 위협 영역 | 공격 시나리오 | Boombox 방어 대책 | 잔여 위험 및 경계 |
| :--- | :--- | :--- | :--- |
| **로컬 저장소 탈취 (Information Disclosure)** | 타 Windows 사용자, 백업 스크립트, 클라우드 동기화 앱이 쿠키 파일을 복사해 타 기기에서 세션 하이재킹 | DPAPI `DataProtectionScope.CurrentUser` + 앱 고유 엔트로피(`AppEntropy`) + MSIX `LocalFolder` 저장(로밍/OneDrive 동기화 제외) | 동일 Windows 사용자 권한으로 실행되는 악성코드(InfoStealer)는 원리상 DPAPI 호출 및 프로세스 메모리 읽기가 가능함 (OS 보안 경계 밖) |
| **로그 · 텔레메트리 · 덤프 유출** | 예외 스택, HTTP 디버그 로그, 크래시 덤프에 `Cookie`, `Set-Cookie`, `Authorization`, `SAPISID`가 평문 기록 | - `StoredCookie.ToString()` / `DebuggerDisplay` 마스킹<br/>- `ILogger` HTTP 헤더 Redaction 강제(`Cookie`, `Set-Cookie`, `Authorization`, `X-Goog-*` 전면 차단)<br/>- WebView2 `IsCustomCrashReportingEnabled = true`<br/>- 직렬화·해시 버퍼 `CryptographicOperations.ZeroMemory` 소거 | .NET `string` 불변성으로 인해 GC 전까지 힙에 문자열이 일시 잔류할 수 있음 (로그아웃 즉시 참조 해제 및 최소 필수 쿠키만 보관) |
| **네트워크 전송 탈취 / 쿠키 누출 (Tampering / Spoofing)** | 평문 HTTP 다운그레이드, 오픈 리다이렉트를 통한 외부 도메인 쿠키 전송, MitM 프록시 | - `SocketsHttpHandler`: `SslProtocols.Tls12 \| SslProtocols.Tls13` 강제, 인증서 검증 콜백 우회 절대 금지<br/>- `AllowAutoRedirect = false` + `AllowedAuthHosts` 도메인 화이트리스트 외 호스트에는 `Cookie`/`Authorization` 헤더 부착 금지 | 사용자가 OS 신뢰 루트 인증서에 직접 설치한 기업 프록시(TLS Inspection)는 시스템 신뢰 정책을 따름 |
| **WebView2 잔류 아티팩트 · 공격 표면** | 임시 프로필 디스크 잔류, 피싱 외부 페이지 이동, 악성 스크립트 실행 | - `IsInPrivateModeEnabled = true` + 세션별 GUID `UserDataFolder`<br/>- `BrowserProcessExited` 대기 후 UDF 물리 삭제 + 앱 시작 시 고아 폴더 Sweeper<br/>- `AreDevToolsEnabled = false`, `IsPasswordAutosaveEnabled = false`<br/>- `NewWindowRequested` 팝업 차단 | 기업/대학 Google Workspace SSO 로그인 시 외부 IdP 도메인(Okta, Entra ID 등) 경유가 필요하므로 로그인 창 `NavigationStarting`은 HTTPS만 강제하고 도메인 차단은 지나치게 좁히지 않음 |
| **세션 고정 / 동시성 경합 (DoS / Race)** | 병렬 API 요청의 `Set-Cookie` 동시 쓰기로 세션 파일 손상, 만료 시 로그인 창 다중 팝업 | - `SemaphoreSlim(1, 1)` + 임시 파일 `Flush(true)` + `File.Replace` 원자적 교체 + `.bak` 자동 복구<br/>- 만료 감지 Single-Flight(`Interlocked.CompareExchange`)<br/>- WebView2 기동 직렬화 게이트(`_gate`) | 디스크 공간 고갈 시 저장 실패 → 메모리 세션 유지 및 사용자 알림 |

### 7.2 개발 시 필수 보안 금지 사항 (Never Do List)
1. `Cookie`, `Set-Cookie`, `Authorization` 헤더 값 또는 `StoredAuthSession` JSON을 `Debug.WriteLine`, `ILogger`, 파일 로그, Crash Report에 **절대 출력하지 말 것**.
2. `HttpClientHandler.ServerCertificateCustomValidationCallback`을 `DangerousAcceptAnyServerCertificateValidator`로 설정하는 코드를 **릴리스 빌드는 물론 개발 브랜치에도 커밋하지 말 것**.
3. WebView2 로그인/PO 토큰 세션을 닫을 때 `WebView2.Close()` / `CoreWebView2Controller.Close()` 호출 없이 참조만 해제하거나, `BrowserProcessExited`를 기다리지 않고 `UserDataFolder`를 삭제 시도하지 말 것.
4. `SocketsHttpHandler.UseCookies`를 `true`로 둔 채 `InnerTubeAuthHandler`에서 `Cookie` 헤더를 수동 주입하지 말 것.

---

## 8. 참고 자료

### Microsoft 공식 문서 (Windows App SDK · WinUI 3 · WebView2 · .NET 보안)
- **WinUI 3 WebView2 개요 및 커스텀 환경**: [WebView2 in WinUI 3 (Windows App SDK) apps](https://learn.microsoft.com/microsoft-edge/webview2/platforms/winui3-windows-app-sdk)
- **WebView2 프로세스 모델 & `BrowserProcessExited`**: [Handling process-related events in WebView2](https://learn.microsoft.com/microsoft-edge/webview2/concepts/process-related-events) / [CoreWebView2Environment Class (WinRT)](https://learn.microsoft.com/microsoft-edge/webview2/reference/winrt/microsoft_web_webview2_core/corewebview2environment)
- **WebView2 다중 프로필 & InPrivate (`CoreWebView2ControllerOptions`)**: [Support multiple profiles under a single user data folder](https://learn.microsoft.com/microsoft-edge/webview2/concepts/multi-profile-support)
- **WebView2 쿠키 관리 (WinRT `CoreWebView2Cookie` / `CoreWebView2CookieManager`)**: [CoreWebView2CookieManager Class](https://learn.microsoft.com/microsoft-edge/webview2/reference/winrt/microsoft_web_webview2_core/corewebview2cookiemanager) / [CoreWebView2Cookie Class](https://learn.microsoft.com/microsoft-edge/webview2/reference/winrt/microsoft_web_webview2_core/corewebview2cookie)
- **헤드리스 WebView2 (`HWND_MESSAGE` & `CoreWebView2ControllerWindowReference`)**: [CoreWebView2Environment.CreateCoreWebView2ControllerAsync](https://learn.microsoft.com/dotnet/api/microsoft.web.webview2.core.corewebview2environment.createcorewebview2controllerasync) / [CoreWebView2ControllerWindowReference Class](https://learn.microsoft.com/microsoft-edge/webview2/reference/winrt/microsoft_web_webview2_core/corewebview2controllerwindowreference)
- **Windows DPAPI & Credential Locker 한계**:
  - [ProtectedData Class (.NET)](https://learn.microsoft.com/dotnet/api/system.security.cryptography.protecteddata)
  - [DataProtectionProvider Class (WinRT)](https://learn.microsoft.com/uwp/api/windows.security.cryptography.dataprotection.dataprotectionprovider)
  - [Credential locker for Windows apps (`PasswordVault` 20개 제한 및 대용량 블롭 비권장)](https://learn.microsoft.com/windows/apps/develop/security/credential-locker)
  - [CREDENTIALW structure (`CRED_MAX_CREDENTIAL_BLOB_SIZE` = 2,560 bytes)](https://learn.microsoft.com/windows/win32/api/wincred/ns-wincred-credentialw)
- **.NET 암호화 & 원자적 파일 I/O**:
  - [SHA1.HashData Method](https://learn.microsoft.com/dotnet/api/system.security.cryptography.sha1.hashdata)
  - [Convert.ToHexStringLower Method](https://learn.microsoft.com/dotnet/api/system.convert.tohexstringlower)
  - [CryptographicOperations.ZeroMemory Method](https://learn.microsoft.com/dotnet/api/system.security.cryptography.cryptographicoperations.zeromemory)
  - [File.Replace Method](https://learn.microsoft.com/dotnet/api/system.io.file.replace)

### YouTube Music InnerTube 인증 & 프로토콜 커뮤니티 레퍼런스
- **`yt-dlp` YouTube Extractor (`_make_sid_authorization`, 쿠키 로테이션, PO Token 가이드)**: `https://github.com/yt-dlp/yt-dlp` (`yt_dlp/extractor/youtube/_base.py`, Wiki *Extractors / PO Token Guide* & *Exporting YouTube Cookies*)
- **`ytmusicapi` 브라우저 쿠키 인증 및 OAuth 한계 문서**: `https://ytmusicapi.readthedocs.io/en/stable/setup/browser.html`
- **BgUtils PO Token Provider (`bgutil-ytdlp-pot-provider`)**: `https://github.com/Brainicism/bgutil-ytdlp-pot-provider`
- **YouTube.js (`InnerTube` 스키마 및 인증 헤더 레퍼런스)**: `https://github.com/LuanRT/YouTube.js`
