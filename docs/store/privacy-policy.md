# boombox 개인정보 처리방침 / Privacy Policy

> **게시 전 확인 사항 (배포 전 이 안내 블록을 제거하세요)**
> - Microsoft Partner Center에 입력할 공개 HTTPS URL(예: GitHub Pages 또는 프로젝트 웹사이트)에 본 문서를 게시해야 합니다.
> - 아래 `[개발자/게시자명]` 및 `[지원 이메일 또는 GitHub Issues URL]` 플레이스홀더를 실제 정보로 교체하세요.
> - 최종 업데이트 날짜를 실제 게시일로 맞추세요.

- **시행일 / Effective Date**: 2026-12-03 *(게시 시 갱신)*
- **앱 이름 / App Name**: boombox *(예약된 최종 Store 이름으로 일치시킬 것)*
- **개발자 / Developer**: `[개발자/게시자명]`
- **문의 / Contact**: `[support@example.com]` / `[https://github.com/<owner>/<repo>/issues]`

---

## 한국어 (Korean)

### 1. 개요
**boombox**는 사용자가 본인의 **YouTube Music Premium(또는 YouTube Premium)** 계정으로 음악을 감상할 수 있도록 만든 Windows 11용 독립(비공식) 데스크톱 클라이언트입니다.

boombox는 **개발자가 운영하는 자체 서버를 전혀 사용하지 않습니다.** 개발자는 사용자의 개인정보, Google 계정 자격 증명, 재생 기록, 검색어, 라이브러리 목록 또는 기기 식별자를 수집, 저장, 판매하거나 제3자 광고·분석·크래시 수집 서비스로 전송하지 않습니다.

### 2. 로그인 및 계정 데이터 처리 방식
- **Google 공식 로그인 페이지 사용**: 로그인 시 boombox는 격리된 **InPrivate(시크릿)** 모드의 임시 Microsoft Edge WebView2 창을 열어 Google 공식 로그인 페이지(`https://accounts.google.com`)로 직접 이동합니다. 이 임시 브라우저 프로필은 자동 완성·비밀번호 저장·OS 기본 계정 SSO·브라우저 크래시 보고를 모두 비활성화하며, 로그인 완료 또는 창 닫힘 즉시 모든 WebView2 쿠키를 삭제하고 임시 폴더를 제거합니다.
- **비밀번호 미수집**: boombox는 사용자의 Google 비밀번호를 요청하거나, 입력 필드를 렌더링하거나, 가로채거나, 저장하지 않습니다.
- **로컬 세션 암호화 저장**: 로그인이 완료되면 YouTube Music API 인증에 필요한 세션 쿠키(`.youtube.com`, `.google.com` 도메인에 한함), InnerTube 부트스트랩 메타데이터(`DATASYNC_ID`, `VISITOR_DATA`, 클라이언트 버전/API 키), 계정 표시 이름 및 프로필 이미지 URL, YouTube Premium 확인 시각을 **Windows DPAPI(`LOCAL=user`)**로 암호화하여 현재 Windows 사용자 계정의 로컬 앱 폴더(`LocalFolder\auth\session.dat`)에만 저장합니다.
- **재생 오류 복구용 임시 WebView2**: 스트림 재생이 403/UNPLAYABLE 등으로 거부된 경우에만, 음소거된 비표시 InPrivate 임시 WebView2를 잠시 실행하여 세션 바운드 BotGuard PO 토큰을 메모리에만 캐시(최대 6시간)한 뒤 즉시 쿠키와 임시 프로필을 삭제합니다.

### 3. 기기(로컬)에 저장되는 데이터
모든 앱 데이터는 사용자 PC의 Windows 앱 컨테이너(`ApplicationData.Current.LocalFolder` 및 `LocalCacheFolder`) 내부에만 저장됩니다.

