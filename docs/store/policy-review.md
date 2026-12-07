# Microsoft Store 정책 검토 보고서 (Policy Review)

- **기준 정책**: Microsoft Store Policies **v7.20** (발행일: 2026-09-15, 시행일: 2026-10-22, `https://learn.microsoft.com/windows/apps/publish/store-policies`)
- **검토 대상**: `Boombox Deck` (`Package.appxmanifest` `seungchan.BoomboxDeck`, `boombox.csproj`, 소스 코드 전반 — WinUI 3 / .NET 11 NativeAOT / MSIX, `Windows.Desktop` 10.0.22621+)
- **검토 일자**: 2026-12-03

---

## 1. 적용 정책별 준수 현황 요약

| 정책 조항 | 항목 | 상태 | 검토 결과 및 조치 사항 |
|---|---|---|---|
| **10.1 / 10.1.1** | 고유 가치·정확한 표현·명칭 | ⚠️ **제출 시 주의** | WinUI 3 네이티브 클라이언트로서 웹앱 대비 명확한 고유 가치 보유. 앱 이름·아이콘에 `YouTube` 상표를 넣지 않고, 설명 첫머리에 "비공식 독립 클라이언트"임을 명시해야 함(`docs/store/listing.md` 반영 완료). |
| **10.1.3** | 검색 키워드 | ✅ **초안 충족** | 최대 7개, 각 40자 이내, 전체 21단어 이내, 타사 제품명(`YouTube Music` 등) 제외(`docs/store/listing.md` 반영). |
| **10.2.1** | 웹 브라우저 엔진 | ✅ **충족** | 로그인 및 PO 토큰 복구에만 OS 관리형 Microsoft Edge WebView2(최신 Chromium 엔진)를 사용하며 일반 웹 브라우징 앱이 아님. |
| **10.2.2** | 동적 코드 포함 | ⚠️ **주의 필요** | `PlayerScriptProvider`가 YouTube `base.js`를 받아 `Jint`(CLR 인터롭 비활성화)로 서명 복호화만 수행함. 설명된 재생 기능 범위를 벗어나지 않으므로 정책 취지상 방어 가능하나, 리스크 항목으로 인지 필요(아래 §5 참고). |
| **10.2.3 / 10.2.7** | 악성코드·깔끔한 제거 | ✅ **충족** | 타사 소프트웨어 번들 없음. MSIX 컨테이너에 모든 데이터가 격리되어 Windows 설정에서 제거 시 완전히 삭제됨. |
| **10.2.4** | 외부 서비스 의존성 명시 | ✅ **초안 충족** | YouTube Music Premium 구독 필수 사실을 Store 설명 **첫 문단**에 명시(`docs/store/listing.md` 반영). 커널 드라이버/NT 서비스 의존 없음. |
| **10.2.8** | Windows 설정 변경 동의 | ✅ **충족** | 시작 프로그램(`BoomboxStartupTask`)은 기본 `Enabled="false"`로 사용자 명시적 옵트인 방식만 사용. 비공식 API로 OS 설정을 변경하지 않음. |
| **10.3 / 10.3.1** | **테스트 가능성 (로그인 데모 계정)** | 🔴 **제출 전 필수 조치** | 앱 진입 시 YouTube Music Premium 로그인(`AuthGateView`)이 필수이므로, Partner Center **Notes for certification**에 Microsoft 심사자가 즉시 로그인해 테스트할 수 있는 **YouTube Music Premium 테스트 계정**을 제공하지 않으면 10.3.1로 거절됨. |
| **10.4.1 / 10.4.2** | 사용성·안정성 | ✅ **충족** | Windows 11 22H2(`10.0.22621.0`)+ 대상, NativeAOT 빠른 실행(창 표시 ~265 ms), 오프라인/네트워크 오류 처리 및 예외 처리 구현. |
| **10.5.1** | **개인정보 처리방침 (필수)** | ⚠️ **공개 HTTPS 확인 필요** | WinUI 3/Desktop Bridge 앱이면서 Google/YouTube 로그인 세션(`session.dat`)을 처리하므로 **공개 HTTPS 개인정보 처리방침 URL 제출이 필수**. `docs/store/privacy-policy.md` 작성 및 `docs/_config.yml` GitHub Pages 구성(`https://seungchan0325.github.io/boombox/store/privacy-policy`) 완료 — 제출 전 실제 HTTPS 페이지 접속 여부를 확인해야 함. |
| **10.5.2 / 10.5.4** | 개인정보 동의 및 암호화 | ✅ **충족** | 모든 외부 통신은 HTTPS 사용, 로컬 세션은 Windows DPAPI(`LOCAL=user`) 암호화 및 메모리 제로화(`CryptographicOperations.ZeroMemory`). 개발자 자체 서버·광고·추적 SDK 없음. `PlaybackTelemetryReporter`와 `lrclib.net` 통신을 개인정보 처리방침에 투명하게 고지. |
| **10.6** | 권한(Capabilities) 선언 | ⚠️ **사유서 제출 필수** | `internetClient`와 제한된 권한 `rescap:runFullTrust`만 최소 선언(카메라·마이크·위치·광범위 파일 접근 없음). 제출 시 Partner Center에서 `runFullTrust` 사용 사유 제출 필요(아래 §2 문구 사용). |
| **10.7** | 현지화(Localization) | ✅ **충족 (목록 양쪽 작성 필요)** | `en-US` / `ko-KR` 598개 문자열 완전 대칭 현지화. 패키지에 두 언어가 모두 선언되므로 Partner Center의 Store Listing도 **영어와 한국어 모두** 작성해야 함(`docs/store/listing.md` 작성 완료). |
| **10.8** | 금융 거래 | ✅ **해당 없음** | 무료 앱이며 인앱 결제·자체 구독 결제·후원·암호화폐 기능 없음. (YouTube Premium 구독 안내는 외부 브라우저 링크만 제공.) |
| **10.9** | 알림(Notifications) | ✅ **충족** | 로컬 `AppNotificationManager` 무음(MuteAudio) 곡 변경 토스트만 사용(WNS 푸시 미사용). 설정에서 끌 수 있으며 Windows 알림/방해 금지 설정을 준수함. 광고나 민감 정보 미포함. |
| **10.10** | 광고 | ✅ **해당 없음** | 앱 자체 광고 및 광고 SDK 없음. |
| **10.14** | 개발자 계정 유형 | ✅ **충족 (개인 계정 가능)** | 금융 정보 수집·비즈니스 사칭 없음. 개인(Individual) 개발자 계정으로 제출 가능(게시자 이름을 기업명처럼 오인되지 않게 설정할 것). |
| **11.1** | 메타데이터 콘텐츠 등급 | ⚠️ **스크린샷 주의** | 스토어 설명·스크린샷은 PEGI 12 / ESRB E10+ 이하 수위만 허용. 스크린샷 촬영 시 선정적·욕설이 포함된 앨범 커버/트랙 제목이 노출되지 않도록 주의. |
| **11.2** | **제3자 지식재산권(IP)·상표** | 🔴 **핵심 리스크** | 비공식 YouTube Music 클라이언트이므로 Google/YouTube 상표·로고 비사용 및 비제휴 고지가 필수. 정책 준수 노력과 별개로 권리자(Google LLC)의 IP/약관 침해 신고 시 스토어에서 내려갈 수 있음(아래 §5 상세 분석). |
| **11.11 / 11.11.3** | 연령 등급 (IARC) | ⚠️ **설문 정확 응답** | Partner Center에서 IARC 설문 완료 필수. YouTube Music 카탈로그에 성인/Explicit 음악이 존재할 수 있으나, 기존 YouTube Music Premium 계정 로그인을 통해서만 접근 가능하므로 **11.11.3 요건 충족**(아래 §3 설문 가이드 참고). |
| **11.12** | 사용자 생성 콘텐츠(UGC) | ⚠️ **참고** | Boombox Deck은 사용자가 콘텐츠를 업로드·댓글 작성하는 기능이 없으나, YouTube Music의 커뮤니티 재생목록·트랙을 탐색함. 모든 콘텐츠가 제3자(YouTube Music) 출처임을 명확히 고지해야 함. |

