# Microsoft Store Listing Drafts (ko-KR / en-US)

> **Partner Center 입력용 초안**
> - Store Policy 10.1.1(명칭 고유성·비오도성), 10.1.3(검색어 최대 7개·타사 제품명 금지), 10.2.4(외부 서비스/구독 의존성을 설명 첫머리에 명시), 11.2(제3자 상표/저작권 비침해)를 반영했습니다.
> - 아래 `[플레이스홀더]` 항목은 실제 게시자/지원 정보로 교체한 뒤 Partner Center에 입력하세요.

---

## 1. 앱 이름 후보 (App Name Reservation Ideas)

> **주의 (Policy 10.1.1 & 11.2)**
> - 앱 이름에는 **"YouTube" / "YouTube Music" / "YT Music"** 등 Google 상표를 넣지 않는 것이 안전합니다.
> - 마케팅 문구·키워드 나열("Boombox - Best Free Music Player")은 Policy 10.1.1 위반으로 거절될 수 있습니다.
> - `boombox`가 Partner Center에서 이미 선점되어 있을 가능성이 높으므로, 아래 후보 순서대로 예약 가능 여부를 확인하세요.

| 우선순위 | 이름 후보 | 비고 |
|---|---|---|
| 1 | `boombox` | 프로젝트 기본 이름 (이미 선점되었을 가능성 높음) |
| 2 | `Boombox Player` | 직관적이고 간결한 보조명, 상표 충돌 없음 |
| 3 | `Boombox for Desktop` | Windows 11 네이티브 데스크톱 클라이언트 성격 강조 |
| 4 | `Boombox Audio` | 오디오 전용 플레이어 성격 반영 |
| 5 | `Boombox Deck` | 카세트/데크 모티프, 독창적이고 기억하기 쉬움 |
| 6 | `Boombox Native` | Native WinUI 3 / NativeAOT 아이덴티티 반영 |
| 7 | `Cassette Boombox` / `Boombox HiFi` | 위 이름이 모두 선점된 경우 대안 |

> **참고**: 앱 이름을 변경해 예약한 경우 `scripts/set-store-identity.ps1 -DisplayName "<예약된 이름>"`으로 `Package.appxmanifest`의 `DisplayName`도 동일하게 맞추는 것을 권장합니다(Store 가이드 권장 사항).

---

## 2. 카테고리 및 기본 메타데이터 (Category & Support Placeholders)

- **Category (카테고리)**: `Music` (음악)
- **Subcategory**: *(선택 없음 또는 Streaming / Players — Partner Center 표시 항목 기준)*
- **Pricing (가격)**: `Free` (무료, 인앱 결제 없음, 광고 없음)
- **Supported Languages (패키지 지원 언어)**: `en-US`, `ko-KR` → **두 언어 모두 Store Listing 작성 필수 (Policy 10.7)**
- **Website (웹사이트)**: https://github.com/Seungchan0325/boombox
- **Support Contact Info (지원 연락처)**: https://github.com/Seungchan0325/boombox/issues
- **Privacy Policy URL (개인정보 처리방침 URL, 필수)**: https://seungchan0325.github.io/boombox/store/privacy-policy *(공개 HTTPS URL — `docs/store/privacy-policy.md` 게시)*
- **Copyright and Trademark Info (200자 이내)**:
  - EN: `Copyright © 2026 seungchan. Independent app not affiliated with or endorsed by Google LLC or YouTube. YouTube Music is a trademark of Google LLC.` (151자)
  - KO: `Copyright © 2026 seungchan. Google LLC 또는 YouTube와 제휴·승인 관계가 없는 독립 앱입니다. YouTube Music은 Google LLC의 상표입니다.` (94자)

---

## 3. 한국어 스토어 등록 정보 (`ko-KR`)

