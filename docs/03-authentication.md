# Boombox Deck 인증 및 세션 아키텍처 설계서

- **문서 ID**: `03-authentication.md`
- **상위 명세**: [`00-design-spec.md`](00-design-spec.md)
- **연계 문서**: [01-innertube-api.md](./01-innertube-api.md) (InnerTube 프로토콜 · PO 토큰 발급 연계), [02-native-playback.md](./02-native-playback.md) (네이티브 오디오 재생 · 2단계 초절전)
- **타겟 플랫폼**: Windows 11 22H2 (Build 22621+) · WinUI 3 (Windows App SDK) · .NET 11 · MSIX (`x64` / `ARM64`)
- **계정 정책**: Google 로그인 필수 + YouTube Premium 구독 필수 (단일 기본 계정 고정, 브랜드 계정 전환 미지원)

> [!WARNING]
> **비공개 InnerTube 리버스 엔지니어링 영역 격리 원칙**
> YouTube Music의 `SAPISIDHASH` 접미사(`_u`), 쿠키 이름/회전 규칙(`__Secure-1PSIDTS`/`__Secure-3PSIDTS`), PO 토큰(BotGuard) 바인딩, Premium 검증 신호(`account/account_menu`, `FEmusic_home`)는 Google의 비공개 내부 프로토콜에 기반하며 사전 예고 없이 변경될 수 있습니다.
> Boombox Deck은 이러한 변동 가능 영역을 `IAuthSessionProvider`, `IPoTokenProvider`, `IPremiumEntitlementVerifier` 인터페이스 및 전담 모듈(`SapisidHashGenerator`, `DpapiSessionStore`, `EphemeralWebViewLoginService`, `AuthenticatedEphemeralWebViewRunner`) 뒤에 격리하여, 프로토콜 변경 시 최소 단위 모듈 교체만으로 대응할 수 있도록 설계합니다.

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
        App->>Http: 저장 전 세션으로 account_menu + FEmusic_home 호출
        Http->>YTM: Authorization (SAPISIDHASH) + Cookie 전송
        YTM-->>Http: 계정 메뉴 / 홈(업그레이드 프로모션 유무) 응답
        alt Premium 확인 성공
            App->>Store: Source Gen JSON -> DPAPI(LOCAL=user) -> 원자적 파일 교체
            App->>User: 메인 UI 진입
        else 미구독 계정
            App->>User: AuthGateView 차단 화면 안내 (구독 다시 확인 / 다른 계정으로 로그인)
        end
    end

    rect rgb(255, 250, 235)
        Note over App, YTM: Phase 3 — 일반 API 호출 & 2025-2026 쿠키 자동 로테이션
        App->>Http: InnerTube API 요청 (browse / search / next / player)
        Http->>Http: SAPISIDHASH / 1PHASH / 3PHASH 계산 및 헤더 주입
        Http->>YTM: HTTPS POST (UseCookies=false, AllowAutoRedirect=false)
        YTM-->>Http: 응답 + Set-Cookie (__Secure-1PSIDTS / 3PSIDTS / SIDCC)
        Http->>Store: 핵심 쿠키는 즉시 저장 / 기타 쿠키는 3초 디바운스 DPAPI 저장
    end

    rect rgb(245, 240, 255)
        Note over App, YTM: Phase 4 — PO 토큰 복구 발급 (403/UNPLAYABLE/SABR 시에만)
        Http->>App: 재생 복구(forceRefresh) 시 PO Token 민팅 요청
        App->>PoWV: 격리 UDF + HWND_MESSAGE(STATIC) 헤드리스 Controller 생성
        App->>PoWV: CookieManager.AddOrUpdateCookie (저장 쿠키 주입)
        PoWV->>YTM: muted watch 페이지 이동 -> /player 요청 및 ytcfg 포착
        YTM-->>PoWV: PO Token + 회전된 쿠키 (선택)
        App->>PoWV: ExtractAllowedCookiesAsync -> MergeCookiesFromWebViewAsync (세대 검사)
        App->>PoWV: DeleteAllCookies -> Close() -> BrowserProcessExited 대기
        App->>App: 임시 UDF 삭제 & 메모리 6시간 PO Token 캐시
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
   - `AdditionalBrowserArguments = "--disable-features=DeviceBoundSessions,EnableBoundSessionCredentials"`: 기기 결합 세션을 끕니다. Google은 이를 지원하는 브라우저의 로그인을 그 브라우저만 가진 키에 묶고, `__Secure-1PSIDRTS`/`__Secure-3PSIDRTS`(10분 만료)를 그 키로만 갱신하게 합니다. 앱은 쿠키만 보관하고 프로필(키 포함)을 삭제하므로 이런 세션은 갱신할 수 없어 몇 시간 안에 끝납니다. PO 토큰용 WebView2에도 같은 인자를 씁니다.
   - `IsCustomCrashReportingEnabled = true`: WebView2 크래시 덤프가 Microsoft 외부 서버로 자동 전송되지 않도록 차단(메모리 내 쿠키 유출 예방).
3. **`CoreWebView2ControllerOptions` (WinAppSDK 1.5+ 지원)**:
   - `var controllerOptions = env.CreateCoreWebView2ControllerOptions();`
   - `controllerOptions.IsInPrivateModeEnabled = true;`
   - `controllerOptions.ProfileName = "boombox-ephemeral-auth";`
   - `await webView.EnsureCoreWebView2Async(env, controllerOptions);`
   - **설계 의도**: InPrivate(오프더레코드) 프로필을 사용하면 쿠키·로그인 자격 증명·방문 기록이 디스크의 `Cookies`/`Login Data` SQLite DB에 영속 기록되지 않습니다. 단, Microsoft Learn 공식 문서에 명시된 대로 InPrivate 모드에서도 `UserDataFolder` 내 기본 프로필 스캐폴딩·셰이더 캐시는 생성되므로 **종료 후 디렉터리 물리 삭제가 여전히 필수**입니다.
