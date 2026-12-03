# 01. YouTube Music InnerTube API 및 스트림 추출 설계 명세서

> [!NOTE]
> 본 문서는 [00-design-spec.md](./00-design-spec.md)의 핵심 아키텍처 결정 사항(순수 C# InnerTube 통신, 외부 `yt-dlp` 바이너리 미사용, 일시적 WebView2는 로그인·PO Token 갱신 전용, YouTube Premium 구독 필수, 오디오 전용, AOT-친화 스택)을 구현 수준으로 구체화한 엔지니어링 명세서입니다.

> [!WARNING]
> **리버스 엔지니어링 변경 리스크 안내**: YouTube Music의 InnerTube API, `base.js` 난독화, PO Token(BotGuard), SABR 프로토콜은 Google의 비공개 내부 규격이며 사전 예고 없이 변경됩니다. 본 문서는 **2025–2026년 기준 검증된 동작**을 기준으로 작성되었으며, 변동성이 큰 영역(클라이언트 버전, 검색 필터 Protobuf 토큰, JS 복호화, SABR 대응)은 모두 인터페이스(`IStreamResolver`, `ISignatureDecipher`, `IPoTokenProvider`) 뒤로 격리하여 핫픽스 범위를 최소화하도록 설계합니다.

---

## 0. 전체 계층 아키텍처 및 문서 경계

Boombox의 네트워크 및 미디어 해석 계층은 UI/ViewModel과 오디오 재생 엔진(`MediaPlayer`) 사이에서 InnerTube 통신, 가사 조회, 재생 기록 동기화, 오디오 스트림 URL 추출을 담당합니다.

```mermaid
flowchart TD
    UI["WinUI 3 Views / ViewModels"]
    Audio["Audio Engine (Windows.Media.Playback.MediaPlayer)"]
    Cache["SQLite & Stream Cache (LocalAppData)"]

    subgraph Core["Boombox.InnerTube (Pure C# / AOT-Friendly)"]
        Client["InnerTubeClient (HTTP/2 + Retry + RateLimit)"]
        Parsers["Defensive JsonDocument Parsers"]
        Resolver["IStreamResolver (Strategy Chain)"]
        Script["IPlayerScriptProvider + Acornima/Jint Sandbox"]
        Telemetry["PlaybackTelemetryReporter (stats/playback & watchtime)"]
        Lyrics["LyricsService (YTM + LRCLIB Fallback)"]
    end

    subgraph AuthBoundary["03-authentication.md 경계"]
        Auth["IAuthProvider (Cookies + SAPISIDHASH + Rotation)"]
        PoT["IPoTokenProvider (Ephemeral WebView2 BotGuard)"]
    end

    YTM["music.youtube.com/youtubei/v1/*"]
    GVS["googlevideo.com (Audio Stream / UMP)"]
    LRCLIB["lrclib.net/api/*"]

    UI --> Client
    UI --> Lyrics
    Audio --> Resolver
    Audio --> Telemetry

    Client --> Auth
    Client --> Parsers
    Client --> YTM

    Resolver --> Client
    Resolver --> Script
    Resolver --> PoT
    Resolver -.-> GVS

    Telemetry --> Auth
    Telemetry --> YTM

    Lyrics --> Client
    Lyrics --> LRCLIB
    Lyrics --> Cache
```

### 타 설계 문서와의 책임 경계
| 책임 영역 | 담당 문서 | 본 문서와의 인터페이스 경계 |
| :--- | :--- | :--- |
| Google 로그인, 쿠키 저장(DPAPI), `__Secure-1PSIDTS`/`__Secure-3PSIDTS` 로테이션, `SAPISIDHASH` 서명, 오프스크린 WebView2 생명주기 관리 | [03-authentication.md](./03-authentication.md) | `IAuthProvider`, `IPoTokenProvider` 인터페이스 소비 |
| `Windows.Media.Playback.MediaPlayer`, 출력 장치 선택, 갭리스, `loudnessDb` 게인 적용 | [02-native-playback.md](./02-native-playback.md) | `ResolvedAudioStream` DTO 전달 |
| SQLite 스키마, 가사 캐시, 스트림 LRU 캐시, 오프라인 트랙 저장 | 스토리지/캐시 계층 | `ILyricsCacheStore`, `IStreamCacheStore` 인터페이스 소비 |

---

## 1. InnerTube 프로토콜 구조 (`WEB_REMIX`)

### 1.1 베이스 URL 및 전송 규약

YouTube Music 웹 클라이언트는 모든 읽기/쓰기 RPC 요청을 다음 엔드포인트로 `HTTP POST` 전송합니다.

```text
POST https://music.youtube.com/youtubei/v1/{endpoint}?prettyPrint=false
```

- **전송 프로토콜**: HTTP/2 + TLS 1.3 (`SocketsHttpHandler`), 응답 압축 `Accept-Encoding: gzip, deflate, br` 필수 활성화(InnerTube JSON 응답은 수백 KB에 달하므로 압축 해제로 대역폭과 레이턴시를 크게 절감).
- **`prettyPrint=false`**: 서버가 들여쓰기 없는 minified JSON을 반환하도록 강제하여 페이로드 크기를 ~25% 절감.
- **`key` 쿼리 파라미터**: 쿠키 + `SAPISIDHASH` 기반 웹 세션 인증 시 `music.youtube.com` 도메인에서는 선택적이나, 초기 로그인/부트스트랩 시 `ytcfg.INNERTUBE_API_KEY`를 추출해 보관하고 `?key={apiKey}&prettyPrint=false`로 일관되게 전달하는 것이 공식 웹 클라이언트 동작과 일치합니다.

### 1.2 `WEB_REMIX` `context.client` JSON 스키마

모든 InnerTube POST 요청 본문은 공통 `context` 객체를 포함해야 합니다. YouTube Music 전용 데스크톱 웹 클라이언트 식별자는 `WEB_REMIX`입니다.

```json
{
  "context": {
    "client": {
      "clientName": "WEB_REMIX",
      "clientVersion": "1.20261123.01.00",
      "hl": "ko",
      "gl": "KR",
      "utcOffsetMinutes": 540,
      "osName": "Windows",
      "osVersion": "10.0",
      "platform": "DESKTOP",
      "originalUrl": "https://music.youtube.com/",
      "visitorData": "Cgt..."
    },
    "user": {
      "lockedSafetyMode": false
    },
    "request": {
      "useSsl": true,
      "internalExperimentFlags": []
    }
  }
}
```

#### 핵심 필드 설명 및 유지 전략
| JSON 경로 | 값 / 형식 | 설명 및 주의사항 |
| :--- | :--- | :--- |
| `client.clientName` | `"WEB_REMIX"` | YouTube Music 웹 클라이언트 고정 문자열 (`X-YouTube-Client-Name: 67`과 쌍을 이룸) |
| `client.clientVersion` | `"1.YYYYMMDD.01.00"` | 프론트엔드 릴리스 버전. 지나치게 오래된 버전(수 개월 이상 경과)은 `400 Bad Request` 또는 구형/축소 스키마를 유발함. 부트스트랩 시 `ytcfg.INNERTUBE_CLIENT_VERSION`을 동적 추출하여 갱신하고, 실패 시 현재 UTC 날짜 기준 `$"1.{DateTime.UtcNow.AddDays(-2):yyyyMMdd}.01.00"` 폴백 사용 |
| `client.hl` | `"ko"` / `"en"` | UI 표시 언어(응답 텍스트, 섹션 제목, 오류 메시지 언어 결정) |
| `client.gl` | `"KR"` / `"US"` 등 | ISO 3166-1 alpha-2 국가 코드(차트, 신곡, 음원 라이선스/지역 제한 결정) |
| `client.utcOffsetMinutes` | 정수 (예: `540`) | 로컬 타임존 오프셋(`(int)TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow).TotalMinutes`) |
| `client.visitorData` | 문자열 | 세션 방문자 식별자. `X-Goog-Visitor-Id` 헤더와 동일한 값 유지 |
| `client.osVersion` | `"10.0"` | Windows 11에서도 브라우저 UA/Client Hints 관례상 `"10.0"` 보고 |

### 1.3 필수 HTTP 헤더

`InnerTubeClient`는 모든 `/youtubei/v1/*` 요청에 아래 헤더를 첨부합니다. 인증 쿠키와 `Authorization` 헤더 생성은 `IAuthProvider` (`03-authentication.md`)가 담당합니다.

| HTTP 헤더 | 예시 값 | 책임 모듈 | 비고 |
| :--- | :--- | :--- | :--- |
| `Content-Type` | `application/json` | `InnerTubeClient` | UTF-8 JSON 본문 |
| `Origin` | `https://music.youtube.com` | `InnerTubeClient` | `SAPISIDHASH` 계산의 Origin과 정확히 일치해야 함 |
| `Referer` | `https://music.youtube.com/` | `InnerTubeClient` | 웹 컨텍스트 검증용 |
| `X-Origin` | `https://music.youtube.com` | `InnerTubeClient` | Google 내부 CORS/인증 Origin 검증 헤더 |
| `X-YouTube-Client-Name` | `67` | `InnerTubeClient` | `WEB_REMIX`의 숫자 클라이언트 ID (**주의**: `1`=WEB, `5`=IOS, **`67`=WEB_REMIX**) |
| `X-YouTube-Client-Version` | `1.20261123.01.00` | `InnerTubeClient` | `context.client.clientVersion`과 반드시 동일 값 |
| `X-Goog-Visitor-Id` | `Cgt...` | `InnerTubeClient` | `context.client.visitorData`와 동기화 |
| `X-Goog-AuthUser` | `0` | `IAuthProvider` | 기본 단일 계정 인덱스(`00-design-spec.md`: 브랜드 계정 전환 미지원 → `0` 고정) |
| `X-YouTube-Bootstrap-Logged-In` | `true` | `IAuthProvider` | 로그인 세션 명시 |
| `Authorization` | `SAPISIDHASH {ts}_{sha1} SAPISID1PHASH ... SAPISID3PHASH ...` | `IAuthProvider` | `SAPISID`, `__Secure-1PAPISID`, `__Secure-3PAPISID` 기반 서명 (`03-authentication.md` 상세) |
| `Cookie` | `SID=...; SAPISID=...; __Secure-1PSID=...; __Secure-1PSIDTS=...; ...` | `IAuthProvider` | 로그인 세션 쿠키. `Set-Cookie` 응답 수신 시 로테이션 반영 |
| `Accept-Language` | `ko-KR,ko;q=0.9,en-US;q=0.8,en;q=0.7` | `InnerTubeClient` | `hl` 설정과 일치 |
| `User-Agent` | Chromium/Edge Windows 11 UA | `InnerTubeClient` | WebView2 로그인/PO Token 발급 시 사용한 UA와 동일 버전 유지(핑거프린트 불일치 방지) |

### 1.4 `X-Goog-Visitor-Id` (`visitorData`) 획득 및 수명 관리

`X-Goog-Visitor-Id`가 누락되거나 비정상이면 일부 엔드포인트가 빈 섹션을 반환하거나 봇 의심 플래그가 활성화됩니다.

1. **1순위 (로그인/부트스트랩 직후)**: 일시적 WebView2가 `https://music.youtube.com/`를 로드할 때 `window.ytcfg.get('VISITOR_DATA')`와 `INNERTUBE_CLIENT_VERSION`, `INNERTUBE_API_KEY`, `DATASYNC_ID`를 함께 추출해 영구 세션 메타데이터로 저장.
2. **2순위 (경량 HTTP 부트스트랩)**: 저장된 `visitorData`가 없거나 만료 시 `GET https://music.youtube.com/sw.js_data` 요청 → 응답 앞의 XSSI 방지 접두사 `)]}'\n` 제거 후 JSON 배열 인덱스에서 `visitorData` 문자열 추출.
3. **자동 갱신 규칙**: `/browse` 등 일반 응답의 `responseContext.visitorData`가 내려오면 세션 내 최신 값으로 갱신하되, **현재 캐시된 PO Token이 특정 `visitorData`에 바인딩된 경우에는 세션 도중 임의로 덮어쓰지 않고** 토큰 갱신 주기와 동기화합니다. (로그인 계정의 PO Token은 주로 `dataSyncId`에 바인딩됩니다.)

### 1.5 `hl` / `gl` 로케일 처리

`00-design-spec.md`의 현지화 정책(Windows 표시 언어 자동 추종 + 앱 설정 내 한국어/영어 수동 전환)을 InnerTube 요청에 다음과 같이 매핑합니다.

- **`hl` (언어)**:
  - 앱 설정이 `System`이면 `CultureInfo.CurrentUICulture.TwoLetterISOLanguageName`이 `"ko"`일 때 `"ko"`, 그 외는 `"en"` (향후 언어 확장 가능).
  - 수동 설정 시 `"ko"` 또는 `"en"` 고정.
  - `Accept-Language` 헤더도 함께 갱신(`ko-KR,ko;q=0.9` vs `en-US,en;q=0.9`).
- **`gl` (지역)**:
  - 기본값은 `RegionInfo.CurrentRegion.TwoLetterISORegionName` (예: `"KR"`, `"US"`).
  - 단, YouTube Music은 로그인 계정의 결제/거주 지역을 우선 적용하는 영역(차트 기본값, 음원 라이선스)이 있으므로, 탐색 차트 국가 필터는 UI에서 별도 국가 코드 변경(`FEmusic_charts` `formData`)을 지원합니다.
- **언어 전환 시 캐시 무효화**: 사용자가 앱 내 언어를 전환하면 메모리 내 홈/탐색/아티스트 메타데이터 캐시 및 진행 중 continuation 토큰을 즉시 폐기해야 합니다(이전 언어의 `ctoken`을 새 `hl`로 요청하면 서버가 혼합 언어 또는 오류를 반환할 수 있음).

### 1.6 Continuation 페이징 패턴

YouTube Music InnerTube 응답에는 **두 가지 Continuation 구조**가 혼재합니다. 파서는 양쪽 모두를 방어적으로 추출해야 합니다.

#### 패턴 A: `continuations[].nextContinuationData` (홈, 탐색, 검색, 기존 Shelf)
```json
{
  "continuations": [
    {
      "nextContinuationData": {
        "continuation": "4qmFsgJCE...",
        "clickTrackingParams": "CAIQ..."
      }
    }
  ]
}
```
- **다음 페이지 요청**:
  - `POST https://music.youtube.com/youtubei/v1/{sameEndpoint}?ctoken={urlEncodedToken}&continuation={urlEncodedToken}&type=next&prettyPrint=false`
  - 요청 본문에는 기본 `context`만 포함 (`browseId` / `query`는 생략).
- **응답 위치**: `continuationContents.sectionListContinuation`, `continuationContents.musicShelfContinuation`, `continuationContents.musicPlaylistShelfContinuation`, `continuationContents.gridContinuation`, `continuationContents.playlistPanelContinuation` 등.

#### 패턴 B: `continuationItemRenderer` (재생목록, 보관함 그리드, 신규 피드)
```json
{
  "continuationItemRenderer": {
    "trigger": "CONTINUATION_TRIGGER_ON_ITEM_SHOWN",
    "continuationEndpoint": {
      "clickTrackingParams": "...",
      "continuationCommand": {
        "token": "4qmFsgK...",
        "request": "CONTINUATION_REQUEST_TYPE_BROWSE"
      }
    }
  }
}
```
- **다음 페이지 요청**:
  - `POST https://music.youtube.com/youtubei/v1/{endpoint}?prettyPrint=false`
  - 요청 본문: `{ "context": { ... }, "continuation": "4qmFsgK..." }`
- **응답 위치**: `onResponseReceivedActions[0].appendContinuationItemsAction.continuationItems[]` (마지막 원소에 다음 `continuationItemRenderer`가 다시 포함됨).

#### 페이징 안전장치
- **무한 루프 방지**: `HashSet<string> seenTokens`로 동일 continuation 토큰 재수신 시 즉시 중단.
- **최대 페이지 가드**: 자동 전체 로드 작업(예: 오프라인 재생목록 동기화)에서도 페이지 상한(예: 100페이지 ≈ 5,000~10,000곡) 및 `CancellationToken` 지원.

---

## 2. Boombox v1 기능별 엔드포인트 매핑 및 파싱 전략

### 전체 엔드포인트 요약 매트릭스

| 분류 | 기능 | 엔드포인트 (`/youtubei/v1/...`) | 핵심 요청 파라미터 | 비고 |
| :--- | :--- | :--- | :--- | :--- |
| **읽기** | 홈 피드 | `browse` | `browseId: "FEmusic_home"`, 선택 `params` | 기분 칩 필터 지원 |
| **읽기** | 탐색 메인 | `browse` | `browseId: "FEmusic_explore"` | 신곡·차트·장르 진입점 |
| **읽기** | 차트 | `browse` | `browseId: "FEmusic_charts"`, 선택 `formData` | 국가별 차트 전환 |
| **읽기** | 분위기 및 장르 | `browse` | `browseId: "FEmusic_moods_and_genres"` | 하위: `FEmusic_moods_and_genres_category` + `params` |
| **읽기** | 새 앨범 및 싱글 | `browse` | `browseId: "FEmusic_new_releases"` | 캐러셀/그리드 |
| **읽기** | 통합/필터 검색 | `search` | `query`, 선택 `params` | Base64 Protobuf 필터 |
| **읽기** | 검색 자동완성 | `music/get_search_suggestions` | `input` | 300ms 디바운스 |
| **읽기** | 보관함 - 재생목록 | `browse` | `browseId: "FEmusic_liked_playlists"` | 사용자+저장 재생목록 |
| **읽기** | 보관함 - 좋아요 표시한 음악 | `browse` | **`browseId: "VLLM"`** (권장) | `FEmusic_liked_videos` 절단 주의 |
| **읽기** | 보관함 - 아티스트 | `browse` | `FEmusic_library_corpus_track_artists` / `FEmusic_library_corpus_artists` | 곡 기준 vs 구독 기준 |
| **읽기** | 보관함 - 앨범 | `browse` | `browseId: "FEmusic_liked_albums"` | 저장한 앨범 목록 |
| **읽기** | 최근 재생 기록 | `browse` | `browseId: "FEmusic_history"` | 재생 동기화 검증/표시 |
| **읽기** | 앨범 상세 | `browse` | `browseId: "MPREb_..."` | `audioPlaylistId` 추출 |
| **읽기** | 아티스트 상세 | `browse` | `browseId: "UC..."` | 구독 여부, 인기곡, 앨범 |
| **읽기** | 재생목록 상세 | `browse` | `browseId: "VL" + playlistId` | `setVideoId` 필수 추출 |
| **읽기** | 대기열 / 라디오 / 관련 탭 | `next` | `videoId`, `playlistId`, `isAudioOnly: true` | 가사 탭 `browseId` 포함 |
| **읽기** | 대기열 트랙 메타 조회 | `music/get_queue` | `videoIds[]` 또는 `playlistId` | 대기열 경량 로드 |
| **읽기** | 가사 본문 조회 | `browse` | `browseId: "MPLYt_..."` | + LRCLIB 폴백 |
| **읽기** | 오디오 스트림 메타 | `player` | `videoId`, `playbackContext`, `poToken` | `IStreamResolver` 격리 |
| **쓰기** | 좋아요 / 취소 / 싫어요 | `like/like`, `like/removelike`, `like/dislike` | `target: { videoId }` | 앨범/플리 저장은 `playlistId` |
| **쓰기** | 아티스트 구독 / 해제 | `subscription/subscribe`, `subscription/unsubscribe` | `channelIds: ["UC..."]` | 헤더 `params` 선택 포함 |
| **쓰기** | 재생목록 생성 | `playlist/create` | `title`, `description`, `privacyStatus`, `videoIds` | 반환값 `playlistId` |
| **쓰기** | 재생목록 편집/추가/제거/순서 | `browse/edit_playlist` | `playlistId` (`VL` 제외), `actions[]` | `ACTION_*` 배열 |
| **쓰기** | 재생목록 삭제 | `playlist/delete` | `playlistId` (`VL` 제외) | 소유 재생목록만 가능 |
| **쓰기** | 재생 기록 동기화 | `playbackTracking` URL (`GET`) | `cpn`, `st`, `et`, `cmt`, `len`, `rt`, `state` | `api/stats/playback`, `api/stats/watchtime` |

---

### 2.1 읽기(Read) 엔드포인트 상세 및 파싱 전략

#### 공통 Renderer 파싱 원칙
InnerTube UI JSON은 화면 구성 요소 단위의 Renderer로 내려옵니다. Boombox 파서는 다음 4대 핵심 Renderer를 공통 유틸리티로 파싱합니다.

1. **`musicResponsiveListItemRenderer`** (트랙 행, 검색 결과 행, 보관함 목록 행):
   - 썸네일: `thumbnail.musicThumbnailRenderer.thumbnail.thumbnails[]`
   - 텍스트 컬럼: `flexColumns[i].musicResponsiveListItemFlexColumnRenderer.text.runs[]`
     - `flexColumns[0]`: 제목 + `navigationEndpoint.watchEndpoint.videoId` (또는 `browseEndpoint.browseId`)
     - `flexColumns[1]`: 아티스트 · 앨범 · 재생시간 등(구분자 `" • "` 포함). 각 `run`의 `navigationEndpoint.browseEndpoint.browseEndpointContextSupportedConfigs.browseEndpointContextMusicConfig.pageType`로 아티스트(`MUSIC_PAGE_TYPE_ARTIST`)와 앨범(`MUSIC_PAGE_TYPE_ALBUM`)을 문자열 위치가 아닌 **타입 기반으로 정확히 식별**해야 합니다(언어/레이아웃 변화에 강함).
   - 재생시간: `fixedColumns[0].musicResponsiveListItemFixedColumnRenderer.text.runs[0].text` (예: `"3:42"`).
   - `videoId` 폴백 경로: `playlistItemData.videoId` → `overlay.musicItemThumbnailOverlayRenderer.content.musicPlayButtonRenderer.playNavigationEndpoint.watchEndpoint.videoId` → `flexColumns[0]...watchEndpoint.videoId`.
   - **`setVideoId`** (재생목록 항목 고유 ID): `playlistItemData.playlistSetVideoId` (없으면 `menu.menuRenderer.items[]` 내 제거 액션의 `setVideoId` 참조).
   - 좋아요 상태: `menu.menuRenderer.items[]` 내 `toggleMenuServiceItemRenderer` 또는 `overlay`의 `likeStatus` (`LIKE` / `DISLIKE` / `INDIFFERENT`).

2. **`musicTwoRowItemRenderer`** (홈/탐색 카드, 앨범·재생목록·아티스트 그리드):
   - 제목: `title.runs[0].text`
   - 부제목: `subtitle.runs[]`
   - 대상 식별: `navigationEndpoint.browseEndpoint.browseId` + `pageType` (`MUSIC_PAGE_TYPE_ALBUM`, `MUSIC_PAGE_TYPE_PLAYLIST`, `MUSIC_PAGE_TYPE_ARTIST`) 또는 `navigationEndpoint.watchEndpoint` (곡/라디오).
   - 썸네일: `thumbnailRenderer.musicThumbnailRenderer.thumbnail.thumbnails[]`

3. **`musicCarouselShelfRenderer`** (수평 스크롤 섹션):
   - 섹션 제목: `header.musicCarouselShelfBasicHeaderRenderer.title.runs[0].text`
   - "더보기" 엔드포인트: `header...moreContentButton.buttonRenderer.navigationEndpoint.browseEndpoint`
   - 항목: `contents[]` (각 원소가 `musicTwoRowItemRenderer` 또는 `musicResponsiveListItemRenderer`)

4. **썸네일 URL 정규화**:
   - `lh3.googleusercontent.com` URL 끝의 크기 접미사(`=w60-h60-l90-rj`, `=w120-h120-l90-rj` 등)를 목적에 맞게 치환하여 불필요한 고해상도 메모리 낭비를 막습니다.
   - 리스트 행: `=w120-h120-l90-rj`, 카드/플레이어 바: `=w256-h256-l90-rj`, 전체 화면 가사/SMTC/앨범 헤더: `=w544-h544-l90-rj`.

---

#### ① 홈 (`FEmusic_home`)
- **요청**: `POST /youtubei/v1/browse`
  ```json
  { "context": { ... }, "browseId": "FEmusic_home" }
  ```
- **파싱 경로**: `contents.singleColumnBrowseResultsRenderer.tabs[0].tabRenderer.content.sectionListRenderer`
  - **상단 기분/활동 칩**: `header.chipCloudRenderer.chips[].chipCloudChipRenderer` (예: 에너지 충전, 휴식, 운동, 집중). 클릭 시 `navigationEndpoint.browseEndpoint.params`를 포함해 `browseId: "FEmusic_home"`을 재호출합니다.
  - **섹션 목록**: `contents[]` 내 `musicCarouselShelfRenderer` (빠른 선곡, 다시 듣기, 맞춤 믹스, 추천 앨범 등).
  - **페이징**: `sectionListRenderer.continuations[0].nextContinuationData.continuation`으로 스크롤 시 추가 섹션 로드.

#### ② 탐색 (`FEmusic_explore` 및 하위 페이지)
- **탐색 메인**: `browseId: "FEmusic_explore"` → 상단 네비게이션 버튼(`musicNavigationButtonRenderer`)과 신곡/차트/분위기 미리보기 캐러셀 반환.
- **차트**: `browseId: "FEmusic_charts"`
  - 국가 변경 시 응답 내 국가 선택 드롭다운의 `countryCode`를 담아 재요청:
    ```json
    {
      "context": { ... },
      "browseId": "FEmusic_charts",
      "formData": { "selectedValues": ["KR"] }
    }
    ```
- **분위기 및 장르**: `browseId: "FEmusic_moods_and_genres"` → 각 타일의 `clickCommand.browseEndpoint`에서 `browseId: "FEmusic_moods_and_genres_category"`와 장르별 `params`를 추출해 세부 장르 페이지 조회.
- **새 앨범 및 싱글**: `browseId: "FEmusic_new_releases"` → `gridRenderer.items[]` 또는 `musicCarouselShelfRenderer`.

#### ③ 검색 (`/search` 및 `/music/get_search_suggestions`)
- **자동완성**: `POST /youtubei/v1/music/get_search_suggestions`
  ```json
  { "context": { ... }, "input": "뉴진스" }
  ```
  - **파싱**: `contents[].searchSuggestionsSectionRenderer.contents[]`
    - `searchSuggestionRenderer`: 텍스트 제안 (`navigationEndpoint.searchEndpoint.query`)
    - `historySuggestionRenderer`: 사용자의 최근 검색 기록 (검색어 삭제용 `serviceEndpoint.feedbackEndpoint.feedbackToken` 포함)
    - `musicResponsiveListItemRenderer`: 아티스트/앨범/곡 직접 바로가기 제안
  - **클라이언트 구현 규칙**: 입력창에 `250~300ms` 디바운스 적용 및 이전 요청 `CancellationTokenSource.Cancel()` 처리.

- **검색 실행**: `POST /youtubei/v1/search`
  ```json
  {
    "context": { ... },
    "query": "Daft Punk",
    "params": "EgWKAQIIAWoMEAMQBBAJEAoQBRAV"
  }
  ```
  - **필터별 `params` 토큰 (2025–2026 `ytmusicapi` 검증 기준)**:
    > [!NOTE]
    > 아래 Base64 Protobuf 토큰은 YouTube 내부 스키마에 종속됩니다. Boombox는 **통합 검색(`params` 미지정) 응답의 상단 필터 칩(`chipCloudRenderer`)에서 서버가 직접 내려주는 `searchEndpoint.params`를 동적으로 우선 사용**하고, 아래 상수 테이블은 직접 탭 진입 시 폴백으로만 사용합니다.

    | 필터 | `params` (Base64 Protobuf, 오타 교정 허용) | 비고 |
    | :--- | :--- | :--- |
    | 전체 (통합) | *(생략)* | 상위 결과 카드(`musicCardShelfRenderer`) + 카테고리별 Shelf |
    | 노래 (`songs`) | `EgWKAQIIAWoMEAMQBBAJEAoQBRAV` (또는 `EgWKAQIIAWoKEAkQBRAKEAMQBA==`) | 곡 전용 리스트 |
    | 동영상 (`videos`) | `EgWKAQIQAWoMEAMQBBAJEAoQBRAV` | 오디오 전용 앱이나 MV 음원 접근용 |
    | 앨범 (`albums`) | `EgWKAQIYAWoMEAMQBBAJEAoQBRAV` | 정규/EP/싱글 |
    | 아티스트 (`artists`) | `EgWKAQIgAWoMEAMQBBAJEAoQBRAV` | 채널/아티스트 |
    | 커뮤니티 재생목록 | `EgeKAQQoAEABagwQAxAEEAkQChAFEBU%3D` (비인코딩: `EgeKAQQoAEABagwQAxAEEAkQChAFEBU=`) | 사용자 생성 플리 |
    | 추천 재생목록 | `EgeKAQQoADgBagwQAxAEEAkQChAFEBU%3D` (비인코딩: `EgeKAQQoADgBagwQAxAEEAkQChAFEBU=`) | YTM 공식 큐레이션 플리 |

  - **파싱 경로**: `contents.tabbedSearchResultsRenderer.tabs[0].tabRenderer.content.sectionListRenderer.contents[]`
    - `musicCardShelfRenderer`: 최상단 대표 결과 ("상위 결과")
    - `musicShelfRenderer`: 카테고리별 결과 목록 + `continuations`
    - `itemSectionRenderer.contents[0].didYouMeanRenderer` / `showingResultsForRenderer`: 오타 교정 안내

#### ④ 보관함 (Library)
> [!IMPORTANT]
> **`FEmusic_liked_videos` 절단 함정 주의**:
> YouTube Music InnerTube에서 `browseId: "FEmusic_liked_videos"`를 호출하면 보관함 요약용 샘플 **약 13곡만 반환되고 continuation 토큰이 내려오지 않는** 특이 동작이 보고되어 있습니다. 따라서 Boombox의 "좋아요 표시한 음악" 전체 목록 및 오프라인 동기화에는 반드시 **`browseId: "VLLM"`** (`VL` + `LM` Liked Music 재생목록 ID)을 사용해야 전체 페이징이 정상 동작합니다.

| 보관함 탭 | `browseId` | 파싱 컨테이너 | 주의사항 |
| :--- | :--- | :--- | :--- |
| 재생목록 | `FEmusic_liked_playlists` | `gridRenderer.items[]` (`musicTwoRowItemRenderer`) | 첫 카드가 "새 재생목록" 또는 "좋아요 표시한 음악(`VLLM`)"일 수 있으므로 `navigationEndpoint` 유무 필터링 |
| 좋아요 표시한 음악 (전체) | **`VLLM`** | `twoColumnBrowseResultsRenderer` → `musicPlaylistShelfRenderer.contents[]` | `continuationItemRenderer`로 100곡 단위 전체 페이징 지원 |
| 좋아요 표시한 음악 (요약/레거시) | `FEmusic_liked_videos` | `musicShelfRenderer` | ~13곡 제한 및 continuation 누락 이슈 → 전체 조회용 사용 금지 |
| 보관함 아티스트 (저장한 곡 기준) | `FEmusic_library_corpus_track_artists` | `musicShelfRenderer.contents[]` | 내 보관함 트랙에 포함된 아티스트 목록 (`MUSIC_PAGE_TYPE_LIBRARY_ARTIST`) |
| 구독 중인 아티스트 | `FEmusic_library_corpus_artists` | `musicShelfRenderer.contents[]` | 사용자가 명시적으로 구독한 아티스트 목록 (UI에 탭/필터로 구분 제공 권장) |
| 저장한 앨범 | `FEmusic_liked_albums` | `gridRenderer.items[]` | `browseId` (`MPREb_...`) 추출 |
| 재생 기록 (최근 감상) | `FEmusic_history` | `sectionListRenderer.contents[]` (날짜별 `musicShelfRenderer`) | 오늘/어제/이번 주 그룹화, 기록 동기화 확인용 |

#### ⑤ 앨범 / 아티스트 / 재생목록 상세
- **앨범 상세**: `POST /youtubei/v1/browse` (`browseId: "MPREb_..."`)
  - `contents.twoColumnBrowseResultsRenderer` (2024–2026 표준 데스크톱 레이아웃; 구형 폴백으로 `singleColumnBrowseResultsRenderer`도 방어적으로 확인):
    - 좌측 헤더: `tabs[0].tabRenderer.content.sectionListRenderer.contents[0].musicResponsiveHeaderRenderer` (제목, 아티스트, 발매연도, 트랙 수, 총 길이, 커버, 보관함 저장 토글 `toggleButtonRenderer`, 전체 재생 버튼의 `audioPlaylistId` 예: `OLAK5uy_...`).
    - 우측 트랙 리스트: `secondaryContents.sectionListRenderer.contents[0].musicShelfRenderer.contents[]`.
- **아티스트 상세**: `POST /youtubei/v1/browse` (`browseId: "UC..."`)
  - 헤더: `header.musicImmersiveHeaderRenderer` (또는 `musicVisualHeaderRenderer`) — 아티스트명, 설명, 배너 썸네일, `subscriptionButton.subscribeButtonRenderer` (`subscribed` 불리언, `subscriberCountText`, `channelId`, `subscribeEndpoint.params`).
  - 본문: `sectionListRenderer.contents[]` — 인기곡(`musicShelfRenderer`), 앨범/싱글/동영상/라이브/팬이 좋아하는 다른 아티스트(`musicCarouselShelfRenderer`).
- **재생목록 상세**: `POST /youtubei/v1/browse` (`browseId: "VL" + playlistId`, 예: `VLPLxxxx...` 또는 `VLLM`)
  - 헤더: `musicResponsiveHeaderRenderer` (또는 `musicEditablePlaylistDetailHeaderRenderer.header.musicResponsiveHeaderRenderer` — 내 소유 재생목록인 경우 편집 가능 플래그 판별!).
  - 트랙 목록: `secondaryContents.sectionListRenderer.contents[0].musicPlaylistShelfRenderer.contents[]`.
  - **필수 추출 필드**: 각 트랙의 `videoId`와 함께 **`setVideoId`** (`playlistItemData.playlistSetVideoId`)를 반드시 모델에 보관해야 트랙 삭제(`ACTION_REMOVE_VIDEO`) 및 드래그 순서 변경(`ACTION_MOVE_VIDEO_BEFORE`)이 가능합니다.

#### ⑥ 대기열 · 라디오 (`/next`, `/music/get_queue`)
- **`POST /youtubei/v1/next`**: 현재 재생 곡의 대기열(Up Next), 라디오 자동 생성, 가사/관련 탭 메타데이터를 한 번에 조회합니다.
  ```json
  {
    "context": { ... },
    "videoId": "dQw4w9WgXcQ",
    "playlistId": "RDAMVMdQw4w9WgXcQ",
    "enablePersistentPlaylistPanel": true,
    "isAudioOnly": true,
    "tunerSettingValue": "AUTOMIX_SETTING_NORMAL"
  }
  ```
  - **라디오 `playlistId` 규칙**:
    - 단일 곡 기반 라디오 시작: `"RDAMVM" + videoId`
    - 재생목록 기반 라디오 시작: `"RDAMPL" + playlistId`
    - 아티스트 셔플/라디오: 아티스트 헤더의 `playButton` / `startRadioButton`에서 내려주는 `watchEndpoint.playlistId` (`RDEM...` 등) 및 `params` (`wAEB` 등)를 그대로 전달.
  - **파싱 경로**: `contents.singleColumnMusicWatchNextResultsRenderer.tabbedRenderer.watchNextTabbedResultsRenderer.tabs[]`
    - `tabs[0]` ("다음 트랙"): `tabRenderer.content.musicQueueRenderer.content.playlistPanelRenderer`
      - `contents[]` 내 `playlistPanelVideoRenderer` (트랙 메타 + `selected` 여부 + `playlistSetVideoId`)
      - 마지막 항목의 `automixPreviewVideoRenderer`: "자동재생" 켜짐 시 이어서 불러올 라디오의 `playlistId`와 `params` 포함 (`next` 재호출로 무한 라디오 확장).
      - `continuations[]`: 긴 대기열 페이징.
    - `tabs[1]` ("가사"): `tabRenderer.endpoint.browseEndpoint.browseId` (`MPLYt_...`, 가사 미지원 곡은 `unselectable: true` 또는 `endpoint` 없음).
    - `tabs[2]` ("관련 항목"): `tabRenderer.endpoint.browseEndpoint.browseId` (`MPTRt_...`).

- **`POST /youtubei/v1/music/get_queue`**: 여러 `videoIds` 또는 `playlistId`의 트랙 메타데이터만 경량으로 가져올 때 사용(예: 로컬 대기열 복원, 앨범/곡을 "다음에 재생"으로 삽입).
  ```json
  {
    "context": { ... },
    "videoIds": ["VIDEO_ID_1", "VIDEO_ID_2"]
  }
  ```
  - **파싱 경로**: `queueDatas[].content.playlistPanelVideoRenderer`.

---

### 2.2 쓰기(Write) 엔드포인트 상세

#### ① 좋아요 / 좋아요 취소 / 싫어요
- **엔드포인트**:
  - 좋아요: `POST /youtubei/v1/like/like`
  - 좋아요/싫어요 해제(중립): `POST /youtubei/v1/like/removelike`
  - 싫어요: `POST /youtubei/v1/like/dislike`
- **요청 페이로드 (트랙)**:
  ```json
  {
    "context": { ... },
    "target": {
      "videoId": "dQw4w9WgXcQ"
    }
  }
  ```
- **앨범/재생목록 보관함 저장**: `target`을 `{ "playlistId": "OLAK5uy_..." }`로 전달(`like/like` = 저장, `like/removelike` = 보관함에서 삭제). 단, 일부 최신 앨범/재생목록 헤더의 토글 버튼이 `feedbackEndpoint.feedbackToken`을 내려주는 경우 `POST /youtubei/v1/feedback` (`{ "context": ..., "feedbackTokens": ["..."] }`)로 처리하는 것이 가장 안전합니다.
- **UX 패턴**: ViewModel에서 즉시 낙관적(Optimistic) UI 토글 → HTTP 실패 시 이전 상태로 롤백 및 인앱 InfoBar 오류 알림.

#### ② 아티스트 구독 / 구독 취소
- **엔드포인트**:
  - 구독: `POST /youtubei/v1/subscription/subscribe`
  - 구독 취소: `POST /youtubei/v1/subscription/unsubscribe`
- **요청 페이로드**:
  ```json
  {
    "context": { ... },
    "channelIds": ["UC_x5XG1OV2P6uZZ5FSM9Ttw"]
  }
  ```
  *(아티스트 상세 헤더의 `subscribeEndpoint.params`가 존재하면 루트에 `"params": "..."`를 함께 전달)*

#### ③ 재생목록 CRUD 및 순서 변경
> [!CAUTION]
> **`playlistId` 접두사 주의**: `/browse` 조회 시에는 `"VL" + playlistId` (`VLPLxxxx...`)를 사용하지만, `/browse/edit_playlist`와 `/playlist/delete` 호출 시에는 **`VL` 접두사를 반드시 제거한 순수 `playlistId` (`PLxxxx...`)**를 전달해야 합니다.

- **생성 (`POST /youtubei/v1/playlist/create`)**:
  ```json
  {
    "context": { ... },
    "title": "새벽 코딩 플레이리스트",
    "description": "Boombox에서 생성됨",
    "privacyStatus": "PRIVATE",
    "videoIds": ["VIDEO_ID_1"]
  }
  ```
  - `privacyStatus`: `"PRIVATE"` | `"PUBLIC"` | `"UNLISTED"`
  - 응답: `{ "playlistId": "PLxxxxxxxx..." }`

- **편집 / 트랙 추가·제거 / 순서 변경 (`POST /youtubei/v1/browse/edit_playlist`)**:
  `actions` 배열에 하나 이상의 명령을 배치(Batch)로 전달할 수 있습니다.
  ```json
  {
    "context": { ... },
    "playlistId": "PLxxxxxxxx...",
    "actions": [
      {
        "action": "ACTION_SET_PLAYLIST_NAME",
        "playlistName": "수정된 제목"
      },
      {
        "action": "ACTION_SET_PLAYLIST_DESCRIPTION",
        "playlistDescription": "수정된 설명"
      },
      {
        "action": "ACTION_SET_PLAYLIST_PRIVACY",
        "playlistPrivacy": "UNLISTED"
      },
      {
        "action": "ACTION_ADD_VIDEO",
        "addedVideoId": "VIDEO_ID_1",
        "dedupeOption": "DEDUPE_OPTION_CHECK"
      },
      {
        "action": "ACTION_REMOVE_VIDEO",
        "removedVideoId": "VIDEO_ID_2",
        "setVideoId": "SET_VIDEO_ID_OF_INSTANCE"
      },
      {
        "action": "ACTION_MOVE_VIDEO_BEFORE",
        "setVideoId": "MOVED_ITEM_SET_VIDEO_ID",
        "movedSetVideoIdSuccessor": "TARGET_NEXT_ITEM_SET_VIDEO_ID"
      }
    ]
  }
  ```
  - `dedupeOption`: `"DEDUPE_OPTION_CHECK"` (중복 시 응답 상태 `STATUS_FAILED` 반환, 사용자 확인 후 `"DEDUPE_OPTION_SKIP"`으로 강제 추가 가능).
  - **`ACTION_MOVE_VIDEO_BEFORE` 맨 끝 이동 처리**: 트랙을 재생목록의 마지막 위치로 이동할 때는 `movedSetVideoIdSuccessor` 필드를 생략(`null` 미직렬화)합니다.
  - 응답 검증: 루트 `status` 필드가 `"STATUS_SUCCEEDED"`인지 확인하고, 추가 시 응답 `playlistEditResults[].playlistEditVideoAddedResultData.setVideoId`를 즉시 로컬 모델에 반영해 재조회 없이 연속 편집/정렬이 가능하게 합니다.

- **삭제 (`POST /youtubei/v1/playlist/delete`)**:
  ```json
  {
    "context": { ... },
    "playlistId": "PLxxxxxxxx..."
  }
  ```

#### ④ 재생 기록 동기화 (`stats/playback` & `stats/watchtime`)

YouTube Music의 "다시 듣기", "Recap", 타 기기 재생 기록(`FEmusic_history`)에 Boombox 청취 이력이 정확히 반영되려면 공식 웹 플레이어와 동일한 텔레메트리 비콘을 전송해야 합니다.

1. **베이스 URL 확보**:
   - URL을 하드코딩하지 않고 `/youtubei/v1/player` 응답의 `playbackTracking`에서 서버가 발급한 URL을 그대로 사용합니다.
     - `playbackTracking.videostatsPlaybackUrl.baseUrl` (보통 `https://s.youtube.com/api/stats/playback?...` 또는 `https://music.youtube.com/api/stats/playback?...` — `music.youtube.com` 호스트로 치환하거나 쿠키 도메인 `.youtube.com`이 공유되므로 `IAuthProvider` 쿠키를 동일하게 첨부)
     - `playbackTracking.videostatsWatchtimeUrl.baseUrl` (보통 `https://s.youtube.com/api/stats/watchtime?...` 또는 `https://music.youtube.com/api/stats/watchtime?...`)
   - 이 `baseUrl`에는 이미 서버가 서명/발급한 `docid`, `ns`, `ei`, `of`, `plid`, `vm`, `cl`, `fexp` 등이 쿼리 스트링에 포함되어 있습니다. Boombox는 여기에 아래 클라이언트 상태 파라미터만 추가하여 **`HTTP GET`** 요청을 보냅니다(응답은 보통 `204 No Content`).

2. **`cpn` (Client Playback Nonce) 생성**:
   - 트랙 재생 세션이 시작될 때마다 16자리 난수 문자열을 생성합니다.
   - 허용 문자셋: `ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_` (64문자, `RandomNumberGenerator.GetItems` 사용).
   - 같은 트랙을 처음부터 다시 반복 재생하면 새 `cpn`을 발급합니다.

3. **추가 쿼리 파라미터 명세**:
   | 파라미터 | 적용 엔드포인트 | 값 / 형식 | 설명 |
   | :--- | :--- | :--- | :--- |
   | `cpn` | playback, watchtime | 16자 난수 | 재생 세션 식별자 |
   | `ver` | playback, watchtime | `2` | 텔레메트리 스키마 버전 |
   | `c` | playback, watchtime | `WEB_REMIX` | YouTube Music 클라이언트 식별 |
   | `cver` | playback, watchtime | `1.20261123.01.00` | `context.client.clientVersion`과 동일 |
   | `el` | playback, watchtime | `detailpage` | 플레이어 컨텍스트 |
   | `hl` / `gl` | playback, watchtime | `ko` / `KR` | 현재 로케일 |
   | `len` | playback, watchtime | `214.521` | 트랙 전체 길이(초, 소수점 3자리, `InvariantCulture`) |
   | `rt` | playback, watchtime | `10.042` | 세션 시작 이후 경과된 벽시계 시간(초) |
   | `cmt` | playback, watchtime | `10.015` | 현재 오디오 재생 헤드 위치(초) |
   | `afmt` | playback, watchtime | `774` 또는 `141` | 실제 재생 중인 오디오 `itag` |
   | `muted` | playback, watchtime | `0` 또는 `1` | 음소거 여부 |
   | `volume` | playback, watchtime | `0`~`100` | 앱 볼륨 백분율 |
   | `st` | **watchtime 전용** | `0.000` (복수 구간 시 `0,45.2`) | 보고하는 연속 청취 구간의 시작 초 |
   | `et` | **watchtime 전용** | `10.015` (복수 구간 시 `12.5,55.2`) | 보고하는 연속 청취 구간의 종료 초 |
   | `state` | **watchtime 전용** | `playing` \| `paused` | 현재 재생기 상태 |
   | `final` | **watchtime 전용** | `1` (종료 시에만 포함) | 곡 종료/스킵/정지 시 최종 보고 플래그 |

4. **호출 타이밍 상태 머신**:
   ```mermaid
   sequenceDiagram
       participant Player as MediaPlayer
       participant Reporter as PlaybackTelemetryReporter
       participant YT as YouTube Stats API

       Player->>Reporter: TrackStarted (baseUrls, duration, itag)
       Note over Reporter: 새 cpn(16자) 생성, segmentStart=0
       Reporter->>YT: GET videostatsPlaybackUrl (cpn, ver=2, c=WEB_REMIX, rt=0, cmt=0)
       YT-->>Reporter: 204 No Content

       loop 초기 워치타임 (10초, 20초, 30초)
           Reporter->>YT: GET videostatsWatchtimeUrl (st, et, cmt, rt, state=playing)
           Note over Reporter: segmentStart = et
       end

       loop 이후 주기적 하트비트 (매 40초)
           Reporter->>YT: GET videostatsWatchtimeUrl (st, et, cmt, rt, state=playing)
           Note over Reporter: segmentStart = et
       end

       Player->>Reporter: Seeked (oldPos -> newPos)
       Reporter->>YT: GET videostatsWatchtimeUrl (st=segmentStart, et=oldPos, cmt=newPos, state=playing)
       Note over Reporter: segmentStart = newPos

       Player->>Reporter: Paused (pos)
       Reporter->>YT: GET videostatsWatchtimeUrl (st=segmentStart, et=pos, cmt=pos, state=paused)

       Player->>Reporter: TrackEnded or Skipped (pos)
       Reporter->>YT: GET videostatsWatchtimeUrl (st=segmentStart, et=pos, cmt=pos, state=paused, final=1)
   ```

5. **구현 시 주의사항**:
   - **`stats/playback` 선행 필수**: 첫 오디오 프레임 재생 시점에 `videostatsPlaybackUrl`을 먼저 1회 호출하지 않으면 이후 `watchtime` 핑이 YouTube Music 재생 기록에 누락되는 경우가 있습니다.
   - **최소 보고 임계치**: 사용자가 1초 미만으로 빠르게 트랙을 넘길 때는 `playback`과 `watchtime` 전송을 디바운스(예: 실제 재생 `>= 2초` 경과 시 `playback` 전송)하여 불필요한 기록 오염과 API 트래픽을 방지합니다.
   - **오프라인 재생 시**: 네트워크 단절 상태에서는 텔레메트리 요청 실패를 조용히 무시합니다(만료된 `ei`/`of` 파라미터는 장시간 뒤 재전송해도 서버가 무시할 수 있음).
   - **인증 헤더**: 반드시 `Cookie`와 `Origin: https://music.youtube.com`, `Referer: https://music.youtube.com/`을 포함해야 로그인 계정 기록에 귀속됩니다.

---

### 2.3 가사(Lyrics) 3단계 폴백 파이프라인 및 SQLite 캐싱

`00-design-spec.md` 요구사항인 "실시간 싱크 가사 (YouTube Music 기본 가사 + LRCLIB 폴백 및 SQLite 캐싱)"을 다음 3단계 파이프라인으로 구현합니다.

```mermaid
flowchart TD
    Req["Track Changed (videoId, title, artist, album, duration)"]
    CacheCheck{"SQLite lyrics_cache 히트?"}
    ReturnCache["캐시된 가사 즉시 반환"]

    Step1["1단계: /next 에서 lyrics browseId 추출 후 /browse 호출"]
    YtmSynced{"timedLyricsModel 존재?"}
    YtmPlain["YTM 평문 가사 보관 (폴백 후보)"]

    Step2A["2단계-A: GET lrclib.net/api/get (정확 매칭, duration ±2s)"]
    LrcHit{"200 OK & syncedLyrics 존재?"}
    Step2B["2단계-B: GET lrclib.net/api/search (정규화 제목+아티스트, duration ±3s 스코어링)"]
    SearchHit{"syncedLyrics 매칭 성공?"}

    SaveSynced["SQLite 저장 (source: ytm_synced / lrclib_synced)"]
    SavePlain["SQLite 저장 (YTM 평문 또는 LRCLIB 평문 / instrumental)"]
    SaveNone["SQLite 네거티브 캐시 저장 (TTL 7일)"]

    Req --> CacheCheck
    CacheCheck -- "Hit (미만료)" --> ReturnCache
    CacheCheck -- "Miss" --> Step1

    Step1 --> YtmSynced
    YtmSynced -- "Yes" --> SaveSynced
    YtmSynced -- "No" --> YtmPlain
    YtmPlain --> Step2A

    Step2A --> LrcHit
    LrcHit -- "Yes" --> SaveSynced
    LrcHit -- "No (404 또는 plain만 존재)" --> Step2B

    Step2B --> SearchHit
    SearchHit -- "Yes" --> SaveSynced
    SearchHit -- "No (평문/연주곡 존재)" --> SavePlain
    SearchHit -- "No (둘 다 없음)" --> SaveNone
```

#### 1단계: YouTube Music 가사 탭 조회
1. `/next` 응답의 `tabs[]` 중 `browseEndpoint.browseId`가 `"MPLYt_"`로 시작하는 탭을 찾습니다.
2. `POST /youtubei/v1/browse` (`{ "context": ..., "browseId": "MPLYt_..." }`) 호출.
3. **응답 파싱 분기**:
   - **타임싱크 가사 (`timedLyricsModel` — 실험적/일부 곡)**:
     `contents.elementRenderer.newElement.type.componentType.model.timedLyricsModel.lyricsData.timedLyricsData[]` 구조가 존재하면 각 항목의 `cueRange.startTimeMilliseconds`, `cueRange.endTimeMilliseconds`, `lyricLine`을 파싱해 타임싱크 모델로 변환합니다.
   - **비싱크 평문 가사 (`musicDescriptionShelfRenderer` — `WEB_REMIX` 다수 곡)**:
     `contents.sectionListRenderer.contents[0].musicDescriptionShelfRenderer`의 `description.runs[0].text`(본문)와 `footer.runs[0].text`(저작권 출처, 예: `"출처: Musixmatch"`)를 추출합니다.
   - `WEB_REMIX` 클라이언트는 상당수 곡에 대해 평문 가사만 반환하므로, 타임싱크 데이터가 없으면 평문 가사를 폴백 후보로 보관한 채 2단계(LRCLIB)를 진행합니다.

#### 2단계: LRCLIB 폴백 (`https://lrclib.net`)
- **필수 헤더**: LRCLIB 정책에 따라 모든 요청에 식별 가능한 `User-Agent`를 반드시 지정합니다.
  ```http
  User-Agent: Boombox/1.0.0 (https://github.com/boombox-app/boombox)
  ```
- **2-A. 정확 조회 (`GET /api/get`)**:
  ```text
  GET https://lrclib.net/api/get?track_name={track}&artist_name={artist}&album_name={album}&duration={seconds}
  ```
  - `duration`은 정수 초 단위(LRCLIB 서버가 ±2초 허용 오차로 매칭).
  - 응답 JSON 주요 필드: `id`, `name`, `artistName`, `albumName`, `duration`, `instrumental` (`bool`), `plainLyrics` (`string?`), `syncedLyrics` (`string?`, 표준 LRC `[mm:ss.xx] 가사` 형식).
  - `instrumental == true`이면 "연주곡"으로 확정하고 추가 검색을 생략합니다.
- **2-B. 정규화 검색 폴백 (`GET /api/search`)**:
  - `/api/get`이 `404 Not Found`이거나 `syncedLyrics == null`일 때, YouTube Music 특유의 제목 접미사(`(Official Audio)`, `(Official Video)`, `[Remastered 2023]`, `(feat. ...)`, `- Single` 등)를 정규식으로 제거한 뒤 `GET /api/search?track_name={cleanTrack}&artist_name={primaryArtist}` 호출.
  - 반환 배열에서 `syncedLyrics != null`이고 `Math.Abs(item.Duration - trackDurationSeconds) <= 3.0`인 최상위 후보를 채택합니다(다른 버전/라이브 음원 싱크 어긋남 방지).
- **LRC 파서 주의사항**:
  - 다중 타임스탬프 행(`[00:12.34][01:20.50] 후렴구`)을 각 타임스탬프별 라인으로 전개 후 시간순 정렬.
  - `[mm:ss.xx]`(센티초 2자리)와 `[mm:ss.xxx]`(밀리초 3자리) 모두 지원.

#### 3단계: SQLite 캐싱 연계
- `video_id`를 기본 키로 SQLite `lyrics_cache` 테이블에 저장(`source`, `synced_lrc`, `plain_text`, `attribution`, `is_instrumental`, `fetched_at_utc`, `expires_at_utc`).
- **TTL 정책**:
  - 싱크 가사(`ytm_synced`, `lrclib_synced`) 및 연주곡(`instrumental`): 90일 (오프라인 저장 트랙은 만료 시 자동 백그라운드 갱신 전까지 영구 보존).
  - 평문 가사만 존재하는 경우(`ytm_plain`, `lrclib_plain`): 14일 (추후 LRCLIB에 싱크 가사가 등록될 가능성 반영).
  - 가사 없음(`none`): 7일 네거티브 캐시(재생할 때마다 반복 API 호출 방지).

---

## 3. 스트림 URL 추출(`IStreamResolver`)과 2025–2026 봇 차단 대응

### 3.1 `/youtubei/v1/player` 요청 및 `playabilityStatus` 처리

오디오 스트림 메타데이터는 `POST https://music.youtube.com/youtubei/v1/player?prettyPrint=false`로 조회합니다.

```json
{
  "context": {
    "client": {
      "clientName": "WEB_REMIX",
      "clientVersion": "1.20261123.01.00",
      "hl": "ko",
      "gl": "KR",
      "visitorData": "Cgt..."
    }
  },
  "videoId": "dQw4w9WgXcQ",
  "playbackContext": {
    "contentPlaybackContext": {
      "html5Preference": "HTML5_PREF_WANTS",
      "signatureTimestamp": 20123
    }
  },
  "serviceIntegrityDimensions": {
    "poToken": "MnQ..."
  },
  "racyCheckOk": true,
  "contentCheckOk": true
}
```

#### `playabilityStatus.status` 분기 처리
| 상태 값 | 의미 | Boombox 대응 |
| :--- | :--- | :--- |
| `OK` | 정상 재생 가능 | `streamingData` 파싱 진행 |
| `LOGIN_REQUIRED` | 쿠키 만료 또는 BotGuard 봇 의심 | 1) 쿠키/PO Token 갱신 1회 시도 → 2) 재실패 시 재로그인 배너 표시 |
| `UNPLAYABLE` | 지역 제한, 삭제된 트랙, Premium 만료 또는 PO Token 거부 | `reason` 검사. 봇 차단 의심 시 PO Token 갱신 후 1회 재시도, 지역/권리 제한이면 트랙 스킵 및 사유 표시 |
| `AGE_CHECK_REQUIRED` | 연령 제한 확인 필요 | `racyCheckOk: true`, `contentCheckOk: true` 포함 여부 확인(로그인 성인 계정이면 정상 통과) |
| `ERROR` | 존재하지 않는 `videoId` | 트랙 재생 불가 표시 후 다음 곡 이동 |