### 짧은 설명 (Short description — 1,000자 이내, Store 검색 카드/요약 표시)
> YouTube Music Premium 계정을 위한 빠르고 가벼운 Windows 11 네이티브 음악 플레이어. WinUI 3, 실시간 싱크 가사, 미니 플레이어, 오프라인 재생, 시스템 트레이 통합을 지원합니다. (비공식 독립 클라이언트)

### 상세 설명 (Description — 10,000자 이내, Policy 10.2.4에 따라 외부 서비스 요구사항을 첫 문단에 명시)
```text
※ 이용 안내: 이 앱을 사용하려면 유효한 YouTube Music Premium(또는 YouTube Premium) 구독 계정이 필요합니다. Boombox Deck은 Google LLC 또는 YouTube와 제휴하거나 공식 승인받은 앱이 아닌 독립적인 제3자 Windows 클라이언트입니다.

Boombox Deck은 웹 래퍼(Electron/PWA) 대신 Windows 11의 WinUI 3와 .NET NativeAOT로 처음부터 설계된 네이티브 YouTube Music 데스크톱 클라이언트입니다. 빠르고 즉각적인 실행, 낮은 메모리 사용량, 그리고 Windows 11에 자연스럽게 어우러지는 Fluent Design 경험을 제공합니다.

■ Windows 11 네이티브 디자인
• Mica 배경과 라이트·다크·시스템 테마 및 고대비(High Contrast) 모드 완벽 지원
• Per-Monitor DPI 스케일링과 부드러운 키보드 내비게이션(접근성 지원)
• .NET NativeAOT 기반의 빠른 시작 속도와 가벼운 리소스 사용

■ 고품질 네이티브 오디오 재생
• Windows Media Foundation 기반 네이티브 오디오 엔진 및 끊김 없는 갭리스(Gapless) 재생
• 스트리밍·오프라인 음질 선택(높음 최대 256 kbps / 보통 / 낮음) 및 Opus·AAC 코덱 우선순위 설정
• YouTube 기준 음량 평준화(Loudness Normalization) 지원
• 플레이어 바에서 즉시 전환할 수 있는 오디오 출력 장치 선택기 및 장치 분리 시 자동 일시정지
• 스마트 스트림 캐시(512 MB ~ 10 GB 설정 가능)로 자주 듣는 곡을 즉시 재생

■ 실시간 싱크 가사와 몰입형 화면
• YouTube Music 가사 및 LRCLIB 연동을 통한 실시간 시간 동기화 가사(클릭으로 구간 이동, 간주 구간 표시)
• 앨범 아트워크 블러 배경과 대형 싱크 가사를 보여주는 '지금 재생 중' 전체 화면(F11)
• 항상 위에 고정되는 컴팩트 오버레이 '미니 플레이어'(실시간 가사 한 줄, 좋아요, 볼륨 휠 조절)

■ 오프라인 재생 및 자동 동기화
• 개별 곡, 앨범, 재생목록을 기기에 저장해 오프라인 환경에서도 감상
• 실행 및 네트워크 재연결 시 저장된 재생목록 자동 동기화

■ 탐색, 보관함 및 대기열 관리
• 홈(무드/장르 필터), 탐색(신곡, 국가별 차트, 무드 및 장르, 청취 기록), 실시간 검색 제안 및 카탈로그/보관함 검색
• 좋아요 표시한 음악, 재생목록(생성·편집·순서 변경·삭제), 앨범, 아티스트 구독 관리
• 앱 재시작 후에도 유지되는 재생 대기열(최대 500곡), 드래그 앤 드롭 순서 변경, 자동 재생(라디오) 튜너 및 관련 음악 탭

■ Windows 11 셸 깊은 통합
• Windows 미디어 컨트롤(SMTC) 및 하드웨어 미디어 키 지원
• 시스템 트레이 상주 및 유휴 시 2단계 메모리 절약 모드(백그라운드 재생 유지)
• 작업 표시줄 미리보기 썸네일 컨트롤 및 점프 목록(좋아요 표시한 음악·최근 재생목록)
• 백그라운드 곡 전환 알림(토스트) 및 Windows 시작 시 자동 실행(설정에서 선택 가능)
• 한국어 및 English UI 완벽 지원(앱 내 언어 전환 가능)

■ 개인정보 보호
• 개발자 자체 서버, 광고, 분석/추적 SDK를 전혀 사용하지 않습니다.
• Google 공식 로그인 화면(격리된 InPrivate WebView2)을 통해 로그인하며, 비밀번호를 저장하지 않고 세션 정보만 Windows DPAPI로 로컬 암호화합니다.
```