4. **`CoreWebView2Settings` / `CoreWebView2Profile` 잠금 및 소유 창 배치**:
   - `Profile.IsPasswordAutosaveEnabled = false`, `Profile.IsGeneralAutofillEnabled = false`
   - `Settings.AreDevToolsEnabled = false`, `Settings.AreDefaultContextMenusEnabled = false`, `Settings.IsStatusBarEnabled = false`, `Settings.AreBrowserAcceleratorKeysEnabled = false`
   - `NewWindowRequested`: 팝업 창 생성을 차단(`e.Handled = true`)하고, `SignInHosts` (`accounts.google.com`, `accounts.youtube.com`)는 현재 WebView 내부 이동, 사용자 클릭에 의한 `HelpHosts` (`support.google.com`, `policies.google.com`)만 외부 기본 브라우저(`Launcher.LaunchUriAsync`)로 엽니다. `PermissionRequested`는 모두 거부합니다.
   - **창 소유권 및 배치 (`WindowLifecyclePolicy`)**: `GWLP_HWNDPARENT` (`SetWindowLongPtr`)로 로그인 창(기본 `520 × 700 DIP`)을 메인 창의 소유 창으로 묶고, `WindowLifecyclePolicy.PlaceSignInWindow`로 AuthGate 중앙 패널(Cancel 버튼)을 가리지 않도록 작업 영역 내 우측/좌측에 배치합니다.
   - **비정상/조기 종료 정리**: 앱 종료 시 UI 스레드에서 `Shutdown()`으로 열린 로그인 창을 닫고, UI 스레드 종료 후 `Program.cs`가 `EphemeralWebViewLoginService.CleanUpAfterShutdown(TimeSpan.FromSeconds(3))`를 호출해 남은 브라우저 프로세스 종료를 기다린 뒤 임시 폴더를 삭제합니다.

> [!IMPORTANT]
> **Google "This browser or app may not be secure" 차단 회피 수칙**
> Google은 자동화 도구나 변조된 임베디드 WebView에서의 로그인을 차단합니다. WebView2 로그인 시 다음 규칙을 엄격히 지켜야 합니다.
> 1. `--enable-automation`, `--headless` 같은 자동화 탐지 플래그를 **절대 추가하지 말 것**.
> 2. `CoreWebView2Settings.UserAgent`를 임의로 덮어쓰지 말 것. Edge WebView2 기본 UA는 Chromium 엔진의 TLS 지문(JA3/JA4) 및 `Sec-CH-UA` Client Hints 헤더와 일치하므로, UA만 Chrome 문자열로 바꾸면 오히려 불일치 탐지로 차단됩니다.
> 3. OAuth 엔드포인트(`accounts.google.com/o/oauth2/v2/auth`, RFC 8252 강제 차단 대상)가 아니라 **표준 1st-party 로그인 진입 URL**인 `https://accounts.google.com/ServiceLogin?service=youtube&uilel=3&passive=true&continue=https%3A%2F%2Fmusic.youtube.com%2F`를 사용합니다.
> 4. 향후 Google이 WebView2 자체를 전면 차단할 경우를 대비해, 로그인 화면에 오류 감지(`NavigationCompleted` + DOM 텍스트 탐지) 및 진단 안내 배너를 배치합니다.

### 2.2 로그인 완료 감지 기준 및 도메인별 쿠키 추출

단순히 `NavigationCompleted`에서 `music.youtube.com` URL만 검사하면 **비로그인 상태의 YouTube Music 홈**이나 **계정 동의(`consent.youtube.com`) / 리다이렉트 중간 단계**에서 오탐(False Positive)이 발생합니다. Boombox는 **3중 완료 판정 게이트**를 적용합니다.

1. **Gate 1 — URL / 도메인 확인**:
   - `Uri.Scheme == Uri.UriSchemeHttps`
   - `Uri.Host.Equals("music.youtube.com", StringComparison.OrdinalIgnoreCase)`
   - 경로가 `/signin`, `/accounts`, `/logout`, `/error`, `/consent` 등이 아닌 정상 서비스 페이지(`/` 등).
2. **Gate 2 — 핵심 인증 쿠키 실존 확인**:
   - `CoreWebView2.CookieManager.GetCookiesAsync("https://music.youtube.com")` 조회 결과에 아래 조건을 **모두** 충족:
     - 서명 키 존재: `__Secure-3PAPISID` **또는** `SAPISID` (비어있지 않음)
     - 세션 토큰 존재: `__Secure-3PSID` **또는** `SID` (비어있지 않음)
     - 로그인 식별자 존재: `LOGIN_INFO` (비어있지 않으며 길이가 충분히 유효, 로그아웃 마커 아님)
3. **Gate 3 — 런타임 부트스트랩 컨텍스트 확인 (`ytcfg`)**:
   - `CoreWebView2.ExecuteScriptAsync(...)`로 페이지 내 `window.ytcfg`에서 로그인 상태 및 필수 메타데이터를 1회 추출(`YtCfgBootstrapPayload`):
     - `LOGGED_IN === true` 확인
     - `DATASYNC_ID` (예: 기본 계정 `"userId||"` 또는 브랜드 계정 `"pageId||userId"` → `SapisidHashGenerator.ExtractUserSessionId`가 `||` 오른쪽이 있으면 오른쪽, 없으면 왼쪽을 `userSessionId`로 추출)
     - `VISITOR_DATA` (`X-Goog-Visitor-Id` 초기값)
     - `INNERTUBE_CLIENT_VERSION` (예: `"1.20261125.01.00"`, `WEB_REMIX` 최신 버전 동기화)
     - `INNERTUBE_API_KEY` (`/youtubei/v1/*?key=...` 호출에 사용)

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

> [!NOTE]
> 실제 구현(`Auth/EphemeralWebViewLoginService.cs`)은 `WindowId? owner`를 받아 `GWLP_HWNDPARENT` 소유 창(`520 × 700 DIP`, 제목 `Loc.Get("LoginWindow_Title")`)을 AuthGate 패널 옆에 배치하고(`WindowLifecyclePolicy.PlaceSignInWindow`), `YtCfgBootstrapPayload`로 `ApiKey`까지 함께 추출하며, `NewWindowRequested`는 `SignInHosts`만 인라인 허용하고 `HelpHosts`만 외부 브라우저로 엽니다. 또한 `Shutdown()` / `CleanUpAfterShutdown()`으로 앱 종료 시 열린 로그인 창과 임시 폴더를 정리하며 `AdditionalBrowserArguments`는 사용하지 않습니다.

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
                        AdditionalBrowserArguments = GoogleSessionBrowserArguments,
                        IsCustomCrashReportingEnabled = true,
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
                        Title = Boombox.Core.Loc.Get("LoginWindow_Title"), // "Boombox Deck — Google 계정 로그인"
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
                        // 팝업 생성 차단: SignInHosts는 인라인 이동, HelpHosts는 외부 브라우저로 열기
                        args.Handled = true;
                        if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var popupUri) ||
                            popupUri.Scheme != Uri.UriSchemeHttps)
                            return;

                        if (popupUri.Host.Equals("accounts.google.com", StringComparison.OrdinalIgnoreCase) ||
                            popupUri.Host.Equals("accounts.youtube.com", StringComparison.OrdinalIgnoreCase))
                            sender.Navigate(popupUri.AbsoluteUri);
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
                double expiresUnix = (!c.IsSession && c.Expires > 0 && double.IsFinite(c.Expires))
                    ? c.Expires
                    : -1.0;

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
   - `ytcfg.DATASYNC_ID`는 기본 계정에서 `"userId||"`, 브랜드 계정에서 `"pageId||userId"` 형태입니다. `SapisidHashGenerator.ExtractUserSessionId`는 `"||"` 기준으로 나누어 **오른쪽이 비어 있지 않으면 오른쪽을, 비어 있으면 왼쪽**을 `userSessionId`로 추출합니다.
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

