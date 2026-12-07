# Solo Goal Harness (Antigravity Native Plugin)

Antigravity `/goal` 모드의 구조적 단점(무샌드박스 폭주, 무한 재시도, 야간 토큰 고갈, 조기 완료·테스트 스킵, 단일 창 $O(N^2)$ Context Rot)을 제거하고, 장점(야간 자율 처리량 + 서브에이전트 유휴 대기)만 극대화하는 결정론적 라이프사이클 훅 플러그인입니다.

## 구성 요소
- **`hooks.json`** (플러그인 루트 배치 필수):
  - `PreToolUse` (`run_command|write_file|edit_file`): 파괴적 명령(`git reset --hard`, `push --force`, `clean -f`, `branch -D`, `DROP/TRUNCATE`, 시크릿 외부 전송) 즉시 차단, 동일 실패 명령 3회 연속 시 서킷 브레이커 차단, 활성 `/goal` 중 테스트 `Skip`/`@Disabled`/`.skip` 삽입 차단.
  - `PostToolUse` (`run_command`): 대화별 연속 실패 횟수 및 명령 해시 기록(`PLUGIN_DATA` 저장, 성공 시 자동 리셋).
  - `PreInvocation`: 연속 오류 8회 또는 단일 턴 호출 60회 초과 시 `terminationBehavior: "terminate"`로 안전 정지(정상 턴에는 시스템 메시지를 주입하지 않아 KV-Cache 보존).
  - `Stop`: 서브에이전트 대기(`fullyIdle=false`)·사용자 취소(`USER_CANCELED`)·재진입 3회 상한을 존중하면서, `.agents/goal-ledger.json` 미완료 슬라이스·Git 충돌·`verifyCommand` 실패 시 완료를 보류(`decision: "continue"`).
- **`scripts/goal_guard.py`**: 외부 의존성 0개 Python 3 훅 엔진 + 원장 CLI(`init`, `pass-slice`, `status`, `cancel`).
- **`skills/goal-harness/SKILL.md`**: 점진적 공개(Progressive Disclosure) 기반 `/goal` 서브에이전트 슬라이스 격리 및 `KnowledgeMcp` 체크포인트(`slot="active-goal"`) 런북.
- **`rules/AGENTS.md`**: 상시 컨텍스트 부담을 최소화한 1문장 포인터.

## macOS (Apple Silicon M4 Pro) / Windows 설치
이 폴더(`solo-goal-harness`)를 `~/.gemini/config/plugins/solo-goal-harness/`에 복사하면 별도 재시작 없이 즉시 로드되며, Antigravity Customizations 화면에서 플러그인 단위로 켜고 끌 수 있습니다.

## 테스트 실행
```bash
python -m unittest discover -s ./scripts -p "test_*.py" -v
```
