# Solo Goal Harness (`v2.6.0`)

[English](README.md) | **한국어**

**Antigravity**, **Claude Code**, **Gemini CLI**, **OpenAI Codex CLI**를 하나의 플러그인 패키지로 지원하는 자율 실행(`/goal`) 안전장치 및 워크플로 하네스입니다. [KnowledgeMcp](../../README.ko.md)와 함께 사용하도록 설계되었습니다.

## 해결하는 문제

| 자율 실행의 고질적 단점 | `solo-goal-harness` 해결 방식 |
|---|---|
| **거짓 완료** (테스트 깨진 채 "완료했습니다") | `Stop` 훅이 `.agents/goal-ledger.json`, Git 충돌 마커, `verifyCommand`를 결정론적으로 검증하며 한도 소진 시 `status: "incomplete"`와 `unverifiedReason`을 명시 기록합니다. |
| **서브에이전트 트랩** (남은 슬라이스 때문에 서브에이전트가 종료 불가) | `.agents/goal-ledger.json`에 `ownerSessionId`를 기록해 오케스트레이터 세션에만 `Stop` 게이트를 적용합니다. |
| **세션 시작·압축 후 기억 상실 및 비가시성** | `SessionStart` + `PreCompact` + Gemini `PreCompress`→`BeforeAgent`가 **일반 대화와 `/goal` 모두에서** 동작합니다. `knowledge.sqlite`를 0-LLM 읽기 전용 조회해 시각 없는 `<= 2,048 B` `<knowledge_session_context>`(+ 활성 시 `<solo_goal_state>`)를 주입하고, Claude Code·Gemini CLI 화면에 3~5줄 요약 `systemMessage` 배너를 출력합니다(기억·상태 없을 시 완전 무음, `resume` 중복 방지). |
| **선택형 온디바이스 LLM 자동 요약 (`₩0`)** | 옵트인 `localSummarizer`(기본 `off`, `ollama`/`auto`) 활성화 시 `PreCompact`/`SessionEnd`에 비동기 로컬 `ollama run --think=false` 워커(추천: `qwen3.5:4b` 3.3 GB — 임베딩 전용 모델 자동 제외, `<think>` 스트립, 16스레드 노트북 CPU 웜 `9.8초`)가 `<private>`·12종 시크릿 사전 마스킹 후 핵심 기억(최대 3건, `checkpoint`는 `auto-session-summary` 슬롯 덮어쓰기)을 `KnowledgeMcp remember --batch-json --stdin`으로 안전 저장합니다(네트워크 import 0개, 비루프백 `OLLAMA_HOST` 차단). |
| **동일 오류 무한 재시도 루프** | `PostToolUse` + `PreInvocation` 회로 차단기가 동일 실패 반복(기본 3회) 시 중단하며, 동일 명령 성공 시 `openErrors`를 구조적으로 자동 해소하고 상태 저장 전 `<private>`·시크릿을 마스킹합니다. |
| **테스트 우회/스킵** (`--no-verify`, `git commit -n`, `--skip-tests`, `-DskipTests`, `gradle -x test`, `.skip`) | 활성 목표 실행 중 셸 테스트 우회 플래그와 테스트 스킵 코드 편집을 모두 차단합니다. |
| **파괴적 명령 & 악성 레포 `verifyCommand`** (`git reset --hard`, 오염된 `goal-ledger.json`) | `PreToolUse` 방화벽 + `init`/`Stop` 양쪽 `verifyCommand` 인젝션 방화벽(네트워크 유출, `$(...)`/백틱, 인코딩 PowerShell, `| sh`, `eval` 실행 차단). |
| **하드코딩 시크릿 유출** (12종: AWS, GitHub, Anthropic, OpenAI, Google, Slack, PEM, Stripe, HuggingFace, npm, DB URI) | 정적 시크릿 스캔 게이트가 파일 쓰기 및 셸 명령을 검사(`balanced`: 대화형 `force_ask`/`ask`, 활성 `/goal` 중 `deny`)하며, 사유 메시지에 실제 시크릿 값을 절대 노출하지 않습니다. |
| **파일별 주의사항 누락 & Windows 훅 정지/누수** | 0-LLM 읽기 전용 프로젝트 스코프 `PreToolUse(Read)` 파일 힌트(`fileContextHint`, `<= 300 B`, 세션당 1회, 타 프로젝트 파일명 오탐 방지), 활성 프로젝트 세션에 `global` `preference` 최대 2건 보강, `apply_patch` 삭제 라인(`-`) 오탐 방지, Windows Store 파이썬 스텁 우회(`run-py.cmd`), Windows TTY `stdin` 정지 방지, `resume` 중복 주입 방지, 256 KB 로그 로테이션, `verifyCommand` 타임아웃 시 자식 프로세스 트리 정리. |