### 3.3 AOT-친화 C# 구현 (`Auth/SapisidHashGenerator.cs`)

.NET의 정적 원샷 API `SHA1.HashData(ReadOnlySpan<byte>, Span<byte>)`와 `Convert.ToHexStringLower`를 사용해 불필요한 힙 할당과 리플렉션을 제거하고, 서명 입력 버퍼는 `CryptographicOperations.ZeroMemory`로 즉시 소거합니다.

```csharp
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Boombox.Auth;

public sealed class SapisidHashGenerator
{
    public const string DefaultOrigin = "https://music.youtube.com";

    public static string? ExtractUserSessionId(string? dataSyncId)
    {
        if (string.IsNullOrWhiteSpace(dataSyncId))
            return null;

        // DATASYNC_ID: 기본 계정 "userId||", 브랜드 계정 "pageId||userId"
        var separatorIndex = dataSyncId.IndexOf("||", StringComparison.Ordinal);
        if (separatorIndex >= 0)
        {
            var right = dataSyncId[(separatorIndex + 2)..].Trim();
            if (right.Length > 0)
                return right;

            var left = dataSyncId[..separatorIndex].Trim();
            return left.Length > 0 ? left : null;
        }

        var whole = dataSyncId.Trim();
        return whole.Length > 0 ? whole : null;
    }

    public string? BuildAuthorizationHeader(
        string? sapisid,
        string? sapisid1p,
        string? sapisid3p,
        string? dataSyncId = null,
        string origin = DefaultOrigin,
        long? unixTimestampSeconds = null)
    {
        var ts = unixTimestampSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var userSessionId = ExtractUserSessionId(dataSyncId);

        var primarySapisid = !string.IsNullOrEmpty(sapisid) ? sapisid : sapisid3p;
        var parts = new List<string>(3);

        if (!string.IsNullOrEmpty(primarySapisid))
            parts.Add(FormatScheme("SAPISIDHASH", primarySapisid, origin, ts, userSessionId));

        if (!string.IsNullOrEmpty(sapisid1p))
            parts.Add(FormatScheme("SAPISID1PHASH", sapisid1p, origin, ts, userSessionId));

        if (!string.IsNullOrEmpty(sapisid3p))
            parts.Add(FormatScheme("SAPISID3PHASH", sapisid3p, origin, ts, userSessionId));

        return parts.Count > 0 ? string.Join(' ', parts) : null;
    }

    private static string FormatScheme(
        string scheme, string cookieValue, string origin, long timestamp, string? userSessionId)
    {
        var tsText = timestamp.ToString(CultureInfo.InvariantCulture);
        var input = string.IsNullOrEmpty(userSessionId)
            ? $"{tsText} {cookieValue} {origin}"
            : $"{userSessionId} {tsText} {cookieValue} {origin}";

        var byteCount = Encoding.UTF8.GetByteCount(input);
        byte[]? rented = null;
        Span<byte> utf8Bytes = byteCount <= 512 ? stackalloc byte[byteCount] : (rented = new byte[byteCount]);
        Span<byte> hashBytes = stackalloc byte[SHA1.HashSizeInBytes];
        try
        {
            Encoding.UTF8.GetBytes(input, utf8Bytes);
            SHA1.HashData(utf8Bytes, hashBytes);
            var hex = Convert.ToHexStringLower(hashBytes);
            return string.IsNullOrEmpty(userSessionId)
                ? $"{scheme} {tsText}_{hex}"
                : $"{scheme} {tsText}_{hex}_u";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(utf8Bytes);
            CryptographicOperations.ZeroMemory(hashBytes);
            if (rented is not null)
                CryptographicOperations.ZeroMemory(rented);
        }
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

#### DPAPI 구현 API 선택: WinRT `DataProtectionProvider("LOCAL=user")`

Boombox Deck은 외부 `System.Security.Cryptography.ProtectedData` NuGet 패키지를 추가하지 않고, Windows App SDK / WinRT에 기본 포함된 CNG DPAPI-NG API **`Windows.Security.Cryptography.DataProtection.DataProtectionProvider("LOCAL=user")`**를 직접 사용합니다.

| 항목 | `DataProtectionProvider("LOCAL=user")` (Boombox Deck 채택) | `System.Security.Cryptography.ProtectedData` (미사용) |
| :--- | :--- | :--- |
| **하부 엔진** | CNG DPAPI-NG (`NCryptProtectSecret`, `LOCAL=user` 디스크립터 — 현재 Windows 사용자·로컬 기기 바인딩) | Win32 레거시 DPAPI (`CryptProtectData`) |
| **추가 패키지** | **불필요** (CsWinRT 내장, Enterprise Capability 불필요) | 별도 `System.Security.Cryptography.ProtectedData` NuGet 필요 |
| **NativeAOT / R2R 호환성** | 완전 호환 (비동기 `ProtectAsync` / `UnprotectAsync`) | 호환되나 미채택 |

### 4.2 저장 포맷, 원자적 교체 및 안전한 완전 삭제

```text
%LOCALAPPDATA%\Packages\<BoomboxDeck_PFN>\LocalState\auth\
├── session.dat             # [4B Magic "BMBX"][1B SchemaVersion=1][DPAPI-NG Ciphertext]
└── session.dat.<guid>.tmp  # 쓰기 중 임시 파일 (완료 후 File.Replace로 즉시 교체)
```

1. **직렬화**: `System.Text.Json` Source Generation (`AuthJsonContext` — `PersistedAuthSession`)으로 UTF-8 `byte[]` 생성 (리플렉션 0%, NativeAOT 완전 호환).
2. **암호화 & 평문 소거**: `new DataProtectionProvider("LOCAL=user").ProtectAsync(plaintext.AsBuffer())`로 암호화한 뒤 `finally`에서 `CryptographicOperations.ZeroMemory(plaintext)` 실행.
3. **원자적 커밋 (`DpapiSessionStore.SaveAsync`)**:
   - `SemaphoreSlim(1, 1)`으로 동시 파일 I/O 직렬화 (`AuthSessionManager`는 별도 `_persistLock`으로 로그아웃 `DeleteAsync`와의 경합 차단).
   - `session.dat.<guid>.tmp`에 `[B, M, B, X, 0x01]` + 암호문 기록 후 `FlushAsync` 수행.
   - 기존 `session.dat`이 있으면 `File.Replace(tempPath, path, destinationBackupFileName: null, ignoreMetadataErrors: true)`로 원자적 교체(`.bak` 백업 파일은 생성하지 않음), 없으면 `File.Move(tempPath, path, overwrite: true)`.
4. **로드 (`DpapiSessionStore.LoadAsync`)**: 5바이트 매직 헤더(`"BMBX\x01"`) 검사 후 `new DataProtectionProvider().UnprotectAsync(...)`로 복호화하며, 헤더 불일치/손상 시 `null`을 반환해 재로그인을 유도합니다.
5. **로그아웃 시 완전 삭제 (`DpapiSessionStore.DeleteAsync`)**:
   - 메모리 내 세션/쿠키 참조 해제 및 세대 번호(`_sessionGeneration`) 증가.
   - `session.dat`을 파일 길이만큼 `0x00` 바이트(최대 64 KiB 청크 반복)로 덮어쓴 뒤 `FlushAsync` 후 `File.Delete` 수행. *(참고: 현대 SSD의 Wear Leveling 특성상 물리 플래시 셀 소거는 OS 레벨에서 보장할 수 없으나, 파일 내용 자체가 DPAPI-NG로 암호화되어 있고 논리 덮어쓰기+삭제를 병행합니다.)*

### 4.3 AOT-친화 C# 구현 (`Auth/DpapiSessionStore.cs`)

```csharp
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Boombox.Core.Models;
using Windows.Security.Cryptography.DataProtection;