---

## 2. 제한된 권한(`rescap:runFullTrust`) 승인 사유서 (Partner Center 제출용)

Partner Center에서 `.msixupload` 업로드 후 **Submission options → Restricted capabilities (`runFullTrust`)** 입력란에 아래 영문 사유서를 그대로 복사해 넣으세요.

### English (Partner Center 제출용 원문)
```text
Boombox Deck is a native Windows 11 desktop application built with the Windows App SDK (WinUI 3) and .NET NativeAOT. Packaged WinUI 3 desktop applications execute as full-trust Medium IL processes (Windows.FullTrustApplication), which requires the runFullTrust restricted capability in Package.appxmanifest.

Specifically, Boombox Deck uses full-trust desktop APIs solely for standard Windows 11 desktop music player features:
1. Windows App SDK / WinUI 3 desktop runtime, packaged COM toast notification activation (windows.comServer / windows.toastNotificationActivation), and opt-in startup task (windows.startupTask, disabled by default).
2. System tray icon and context menu (Shell_NotifyIcon, CreatePopupMenu, TrackPopupMenuEx, SetWindowSubclass) so users can control playback and minimize the player to the system tray.
3. Taskbar hover thumbnail playback buttons (ITaskbarList3 via CoCreateInstance) synchronized with the current track and Windows light/dark taskbar theme.
4. Working-set memory trimming (K32EmptyWorkingSet) when idle in the system tray to minimize background RAM footprint.
5. Isolated, InPrivate Microsoft Edge WebView2 (WebView2Loader.dll / HWND_MESSAGE host) strictly for signing in through Google's official sign-in page without accessing user passwords.

The application does not request administrator elevation, does not install services or drivers, does not access broad user files outside its own MSIX app data container, and does not collect or transmit data to any developer server.
```