> [!TIP]
> **YouTube Premium 구독 검증**: `00-design-spec.md` 정책상 Boombox는 YouTube Premium 구독이 필수입니다. 로그인 직후 또는 주기적 헬스체크 시 계정 정보(`account/account_menu` 또는 샘플 공식 음원의 `/player` 응답에서 `itag 141`/`774` 존재 여부 + `adPlacements` 부재 여부)를 복합 확인하여 비구독 계정을 친절하게 안내합니다.

---

### 3.2 `streamingData.adaptiveFormats` 음질 선택 및 `loudnessDb` 추출

Boombox는 오디오 전용 앱이므로 `streamingData.formats`(영상+음성 합본)는 무시하고 **`streamingData.adaptiveFormats`** 중 `mimeType`이 `"audio/"`로 시작하는 항목만 필터링합니다.

#### YouTube Music 오디오 `itag` 비교표 (2025–2026 기준)
| `itag` | 코덱 | 컨테이너 / MIME | 대략 비트레이트 | 샘플레이트 | Premium 전용 | Windows 11 `MediaPlayer` 호환성 |
| :---: | :--- | :--- | :---: | :---: | :---: | :--- |
| **`774`** | **Opus** | `audio/webm; codecs="opus"` | **~256 kbps** (최대 ~301 kbps VBR) | 48 kHz | **예** | Windows 11 기본 포함 Web Media Extensions(Opus) 필요 — 런타임 `CodecQuery` 확인 필수 |
| **`141`** | **AAC-LC** | `audio/mp4; codecs="mp4a.40.2"` | **~256 kbps** | 44.1 kHz | **예** | **Windows 11 Media Foundation 100% 네이티브 기본 지원** (컨테이너/Seek 안정성 최상) |
| **`251`** | Opus | `audio/webm; codecs="opus"` | ~128–160 kbps | 48 kHz | 아니오 | Web Media Extensions(Opus) 필요 |
| **`140`** | AAC-LC | `audio/mp4; codecs="mp4a.40.2"` | ~128 kbps | 44.1 kHz | 아니오 | **Windows 11 Media Foundation 100% 네이티브 기본 지원** |
| `250` | Opus | `audio/webm; codecs="opus"` | ~70 kbps | 48 kHz | 아니오 | 데이터 절약용 |
| `249` | Opus | `audio/webm; codecs="opus"` | ~50 kbps | 48 kHz | 아니오 | 초저대역폭용 |
| `139` | HE-AAC | `audio/mp4; codecs="mp4a.40.5"` | ~48 kbps | 22.05 kHz | 아니오 | 저음질 AAC 폴백 |

