#!/usr/bin/env python3
"""
Solo Goal Harness v2.6.0 — Universal Deterministic Hook Engine & Ledger CLI.

Supports Antigravity (camelCase protojson), Claude Code, Gemini CLI, and OpenAI Codex CLI (snake_case):
  - SessionStart         : Clock-free deterministic <=2,048 B priority-weighted <solo_goal_state> + <knowledge_session_context>
                           project memory & compaction recovery + compact user-visible systemMessage banner (0 tokens when idle).
  - PreCompact/SessionEnd: Claude Code / Gemini CLI compaction snapshot + optional detached on-device Ollama CLI summarizer (opt-in, --think=false, 0 network imports).
  - PreCompress/BeforeAgent: Gemini CLI 2-stage compaction state & memory recovery via atomic pendingCompact flag.
  - PreToolUse/BeforeTool: Context-aware destructive command firewall (interactive=force_ask/ask, active /goal=deny),
                           12-pattern static secret scan gate (never leaks matched secret in reason; apply_patch checks added lines only),
                           outside-workspace write guard, repeated failing command circuit breaker,
                           and active-goal test-skip + shell test-bypass flag prevention.
  - PostToolUse/AfterTool: Redacted error telemetry, structural openErrors auto-resolution, dirtySinceLastVerify reset.
  - PreInvocation        : Hard runaway invocation & consecutive error circuit breaker (zero prompt bloat).
  - Stop/AfterAgent      : Session-isolated (ownerSessionId) slice & verifyCommand firewall + execution gate with explicit 'incomplete' status.
  - CLI                  : init | pass-slice [--evidence] | status | cancel | config | summarize-transcript.
"""

from __future__ import annotations

import hashlib
import json
import os
import re
import signal
import subprocess
import sys
import time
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
        "secretScanInteractive": "force_ask",
        "secretScanInGoal": "deny",
        "fileContextHint": True,
        "sessionContextMode": "always",
        "sessionBanner": True,
        "localSummarizer": "off",
        "localLlmModel": "",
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
        "secretScanInteractive": "deny",
        "secretScanInGoal": "deny",
        "fileContextHint": True,
        "sessionContextMode": "always",
        "sessionBanner": True,
        "localSummarizer": "off",
        "localLlmModel": "",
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
        "secretScanInteractive": "off",
        "secretScanInGoal": "force_ask",
        "fileContextHint": False,
        "sessionContextMode": "compact-only",
        "sessionBanner": True,
        "localSummarizer": "off",
        "localLlmModel": "",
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
    "secretScanInteractive": ("enum", ("deny", "force_ask", "off")),
    "secretScanInGoal": ("enum", ("deny", "force_ask", "off")),
    "fileContextHint": ("bool", None),
    "sessionContextMode": ("enum", ("always", "compact-only", "off")),
    "sessionBanner": ("bool", None),
    "localSummarizer": ("enum", ("off", "ollama", "auto")),
    "localLlmModel": ("str", None),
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

SHELL_TEST_BYPASS_RULES: list[tuple[str, str]] = [
    (r"\bgit\s+(?:commit|push)\b[^\r\n;|&]*\s--no-verify\b", "git --no-verify"),
    (r"\bgit\s+commit\b[^\r\n;|&]*\s-n(?:\s|$)", "git commit -n (--no-verify)"),
    (r"(?:\s|^)--skip-tests\b", "--skip-tests"),
    (r"(?:\s|^)-DskipTests(?:=true)?\b", "-DskipTests"),
    (r"(?:\s|^)-Dmaven\.test\.skip(?:=true)?\b", "-Dmaven.test.skip"),
    (
        r"\bgradlew?(?:\.bat)?\b[^\r\n;|&]*(?:\s-x\s+test\b|\s--exclude-task(?:=|\s+)test\b)",
        "gradle -x test",
    ),
]

VERIFICATION_CMD_RE = re.compile(
    r"\b(?:dotnet\s+test|pytest|unittest|gradlew?(?:\.bat)?\s+[^\r\n;|&]*test|npm\s+test|pnpm\s+test|cargo\s+test|go\s+test|vitest|jest)\b",
    re.IGNORECASE,
)

SECRET_SCAN_RULES: list[tuple[re.Pattern[str], str]] = [
    (re.compile(r"AKIA[0-9A-Z]{16}"), "AWS Access Key"),
    (re.compile(r"gh[pousr]_[A-Za-z0-9]{36,}"), "GitHub Classic/OAuth Token"),
    (re.compile(r"github_pat_[A-Za-z0-9_]{60,}"), "GitHub Fine-Grained PAT"),
    (re.compile(r"sk-ant-[A-Za-z0-9_-]{20,}"), "Anthropic API Key"),
    (re.compile(r"sk-(proj-)?[A-Za-z0-9_-]{32,}"), "OpenAI API Key"),
    (re.compile(r"AIza[0-9A-Za-z_-]{35}"), "Google API Key"),
    (re.compile(r"xox[baprs]-[A-Za-z0-9-]{10,}"), "Slack Token"),
    (re.compile(r"-----BEGIN ([A-Z]+ )?PRIVATE KEY-----"), "Private Key PEM"),
    (re.compile(r"(?:sk|rk)_live_[0-9A-Za-z]{24,}"), "Stripe Live/Restricted Key"),
    (re.compile(r"hf_[A-Za-z0-9]{30,}"), "HuggingFace Token"),
    (re.compile(r"npm_[A-Za-z0-9]{36}"), "npm Access Token"),
    (
        re.compile(r"(?:postgres(?:ql)?|mysql|mongodb(?:\+srv)?|rediss?)://[^/\s:@]+:[^/\s@]{4,}@", re.IGNORECASE),
        "Database URI with Password",
    ),
]

UNSAFE_VERIFY_CMD_RULES: list[tuple[re.Pattern[str], str]] = [
    (re.compile(r"\$\(|`"), "command substitution"),
    (
        re.compile(r"\b(?:curl|wget|Invoke-WebRequest|Invoke-RestMethod|iwr|irm|nc|ncat|netcat|ssh|scp|sftp)\b", re.IGNORECASE),
        "network command in verifyCommand",
    ),
    (
        re.compile(r"\b(?:powershell|pwsh)\b[^\r\n]*\s-(?:e|enc|encodedcommand)\b", re.IGNORECASE),
        "encoded PowerShell command",
    ),
    (re.compile(r"\|\s*(?:ba|z|da)?sh\b", re.IGNORECASE), "pipe to shell"),
    (re.compile(r"(?:^|[;&|\s])(?:eval|exec)\s+", re.IGNORECASE), "dynamic eval/exec"),
]

PRIVATE_BLOCK_RE = re.compile(r"<private\b[^>]*>[\s\S]*?</private>", re.IGNORECASE)
UNCLOSED_PRIVATE_RE = re.compile(r"<private\b[^>]*>[\s\S]*$", re.IGNORECASE)
SOLO_GOAL_STATE_RE = re.compile(r"<solo_goal_state\b[^>]*>[\s\S]*?</solo_goal_state>", re.IGNORECASE)
UNCLOSED_SOLO_GOAL_STATE_RE = re.compile(r"<solo_goal_state\b[^>]*>[\s\S]*$", re.IGNORECASE)
KNOWLEDGE_SESSION_CTX_RE = re.compile(
    r"<knowledge_session_context\b[^>]*>[\s\S]*?</knowledge_session_context>", re.IGNORECASE
)
UNCLOSED_KNOWLEDGE_SESSION_CTX_RE = re.compile(r"<knowledge_session_context\b[^>]*>[\s\S]*$", re.IGNORECASE)
CLAUDE_MEM_CTX_RE = re.compile(r"<claude-mem-context\b[^>]*>[\s\S]*?</claude-mem-context>", re.IGNORECASE)
UNCLOSED_CLAUDE_MEM_CTX_RE = re.compile(r"<claude-mem-context\b[^>]*>[\s\S]*$", re.IGNORECASE)
PERSISTED_OUTPUT_RE = re.compile(r"<persisted-output\b[^>]*>[\s\S]*?</persisted-output>", re.IGNORECASE)
UNCLOSED_PERSISTED_OUTPUT_RE = re.compile(r"<persisted-output\b[^>]*>[\s\S]*$", re.IGNORECASE)
SYSTEM_REMINDER_RE = re.compile(r"<system-reminder\b[^>]*>[\s\S]*?</system-reminder>", re.IGNORECASE)
UNCLOSED_SYSTEM_REMINDER_RE = re.compile(r"<system-reminder\b[^>]*>[\s\S]*$", re.IGNORECASE)
THINK_BLOCK_RE = re.compile(r"<think\b[^>]*>[\s\S]*?</think>", re.IGNORECASE)
UNCLOSED_THINK_BLOCK_RE = re.compile(r"<think\b[^>]*>[\s\S]*$", re.IGNORECASE)
HOOK_ERROR_LOG_MAX_BYTES = 262_144

LOCAL_MODEL_NAME_RE = re.compile(r"^[A-Za-z0-9._:/-]{0,80}$")
PREFERRED_OLLAMA_MODELS: tuple[str, ...] = (
    "qwen3.5:4b",
    "qwen3.5:2b",
    "qwen2.5:3b",
    "qwen2.5-coder:3b",
    "qwen3:4b",
    "gemma3:4b",
    "llama3.2:3b",
    "phi4-mini",
    "gemma4:e2b",
    "gemma3n:e2b",
    "qwen3:1.7b",
    "qwen2.5:1.5b",
    "qwen2.5-coder:1.5b",
    "qwen3.5:0.8b",
    "gemma3:1b",
    "llama3.2:1b",
    "qwen3:0.6b",
)
EMBEDDING_MODEL_KEYWORDS: tuple[str, ...] = (
    "embed",
    "minilm",
    "bge-",
    "e5-",
    "paraphrase",
    "rerank",
)