| 항목 | 저장 위치 | 저장 내용 |
|---|---|---|
| 인증 세션 | `LocalFolder\auth\session.dat` | DPAPI(`LOCAL=user`) 암호화된 Google/YouTube 세션 쿠키, 계정 표시 이름·아바타 URL, Premium 확인 상태 |
| 로컬 데이터베이스 | `LocalFolder\data\boombox.db` | 트랙 메타데이터, 오프라인 저장 목록, 스마트 캐시 인덱스, 가사 캐시, 마지막 재생 상태 및 대기열(최대 500곡) |
| 앱 설정 | `LocalFolder\settings.json` | 테마, 언어, 음질·코덱, 음량 평준화, 캐시 한도, 트레이 최소화, 알림, 오디오 출력 장치 ID 등 |
| 작업 표시줄 점프 목록 | `LocalFolder\jumplist.json` | 최근 방문한 재생목록·앨범 최대 5개의 ID 및 제목 |
| 오프라인 저장 미디어 | `LocalFolder\offline\audio\`, `LocalFolder\offline\art\` | 사용자가 직접 오프라인 저장한 오디오 파일 및 앨범 아트 |
| 스마트 스트림 캐시 | `LocalCacheFolder\streams\` | 재생이 완료된 스트림의 로컬 캐시(사용자 설정 한도 512 MB ~ 10 GB 내 LRU 자동 정리) |
| 앨범 아트·프로필 캐시 | `LocalCacheFolder\artwork\` | 앨범 아트 및 계정 아바타 이미지 캐시(최대 256 MB / 4,000개 자동 정리) |
| 플레이어 스크립트 캐시 | `LocalCacheFolder\scripts\` | YouTube 웹 플레이어 스크립트(`base.js`) 및 복호화 조각 캐시(최신 2개 유지) |
| 진단/성능 로그 | `LocalCacheFolder\perf.log` | **Release(Store) 빌드에서는 기본적으로 비활성화**되어 있으며, 사용자가 직접 옵트인 파일(`LocalFolder\perf-log`)을 생성한 경우에만 로컬에 기록됩니다. 외부로 전송되지 않습니다. |

### 4. 외부 서비스와의 통신 (제3자 제공)
boombox는 음악 스트리밍과 가사 표시라는 핵심 기능을 제공하기 위해 사용자의 기기에서 아래 외부 서비스로 직접 HTTPS 요청을 보냅니다.

1. **Google / YouTube Music (`music.youtube.com`, `www.youtube.com`, `accounts.google.com`, `accounts.youtube.com`)**
   - 로그인, YouTube Music Premium 구독 여부 확인, 홈/탐색/검색/보관함 조회, 재생목록 편집·좋아요·구독 등 사용자가 요청한 작업, 오디오 스트림 URL 확인을 위해 통신합니다.
   - **재생 기록 리포팅 (`PlaybackTelemetryReporter`)**: 온라인 재생 중 boombox는 YouTube의 표준 재생 통계 엔드포인트(`https://music.youtube.com/api/stats/playback`, `/api/stats/watchtime`)로 인증된 요청을 전송합니다. 여기에는 세션별 무작위 식별자(`cpn`), 재생 경과 시간, 트랙 길이, 오디오 포맷(`afmt`), 음소거/음량 상태, UI 언어(`hl`) 및 지역 코드(`gl`)가 포함됩니다. 이는 사용자의 YouTube Music 시청·청취 기록, '다시 듣기', 맞춤 추천 및 아티스트 재생 집계를 정상 동기화하기 위한 표준 동작이며, 오프라인 재생 시에는 전송되지 않습니다. 기록 저장을 원하지 않으면 Google 계정 설정에서 YouTube 시청 기록을 일시중지할 수 있습니다.
2. **YouTube 미디어 및 이미지 CDN (`*.googlevideo.com`, `*.googleusercontent.com`, `*.ggpht.com`, `*.ytimg.com`, `*.gstatic.com`)**
   - 오디오 스트림, 앨범 아트, 아바타 이미지 및 플레이어 스크립트를 다운로드합니다. 이 요청에는 Google 인증 쿠키나 `Authorization` 헤더를 포함하지 않습니다.
3. **LRCLIB (`https://lrclib.net`) — 가사 보조 조회**
   - 로컬 가사 캐시에 없고 YouTube Music에서 싱크 가사를 제공하지 않는 경우에 한해, 커뮤니티 가사 데이터베이스인 LRCLIB에 곡 제목, 아티스트명, 앨범명(있는 경우), 재생 시간(초)만 전송하여 가사를 조회합니다. 쿠키, 계정 정보 또는 사용자 식별자는 일절 전송하지 않습니다.

각 외부 서비스의 데이터 처리는 해당 서비스의 개인정보 처리방침(Google 개인정보 처리방침: `https://policies.google.com/privacy`, LRCLIB: `https://lrclib.net`)을 따릅니다.

### 5. 개발자 자체 수집·분석·광고 없음
- 개발자 자체 서버 또는 백엔드 API: **없음**
- 제3자 분석(Analytics) 또는 텔레메트리 SDK: **없음**
- 제3자 크래시 리포팅 SDK: **없음** *(Microsoft Store를 통해 설치한 경우 Windows 자체 진단 설정에 따라 익명화된 크래시 통계가 Microsoft Partner Center에 집계될 수 있으며, 이는 Windows 개인정보 설정에서 제어할 수 있습니다.)*
- 광고 네트워크 또는 추적 SDK: **없음**