### 한국어 요약 (참고용)
- WinUI 3 / Windows App SDK 데스크톱 앱(`Windows.FullTrustApplication`) 실행 및 패키지 COM 토스트 활성화·옵트인 시작 작업에 구조적으로 필수.
- 시스템 트레이(`Shell_NotifyIcon`), 작업 표시줄 썸네일 컨트롤(`ITaskbarList3`), 트레이 절전 메모리 정리(`K32EmptyWorkingSet`), 격리된 InPrivate WebView2 로그인 창 호스팅 용도로만 사용.
- 관리자 권한 상승, 서비스/드라이버 설치, 앱 컨테이너 외부 광범위 파일 접근, 개발자 서버 전송 없음.

---

## 3. 연령 등급(IARC) 설문 작성 가이드 (Policy 11.11)

Partner Center **Age ratings** 단계에서 IARC 설문을 작성할 때 아래 기준을 참고하세요.

1. **카테고리 선택**: **Utility, Productivity, Communication, or Other** 중 해당 항목 또는 **Music / Entertainment / Reference, News, or Educational / Streaming Media** 계열 선택(Partner Center UI 최신 항목 중 "미디어/음악 스트리밍 앱"에 가장 부합하는 항목 선택).
2. **앱 자체의 콘텐츠**: Boombox Deck 자체에는 폭력, 선정성, 도박, 혐오 표현, 약물 묘사가 없습니다.
3. **외부 웹/스트리밍 콘텐츠 접근 (중요)**:
   - 설문 중 *"Does the app allow users to access uncontrolled web content / music / user-generated content from third-party services?"* 또는 *"Does the app allow searching/streaming music that may include explicit lyrics?"* 성격의 질문에는 **사실대로 "예(Yes)"**로 응답하는 것이 안전합니다.
   - **Policy 11.11.3 근거**: Boombox Deck은 앱 실행 시 기존 **YouTube Music Premium 계정 로그인**을 필수로 거치며, 연령 제한 및 콘텐츠 필터링은 사용자의 Google/YouTube 계정 설정(제한 모드 등)을 따릅니다.
