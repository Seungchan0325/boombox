# Boombox — Windows 11 네이티브 YouTube Music 클라이언트 설계 명세서

## 1. 프로젝트 개요 및 핵심 목표
- **프로젝트명 / 사용자 표시 앱 이름**: `boombox` (`boombox.csproj`, `boombox.exe`, 타이틀바·매니페스트·트레이·토스트·시작 프로그램 표시명 모두 소문자 `boombox`; C# 코드 네임스페이스는 `Boombox`)
- **핵심 목표**: 최소한의 메모리·CPU·GPU 리소스로 동작하면서도 Windows 11과 완벽하게 어우러지는 순수 네이티브 YouTube Music 클라이언트
- **기술 기반**: WinUI 3 + C# (.NET 11 SDK 환경), MSIX 패키지 앱
- **타겟 플랫폼**: Windows 11 전용 (22H2 / Build 22621 이상), `x64` + `ARM64`
- **현지화**: 한국어 · 영어 다국어 지원 (`.resw` 리소스, Windows 표시 언어 자동 추종 + 설정 내 수동 전환)
- **계정 정책**: Google 로그인 필수 + YouTube Premium 구독 필수 (단일 기본 계정, 브랜드 계정 전환 미지원)

## 2. 핵심 아키텍처 결정 사항
- **순수 네이티브 (InnerTube + 네이티브 오디오)**: WebView2 상시 유지 금지. 로그인 및 PO 토큰 갱신 시에만 일시적으로 띄웠다가 즉시 해제.
- **스트림 추출**: 100% 자체 C# 추출 (`IStreamResolver` 인터페이스 분리, 경량 JS/AST 파서 + 일시적 WebView2 PO 토큰 발급, `yt-dlp` 외부 바이너리 미사용).
- **미디어 범위**: 오디오 전용 (비디오 디코더·GPU 파이프라인 배제, 필요 시 브라우저로 열기).
- **오디오 엔진**: Windows 네이티브 `Windows.Media.Playback.MediaPlayer` (Media Foundation) — Premium 256kbps AAC/Opus, 출력 장치 선택(`AudioDevice`), 갭리스 재생, 유튜브 `loudnessDb` 기반 볼륨 평준화.
- **Windows 11 통합**:
  - SMTC + 하드웨어 미디어 키
  - 시스템 트레이 상주 + 2단계 초절전 모드 (즉시 숨김 → 유휴 60초 후 메인 페이지 UI 트리·이미지 캐시 언로드 및 워킹셋 정리)
  - 작업 표시줄 썸네일 툴바(`ITaskbarList3`) + 점프 리스트(`JumpList`)
  - Compact Overlay 미니 플레이어
  - MSIX `StartupTask` 자동 실행 + 백그라운드 곡 변경 토스트 알림(`AppNotificationManager`)
- **v1 기능 범위**:
  - 홈, 탐색(차트·분위기/장르·신곡), 검색(+자동완성), 보관함, 대기열/라디오, 좋아요, 재생 기록 동기화
  - 재생목록 관리(생성·편집·삭제·순서 변경) 및 아티스트 구독
  - 실시간 싱크 가사 (YouTube Music 기본 가사 + LRCLIB 폴백 및 SQLite 캐싱)
  - 스마트 스트림 캐시 (다음 곡 프리페치 + 용량 상한 LRU 캐시)
  - 오프라인 저장/재생 (`LocalAppData` + SQLite, 수동 저장 + 오프라인 재생목록 자동 동기화, 스트리밍/오프라인 음질 개별 설정)
- **UI/UX**: Windows 11 Fluent 2 (`Mica` / `Mica Alt`, 시스템 라이트/다크, 좌측 `NavigationView`, 타이틀바 검색, 하단 플레이어 바, 우측 대기열·가사 패널 + 전체 화면 가사 확장)
- **스택 및 배포 프로필 (Phase 5 확정 — NativeAOT 기본 채택)**: `CommunityToolkit.Mvvm`, `System.Text.Json` Source Generation, `Microsoft.Data.Sqlite` 등 AOT-친화 스택을 채택하고, Phase 5 벤치마크(5회 중앙값, R2R → NativeAOT)를 바탕으로 **Release 기본 배포 프로필을 NativeAOT로 확정**.
  - **벤치마크 중앙값 (R2R → NativeAOT)**:
    - 시작·복호화: 창 표시 `836 → 265 ms`, 셸 표시 `1032 → 435 ms`, 홈 피드 `2120 → 2118 ms`(네트워크 지배), 복호화 엔진 워밍업 `162 → 57 ms`, 곡당 복호화 `125 → 43 ms`, `--play-query` 실행→재생 `1634 → 1118 ms`
    - 메모리 (Private / Working Set): 홈 유휴 `166.7 / 248.7 → 162.8 / 213.7 MB`, 트레이 2단계 `142.0 / 36.4 → 142.9 / 19.8 MB`, 재생 중 `164.0 / 246.9 → 155.7 / 204.5 MB`
    - 배포 크기: 런타임 페이로드 `61.9 MB (89개 파일) → 33.5 MB (8개 파일)`, MSIX `62.4 → 13.8 MB`
  - **빌드·게시·패키징 방법**:
    - Debug (프레임워크 종속 JIT, 트리밍·AOT·CsWinRT 레벨-2 분석기 활성): `dotnet build boombox.csproj -c Debug -p:Platform=x64`
    - Release 기본 (NativeAOT, `x64` / `ARM64` 게시 프로필): `dotnet build boombox.csproj -c Release -p:Platform=x64`, `dotnet publish boombox.csproj -c Release -r win-x64` (`-r win-arm64`), `winapp run boombox.csproj --aot -c Release --arch x64`, `winapp package boombox.csproj -c Release --arch x64`
    - Release 폴백 (자체 포함·트리밍·ReadyToRun CoreCLR): `-p:BoomboxAot=false` (`winapp`에서는 `-p BoomboxAot=false`) 전달 (`publish-r2r\`로 분리 출력)
  - **ILC 경고 참고**: NativeAOT 게시 시 서드파티 `Jint` CLR 인터롭 경로에서 ILC 경고 110건(`IL2xxx` 91건, `IL3050` 19건)이 출력되나, 앱 자체 코드 및 `CsWinRT1028` 경고는 0건이며 런타임에서 `AllowClr`를 비활성화하므로 무해함(앱 회귀를 즉시 감지하기 위해 전역 억제하지 않음).