### 주요 기능 목록 (Product features — 최대 20개, 각 200자 이내, 불릿 기호 없이 입력)
1. Windows 11 WinUI 3 및 .NET NativeAOT 기반의 빠르고 가벼운 네이티브 인터페이스
2. Mica 배경, 라이트·다크·고대비 테마 및 키보드/스크린 리더 접근성 지원
3. 갭리스(Gapless) 재생, Opus/AAC 코덱 선택 및 음량 평준화를 갖춘 네이티브 오디오 엔진
4. 스트리밍 및 오프라인 음질 설정(최대 256 kbps)과 스마트 스트림 캐시(512 MB ~ 10 GB)
5. YouTube Music 및 LRCLIB 연동 실시간 시간 동기화 가사(클릭 탐색 지원)
6. 앨범 아트 배경의 '지금 재생 중' 전체 화면(F11) 및 항상 위 '미니 플레이어'
7. 개별 곡·앨범·재생목록 오프라인 저장 및 자동 재생목록 동기화
8. 플레이어 바 오디오 출력 장치 빠른 전환 및 장치 연결 해제 시 자동 일시정지
9. 시스템 트레이 2단계 절전 모드, SMTC 미디어 키, 작업 표시줄 썸네일 버튼 및 점프 목록
10. 백그라운드 곡 변경 토스트 알림 및 선택적 Windows 시작 프로그램 등록
11. 개발자 서버·광고·추적 없음 — Windows DPAPI 로컬 세션 암호화 적용
12. 한국어 및 English 양방향 UI 및 앱 내 언어 전환 지원

### 검색 키워드 (Keywords — 최대 7개, 각 40자 이내, 전체 고유 단어 21개 이하, 타사 제품명 제외)
> **Policy 10.1.3 주의**: "YouTube Music", "Spotify" 등 타사 제품명은 검색어(Keywords) 필드에 넣지 마세요.
1. `음악 플레이어`
2. `스트리밍 플레이어`
3. `싱크 가사`
4. `미니 플레이어`
5. `오프라인 음악`
6. `WinUI 3`
7. `네이티브 오디오`

---

## 4. English Store Listing (`en-US`)

### Short description (max 1,000 characters)
> A fast, lightweight native Windows 11 desktop music player for your YouTube Music Premium account. Built with WinUI 3 and NativeAOT, featuring time-synced lyrics, Mini Player, offline playback, and deep Windows shell integration. (Independent unofficial client.)

