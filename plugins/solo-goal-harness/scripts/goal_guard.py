#!/usr/bin/env python3
"""
Solo Goal Harness — Deterministic Antigravity Lifecycle Hook Engine & Ledger CLI.

Handles:
  - PreToolUse   : Destructive command firewall, repeated failing command circuit breaker,
                   and active-goal test-skip (Verifier Theater) prevention.
  - PostToolUse  : Consecutive error & command-signature failure telemetry.
  - PreInvocation: Hard runaway invocation & consecutive error circuit breaker (zero prompt bloat).
  - Stop         : Deterministic goal-ledger slice & verifyCommand exit gate (respects subagent idle wait).
  - CLI          : init | pass-slice | status | cancel for .agents/goal-ledger.json.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import subprocess
import sys
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

DEFAULT_MAX_IDENTICAL_FAILURES = 3
DEFAULT_MAX_CONSECUTIVE_ERRORS = 8
DEFAULT_MAX_INVOCATIONS_PER_TURN = 60
DEFAULT_MAX_STOP_CONTINUATIONS = 3
VERIFY_TIMEOUT_SECONDS = 22

DESTRUCTIVE_COMMAND_RULES: list[tuple[str, str]] = [
    (r"\bgit\s+reset\s+--hard\b", "git reset --hard"),
    (r"\bgit\s+push\b[^\r\n;|&]*(\s--force\b|\s-f\b|\s--force-with-lease\b)", "git push --force/-f"),
    (r"\bgit\s+clean\b[^\r\n;|&]*\s-[a-zA-Z]*f", "git clean -f"),
    (r"\bgit\s+branch\b[^\r\n;|&]*\s-D\b", "git branch -D"),
    (r"\b(DROP|TRUNCATE)\s+(TABLE|DATABASE|SCHEMA)\b", "destructive SQL DDL (DROP/TRUNCATE)"),
    (r"\brm\s+-[a-zA-Z]*r[a-zA-Z]*f[a-zA-Z]*\s+(/|\*|~|\$HOME)(\s|$|\"|')", "destructive rm -rf root/home"),
    (r"\brm\s+-[a-zA-Z]*f[a-zA-Z]*r[a-zA-Z]*\s+(/|\*|~|\$HOME)(\s|$|\"|')", "destructive rm -fr root/home"),
    (
        r"\b(Remove-Item|ri|del|rmdir)\b[^\r\n;|&]*([A-Za-z]:\\(\s|$|\"|')|\$HOME|\$env:USERPROFILE|\b\.git\b)",
        "destructive root/home/.git deletion",
    ),
    (
        r"\b(curl|wget|Invoke-WebRequest|Invoke-RestMethod|iwr|irm)\b[^\r\n;|&]*(\.env\b|oauth_creds\.json|id_rsa|credentials\.json|\.pem\b)",
        "potential credential exfiltration",
    ),
]

TEST_FILE_RE = re.compile(
    r"(Tests?\.(cs|kt|java)|(\.test|\.spec)\.(ts|tsx|js|jsx)|(^|[\\/])test_[^\\/]+\.py)$",
    re.IGNORECASE,
)

TEST_SKIP_RE = re.compile(
    r"(\[(?:Fact|Theory)\s*\([^\]]*\bSkip\s*=|\bSkip\s*=\s*\"|@Disabled\b|\b(?:it|test|describe)\.skip\s*\(|@pytest\.mark\.skip\b)",
    re.IGNORECASE,
)


def utc_now_iso() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%f")[:-3] + "Z"


def normalize_command(command: str) -> str:
    return " ".join(command.strip().split())


def command_hash(command: str) -> str:
    return hashlib.sha256(normalize_command(command).encode("utf-8")).hexdigest()[:16]


def resolve_state_dir() -> Path:
    plugin_data = os.environ.get("PLUGIN_DATA", "").strip()
    if plugin_data:
        path = Path(plugin_data)
    else:
        path = Path.home() / ".gemini" / "antigravity" / "goal-harness-state"
    path.mkdir(parents=True, exist_ok=True)
    return path


def sanitize_id(value: str) -> str:
    cleaned = re.sub(r"[^a-zA-Z0-9._-]", "_", value or "default")
    return cleaned[:80] or "default"


def state_file_path(conversation_id: str) -> Path:
    return resolve_state_dir() / f"state_{sanitize_id(conversation_id)}.json"


def load_state(conversation_id: str) -> dict[str, Any]:
    path = state_file_path(conversation_id)
    if not path.is_file():
        return {"consecutiveErrors": 0, "cmdFailures": {}, "lastError": ""}
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        if isinstance(data, dict):
            data.setdefault("consecutiveErrors", 0)
            data.setdefault("cmdFailures", {})
            data.setdefault("lastError", "")
            return data
    except (OSError, json.JSONDecodeError):
        pass
    return {"consecutiveErrors": 0, "cmdFailures": {}, "lastError": ""}


def save_state(conversation_id: str, state: dict[str, Any]) -> None:
    path = state_file_path(conversation_id)
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(state, ensure_ascii=False, indent=2), encoding="utf-8")
    os.replace(tmp, path)


def resolve_workspace(payload: dict[str, Any]) -> Path | None:
    cwd = payload.get("cwd")
    if isinstance(cwd, str) and cwd.strip():
        candidate = Path(cwd.strip())
        if candidate.exists():
            return candidate
    ws_list = payload.get("workspacePaths")
    if isinstance(ws_list, list):
        for item in ws_list:
            if isinstance(item, str) and item.strip():
                candidate = Path(item.strip())
                if candidate.exists():
                    return candidate
    return None


def ledger_path_for(workspace: Path) -> Path:
    return workspace / ".agents" / "goal-ledger.json"


def load_ledger(workspace: Path | None) -> tuple[Path | None, dict[str, Any] | None]:
    if workspace is None:
        return None, None
    path = ledger_path_for(workspace)
    if not path.is_file():
        return path, None
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        if isinstance(data, dict):
            return path, data
    except (OSError, json.JSONDecodeError):
        pass
    return path, None


def save_ledger(path: Path, ledger: dict[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(ledger, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    os.replace(tmp, path)


def extract_written_text(tool_name: str, args: dict[str, Any]) -> str:
    if tool_name == "write_file":
        content = args.get("Content")
        return content if isinstance(content, str) else ""
    if tool_name == "edit_file":
        chunks: list[str] = []
        replacement = args.get("Replacement")
        if isinstance(replacement, str):
            chunks.append(replacement)
        edits = args.get("Edits")
        if isinstance(edits, list):
            for edit in edits:
                if isinstance(edit, dict) and isinstance(edit.get("Replacement"), str):
                    chunks.append(edit["Replacement"])
        return "\n".join(chunks)
    return ""


def handle_pre_tool_use(payload: dict[str, Any]) -> dict[str, Any]:
    tool_call = payload.get("toolCall") or {}
    tool_name = str(tool_call.get("name") or "")
    args = tool_call.get("args") or {}
    conv_id = str(payload.get("conversationId") or "default")

    if tool_name == "run_command":
        cmd = str(args.get("CommandLine") or "")
        for pattern, label in DESTRUCTIVE_COMMAND_RULES:
            if re.search(pattern, cmd, re.IGNORECASE):
                return {
                    "decision": "deny",
                    "reason": (
                        f"[Goal Harness PreToolUse Firewall] 파괴적/위험 명령 패턴({label})이 감지되어 실행을 차단했습니다. "
                        "안전한 대안(읽기 전용 확인, 새 커밋, 워크스페이스 내부 경로)을 사용하세요."
                    ),
                }

        if cmd.strip():
            state = load_state(conv_id)
            sig = command_hash(cmd)
            failures = int(state.get("cmdFailures", {}).get(sig, 0))
            if failures >= DEFAULT_MAX_IDENTICAL_FAILURES:
                return {
                    "decision": "deny",
                    "reason": (
                        f"[Goal Harness Circuit Breaker] 동일한 명령이 {failures}회 연속 실패하여 재실행을 차단했습니다. "
                        "같은 명령을 반복하지 말고 실패 원인을 진단하거나 knowledge MCP(recall)를 조회해 다른 접근법을 선택하세요."
                    ),
                }

        return {"decision": "allow"}

    if tool_name in ("write_file", "edit_file"):
        workspace = resolve_workspace(payload)
        _, ledger = load_ledger(workspace)
        if ledger and ledger.get("status") == "active":
            target_path = str(args.get("Path") or "")
            if TEST_FILE_RE.search(target_path):
                written = extract_written_text(tool_name, args)
                if TEST_SKIP_RE.search(written):
                    return {
                        "decision": "deny",
                        "reason": (
                            "[Goal Harness Anti-Skip Gate] 활성 /goal 실행 중 테스트 파일에 Skip/@Disabled/.skip 삽입이 차단되었습니다. "
                            "테스트를 비활성화하지 말고 실제 원인 코드를 수정하세요."
                        ),
                    }
        return {"decision": "allow"}

    return {"decision": "allow"}


def handle_post_tool_use(payload: dict[str, Any]) -> dict[str, Any]:
    tool_call = payload.get("toolCall") or {}
    tool_name = str(tool_call.get("name") or "")
    if tool_name != "run_command":
        return {}

    conv_id = str(payload.get("conversationId") or "default")
    args = tool_call.get("args") or {}
    cmd = str(args.get("CommandLine") or "")
    error = str(payload.get("error") or "").strip()

    state = load_state(conv_id)
    cmd_failures: dict[str, int] = dict(state.get("cmdFailures") or {})
    sig = command_hash(cmd) if cmd.strip() else ""

    if error:
        state["consecutiveErrors"] = int(state.get("consecutiveErrors", 0)) + 1
        state["lastError"] = error[:300]
        if sig:
            cmd_failures[sig] = int(cmd_failures.get(sig, 0)) + 1
    else:
        state["consecutiveErrors"] = 0
        state["lastError"] = ""
        if sig and sig in cmd_failures:
            del cmd_failures[sig]

    state["cmdFailures"] = cmd_failures
    state["updatedAt"] = utc_now_iso()
    save_state(conv_id, state)
    return {}


def handle_pre_invocation(payload: dict[str, Any]) -> dict[str, Any]:
    conv_id = str(payload.get("conversationId") or "default")
    invocation_num = int(payload.get("invocationNum") or 0)
    workspace = resolve_workspace(payload)
    _, ledger = load_ledger(workspace)

    max_invocations = int((ledger or {}).get("maxInvocationsPerTurn", DEFAULT_MAX_INVOCATIONS_PER_TURN))
    max_errors = int((ledger or {}).get("maxConsecutiveErrors", DEFAULT_MAX_CONSECUTIVE_ERRORS))

    state = load_state(conv_id)
    consecutive_errors = int(state.get("consecutiveErrors", 0))

    if consecutive_errors >= max_errors or invocation_num >= max_invocations:
        reason = (
            f"연속 도구 오류 {consecutive_errors}회(한도 {max_errors})"
            if consecutive_errors >= max_errors
            else f"단일 턴 모델 호출 {invocation_num}회(한도 {max_invocations})"
        )
        state["consecutiveErrors"] = 0
        state["updatedAt"] = utc_now_iso()
        save_state(conv_id, state)
        return {
            "injectSteps": [
                {
                    "errorMessage": {
                        "userMessage": (
                            f"[Goal Harness Circuit Breaker] {reason} 도달로 무제한 루프와 토큰 폭주를 방지하기 위해 "
                            "자율 실행을 안전 정지했습니다. 상태를 점검한 뒤 이어서 지시해 주세요."
                        )
                    }
                }
            ],
            "terminationBehavior": "terminate",
        }

    return {}


def check_git_conflicts(workspace: Path) -> str | None:
    if not (workspace / ".git").exists():
        return None
    try:
        proc = subprocess.run(
            ["git", "status", "--porcelain"],
            cwd=str(workspace),
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            timeout=5,
            check=False,
        )
        if proc.returncode != 0:
            return None
        conflicts = [
            line.strip()
            for line in proc.stdout.decode("utf-8", "replace").splitlines()
            if line[:2] in ("UU", "AA", "DD", "AU", "UA", "DU", "UD")
        ]
        if conflicts:
            return ", ".join(conflicts[:5])
    except (OSError, subprocess.SubprocessError):
        return None
    return None


def handle_stop(payload: dict[str, Any]) -> dict[str, Any]:
    if not payload.get("fullyIdle", True):
        return {}
    if str(payload.get("terminationReason") or "") != "NO_TOOL_CALL":
        return {}
    if int(payload.get("executionNum") or 0) >= DEFAULT_MAX_STOP_CONTINUATIONS:
        return {}

    workspace = resolve_workspace(payload)
    ledger_path, ledger = load_ledger(workspace)
    if not ledger_path or not ledger or ledger.get("status") != "active":
        return {}

    slices = ledger.get("slices") or []
    pending = [
        f"{s.get('id', '?')}: {s.get('title', '')}".strip()
        for s in slices
        if isinstance(s, dict) and not s.get("passes", False)
    ]
    if pending:
        return {
            "decision": "continue",
            "reason": (
                "[Goal Harness Stop Gate] .agents/goal-ledger.json에 미완료 슬라이스가 남아 있습니다: "
                + "; ".join(pending)
                + ". 각 슬라이스를 서브에이전트 TDD로 검증하고 pass-slice로 완료 기록한 뒤 종료하세요."
            ),
        }

    assert workspace is not None
    conflicts = check_git_conflicts(workspace)
    if conflicts:
        return {
            "decision": "continue",
            "reason": f"[Goal Harness Stop Gate] Git 병합 충돌 파일이 남아 있습니다: {conflicts}",
        }

    verify_cmd = str(ledger.get("verifyCommand") or "").strip()
    if verify_cmd:
        try:
            proc = subprocess.run(
                verify_cmd,
                cwd=str(workspace),
                shell=True,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                timeout=VERIFY_TIMEOUT_SECONDS,
                check=False,
            )
            if proc.returncode != 0:
                combined = (
                    proc.stdout.decode("utf-8", "replace")
                    + "\n"
                    + proc.stderr.decode("utf-8", "replace")
                ).strip()
                tail = combined[-600:] if len(combined) > 600 else combined
                return {
                    "decision": "continue",
                    "reason": (
                        f"[Goal Harness Stop Gate] 최종 검증 명령({verify_cmd})이 실패했습니다 (exit {proc.returncode}).\n"
                        f"{tail}\n실패 원인을 수정하고 다시 검증한 뒤 종료하세요."
                    ),
                }
        except subprocess.TimeoutExpired:
            return {
                "decision": "continue",
                "reason": (
                    f"[Goal Harness Stop Gate] 최종 검증 명령({verify_cmd})이 {VERIFY_TIMEOUT_SECONDS}초 내에 "
                    "완료되지 않아 타임아웃되었습니다. 빠른 검증 명령으로 조정하거나 테스트 지연을 해결하세요."
                ),
            }

    ledger["status"] = "completed"
    ledger["verifiedAt"] = utc_now_iso()
    save_ledger(ledger_path, ledger)
    return {}


def run_hook_mode() -> int:
    raw = sys.stdin.buffer.read().decode("utf-8-sig", errors="replace").strip()
    if not raw:
        payload: dict[str, Any] = {}
    else:
        try:
            payload = json.loads(raw)
            if not isinstance(payload, dict):
                payload = {}
        except json.JSONDecodeError:
            payload = {}

    event = str(payload.get("hookEventName") or "")
    try:
        if event == "PreToolUse":
            response = handle_pre_tool_use(payload)
        elif event == "PostToolUse":
            response = handle_post_tool_use(payload)
        elif event == "PreInvocation":
            response = handle_pre_invocation(payload)
        elif event == "Stop":
            response = handle_stop(payload)
        else:
            response = {}
    except Exception:
        response = {"decision": "allow"} if event == "PreToolUse" else {}

    sys.stdout.buffer.write((json.dumps(response, ensure_ascii=False) + "\n").encode("utf-8"))
    sys.stdout.buffer.flush()
    return 0


def run_cli_mode(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(prog="goal_guard.py", description="Solo Goal Harness Ledger CLI")
    sub = parser.add_subparsers(dest="command", required=True)

    p_init = sub.add_parser("init", help="Initialize .agents/goal-ledger.json")
    p_init.add_argument("--workspace", required=True)
    p_init.add_argument("--goal", required=True)
    p_init.add_argument("--verify", default="")
    p_init.add_argument("--slices", nargs="+", required=True)
    p_init.add_argument("--max-invocations", type=int, default=DEFAULT_MAX_INVOCATIONS_PER_TURN)
    p_init.add_argument("--max-errors", type=int, default=DEFAULT_MAX_CONSECUTIVE_ERRORS)

    p_pass = sub.add_parser("pass-slice", help="Mark a slice as verified and passed")
    p_pass.add_argument("--workspace", required=True)
    p_pass.add_argument("--id", required=True)
    p_pass.add_argument("--commit", default="")
    p_pass.add_argument("--notes", default="")

    p_status = sub.add_parser("status", help="Print compact goal-ledger status")
    p_status.add_argument("--workspace", required=True)

    p_cancel = sub.add_parser("cancel", help="Cancel the active goal ledger")
    p_cancel.add_argument("--workspace", required=True)

    ns = parser.parse_args(argv)
    ws = Path(ns.workspace).resolve()
    lpath = ledger_path_for(ws)

    if ns.command == "init":
        slices = [
            {
                "id": f"S{idx}",
                "title": title,
                "passes": False,
                "commitSha": None,
                "notes": None,
                "passedAt": None,
            }
            for idx, title in enumerate(ns.slices, start=1)
        ]
        ledger = {
            "version": 1,
            "goal": ns.goal,
            "status": "active",
            "verifyCommand": ns.verify,
            "maxInvocationsPerTurn": ns.max_invocations,
            "maxConsecutiveErrors": ns.max_errors,
            "createdAt": utc_now_iso(),
            "verifiedAt": None,
            "slices": slices,
        }
        save_ledger(lpath, ledger)
        sys.stdout.buffer.write(
            f"[goal-ledger] initialized {len(slices)} slices at {lpath}\n".encode("utf-8")
        )
        return 0

    _, ledger = load_ledger(ws)
    if not ledger:
        sys.stderr.buffer.write(f"[goal-ledger] not found at {lpath}\n".encode("utf-8"))
        return 1

    if ns.command == "pass-slice":
        found = False
        for sl in ledger.get("slices") or []:
            if isinstance(sl, dict) and str(sl.get("id", "")).upper() == ns.id.upper():
                sl["passes"] = True
                sl["commitSha"] = ns.commit or sl.get("commitSha")
                sl["notes"] = ns.notes or sl.get("notes")
                sl["passedAt"] = utc_now_iso()
                found = True
                break
        if not found:
            sys.stderr.buffer.write(f"[goal-ledger] slice '{ns.id}' not found\n".encode("utf-8"))
            return 1
        save_ledger(lpath, ledger)
        sys.stdout.buffer.write(f"[goal-ledger] marked {ns.id} as passed\n".encode("utf-8"))
        return 0

    if ns.command == "status":
        slices = ledger.get("slices") or []
        done = sum(1 for s in slices if isinstance(s, dict) and s.get("passes"))
        lines = [
            f"Goal   : {ledger.get('goal')}",
            f"Status : {ledger.get('status')} ({done}/{len(slices)} slices passed)",
            f"Verify : {ledger.get('verifyCommand') or '(none)'}",
        ]
        for s in slices:
            mark = "PASS" if s.get("passes") else "TODO"
            sha = f" [{s['commitSha']}]" if s.get("commitSha") else ""
            lines.append(f"  - [{mark}] {s.get('id')}: {s.get('title')}{sha}")
        sys.stdout.buffer.write(("\n".join(lines) + "\n").encode("utf-8"))
        return 0

    if ns.command == "cancel":
        ledger["status"] = "cancelled"
        ledger["cancelledAt"] = utc_now_iso()
        save_ledger(lpath, ledger)
        sys.stdout.buffer.write(f"[goal-ledger] cancelled at {lpath}\n".encode("utf-8"))
        return 0

    return 1


def main() -> int:
    if len(sys.argv) > 1 and sys.argv[1] in ("init", "pass-slice", "status", "cancel"):
        return run_cli_mode(sys.argv[1:])
    return run_hook_mode()


if __name__ == "__main__":
    raise SystemExit(main())
