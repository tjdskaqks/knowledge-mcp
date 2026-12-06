# 병렬 세션 착수용 핸드오프 프롬프트 (아이디어 1 & 아이디어 2)

로컬 `knowledge` MCP 서버(`C:\Users\tjdsk\.knowledge-mcp\KnowledgeMcp.exe`)가 Gemini CLI와 Antigravity에 모두 연결되었으며, 사전 리서치 기반 도메인 ADR(ADR-001~003) + Google Drive C#/.NET 딥다이브 실무 가드레일(ADR-004) + 최신 IT/AI 데이터(HN·GitHub 트렌드·MCP/스킬·릴리스)가 이미 적재되어 있습니다.

아래 프롬프트를 각각 **새 워크스페이스 세션**에 붙여 넣어 아이디어 1과 아이디어 2를 병렬로 바로 착수하세요.

---

## 세션 A — 아이디어 1: 올인원 아웃도어 'Go / Caution / No-Go' 통합 판정 PWA (2주 MVP)

> **권장 워크스페이스:** `C:\Users\tjdsk\.gemini\antigravity\scratch\outdoor-gonogo-pwa`

```text
올인원 아웃도어(낚시·캠핑·등산·러닝) '출발 가능 여부(Go / Caution / No-Go)' 통합 판정 PWA를 2주 1인 MVP 기준으로 설계하고 구현해 줘.

1. 시작 전 반드시 로컬 `knowledge` MCP를 사용해 사전 의사결정과 C#/.NET 가드레일을 2단계로 조회해 줘:
   - `get_architecture_note(topic="아웃도어")` → `get_item`으로 공공 API 5종 호출 한도·캐싱 전략(ADR-002) 확인
   - `get_architecture_note(topic="dotnet11")` → `get_item`으로 `.NET 11 / C# 14` 실무 가드레일(ADR-004: `AddHttpClient`, `[JsonSerializable]`, `FrozenDictionary`, `Channel<T>`, `System.Threading.Lock`, 소형 컨테이너 `DATAS`/`x86-64-v2`) 확인
   - 필요 시 `search_tech_radar`로 최신 .NET 11 / Web Push / PWA 관련 레퍼런스도 2단계(요약→필요 건만 `get_item`)로 확인해 줘.

2. 기술 스택 및 운영 제약:
   - 백엔드: `.NET 11` (C# 14 Minimal API + `BackgroundService` 배치 수집기 + SQLite WAL + `Lib.Net.Http.WebPush` VAPID)
   - 프론트엔드: Vite + React/Svelte 모바일 퍼스트 PWA (`gemini-frontend-design` 스킬 활용, iOS 홈 화면 추가 온보딩 및 단톡방 공유 카드 포함)
   - 월 운영비 ₩0~₩10,000 (Cloudflare Pages + Fly.io 무료 크레딧 또는 Lightsail 단일 프로세스, `DATAS` + `DOTNET_GCHeapHardLimitPercent` 적용)
   - 핵심 제약: 에어코리아(일 500건)·산림청(일 1,000건) 호출 한도 대응을 위해 전국 50~80개 주요 거점 격자 배치 캐싱 및 장애 시 직전 스냅샷 Fallback 필수.

3. 개발 방식 (스킬 & 검증 루프):
   - 먼저 `grill-me` / `domain-modeling` 관점으로 4대 활동(낚시·캠핑·등산·러닝) Go/Caution/No-Go 임계치 도메인 모델과 테스트 경계(Seam)를 제안·합의한 뒤 진행해 줘.
   - `tdd` 스킬의 Red → Green 수직 슬라이스로 구현하고, 코드 수정 후 `jetbrains-rider` MCP(`build_solution_start`, `get_file_problems`)와 `dotnet test`로 경고 0개·오류 0개를 유지하며 단계별로 진행해 줘.
   - 구현 중 중요한 아키텍처 결정이나 공공 API 트러블슈팅이 생기면 `knowledge` MCP의 `add_note`로 즉시 기록해 줘.
```

---

## 세션 B — 아이디어 2: 테마 플러그인 기반 영상 공장 (`theme.yaml` + HyperFrames + 오픈 아카이브)

> **권장 워크스페이스:** `C:\Users\tjdsk\.gemini\antigravity\scratch\theme-video-factory`

```text
코드 수정 없이 테마(`it-deepdive`, `art-history`, `urban-engineering`)를 추가·교체할 수 있는 '테마 플러그인 기반 로컬 영상 공장'을 2주 1인 MVP 기준으로 설계하고 구현해 줘.

1. 시작 전 반드시 로컬 `knowledge` MCP를 사용해 사전 의사결정과 최신 릴리스·C# 가드레일을 2단계로 조회해 줘:
   - `get_architecture_note(topic="영상")` → `get_item`으로 테마 플러그인·렌더러·저작권 화이트리스트(ADR-003) 확인
   - `get_architecture_note(topic="dotnet11")` → `get_item`으로 `.NET 11 / C# 14` 실무 가드레일(ADR-004: `SocketsHttpHandler`, `[JsonSerializable]`, `FrozenDictionary` 화이트리스트, 대용량 이미지/미디어 `Stream.CopyToAsync` LOH 방어, `Channel<T>`) 확인
   - `search_tech_radar(query="hyperframes")` 및 `search_tech_radar(query="remotion")`으로 최신 릴리스 변경점을 2단계 조회로 확인해 줘.

2. 기술 스택 및 핵심 제약:
   - 오케스트레이터: `.NET 11` (C# 14 CLI + `theme.yaml` 파서 + SQLite 상태/에셋 DB)
   - 1차 렌더링 엔진: `HyperFrames` (`heygen-com/hyperframes`, Apache 2.0, HTML/CSS/GSAP 결정론적 MP4 렌더), 2차 선택 `Remotion` (차트/연표 씬 제한 적용)
   - 오디오/자막: 상업 허용 TTS(Google Cloud TTS 무료 한도 또는 Gemini 2.5 Flash TTS / 로컬 Supertonic 3) + `faster-whisper` INT8 타임스탬프 (`edge-tts` 절대 금지)
   - 저작권 화이트리스트 강제: The Met / AIC / Cleveland Museum / NGA(IIIF) `CC0` 및 국립중앙박물관 e뮤지엄 공공누리 제1유형만 허용 (`CC BY-SA` 및 제2·3·4유형 자동 차단).
   - 수익화 정책 대응: YouTube YPP `inauthentic content` 및 Instagram `Unoriginal Content` 통과를 위해 인간 검수 훅/해설 슬롯 + 동적 코드 모션그래픽 + 1분 쇼츠(유입) / 12컷 롱폼·블로그(수익화) 산출 구조 설계.

3. 개발 방식 (스킬 & 검증 루프):
   - 먼저 `theme.yaml` 스키마, 라이선스 필터 도메인 규칙, 파이프라인 Seam을 제안·합의한 뒤 `tdd` 스킬의 Red → Green 수직 슬라이스로 1주차(수집·라이선스 검증·대본·스토리보드 생성기)부터 구현해 줘.
   - 코드 수정 후 `jetbrains-rider` MCP(`build_solution_start`, `get_file_problems`)와 `dotnet test`로 경고 0개·오류 0개를 유지하며 검증하고, 렌더링 벤치마크/트러블슈팅 결과는 `knowledge` MCP의 `add_note`로 영구 기록해 줘.
```