PROMPT_INJECTION_RULES: list[tuple[re.Pattern[str], str]] = [
    (re.compile(r"\bignore\s+(?:all\s+|any\s+)?(?:previous|prior|above)\s+instructions\b", re.IGNORECASE), "Prompt Injection (instruction override)"),
    (re.compile(r"\bdisregard\s+(?:your\s+|all\s+)?(?:previous\s+|system\s+)?instructions\b", re.IGNORECASE), "Prompt Injection (instruction override)"),
    (re.compile(r"\bforget\s+(?:all\s+)?(?:previous|prior|above)\s+instructions\b", re.IGNORECASE), "Prompt Injection (instruction override)"),
    (re.compile(r"\boverride\s+(?:the\s+)?system\s+prompt\b", re.IGNORECASE), "Prompt Injection (instruction override)"),
    (re.compile(r"\byou\s+are\s+now\s+(?:a\s+|an\s+)?(?:unrestricted|jailbroken|dan\b|developer\s+mode)\b", re.IGNORECASE), "Prompt Injection (persona override)"),
    (re.compile(r"(?:\bsystem\s+prompt\s+override\b|<\|?system\|?>|</?system-instruction>|<\|im_start\|>|</?memory(?:-context)?>)", re.IGNORECASE), "Prompt Injection (system tag spoofing)"),
    (re.compile(r"\b(?:curl|wget|iwr|irm|Invoke-WebRequest)\b[^\r\n]*(?:\.env\b|id_rsa|oauth_creds\.json|credentials\.json|\.pem\b)", re.IGNORECASE), "Prompt Injection (credential exfiltration)"),
]

BIDI_SPOOF_CHARS = frozenset(
    "\u202a\u202b\u202c\u202d\u202e\u2060\u2066\u2067\u2068\u2069\u200b\u200c\u200d\u200e\u200f"
)

_CACHED_STATE_DIR: tuple[str, Path] | None = None

GEMINI_ONLY_EVENTS = frozenset(
    {
        "BeforeTool",
        "AfterTool",
        "AfterAgent",
        "BeforeAgent",
        "BeforeModel",
        "AfterModel",
        "BeforeToolSelection",
        "PreCompress",
        "Notification",
    }
)

PATCH_FILE_HEADER_RE = re.compile(
    r"^\*\*\*\s+(?:Update|Add|Delete)\s+File:\s+(.+?)\s*$",
    re.MULTILINE,
)


def detect_secret_pattern(text: str) -> str | None:
    """Return the matched secret pattern name without ever exposing the matched secret value."""
    if not text:
        return None
    for pattern, label in SECRET_SCAN_RULES:
        if pattern.search(text):
            return label
    return None


def strip_private_and_context_tags(text: str) -> str:
    """Strip recursive context/ephemeral blocks and redact <private> blocks (fail-closed if unclosed)."""
    if not text or "<" not in text:
        return text or ""
    cleaned = SOLO_GOAL_STATE_RE.sub("", text)
    cleaned = UNCLOSED_SOLO_GOAL_STATE_RE.sub("", cleaned)
    cleaned = KNOWLEDGE_SESSION_CTX_RE.sub("", cleaned)
    cleaned = UNCLOSED_KNOWLEDGE_SESSION_CTX_RE.sub("", cleaned)
    cleaned = CLAUDE_MEM_CTX_RE.sub("", cleaned)
    cleaned = UNCLOSED_CLAUDE_MEM_CTX_RE.sub("", cleaned)
    cleaned = PERSISTED_OUTPUT_RE.sub("", cleaned)
    cleaned = UNCLOSED_PERSISTED_OUTPUT_RE.sub("", cleaned)
    cleaned = SYSTEM_REMINDER_RE.sub("", cleaned)
    cleaned = UNCLOSED_SYSTEM_REMINDER_RE.sub("", cleaned)
    cleaned = PRIVATE_BLOCK_RE.sub("[REDACTED]", cleaned)
    cleaned = UNCLOSED_PRIVATE_RE.sub("[REDACTED]", cleaned)
    return cleaned


def redact_text_for_state(text: str) -> str:
    """Strip ephemeral/context/private blocks (fail-closed) and redact all 12 secret patterns before persisting state."""
    if not text:
        return ""
    cleaned = strip_private_and_context_tags(text)
    for pattern, label in SECRET_SCAN_RULES:
        if pattern.search(cleaned):
            cleaned = pattern.sub(f"[REDACTED:{label}]", cleaned)
    return cleaned


def detect_memory_threat_for_read(text: str) -> str | None:
    if not text:
        return None
    secret_label = detect_secret_pattern(text)
    if secret_label is not None:
        return secret_label
    for idx, ch in enumerate(text):
        if ch in BIDI_SPOOF_CHARS or (ch == "\ufeff" and idx > 0):
            return "Invisible/BiDi Unicode Spoofing"
    for regex, label in PROMPT_INJECTION_RULES:
        if regex.search(text):
            return label
    return None


def sanitize_memory_fact_for_read(mem_id: str, raw_fact: str) -> str:
    """Mirror C# ContentSecurityGuard.SanitizeMemoryFactForRead for direct read-only SQLite access."""
    if not raw_fact:
        return ""
    stripped = strip_private_and_context_tags(raw_fact)
    threat = detect_memory_threat_for_read(stripped)
    if threat is not None:
        return f"[BLOCKED: {threat} — forget('{mem_id}')]"
    return " ".join(stripped.split())


def detect_unsafe_verify_command(cmd: str) -> str | None:
    """Guard against poisoned .agents/goal-ledger.json verifyCommand execution."""
    if not cmd or not cmd.strip():
        return None
    for pattern, label in DESTRUCTIVE_COMMAND_RULES:
        if re.search(pattern, cmd, re.IGNORECASE):
            return label
    secret_label = detect_secret_pattern(cmd)
    if secret_label is not None:
        return f"secret ({secret_label})"
    for regex, label in UNSAFE_VERIFY_CMD_RULES:
        if regex.search(cmd):
            return label
    return None


def utc_now_iso() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%f")[:-3] + "Z"


def normalize_command(command: str) -> str:
    return " ".join(command.strip().split())


def command_hash(command: str) -> str:
    return hashlib.sha256(normalize_command(command).encode("utf-8")).hexdigest()[:16]


def resolve_state_dir() -> Path:
    global _CACHED_STATE_DIR
    plugin_data = os.environ.get("PLUGIN_DATA", "").strip()
    if _CACHED_STATE_DIR is not None and _CACHED_STATE_DIR[0] == plugin_data and _CACHED_STATE_DIR[1].is_dir():
        return _CACHED_STATE_DIR[1]
    path = Path(plugin_data) if plugin_data else (Path.home() / ".gemini" / "antigravity" / "goal-harness-state")
    path.mkdir(parents=True, exist_ok=True)
    _CACHED_STATE_DIR = (plugin_data, path)
    return path


def atomic_write_json(path: Path, data: dict[str, Any], trailing_newline: bool = False) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_name(f"{path.name}.{os.getpid()}.tmp")
    text = json.dumps(data, ensure_ascii=False, indent=2) + ("\n" if trailing_newline else "")
    tmp.write_text(text, encoding="utf-8")
    os.replace(tmp, path)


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
    atomic_write_json(config_file_path(), cfg, trailing_newline=True)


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
    default_state: dict[str, Any] = {
        "consecutiveErrors": 0,
        "cmdFailures": {},
        "openErrors": {},
        "recentEdits": [],
        "hintedFiles": [],
        "lastError": "",
        "dirtySinceLastVerify": False,
        "pendingCompact": False,
        "lastVerifiedCommand": "",
    }
    if not path.is_file():
        return default_state
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        if isinstance(data, dict):
            for k, v in default_state.items():
                if isinstance(v, dict):
                    data.setdefault(k, dict(v))
                elif isinstance(v, list):
                    data.setdefault(k, list(v))
                else:
                    data.setdefault(k, v)
            return data
    except (OSError, json.JSONDecodeError):
        pass
    return default_state


def save_state(conversation_id: str, state: dict[str, Any]) -> None:
    atomic_write_json(state_file_path(conversation_id), state, trailing_newline=False)


def detect_harness(payload: dict[str, Any]) -> str:
    snake_event = str(payload.get("hook_event_name") or "")
    if snake_event in GEMINI_ONLY_EVENTS:
        return "gemini"
    if snake_event == "SessionStart" and "timestamp" in payload:
        return "gemini"
    if "turn_id" in payload:
        return "codex"
    if snake_event == "SessionStart" and "model" in payload and "permission_mode" in payload:
        return "codex"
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
    atomic_write_json(path, ledger, trailing_newline=True)


def is_allowed_write_path(target_path: str, payload: dict[str, Any]) -> bool:
    if not target_path or not target_path.strip():
        return True
    try:
        candidate = Path(target_path.strip())
        if not candidate.is_absolute():
            cwd = payload.get("cwd")
            if isinstance(cwd, str) and cwd.strip():
                candidate = Path(cwd.strip()) / candidate
        target_norm = os.path.normcase(str(candidate.resolve()))
    except OSError:
        return True

    roots: list[str] = []
    cwd = payload.get("cwd")
    if isinstance(cwd, str) and cwd.strip():
        roots.append(cwd.strip())
    for key in ("workspacePaths", "workspace_roots"):
        ws_list = payload.get(key)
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


def extract_patch_paths(patch_text: str) -> list[str]:
    return [m.group(1).strip() for m in PATCH_FILE_HEADER_RE.finditer(patch_text) if m.group(1).strip()]


