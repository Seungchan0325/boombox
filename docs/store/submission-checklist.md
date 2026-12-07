# Microsoft Store 제출 체크리스트 (Partner Center 단계별 가이드)

> 이 문서는 Partner Center 개발자 계정 생성부터 최초 Store 제출, 로컬 WACK 검증, 향후 업데이트까지의 절차를 순서대로 정리한 실행 체크리스트입니다.
> - 상세 설명·키워드·스크린샷 계획: [`docs/store/listing.md`](listing.md)
> - 개인정보 처리방침 초안(한/영): [`docs/store/privacy-policy.md`](privacy-policy.md)
> - 정책 검토 및 `runFullTrust` 사유서: [`docs/store/policy-review.md`](policy-review.md)

---

## 1단계: 사전 준비 (Partner Center 등록 전)

- [ ] **ARM64 MSVC 빌드 도구 설치 확인** *(x64+ARM64 통합 번들용)*
  - Visual Studio Installer → **수정** → 개별 구성 요소 → **`MSVC v14x - VS C++ ARM64/ARM64EC build tools`** (`Microsoft.VisualStudio.Component.VC.Tools.ARM64`) 설치.
  - 설치 전에도 `scripts/package.ps1 -Store`는 x64 전용 `.msixupload`를 정상 생성합니다. 설치 후 다시 실행하면 자동으로 x64+ARM64 `.msixbundle`이 담긴 `.msixupload`가 생성됩니다.
- [ ] **개인정보 처리방침 공개 HTTPS URL 확인**
  - [`docs/store/privacy-policy.md`](privacy-policy.md)에는 게시자 정보(`seungchan`, GitHub Issues URL)가 반영되어 있으며, `docs/_config.yml`에서 `https://seungchan0325.github.io/boombox/store/privacy-policy`만 GitHub Pages로 게시하도록 설정되어 있습니다.
  - 브라우저에서 해당 공개 HTTPS 페이지가 정상 열리는지 확인하고, 시행일이나 연락처를 바꿀 경우 함께 갱신합니다.
- [ ] **스크린샷 및 Store 로고 준비**
  - [`docs/store/listing.md`](listing.md) §5의 촬영 계획에 따라 `1920 × 1080` 이상 PNG 스크린샷 5~6장 촬영 (`ko-KR` 한국어 UI / `en-US` 영어 UI 각각 준비 권장).
  - 개인 이메일이나 PEGI 12 / ESRB E10+ 초과 수위의 앨범 아트·트랙 제목이 포함되지 않았는지 확인합니다.
  - `docs/logo/boombox.svg`에서 **1:1 App tile icon (`300 × 300` PNG)**을 내보냅니다.
- [ ] **심사용 테스트 계정 (Policy 10.3.1)**
  - 첫 제출은 테스트 계정 없이 합니다(결정: 2026-12-04). 아래 5-6의 인증 참고 사항에 "본인 Premium 계정으로 로그인해 테스트" 안내만 넣습니다.
  - 10.3.1(테스트 불가)로 거절되면 그때 테스트 계정 제공 또는 로그인 없이 볼 수 있는 화면 추가를 다시 검토합니다.

---

## 2단계: Partner Center 개발자 계정 및 앱 이름 예약

- [ ] **Microsoft Partner Center 개발자 계정 생성 및 신원 확인 완료**
  - 접속: `https://partner.microsoft.com/dashboard`
  - 개인 개발자라면 **Individual(개인)** 계정 선택(Policy 10.14). 계정 신원 확인(Identity verification)이 완료되어야 제출이 가능합니다.
- [ ] **새 앱 생성 및 이름 예약**
  - **Apps and games** → **New product** → **MSIX or PWA app** 선택.
  - Partner Center에서 **`Boombox Deck`**이 예약되어 있으며, `Package.appxmanifest`에도 동일하게 반영되어 있습니다(`seungchan.BoomboxDeck`).
  - *(권장)* `en-US`와 `ko-KR` 패키지 표시 이름을 예약한 앱 이름(`Boombox Deck`)과 통일합니다.