### Description (max 10,000 characters — discloses external service dependency upfront per Policy 10.2.4)
```text
Important: An active YouTube Music Premium (or YouTube Premium) subscription is required to use this app. Boombox Deck is an independent, unofficial third-party Windows client and is not affiliated with, sponsored by, or endorsed by Google LLC or YouTube.

Boombox Deck is a native Windows 11 desktop client for YouTube Music built from the ground up with WinUI 3, C#, and .NET NativeAOT—not a web wrapper. It delivers fast startup, low memory usage, and a Fluent Design experience tailored for Windows 11.

Native Windows 11 Experience
- Mica backdrop with Light, Dark, System, and High Contrast theme support
- Per-monitor DPI scaling and full keyboard & screen-reader accessibility
- Fast startup and low resource footprint powered by .NET NativeAOT (x64 & ARM64)

Native Audio Playback Engine
- Direct Windows Media Foundation playback with gapless track transitions
- Configurable streaming and offline quality (High up to 256 kbps, Normal, Low) with Opus or AAC codec preference
- Loudness normalization targeting YouTube's -14 LUFS loudness level
- Quick audio output device switcher with hot-plug detection and optional pause on disconnect
- Configurable Smart Stream Cache (512 MB – 10 GB) for instant local replay

Time-Synced Lyrics & Immersive Views
- Dual-source lyrics (YouTube Music + LRCLIB) with spring-animated synced scrolling, click-to-seek, and instrumental indicators
- Full-window and fullscreen (F11) Now Playing view with blurred artwork backdrop and large synced lyrics
- Always-on-top Compact Overlay Mini Player with live lyric line, transport controls, like toggle, and mouse-wheel volume

Offline Downloads & Auto-Sync
- Save individual tracks, albums, and playlists locally for offline listening
- Dedicated Offline library view with automatic playlist re-sync on launch or reconnect

Browse, Library & Queue Management
- Home (mood/genre filters), Explore (New Releases, Charts by country, Moods & Genres, Listening History), and live Search suggestions
- Full Library management: Liked Songs, Playlists (create, edit, reorder, delete), Albums, Artists, and Subscriptions
- Persistent queue restored across restarts (up to 500 tracks), drag-and-drop reordering, Radio/Autoplay tuner, and Related tracks tab

Deep Windows 11 Shell Integration
- System Media Transport Controls (SMTC) and hardware media keys
- System tray icon with quick controls and two-stage idle memory trimming while audio continues playing
- Taskbar thumbnail toolbar controls and JumpList (Liked Music + recent playlists/albums)
- Silent background Now Playing toast notifications with skip buttons and opt-in Start with Windows
- Full English and Korean UI with in-app language switching

Privacy First
- No developer-owned servers, no ads, and no third-party analytics or tracking SDKs
- Signs in directly on Google's official sign-in page inside an isolated InPrivate WebView2 without ever accessing your password; session tokens are encrypted locally with Windows DPAPI
```

### Product features (max 20 items, max 200 chars each, no manual bullet characters)
1. Native Windows 11 Fluent Design built with WinUI 3 and .NET NativeAOT
2. Mica backdrop with Light, Dark, System, and High Contrast theme support
3. Gapless native audio playback with Opus/AAC codec preference and loudness normalization
4. Configurable streaming and offline quality (up to 256 kbps) plus Smart Stream Cache
5. Time-synced lyrics via YouTube Music and LRCLIB with click-to-seek
6. Fullscreen Now Playing view (F11) with artwork backdrop and Compact Overlay Mini Player
7. Offline downloads for tracks, albums, and playlists with automatic playlist sync
8. Quick audio output device switcher with automatic pause on device disconnect
9. System tray with low-memory idle mode, SMTC media keys, taskbar controls, and JumpList
10. Silent background track-change toast notifications and opt-in Start with Windows
11. Zero developer servers, ads, or analytics — local sessions protected with Windows DPAPI
12. Complete English and Korean localization with in-app language switching

### Keywords (max 7 terms, max 40 chars each, max 21 unique words total; no third-party product names per Policy 10.1.3)
1. `music player`
2. `streaming player`
3. `synced lyrics`
4. `mini player`
5. `offline music`
6. `WinUI 3`
7. `native audio`

---

## 5. 스크린샷 및 스토어 이미지 촬영 계획 (Screenshots & Art Assets)

### 기술 요구사항 (Microsoft Learn: App screenshots, images, and trailers for MSIX apps)
- **파일 형식**: 실제 PNG 파일(`.png`, 최대 50 MB)
- **Desktop 스크린샷 해상도**: 최소 `1366 × 768` 이상 (권장: **`1920 × 1080`** 또는 `2560 × 1440` 16:9).
- **권장 수량**: 최소 1장 필수, **5~8장 권장** (최대 10장).
- **레이아웃 팁**: 하단 1/3에 Store 텍스트 오버레이가 올라올 수 있으므로 핵심 UI는 상단 2/3에 배치하고, 별도 마케팅 문구/배지를 덧씌우지 마세요.
- **저작권/콘텐츠 주의 (Policy 11.1 & 11.2)**:
  - 스크린샷에 성인물·선정적·욕설이 포함된 앨범 커버나 트랙 제목이 보이지 않도록 주의하세요(Policy 11.1: 메타데이터/스크린샷은 PEGI 12 / ESRB E10+ 이하 수준 유지).
  - 개인정보(실제 개인 이메일 주소나 실명)가 노출되지 않도록 데모 계정/깔끔한 프로필 상태로 촬영하세요.