namespace Boombox.Auth;

public sealed record PersistedAuthSession(
    IReadOnlyList<StoredCookie> Cookies,
    AuthBootstrapMetadata Metadata,
    PremiumVerificationResult? LastPremiumVerification,
    DateTimeOffset SavedAtUtc);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PersistedAuthSession))]
[JsonSerializable(typeof(StoredCookie))]
[JsonSerializable(typeof(AuthBootstrapMetadata))]
[JsonSerializable(typeof(PremiumVerificationResult))]
internal sealed partial class AuthJsonContext : JsonSerializerContext;

public sealed class DpapiSessionStore
{
    private static readonly byte[] MagicHeader = [(byte)'B', (byte)'M', (byte)'B', (byte)'X', 0x01];
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    private static string GetSessionFilePath()
    {
        var authDir = Path.Combine(Boombox.Storage.AppDataPaths.GetLocalFolderPath(), "auth");
        Directory.CreateDirectory(authDir);
        return Path.Combine(authDir, "session.dat");
    }

    public async Task<PersistedAuthSession?> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = GetSessionFilePath();
            if (!File.Exists(path)) return null;

            var envelope = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            if (envelope.Length <= MagicHeader.Length || !envelope.AsSpan(0, MagicHeader.Length).SequenceEqual(MagicHeader))
                return null;