#### Windows 11 런타임 코덱 검사 및 음질 선택 우선순위
Windows 11 22H2+에는 `Web Media Extensions`(Opus 디코더 포함)가 기본 탑재되지만, 기업용 이미지나 사용자가 Microsoft Store 확장을 제거한 PC에서는 WebM/Opus 재생이 실패할 수 있습니다. 따라서 앱 기동 시 1회 `Windows.Media.Core.CodecQuery`로 시스템의 Opus 디코더 유무를 검사해 캐시합니다.

```csharp
// WinRT 공식 API 검증 완료: Windows.Media.Core.CodecQuery / CodecSubtypes.AudioFormatOpus
var codecQuery = new Windows.Media.Core.CodecQuery();
var opusDecoders = await codecQuery.FindAllAsync(
    Windows.Media.Core.CodecKind.Audio,
    Windows.Media.Core.CodecCategory.Decoder,
    Windows.Media.Core.CodecSubtypes.AudioFormatOpus);
bool isOpusSupported = opusDecoders.Count > 0;
```

- **스트리밍 / 오프라인 개별 설정별 `itag` 선택 체인 (`00-design-spec.md` 반영)**:
  - **최고 음질 (`High` — Premium 기본)**:
    - Opus 지원 시: `[774, 141, 251, 140]` (또는 사용자가 설정에서 "AAC 우선" 선택 시 `[141, 774, 140, 251]` — M4A 컨테이너 호환성 및 오프라인 저장 선호 대응)
    - Opus 미지원 시: `[141, 140, 139]`
  - **표준 음질 (`Normal`)**:
    - Opus 지원 시: `[251, 140, 250, 139]`
    - Opus 미지원 시: `[140, 139]`
  - **데이터 절약 (`Low`)**:
    - Opus 지원 시: `[250, 249, 139, 140]`
    - Opus 미지원 시: `[139, 140]`
  - **다중 오디오 트랙 필터링**: 일부 뮤직비디오/다국어 콘텐츠에 복수 언어 오디오 트랙(`audioTrack.audioIsDefault`)이 존재할 경우 `audioTrack == null || audioTrack.audioIsDefault == true`인 트랙을 우선 선택합니다.