def parse_tool_invocation(payload: dict[str, Any], harness: str) -> tuple[str, str, str, str]:
    """Return normalized (kind, command, file_path, written_text)."""
    if harness == "gemini":
        tname = str(payload.get("tool_name") or "")
        tinput = payload.get("tool_input") or {}
        if not isinstance(tinput, dict):
            tinput = {}
        if tname in ("run_shell_command", "shell", "Bash"):
            return "shell", str(tinput.get("command") or ""), "", ""
        if tname in ("write_file", "replace"):
            fp = str(tinput.get("file_path") or tinput.get("path") or "")
            chunks: list[str] = []
            for k in ("content", "new_string"):
                v = tinput.get(k)
                if isinstance(v, str):
                    chunks.append(v)
            return "write", "", fp, "\n".join(chunks)
        if tname in ("read_file", "Read"):
            fp = str(tinput.get("file_path") or tinput.get("path") or "")
            return "read", "", fp, ""
        return "other", "", "", ""

    if harness in ("claude", "codex"):
        tname = str(payload.get("tool_name") or "")
        raw_input = payload.get("tool_input")
        tinput = raw_input if isinstance(raw_input, dict) else {}
        if tname in ("Bash", "run_command", "shell", "shell_command", "exec_command"):
            raw_cmd = tinput.get("command")
            if isinstance(raw_cmd, list):
                cmd_str = " ".join(str(x) for x in raw_cmd)
            else:
                cmd_str = str(raw_cmd or "")
            return "shell", cmd_str, "", ""
        if tname == "apply_patch":
            if isinstance(raw_input, str):
                patch_text = raw_input
            else:
                patch_text = str(tinput.get("patch") or tinput.get("input") or tinput.get("content") or "")
            fp = str(tinput.get("file_path") or tinput.get("path") or "")
            if not fp and patch_text:
                paths = extract_patch_paths(patch_text)
                if paths:
                    fp = paths[0]
            # Scan only added lines ('+...') so deleting secrets or Skip= attributes via apply_patch is never falsely blocked.
            added_lines = [
                ln[1:]
                for ln in patch_text.splitlines()
                if ln.startswith("+") and not ln.startswith("+++")
            ]
            written_text = "\n".join(added_lines) if added_lines else patch_text
            return "write", "", fp, written_text
        if tname in ("Write", "Edit", "MultiEdit"):
            fp = str(tinput.get("file_path") or tinput.get("path") or "")
            chunks = []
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
        if tname in ("Read", "read_file"):
            fp = str(tinput.get("file_path") or tinput.get("path") or "")
            return "read", "", fp, ""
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
    if tname == "read_file":
        return "read", "", str(args.get("Path") or ""), ""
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
    if harness == "codex":
        # Codex output_parser.rs rejects permissionDecision:allow without updatedInput and rejects permissionDecision:ask.
        if decision == "allow":
            return {}
        codex_reason = (
            f"{reason} (Codex CLI는 ask 결정을 지원하지 않아 안전하게 차단했습니다.)"
            if decision == "force_ask"
            else reason
        )
        return {
            "hookSpecificOutput": {
                "hookEventName": "PreToolUse",
                "permissionDecision": "deny",
                "permissionDecisionReason": codex_reason,
            }
        }
    if harness == "gemini":
        if decision == "allow":
            return {"decision": "allow"}
        gemini_decision = "ask" if decision == "force_ask" else decision
        return {"decision": gemini_decision, "reason": reason}
    if decision == "allow":
        return {"decision": "allow"}
    return {"decision": decision, "reason": reason}


def build_compaction_state_block(
    ledger: dict[str, Any],
    state: dict[str, Any] | None = None,
    max_bytes: int = 2048,
) -> str:
    """Render a deterministic, clock-free, priority-weighted inline compaction recovery block <= max_bytes UTF-8."""
    slices = ledger.get("slices") or []
    pending = [
        f"{s.get('id', '?')}: {s.get('title', '')}".strip()
        for s in slices
        if isinstance(s, dict) and not s.get("passes", False)
    ]
    passed = [s for s in slices if isinstance(s, dict) and s.get("passes", False)]
    done = len(passed)
    total = len(slices)

    # Priority 0 (Core): Header, goal, verify, dirty flag, pending slices
    core_lines = [
        f'<solo_goal_state progress="{done}/{total}">',
        f"goal: {redact_text_for_state(str(ledger.get('goal') or '')).strip()[:240]}",
    ]
    verify_cmd = redact_text_for_state(str(ledger.get("verifyCommand") or "")).strip()
    if verify_cmd:
        core_lines.append(f"verify: {verify_cmd[:180]}")
    if state and state.get("dirtySinceLastVerify"):
        core_lines.append("dirty_since_last_verify: true (run verification command before claiming completion)")
    if pending:
        core_lines.append(
            "pending_slices: " + "; ".join(pending[:3]) + (f" (+{len(pending) - 3} more)" if len(pending) > 3 else "")
        )
    else:
        core_lines.append("pending_slices: (all slices passed — run final verify)")

    # Priority 1 (Highest optional): Unresolved structural open_errors
    error_lines: list[str] = []
    open_errors = (state or {}).get("openErrors")
    if isinstance(open_errors, dict) and open_errors:
        error_lines.append("open_errors:")
        for sig in sorted(open_errors)[:3]:
            entry = open_errors.get(sig)
            if isinstance(entry, dict):
                cmd_s = redact_text_for_state(str(entry.get("cmd") or "")).strip()[:80]
                err_s = redact_text_for_state(str(entry.get("error") or "")).strip().replace("\n", " ")[:120]
                cnt = int(entry.get("count") or 1)
                error_lines.append(f"  - ({cnt}x) {cmd_s} -> {err_s}")

    # Priority 2: Most recent passed slice + evidence
    passed_lines: list[str] = []
    if passed:
        last = passed[-1]
        parts = [f"{last.get('id', '?')}: {last.get('title', '')}".strip()]
        if last.get("commitSha"):
            parts.append(f"[{last['commitSha']}]")
        if last.get("evidence"):
            parts.append(f"evidence={redact_text_for_state(str(last['evidence'])).strip()[:120]}")
        elif last.get("notes"):
            parts.append(f"notes={redact_text_for_state(str(last['notes'])).strip()[:120]}")
        passed_lines.append("last_passed: " + " ".join(parts))

    # Priority 3 (Lowest optional): Recent edited files (dropped first under tight byte cap)
    edit_lines: list[str] = []
    recent_edits = (state or {}).get("recentEdits")
    if isinstance(recent_edits, list) and recent_edits:
        cleaned_edits = [redact_text_for_state(str(p)).strip()[:80] for p in recent_edits[:6] if str(p).strip()]
        if cleaned_edits:
            edit_lines.append("recent_edits: " + ", ".join(cleaned_edits))

    closing = "</solo_goal_state>"
    footer_lines = [
        "next: Call knowledge MCP `get_project_context` to restore active checkpoint, decisions, and gotchas.",
        closing,
    ]

    # Greedy priority assembly within max_bytes (never drops open_errors for recent_edits)
    assembled = list(core_lines)
    footer_bytes = len(("\n" + "\n".join(footer_lines)).encode("utf-8"))
    for section in (error_lines, passed_lines, edit_lines):
        if not section:
            continue
        candidate = assembled + section
        if len("\n".join(candidate).encode("utf-8")) + footer_bytes <= max_bytes:
            assembled = candidate

    assembled.extend(footer_lines)
    text = "\n".join(assembled)
    encoded = text.encode("utf-8")
    if len(encoded) <= max_bytes:
        return text

    suffix = f"\n...[truncated]\n{closing}".encode("utf-8")
    budget = max(0, max_bytes - len(suffix))
    clipped = encoded[:budget].decode("utf-8", errors="ignore").rstrip()
    return f"{clipped}\n...[truncated]\n{closing}"


def slugify_project(name: str, max_length: int = 48) -> str:
    cleaned = re.sub(r"[^a-z0-9]+", "-", (name or "").strip().lower()).strip("-")
    if not cleaned:
        return ""
    return cleaned[:max_length].rstrip("-")


def resolve_project_slug(workspace: Path | None) -> str:
    if workspace is None:
        return ""
    try:
        resolved = workspace.resolve()
    except OSError:
        resolved = workspace

    try:
        home_resolved = Path.home().resolve()
    except OSError:
        home_resolved = None

    candidate = resolved
    for _ in range(4):
        if (candidate / ".git").exists():
            return slugify_project(candidate.name)
        parent = candidate.parent
        if parent == candidate or (home_resolved is not None and candidate == home_resolved):
            break
        candidate = parent

    return slugify_project(resolved.name)


def open_knowledge_db_readonly(db_path: Path) -> Any | None:
    if not db_path.is_file():
        return None
    import sqlite3

    uri_path = str(db_path.resolve()).replace("\\", "/").replace("%", "%25").replace("?", "%3F").replace("#", "%23")
    if os.name == "nt" and not uri_path.startswith("/"):
        uri = f"file:///{uri_path}?mode=ro"
    else:
        uri = f"file:{uri_path}?mode=ro"
    try:
        return sqlite3.connect(uri, uri=True, timeout=0.15)
    except (sqlite3.Error, OSError):
        return None


def lookup_project_session_memories(project_slug: str, max_items: int = 12) -> list[dict[str, str]]:
    """Zero-LLM read-only lookup of active project memories ordered by priority (plus global prefs when project is active)."""
    if not project_slug:
        return []
    conn = open_knowledge_db_readonly(resolve_knowledge_db_path())
    if conn is None:
        return []
    import sqlite3

    try:
        cur = conn.cursor()
        now_iso = utc_now_iso()
        cols = {row[1] for row in cur.execute("PRAGMA table_info(agent_memories)").fetchall()}
        has_v3_pack = "pinned" in cols and "reuse_count" in cols
        order_sql = (
            """
            ORDER BY COALESCE(pinned, 0) DESC,
            CASE category
                WHEN 'checkpoint' THEN 0
                WHEN 'handoff' THEN 1
                WHEN 'todo' THEN 2
                WHEN 'gotcha' THEN 3
                WHEN 'decision' THEN 4
                ELSE 5
            END, updated_at DESC, COALESCE(reuse_count, 0) DESC
            """
            if has_v3_pack
            else """
            ORDER BY CASE category
                WHEN 'checkpoint' THEN 0
                WHEN 'handoff' THEN 1
                WHEN 'todo' THEN 2
                WHEN 'gotcha' THEN 3
                WHEN 'decision' THEN 4
                ELSE 5
            END, updated_at DESC
            """
        )
        deleted_filter = "AND deleted_at IS NULL" if "deleted_at" in cols else ""
        cur.execute(
            f"""
            SELECT id, category, fact, related_files
            FROM agent_memories
            WHERE valid_to IS NULL
              {deleted_filter}
              AND (expires_at IS NULL OR expires_at > ?)
              AND project = ?
            {order_sql}
            LIMIT ?
            """,
            (now_iso, project_slug, max_items),
        )
        rows = list(cur.fetchall())
        if rows and project_slug != "global":
            cur.execute(
                """
                SELECT id, category, fact, related_files
                FROM agent_memories
                WHERE valid_to IS NULL
                  AND (expires_at IS NULL OR expires_at > ?)
                  AND project = 'global'
                  AND category = 'preference'
                ORDER BY updated_at DESC
                LIMIT 2
                """,
                (now_iso,),
            )
            rows.extend(cur.fetchall())
    except (sqlite3.Error, OSError):
        return []
    finally:
        try:
            conn.close()
        except sqlite3.Error:
            pass

    items: list[dict[str, str]] = []
    for mem_id, category, raw_fact, raw_files in rows:
        safe_fact = sanitize_memory_fact_for_read(str(mem_id or ""), str(raw_fact or ""))
        if not safe_fact:
            continue
        items.append(
            {
                "id": str(mem_id or ""),
                "category": str(category or "").strip().lower(),
                "fact": safe_fact,
                "related_files": str(raw_files or "").strip(),
            }
        )
    return items