- **다국어**: `ko-KR` 등록 정보에는 한국어 UI 스크린샷을, `en-US` 등록 정보에는 영어 UI 스크린샷을 각각 업로드하는 것이 좋습니다.

### 권장 촬영 컷 (6장)

| 순서 | 화면 | 캡처 포인트 | 한국어 캡션 (200자 이내) | English Caption (max 200 chars) |
|---|---|---|---|---|
| 1 | **홈 (Home) — 다크 테마** | Mica 사이드바 + 맞춤 피드 + 하단 플레이어 바 + 우측 대기열 패널 | Windows 11 Mica 디자인과 함께 홈 피드와 대기열을 한눈에 탐색하세요. | Browse your personalized Home feed and queue in a native Windows 11 Mica interface. |
| 2 | **지금 재생 중 (Now Playing)** | 블러 앨범 아트 배경 + 대형 앨범 아트 + 실시간 싱크 가사 하이라이트 | 블러 앨범 아트 배경과 실시간 싱크 가사로 음악에 몰입하세요. | Immerse yourself with a blurred artwork backdrop and live time-synced lyrics. |
| 3 | **탐색 / 검색 (Explore or Search)** | 실시간 검색 제안 또는 탐색 차트/무드 카드 그리드 | 신곡, 차트, 무드 및 장르를 빠르게 탐색하고 카탈로그와 보관함을 검색하세요. | Discover new releases, charts, and moods, or search your catalog and library instantly. |
| 4 | **보관함 / 재생목록 상세** | 앨범·재생목록 헤더, 트랙 목록, 오프라인 저장 버튼 및 우측 가사/관련 탭 | 좋아요 표시한 음악, 재생목록, 앨범, 아티스트를 깔끔하게 관리하세요. | Organize Liked Songs, playlists, albums, and artists with full playlist editing. |
| 5 | **미니 플레이어 + 라이트 테마** | 데스크톱 위 Compact Overlay 미니 플레이어(실시간 가사 1줄) + 라이트 테마 메인 창 또는 트레이 메뉴 | 작업 중에도 항상 위에 고정되는 미니 플레이어와 라이트·다크 테마를 지원합니다. | Stay in your flow with the always-on-top Mini Player and Light/Dark theme support. |
| 6 | **오프라인 및 설정 (Offline / Settings)** | 오프라인 저장 목록 또는 오디오 음질/코덱/캐시/언어 설정 화면 | 오프라인 다운로드, Opus/AAC 음질 설정, 스마트 캐시와 출력 장치를 세밀하게 제어하세요. | Fine-tune offline downloads, Opus/AAC quality, Smart Stream Cache, and audio output. |

### Store 로고 (Store Logos)
- **1:1 App tile icon (`300 × 300` PNG)**: 강력 권장. `docs/logo/boombox.svg`에서 `300 × 300` PNG를 투명 배경(또는 브랜드 배경)으로 내보내 업로드하세요. (미업로드 시 패키지 내부 `StoreLogo.png`가 사용되지만, 300×300 전용 PNG 업로드 시 Store 검색/상세 페이지에서 훨씬 선명하게 표시됩니다.)
- **16:9 Super hero art (`1920 × 1080` PNG, 선택)**: 텍스트·UI 없이 깔끔한 브랜드 아트워크를 올리면 Store 프로모션 레이아웃에 활용될 수 있습니다.