#### `loudnessDb` 추출 및 볼륨 평준화 연계
YouTube는 **-14 LUFS** 타깃 기준으로 트랙의 상대 라우드니스를 제공합니다.
- **추출 우선순위**:
  1. 선택된 포맷의 `adaptiveFormats[i].loudnessDb` (`enablePerFormatLoudness` 활성화 시 포맷별 정밀 값)
  2. 루트 `playerConfig.audioConfig.loudnessDb` (트랙 전역 값, 단위: dB; 예: `+3.2`는 -14 LUFS보다 3.2dB 큼, `-2.5`는 2.5dB 작음)
  3. 참고 메타데이터로 `playerConfig.audioConfig.perceptualLoudnessDb`도 함께 보관
- **선형 볼륨 배율 산출 (오디오 계층 전달용)**:
  - YouTube 공식 정책은 클리핑 방지를 위해 **감쇠만 적용(boost 안 함)**합니다:
    $$\text{gain} = \min\left(1.0,\; 10^{-\text{loudnessDb} / 20}\right)$$
  - 예: `loudnessDb = +4.0` → $\text{gain} \approx 0.631$, `loudnessDb = -3.0` → $\text{gain} = 1.0$.
  - `IStreamResolver`는 `ResolvedAudioStream.LoudnessDb`로 원시 dB 값을 그대로 반환하고, 실제 감쇠 및 사용자 설정(볼륨 평준화 ON/OFF) 적용은 오디오 엔진 계층(`MediaPlayer`)에서 수행합니다.