4. **사용자 간 상호작용(User Interaction) / 개인정보 공유 / 위치 공유 / 디지털 구매**:
   - 사용자 간 채팅·DM·업로드: **아니오(No)**
   - 기기 위치 공유: **아니오(No)**
   - 앱 내 디지털 상품 구매(IAP): **아니오(No)**
5. **예상 등급**: 제3자 음악 스트리밍 클라이언트 특성상 **12+ (PEGI 12 / ESRB Teen / KR 12세 이용가)** 또는 **3+/Everyone**(스트리밍 미디어 문항 응답에 따라 상이)이 부여됩니다. 부당하게 높은 등급이나 특정 국가 배포 불가 판정이 나오면 발행 후 IARC 인증서 이메일의 이의 제기 링크를 사용할 수 있습니다.

---

## 4. 백그라운드 오디오·시작 작업·알림·접근성 체크

### 백그라운드 오디오 및 시작 작업
- **백그라운드 재생**: WinUI 3 `runFullTrust` 데스크톱 프로세스이므로 UWP용 `extendedExecutionBackgroundAudio` 제한 권한을 선언할 필요가 없습니다. 창 닫기(`X`) 시 트레이로 최소화되며(`MinimizeToTrayOnClose`, 설정에서 끄기 가능), 60초 유휴 후 Stage 2에서 XAML UI 트리를 언로드해 메모리를 줄이면서도 Media Foundation 오디오·SMTC·토스트가 정상 유지됩니다.
- **시작 작업 (`windows.startupTask`)**: `Package.appxmanifest`에 `Enabled="false"`로 선언되어 있어 설치 직후 자동 실행되지 않으며, 사용자가 **설정**에서 직접 켠 경우에만 Windows 시작 시 트레이로 최소화되어 실행됩니다(Policy 10.2.8 및 Store 시작 작업 가이드 완벽 준수).

### 알림 (Policy 10.9)
- Windows App SDK `AppNotificationManager`로 **로컬 무음(`MuteAudio()`)** 곡 변경 알림(트레이에 숨겨져 있을 때만)과 백그라운드 재생 오류 알림만 표시합니다.
- **설정**에서 백그라운드 알림을 끌 수 있고, Windows 시스템 알림 설정·방해 금지(Focus Assist)가 적용됩니다.
- WNS 원격 푸시, 광고성 알림, 민감 정보 노출, 출처 위장 없음.

### 접근성 (Policy 10.4 & Store Readiness Checklist)
- **UI Automation**: XAML 전반에 `AutomationProperties.Name`(112개), `AutomationId`(272개), `HeadingLevel`(20개), `ItemStatus`(13개), `LiveSetting`(2개), `AccessibilityView="Raw"`(11개, 장식 요소 숨김) 적용 완료.
- **키보드 내비게이션**: `ShelfKeyboardNavigation`으로 가로 선반 단일 Tab 정지·화살표 이동·`F2` 내부 포커스·`Esc` 복귀 지원, 오버레이 패널 포커스 트랩, `Alt+Left`/`Alt+Right`/`F5`/`F11`/`Delete` 단축키 지원.
- **테마·고대비·모션 감소**: Light/Dark/System 및 전용 `HighContrast` 리소스 딕셔너리 지원, `SyncedLyricsControl`은 고대비 시 투명도/페이드 비활성화 및 `UISettings.AnimationsEnabled` 존중, `PerMonitorV2` DPI 지원.
- **제출 전 수동 권장 점검**: Microsoft Store Readiness Checklist에 따라 Windows 내레이터(Narrator)와 키보드만으로 로그인 → 홈 탐색 → 재생/일시정지 → 설정 이동 핵심 흐름을 한 번 직접 확인하는 것을 권장합니다.