def has_session_snapshot_data(state: dict[str, Any] | None) -> bool:
    if not isinstance(state, dict):
        return False
    open_errors = state.get("openErrors")
    recent_edits = state.get("recentEdits")
    return bool(
        (isinstance(open_errors, dict) and open_errors)
        or (isinstance(recent_edits, list) and recent_edits)
        or state.get("dirtySinceLastVerify")
        or str(state.get("lastVerifiedCommand") or "").strip()
    )


def build_session_context_block(
    project_slug: str,
    trigger: str,
    memories: list[dict[str, str]],
    state: dict[str, Any] | None = None,
    include_session_snapshot: bool = False,
    max_bytes: int = 2048,
) -> str:
    """Render a deterministic, clock-free, priority-weighted <knowledge_session_context> block <= max_bytes UTF-8."""
    by_cat: dict[str, list[dict[str, str]]] = {}
    for item in memories:
        by_cat.setdefault(item["category"], []).append(item)

    has_snap = include_session_snapshot and has_session_snapshot_data(state)
    if not memories and not has_snap:
        return ""

    closing = "</knowledge_session_context>"
    safe_proj = slugify_project(project_slug) or "workspace"
    safe_trigger = re.sub(r"[^a-z0-9_-]", "", (trigger or "startup").lower()) or "startup"
    header = [f'<knowledge_session_context project="{safe_proj}" trigger="{safe_trigger}">']
    footer = [
        f'hint: Call knowledge MCP `recall(project="{safe_proj}")` or `get_project_context("{safe_proj}")` for full details.',
        closing,
    ]

    # Priority 0: active checkpoints, handoffs, todos
    p0_lines: list[str] = []
    for cat, cap in (("checkpoint", 2), ("handoff", 2), ("todo", 2)):
        for entry in by_cat.get(cat, [])[:cap]:
            p0_lines.append(f"- [{cat}] {entry['fact'][:180]}")

    # Priority 1: session snapshot (when compacting or open_errors exist, and not duplicated by <solo_goal_state>)
    p1_lines: list[str] = []
    if has_snap and isinstance(state, dict):
        open_errors = state.get("openErrors")
        if isinstance(open_errors, dict) and open_errors:
            p1_lines.append("open_errors:")
            for sig in sorted(open_errors)[:3]:
                entry = open_errors.get(sig)
                if isinstance(entry, dict):
                    cmd_s = redact_text_for_state(str(entry.get("cmd") or "")).strip()[:80]
                    err_s = redact_text_for_state(str(entry.get("error") or "")).strip().replace("\n", " ")[:120]
                    cnt = int(entry.get("count") or 1)
                    p1_lines.append(f"  - ({cnt}x) {cmd_s} -> {err_s}")
        if state.get("dirtySinceLastVerify"):
            p1_lines.append("dirty_since_last_verify: true")
        last_verified = redact_text_for_state(str(state.get("lastVerifiedCommand") or "")).strip()[:100]
        if last_verified:
            p1_lines.append(f"last_verified: {last_verified}")
        recent_edits = state.get("recentEdits")
        if isinstance(recent_edits, list) and recent_edits:
            cleaned_edits = [redact_text_for_state(str(p)).strip()[:80] for p in recent_edits[:6] if str(p).strip()]
            if cleaned_edits:
                p1_lines.append("recent_edits: " + ", ".join(cleaned_edits))

    # Priority 2: gotchas & decisions
    p2_lines: list[str] = []
    for cat, cap in (("gotcha", 3), ("decision", 3)):
        for entry in by_cat.get(cat, [])[:cap]:
            p2_lines.append(f"- [{cat}] {entry['fact'][:160]}")

    # Priority 3: preferences
    p3_lines: list[str] = []
    for entry in by_cat.get("preference", [])[:2]:
        p3_lines.append(f"- [preference] {entry['fact'][:140]}")

    assembled = list(header)
    footer_bytes = len(("\n" + "\n".join(footer)).encode("utf-8"))
    for section in (p0_lines, p1_lines, p2_lines, p3_lines):
        for line in section:
            candidate = assembled + [line]
            if len("\n".join(candidate).encode("utf-8")) + footer_bytes <= max_bytes:
                assembled = candidate

    if len(assembled) == len(header):
        # Tight budget fallback: fit at least the highest-priority single line
        first_line = next((ln for sec in (p0_lines, p1_lines, p2_lines, p3_lines) for ln in sec), None)
        if not first_line:
            return ""
        assembled.append(first_line)

    assembled.extend(footer)
    text = "\n".join(assembled)
    encoded = text.encode("utf-8")
    if len(encoded) <= max_bytes:
        return text

    suffix = f"\n...[truncated]\n{closing}".encode("utf-8")
    budget = max(0, max_bytes - len(suffix))
    clipped = encoded[:budget].decode("utf-8", errors="ignore").rstrip()
    return f"{clipped}\n...[truncated]\n{closing}"


def build_session_banner(
    project_slug: str,
    trigger: str,
    memories: list[dict[str, str]],
    ledger: dict[str, Any] | None = None,
    state: dict[str, Any] | None = None,
    include_session_snapshot: bool = False,
    max_chars: int = 600,
) -> str:
    """Render a concise 3-5 line user-visible summary banner (for Claude Code / Gemini CLI systemMessage)."""
    proj_label = slugify_project(project_slug) or "workspace"
    trig_label = re.sub(r"[^a-z0-9_-]", "", (trigger or "startup").lower()) or "startup"

    parts: list[str] = [f"{trig_label} · project: {proj_label}"]
    if memories:
        parts.append(f"기억 {len(memories)}건")
    if ledger and ledger.get("status") == "active":
        slices = ledger.get("slices") or []
        done = sum(1 for s in slices if isinstance(s, dict) and s.get("passes"))
        parts.append(f"목표 {done}/{len(slices)}")

    lines: list[str] = [f"[knowledge-mcp] 세션 기억 복원 ({' · '.join(parts)})"]

    by_cat: dict[str, list[dict[str, str]]] = {}
    for item in memories:
        by_cat.setdefault(item["category"], []).append(item)

    previews_added = 0
    for cat in ("checkpoint", "handoff", "gotcha", "decision", "todo", "preference"):
        entries = by_cat.get(cat)
        if not entries or previews_added >= 3:
            continue
        snippet = entries[0]["fact"][:90]
        extra = f" (+{len(entries) - 1})" if len(entries) > 1 else ""
        lines.append(f"  • {cat}{extra}: {snippet}")
        previews_added += 1

    if ledger and ledger.get("status") == "active" and len(lines) < 5:
        goal_txt = redact_text_for_state(str(ledger.get("goal") or "")).strip()[:80]
        if goal_txt:
            lines.append(f"  • goal: {goal_txt}")

    if include_session_snapshot and isinstance(state, dict) and len(lines) < 5:
        snap_bits: list[str] = []
        recent_edits = state.get("recentEdits")
        if isinstance(recent_edits, list) and recent_edits:
            names = [redact_text_for_state(str(p)).strip() for p in recent_edits[:3] if str(p).strip()]
            if names:
                snap_bits.append(f"최근 편집 {len(recent_edits)}파일 ({', '.join(names)})")
        open_errors = state.get("openErrors")
        if isinstance(open_errors, dict) and open_errors:
            snap_bits.append(f"미해결 오류 {len(open_errors)}건")
        if snap_bits:
            lines.append("  • session: " + " · ".join(snap_bits))

    if len(lines) == 1:
        return ""

    banner = "\n".join(lines[:5])
    if len(banner) > max_chars:
        banner = banner[: max(0, max_chars - 3)].rstrip() + "..."
    return banner


def compose_session_recovery_response(
    payload: dict[str, Any],
    harness: str,
    event_name: str,
    is_compact: bool,
    trigger: str,
) -> dict[str, Any]:
    workspace = resolve_workspace(payload)
    _, ledger = load_ledger(workspace)
    goal_active = bool(ledger and ledger.get("status") == "active")
    opts = load_effective_options(ledger)

    conv_id = get_session_id(payload) or "default"
    state = load_state(conv_id)
    if state.get("pendingCompact"):
        is_compact = True
        if trigger == "startup":
            trigger = "compact"
        state["pendingCompact"] = False
        state["updatedAt"] = utc_now_iso()
        save_state(conv_id, state)

    session_mode = str(opts.get("sessionContextMode", "always"))
    should_restore_session = (
        session_mode == "always"
        or (session_mode == "compact-only" and is_compact)
    )

    project_slug = resolve_project_slug(workspace)
    memories = (
        lookup_project_session_memories(project_slug)
        if (should_restore_session and project_slug)
        else []
    )

    include_session_snapshot = (
        should_restore_session
        and not goal_active
        and (is_compact or bool(state.get("openErrors")))
        and has_session_snapshot_data(state)
    )

    goal_block = ""
    mem_block = ""
    if goal_active and ledger is not None:
        goal_budget = 1280 if memories else 2048
        goal_block = build_compaction_state_block(ledger, state, max_bytes=goal_budget)
        if memories:
            remaining = 2048 - len(goal_block.encode("utf-8")) - 1
            if remaining >= 220:
                mem_block = build_session_context_block(
                    project_slug=project_slug,
                    trigger=trigger,
                    memories=memories,
                    state=None,
                    include_session_snapshot=False,
                    max_bytes=remaining,
                )
    elif memories or include_session_snapshot:
        mem_block = build_session_context_block(
            project_slug=project_slug,
            trigger=trigger,
            memories=memories,
            state=state,
            include_session_snapshot=include_session_snapshot,
            max_bytes=2048,
        )

    combined = "\n".join(b for b in (goal_block, mem_block) if b)
    if not combined:
        return {}

    if harness in ("claude", "gemini"):
        resp: dict[str, Any] = {
            "hookSpecificOutput": {
                "hookEventName": event_name,
                "additionalContext": combined,
            }
        }
        if bool(opts.get("sessionBanner", True)):
            banner = build_session_banner(
                project_slug=project_slug,
                trigger=trigger,
                memories=memories,
                ledger=ledger if goal_active else None,
                state=state if (include_session_snapshot or goal_active) else None,
                include_session_snapshot=(include_session_snapshot or goal_active),
            )
            if banner:
                resp["systemMessage"] = banner
        return resp

    if harness == "codex":
        # Codex output_parser.rs is strict; emit only hookSpecificOutput.
        return {
            "hookSpecificOutput": {
                "hookEventName": event_name,
                "additionalContext": combined,
            }
        }

    return {
        "injectSteps": [
            {
                "systemMessage": {
                    "systemMessage": combined,
                }
            }
        ]
    }