            var protectedBytes = envelope[MagicHeader.Length..];
            var provider = new DataProtectionProvider();
            var unprotectedBuffer = await provider.UnprotectAsync(protectedBytes.AsBuffer()).AsTask(cancellationToken).ConfigureAwait(false);
            var plaintext = unprotectedBuffer.ToArray();
            try
            {
                return JsonSerializer.Deserialize(plaintext, AuthJsonContext.Default.PersistedAuthSession);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveAsync(PersistedAuthSession session, CancellationToken cancellationToken = default)
    {
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = GetSessionFilePath();
            var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
            var plaintext = JsonSerializer.SerializeToUtf8Bytes(session, AuthJsonContext.Default.PersistedAuthSession);
            try
            {
                var provider = new DataProtectionProvider("LOCAL=user");
                var protectedBuffer = await provider.ProtectAsync(plaintext.AsBuffer()).AsTask(cancellationToken).ConfigureAwait(false);
                var protectedBytes = protectedBuffer.ToArray();

                var envelope = new byte[MagicHeader.Length + protectedBytes.Length];
                MagicHeader.CopyTo(envelope, 0);
                protectedBytes.CopyTo(envelope, MagicHeader.Length);

                await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                {
                    await fs.WriteAsync(envelope, cancellationToken).ConfigureAwait(false);
                    await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                if (File.Exists(path))
                    File.Replace(tempPath, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
                else
                    File.Move(tempPath, path, overwrite: true);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
                if (File.Exists(tempPath))
                    try { File.Delete(tempPath); } catch { }
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task DeleteAsync(CancellationToken cancellationToken = default)
    {
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = GetSessionFilePath();
            if (!File.Exists(path)) return;

            try
            {
                var length = new FileInfo(path).Length;
                if (length > 0)
                {
                    var zeros = new byte[Math.Min(length, 65536)];
                    await using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
                    long remaining = length;
                    while (remaining > 0)
                    {
                        var toWrite = (int)Math.Min(remaining, zeros.Length);
                        await fs.WriteAsync(zeros.AsMemory(0, toWrite), cancellationToken).ConfigureAwait(false);
                        remaining -= toWrite;
                    }
                    await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch { }
            finally
            {
                try { File.Delete(path); } catch { }
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }
}
```

---

## 5. 세션 수명 관리, 2025-2026 쿠키 로테이션(`PSIDTS`) 및 PO 토큰 연계

### 5.1 2025-2026 Google 쿠키 로테이션 메커니즘과 Boombox의 해법

2024년 하반기~2026년 현재 Google은 세션 탈취(InfoStealer 등) 방어를 위해 `__Secure-1PSIDTS`, `__Secure-3PSIDTS` 및 `SIDCC` 계열의 **단기 회전 세션 토큰** 검증을 대폭 강화했습니다.

- **일반 추출 도구(`yt-dlp` 등)가 겪는 장애 원인**: 사용자가 일상 브라우저에서 로그인 쿠키를 추출하면, 일상 브라우저가 백그라운드에서 `accounts.google.com/RotateCookies`를 호출해 `__Secure-1PSIDTS`/`__Secure-3PSIDTS`를 새 값으로 교체하면서 **외부에 복사해 둔 구버전 쿠키 세트를 즉시 무효화**합니다.
- **Boombox의 방어 아키텍처 (`AuthSessionManager`)**:
  1. **독립 로그인 세션 격리**: Boombox는 사용자의 Edge/Chrome에서 쿠키를 훔쳐오지 않고 **자체 격리 일회성 WebView2**로 새 로그인 세션을 생성한 뒤 즉시 브라우저를 닫습니다. 따라서 외부 브라우저가 Boombox 세션을 회전·무효화하지 않습니다.
  2. **차등 영속화 + 세대(`_sessionGeneration`) 보호**:
     - `CriticalRotationCookies` (`__Secure-1PSIDTS`, `__Secure-3PSIDTS`, `SIDCC`, `__Secure-1PSIDCC`, `__Secure-3PSIDCC`, `LOGIN_INFO`, `SAPISID`, `__Secure-1PAPISID`, `__Secure-3PAPISID`)가 변경되면 디바운스를 기다리지 않고 **즉시** `DpapiSessionStore.SaveAsync`로 영속화합니다.
     - 그 외 일반 쿠키 변경은 **3초 디바운스**(`ScheduleDebouncedPersist`)로 병합 저장해 디스크 I/O를 줄입니다.
     - 로그아웃/계정 전환 시 `_sessionGeneration`이 증가하며, 이전 세대에서 시작한 백그라운드 `Set-Cookie` 또는 WebView2 역수집 응답은 폐기되어 구 계정이 디스크에 되살아나는 것을 차단합니다.

### 5.2 `InnerTubeAuthHandler` (`Auth/InnerTubeAuthHandler.cs`) 설계

> [!IMPORTANT]
> **`SocketsHttpHandler.UseCookies = false` & `AllowAutoRedirect = false` 필수 설정**
> .NET `SocketsHttpHandler`의 기본 `CookieContainer`는 쿠키를 영속화하지 못하며, 자동 리다이렉트를 켜두면 수동으로 추가한 `Cookie` 헤더가 교차 호스트 리다이렉트로 누출될 수 있습니다.
> 따라서 `InnerTubeAuthHandler`는 **`UseCookies = false`** · **`AllowAutoRedirect = false`** · `AutomaticDecompression = DecompressionMethods.All` · `PooledConnectionLifetime = 10분` · `EnableMultipleHttp2Connections = true`를 사용하고, HTTPS 리다이렉트(최대 **`MaxRedirects = 5`홉**)를 직접 추적하며 홉마다 인증 헤더를 재계산합니다.

```csharp
using System.Net;
using Boombox.Core.Abstractions;

namespace Boombox.Auth;

public sealed partial class InnerTubeAuthHandler : DelegatingHandler
{
    private const int MaxRedirects = 5;
    private static readonly Uri MusicOrigin = new("https://music.youtube.com");
    private readonly IAuthSessionProvider _authSession;

    public InnerTubeAuthHandler(IAuthSessionProvider authSession)
        : base(new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            EnableMultipleHttp2Connections = true
        })
    {
        _authSession = authSession;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var manager = _authSession as AuthSessionManager;
        var generation = manager?.SessionGeneration;
        var current = request;

        for (var hop = 0; ; hop++)
        {
            await ApplyAuthHeadersAsync(current, cancellationToken).ConfigureAwait(false);
            var response = await base.SendAsync(current, cancellationToken).ConfigureAwait(false);

            var uri = current.RequestUri;
            if (uri is not null &&
                IsAuthenticatedTarget(uri) &&
                response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            {
                if (manager is not null)
                    await manager.MergeResponseCookiesAsync(uri, setCookies, generation, cancellationToken).ConfigureAwait(false);
                else
                    await _authSession.MergeResponseCookiesAsync(uri, setCookies, cancellationToken).ConfigureAwait(false);
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized &&
                manager is not null &&
                generation == manager.SessionGeneration)
            {
                manager.NotifySessionInvalidated();
            }

            if (hop >= MaxRedirects || !TryCreateRedirect(current, response, out var next))
                return response;

            response.Dispose();
            current = next;
        }
    }

    private async Task ApplyAuthHeadersAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Remove("Cookie");
        request.Headers.Remove("Authorization");

        var uri = request.RequestUri;
        if (uri is null || !IsAuthenticatedTarget(uri))
            return;

        var cookieHeader = await _authSession.BuildCookieHeaderAsync(uri, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(cookieHeader))
            request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);

        // SAPISIDHASH Authorization / X-Goog-AuthUser / Bootstrap 헤더는 music.youtube.com, www.youtube.com에만 첨부
        if (IsYouTubeMusicApiHost(uri.Host))
        {
            var authHeader = await _authSession.BuildAuthorizationHeaderAsync(MusicOrigin, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(authHeader))
                request.Headers.TryAddWithoutValidation("Authorization", authHeader);

            if (!request.Headers.Contains("X-Goog-AuthUser"))
                request.Headers.TryAddWithoutValidation("X-Goog-AuthUser", "0");

            if (!request.Headers.Contains("X-YouTube-Bootstrap-Logged-In"))
                request.Headers.TryAddWithoutValidation("X-YouTube-Bootstrap-Logged-In", "true");
        }
    }

    // 쿠키 전달 대상: HTTPS youtube.com / *.youtube.com / google.com / *.google.com (googlevideo.com 제외)
    private static bool IsAuthenticatedTarget(Uri uri)
        => uri.Scheme == Uri.UriSchemeHttps && IsGoogleOrYouTubeHost(uri.Host);

    private static bool IsGoogleOrYouTubeHost(string host)
        => host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase)
           || host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)
           || host.Equals("google.com", StringComparison.OrdinalIgnoreCase)
           || host.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsYouTubeMusicApiHost(string host)
        => host.Equals("music.youtube.com", StringComparison.OrdinalIgnoreCase)
           || host.Equals("www.youtube.com", StringComparison.OrdinalIgnoreCase);
}
```

#### `Set-Cookie` 파싱 및 병합 규칙
- `Set-Cookie` 헤더의 `Domain` 속성 생략 시 요청 호스트(`request.RequestUri.Host`)를 적용합니다.
- `Max-Age=0`, 과거 `Expires`, 또는 값 `"EXPIRED"`가 내려오면 해당 쿠키를 메모리 맵에서 제거합니다.
- `CriticalRotationCookies` 변경은 즉시 `DpapiSessionStore.SaveAsync`로 저장하고, 일반 쿠키(`VISITOR_INFO1_LIVE`, `PREF` 등) 변경은 **3초 디바운스**로 저장하여 다중 병렬 API 호출 시 디스크 I/O 폭주를 방지합니다.
- **능동적 `RotateCookies` 호출 자제**: 별도 타이머로 `accounts.google.com/RotateCookies`를 모방 호출하지 않으며, 수동적 `Set-Cookie` 수집과 PO 토큰 발급 시 WebView2 역수집(`MergeCookiesFromWebViewAsync`)으로 회전 주기를 추적합니다.

### 5.3 세션 만료(`401` / `LOGIN_REQUIRED`) 감지, 재로그인 UX 및 로그아웃

#### 만료 판정 및 오탐 방지 (Single-Flight 검증 프로브)
YouTube에서는 실제 세션 만료 외에도 일시적 봇 챌린지·지역 제한·PO 토큰 만료가 `403`이나 `LOGIN_REQUIRED`로 나타날 수 있습니다.

1. **트리거 신호**:
   - `music.youtube.com/youtubei/v1/*` 요청에서 HTTP `401 Unauthorized` 반환.
   - 세션을 보냈는데 HTTP 200 응답이 로그아웃 상태인 경우: `serviceTrackingParams`의 `logged_in == "0"` 또는 `loggedOut == true` (`SignedOutResponse`). 끝난 세션에는 `401`이 아니라 이 비로그인 응답이 오며, `account_menu`에는 `SPunlimited` 가입 링크가, `player`에는 "Premium 회원만" 사유가 들어 있어 미구독으로 오인하기 쉽습니다. `InnerTubeClient`는 `account_menu`로 한 번 더 확인한 뒤 `401`과 똑같이 처리합니다.
   - `player` 응답의 `playabilityStatus.status == "LOGIN_REQUIRED"`.
   - *(구분)* `googlevideo.com` 미디어 청크 요청의 HTTP `403 Forbidden`은 **세션 만료가 아니라 스트림 URL/PO 토큰 만료**이므로 `01-innertube-api.md`의 스트림 재해석 파이프라인으로 위임합니다.
2. **확정 및 무효화 버스트·루프 방지**:
   - 다중 병렬 요청이 동시에 `401 Unauthorized`를 받아도 `InvalidationBurstWindow` (**5초**)로 1회 `SessionInvalidated` 이벤트로 병합하고, `_lastPremiumVerification`을 즉시 무효화(`_premiumRecheckRequired = true`)해 다음 검증에서 캐시를 건너뛰게 합니다.
   - `AuthSessionManager.IsInvalidationLoopSuspected`: **2분**(`InvalidationLoopWindow`) 이내에 서버가 세션을 2회 연속 거부하면 셸 재진입 대신 `AuthGateViewModel`이 즉시 재로그인 안내(`Auth_SessionRejected`)로 전환합니다.
3. **재로그인 UX (`AuthGateView`)**:
   - 스트리밍 재생 중인 트랙은 정지하고(오프라인 저장/완전 캐시 파일은 오프라인 상태에서 유예 기간 내 재생 가능), `AuthGateView`가 오류 배너와 로그인/재확인 UI를 표시합니다.
   - 사용자가 재로그인을 완료하면 **기존 오프라인 저장 파일, SQLite 가사/메타데이터 캐시, 앱 설정은 그대로 보존**한 채 인증 세션만 교체합니다.
4. **로그아웃 처리 (`AuthSessionManager.SignOutAsync`)**:
   - 활성 오디오 재생 정지 및 `MediaPlayer` 소스 해제, `PlaybackStateRepository` 대기열 초기화.
   - `_cookies`, `_metadata`, `_lastPremiumVerification` 및 메모리 PO Token 캐시 즉시 폐기, `_sessionGeneration` 증가.
   - `DpapiSessionStore.DeleteAsync()` 호출(`session.dat` `0x00` 덮어쓰기 후 삭제).
   - 개인화 메모리 캐시(`FeedMemoryCache`, 사용자 프로필 아바타) 초기화 후 `AuthGateView` 로그인 화면으로 전환.

### 5.4 `01-innertube-api.md` PO 토큰 연계: `AuthenticatedEphemeralWebViewRunner` (`HWND_MESSAGE`)

2025~2026년 YouTube의 **PO Token (Proof of Origin / BotGuard)**은 계정의 `userSessionId`(`DATASYNC_ID` 추출) 또는 `visitorData`와 바인딩됩니다. 일반 첫 재생에서는 WebView2를 띄우지 않고 메모리에 유효한 토큰이 있을 때만 부착하며, `forceRefresh` 복구(403/UNPLAYABLE/SABR/스크립트 오류) 시에만 **`AuthenticatedEphemeralWebViewRunner`**(`IPoTokenProvider`)가 화면에 보이지 않는 **`HWND_MESSAGE` 기반 헤드리스 `CoreWebView2Controller`**를 일시 기동해 PO Token을 민팅합니다.

```mermaid
flowchart TD
    A["1. forceRefresh 복구 요청 (GetGvsTokenAsync)"] --> B["2. SemaphoreSlim 직렬화 + 임시 UDF (pot-guid) 생성"]
    B --> C["3. UI STA: Win32 STATIC HWND_MESSAGE 창 ('boombox-po-host') + InPrivate Controller"]
    C --> D["4. CookieManager.AddOrUpdateCookie (저장 쿠키 주입)"]
    D --> E["5. 음소거 watch 페이지 이동 -> /youtubei/v1/player* poToken 또는 ytcfg 탐침 (25s 타임아웃)"]
    E --> F["6. ExtractAllowedCookiesAsync -> MergeCookiesFromWebViewAsync (세대 검사)"]
    F --> G["7. DeleteAllCookies -> controller.Close -> DestroyWindow -> BrowserProcessExited (5s)"]
    G --> H["8. 임시 UDF 삭제 (Zero Residual RAM) -> 메모리 6시간(15m 마진) 캐시 반환"]
```

> [!CAUTION]
> **회전 쿠키 역수집(Step 6) 누락 시 치명적 장애**
> 헤드리스 WebView2가 주입된 쿠키로 `music.youtube.com`에 접속하면 Google 서버가 백그라운드 응답으로 `__Secure-1PSIDTS`/`__Secure-3PSIDTS`를 새 토큰으로 회전시킬 수 있습니다. 따라서 `controller.Close()` 직전에 반드시 `EphemeralWebViewLoginService.ExtractAllowedCookiesAsync`로 쿠키를 회수하고 `AuthSessionManager.MergeCookiesFromWebViewAsync(..., sessionGeneration)`로 병합해야 하며, 실행 중 로그아웃된 경우에는 `_sessionGeneration` 검사로 오래된 쿠키·토큰 반영을 차단합니다.

#### `AuthenticatedEphemeralWebViewRunner` 구현 요약 (`Auth/AuthenticatedEphemeralWebViewRunner.cs`)

- **호스트 창 생성 (`CreateMessageOnlyHostWindow`)**: `CreateWindowEx(WS_EX_NOACTIVATE, "STATIC", "boombox-po-host", ..., HWND_MESSAGE)`로 화면에 절대 나타나지 않는 `1×1` 메시지 전용 창을 만들고 `CoreWebView2ControllerWindowReference.CreateFromWindowHandle(...)`에 전달합니다(`IsVisible = false`, `IsMuted = true`, `NewWindowRequested` 차단, `PermissionRequested` 거부).
- **PO Token 포착**: `https://music.youtube.com/watch?v=EQzqq0LNlto`로 이동하면서 `AddWebResourceRequestedFilter("https://music.youtube.com/youtubei/v1/player*", ...)`로 `serviceIntegrityDimensions.poToken`을 가로채고, 보조로 로드 완료 `1500ms` 후 `ytcfg.get('SERVICE_INTEGRITY_PO_TOKEN') || ytcfg.get('PO_TOKEN')`를 탐침합니다(전체 타임아웃 **25초**).
- **수명 및 캐싱**: 발급된 `PoTokenResult`는 **메모리 전용으로만 6시간** 보관(`ExpiresAtUtc = now.AddHours(6)`, 만료 15분 전 `TryGetCachedToken()` 무효)하며 디스크에 저장하지 않습니다. `SessionInvalidated` 이벤트 발생 시 즉시 캐시를 폐기하고 진행 중인 민팅을 취소합니다.

```csharp
// 핵심 계약 요약 (Core/Abstractions/ServiceContracts.cs)
public interface IPoTokenProvider
{
    Task<PoTokenResult?> GetGvsTokenAsync(bool forceRefresh = false, CancellationToken cancellationToken = default);
    PoTokenResult? TryGetCachedToken(); // 동기 조회, WebView2 절대 미실행
    void Invalidate();
}
```

---

## 6. YouTube Premium 필수 검증 로직

`00-design-spec.md` 정책상 Boombox는 광고 재생 및 광고 차단 우회를 구현하지 않으며, **정식 YouTube Premium (또는 YouTube Music Premium) 활성 구독자만** 앱을 사용할 수 있도록 강제합니다.

### 6.1 2중 신호(Two-Signal) 검증 전략 (`CompositePremiumVerifier`)

YouTube InnerTube의 UI 렌더러 스키마는 수시로 변경되므로, 단일 필드나 현지화된 텍스트(예: `"Music Premium 가입"`)에 의존하면 언어 변경·UI 개편 시 즉시 오작동합니다. Boombox Deck은 `CompositePremiumVerifier` (`IPremiumEntitlementVerifier`)를 통해 **2개의 비현지화 구조 신호**로 구독 상태를 검증합니다(`player` 카나리아 프로브는 수행하지 않음).

| 검증 계층 | InnerTube 엔드포인트 | 검사 대상 (비현지화 식별자) | Premium (유료) 신호 | Free / 만료 신호 |
| :--- | :--- | :--- | :--- | :--- |
| **1차 신호 (계정 메뉴)** | `POST /youtubei/v1/account/account_menu` | 계정 이름/아바타 + `browseId: "SPunlimited"` 업셀 링크 (`AccountMenuAnalysis`) | 로그인 계정 존재 + 업그레이드 유도(`SPunlimited`) 부재 (및 계정 이름·아바타 메타 갱신 저장) | 로그아웃 응답(`401`로 변환됨) → `SessionExpired`, 계정 정보 없음 → `Unknown`, 업셀 링크 검출 → `NotSubscribed` |
| **2차 신호 (홈 / 가이드)** | `POST /youtubei/v1/browse` (`browseId: "FEmusic_home"`) | `FEmusic_unlimited` 업그레이드 탭 | `FEmusic_unlimited` 부재 | `FEmusic_unlimited` 검출 → `PremiumStatus.NotSubscribed` |

#### 최종 판정 규칙 (`Auth/CompositePremiumVerifier.cs`)

1. **온라인 검증 캐시 (`OnlineCacheTtl = 12시간`)**:
   - `forceNetworkCheck == false`이고 저장된 마지막 `PremiumVerificationResult`가 `PremiumStatus.Active`이며 `VerifiedAtUtc`로부터 **12시간 이내**이면 네트워크 호출 없이 즉시 통과합니다.
   - 단, HTTP 401로 세션이 무효화된 직후(`_premiumRecheckRequired`)나 설정 화면의 **"구독 다시 확인"** 버튼, 셸 복구 시에는 `forceNetworkCheck: true`로 네트워크 검증을 강제합니다.
2. **오프라인 유예 정책 (`OfflineGracePeriod = 7일`)**:
   - 네트워크 연결 없음(`HttpRequestException.StatusCode == null`), 5xx 서버 오류, 또는 `HttpClient` 타임아웃 시 마지막 검증이 `Active` 또는 `GracePeriodOffline`이고 **`VerifiedAtUtc`로부터 7일 이내**라면 `PremiumStatus.GracePeriodOffline`을 반환해 오프라인 저장곡 감상을 허용합니다.
   - 반대로 서버가 **401/403을 반환한 경우**는 오프라인이 아니라 세션 거부(`PremiumStatus.SessionExpired`)로 즉시 판정합니다.

### 6.2 미구독 / 구독 만료 차단 및 안내 UX (`Views/AuthGateView.xaml`, `AuthGateViewModel`)

- **최초 로그인 · 재검증 시 미구독/오프라인 만료 차단 (`AuthGateStage.Blocked`)**:
  - `Active`와 `GracePeriodOffline` 외의 상태(`NotSubscribed`, 검증 불가 등)에서는 셸 진입을 차단하고 `AuthGateView`의 차단 패널(`AuthBlockedPanel`)을 표시합니다.
  - 계정 아바타/이름, 상태 제목·안내 메시지와 함께 **`구독 다시 확인`** (`RetryVerifyCommand`), **`다른 계정으로 로그인`** (`SignOutCommand`) 버튼을 제공합니다.
  - 미구독(`IsNotSubscribed == true`)인 경우 **`YouTube Music Premium 알아보기`** 하이퍼링크(`https://www.youtube.com/musicpremium`)를 노출합니다.
- **사용 중 세션 거부(`401`) 감지**:
  - `InnerTubeAuthHandler`가 401을 감지하면 `AuthSessionManager.NotifySessionInvalidated()`가 5초 버스트 병합으로 이벤트를 발행하고, 재생 정지 후 `AuthGateView`로 전환해 재검증 또는 재로그인을 유도합니다.

### 6.3 AOT-친화 C# 구현 (`Auth/CompositePremiumVerifier.cs`)

```csharp
using System.Net;
using Boombox.Core.Abstractions;
using Boombox.Core.Models;
using Boombox.InnerTube.Parsers;

namespace Boombox.Auth;

public sealed class CompositePremiumVerifier : IPremiumEntitlementVerifier
{
    private static readonly TimeSpan OfflineGracePeriod = TimeSpan.FromDays(7);
    private static readonly TimeSpan OnlineCacheTtl = TimeSpan.FromHours(12);

    private readonly AuthSessionManager _sessionManager;
    private readonly IInnerTubeClient _innerTube;

    public CompositePremiumVerifier(AuthSessionManager sessionManager, IInnerTubeClient innerTube)
    {
        _sessionManager = sessionManager;
        _innerTube = innerTube;
    }

    public async Task<PremiumVerificationResult> VerifyAsync(
        bool forceNetworkCheck = false,
        CancellationToken cancellationToken = default)
    {
        if (!_sessionManager.HasSession)
            return new PremiumVerificationResult(PremiumStatus.SessionExpired, DateTimeOffset.UtcNow, "No active session.");

        var now = DateTimeOffset.UtcNow;
        var cached = _sessionManager.LastPremiumVerification;
        if (!forceNetworkCheck && cached is { Status: PremiumStatus.Active } && now - cached.VerifiedAtUtc <= OnlineCacheTtl)
            return cached;

        try
        {
            // 1차 신호: account/account_menu
            var menuJson = await _innerTube.PostRawAsync("account/account_menu", "{}", cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            // 끝난 세션은 InnerTubeClient가 401로 알리므로 여기까지 오지 않음
            var menuAnalysis = AccountMenuAnalysis.Parse(menuJson);
            if (!menuAnalysis.HasAccount)
                return new PremiumVerificationResult(PremiumStatus.Unknown, now, "The account menu has no account.");

            // 프로필 이름/아바타 갱신 저장
            if (!string.IsNullOrEmpty(menuAnalysis.AccountName) || !string.IsNullOrEmpty(menuAnalysis.AvatarUrl))
            {
                await _sessionManager.UpdateBootstrapMetadataAsync(
                    meta => meta with
                    {
                        AccountName = menuAnalysis.AccountName ?? meta.AccountName,
                        AccountAvatarUrl = menuAnalysis.AvatarUrl ?? meta.AccountAvatarUrl
                    },
                    persist: true,
                    cancellationToken).ConfigureAwait(false);
            }

            // 2차 신호: FEmusic_home 업셀 부재 확인
            var homeJson = await _innerTube.PostRawAsync("browse", """{"browseId":"FEmusic_home"}""", cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            var hasUpgradePromo = menuAnalysis.HasUpgradeLink
                || homeJson.Contains("\"FEmusic_unlimited\"", StringComparison.Ordinal);

            var result = hasUpgradePromo
                ? new PremiumVerificationResult(PremiumStatus.NotSubscribed, now, "YouTube Premium membership not detected.")
                : new PremiumVerificationResult(PremiumStatus.Active, now, "Verified via account_menu and FEmusic_home.");

            await _sessionManager.UpdatePremiumVerificationAsync(result, cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new PremiumVerificationResult(PremiumStatus.SessionExpired, now, "The server rejected the saved session.");
        }
        catch (Exception ex) when (IsOfflineFailure(ex, cancellationToken) && IsWithinGracePeriod(cached, now))
        {
            return new PremiumVerificationResult(PremiumStatus.GracePeriodOffline, cached!.VerifiedAtUtc, "Offline grace period active.");
        }
    }

    private static bool IsWithinGracePeriod(PremiumVerificationResult? cached, DateTimeOffset now)
        => cached is { Status: PremiumStatus.Active or PremiumStatus.GracePeriodOffline } &&
           now - cached.VerifiedAtUtc <= OfflineGracePeriod;

    private static bool IsOfflineFailure(Exception ex, CancellationToken cancellationToken)
        => ex switch
        {
            HttpRequestException http => http.StatusCode is null || (int)http.StatusCode >= 500,
            TaskCanceledException => !cancellationToken.IsCancellationRequested,
            _ => false
        };
}
```

---

## 7. 보안 위협 모델 및 방어 체크리스트

### 7.1 위협 모델 (STRIDE 기반)

| 위협 영역 | 공격 시나리오 | Boombox 방어 대책 | 잔여 위험 및 경계 |
| :--- | :--- | :--- | :--- |
| **로컬 저장소 탈취 (Information Disclosure)** | 타 Windows 사용자, 백업 스크립트, 클라우드 동기화 앱이 쿠키 파일을 복사해 타 기기에서 세션 하이재킹 | WinRT `DataProtectionProvider("LOCAL=user")` (현재 기기·사용자 SID 바인딩) + MSIX `LocalFolder` 저장(로밍/OneDrive 동기화 제외) | 동일 Windows 사용자 권한으로 실행되는 악성코드(InfoStealer)는 원리상 DPAPI-NG 복호화 및 프로세스 메모리 읽기가 가능함 (OS 보안 경계 밖) |
| **로그 · 텔레메트리 · 덤프 유출** | 예외 스택, 디버그 로그, 크래시 덤프에 `Cookie`, `Set-Cookie`, `Authorization`, `SAPISID`가 평문 기록 | - `StoredCookie` 등 민감 값 디버그/성능 로그(`DiagLog`/`PerfLog`) 기록 금지<br/>- WebView2 `IsCustomCrashReportingEnabled = true`<br/>- 직렬화·해시 버퍼 `CryptographicOperations.ZeroMemory` 소거 | .NET `string` 불변성으로 인해 GC 전까지 힙에 문자열이 일시 잔류할 수 있음 (로그아웃 즉시 참조 해제 및 최소 필수 쿠키만 보관) |
| **네트워크 전송 탈취 / 쿠키 누출 (Tampering / Spoofing)** | 평문 HTTP 다운그레이드, 오픈 리다이렉트를 통한 외부 도메인 쿠키 전송, MitM 프록시 | - 기본 시스템 TLS 검증 신뢰 및 HTTPS 강제 (`IsAuthenticatedTarget` / `TryCreateRedirect`)<br/>- `AllowAutoRedirect = false` + `youtube.com`/`google.com` 화이트리스트 외(`googlevideo.com` 등) 호스트에 `Cookie`/`Authorization` 헤더 부착 금지 | 사용자가 OS 신뢰 루트 인증서에 직접 설치한 기업 프록시(TLS Inspection)는 시스템 신뢰 정책을 따름 |
| **WebView2 잔류 아티팩트 · 공격 표면** | 임시 프로필 디스크 잔류, 피싱 외부 페이지 이동, 악성 스크립트 실행 | - `IsInPrivateModeEnabled = true` + 세션별 GUID `UserDataFolder`<br/>- `BrowserProcessExited` 대기 및 앱 종료 `CleanUpAfterShutdown` + 앱 시작 고아 폴더 Sweeper<br/>- `AreDevToolsEnabled = false`, `IsPasswordAutosaveEnabled = false`<br/>- `NewWindowRequested`(`SignInHosts`/`HelpHosts`만 허용) + `PermissionRequested` 거부 | 기업/대학 Google Workspace SSO 로그인 시 외부 IdP 도메인(Okta, Entra ID 등) 경유가 필요하므로 로그인 창 탐색은 차단하지 않고 팝업·권한만 통제 |
| **세션 고정 / 동시성 경합 (DoS / Race)** | 병렬 API 요청의 `Set-Cookie` 동시 쓰기로 세션 파일 손상, 만료 시 로그인 창 다중 팝업 | - `SemaphoreSlim(1, 1)` + 임시 파일 `.tmp` + `File.Replace` 원자적 교체 + `_sessionGeneration` 세대 검사<br/>- 만료 버스트 병합(`InvalidationBurstWindow` 5s) + 2분 루프 탐지<br/>- WebView2 기동 직렬화 게이트(`_gate`) | 디스크 공간 고갈 시 저장 실패 → 메모리 세션 유지 |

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