### 6. 사용자의 데이터 제어 및 삭제 방법
- **로그아웃**: 앱 내 **로그아웃**을 실행하면 메모리 내 세션과 대기열이 즉시 초기화되며, `LocalFolder\auth\session.dat` 파일은 0으로 덮어쓴 뒤 삭제됩니다. *(참고: 오프라인 저장 곡, 스마트 스트림 캐시, 앨범 아트/가사 캐시, 앱 설정은 로그아웃 시 자동 삭제되지 않습니다.)*
- **캐시 삭제**: 앱 내 **설정 → 저장 공간 → 캐시 지우기**에서 스마트 스트림 캐시를 즉시 삭제할 수 있습니다.
- **오프라인 콘텐츠 삭제**: 앱 내 **오프라인** 페이지에서 개별 곡·앨범·재생목록의 오프라인 저장본을 삭제할 수 있습니다.
- **전체 데이터 삭제**: Windows **설정 → 앱 → 설치된 앱 → boombox → 제거(또는 초기화)**를 실행하면 Windows 앱 컨테이너 내의 모든 로컬 데이터(인증 세션, 데이터베이스, 설정, 오프라인 파일, 캐시)가 기기에서 완전히 삭제됩니다.
- **YouTube 기록 관리**: YouTube Music 청취 기록 및 계정 권한은 Google 계정(`https://myactivity.google.com`)에서 직접 관리하거나 삭제할 수 있습니다.

### 7. 아동의 개인정보 보호
boombox는 만 13세 미만(또는 거주 국가 법령상 아동 기준 연령 미만)의 아동을 대상으로 하지 않으며, 아동의 개인정보를 의도적으로 수집하지 않습니다. 모든 계정 및 연령 제한 정책은 사용자의 Google / YouTube Music 계정 설정을 따릅니다.

### 8. 변경 및 문의
본 개인정보 처리방침은 앱 기능 변경이나 법령 요구사항에 따라 업데이트될 수 있으며, 변경 시 이 문서의 시행일과 내용을 갱신합니다. 개인정보 처리와 관련한 문의는 `[support@example.com]` 또는 `[https://github.com/<owner>/<repo>/issues]`로 연락해 주세요.

---

## English

### 1. Overview
**boombox** is an independent, unofficial Windows 11 desktop client for listening to music using your own **YouTube Music Premium** (or **YouTube Premium**) account.

boombox operates **no developer-owned servers**. The developer does not collect, store, sell, or transmit your personal information, Google credentials, listening history, search queries, library contents, or device identifiers to any developer backend, analytics platform, crash-reporting service, or advertising network.

### 2. Sign-In and Account Credentials
- **Official Google Sign-In Flow**: When you sign in, boombox opens an isolated, **InPrivate** temporary Microsoft Edge WebView2 window directly to Google's official sign-in page (`https://accounts.google.com`). Password autosave, autofill, OS primary-account SSO, and WebView2 crash reporting are disabled. As soon as sign-in completes or the window closes, all WebView2 cookies are deleted and the temporary profile folder is removed.
- **No Password Access**: boombox never prompts for, renders input fields for, intercepts, or stores your Google password.
- **Encrypted Local Session Storage**: After sign-in, boombox stores only the session cookies from `.youtube.com` and `.google.com`, InnerTube bootstrap metadata (`DATASYNC_ID`, `VISITOR_DATA`, client version/API key), your account display name and avatar URL, and your YouTube Premium verification timestamp. This file is encrypted using **Windows Data Protection API (DPAPI, `LOCAL=user`)** scoped to your local Windows user account and saved solely at `LocalFolder\auth\session.dat`.
- **Playback Recovery WebView2**: Only when a stream fails with a playback error (such as 403/UNPLAYABLE), boombox briefly runs a hidden, muted, InPrivate temporary WebView2 session to obtain a session-bound BotGuard PO token (kept in memory only for up to 6 hours), then immediately clears cookies and deletes the temporary profile directory.

### 3. Data Stored Locally on Your Device
All persistent data resides exclusively inside the Windows app data container (`ApplicationData.Current.LocalFolder` and `LocalCacheFolder`):