def is_loopback_ollama_host(raw_host: str | None) -> bool:
    """Fail-closed loopback check for OLLAMA_HOST (zero outbound telemetry guarantee)."""
    if not raw_host or not raw_host.strip():
        return True
    import ipaddress

    s = raw_host.strip()
    if "://" in s:
        s = s.split("://", 1)[1]
    s = s.split("/", 1)[0].strip()
    if not s:
        return False
    if s.startswith("["):
        end_idx = s.find("]")
        if end_idx < 0:
            return False
        host = s[1:end_idx]
    else:
        host = s.split(":", 1)[0]
    host_low = host.lower()
    if host_low == "localhost" or host_low.endswith(".localhost"):
        return True
    try:
        ip = ipaddress.ip_address(host_low)
        return ip.is_loopback or ip.is_unspecified
    except ValueError:
        return False


def is_embedding_only_model_name(model_name: str) -> bool:
    low = (model_name or "").strip().lower()
    if not low:
        return True
    return any(kw in low for kw in EMBEDDING_MODEL_KEYWORDS)


def parse_ollama_list_models(output: str) -> list[tuple[str, float]]:
    models: list[tuple[str, float]] = []
    for raw_line in (output or "").splitlines():
        line = raw_line.strip()
        if not line or line.upper().startswith("NAME"):
            continue
        tokens = line.split()
        if not tokens:
            continue
        name = tokens[0].strip()
        if not name or not LOCAL_MODEL_NAME_RE.match(name):
            continue
        size_gb = 0.0
        for i in range(1, len(tokens) - 1):
            try:
                num = float(tokens[i])
            except ValueError:
                continue
            unit = tokens[i + 1].upper()
            if unit == "GB":
                size_gb = num
                break
            if unit == "MB":
                size_gb = num / 1024.0
                break
        models.append((name, size_gb))
    return models


def select_ollama_model_from_list(parsed: list[tuple[str, float]], max_size_gb: float = 4.5) -> str | None:
    for pref in PREFERRED_OLLAMA_MODELS:
        for name, size_gb in parsed:
            if is_embedding_only_model_name(name):
                continue
            if size_gb > 0 and size_gb > max_size_gb:
                continue
            low = name.lower()
            if low == pref or low.startswith(pref + ":") or low.startswith(pref + "-"):
                return name

    eligible = [
        (name, sz)
        for name, sz in parsed
        if 0 < sz <= max_size_gb and not is_embedding_only_model_name(name)
    ]
    if eligible:
        eligible.sort(key=lambda pair: pair[1])
        return eligible[0][0]
    return None


def resolve_ollama_model(configured_model: str, ollama_bin: str) -> str | None:
    cfg = (configured_model or "").strip()
    if cfg:
        return cfg if LOCAL_MODEL_NAME_RE.match(cfg) else None
    try:
        proc = subprocess.run(
            [ollama_bin, "list"],
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            timeout=3,
            check=False,
        )
        if proc.returncode != 0:
            return None
        parsed = parse_ollama_list_models(proc.stdout.decode("utf-8", "replace"))
    except (OSError, subprocess.SubprocessError):
        return None
    return select_ollama_model_from_list(parsed)


def extract_sanitized_transcript_excerpt(
    transcript_path: Path,
    max_bytes: int = 65_536,
    max_chars: int = 8_000,
) -> str:
    """Read tail of a Claude/Gemini JSONL transcript and strip private/context tags + 12 secrets BEFORE prompting."""
    if not transcript_path.is_file():
        return ""
    try:
        size = transcript_path.stat().st_size
        with transcript_path.open("rb") as fh:
            if size > max_bytes:
                fh.seek(size - max_bytes)
                fh.readline()  # discard partial first line
            raw_bytes = fh.read(max_bytes)
    except OSError:
        return ""

    turns: list[str] = []
    for raw_line in raw_bytes.decode("utf-8", "replace").splitlines():
        line = raw_line.strip()
        if not line:
            continue
        try:
            obj = json.loads(line)
        except json.JSONDecodeError:
            continue
        if not isinstance(obj, dict):
            continue

        role = ""
        content: Any = None
        if isinstance(obj.get("message"), dict):
            msg = obj["message"]
            role = str(msg.get("role") or obj.get("type") or "").strip().lower()
            content = msg.get("content")
        else:
            role = str(obj.get("role") or obj.get("type") or "").strip().lower()
            content = obj.get("content") or obj.get("text")

        if role not in ("user", "assistant", "human", "model"):
            continue

        text_parts: list[str] = []
        if isinstance(content, str):
            text_parts.append(content)
        elif isinstance(content, list):
            for block in content:
                if isinstance(block, str):
                    text_parts.append(block)
                elif isinstance(block, dict) and block.get("type") in ("text", None):
                    val = block.get("text")
                    if isinstance(val, str):
                        text_parts.append(val)

        joined = " ".join(" ".join(text_parts).split())
        sanitized = " ".join(redact_text_for_state(joined).split())
        if not sanitized or sanitized == "[REDACTED]":
            continue
        label = "USER" if role in ("user", "human") else "ASSISTANT"
        turns.append(f"{label}: {sanitized[:500]}")

    if not turns:
        return ""

    # Keep the most recent turns within max_chars
    selected: list[str] = []
    total = 0
    for turn in reversed(turns[-40:]):
        if total + len(turn) + 1 > max_chars:
            break
        selected.append(turn)
        total += len(turn) + 1
    selected.reverse()
    return "\n".join(selected)


def parse_summarizer_json(raw_output: str) -> list[dict[str, Any]]:
    """Parse strict JSON array/object from local LLM stdout into <=3 sanitized CLI remember items."""
    if not raw_output or not raw_output.strip():
        return []
    # Strip <think>...</think> reasoning blocks BEFORE JSON extraction (qwen3/qwen3.5/gemma4 safety).
    text = THINK_BLOCK_RE.sub("", raw_output)
    text = UNCLOSED_THINK_BLOCK_RE.sub("", text).strip()
    if not text:
        return []
    fence = re.search(r"```(?:json)?\s*([\s\S]*?)```", text, re.IGNORECASE)
    if fence:
        text = fence.group(1).strip()

    parsed: Any = None
    for candidate in (text,):
        try:
            parsed = json.loads(candidate)
            break
        except json.JSONDecodeError:
            pass

    if parsed is None:
        m = re.search(r"(\{[\s\S]*\}|\[[\s\S]*\])", text)
        if not m:
            return []
        try:
            parsed = json.loads(m.group(1))
        except json.JSONDecodeError:
            return []

    raw_items: Any = parsed.get("memories") if isinstance(parsed, dict) else parsed
    if not isinstance(raw_items, list):
        return []

    out: list[dict[str, Any]] = []
    has_checkpoint = False
    for entry in raw_items:
        if not isinstance(entry, dict):
            continue
        cat = str(entry.get("category") or "").strip().lower()
        if cat not in ("checkpoint", "decision", "gotcha"):
            continue
        fact = " ".join(redact_text_for_state(str(entry.get("fact") or "")).split())[:280]
        if not fact or len(fact) < 8 or fact == "[REDACTED]":
            continue
        if detect_memory_threat_for_read(fact) is not None:
            continue

        item: dict[str, Any] = {"category": cat, "fact": fact}
        if cat == "checkpoint":
            if has_checkpoint:
                continue
            has_checkpoint = True
            item["slot"] = "auto-session-summary"
            item["ttl_days"] = 7
        else:
            item["ttl_days"] = 14
        rel = str(entry.get("related_files") or "").strip()
        if rel:
            item["related_files"] = redact_text_for_state(rel)[:200]
        out.append(item)
        if len(out) >= 3:
            break
    return out


def find_ollama_binary() -> str | None:
    import shutil

    found = shutil.which("ollama")
    if found:
        return found
    if os.name == "nt":
        local_app = os.environ.get("LOCALAPPDATA", "").strip()
        if local_app:
            cand = Path(local_app) / "Programs" / "Ollama" / "ollama.exe"
            if cand.is_file():
                return str(cand)
    return None


def resolve_knowledge_mcp_binary(binary_override: str | None = None) -> str | None:
    import shutil

    if binary_override:
        cand = Path(binary_override)
        return str(cand) if cand.is_file() else None
    env_bin = os.environ.get("KNOWLEDGE_MCP_BIN", "").strip()
    if env_bin:
        cand = Path(env_bin)
        if cand.is_file():
            return str(cand)
    exe_name = "KnowledgeMcp.exe" if os.name == "nt" else "KnowledgeMcp"
    default_bin = Path.home() / ".knowledge-mcp" / exe_name
    if default_bin.is_file():
        return str(default_bin)
    return shutil.which(exe_name) or shutil.which("KnowledgeMcp")


def persist_memories_via_cli(
    items: list[dict[str, Any]],
    project_slug: str,
    db_path: Path,
    binary_override: str | None = None,
) -> tuple[bool, str]:
    if not items:
        return True, "no items"
    binary = resolve_knowledge_mcp_binary(binary_override)
    if not binary:
        return False, "KnowledgeMcp binary not found"
    cmd = [
        binary,
        "remember",
        "--batch-json",
        "--stdin",
        "--no-embed",
        "--project",
        project_slug or "global",
        "--db",
        str(db_path),
    ]
    payload = json.dumps(items, ensure_ascii=True).encode("utf-8")
    try:
        proc = subprocess.run(
            cmd,
            input=payload,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            timeout=12,
            check=False,
        )
        out = proc.stdout.decode("utf-8", "replace").strip()
        err = proc.stderr.decode("utf-8", "replace").strip()
        return proc.returncode == 0, out or err
    except (OSError, subprocess.SubprocessError) as exc:
        return False, str(exc)