---

## 5. 솔직한 거절(Rejection) 및 삭제 리스크 분석

Microsoft Store 심사 및 게시 후 유지 관점에서 **실제로 거절되거나 내려갈 수 있는 위험 요소**를 솔직하게 정리합니다.

### 리스크 1 (가장 높은 즉각 거절 요인): 테스트 계정 미제공 (Policy 10.3.1)
- **원인**: Boombox Deck은 YouTube Music Premium 계정이 없으면 `AuthGateView`에서 진입이 차단됩니다. Microsoft 심사자는 본인 유료 계정을 사용할 의무가 없으며, 로그인 벽을 통과하지 못하면 **Policy 10.3.1 (Product is Testable)**로 즉시 거절합니다.
- **대응**:
  1. 제출 시 **Notes for certification**에 심사자가 사용할 수 있는 **YouTube Music Premium 테스트 계정** 정보와 테스트 절차를 제공해야 합니다.
  2. Google 계정은 새 지역/기기 로그인 시 2단계 인증(2FA)이나 보안 확인을 요구하는 경우가 매우 많습니다. 심사자가 막히지 않도록 테스트 전용 계정의 보안 설정을 점검하거나, 일회용 백업 코드 / 테스트 방법을 Notes에 명확히 안내하세요. *(개인 주력 Google 계정의 비밀번호를 절대 제출하지 마세요!)*
  3. 만약 테스트 계정을 제공하기 어렵다면, 향후 앱에 "체험/프리뷰 모드" 또는 무료 계정에서도 UI 탐색이 가능한 흐름이 없는 한 심사 통과가 매우 어렵습니다.

### 리스크 2 (중장기 정책/법적 리스크): 비공식 YouTube Music 클라이언트 & YouTube 이용약관 / IP (Policy 11.2, 10.1.1)
- **현실**:
  - Microsoft Store 자체는 제3자 클라이언트를 일괄 금지하지 않습니다. 다만 **YouTube 이용약관(ToS)**은 공식 API 외 비공식 InnerTube 호출, 스트림 서명 복호화, 오디오 스트림의 로컬 저장(오프라인 다운로드/캐시)을 허용하지 않습니다.
  - **초기 심사 단계**에서 심사자가 "YouTube/Google의 공식 허가 없이 타사 서비스를 래핑·다운로드한다"고 판단해 Policy 11.2(제3자 콘텐츠 권리) 또는 10.1.1(타사 관계 오인)로 거절할 가능성이 존재합니다.
  - **게시 이후**에도 Google LLC가 Microsoft IP 침해 신고 양식(Policy 11.2)을 통해 삭제 요청을 보내면 Microsoft는 통상 앱을 스토어에서 내립니다.