| Category | Local Path | Contents |
|---|---|---|
| Auth session | `LocalFolder\auth\session.dat` | DPAPI-encrypted (`LOCAL=user`) Google/YouTube session cookies, account display name & avatar URL, Premium verification state |
| Local database | `LocalFolder\data\boombox.db` | Track metadata, offline download index, smart cache index, lyrics cache, last playback state & queue (up to 500 tracks) |
| App settings | `LocalFolder\settings.json` | Theme, language, audio quality/codec, loudness normalization, cache limit, tray/notification toggles, preferred audio device ID |
| Taskbar JumpList | `LocalFolder\jumplist.json` | Browse IDs and titles of up to 5 recently visited playlists/albums |
| Offline downloads | `LocalFolder\offline\audio\`, `LocalFolder\offline\art\` | Audio files and artwork explicitly saved for offline playback by the user |
| Smart stream cache | `LocalCacheFolder\streams\` | Completed streamed audio cached locally (LRU-evicted within user-configured 512 MB – 10 GB cap) |
| Artwork cache | `LocalCacheFolder\artwork\` | Cached album art and account avatar images (auto-trimmed to max 256 MB / 4,000 files) |
| Player script cache | `LocalCacheFolder\scripts\` | Cached YouTube web player scripts (`base.js`) and decipher snippets (retains latest 2) |
| Diagnostic/perf logs | `LocalCacheFolder\perf.log` | **Disabled by default in Release (Store) builds**; written locally only if the user manually creates an opt-in file (`LocalFolder\perf-log`). Never uploaded. |

### 4. External Services and Data Transmission
To provide music streaming and lyrics, boombox communicates directly over HTTPS from your device with the following third-party services:

1. **Google / YouTube Music (`music.youtube.com`, `www.youtube.com`, `accounts.google.com`, `accounts.youtube.com`)**
   - Used for sign-in, verifying YouTube Music Premium eligibility, browsing Home/Explore/Search/Library, user-initiated library actions (likes, playlists, subscriptions), and resolving audio streams.
   - **Playback Reporting (`PlaybackTelemetryReporter`)**: While playing online, boombox sends authenticated requests to YouTube's standard playback statistics endpoints (`https://music.youtube.com/api/stats/playback` and `/api/stats/watchtime`) containing a random per-session `cpn` identifier, playback timing/position, track duration, audio format (`afmt`), mute/volume state, UI language (`hl`), and region code (`gl`). This keeps your YouTube Music Watch History, Listen Again, recommendations, and artist play counts synchronized. Reporting is skipped while offline, and you can pause Watch History in your Google Account settings.
2. **YouTube Media & Image CDNs (`*.googlevideo.com`, `*.googleusercontent.com`, `*.ggpht.com`, `*.ytimg.com`, `*.gstatic.com`)**
   - Used to download audio streams, album artwork, avatar images, and player scripts. Requests to these CDN endpoints do **not** include your Google session cookies or `Authorization` headers.
3. **LRCLIB (`https://lrclib.net`) — Optional Lyrics Fallback**
   - Queried only on a local lyrics cache miss when YouTube Music does not return time-synced lyrics. Sends **only** the track title, primary artist name, optional album name, and track duration (in seconds) with no cookies, account details, or user identifiers.

Data handled by these third-party services is governed by their respective privacy policies (Google Privacy Policy: `https://policies.google.com/privacy`; LRCLIB: `https://lrclib.net`).

### 5. No Developer Servers, Analytics, Crash SDKs, or Ads
- Developer-operated servers or APIs: **None**
- Third-party analytics or telemetry SDKs: **None**
- Third-party crash-reporting SDKs: **None** *(When installed from the Microsoft Store, anonymized OS crash diagnostics may be aggregated in Microsoft Partner Center subject to your Windows Privacy & Diagnostics settings.)*
- Advertising networks or tracking SDKs: **None**

### 6. Your Controls and Data Deletion
- **Sign Out**: Signing out in boombox immediately clears the in-memory session and active queue, overwrites `LocalFolder\auth\session.dat` with zeros, and deletes the file. *(Note: signing out does not automatically delete offline downloaded tracks, smart stream cache, artwork/lyrics cache, or app settings.)*
- **Clear Stream Cache**: Use **Settings → Storage → Clear cache** to delete cached audio streams at any time.
- **Remove Offline Content**: Remove individual tracks, albums, or playlists on the **Offline** page.
- **Delete All Local Data**: Uninstalling or resetting boombox in Windows **Settings → Apps → Installed apps** permanently removes the entire app data container (session, database, settings, offline files, and caches) from your device.
- **Manage Google/YouTube History**: Manage or delete your YouTube Music listening history directly in your Google Account (`https://myactivity.google.com`).

### 7. Children's Privacy
boombox is not directed to children under 13 (or the minimum age required by applicable local law) and does not knowingly collect personal information from children. Account eligibility and content restrictions are governed by the user's Google / YouTube Music account.

### 8. Changes and Contact
This privacy policy may be updated as features evolve or legal requirements change. Updates will be reflected by revising the Effective Date above. For privacy questions or requests, contact `[support@example.com]` or open an issue at `[https://github.com/<owner>/<repo>/issues]`.