---

### 3.3 `base.js` 캐싱과 순수 C# `signatureCipher` / `n`-parameter 복호화

#### 왜 복호화가 필요한가?
1. **`signatureCipher` (또는 `cipher`)**: 일부 포맷은 평문 `url` 대신 `s={암호화서명}&sp=sig&url={인코딩URL}` 형태의 `signatureCipher`를 반환합니다. `base.js`의 서명 복호화 함수로 `s`를 변환한 뒤 `&{sp}={decipheredSig}`를 붙여야 `googlevideo.com`이 403 없이 응답합니다.
2. **`n`-parameter 스로틀링 챌린지**: 평문 `url`이 내려오더라도 쿼리 파라미터 `&n=...`을 `base.js`의 `n`-변환 함수로 변환하지 않으면 `googlevideo.com`이 전송 속도를 **~50 KB/s 이하로 극단적 스로틀링**하거나 연결을 끊어 256kbps 오디오 재생 시 버퍼링이 발생합니다.

#### `base.js` 확보 및 버전 캐싱
1. `GET https://music.youtube.com/` (또는 로그인 WebView2 부트스트랩 시 `ytcfg.PLAYER_JS_URL` / HTML 내 `jsUrl":"/s/player/{8자리해시}/player_ias.vflset/{locale}/base.js"` 추출).
2. 해시 키(`{8자리해시}`) 기반으로 `LocalCacheFolder\player\base_{hash}.js`에 디스크 캐싱하고, 추출된 `sts` (`signatureTimestamp:(\d+)`) 및 파싱된 복호화 함수 AST/스크립트를 메모리 캐시에 보관합니다.
3. `base.js`는 YouTube가 주 1~3회 배포하므로, 앱 시작 시 또는 6시간마다 해시 변경 여부를 확인하고 변경 시 구버전 캐시 파일을 자동 삭제합니다.
4. **스니펫 캐시** (`scripts\decipher_{hash}.json`): 해시별 첫 추출이 성공하면 서명/`n` 스니펫(각 ~33 KB)과 해시, 원본 길이, `sts`, 추출기 버전(`AcornimaJintDecipher.ExtractorVersion`)을 저장합니다. 이후 실행은 이 파일만으로 복호화를 준비하므로 `base.js`를 읽거나 파싱하지 않습니다(~400 ms, ~100 MB 일시 할당 절감). 파일이 없거나 손상/버전 불일치/길이 불일치이면, 또는 저장된 스니펫이 예외나 `enhanced_except_`를 내면 원본을 다시 파싱하고 파일을 새로 씁니다. `forceRefresh`(403 복구) 다운로드도 저장된 스니펫 대신 파싱합니다. `PlayerScriptBundle`은 원본 텍스트를 들고 있지 않고 파싱할 때만 디스크에서 읽습니다.

#### 2025–2026 난독화 현실과 순수 C# 경량 AST/샌드박스 전략

> [!WARNING]
> **2025–2026년 YouTube `base.js` 난독화 변화**:
> 과거처럼 정규식 몇 줄로 `reverse` / `splice` / `swap` 연산을 추출하던 방식은 `n`-parameter 함수의 제어 흐름 평탄화(Control-Flow Flattening), 대용량 문자열 룩업 테이블, 동적 클로저 구조 때문에 2025–2026년 들어 급격히 깨졌습니다. 실제로 `yt-dlp`도 2025년 말부터 Python 정규식 인터프리터를 폐기하고 외부 JS 런타임(Deno/Node/QuickJS) + EJS 챌린지 솔버 체계로 전환했습니다.

Boombox는 **외부 바이너리(`yt-dlp`, Node.js, Deno) 없이 100% C# 내부 처리** 원칙을 지키면서도 2025–2026년 난독화를 안정적으로 해결하기 위해 **2계층 C# 파서/실행기 구조**를 채택합니다.

