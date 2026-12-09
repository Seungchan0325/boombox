<p align="center">
  <img src="docs/images/logo.png" width="128" alt="Boombox Deck 로고">
</p>

<h1 align="center">Boombox Deck</h1>

<p align="center">
  Windows 11을 위한 빠른 네이티브 YouTube Music 플레이어<br>
  WinUI 3와 .NET NativeAOT로 만들었습니다. Electron도, 웹 래퍼도 아닙니다.
</p>

<p align="center">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue" alt="MIT License"></a>
  <img src="https://img.shields.io/badge/platform-Windows%2011-0078D4" alt="Windows 11">
  <img src="https://img.shields.io/badge/WinUI-3-5C2D91" alt="WinUI 3">
  <img src="https://img.shields.io/badge/.NET-NativeAOT-512BD4" alt=".NET NativeAOT">
</p>

<p align="center">
  <a href="README.md">English</a> · <b>한국어</b>
</p>

https://github.com/user-attachments/assets/6cce98f1-32fa-4e3d-93d6-80b58bd7f5bb

## 기능

**Windows 11다운 앱**
- Mica 배경, 라이트·다크·시스템 테마, 고대비 모드
- 모니터별 DPI, 키보드만으로 조작, 화면 낭독기 지원
- NativeAOT로 즉시 실행되고 메모리를 적게 씁니다
- 한국어·영어 UI, 앱 안에서 바로 전환

**네이티브 오디오**
- Media Foundation 기반 재생 엔진, 곡 사이 끊김 없는 갭리스 재생
- 스트리밍·오프라인 음질 선택 (높음 최대 256 kbps / 보통 / 낮음)
- YouTube 음량 정보를 이용한 음량 평준화
- 플레이어 바에서 출력 장치 선택, 장치를 뽑으면 자동 일시정지
- 스트림 캐시(512 MB – 10 GB)로 자주 듣는 곡은 바로 재생

**싱크 가사와 지금 재생 중 화면**
- YouTube Music과 LRCLIB의 실시간 싱크 가사: 줄을 누르면 그 위치로 이동, 간주 구간 표시
- 앨범 아트 블러 배경과 큰 가사를 보여주는 전체 화면 '지금 재생 중' (F11)
- 항상 위에 떠 있는 미니 플레이어 (가사 한 줄, 좋아요, 휠로 볼륨 조절)

**보관함, 오프라인까지**
- 무드·장르 필터가 있는 홈, 탐색(최신 음악, 국가별 차트, 무드 및 장르, 기록), 실시간 검색 제안
- 좋아요 표시한 음악, 재생목록(만들기·편집·순서 변경·삭제), 앨범, 아티스트 구독
- 곡·앨범·재생목록을 저장해 오프라인 재생, 다시 온라인이 되면 저장한 재생목록 자동 동기화
- 앱을 다시 켜도 유지되는 최대 500곡 대기열, 드래그 앤 드롭 순서 변경, 자동 재생(라디오) 튜너와 관련 음악 탭

**Windows 셸과 하나로**
- 시스템 미디어 컨트롤(SMTC)과 키보드 미디어 키
- 시스템 트레이 상주, 쉬는 동안 2단계 메모리 절약 (재생은 계속)
- 작업 표시줄 미리보기 버튼과 점프 목록 (좋아요 표시한 음악, 최근 재생목록)
- 백그라운드 곡 전환 알림, Windows 시작 시 자동 실행 (선택)

## 스크린샷

| 지금 재생 중 + 싱크 가사 | 가사 패널 |
|---|---|
| ![지금 재생 중](docs/images/ko-02-nowplaying-lyrics.jpg) | ![가사 패널](docs/images/ko-03-lyrics-panel.jpg) |
| **검색** | **탐색** |
| ![검색](docs/images/ko-04-search.jpg) | ![탐색](docs/images/ko-05-explore.jpg) |
| **홈** | |
| ![홈](docs/images/ko-01-home.jpg) | |

## 설치

- **Microsoft Store:** [Boombox Deck](https://apps.microsoft.com/detail/9PH1PKX609W9)
- **소스에서 빌드:** [개발](#개발) 참고
- **[GitHub 릴리스](https://github.com/Seungchan0325/boombox/releases):** 버전별 변경 내역입니다. 함께 올라간 패키지는 서명되지 않은 개발자용 빌드라 직접 서명해야 설치됩니다([README.md의 Local dev signing](README.md#local-dev-signing) 참고). 일반 설치는 Store를 이용하세요.

**필요 조건:** Windows 11 (22H2, 빌드 22621 이상), x64 또는 ARM64, YouTube Music Premium(또는 YouTube Premium) 계정

## 개인정보

Boombox Deck은 YouTube Music(Google)과 LRCLIB에만 접속합니다. 개발자 서버, 광고, 분석·추적 SDK가 없습니다. 로그인 정보는 PC에만 저장되고 Windows DPAPI로 암호화됩니다. 자세한 내용은 [개인정보 처리방침](docs/store/privacy-policy.md)을 참고하세요.

> [!NOTE]
> Boombox Deck은 Google LLC 또는 YouTube와 제휴하거나 승인받지 않은 독립 앱입니다. YouTube Music은 Google LLC의 상표입니다.

## 개발

빌드, 테스트, 패키징 방법은 [영문 README의 Development](README.md#development)를 참고하세요. 구조와 사양은 [docs/00-design-spec.md](docs/00-design-spec.md)와 [docs/README.md](docs/README.md)에 있습니다.

## 라이선스

[MIT](LICENSE)
