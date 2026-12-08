#!/usr/bin/env python3
"""
Solo Goal Harness v2.0.0 — Universal Deterministic Hook Engine & Ledger CLI.

Supports Antigravity (camelCase protojson), Claude Code / Gemini CLI / Codex (snake_case):
  - SessionStart : Compaction-proof lightweight pointer when .agents/goal-ledger.json is active (0 tokens when idle).
  - PreToolUse   : Context-aware destructive command firewall (interactive=force_ask/ask, active /goal=deny),
                   outside-workspace write guard, repeated failing command circuit breaker,
                   and active-goal test-skip (Verifier Theater) prevention.
  - PostToolUse  : Consecutive error & command-signature failure telemetry.
  - PreInvocation: Hard runaway invocation & consecutive error circuit breaker (zero prompt bloat).
  - Stop         : Session-isolated (ownerSessionId) deterministic slice & verifyCommand exit gate.
  - CLI          : init | pass-slice | status | cancel | config.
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

PRESETS: dict[str, dict[str, Any]] = {
    "balanced": {
        "preset": "balanced",
        "destructiveInGoal": "deny",
        "destructiveInteractive": "force_ask",
        "outsideWriteInGoal": "force_ask",
        "outsideWriteInteractive": "allow",
        "antiTestSkip": "deny",
        "stopVerify": True,
        "maxIdenticalFailures": 3,
        "maxConsecutiveErrors": 8,
        "maxInvocationsPerTurn": 60,
        "maxStopContinuations": 3,
        "verifyTimeoutSeconds": 22,
    },
    "strict": {
        "preset": "strict",
        "destructiveInGoal": "deny",
        "destructiveInteractive": "deny",
        "outsideWriteInGoal": "deny",
        "outsideWriteInteractive": "force_ask",
        "antiTestSkip": "deny",
        "stopVerify": True,
        "maxIdenticalFailures": 2,
        "maxConsecutiveErrors": 5,
        "maxInvocationsPerTurn": 45,
        "maxStopContinuations": 3,
        "verifyTimeoutSeconds": 22,
    },
    "permissive": {
        "preset": "permissive",
        "destructiveInGoal": "force_ask",
        "destructiveInteractive": "force_ask",
        "outsideWriteInGoal": "allow",
        "outsideWriteInteractive": "allow",
        "antiTestSkip": "off",
        "stopVerify": True,
        "maxIdenticalFailures": 5,
        "maxConsecutiveErrors": 12,
        "maxInvocationsPerTurn": 100,
        "maxStopContinuations": 2,
        "verifyTimeoutSeconds": 22,
    },
}

OPTION_VALIDATORS: dict[str, tuple[str, tuple[str, ...] | None]] = {
    "destructiveInGoal": ("enum", ("deny", "force_ask", "off")),
    "destructiveInteractive": ("enum", ("deny", "force_ask", "off")),
    "outsideWriteInGoal": ("enum", ("deny", "force_ask", "allow")),
    "outsideWriteInteractive": ("enum", ("deny", "force_ask", "allow")),
    "antiTestSkip": ("enum", ("deny", "force_ask", "off")),
    "stopVerify": ("bool", None),
    "maxIdenticalFailures": ("int", None),
    "maxConsecutiveErrors": ("int", None),
    "maxInvocationsPerTurn": ("int", None),
    "maxStopContinuations": ("int", None),
    "verifyTimeoutSeconds": ("int", None),
}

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


def config_file_path() -> Path:
    return resolve_state_dir() / "config.json"


def load_global_config() -> dict[str, Any]:
    path = config_file_path()
    if not path.is_file():
        return {}
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        return data if isinstance(data, dict) else {}
    except (OSError, json.JSONDecodeError):
        return {}


def save_global_config(cfg: dict[str, Any]) -> None:
    path = config_file_path()
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(cfg, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    os.replace(tmp, path)


def apply_overlay(base: dict[str, Any], overlay: dict[str, Any]) -> dict[str, Any]:
    preset_name = overlay.get("preset")
    if isinstance(preset_name, str) and preset_name in PRESETS:
        base = dict(PRESETS[preset_name])
    for key, val in overlay.items():
        if key == "preset":
            continue
        if key in OPTION_VALIDATORS and val is not None:
            base[key] = val
    return base


def load_effective_options(ledger: dict[str, Any] | None) -> dict[str, Any]:
    opts = dict(PRESETS["balanced"])
    global_cfg = load_global_config()
    if global_cfg:
        opts = apply_overlay(opts, global_cfg)

    if isinstance(ledger, dict):
        if "maxInvocationsPerTurn" in ledger and ledger["maxInvocationsPerTurn"] is not None:
            opts["maxInvocationsPerTurn"] = int(ledger["maxInvocationsPerTurn"])
        if "maxConsecutiveErrors" in ledger and ledger["maxConsecutiveErrors"] is not None:
            opts["maxConsecutiveErrors"] = int(ledger["maxConsecutiveErrors"])
        ledger_opts = ledger.get("options")
        if isinstance(ledger_opts, dict):
            opts = apply_overlay(opts, ledger_opts)

    return opts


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


def detect_harness(payload: dict[str, Any]) -> str:
    if "hook_event_name" in payload or "tool_name" in payload or "tool_input" in payload:
        return "claude"
    return "antigravity"


def get_event_name(payload: dict[str, Any]) -> str:
    return str(payload.get("hookEventName") or payload.get("hook_event_name") or "")


def get_session_id(payload: dict[str, Any]) -> str:
    return str(payload.get("conversationId") or payload.get("session_id") or "")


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


def is_allowed_write_path(target_path: str, payload: dict[str, Any]) -> bool:
    if not target_path or not target_path.strip():
        return True
    try:
        target_norm = os.path.normcase(str(Path(target_path.strip()).resolve()))
    except OSError:
        return True

    roots: list[str] = []
    cwd = payload.get("cwd")
    if isinstance(cwd, str) and cwd.strip():
        roots.append(cwd.strip())
    ws_list = payload.get("workspacePaths")
    if isinstance(ws_list, list):
        for item in ws_list:
            if isinstance(item, str) and item.strip():
                roots.append(item.strip())
    art_dir = payload.get("artifactDirectoryPath")
    if isinstance(art_dir, str) and art_dir.strip():
        roots.append(art_dir.strip())
    roots.append(str(Path.home() / ".knowledge-mcp"))

    for root in roots:
        try:
            root_norm = os.path.normcase(str(Path(root).resolve())).rstrip("\\/")
        except OSError:
            continue
        if target_norm == root_norm or target_norm.startswith(root_norm + os.sep):
            return True

    return False


def parse_tool_invocation(payload: dict[str, Any], harness: str) -> tuple[str, str, str, str]:
    """Return normalized (kind, command, file_path, written_text)."""
    if harness == "claude":
        tname = str(payload.get("tool_name") or "")
        tinput = payload.get("tool_input") or {}
        if tname in ("Bash", "run_command"):
            return "shell", str(tinput.get("command") or ""), "", ""
        if tname in ("Write", "Edit", "MultiEdit"):
            fp = str(tinput.get("file_path") or tinput.get("path") or "")
            chunks: list[str] = []
            for k in ("content", "new_string"):
                v = tinput.get(k)
                if isinstance(v, str):
                    chunks.append(v)
            edits = tinput.get("edits")
            if isinstance(edits, list):
                for ed in edits:
                    if isinstance(ed, dict) and isinstance(ed.get("new_string"), str):
                        chunks.append(ed["new_string"])
            return "write", "", fp, "\n".join(chunks)
        return "other", "", "", ""

    tc = payload.get("toolCall") or {}
    tname = str(tc.get("name") or "")
    args = tc.get("args") or {}
    if tname == "run_command":
        return "shell", str(args.get("CommandLine") or ""), "", ""
    if tname in ("write_file", "edit_file"):
        fp = str(args.get("Path") or "")
        chunks = []
        for k in ("Content", "Replacement"):
            v = args.get(k)
            if isinstance(v, str):
                chunks.append(v)
        edits = args.get("Edits")
        if isinstance(edits, list):
            for ed in edits:
                if isinstance(ed, dict) and isinstance(ed.get("Replacement"), str):
                    chunks.append(ed["Replacement"])
        return "write", "", fp, "\n".join(chunks)
    return "other", "", "", ""


def format_pretool_response(harness: str, decision: str, reason: str = "") -> dict[str, Any]:
    if harness == "claude":
        if decision == "allow":
            return {}
        cc_decision = "ask" if decision == "force_ask" else decision
        return {
            "hookSpecificOutput": {
                "hookEventName": "PreToolUse",
                "permissionDecision": cc_decision,
                "permissionDecisionReason": reason,
            }
        }
    if decision == "allow":
        return {"decision": "allow"}
    return {"decision": decision, "reason": reason}


def handle_session_start(payload: dict[str, Any], harness: str) -> dict[str, Any]:
    workspace = resolve_workspace(payload)
    _, ledger = load_ledger(workspace)
    if not ledger or ledger.get("status") != "active":
        return {}

    slices = ledger.get("slices") or []
    pending = [
        f"{s.get('id', '?')}: {s.get('title', '')}".strip()
        for s in slices
        if isinstance(s, dict) and not s.get("passes", False)
    ]
    next_slice = pending[0] if pending else "(all slices passed — run final verify)"
    done = len(slices) - len(pending)
    pointer = (
        f"[Solo Goal Harness] Active goal: {ledger.get('goal')} ({done}/{len(slices)} passed). "
        f"Next slice: {next_slice}. Call knowledge MCP `get_project_context` to restore active checkpoint and gotchas."
    )
    if harness == "claude":
        return {
            "hookSpecificOutput": {
                "hookEventName": "SessionStart",
                "additionalContext": pointer,
            }
        }
    return {
        "injectSteps": [
            {
                "systemMessage": {
                    "systemMessage": pointer,
                }
            }
        ]
    }


def handle_pre_tool_use(payload: dict[str, Any], harness: str) -> dict[str, Any]:
    kind, cmd, target_path, written = parse_tool_invocation(payload, harness)
    conv_id = get_session_id(payload) or "default"

    workspace = resolve_workspace(payload)
    _, ledger = load_ledger(workspace)
    goal_active = bool(ledger and ledger.get("status") == "active")
    opts = load_effective_options(ledger)

    if kind == "shell":
        destructive_action = str(opts["destructiveInGoal"] if goal_active else opts["destructiveInteractive"])
        if destructive_action != "off":
            for pattern, label in DESTRUCTIVE_COMMAND_RULES:
                if re.search(pattern, cmd, re.IGNORECASE):
                    mode_label = "활성 /goal 자율 실행" if goal_active else "대화형 세션"
                    hint = (
                        "안전한 대안을 사용하세요."
                        if destructive_action == "deny"
                        else "의도한 작업이라면 승인 버튼으로 바로 진행할 수 있습니다."
                    )
                    return format_pretool_response(
                        harness,
                        destructive_action,
                        f"[Goal Harness PreToolUse Firewall] {mode_label} 중 위험 명령 패턴({label})이 감지되었습니다. {hint}",
                    )

        max_identical = int(opts.get("maxIdenticalFailures", 3))
        if max_identical > 0 and cmd.strip():
            state = load_state(conv_id)
            sig = command_hash(cmd)
            failures = int(state.get("cmdFailures", {}).get(sig, 0))
            if failures >= max_identical:
                return format_pretool_response(
                    harness,
                    "deny",
                    (
                        f"[Goal Harness Circuit Breaker] 동일한 명령이 {failures}회 연속 실패하여 재실행을 차단했습니다. "
                        "같은 명령을 반복하지 말고 실패 원인을 진단하거나 knowledge MCP(recall)를 조회해 다른 접근법을 선택하세요."
                    ),
                )

        return format_pretool_response(harness, "allow")

    if kind == "write":
        outside_action = str(opts["outsideWriteInGoal"] if goal_active else opts["outsideWriteInteractive"])
        if outside_action != "allow" and not is_allowed_write_path(target_path, payload):
            return format_pretool_response(
                harness,
                outside_action,
                f"[Goal Harness Workspace Boundary] 워크스페이스 및 아티팩트 폴더 외부 경로 쓰기가 감지되었습니다: {target_path}",
            )

        anti_skip_action = str(opts.get("antiTestSkip", "deny"))
        if goal_active and anti_skip_action != "off" and TEST_FILE_RE.search(target_path):
            if TEST_SKIP_RE.search(written):
                return format_pretool_response(
                    harness,
                    anti_skip_action,
                    (
                        "[Goal Harness Anti-Skip Gate] 활성 /goal 실행 중 테스트 파일에 Skip/@Disabled/.skip 삽입이 감지되었습니다. "
                        "테스트를 비활성화하지 말고 실제 원인 코드를 수정하세요."
                    ),
                )

        return format_pretool_response(harness, "allow")

    return format_pretool_response(harness, "allow")


def handle_post_tool_use(payload: dict[str, Any], harness: str) -> dict[str, Any]:
    kind, cmd, _, _ = parse_tool_invocation(payload, harness)
    if kind != "shell":
        return {}

    conv_id = get_session_id(payload) or "default"
    if harness == "claude":
        resp = payload.get("tool_response")
        is_err = False
        err_text = ""
        if isinstance(resp, dict):
            is_err = bool(resp.get("is_error")) or int(resp.get("exit_code") or 0) != 0
            err_text = str(resp.get("stderr") or resp.get("error") or "")
        error = err_text.strip() if is_err else ""
    else:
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
    conv_id = get_session_id(payload) or "default"
    invocation_num = int(payload.get("invocationNum") or 0)
    workspace = resolve_workspace(payload)
    _, ledger = load_ledger(workspace)
    opts = load_effective_options(ledger)

    max_invocations = int(opts.get("maxInvocationsPerTurn", 60))
    max_errors = int(opts.get("maxConsecutiveErrors", 8))

    state = load_state(conv_id)
    consecutive_errors = int(state.get("consecutiveErrors", 0))

    hit_errors = max_errors > 0 and consecutive_errors >= max_errors
    hit_invocations = max_invocations > 0 and invocation_num >= max_invocations

    if hit_errors or hit_invocations:
        reason = (
            f"연속 도구 오류 {consecutive_errors}회(한도 {max_errors})"
            if hit_errors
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


def handle_stop(payload: dict[str, Any], harness: str) -> dict[str, Any]:
    if harness == "antigravity":
        if not payload.get("fullyIdle", True):
            return {}
        if str(payload.get("terminationReason") or "") != "NO_TOOL_CALL":
            return {}
    else:
        if bool(payload.get("stop_hook_active", False)):
            return {}

    workspace = resolve_workspace(payload)
    ledger_path, ledger = load_ledger(workspace)
    if not ledger_path or not ledger or ledger.get("status") != "active":
        return {}

    # Session isolation: never trap subagent workers or parallel chats in the same repo
    owner_session = str(ledger.get("ownerSessionId") or "").strip()
    incoming_session = get_session_id(payload).strip()
    if owner_session and incoming_session and owner_session != incoming_session:
        return {}

    opts = load_effective_options(ledger)
    if not bool(opts.get("stopVerify", True)):
        return {}

    max_continuations = int(opts.get("maxStopContinuations", 3))
    if max_continuations <= 0 or int(payload.get("executionNum") or 0) >= max_continuations:
        return {}

    continue_decision = "continue" if harness == "antigravity" else "block"

    slices = ledger.get("slices") or []
    pending = [
        f"{s.get('id', '?')}: {s.get('title', '')}".strip()
        for s in slices
        if isinstance(s, dict) and not s.get("passes", False)
    ]
    if pending:
        return {
            "decision": continue_decision,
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
            "decision": continue_decision,
            "reason": f"[Goal Harness Stop Gate] Git 병합 충돌 파일이 남아 있습니다: {conflicts}",
        }

    verify_cmd = str(ledger.get("verifyCommand") or "").strip()
    verify_timeout = max(5, int(opts.get("verifyTimeoutSeconds", 22)))
    if verify_cmd:
        try:
            proc = subprocess.run(
                verify_cmd,
                cwd=str(workspace),
                shell=True,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                timeout=verify_timeout,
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
                    "decision": continue_decision,
                    "reason": (
                        f"[Goal Harness Stop Gate] 최종 검증 명령({verify_cmd})이 실패했습니다 (exit {proc.returncode}).\n"
                        f"{tail}\n실패 원인을 수정하고 다시 검증한 뒤 종료하세요."
                    ),
                }
        except subprocess.TimeoutExpired:
            return {
                "decision": continue_decision,
                "reason": (
                    f"[Goal Harness Stop Gate] 최종 검증 명령({verify_cmd})이 {verify_timeout}초 내에 "
                    "완료되지 않아 타임아웃되었습니다. 빠른 검증 명령으로 조정하거나 테스트 지연을 해결하세요."
                ),
            }

    ledger["status"] = "completed"
    ledger["verifiedAt"] = utc_now_iso()
    save_ledger(ledger_path, ledger)
    return {}


def parse_option_assignment(expr: str) -> tuple[str, Any]:
    if "=" not in expr:
        raise ValueError(f"Expected key=value, got '{expr}'")
    key, raw_val = expr.split("=", 1)
    key = key.strip()
    raw_val = raw_val.strip()
    if key not in OPTION_VALIDATORS:
        allowed = ", ".join(sorted(OPTION_VALIDATORS))
        raise ValueError(f"Unknown option '{key}'. Allowed: {allowed}")

    kind, choices = OPTION_VALIDATORS[key]
    if kind == "enum":
        low = raw_val.lower()
        assert choices is not None
        if low not in choices:
            raise ValueError(f"Invalid value '{raw_val}' for '{key}'. Expected: {', '.join(choices)}")
        return key, low
    if kind == "bool":
        low = raw_val.lower()
        if low in ("true", "1", "on", "yes"):
            return key, True
        if low in ("false", "0", "off", "no"):
            return key, False
        raise ValueError(f"Invalid boolean '{raw_val}' for '{key}'. Expected true/false.")
    if kind == "int":
        val = int(raw_val)
        if val < 0:
            raise ValueError(f"Option '{key}' must be >= 0 (0 disables).")
        return key, val
    raise ValueError(f"Unsupported option kind '{kind}'")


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

    harness = detect_harness(payload)
    event = get_event_name(payload)
    try:
        if event == "SessionStart":
            response = handle_session_start(payload, harness)
        elif event == "PreToolUse":
            response = handle_pre_tool_use(payload, harness)
        elif event == "PostToolUse":
            response = handle_post_tool_use(payload, harness)
        elif event == "PreInvocation":
            response = handle_pre_invocation(payload)
        elif event == "Stop":
            response = handle_stop(payload, harness)
        else:
            response = {}
    except Exception:
        response = format_pretool_response(harness, "allow") if event == "PreToolUse" else {}

    sys.stdout.buffer.write((json.dumps(response, ensure_ascii=False) + "\n").encode("utf-8"))
    sys.stdout.buffer.flush()
    return 0


def run_cli_mode(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(prog="goal_guard.py", description="Solo Goal Harness Ledger & Policy CLI")
    sub = parser.add_subparsers(dest="command", required=True)

    p_init = sub.add_parser("init", help="Initialize .agents/goal-ledger.json")
    p_init.add_argument("--workspace", required=True)
    p_init.add_argument("--goal", required=True)
    p_init.add_argument("--verify", default="")
    p_init.add_argument("--slices", nargs="+", required=True)
    p_init.add_argument("--session-id", default="", help="Bind Stop gate strictly to orchestrator session ID")
    p_init.add_argument("--preset", choices=sorted(PRESETS), default=None)
    p_init.add_argument("--destructive-goal", choices=("deny", "force_ask", "off"), default=None)
    p_init.add_argument("--outside-write-goal", choices=("deny", "force_ask", "allow"), default=None)
    p_init.add_argument("--anti-test-skip", choices=("deny", "force_ask", "off"), default=None)
    p_init.add_argument("--no-stop-verify", action="store_true")
    p_init.add_argument("--max-invocations", type=int, default=None)
    p_init.add_argument("--max-errors", type=int, default=None)

    p_pass = sub.add_parser("pass-slice", help="Mark a slice as verified and passed")
    p_pass.add_argument("--workspace", required=True)
    p_pass.add_argument("--id", required=True)
    p_pass.add_argument("--commit", default="")
    p_pass.add_argument("--notes", default="")

    p_status = sub.add_parser("status", help="Print compact goal-ledger status")
    p_status.add_argument("--workspace", required=True)

    p_cancel = sub.add_parser("cancel", help="Cancel the active goal ledger")
    p_cancel.add_argument("--workspace", required=True)

    p_cfg = sub.add_parser("config", help="View or configure global policy presets and options")
    p_cfg.add_argument("--show", action="store_true")
    p_cfg.add_argument("--workspace", default="")
    p_cfg.add_argument("--preset", choices=sorted(PRESETS), default=None)
    p_cfg.add_argument("--set", nargs="+", dest="assignments", default=None)
    p_cfg.add_argument("--reset", action="store_true")

    ns = parser.parse_args(argv)

    if ns.command == "config":
        if ns.reset:
            cfg_path = config_file_path()
            if cfg_path.exists():
                cfg_path.unlink()
            sys.stdout.buffer.write(b"[goal-harness] reset global config to 'balanced' defaults\n")
            return 0

        cfg = load_global_config()
        changed = False
        if ns.preset:
            cfg = {"preset": ns.preset}
            changed = True
        if ns.assignments:
            for expr in ns.assignments:
                try:
                    k, v = parse_option_assignment(expr)
                except ValueError as ex:
                    sys.stderr.buffer.write(f"[goal-harness] {ex}\n".encode("utf-8"))
                    return 1
                cfg[k] = v
                changed = True
        if changed:
            save_global_config(cfg)

        ws_ledger = None
        if ns.workspace:
            _, ws_ledger = load_ledger(Path(ns.workspace).resolve())
        effective = load_effective_options(ws_ledger)
        sys.stdout.buffer.write((json.dumps(effective, ensure_ascii=False, indent=2) + "\n").encode("utf-8"))
        return 0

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
        options: dict[str, Any] = {}
        if ns.preset:
            options["preset"] = ns.preset
        if ns.destructive_goal:
            options["destructiveInGoal"] = ns.destructive_goal
        if ns.outside_write_goal:
            options["outsideWriteInGoal"] = ns.outside_write_goal
        if ns.anti_test_skip:
            options["antiTestSkip"] = ns.anti_test_skip
        if ns.no_stop_verify:
            options["stopVerify"] = False
        if ns.max_invocations is not None:
            options["maxInvocationsPerTurn"] = ns.max_invocations
        if ns.max_errors is not None:
            options["maxConsecutiveErrors"] = ns.max_errors

        ledger: dict[str, Any] = {
            "version": 2,
            "goal": ns.goal,
            "status": "active",
            "verifyCommand": ns.verify,
            "ownerSessionId": ns.session_id.strip() or None,
            "createdAt": utc_now_iso(),
            "verifiedAt": None,
            "slices": slices,
        }
        if options:
            ledger["options"] = options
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
        eff = load_effective_options(ledger)
        lines = [
            f"Goal   : {ledger.get('goal')}",
            f"Status : {ledger.get('status')} ({done}/{len(slices)} slices passed)",
            f"Policy : preset={eff.get('preset')} (destructiveInGoal={eff.get('destructiveInGoal')}, outsideWriteInGoal={eff.get('outsideWriteInGoal')}, antiTestSkip={eff.get('antiTestSkip')}, stopVerify={eff.get('stopVerify')})",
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
    if len(sys.argv) > 1 and sys.argv[1] in ("init", "pass-slice", "status", "cancel", "config"):
        return run_cli_mode(sys.argv[1:])
    return run_hook_mode()


if __name__ == "__main__":
    raise SystemExit(main())