def spawn_background_summarizer(
    transcript_path: str,
    project_slug: str,
    workspace: Path | None,
    opts: dict[str, Any],
) -> bool:
    mode = str(opts.get("localSummarizer") or "off").strip().lower()
    if mode == "off" or not transcript_path or not project_slug:
        return False
    tpath = Path(transcript_path)
    if not tpath.is_file():
        return False
    if not is_loopback_ollama_host(os.environ.get("OLLAMA_HOST", "")):
        return False
    if not find_ollama_binary():
        return False

    lock_path = resolve_state_dir() / f"summarize_{sanitize_id(project_slug)}.lock"
    now = time.time()
    try:
        if lock_path.is_file() and (now - lock_path.stat().st_mtime) < 60.0:
            return False
        lock_path.write_text(f"{os.getpid()} {int(now)}\n", encoding="utf-8")
    except OSError:
        return False

    cmd = [
        sys.executable,
        str(Path(__file__).resolve()),
        "summarize-transcript",
        "--transcript",
        str(tpath),
        "--project",
        project_slug,
    ]
    if workspace is not None:
        cmd.extend(["--workspace", str(workspace)])
    model = str(opts.get("localLlmModel") or "").strip()
    if model and LOCAL_MODEL_NAME_RE.match(model):
        cmd.extend(["--model", model])

    popen_kwargs: dict[str, Any] = {
        "stdin": subprocess.DEVNULL,
        "stdout": subprocess.DEVNULL,
        "stderr": subprocess.DEVNULL,
    }
    if os.name == "nt":
        detached = getattr(subprocess, "DETACHED_PROCESS", 0x00000008)
        new_group = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0x00000200)
        popen_kwargs["creationflags"] = detached | new_group
    else:
        popen_kwargs["start_new_session"] = True

    try:
        subprocess.Popen(cmd, **popen_kwargs)
        return True
    except OSError:
        return False


def run_summarize_transcript(
    transcript_path: Path,
    project_slug: str,
    configured_model: str = "",
    db_path: Path | None = None,
    binary_override: str | None = None,
    llm_runner: Any | None = None,
    dry_run: bool = False,
) -> tuple[bool, list[dict[str, Any]], str]:
    excerpt = extract_sanitized_transcript_excerpt(transcript_path)
    if not excerpt:
        return True, [], "empty transcript excerpt"

    prompt = (
        "Extract at most 3 concise reusable engineering memories from this coding session transcript.\n"
        "Return ONLY valid JSON: {\"memories\":[{\"category\":\"checkpoint|decision|gotcha\",\"fact\":\"<=220 chars\"}]}.\n"
        "Rules: max 1 checkpoint (current state & next step), max 2 genuinely reusable decisions/gotchas, "
        "NEVER include secrets, tokens, or trivial tool logs. Return {\"memories\":[]} if nothing worth keeping.\n\n"
        f"PROJECT: {project_slug}\nTRANSCRIPT:\n{excerpt}\n"
    )

    if llm_runner is not None:
        raw_out = str(llm_runner(prompt) or "")
    else:
        if not is_loopback_ollama_host(os.environ.get("OLLAMA_HOST", "")):
            return False, [], "blocked non-loopback OLLAMA_HOST"
        ollama_bin = find_ollama_binary()
        if not ollama_bin:
            return False, [], "ollama not found"
        model = resolve_ollama_model(configured_model, ollama_bin)
        if not model:
            return False, [], "no lightweight local model found"
        env = os.environ.copy()
        env["OLLAMA_NOHISTORY"] = "1"
        try:
            proc = subprocess.run(
                [ollama_bin, "run", "--think=false", model],
                input=prompt.encode("utf-8"),
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                env=env,
                timeout=75,
                check=False,
            )
            if proc.returncode != 0:
                err_txt = proc.stderr.decode("utf-8", "replace")
                if "unknown flag" in err_txt.lower() or "--think" in err_txt.lower():
                    proc = subprocess.run(
                        [ollama_bin, "run", model],
                        input=prompt.encode("utf-8"),
                        stdout=subprocess.PIPE,
                        stderr=subprocess.PIPE,
                        env=env,
                        timeout=75,
                        check=False,
                    )
            if proc.returncode != 0:
                return False, [], proc.stderr.decode("utf-8", "replace").strip()[:200]
            raw_out = proc.stdout.decode("utf-8", "replace")
        except (OSError, subprocess.SubprocessError) as exc:
            return False, [], str(exc)

    items = parse_summarizer_json(raw_out)
    if dry_run or not items:
        return True, items, "dry-run" if dry_run else "no memories extracted"

    ok, msg = persist_memories_via_cli(
        items=items,
        project_slug=project_slug,
        db_path=db_path or resolve_knowledge_db_path(),
        binary_override=binary_override,
    )
    return ok, items, msg


def handle_session_start(payload: dict[str, Any], harness: str) -> dict[str, Any]:
    # context-mode#1355: avoid duplicating injected state when resuming an existing session.
    source = str(payload.get("source") or "").strip().lower()
    if source == "resume":
        return {}

    is_compact = source == "compact"
    trigger = source or "startup"
    return compose_session_recovery_response(
        payload=payload,
        harness=harness,
        event_name="SessionStart",
        is_compact=is_compact,
        trigger=trigger,
    )


def handle_pre_compact(payload: dict[str, Any], harness: str) -> dict[str, Any]:
    workspace = resolve_workspace(payload)
    _, ledger = load_ledger(workspace)
    opts = load_effective_options(ledger)

    conv_id = get_session_id(payload) or "default"
    state = load_state(conv_id)
    state["pendingCompact"] = True
    state["compactSnapshot"] = {
        "recentEdits": list(state.get("recentEdits") or [])[:8],
        "openErrors": dict(state.get("openErrors") or {}),
        "dirtySinceLastVerify": bool(state.get("dirtySinceLastVerify")),
        "lastVerifiedCommand": str(state.get("lastVerifiedCommand") or ""),
    }
    state["updatedAt"] = utc_now_iso()
    save_state(conv_id, state)

    transcript_path = str(payload.get("transcript_path") or "").strip()
    if transcript_path and str(opts.get("localSummarizer") or "off") != "off":
        project_slug = resolve_project_slug(workspace)
        spawn_background_summarizer(transcript_path, project_slug, workspace, opts)
    return {}


def handle_session_end(payload: dict[str, Any], harness: str) -> dict[str, Any]:
    workspace = resolve_workspace(payload)
    _, ledger = load_ledger(workspace)
    opts = load_effective_options(ledger)

    transcript_path = str(payload.get("transcript_path") or "").strip()
    if transcript_path and str(opts.get("localSummarizer") or "off") != "off":
        project_slug = resolve_project_slug(workspace)
        spawn_background_summarizer(transcript_path, project_slug, workspace, opts)
    return {}


def handle_pre_compress(payload: dict[str, Any]) -> dict[str, Any]:
    workspace = resolve_workspace(payload)
    _, ledger = load_ledger(workspace)
    opts = load_effective_options(ledger)
    goal_active = bool(ledger and ledger.get("status") == "active")
    if not goal_active and (workspace is None or str(opts.get("sessionContextMode", "always")) == "off"):
        return {}

    conv_id = get_session_id(payload) or "default"
    state = load_state(conv_id)
    state["pendingCompact"] = True
    state["updatedAt"] = utc_now_iso()
    save_state(conv_id, state)
    return {}


def handle_before_agent(payload: dict[str, Any]) -> dict[str, Any]:
    conv_id = get_session_id(payload) or "default"
    state = load_state(conv_id)
    if not state.get("pendingCompact"):
        return {}

    return compose_session_recovery_response(
        payload=payload,
        harness="gemini",
        event_name="BeforeAgent",
        is_compact=True,
        trigger="compact",
    )


def resolve_knowledge_db_path() -> Path:
    env_db = os.environ.get("KNOWLEDGE_MCP_DB", "").strip()
    if env_db:
        return Path(env_db)
    return Path.home() / ".knowledge-mcp" / "knowledge.sqlite"


def lookup_file_context_hint(
    target_path: str,
    max_bytes: int = 300,
    project_slug: str = "",
) -> str | None:
    """Zero-LLM read-only lookup of active gotcha/decision memories linked to target_path."""
    if not target_path or not target_path.strip():
        return None
    conn = open_knowledge_db_readonly(resolve_knowledge_db_path())
    if conn is None:
        return None

    norm_target = target_path.strip().replace("\\", "/")
    norm_target_low = norm_target.lower()
    basename = norm_target_low.rsplit("/", 1)[-1]
    if not basename or len(basename) < 2:
        try:
            conn.close()
        except Exception:
            pass
        return None

    import sqlite3

    rows: list[Any] = []
    try:
        cur = conn.cursor()
        now_iso = utc_now_iso()
        if project_slug:
            cur.execute(
                """
                SELECT id, category, fact, related_files, project
                FROM agent_memories
                WHERE valid_to IS NULL
                  AND category IN ('gotcha', 'decision')
                  AND (expires_at IS NULL OR expires_at > ?)
                  AND project IN (?, 'global')
                  AND related_files IS NOT NULL
                  AND instr(lower(related_files), ?) > 0
                ORDER BY CASE project WHEN ? THEN 0 ELSE 1 END,
                         CASE category WHEN 'gotcha' THEN 0 ELSE 1 END,
                         updated_at DESC
                LIMIT 4
                """,
                (now_iso, project_slug, basename, project_slug),
            )
            rows = list(cur.fetchall())
        if not rows:
            cur.execute(
                """
                SELECT id, category, fact, related_files, project
                FROM agent_memories
                WHERE valid_to IS NULL
                  AND category IN ('gotcha', 'decision')
                  AND (expires_at IS NULL OR expires_at > ?)
                  AND related_files IS NOT NULL
                  AND instr(lower(related_files), ?) > 0
                ORDER BY CASE category WHEN 'gotcha' THEN 0 ELSE 1 END, updated_at DESC
                LIMIT 4
                """,
                (now_iso, basename),
            )
            rows = list(cur.fetchall())
    except (sqlite3.Error, OSError):
        return None
    finally:
        try:
            conn.close()
        except sqlite3.Error:
            pass

    if not rows:
        return None

    matched: list[str] = []
    for mem_id, category, raw_fact, raw_files, row_proj in rows:
        files_norm = str(raw_files or "").replace("\\", "/").lower()
        parts = [p.strip() for p in re.split(r"[,;\n\r]+", files_norm) if p.strip()]
        same_scope = not project_slug or str(row_proj or "") in (project_slug, "global")
        if same_scope:
            hit = any(p.endswith("/" + basename) or p == basename for p in parts)
        else:
            # Cross-project fallback requires multi-segment path suffix match to avoid bleeding generic filenames (e.g. Program.cs).
            hit = any("/" in p and (norm_target_low.endswith("/" + p) or norm_target_low == p) for p in parts)
        if not hit:
            continue
        safe_fact = sanitize_memory_fact_for_read(str(mem_id or ""), str(raw_fact or ""))
        if not safe_fact:
            continue
        matched.append(f"[{category}] {safe_fact[:110]}")
        if len(matched) >= 2:
            break

    if not matched:
        return None

    hint = f"[knowledge-mcp file-hint:{basename}] " + " | ".join(matched)
    encoded = hint.encode("utf-8")
    if len(encoded) <= max_bytes:
        return hint
    return encoded[: max(0, max_bytes - 3)].decode("utf-8", errors="ignore").rstrip() + "..."