- **Boombox Deck의 유리한 점 vs 취약한 점**:
  - ✅ **유리한 점**: YouTube Music **Premium 유료 구독자 전용**으로 제한되어 있어 **광고 차단(Ad-blocking)이나 무료 사용자에게 유료 기능(백그라운드 재생·오프라인 저장)을 우회 제공하지 않습니다.** 또한 `PlaybackTelemetryReporter`로 정상적인 YouTube 재생 통계를 보고합니다. (실제 Store에서 가장 빠르게 차단되는 앱은 광고 제거·무료 MP3 추출기입니다.)
  - ⚠️ **취약한 점**: **오프라인 다운로드** 기능(`LocalFolder\offline\`)이 암호화되지 않은 `.m4a`/`.webm` 파일을 로컬 앱 컨테이너에 저장합니다. 앱 컨테이너(`%LOCALAPPDATA%\Packages\...\LocalState\offline`) 내부에 있고 외부 내보내기(Export) 기능은 없지만, 심사자나 권리자가 "YouTube 음원 다운로드 기능"으로 볼 여지가 있습니다. Store 설명에서 **"음원 추출/MP3 다운로드"** 같은 표현을 절대 쓰지 말고 **"Premium 계정용 앱 내 오프라인 재생 캐시"**로 정확히 표현하세요.

### 리스크 3 (중간 리스크): `base.js` 다운로드 및 `Jint` 실행 (Policy 10.2.2)
- **원인**: `PlayerScriptProvider`가 `music.youtube.com`/`www.youtube.com`에서 플레이어 JavaScript(`base.js`)를 받아 `Jint` 인터프리터로 스트림 URL 복호화 함수를 실행합니다.
- **평가**: Policy 10.2.2는 *"설명된 기능을 근본적으로 변경·확장하거나 정책을 위반하는 기능을 도입하기 위한 동적 코드 실행"*을 금지합니다. `Jint`는 `AllowClr`가 꺼진 샌드박스 상태로 스트림 URL 해석에만 쓰이므로 정책 취지를 위반하지 않지만, 정적 분석이나 심사 질문 시 이 목적을 명확히 설명할 수 있어야 합니다.

### 리스크 4 (낮은 리스크 — 사전 예방 가능): 이름 충돌·개인정보 URL·이중 언어 목록 누락
- **대응**:
  - Partner Center 앱 이름은 `Boombox Deck` (`seungchan.BoomboxDeck`)으로 예약·매니페스트 반영 완료(`docs/store/listing.md`).
  - `docs/store/privacy-policy.md`가 공개 HTTPS URL(`https://seungchan0325.github.io/boombox/store/privacy-policy`, `docs/_config.yml`)에서 깨지지 않고 열리는지 최종 확인.
  - 패키지가 `en-US`와 `ko-KR`을 모두 포함하므로 Partner Center에 **두 언어의 Store Listing을 모두 등록**(Policy 10.7).

---

## 6. 유사 제3자 Microsoft Store 앱들의 포지셔닝 방식

Microsoft Store에 장기간 등재되어 온 제3자 클라이언트 앱들(예: Telegram용 **Unigram**, Spotify/YouTube용 **Spotube**, YouTube용 **myTube! / Awesome Tube**, Reddit용 **Legere / Reddplanet**, 팟캐스트·스트리밍 클라이언트 등)은 다음 공통 전략을 따릅니다.

1. **독자적인 브랜드 이름과 완전히 오리지널한 아이콘**:
   - 공식 서비스 상표명("YouTube", "Spotify", "Telegram")을 앱 이름이나 아이콘에 넣지 않음(`Unigram`, `Legere`, `Boombox Deck`).
   - 아이콘 색상·형태도 공식 서비스 로고(YouTube의 빨간 재생 버튼 등)와 확연히 구분되는 독자 디자인을 유지함(Boombox Deck의 오렌지 카세트 아이콘은 이 점에서 매우 적합).
2. **설명 첫 문장에 비공식·독립 클라이언트 및 계정 요구사항 명시**:
   - *"Independent/unofficial third-party Windows client for YouTube Music. Requires an active YouTube Music Premium subscription. Not affiliated with or endorsed by Google LLC or YouTube."*
   - Policy 10.1.1(관계 오인 방지)과 10.2.4(외부 서비스 의존성 선두 고지)를 동시에 충족.
3. **네이티브 Windows 경험(고유 가치) 중심 서술**:
   - "웹사이트 대체"가 아니라 **WinUI 3, Mica, NativeAOT, SMTC, 미니 플레이어, 시스템 트레이 절전, 고대비·키보드 접근성** 등 Windows 11 네이티브 가치를 전면에 강조(Policy 10.1 "Distinct Function & Value").
4. **검색어(Keywords)에서 타사 상표 제외**:
   - Policy 10.1.3에 따라 Keywords 필드에는 `music player`, `synced lyrics`, `mini player`, `WinUI 3` 등 일반 기능 키워드만 배치.
5. **저작권/약관 준수 시그널**:
   - 광고 우회·음원 파일 추출을 표방하지 않고, 유료 구독(YouTube Music Premium) 전제와 자체 서버 미운영·프라이버시 중심 설계를 투명하게 공개.