## 포함 스킬 (3종)

- [`goal-harness`](skills/goal-harness/SKILL.md) — 수직 슬라이스 분할, 서브에이전트 격리, `knowledge` MCP 체크포인트 오케스트레이션.
- [`tdd-slice`](skills/tdd-slice/SKILL.md) — 테스트 스킵 없는 Red -> Green -> Refactor 수직 슬라이스 구현 규율.
- [`compound-memory`](skills/compound-memory/SKILL.md) — 작업 전 회상(recall-first) 및 `related_files` 기반 기억 신선도 관리.

## 멀티 에이전트 설치

- **Antigravity**: 이 폴더를 `~/.gemini/config/plugins/solo-goal-harness`로 복사하거나 `KnowledgeMcp setup` 실행.
- **Claude Code**:
  ```bash
  claude plugin marketplace add tjdskaqks/knowledge-mcp
  claude plugin install solo-goal-harness@knowledge-mcp-marketplace
  ```
- **Gemini CLI**:
  ```bash
  gemini extensions install https://github.com/tjdskaqks/knowledge-mcp --path plugins/solo-goal-harness
  ```
  네이티브 훅 정의(`SessionStart`, `PreCompress`, `BeforeAgent`, `BeforeTool`, `AfterTool`, `AfterAgent`, 밀리초 타임아웃)는 [`hooks/gemini-hooks.json`](hooks/gemini-hooks.json)에 제공됩니다(Claude Code의 `hooks/hooks.json`과 초/밀리초 단위 및 이벤트명 충돌을 피하기 위해 분리). `.gemini/settings.json`에 병합하거나 단독 Gemini 확장 설치 시 `hooks/hooks.json`으로 교체해 사용하세요.
- **Codex CLI**: `.codex-plugin/plugin.json`으로 로드하면 `skills/*`와 네이티브 [`hooks/codex-hooks.json`](hooks/codex-hooks.json)(`${PLUGIN_ROOT}` 사용)이 함께 연결됩니다. 또는 `skills/*`를 `~/.codex/skills/`에 복사해 사용할 수 있습니다.

## 선택형 정책 프리셋 (`balanced` 기본)

기본값은 좋은 쪽(`balanced`)으로 두고, 필요 시 프리셋이나 개별 키를 CLI로 손쉽게 조정할 수 있습니다:

| 정책 키 | `balanced` (기본) | `strict` | `permissive` |
|---|---|---|---|
| `destructiveInteractive` | `force_ask` / `ask` | `deny` | `force_ask` / `ask` |
| `destructiveInGoal` | `deny` | `deny` | `force_ask` / `ask` |
| `outsideWriteInteractive` | `allow` | `force_ask` / `ask` | `allow` |
| `outsideWriteInGoal` | `force_ask` / `ask` | `deny` | `allow` |
| `antiTestSkip` | `deny` | `deny` | `off` |
| `secretScanInteractive` | `force_ask` / `ask` | `deny` | `off` |
| `secretScanInGoal` | `deny` | `deny` | `force_ask` / `ask` |
| `fileContextHint` | `true` | `true` | `false` |
| `sessionContextMode` | `always` | `always` | `compact-only` |
| `sessionBanner` | `true` | `true` | `true` |
| `localSummarizer` | `off` | `off` | `off` |
| `localLlmModel` | `""` (자동 `<=4.5GB`) | `""` | `""` |
| `stopVerify` | `true` | `true` | `true` |
| `maxIdenticalFailures` | `3` | `2` | `5` |

```bash
# 현재 적용 정책 확인
python scripts/goal_guard.py config --show

# 전역 프리셋 변경
python scripts/goal_guard.py config --preset strict

# 개별 옵션 여러 개 동시 변경 (둘 다 지원)
python scripts/goal_guard.py config --set localSummarizer=ollama --set localLlmModel=qwen3.5:4b
```