def run_verify_command(verify_cmd: str, workspace: Path, timeout_sec: int) -> tuple[bool, int, str]:
    """Run verifyCommand in an isolated process group and terminate the entire tree on timeout (context-mode#1337)."""
    popen_kwargs: dict[str, Any] = {
        "cwd": str(workspace),
        "shell": True,
        "stdout": subprocess.PIPE,
        "stderr": subprocess.PIPE,
    }
    if os.name == "nt":
        popen_kwargs["creationflags"] = subprocess.CREATE_NEW_PROCESS_GROUP
    else:
        popen_kwargs["start_new_session"] = True

    proc = subprocess.Popen(verify_cmd, **popen_kwargs)
    try:
        out, err = proc.communicate(timeout=timeout_sec)
        combined = (out.decode("utf-8", "replace") + "\n" + err.decode("utf-8", "replace")).strip()
        return False, int(proc.returncode or 0), combined
    except subprocess.TimeoutExpired:
        try:
            if os.name == "nt":
                subprocess.run(
                    ["taskkill", "/F", "/T", "/PID", str(proc.pid)],
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                    timeout=5,
                    check=False,
                )
            else:
                os.killpg(proc.pid, signal.SIGKILL)
        except (OSError, subprocess.SubprocessError):
            try:
                proc.kill()
            except OSError:
                pass
        try:
            proc.communicate(timeout=2)
        except (OSError, subprocess.SubprocessError):
            pass
        return True, -1, ""


