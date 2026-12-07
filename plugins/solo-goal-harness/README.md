# Solo Goal Harness (Antigravity Native Plugin `v1.1.0`)

Antigravity `/goal` 모드의 구조적 단점(무샌드박스 폭주, 무한 재시도, 야간 토큰 고갈, 조기 완료·테스트 스킵, 단일 창 $O(N^2)$ Context Rot)을 제거하고, 장점(야간 자율 처리량 + 서브에이전트 유휴 대기)만 극대화하는 결정론적 라이프사이클 훅 플러그인입니다.

트레이드오프가 있는 규칙은 모두 **상황 인식 스마트 기본값(`balanced` 프리셋)** 을 적용하며, 원할 때 CLI 1줄 또는 프로젝트별 `.agents/goal-ledger.json`의 `"options"`로 자유롭게 조정·해제할 수 있습니다.

## 프리셋 및 선택 옵션 (`balanced` 기본값)

| 옵션 키 | `balanced` **(기본값)** | `strict` | `permissive` | 설명 |
| :--- | :---: | :---: | :---: | :--- |
| `destructiveInGoal` | **`deny`** | `deny` | `force_ask` | 활성 `/goal` 중 파괴적 명령(`git reset --hard`, `push --force`, `clean -f`, `branch -D`, `DROP/TRUNCATE`, 시크릿 외부 전송) 처리 (`deny` \| `force_ask` \| `off`) |
| `destructiveInteractive` | **`force_ask`** | `deny` | `force_ask` | 일반 대화 세션에서의 파괴적 명령 처리 — 기본 `force_ask`로 의도한 수동 작업은 원클릭 승인 가능 |
| `outsideWriteInGoal` | **`force_ask`** | `deny` | `allow` | 활성 `/goal` 중 워크스페이스·아티팩트·`~/.knowledge-mcp` 외부 경로 파일 쓰기 처리 (`deny` \| `force_ask` \| `allow`) |
| `outsideWriteInteractive` | **`allow`** | `force_ask` | `allow` | 일반 대화 세션에서의 워크스페이스 외부 경로 파일 쓰기 처리 |
| `antiTestSkip` | **`deny`** | `deny` | `off` | 활성 `/goal` 중 테스트 파일 `Skip`/`@Disabled`/`.skip` 삽입 차단 (`deny` \| `force_ask` \| `off`) |
| `stopVerify` | **`true`** | `true` | `true` | 종료 시 미완료 슬라이스·Git 충돌·`verifyCommand` 종료 코드 검증 게이트 (`true` \| `false`) |
| `maxIdenticalFailures` | **`3`** | `2` | `5` | 동일 정규화 명령 연속 실패 차단 횟수 (`0` 지정 시 비활성화) |
| `maxConsecutiveErrors` | **`8`** | `5` | `12` | 연속 도구 오류 서킷 브레이커 한도 (`0` 지정 시 비활성화) |
| `maxInvocationsPerTurn` | **`60`** | `45` | `100` | 단일 턴 최대 모델 호출 한도 (`0` 지정 시 비활성화) |
| `maxStopContinuations` | **`3`** | `3` | `2` | `Stop` 훅 강제 재진입 최대 횟수 (`0` 지정 시 비활성화) |

### 1줄 설정 CLI (`goal_guard.py config`)
```bash
# 현재 적용 중인 최종 정책 확인
python ./scripts/goal_guard.py config --show

# 프리셋 전환 (balanced | strict | permissive)
python ./scripts/goal_guard.py config --preset strict
python ./scripts/goal_guard.py config --preset permissive

# 개별 옵션만 선택 오버라이드 (0 또는 false/off로 개별 해제 가능)
python ./scripts/goal_guard.py config --set antiTestSkip=force_ask maxIdenticalFailures=5

# 기본값(balanced)으로 복원
python ./scripts/goal_guard.py config --reset

# 특정 프로젝트의 /goal만 예외 정책으로 초기화
python ./scripts/goal_guard.py init --workspace "." --goal "..." --verify "dotnet test" --slices "S1" --anti-test-skip force_ask
```

## macOS (Apple Silicon M4 Pro) / Windows 설치
이 폴더(`solo-goal-harness`)를 `~/.gemini/config/plugins/solo-goal-harness/`에 복사하면 별도 재시작 없이 즉시 로드되며, Antigravity Customizations 화면에서 플러그인 단위로 켜고 끌 수 있습니다.

## 테스트 실행
```bash
python -m unittest discover -s ./scripts -p "test_*.py" -v
```