1. **1단계 — `Acornima` 기반 ESTree AST 정밀 추출 (Zero-Reflection, NativeAOT 완벽 호환)**:
   - `Acornima`(순수 C# ECMAScript 파서, `Jint`의 공식 파서 라이브러리)로 `base.js`(~2MB)를 파싱하거나 앵커 패턴 주변 함수 선언을 AST로 분석합니다.
   - `sig` 복호화 함수, `n`-변환 함수, 그리고 이들이 참조하는 **전역 문자열 배열/헬퍼 객체(closure dependencies)**만 AST 레벨에서 최소 서브트리(보통 수 KB)로 추출합니다.
   - `base.js` 전체를 실행하지 않으므로 메모리 소비와 초기화 시간이 수십 ms 수준으로 억제됩니다.

2. **2단계 — `Jint` 무-CLR(No-Interop) 격리 샌드박스 실행**:
   - 추출한 최소 JS 스니펫만 **`Jint` (v4/v5, 순수 C# JS 인터프리터)**에서 실행해 `sig(input)` 및 `nTransform(input)`을 평가합니다.
   - **보안 & 리소스 샌드박싱**:
     - `AllowClr` 비활성화(CLR 리플렉션 차단 → 보안 + NativeAOT 트리밍 친화성 동시 확보).
     - `TimeoutInterval(TimeSpan.FromMilliseconds(500))`, `MaxStatements(50_000)`, `LimitMemory(4 * 1024 * 1024)` 설정으로 악성/비정상 루프 원천 차단.
     - 동일 `n` 값 입력에 대한 `ConcurrentDictionary<string, string>` 메모이제이션(한 트랙의 모든 포맷이 같은 `n` 파라미터를 공유하므로 트랙당 1회만 평가).
   - **NativeAOT 실측 및 채택 결과 (Phase 5 확정)**:
     - `Jint`는 CLR Interop(`AllowClr`)을 끄고 순수 JS 원시 문자열 입출력(`engine.Invoke("solveN", rawN).AsString()`)만 호출할 때 AOT 트리밍 호환성이 가장 높습니다.
     - Phase 5 5회 벤치마크 결과 **Release 기본 배포 프로필로 NativeAOT를 채택**했습니다. 복호화 엔진 워밍업 `162 → 57 ms`, 곡당 복호화 `125 → 43 ms`, `--play-query` 실행→재생 `1634 → 1118 ms`로 단축되었고, 전체 `base.js` AST 파싱과 스니펫 캐시 실행 모두 NativeAOT에서 정상 검증되었습니다(전체 벤치마크 중앙값은 `00-design-spec.md` 참조).
     - 기본 NativeAOT Release 게시(`dotnet publish -c Release -r win-x64`, `winapp package boombox.csproj -c Release --arch x64`, `winapp run boombox.csproj --aot -c Release --arch x64`)에서는 `Jint`를 `TrimmerRootAssembly`에서 제외해 도달 불가능한 CLR 인터롭 코드를 ILC가 트리밍하게 두고, `DefaultTypeConverter` 정적 생성자가 이름으로 조회하는 `Task.FromResult`/`ValueTask.FromResult`만 `Properties/ILLink.Jint.Roots.xml`로 보존합니다.
     - **`Jint` ILC 경고 110건 참고**: `Jint.Options.Apply(Engine)`에서 정적으로 도달 가능한 서드파티 CLR 인터롭 경로 때문에 NativeAOT 게시 시 `IL2xxx` 91건 + `IL3050` 19건(총 110건)의 ILC 경고가 출력됩니다(`Boombox`·`Acornima`·`CsWinRT` 경고는 0건). `ilc`는 `illink`의 `_ILLinkSuppressions`를 지원하지 않으며 앱 코드 회귀를 즉시 탐지하기 위해 전역 `NoWarn`을 추가하지 않았습니다. 런타임에서는 `AllowClr`가 꺼져 있어 무해합니다.
     - ReadyToRun(CoreCLR) 폴백이 필요할 때는 `-p:BoomboxAot=false`(또는 `winapp`에 `-p BoomboxAot=false`)를 전달합니다. R2R에서는 `Jint`를 `TrimmerRootAssembly`로 유지하고 `Properties/ILLink.Jint.xml`로 `Jint` 어셈블리 경고만 억제해 경고 0건으로 게시됩니다.

3. **3단계 — 긴급 안전망 (일시적 WebView2 JS 평가 폴백)**:
   - 만약 YouTube가 `base.js`에 `Jint`가 미지원하는 브라우저 DOM/WebCrypto API를 삽입하는 극단적 변경이 발생하면, `ISignatureDecipher` 구현체만 교체하거나 PO Token 민팅용 일시적 WebView2가 기동된 시점에 보조 검증을 수행하도록 인터페이스 뒤로 완전히 은닉합니다.

#### YouTube 변경에 대비한 `IStreamResolver` 격리 설계
- 상위 계층(ViewModel, Queue, `MediaPlayer`, Stream Cache)은 오직 `IStreamResolver.ResolveAsync(...)`에만 의존합니다.
- 내부는 **전략 체인(`IStreamExtractionStrategy[]`)**으로 구성:
  1. `WebRemixDirectStrategy`: `WEB_REMIX` + `sts` + `poToken` + `Acornima/Jint` 복호화 (기본 1순위, Premium 256kbps `774`/`141` 확보).
  2. `AlternateClientFallbackStrategy`: `WEB_REMIX`가 일시적 SABR 강제 또는 스크립트 파싱 실패 시 대체 클라이언트 프로파일 시도.
  3. `SabrUmpStrategy` *(v1.x 확장 슬롯)*: `serverAbrStreamingUrl` 기반 UMP 스트리밍 어댑터.
- 파서 앵커 규칙(`base.js` 함수 탐지 패턴)은 코드 본체와 분리된 별도 설정 클래스(`PlayerScriptPatterns`)에 격리하여 YouTube 변경 시 소규모 MSIX 패치만으로 즉시 대응할 수 있게 합니다.

---

### 3.4 2025–2026 PO Token(BotGuard) 및 SABR 제약 현황과 대응

#### ① PO Token (Proof of Origin Token / BotGuard) 현황
2025–2026년 기준 YouTube는 웹 기반 클라이언트(`WEB`, `MWEB`, `WEB_REMIX`)의 봇 자동화를 차단하기 위해 BotGuard가 발급하는 **PO Token** 검증을 강제하고 있습니다. 유효한 PO Token이 없으면 `/player` 응답에서 고음질 포맷이 누락되거나 `googlevideo.com` 스트림 요청 시 **`HTTP 403 Forbidden`**이 발생합니다.

| PO Token 유형 | 바인딩 대상 (로그인 계정) | 전달 위치 | 캐시 수명 / 갱신 전략 |
| :--- | :--- | :--- | :--- |
| **GVS PO Token (Session-bound)** | 계정의 `dataSyncId` (로그아웃 시 `visitorData`) | `googlevideo.com` 스트림 URL의 `&pot={token}` 쿼리 파라미터 | 세션 단위 재사용 가능(수 시간~최대 12시간). 메모리+암호화 캐시 보관, 403 발생 시 즉시 무효화 후 재발급 |
| **Player PO Token (Content-bound)** | 특정 `videoId` (또는 세션 토큰 허용 클라이언트) | `/youtubei/v1/player` JSON 본문의 `serviceIntegrityDimensions.poToken` | 요청 시점 발급 또는 세션 GVS 토큰과 동일 BotGuard 인스턴스 민팅 |

- **일시적 WebView2 발급·캐싱 흐름과 `03-authentication.md` 경계**:
  - `00-design-spec.md`의 "WebView2 상시 유지 금지" 원칙에 따라, **평상시 트랙 재생 중에는 WebView2 프로세스가 전혀 존재하지 않습니다.**
  - `IStreamResolver`는 오직 `IPoTokenProvider` 인터페이스만 호출합니다:
    - 캐시에 유효한 GVS PO Token이 있으면 0ms로 즉시 반환.
    - 토큰이 없거나 만료 임박/403 오류로 무효화되면 `IPoTokenProvider.RefreshAsync()`를 호출(`SemaphoreSlim`으로 동시 요청 1회 병합 — Single-Flight 패턴).
    - **실제 오프스크린 WebView2 생성, BotGuard 챌린지 스크립트 실행, PO Token 추출, WebView2 프로세스 즉시 `Close()` 및 워킹셋 정리, 로그인 쿠키(`__Secure-1PSIDTS`/`__Secure-3PSIDTS`) 동기화는 전적으로 `03-authentication.md`의 구현 영역**입니다.

#### ② SABR (Server-side Adaptive Bitrate) & UMP (`application/vnd.yt-ump`) 현황
2025–2026년 YouTube는 `WEB` 및 `WEB_REMIX` 계정의 일부 또는 다수에 대해 전통적인 정적 HTTP Range URL(`adaptiveFormats[].url` / `signatureCipher`)을 제거하고, 자체 프로토콜인 **SABR**을 강제하는 실험을 확대하고 있습니다.

- **SABR-only 응답의 특징**:
  - `streamingData.adaptiveFormats[]` 항목에 `url`과 `signatureCipher`가 모두 누락됩니다.
  - 대신 `streamingData.serverAbrStreamingUrl`이 내려오며, 클라이언트는 Protobuf로 직렬화된 재생 상태(`VideoPlaybackAbrRequest`)를 `HTTP POST`(`Content-Type: application/vnd.yt-ump`)로 전송하고, 응답으로 오는 바이너리 **UMP(YouTube Media Protocol)** 청크(`MEDIA_HEADER`, `MEDIA`, `MEDIA_END`)를 디먹싱해야 합니다.
  - Windows `MediaPlayer`는 UMP 바이너리를 직접 해석할 수 없습니다.

- **Boombox의 단계적 SABR 대응 아키텍처**:
  1. **직접 URL 우선 (Fast Path)**: `adaptiveFormats`에 `url` 또는 `signatureCipher`가 존재하면 복호화 + `&pot=` 부착 후 Windows `MediaPlayer`에 직접 전달(최저 CPU/RAM, HTTP Range 기반 즉각 Seek).
  2. **SABR-only 감지 및 v1 폴백**: `adaptiveFormats`에 직접 URL이 없고 `serverAbrStreamingUrl`만 존재하는 경우 `SabrForcedException`으로 분류하고, `IStreamResolver` 내부 전략 체인이 SABR 미강제 보조 클라이언트 프로파일로 폴백합니다(단, Premium 256kbps `141`/`774` 가용성 및 계정 안전성 검증 필수).
  3. **v1.x 확장 슬롯 (`ResolvedAudioStream` 추상화)**: 향후 YouTube가 모든 인증 클라이언트에 SABR을 전면 강제하더라도 오디오 엔진과 UI를 수정하지 않도록, `ResolvedAudioStream`은 단순 `Uri`가 아닌 **스트림 소스 판별 유니온(`DirectHttpSource` | `LocalFileSource` | `SabrUmpSource`)**으로 설계합니다. `SabrUmpSource` 구현 시 C# Protobuf + UMP 리더가 오디오 세그먼트만 추출하여 WinRT `IRandomAccessStream`으로 `MediaSource.CreateFromStream`에 공급하는 어댑터를 플러그인처럼 끼워 넣을 수 있습니다.

---

### 3.5 스트림 URL 만료(~6시간) 및 403/410 자동 복구 흐름

`googlevideo.com` 미디어 URL은 발급 후 약 **6시간** 뒤 만료됩니다(`expire={unixEpochSeconds}` 쿼리 파라미터에 정확히 명시됨). 사용자가 일시정지 상태로 반나절 자리를 비우거나, 대기열 프리페치 캐시에서 오래된 URL을 꺼낼 때 만료가 발생합니다.

```mermaid
sequenceDiagram
    participant Audio as "AudioEngine (MediaPlayer)"
    participant Resolver as IStreamResolver
    participant Script as PlayerScript + Acornima/Jint
    participant YT as InnerTube /player
    participant PoT as "IPoTokenProvider (03-auth)"
    participant GVS as googlevideo.com

    Audio->>Resolver: ResolveAsync(videoId, Quality.High)
    Resolver->>PoT: GetGvsTokenAsync()
    alt 캐시된 PO Token 유효
        PoT-->>Resolver: cachedPoToken (WebView2 미실행)
    else 캐시 없음 / 만료
        PoT->>PoT: 일시적 WebView2 기동 -> BotGuard 민팅 -> 즉시 Close()
        PoT-->>Resolver: freshPoToken
    end

    Resolver->>Script: GetSignatureTimestampAsync()
    Script-->>Resolver: sts (캐시된 base.js)

    Resolver->>YT: POST /youtubei/v1/player (videoId, sts, poToken)
    YT-->>Resolver: adaptiveFormats + loudnessDb + playbackTracking

    Resolver->>Script: DecipherSignature & TransformN (Acornima/Jint)
    Script-->>Resolver: finalUrl (+ &pot=poToken, expire 파싱)
    Resolver-->>Audio: ResolvedAudioStream (ExpiresAtUtc = expire, 15분 안전 마진 검사)

    Audio->>GVS: HTTP GET Range: bytes=...
    alt 정상 스트리밍
        GVS-->>Audio: 206 Partial Content (Audio Stream)
    else URL 만료 임박 또는 HTTP 403 / 410 발생
        Audio->>Resolver: ResolveAsync(videoId, forceRefresh: true)
        Note over Resolver: 1차: /player 재호출로 새 URL 발급
        alt 재시도 후에도 GVS 403 지속
            Resolver->>PoT: InvalidateAndRefreshAsync()
            PoT-->>Resolver: newPoToken (WebView2 1회 재발급)
            Resolver->>YT: POST /youtubei/v1/player (재시도)
        end
        Resolver-->>Audio: 새 ResolvedAudioStream
        Audio->>Audio: 이전 Position 으로 무중단 Seek 복구
    end
```

#### 만료 관리 규칙
- **사전 만료 마진**: `ExpiresAtUtc`에는 URL 쿼리 `expire`의 원시 시각(`DateTimeOffset.FromUnixTimeSeconds(expire)`)을 저장하고, `IsExpiredOrExpiringSoon()` 판정 시 **15분 안전 마진**(`ExpiresAtUtc - TimeSpan.FromMinutes(15)`)을 적용하여 경계 시점 재생 끊김을 예방합니다.
- **재생 재개 검사**: `MediaPlayer`가 `Paused` → `Playing`으로 전환될 때 `currentStream.IsExpiredOrExpiringSoon()`이 `true`이면 즉시 `IStreamResolver.ResolveAsync(..., forceRefresh: true)`로 새 URL을 발급받아 현재 `Position`으로 복구합니다.
- **오프라인 저장/스트림 캐시 예외**: 로컬 디스크에 완전히 캐시된 파일(`LocalFileSource`)은 URL 만료와 무관하게 영구 재생됩니다.

---

## 4. AOT-친화 C# 구현 스캐치 및 운영 안정성

### 4.1 NativeAOT / Trimming 호환 JSON 아키텍처

`00-design-spec.md`의 AOT-친화 스택 원칙에 따라 프로젝트(`.csproj`)에 다음 설정을 활성화하여 디버그 빌드(CoreCLR) 단계부터 리플렉션 직렬화 혼입을 원천 차단합니다.

```xml
<PropertyGroup>
  <JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>
</PropertyGroup>
```

- **요청(Request) 직렬화**: 구조가 고정적이고 단순하므로 `System.Text.Json` **Source Generation** (`JsonSerializerContext`)을 사용하여 Zero-Reflection + `Utf8JsonWriter` Fast-path로 직렬화합니다.
- **응답(Response) 역직렬화**: InnerTube 응답은 10~15단계 중첩 + A/B 테스트 변형이 잦으므로 거대한 POCO 모델 대신 **`JsonDocument` + 방어적 DOM 탐색 확장 메서드**를 사용합니다.
  - 장점: (1) NativeAOT에서 리플렉션/코드 블로트 0%, (2) YouTube가 일부 필드를 옮겨도 앱 크래시 없이 우아한 폴백, (3) `using var doc = await JsonDocument.ParseAsync(...)`로 파싱 즉시 풀링 버퍼 반환 → 2단계 트레이 초절전 모드 메모리 목표에 부합.

---

### 4.2 핵심 C# 코드 스캐치

#### ① Source Generation 요청 컨텍스트 (`InnerTubeJsonContext.cs`)
```csharp
using System.Text.Json.Serialization;

namespace Boombox.InnerTube.Protocol;

public sealed record InnerTubeContext(
    [property: JsonPropertyName("client")] InnerTubeClientContext Client,
    [property: JsonPropertyName("user")] InnerTubeUserContext User,
    [property: JsonPropertyName("request")] InnerTubeRequestContext Request);

public sealed record InnerTubeClientContext(
    [property: JsonPropertyName("clientName")] string ClientName,
    [property: JsonPropertyName("clientVersion")] string ClientVersion,
    [property: JsonPropertyName("hl")] string Hl,
    [property: JsonPropertyName("gl")] string Gl,
    [property: JsonPropertyName("utcOffsetMinutes")] int UtcOffsetMinutes,
    [property: JsonPropertyName("osName")] string OsName = "Windows",
    [property: JsonPropertyName("osVersion")] string OsVersion = "10.0",
    [property: JsonPropertyName("platform")] string Platform = "DESKTOP",
    [property: JsonPropertyName("originalUrl")] string OriginalUrl = "https://music.youtube.com/",
    [property: JsonPropertyName("visitorData")] string? VisitorData = null);

public sealed record InnerTubeUserContext(
    [property: JsonPropertyName("lockedSafetyMode")] bool LockedSafetyMode = false);

public sealed record InnerTubeRequestContext(
    [property: JsonPropertyName("useSsl")] bool UseSsl = true);

public sealed record BrowseRequest(
    [property: JsonPropertyName("context")] InnerTubeContext Context,
    [property: JsonPropertyName("browseId")] string? BrowseId = null,
    [property: JsonPropertyName("params")] string? Params = null,
    [property: JsonPropertyName("continuation")] string? Continuation = null);

public sealed record PlayerRequest(
    [property: JsonPropertyName("context")] InnerTubeContext Context,
    [property: JsonPropertyName("videoId")] string VideoId,
    [property: JsonPropertyName("playbackContext")] PlaybackContext PlaybackContext,
    [property: JsonPropertyName("serviceIntegrityDimensions")] ServiceIntegrityDimensions? ServiceIntegrityDimensions = null,
    [property: JsonPropertyName("racyCheckOk")] bool RacyCheckOk = true,
    [property: JsonPropertyName("contentCheckOk")] bool ContentCheckOk = true);

public sealed record PlaybackContext(
    [property: JsonPropertyName("contentPlaybackContext")] ContentPlaybackContext ContentPlaybackContext);

public sealed record ContentPlaybackContext(
    [property: JsonPropertyName("signatureTimestamp")] int SignatureTimestamp,
    [property: JsonPropertyName("html5Preference")] string Html5Preference = "HTML5_PREF_WANTS");

public sealed record ServiceIntegrityDimensions(
    [property: JsonPropertyName("poToken")] string PoToken);

public sealed record LikeTarget(
    [property: JsonPropertyName("videoId")] string? VideoId = null,
    [property: JsonPropertyName("playlistId")] string? PlaylistId = null);

public sealed record LikeRequest(
    [property: JsonPropertyName("context")] InnerTubeContext Context,
    [property: JsonPropertyName("target")] LikeTarget Target);

public sealed record EditPlaylistRequest(
    [property: JsonPropertyName("context")] InnerTubeContext Context,
    [property: JsonPropertyName("playlistId")] string PlaylistId,
    [property: JsonPropertyName("actions")] IReadOnlyList<EditPlaylistAction> Actions);

public sealed record EditPlaylistAction(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("addedVideoId")] string? AddedVideoId = null,
    [property: JsonPropertyName("removedVideoId")] string? RemovedVideoId = null,
    [property: JsonPropertyName("setVideoId")] string? SetVideoId = null,
    [property: JsonPropertyName("movedSetVideoIdSuccessor")] string? MovedSetVideoIdSuccessor = null,
    [property: JsonPropertyName("playlistName")] string? PlaylistName = null,
    [property: JsonPropertyName("playlistDescription")] string? PlaylistDescription = null,
    [property: JsonPropertyName("playlistPrivacy")] string? PlaylistPrivacy = null,
    [property: JsonPropertyName("dedupeOption")] string? DedupeOption = null);

public sealed record LrcLibRecord(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("artistName")] string ArtistName,
    [property: JsonPropertyName("albumName")] string? AlbumName,
    [property: JsonPropertyName("duration")] double Duration,
    [property: JsonPropertyName("instrumental")] bool Instrumental,
    [property: JsonPropertyName("plainLyrics")] string? PlainLyrics,
    [property: JsonPropertyName("syncedLyrics")] string? SyncedLyrics);

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BrowseRequest))]
[JsonSerializable(typeof(PlayerRequest))]
[JsonSerializable(typeof(LikeRequest))]
[JsonSerializable(typeof(EditPlaylistRequest))]
[JsonSerializable(typeof(LrcLibRecord))]
[JsonSerializable(typeof(List<LrcLibRecord>))]
internal partial class InnerTubeJsonContext : JsonSerializerContext;
```

#### ② 방어적 `JsonDocument` DOM 탐색 확장 (`JsonElementExtensions.cs`)
```csharp
using System.Text;
using System.Text.Json;

namespace Boombox.InnerTube.Parsing;

internal static class JsonElementExtensions
{
    public static bool TryNavigate(this JsonElement root, out JsonElement value, params ReadOnlySpan<string> path)
    {
        var current = root;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
            {
                value = default;
                return false;
            }
        }

        value = current;
        return true;
    }

    public static string? GetStringOrNull(this JsonElement element, string propertyName)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(propertyName, out var prop)
           && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    public static string? GetRunsText(this JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("runs", out var runs) ||
            runs.ValueKind != JsonValueKind.Array)
        {
            return element.GetStringOrNull("simpleText");
        }

        var sb = new StringBuilder();
        foreach (var run in runs.EnumerateArray())
        {
            if (run.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                sb.Append(t.GetString());
        }

        return sb.Length > 0 ? sb.ToString() : null;
    }

    public static string? GetBestThumbnailUrl(this JsonElement thumbnailContainer, int targetSize = 544)
    {
        if (!thumbnailContainer.TryGetProperty("thumbnails", out var arr) ||
            arr.ValueKind != JsonValueKind.Array)
            return null;

        string? bestUrl = null;
        int maxWidth = -1;
        foreach (var item in arr.EnumerateArray())
        {
            int width = item.TryGetProperty("width", out var w) && w.TryGetInt32(out var wi) ? wi : 0;
            if (width >= maxWidth && item.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
            {
                maxWidth = width;
                bestUrl = u.GetString();
            }
        }

        if (bestUrl is not null && bestUrl.Contains("lh3.googleusercontent.com", StringComparison.Ordinal))
        {
            int eqIdx = bestUrl.LastIndexOf('=');
            if (eqIdx > 0)
                return $"{bestUrl[..eqIdx]}=w{targetSize}-h{targetSize}-l90-rj";
        }

        return bestUrl;
    }
}
```

#### ③ `InnerTubeClient` (HTTP/2, `IAuthProvider` 경계, 동시성 제한, 재시도)
```csharp
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Boombox.InnerTube.Protocol;

namespace Boombox.InnerTube;

// 03-authentication.md 에서 구현
public interface IAuthProvider
{
    ValueTask ApplyAuthHeadersAsync(HttpRequestMessage request, CancellationToken ct);
    ValueTask ProcessResponseCookiesAsync(HttpResponseMessage response, CancellationToken ct);
    Task<bool> TryRefreshSessionAsync(CancellationToken ct);
    string UserAgent { get; }
}

public interface ILocaleProvider
{
    string Hl { get; } // "ko" | "en"
    string Gl { get; } // "KR" | "US"
    string AcceptLanguage { get; }
}

public sealed class InnerTubeClient : IDisposable
{
    private const string BaseUrl = "https://music.youtube.com/youtubei/v1/";
    private const string ClientNameHeader = "67"; // WEB_REMIX

    private readonly HttpClient _http;
    private readonly IAuthProvider _auth;
    private readonly ILocaleProvider _locale;
    private readonly SemaphoreSlim _concurrencyGate = new(6, 6); // 동시 InnerTube 호출 상한

    private volatile string _clientVersion;
    private volatile string? _visitorData;
    private volatile string? _apiKey;

    public InnerTubeClient(HttpClient httpClient, IAuthProvider auth, ILocaleProvider locale)
    {
        _http = httpClient;
        _auth = auth;
        _locale = locale;
        _clientVersion = $"1.{DateTime.UtcNow.AddDays(-2):yyyyMMdd}.01.00";
    }

    public void UpdateSessionConfig(string? clientVersion, string? visitorData, string? apiKey)
    {
        if (!string.IsNullOrWhiteSpace(clientVersion)) _clientVersion = clientVersion;
        if (!string.IsNullOrWhiteSpace(visitorData)) _visitorData = visitorData;
        if (!string.IsNullOrWhiteSpace(apiKey)) _apiKey = apiKey;
    }

    public InnerTubeContext CreateContext() => new(
        Client: new InnerTubeClientContext(
            ClientName: "WEB_REMIX",
            ClientVersion: _clientVersion,
            Hl: _locale.Hl,
            Gl: _locale.Gl,
            UtcOffsetMinutes: (int)TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow).TotalMinutes,
            VisitorData: _visitorData),
        User: new InnerTubeUserContext(LockedSafetyMode: false),
        Request: new InnerTubeRequestContext(UseSsl: true));

    public async Task<JsonDocument> PostAsync<TRequest>(
        string endpoint,
        TRequest payload,
        JsonTypeInfo<TRequest> requestTypeInfo,
        string? extraQuery = null,
        CancellationToken ct = default)
    {
        await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            const int maxAttempts = 3;
            bool authRefreshed = false;

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                var uri = BuildEndpointUri(endpoint, extraQuery);
                byte[] utf8Body = JsonSerializer.SerializeToUtf8Bytes(payload, requestTypeInfo);

                using var req = new HttpRequestMessage(HttpMethod.Post, uri)
                {
                    Version = HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                    Content = new ByteArrayContent(utf8Body)
                };
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

                req.Headers.TryAddWithoutValidation("Origin", "https://music.youtube.com");
                req.Headers.TryAddWithoutValidation("Referer", "https://music.youtube.com/");
                req.Headers.TryAddWithoutValidation("X-Origin", "https://music.youtube.com");
                req.Headers.TryAddWithoutValidation("X-YouTube-Client-Name", ClientNameHeader);
                req.Headers.TryAddWithoutValidation("X-YouTube-Client-Version", _clientVersion);
                req.Headers.TryAddWithoutValidation("Accept-Language", _locale.AcceptLanguage);
                req.Headers.TryAddWithoutValidation("User-Agent", _auth.UserAgent);
                if (!string.IsNullOrEmpty(_visitorData))
                    req.Headers.TryAddWithoutValidation("X-Goog-Visitor-Id", _visitorData);

                await _auth.ApplyAuthHeadersAsync(req, ct).ConfigureAwait(false);

                using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                await _auth.ProcessResponseCookiesAsync(res, ct).ConfigureAwait(false);

                if (res.IsSuccessStatusCode)
                {
                    await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

                    // visitorData가 아직 없는 경우에만 응답에서 초기화
                    if (_visitorData is null &&
                        doc.RootElement.TryGetProperty("responseContext", out var rc) &&
                        rc.TryGetProperty("visitorData", out var vd) &&
                        vd.ValueKind == JsonValueKind.String)
                    {
                        _visitorData = vd.GetString();
                    }

                    return doc;
                }

                // 401/403 인증 실패 시 1회 세션(쿠키 로테이션) 갱신 후 재시도
                if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden && !authRefreshed)
                {
                    authRefreshed = true;
                    if (await _auth.TryRefreshSessionAsync(ct).ConfigureAwait(false))
                        continue;
                }

                // 429 / 5xx 일시 오류: 지수 백오프 + 지터
                if ((res.StatusCode == HttpStatusCode.TooManyRequests || (int)res.StatusCode >= 500) && attempt < maxAttempts)
                {
                    var delay = ComputeBackoffDelay(res, attempt);
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                    continue;
                }

                throw new InnerTubeHttpException(endpoint, res.StatusCode);
            }

            throw new InnerTubeHttpException(endpoint, HttpStatusCode.ServiceUnavailable);
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private string BuildEndpointUri(string endpoint, string? extraQuery)
    {
        var query = string.IsNullOrEmpty(_apiKey)
            ? "prettyPrint=false"
            : $"key={Uri.EscapeDataString(_apiKey)}&prettyPrint=false";

        if (!string.IsNullOrEmpty(extraQuery))
            query = $"{query}&{extraQuery}";

        return $"{BaseUrl}{endpoint}?{query}";
    }

    private static TimeSpan ComputeBackoffDelay(HttpResponseMessage res, int attempt)
    {
        if (res.Headers.RetryAfter?.Delta is { } serverDelta && serverDelta < TimeSpan.FromSeconds(30))
            return serverDelta;

        int baseMs = 400 * (1 << (attempt - 1)); // 400ms, 800ms
        int jitterMs = Random.Shared.Next(50, 250);
        return TimeSpan.FromMilliseconds(baseMs + jitterMs);
    }

    public void Dispose() => _concurrencyGate.Dispose();
}

public sealed class InnerTubeHttpException(string endpoint, HttpStatusCode statusCode)
    : Exception($"InnerTube request '{endpoint}' failed with HTTP {(int)statusCode} ({statusCode}).")
{
    public string Endpoint { get; } = endpoint;
    public HttpStatusCode StatusCode { get; } = statusCode;
}
```

#### ④ `IStreamResolver` 및 격리 전략 스캐치 (`StreamResolver.cs`)
```csharp
using System.Text.Json;
using System.Web;
using Boombox.InnerTube.Parsing;
using Boombox.InnerTube.Protocol;

namespace Boombox.InnerTube.Streaming;

public enum AudioQualityPreference { High, Normal, Low }

public abstract record AudioStreamSource;
public sealed record DirectHttpStreamSource(Uri StreamUri, string? UserAgent) : AudioStreamSource;
public sealed record LocalFileStreamSource(string FilePath) : AudioStreamSource;
// v1.x SABR 확장 슬롯: UMP 디먹서 -> WinRT IRandomAccessStream 어댑터 연계
public sealed record SabrUmpStreamSource(Uri ServerAbrUrl, byte[] PlaybackConfigProto) : AudioStreamSource;

public sealed record ResolvedAudioStream(
    string VideoId,
    int Itag,
    string MimeType,
    int Bitrate,
    TimeSpan Duration,
    double? LoudnessDb,
    DateTimeOffset ExpiresAtUtc,
    AudioStreamSource Source,
    PlaybackTrackingInfo? Tracking)
{
    public bool IsExpiredOrExpiringSoon(TimeSpan? margin = null)
        => DateTimeOffset.UtcNow >= ExpiresAtUtc - (margin ?? TimeSpan.FromMinutes(15));
}

public sealed record PlaybackTrackingInfo(string? PlaybackBaseUrl, string? WatchtimeBaseUrl);

// 03-authentication.md 에서 구현 (일시적 WebView2 BotGuard 민팅)
public interface IPoTokenProvider
{
    ValueTask<string?> GetGvsTokenAsync(CancellationToken ct);
    ValueTask<string?> InvalidateAndRefreshGvsTokenAsync(CancellationToken ct);
}

// Acornima + Jint (무-CLR 샌드박스) 구현체
public interface IPlayerScriptSolver
{
    ValueTask<int> GetSignatureTimestampAsync(CancellationToken ct);
    ValueTask<string> DecipherSignatureAsync(string cipheredSignature, CancellationToken ct);
    ValueTask<string> TransformNParameterAsync(string rawN, CancellationToken ct);
}

public interface IStreamResolver
{
    Task<ResolvedAudioStream> ResolveAsync(
        string videoId,
        AudioQualityPreference quality,
        bool preferAacOverOpus = false,
        bool forcePoTokenRefresh = false,
        CancellationToken ct = default);
}

public sealed class WebRemixStreamResolver : IStreamResolver
{
    private readonly InnerTubeClient _client;
    private readonly IPoTokenProvider _poTokenProvider;
    private readonly IPlayerScriptSolver _scriptSolver;
    private readonly Func<ValueTask<bool>> _isOpusSupportedAsync;

    public WebRemixStreamResolver(
        InnerTubeClient client,
        IPoTokenProvider poTokenProvider,
        IPlayerScriptSolver scriptSolver,
        Func<ValueTask<bool>> isOpusSupportedAsync)
    {
        _client = client;
        _poTokenProvider = poTokenProvider;
        _scriptSolver = scriptSolver;
        _isOpusSupportedAsync = isOpusSupportedAsync;
    }

    public async Task<ResolvedAudioStream> ResolveAsync(
        string videoId,
        AudioQualityPreference quality,
        bool preferAacOverOpus = false,
        bool forcePoTokenRefresh = false,
        CancellationToken ct = default)
    {
        string? poToken = forcePoTokenRefresh
            ? await _poTokenProvider.InvalidateAndRefreshGvsTokenAsync(ct).ConfigureAwait(false)
            : await _poTokenProvider.GetGvsTokenAsync(ct).ConfigureAwait(false);

        int sts = await _scriptSolver.GetSignatureTimestampAsync(ct).ConfigureAwait(false);

        var request = new PlayerRequest(
            Context: _client.CreateContext(),
            VideoId: videoId,
            PlaybackContext: new PlaybackContext(new ContentPlaybackContext(sts)),
            ServiceIntegrityDimensions: string.IsNullOrEmpty(poToken) ? null : new ServiceIntegrityDimensions(poToken));

        using var doc = await _client.PostAsync(
            "player",
            request,
            InnerTubeJsonContext.Default.PlayerRequest,
            ct: ct).ConfigureAwait(false);

        var root = doc.RootElement;
        ValidatePlayability(root, videoId);

        if (!root.TryGetProperty("streamingData", out var streamingData))
            throw new InvalidOperationException($"Missing streamingData for {videoId}");

        bool opusSupported = await _isOpusSupportedAsync().ConfigureAwait(false);
        int[] preferredItags = GetPreferredItags(quality, opusSupported, preferAacOverOpus);

        if (!TrySelectBestAudioFormat(streamingData, preferredItags, out var selectedFormat, out bool sabrOnly))
        {
            if (sabrOnly)
                throw new SabrForcedException(videoId, streamingData.GetStringOrNull("serverAbrStreamingUrl"));

            throw new InvalidOperationException($"No playable audio format found for {videoId}");
        }

        Uri resolvedUri = await BuildPlayableUriAsync(selectedFormat, poToken, ct).ConfigureAwait(false);
        DateTimeOffset expiresAt = ExtractExpiryUtc(resolvedUri);

        double? loudnessDb = ExtractLoudnessDb(root, selectedFormat);
        var tracking = ExtractTrackingInfo(root);
        int itag = selectedFormat.GetProperty("itag").GetInt32();
        string mime = selectedFormat.GetStringOrNull("mimeType") ?? "audio/mp4";
        int bitrate = selectedFormat.TryGetProperty("bitrate", out var br) && br.TryGetInt32(out var bri) ? bri : 0;
        long durationMs = selectedFormat.TryGetProperty("approxDurationMs", out var dm)
                          && long.TryParse(dm.GetString(), out var parsedMs)
            ? parsedMs
            : 0;

        return new ResolvedAudioStream(
            VideoId: videoId,
            Itag: itag,
            MimeType: mime,
            Bitrate: bitrate,
            Duration: TimeSpan.FromMilliseconds(durationMs),
            LoudnessDb: loudnessDb,
            ExpiresAtUtc: expiresAt,
            Source: new DirectHttpStreamSource(resolvedUri, UserAgent: null),
            Tracking: tracking);
    }

    private async Task<Uri> BuildPlayableUriAsync(JsonElement format, string? poToken, CancellationToken ct)
    {
        string rawUrl;
        if (format.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String)
        {
            rawUrl = urlProp.GetString()!;
        }
        else if (format.TryGetProperty("signatureCipher", out var cipherProp) && cipherProp.ValueKind == JsonValueKind.String)
        {
            var qs = HttpUtility.ParseQueryString(cipherProp.GetString()!);
            string baseUrl = qs["url"] ?? throw new InvalidOperationException("Missing url in signatureCipher.");
            string rawSig = qs["s"] ?? throw new InvalidOperationException("Missing s in signatureCipher.");
            string sp = qs["sp"] ?? "signature";

            string deciphered = await _scriptSolver.DecipherSignatureAsync(rawSig, ct).ConfigureAwait(false);
            rawUrl = $"{baseUrl}&{Uri.EscapeDataString(sp)}={Uri.EscapeDataString(deciphered)}";
        }
        else
        {
            throw new InvalidOperationException("Format contains neither url nor signatureCipher.");
        }

        var builder = new UriBuilder(rawUrl);
        var query = HttpUtility.ParseQueryString(builder.Query);

        // n-parameter 스로틀링 복호화
        if (query["n"] is { Length: > 0 } rawN)
            query["n"] = await _scriptSolver.TransformNParameterAsync(rawN, ct).ConfigureAwait(false);

        // GVS PO Token 부착
        if (!string.IsNullOrEmpty(poToken))
            query["pot"] = poToken;

        builder.Query = query.ToString();
        return builder.Uri;
    }

    private static int[] GetPreferredItags(AudioQualityPreference pref, bool opusSupported, bool preferAac)
        => (pref, opusSupported, preferAac) switch
        {
            (AudioQualityPreference.High, true, false) => [774, 141, 251, 140, 250, 139],
            (AudioQualityPreference.High, true, true) => [141, 774, 140, 251, 139],
            (AudioQualityPreference.High, false, _) => [141, 140, 139],
            (AudioQualityPreference.Normal, true, false) => [251, 140, 250, 139],
            (AudioQualityPreference.Normal, true, true) => [140, 251, 139, 250],
            (AudioQualityPreference.Normal, false, _) => [140, 139],
            (AudioQualityPreference.Low, true, _) => [250, 249, 139, 140],
            (AudioQualityPreference.Low, false, _) => [139, 140],
            _ => [141, 140]
        };

    private static bool TrySelectBestAudioFormat(
        JsonElement streamingData,
        int[] preferredItags,
        out JsonElement selected,
        out bool sabrOnly)
    {
        selected = default;
        sabrOnly = false;

        if (!streamingData.TryGetProperty("adaptiveFormats", out var formats) ||
            formats.ValueKind != JsonValueKind.Array)
            return false;

        bool sawAnyAudio = false;
        bool sawAnyDirectUrl = false;
        var candidates = new Dictionary<int, JsonElement>();

        foreach (var fmt in formats.EnumerateArray())
        {
            string? mime = fmt.GetStringOrNull("mimeType");
            if (mime is null || !mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                continue;

            sawAnyAudio = true;

            // 다국어 오디오 트랙 존재 시 기본 트랙 우선
            if (fmt.TryGetProperty("audioTrack", out var track) &&
                track.TryGetProperty("audioIsDefault", out var isDefault) &&
                isDefault.ValueKind == JsonValueKind.False)
            {
                continue;
            }

            bool hasDirect = fmt.TryGetProperty("url", out _) || fmt.TryGetProperty("signatureCipher", out _);
            if (!hasDirect)
                continue;

            sawAnyDirectUrl = true;
            if (fmt.TryGetProperty("itag", out var itagEl) && itagEl.TryGetInt32(out int itag))
                candidates.TryAdd(itag, fmt);
        }

        if (sawAnyAudio && !sawAnyDirectUrl && streamingData.TryGetProperty("serverAbrStreamingUrl", out _))
        {
            sabrOnly = true;
            return false;
        }

        foreach (int itag in preferredItags)
        {
            if (candidates.TryGetValue(itag, out selected))
                return true;
        }

        return false;
    }

    private static double? ExtractLoudnessDb(JsonElement root, JsonElement selectedFormat)
    {
        if (selectedFormat.TryGetProperty("loudnessDb", out var fmtL) && fmtL.TryGetDouble(out double fl))
            return fl;

        if (root.TryNavigate(out var cfgL, "playerConfig", "audioConfig", "loudnessDb") &&
            cfgL.TryGetDouble(out double cl))
            return cl;

        return null;
    }

    private static PlaybackTrackingInfo? ExtractTrackingInfo(JsonElement root)
    {
        if (!root.TryGetProperty("playbackTracking", out var pt))
            return null;

        pt.TryNavigate(out var pb, "videostatsPlaybackUrl", "baseUrl");
        pt.TryNavigate(out var wt, "videostatsWatchtimeUrl", "baseUrl");
        return new PlaybackTrackingInfo(
            pb.ValueKind == JsonValueKind.String ? pb.GetString() : null,
            wt.ValueKind == JsonValueKind.String ? wt.GetString() : null);
    }

    private static DateTimeOffset ExtractExpiryUtc(Uri uri)
    {
        var qs = HttpUtility.ParseQueryString(uri.Query);
        if (long.TryParse(qs["expire"], out long epoch))
            return DateTimeOffset.FromUnixTimeSeconds(epoch);

        return DateTimeOffset.UtcNow.AddHours(5);
    }

    private static void ValidatePlayability(JsonElement root, string videoId)
    {
        if (!root.TryGetProperty("playabilityStatus", out var ps))
            return;

        string? status = ps.GetStringOrNull("status");
        if (!string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase))
        {
            string reason = ps.GetStringOrNull("reason") ?? "Unknown playability error";
            throw new PlayabilityException(videoId, status ?? "UNKNOWN", reason);
        }
    }
}

public sealed class SabrForcedException(string videoId, string? sabrUrl)
    : Exception($"SABR-only streaming forced by YouTube for '{videoId}'.")
{
    public string VideoId { get; } = videoId;
    public string? SabrUrl { get; } = sabrUrl;
}

public sealed class PlayabilityException(string videoId, string status, string reason)
    : Exception($"Video '{videoId}' not playable ({status}): {reason}")
{
    public string VideoId { get; } = videoId;
    public string Status { get; } = status;
}
```

---

### 4.3 Rate Limit, 오류 처리, 리소스 및 보안 주의사항

#### Rate Limit 및 트래픽 매너
- **동시 요청 제한**: `InnerTubeClient`는 `SemaphoreSlim(6, 6)`으로 동시 RPC 수를 제한해 429 차단 및 스레드 풀 스파이크를 방지합니다.
- **검색 자동완성**: `250~300ms` 디바운스 + 직전 요청 취소.
- **다음 곡 프리페치**: `00-design-spec.md`의 스마트 스트림 캐시 프리페치는 현재 곡 재생이 **안정화(예: 10초 경과 또는 남은 시간 30초 이하)**된 뒤 다음 1곡에 대해서만 `/player`를 호출해 비정상적인 단시간 대량 `/player` 요청(봇 탐지 유발)을 피합니다.
- **LRCLIB 동시 호출 제한**: LRCLIB는 커뮤니티 무료 서비스이므로 동시 요청을 `SemaphoreSlim(2, 2)`로 제한하고, 반드시 SQLite 캐시 히트를 선행합니다.

#### 메모리 및 리소스 관리 (`00-design-spec.md` 초절전 목표 연계)
- **`JsonDocument` 즉시 해제**: 모든 파서 메서드는 `using var doc = await _client.PostAsync(...)` 스코프 안에서 필요한 경량 불변 도메인 레코드(DTO)만 추출한 뒤 즉시 `JsonDocument`를 `Dispose()`합니다. `JsonElement` 참조를 메서드 외부로 절대 반환하지 않습니다(내부 풀링 버퍼 릭 방지).
- **`SocketsHttpHandler` 풀링**: 앱 전역 싱글톤 `HttpClient` 1개(`PooledConnectionLifetime = TimeSpan.FromMinutes(10)`, `PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2)`, `AutomaticDecompression = DecompressionMethods.All`)를 재사용합니다.
- **2단계 트레이 초절전 모드 연계**: 트레이 유휴 60초 전환 시 `AcornimaJintDecipher.ReleaseEngines()`로 Jint 엔진(스니펫 AST 포함 ~2 MB)을 해제합니다. 스니펫 문자열만 남고, 다음 복호화 때 엔진을 다시 만듭니다.

#### 보안 및 프라이버시
- **로그 마스킹**: 디버그/진단 로거는 `Cookie`, `Authorization` (`SAPISIDHASH`), `poToken`, `visitorData`, `googlevideo.com` URL의 `sig`/`pot`/`ip` 쿼리 파라미터를 **절대 평문으로 기록하지 않습니다.**
- **JS 샌드박스 격리**: `base.js`는 외부 네트워크에서 내려받는 비신뢰 코드로 간주합니다. `Jint` 엔진은 `AllowClr` 비활성화 + 엄격한 타임아웃/스텝/메모리 상한 하에서만 실행하며, 파일 시스템·네트워크·WinRT API 접근 권한을 일절 부여하지 않습니다.
- **로컬 데이터 보호**: 쿠키 및 PO Token 영속 저장은 본 계층이 아닌 `03-authentication.md`의 Windows DPAPI(`ProtectedData` / `DataProtectionProvider`) 영역에서만 수행합니다.

---

## 5. 참고 자료 (References)

- **YouTube Music InnerTube 프로토콜 및 엔드포인트 레퍼런스**:
  - [sigma67/ytmusicapi (GitHub)](https://github.com/sigma67/ytmusicapi) — `WEB_REMIX` 헤더, `browseId`, 검색 `params`, `edit_playlist` 액션, Continuation 파싱 레퍼런스
  - [LuanRT/YouTube.js (GitHub)](https://github.com/LuanRT/YouTube.js) — InnerTube 클라이언트 컨텍스트 및 응답 구조 레퍼런스
- **PO Token, SABR/UMP 및 2025–2026 스트림 추출**:
  - [yt-dlp YouTube PO Token Guide (GitHub Wiki)](https://github.com/yt-dlp/yt-dlp/wiki/PO-Token-Guide) — Session-bound GVS vs Content-bound Player PO Token, `dataSyncId`/`visitorData` 바인딩
  - [LuanRT/googlevideo (GitHub)](https://github.com/LuanRT/googlevideo) — SABR(`serverAbrStreamingUrl`) 및 UMP(`application/vnd.yt-ump`) 프로토콜 구현 레퍼런스
- **가사 API**:
  - [LRCLIB Official API Documentation](https://lrclib.net/docs) — `/api/get`, `/api/search`, `User-Agent` 정책 및 LRC 응답 스펙
- **C# AOT / AST / Windows 미디어 API**:
  - [System.Text.Json Source Generation (Microsoft Learn)](https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/source-generation) — `JsonSerializerContext`, `JsonSerializerIsReflectionEnabledByDefault`, .NET 11 소스 생성 지원
  - [CodecQuery & CodecSubtypes (Microsoft Learn)](https://learn.microsoft.com/windows/apps/develop/media-authoring-processing/codec-query) — `Windows.Media.Core.CodecQuery.FindAllAsync` 및 `CodecSubtypes.AudioFormatOpus` / `AudioFormatAac`
  - [Acornima (GitHub)](https://github.com/adams85/acornima) & [Jint (GitHub)](https://github.com/sebastienros/jint) — 순수 C# ESTree AST 파서 및 샌드박스 JS 인터프리터