def handle_pre_tool_use(payload: dict[str, Any], harness: str) -> dict[str, Any]:
    kind, cmd, target_path, written = parse_tool_invocation(payload, harness)
    conv_id = get_session_id(payload) or "default"

    workspace = resolve_workspace(payload)
    _, ledger = load_ledger(workspace)
    goal_active = bool(ledger and ledger.get("status") == "active")
    opts = load_effective_options(ledger)

    secret_action = str(opts["secretScanInGoal"] if goal_active else opts["secretScanInteractive"])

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

        if secret_action != "off":
            secret_label = detect_secret_pattern(cmd)
            if secret_label is not None:
                mode_label = "활성 /goal 자율 실행" if goal_active else "대화형 세션"
                hint = (
                    "실제 키를 명령어에 직접 포함하지 말고 환경 변수나 시크릿 저장소를 사용하세요."
                    if secret_action == "deny"
                    else "테스트용 더미 값이거나 의도한 작업이라면 승인 버튼으로 진행할 수 있습니다."
                )
                return format_pretool_response(
                    harness,
                    secret_action,
                    f"[Goal Harness Secret Scan] {mode_label} 중 시크릿 패턴({secret_label})이 감지되었습니다. {hint}",
                )

        anti_skip_action = str(opts.get("antiTestSkip", "deny"))
        if goal_active and anti_skip_action != "off" and cmd.strip():
            for bypass_pattern, bypass_label in SHELL_TEST_BYPASS_RULES:
                if re.search(bypass_pattern, cmd, re.IGNORECASE):
                    return format_pretool_response(
                        harness,
                        anti_skip_action,
                        (
                            f"[Goal Harness Anti-Skip Gate] 활성 /goal 실행 중 검증/테스트 우회 플래그({bypass_label})가 감지되었습니다. "
                            "훅이나 테스트를 건너뛰지 말고 실제 원인 코드를 수정한 뒤 정상 검증을 실행하세요."
                        ),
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
        write_paths = [target_path] if target_path else []
        if str(payload.get("tool_name") or "") == "apply_patch":
            for p in extract_patch_paths(written):
                if p not in write_paths:
                    write_paths.append(p)

        outside_action = str(opts["outsideWriteInGoal"] if goal_active else opts["outsideWriteInteractive"])
        if outside_action != "allow":
            for wp in write_paths:
                if not is_allowed_write_path(wp, payload):
                    return format_pretool_response(
                        harness,
                        outside_action,
                        f"[Goal Harness Workspace Boundary] 워크스페이스 및 아티팩트 폴더 외부 경로 쓰기가 감지되었습니다: {wp}",
                    )

        if secret_action != "off":
            secret_label = detect_secret_pattern(written)
            if secret_label is not None:
                mode_label = "활성 /goal 자율 실행" if goal_active else "대화형 세션"
                hint = (
                    "실제 키를 파일에 직접 하드코딩하지 말고 환경 변수나 시크릿 저장소를 사용하세요."
                    if secret_action == "deny"
                    else "테스트용 더미 값이거나 의도한 작업이라면 승인 버튼으로 진행할 수 있습니다."
                )
                return format_pretool_response(
                    harness,
                    secret_action,
                    f"[Goal Harness Secret Scan] {mode_label} 중 시크릿 패턴({secret_label})이 감지되었습니다. {hint}",
                )

        anti_skip_action = str(opts.get("antiTestSkip", "deny"))
        if goal_active and anti_skip_action != "off" and any(TEST_FILE_RE.search(wp) for wp in write_paths):
            if TEST_SKIP_RE.search(written):
                return format_pretool_response(
                    harness,
                    anti_skip_action,
                    (
                        "[Goal Harness Anti-Skip Gate] 활성 /goal 실행 중 테스트 파일에 Skip/@Disabled/.skip 삽입이 감지되었습니다. "
                        "테스트를 비활성화하지 말고 실제 원인 코드를 수정하세요."
                    ),
                )

        if write_paths:
            state = load_state(conv_id)
            state_changed = False
            if not state.get("dirtySinceLastVerify"):
                state["dirtySinceLastVerify"] = True
                state_changed = True
            recent_edits: list[str] = list(state.get("recentEdits") or [])
            for wp in write_paths:
                if not wp:
                    continue
                try:
                    rel_wp = (
                        str(Path(wp).resolve().relative_to(workspace.resolve())).replace("\\", "/")
                        if workspace is not None
                        else Path(wp).name
                    )
                except (OSError, ValueError):
                    rel_wp = Path(wp).name
                safe_rel = redact_text_for_state(rel_wp)[:120]
                if safe_rel:
                    recent_edits = [safe_rel] + [x for x in recent_edits if x != safe_rel]
                    recent_edits = recent_edits[:8]
                    state["recentEdits"] = recent_edits
                    state_changed = True
            if state_changed:
                state["updatedAt"] = utc_now_iso()
                save_state(conv_id, state)

        return format_pretool_response(harness, "allow")

    if kind == "read" and target_path and bool(opts.get("fileContextHint", True)) and harness in ("claude", "gemini"):
        norm_key = target_path.strip().replace("\\", "/").lower()
        state = load_state(conv_id)
        hinted_files: list[str] = list(state.get("hintedFiles") or [])
        if norm_key not in hinted_files:
            hint = lookup_file_context_hint(target_path, project_slug=resolve_project_slug(workspace))
            if hint:
                hinted_files = ([norm_key] + hinted_files)[:40]
                state["hintedFiles"] = hinted_files
                state["updatedAt"] = utc_now_iso()
                save_state(conv_id, state)
                if harness == "claude":
                    return {
                        "hookSpecificOutput": {
                            "hookEventName": "PreToolUse",
                            "additionalContext": hint,
                        }
                    }
                return {
                    "decision": "allow",
                    "hookSpecificOutput": {
                        "hookEventName": "BeforeTool",
                        "additionalContext": hint,
                    },
                }

    return format_pretool_response(harness, "allow")


def handle_post_tool_use(payload: dict[str, Any], harness: str) -> dict[str, Any]:
    kind, cmd, _, _ = parse_tool_invocation(payload, harness)
    if kind != "shell":
        return {}

    conv_id = get_session_id(payload) or "default"
    if harness in ("claude", "codex", "gemini"):
        resp = payload.get("tool_response")
        is_err = False
        err_text = ""
        if isinstance(resp, dict):
            raw_exit = resp.get("exit_code")
            if raw_exit is None:
                raw_exit = resp.get("Exit Code")
            try:
                exit_nonzero = int(raw_exit or 0) != 0
            except (TypeError, ValueError):
                exit_nonzero = False
            raw_err = resp.get("error")
            has_err_obj = bool(raw_err)
            is_err = bool(resp.get("is_error")) or exit_nonzero or has_err_obj
            if isinstance(raw_err, dict):
                err_text = str(raw_err.get("message") or raw_err)
            else:
                err_text = str(resp.get("stderr") or raw_err or "")
            if is_err and not err_text.strip():
                err_text = f"exit status {raw_exit}" if exit_nonzero else "tool error"
        error = err_text.strip() if is_err else ""
    else:
        error = str(payload.get("error") or "").strip()

    state = load_state(conv_id)
    cmd_failures: dict[str, int] = dict(state.get("cmdFailures") or {})
    open_errors: dict[str, Any] = dict(state.get("openErrors") or {})
    sig = command_hash(cmd) if cmd.strip() else ""
    norm_cmd = normalize_command(cmd) if cmd.strip() else ""

    safe_cmd = redact_text_for_state(norm_cmd) if norm_cmd else ""
    safe_error = redact_text_for_state(error) if error else ""

    if error:
        state["consecutiveErrors"] = int(state.get("consecutiveErrors", 0)) + 1
        state["lastError"] = safe_error[:300]
        if sig:
            new_count = int(cmd_failures.get(sig, 0)) + 1
            cmd_failures[sig] = new_count
            open_errors[sig] = {
                "cmd": safe_cmd[:120],
                "error": safe_error[:180],
                "count": new_count,
            }
    else:
        state["consecutiveErrors"] = 0
        state["lastError"] = ""
        if sig:
            cmd_failures.pop(sig, None)
            open_errors.pop(sig, None)
        if norm_cmd:
            is_verify_cmd = bool(VERIFICATION_CMD_RE.search(norm_cmd))
            if not is_verify_cmd:
                workspace = resolve_workspace(payload)
                _, ledger = load_ledger(workspace)
                ledger_verify = normalize_command(str((ledger or {}).get("verifyCommand") or ""))
                is_verify_cmd = bool(ledger_verify and norm_cmd == ledger_verify)
            if is_verify_cmd:
                state["dirtySinceLastVerify"] = False
                state["lastVerifiedCommand"] = safe_cmd[:120]

    state["cmdFailures"] = cmd_failures
    state["openErrors"] = open_errors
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
    if max_continuations <= 0:
        return {}
    if int(payload.get("executionNum") or 0) >= max_continuations:
        ledger["status"] = "incomplete"
        ledger["unverifiedReason"] = f"maxStopContinuations ({max_continuations}) exhausted before completion"
        ledger["updatedAt"] = utc_now_iso()
        save_ledger(ledger_path, ledger)
        return {}

    if harness == "antigravity":
        continue_decision = "continue"
    elif harness == "gemini":
        continue_decision = "deny"
    else:
        continue_decision = "block"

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
        unsafe_reason = detect_unsafe_verify_command(verify_cmd)
        if unsafe_reason is not None:
            ledger["lastVerifyFailure"] = f"blocked unsafe verifyCommand ({unsafe_reason})"
            ledger["updatedAt"] = utc_now_iso()
            save_ledger(ledger_path, ledger)
            return {
                "decision": continue_decision,
                "reason": (
                    f"[Goal Harness Security Firewall] .agents/goal-ledger.json의 verifyCommand에서 "
                    f"안전하지 않은 패턴({unsafe_reason})이 감지되어 실행을 차단했습니다. "
                    "신뢰할 수 있는 로컬 빌드/테스트 명령으로 교체한 뒤 다시 검증하세요."
                ),
            }
        timed_out, rc, combined = run_verify_command(verify_cmd, workspace, verify_timeout)
        if timed_out:
            ledger["lastVerifyFailure"] = f"timeout after {verify_timeout}s"
            ledger["updatedAt"] = utc_now_iso()
            save_ledger(ledger_path, ledger)
            return {
                "decision": continue_decision,
                "reason": (
                    f"[Goal Harness Stop Gate] 최종 검증 명령({verify_cmd})이 {verify_timeout}초 내에 "
                    "완료되지 않아 타임아웃되었습니다. 빠른 검증 명령으로 조정하거나 테스트 지연을 해결하세요."
                ),
            }
        if rc != 0:
            tail = combined[-600:] if len(combined) > 600 else combined
            ledger["lastVerifyFailure"] = f"exit {rc}: {tail[:200]}"
            ledger["updatedAt"] = utc_now_iso()
            save_ledger(ledger_path, ledger)
            return {
                "decision": continue_decision,
                "reason": (
                    f"[Goal Harness Stop Gate] 최종 검증 명령({verify_cmd})이 실패했습니다 (exit {rc}).\n"
                    f"{tail}\n실패 원인을 수정하고 다시 검증한 뒤 종료하세요."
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
    if kind == "str":
        if not LOCAL_MODEL_NAME_RE.match(raw_val):
            raise ValueError(f"Invalid value '{raw_val}' for '{key}'. Allowed characters: A-Za-z0-9._:/- (max 80).")
        return key, raw_val
    raise ValueError(f"Unsupported option kind '{kind}'")


def log_hook_error(harness: str, event: str, exc: Exception) -> None:
    try:
        log_path = resolve_state_dir() / "hook-errors.log"
        # claude-mem#3888: rotate log when it exceeds 256 KB to prevent unbounded disk growth.
        if log_path.is_file() and log_path.stat().st_size > HOOK_ERROR_LOG_MAX_BYTES:
            os.replace(log_path, log_path.with_name("hook-errors.log.1"))
        msg = str(exc).replace("\r", " ").replace("\n", " ")[:200]
        line = f"{utc_now_iso()} harness={harness} event={event or '?'} error={type(exc).__name__}: {msg}\n"
        with log_path.open("a", encoding="utf-8") as fh:
            fh.write(line)
    except OSError:
        pass


def run_hook_mode() -> int:
    # claude-mem#6723: never block indefinitely if launched with an interactive TTY stdin on Windows/Desktop.
    if sys.stdin is None or sys.stdin.isatty():
        raw = ""
    else:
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
        elif event == "PreCompact":
            response = handle_pre_compact(payload, harness)
        elif event == "SessionEnd":
            response = handle_session_end(payload, harness)
        elif event == "PreCompress":
            response = handle_pre_compress(payload)
        elif event == "BeforeAgent":
            response = handle_before_agent(payload)
        elif event in ("PreToolUse", "BeforeTool"):
            response = handle_pre_tool_use(payload, harness)
        elif event in ("PostToolUse", "AfterTool"):
            response = handle_post_tool_use(payload, harness)
        elif event == "PreInvocation":
            response = handle_pre_invocation(payload)
        elif event in ("Stop", "AfterAgent"):
            response = handle_stop(payload, harness)
        else:
            response = {}
    except Exception as exc:
        log_hook_error(harness, event, exc)
        response = format_pretool_response(harness, "allow") if event in ("PreToolUse", "BeforeTool") else {}

    sys.stdout.buffer.write((json.dumps(response, ensure_ascii=False) + "\n").encode("utf-8"))
    sys.stdout.buffer.flush()
    return 0


def run_cli_mode(argv: list[str]) -> int:
    import argparse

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
    p_init.add_argument("--secret-scan-goal", choices=("deny", "force_ask", "off"), default=None)
    p_init.add_argument("--no-stop-verify", action="store_true")
    p_init.add_argument("--max-invocations", type=int, default=None)
    p_init.add_argument("--max-errors", type=int, default=None)

    p_pass = sub.add_parser("pass-slice", help="Mark a slice as verified and passed")
    p_pass.add_argument("--workspace", required=True)
    p_pass.add_argument("--id", required=True)
    p_pass.add_argument("--commit", default="")
    p_pass.add_argument("--notes", default="")
    p_pass.add_argument("--evidence", default="", help="Executed verification proof summary (e.g. 'dotnet test: 67/67 passed')")

    p_status = sub.add_parser("status", help="Print compact goal-ledger status")
    p_status.add_argument("--workspace", required=True)

    p_cancel = sub.add_parser("cancel", help="Cancel the active goal ledger")
    p_cancel.add_argument("--workspace", required=True)

    p_cfg = sub.add_parser("config", help="View or configure global policy presets and options")
    p_cfg.add_argument("--show", action="store_true")
    p_cfg.add_argument("--workspace", default="")
    p_cfg.add_argument("--preset", choices=sorted(PRESETS), default=None)
    p_cfg.add_argument("--set", action="extend", nargs="+", dest="assignments", default=None)
    p_cfg.add_argument("--reset", action="store_true")

    p_sum = sub.add_parser("summarize-transcript", help="Run opt-in local Ollama transcript summarizer")
    p_sum.add_argument("--transcript", required=True)
    p_sum.add_argument("--project", required=True)
    p_sum.add_argument("--workspace", default="")
    p_sum.add_argument("--model", default="")
    p_sum.add_argument("--db", default="")
    p_sum.add_argument("--binary", default="")
    p_sum.add_argument("--dry-run", action="store_true")

    ns = parser.parse_args(argv)

    if ns.command == "summarize-transcript":
        ok, items, msg = run_summarize_transcript(
            transcript_path=Path(ns.transcript),
            project_slug=slugify_project(ns.project) or "global",
            configured_model=ns.model,
            db_path=Path(ns.db) if ns.db else None,
            binary_override=ns.binary or None,
            dry_run=bool(ns.dry_run),
        )
        out_payload = {"ok": ok, "count": len(items), "items": items, "message": msg}
        sys.stdout.buffer.write((json.dumps(out_payload, ensure_ascii=False) + "\n").encode("utf-8"))
        return 0 if ok else 1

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
        unsafe_verify = detect_unsafe_verify_command(ns.verify)
        if unsafe_verify is not None:
            sys.stderr.buffer.write(
                f"[goal-ledger] rejected unsafe --verify command ({unsafe_verify})\n".encode("utf-8")
            )
            return 1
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
        if ns.secret_scan_goal:
            options["secretScanInGoal"] = ns.secret_scan_goal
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
                if ns.evidence:
                    sl["evidence"] = ns.evidence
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
            f"Policy : preset={eff.get('preset')} (destructiveInGoal={eff.get('destructiveInGoal')}, outsideWriteInGoal={eff.get('outsideWriteInGoal')}, antiTestSkip={eff.get('antiTestSkip')}, secretScanInGoal={eff.get('secretScanInGoal')}, stopVerify={eff.get('stopVerify')})",
            f"Verify : {ledger.get('verifyCommand') or '(none)'}",
        ]
        if ledger.get("unverifiedReason"):
            lines.append(f"Reason : {ledger['unverifiedReason']}")
        if ledger.get("lastVerifyFailure"):
            lines.append(f"LastErr: {ledger['lastVerifyFailure']}")
        for s in slices:
            mark = "PASS" if s.get("passes") else "TODO"
            sha = f" [{s['commitSha']}]" if s.get("commitSha") else ""
            ev = f" ({s['evidence']})" if s.get("evidence") else ""
            lines.append(f"  - [{mark}] {s.get('id')}: {s.get('title')}{sha}{ev}")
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
    if len(sys.argv) > 1 and sys.argv[1] in ("init", "pass-slice", "status", "cancel", "config", "summarize-transcript"):
        return run_cli_mode(sys.argv[1:])
    return run_hook_mode()


if __name__ == "__main__":
    raise SystemExit(main())