- [ ] **Product Identity 값 확인**
  - 앱 개요 → **Product management** → **Product identity**의 아래 3개 값이 `Package.appxmanifest`와 **대소문자·공백까지** 일치하는지 확인합니다:
    1. `Package/Identity/Name` (예: `seungchan.BoomboxDeck`)
    2. `Package/Identity/Publisher` (예: `CN=23894CEE-F72D-4663-8C6F-138E722EC06F`)
    3. `Package/Properties/PublisherDisplayName` (예: `seungchan`)

---

## 3단계: `Package.appxmanifest` Identity 반영 및 Store 패키지 빌드

- [ ] **매니페스트 Identity 업데이트 (`scripts/set-store-identity.ps1`)**
  - 먼저 `-WhatIf`로 변경 내용을 미리 확인한 뒤 실행합니다:
    ```powershell
    # 미리보기
    pwsh -File scripts/set-store-identity.ps1 `
      -IdentityName "<Partner Center Package/Identity/Name>" `
      -IdentityPublisher "CN=<Partner Center GUID>" `
      -PublisherDisplayName "<Partner Center PublisherDisplayName>" `
      -DisplayName "<예약된 앱 이름>" `
      -Version "1.0.0.0" `
      -WhatIf

    # 실제 반영
    pwsh -File scripts/set-store-identity.ps1 `
      -IdentityName "<Partner Center Package/Identity/Name>" `
      -IdentityPublisher "CN=<Partner Center GUID>" `
      -PublisherDisplayName "<Partner Center PublisherDisplayName>" `
      -DisplayName "<예약된 앱 이름>" `
      -Version "1.0.0.0"
    ```
  - **버전 규칙**: 4자리(`Major.Minor.Build.0`), `Major >= 1`, 마지막 4번째 자리는 **반드시 `0`**(Store 예약).
  - `git diff Package.appxmanifest`로 변경 값을 최종 확인하고 커밋합니다.
- [ ] **Microsoft Store 업로드용 `.msixupload` 빌드 (`scripts/package.ps1 -Store`)**
  ```powershell
  pwsh -File scripts/package.ps1 -Store
  ```
  - 출력물 (`artifacts\`, `<name>`은 `DisplayName` 기준 `Boombox Deck`이므로 공백 포함 경로를 따옴표로 감싸세요):
    - ARM64 MSVC 도구가 설치된 경우:
      - `"artifacts\Boombox Deck_<version>_x64_arm64_store.msixbundle"` (미서명, 프레임워크 종속)
      - **`"artifacts\Boombox Deck_<version>_x64_arm64_store.msixupload"`** ← **Partner Center 업로드 대상** (`.msixbundle` + x64/arm64 `.appxsym` 심볼 포함)
    - ARM64 MSVC 도구가 아직 없는 경우:
      - `"artifacts\Boombox Deck_<version>_x64_store.msix"` (미서명, 프레임워크 종속)
      - **`"artifacts\Boombox Deck_<version>_x64_store.msixupload"`** ← **Partner Center 업로드 대상** (`.msix` + x64 `.appxsym` 심볼 포함)
  - Store 제출 패키지는 **서명하지 않습니다**(인증 통과 후 Microsoft Store가 Microsoft 인증서로 자동 서명).
  - 스크립트가 자동으로 미서명 여부, `Microsoft.WindowsAppRuntime.2` 프레임워크 의존성, `EN-US`/`KO-KR` 언어 리소스 포함 여부를 검증합니다.

---

## 4단계: Windows App Certification Kit (WACK) 로컬 검증

> WACK(`appcert.exe`)은 `requireAdministrator` 권한 상승과 패키지 임시 설치/검증이 필요하므로 **관리자 권한 PowerShell**에서 활성 데스크톱 세션으로 직접 실행하세요.

- [ ] **WACK 실행 (관리자 PowerShell)**
  ```powershell
  # x64+arm64 번들 빌드 시 파일명을 "Boombox Deck_*_x64_arm64_store.msixbundle" 로 교체하세요.
  & "C:\Program Files (x86)\Windows Kits\10\App Certification Kit\appcert.exe" reset
  & "C:\Program Files (x86)\Windows Kits\10\App Certification Kit\appcert.exe" test `
    -appxpackagepath "$PWD\artifacts\Boombox Deck_1.0.0.0_x64_store.msix" `
    -reportoutputpath "$PWD\artifacts\wack-report.xml"
  ```
- [ ] **서명/의존성 오류 시 대안**:
  - `appcert.exe`의 로컬 배포 단계가 미서명 패키지에서 `0x800B0100 (TRUST_E_NOSIGNATURE)`를 반환하면, 로컬 테스트용 개발 인증서로 서명된 프레임워크 종속 사본(`pwsh -File scripts/package.ps1 -FrameworkDependent -Arch x64 -CertPath <외부경로>\devcert.pfx`)을 만들어 Windows Sandbox 또는 테스트 PC에서 인증서 신뢰 후 WACK를 실행하세요.
  - **주의**: Partner Center에는 반드시 `scripts/package.ps1 -Store`가 생성한 **미서명 `.msixupload`**를 업로드해야 합니다.
- [ ] **결과 확인 (`artifacts\wack-report.xml`)**:
  - **Required 테스트** 전체 **PASSED** 확인 (App manifest, Branding validation, Platform appropriate files, UAC, WinRT metadata, Banned files, Private code signing).
  - **Optional 테스트** 중 `Digitally signed file test` 경고는 미서명 Store 패키지에서 정상(Store가 서명함).
- [ ] **내레이터(Narrator) 및 키보드 기본 흐름 점검**:
  - `Win+Ctrl+Enter`로 내레이터를 켜고 키보드만으로 로그인 화면 → 홈 → 재생/일시정지 → 설정 이동이 문제없는지 확인.

---

## 5단계: Partner Center 제출 작성 (Submission Wizard)

앱 개요 → **Start your submission** 클릭 후 각 섹션을 순서대로 작성합니다.

### 5-1. Pricing and availability (가격 및 배포 범위)
- [ ] **Markets**: 배포할 국가 선택 *(중국 등 국가별 특수 규정(Policy 11.10)이나 YouTube Music 미지원 국가는 필요에 따라 제외 검토)*.
- [ ] **Visibility**: `Make this product available and discoverable in the Store` *(처음 테스트 배포 시 `Available but not discoverable`로 비공개 테스트도 가능)*.
- [ ] **Schedule**: 인증 통과 즉시 게시 또는 수동 게시 선택.
- [ ] **Base price**: **`Free`** (무료).

### 5-2. Properties (속성)
- [ ] **Category**: `Music`
- [ ] **Privacy policy URL**: 1단계에서 호스팅한 공개 HTTPS URL 입력 **(필수)**.
- [ ] **Website / Support contact info**: GitHub 저장소 또는 지원 이메일 입력.
- [ ] **System requirements / Hardware preferences**: 기본 Desktop(키보드/마우스) 유지.

### 5-3. Age ratings (연령 등급 — IARC)
- [ ] [`docs/store/policy-review.md`](policy-review.md) §3의 가이드를 참고해 IARC 설문 작성 → **Save and generate** 클릭.

### 5-4. Packages (패키지 업로드)
- [ ] 3단계에서 빌드한 **`artifacts\Boombox Deck_<version>_*_store.msixupload`** 파일을 드래그 앤 드롭으로 업로드.
- [ ] 업로드 검증 완료 후 **Show details**에서 아래 항목 확인:
  - Architecture: `x64` (및 `ARM64` 포함 시 양쪽 표시)
  - Languages: **`English (en-US)`**, **`Korean (ko-KR)`** 모두 표시
  - Capabilities: `internetClient`, `runFullTrust`
  - Device family: `Windows.Desktop` (`10.0.22621.0`+)

### 5-5. Store listings (스토어 등록 정보 — `en-US` & `ko-KR` 모두 작성!)
- [ ] **English (en-US)** 선택 후 [`docs/store/listing.md`](listing.md) §4 내용 입력:
  - Product name, Description, Product features(최대 20개), Short description, Keywords(7개), Copyright and trademark info
  - Desktop Screenshots (영어 UI PNG 5~6장 + 캡션), 1:1 App tile icon (`300 × 300` PNG)
  - 최초 제출이므로 *What's new in this version*은 비워 둡니다.
- [ ] **Manage additional languages**에서 **Korean** 추가(또는 자동 표시된 **Korean** 클릭) 후 [`docs/store/listing.md`](listing.md) §3 내용 및 한국어 UI 스크린샷·캡션·로고 입력.

### 5-6. Submission options (제출 옵션)
- [ ] **Restricted capabilities (`runFullTrust`)**:
  - [`docs/store/policy-review.md`](policy-review.md) §2의 영문 승인 사유서 붙여넣기.
- [ ] **Notes for certification (Policy 10.3.1)**:
  - 아래 문구를 그대로 입력합니다(테스트 계정 없이 제출):
    ```text
    Testing instructions:
    1. Boombox Deck is an independent desktop client for YouTube Music. Like the official YouTube Music apps, it requires
       the user's own YouTube Music Premium (or YouTube Premium) subscription; there is no separate account system.
    2. To test, click "Sign in with Google" and sign in with any Google account that has an active YouTube Music Premium
       or YouTube Premium subscription. Sign-in happens on Google's own sign-in page in an isolated window; the app never
       sees the password.
    3. After sign-in the Home feed loads. Play any track to check playback, synced lyrics, the mini player, the tray
       icon and Settings.
    4. Without a subscription the app shows only the sign-in screen; it does not bypass ads or paywalls.
    5. All data stays on the device inside the app container; the app uses no developer-owned server.
    ```

### 5-7. 최종 검토 및 제출
- [ ] 모든 섹션에 완료 체크(✓)가 표시되면 **Submit to the Store** 클릭.
- [ ] 인증 진행 상태 모니터링 (보통 1~3 영업일 소요; `runFullTrust` 최초 승인 검토로 며칠 더 걸릴 수 있음).
- [ ] 심사 거절 시 Partner Center 인증 보고서의 실패 정책 조항을 확인하고, 이의 제기가 필요하면 `reportapp@microsoft.com`으로 문의(Policy Certification Appeal Process).

---

## 6단계: 출시 후 업데이트 워크플로 (선택: `winapp store` / `msstore`)

1. `Package.appxmanifest`의 `Identity.Version`을 올립니다(예: `1.0.0.0` → `1.0.1.0`, 마지막 자리는 항상 `0`).
2. `pwsh -File scripts/package.ps1 -Store`로 새 `.msixupload`를 생성합니다.
3. Partner Center 웹에서 새 제출을 만들거나, Microsoft Entra ID 계정이 연결된 경우 WinApp CLI 내장 Store CLI로 업로드할 수 있습니다:
   ```powershell
   # 최초 1회 설정 (Entra ID 계정 필요 — MSA 계정은 미지원)
   winapp store reconfigure

   # 새 .msixupload를 드래프트로 업로드 (커밋 전 Partner Center에서 확인 권장)
   winapp store publish . -i ".\artifacts\Boombox Deck_1.0.1.0_x64_arm64_store.msixupload" --noCommit
   ```
   - 참고: `winapp store` 명령은 최초 실행 시 Microsoft Store Developer CLI(`msstore`)를 자동 다운로드합니다.
   - 주의: 기존 발행본이 있는 상태에서 `msstore publish`를 실행하면 대기 중인 드래프트를 덮어쓰므로, 릴리스 노트 등 메타데이터 수정은 `publish` **이후**에 진행하세요.
