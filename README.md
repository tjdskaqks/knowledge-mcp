# KnowledgeMcp

> **Zero-cost, single-binary local Knowledge MCP server** built with **.NET 11 (C# 14)**, **SQLite WAL + FTS5 (`trigram` + short-term `LIKE` fallback)**, **`sqlite-vec`**, and **local multilingual ONNX embeddings (`multilingual-e5-small`)** for hybrid Reciprocal Rank Fusion (RRF) search.

Designed for solo developers using **Antigravity**, **Gemini CLI**, **Claude Code / Desktop**, or any STDIO MCP client who want to:
- Keep **personal ADRs / troubleshooting notes** and **daily IT/AI radar** (Hacker News, GitHub Trends, MCP/Agent Skills, framework releases) in one local SQLite file.
- Cut LLM token consumption with **3-stage progressive disclosure**: `search_tech_radar` (240-char summaries, `limit <= 10`) → `headings` TOC → `get_item(id, section)` targeted markdown section extraction.
- Search **Korean + English + code identifiers** accurately (`낚시`, `C#`, `google-gemini/gemini-cli`, or semantic queries with zero keyword overlap) with **$0 API cost** and **zero Docker/external DB dependencies**.

---

## Features

- **Hybrid Lexical + Semantic Search (RRF, $k=60$)**
  - **Lexical:** SQLite `external-content` FTS5 (`tokenize='trigram'`) with automatic `INSERT/UPDATE/DELETE` triggers, punctuation-safe phrase quoting, and parameterized `LIKE` fallback for 1–2 char queries (`AI`, `C#`, `낚시`, `캠핑`).
  - **Semantic:** Native `sqlite-vec` (`vec0.dll` / `vec0.dylib` / `vec0.so`, 384-dim cosine KNN) + lazy-loaded local quantized `multilingual-e5-small` ONNX model (`Microsoft.ML.OnnxRuntime` + `Microsoft.ML.Tokenizers`). Falls back gracefully to FTS5 if `vec0` or the ONNX model is absent.
- **Token-Saving 3-Stage Retrieval**
  - List tools return metadata + `one_line_summary` (≤ 240 chars, no `body_md`) and clamp `limit` to `1..10`.
  - `get_item(id, section?)` returns full `headings` table of contents and extracts only the requested `##` / `###` section when `section` is specified (full body capped at 32,000 chars).
  - Raw UTF-8 JSON output (`UnsafeRelaxedJsonEscaping`) avoids `\uXXXX` escaping for Korean/CJK text (~70% token savings).
- **Zero-LLM-Cost Collectors & Note Importer**
  - `HnAlgoliaCollector` (`kind='hn'`) — Hacker News front page
  - `GitHubSearchCollector` (`kind='trend'`, `kind='skill'`) — 7-day trending repos + `topic:mcp` / `topic:agent-skills`
  - `GitHubReleaseCollector` (`kind='release'`) — tracked framework releases
  - `MarkdownNoteImporter` (`kind='note'`) — recursive `*.md` ADR folder importer with frontmatter `tags:` support

---

## Quick Start (Pre-built Releases)

Download the matching archive from [**GitHub Releases**](https://github.com/tjdskaqks/knowledge-mcp/releases):

| Platform | Archive | Bundled Native Extension |
| :--- | :--- | :--- |
| **macOS Apple Silicon (M1–M4 Pro)** | `knowledge-mcp-<tag>-osx-arm64.tar.gz` | `vec0.dylib` |
| **Windows x64** | `knowledge-mcp-<tag>-win-x64.zip` | `vec0.dll` |
| **Linux x64** | `knowledge-mcp-<tag>-linux-x64.tar.gz` | `vec0.so` |

### macOS (Apple Silicon / M4 Pro)

```bash
mkdir -p ~/.knowledge-mcp/models/multilingual-e5-small
tar -xzf knowledge-mcp-v1.0.0-osx-arm64.tar.gz -C ~/.knowledge-mcp
chmod +x ~/.knowledge-mcp/KnowledgeMcp
xattr -dr com.apple.quarantine ~/.knowledge-mcp

# (Optional, recommended for semantic hybrid search) Download local multilingual-e5-small ONNX (~123 MB)
curl -L -o ~/.knowledge-mcp/models/multilingual-e5-small/model_quantized.onnx \
  https://huggingface.co/Xenova/multilingual-e5-small/resolve/main/onnx/model_quantized.onnx
curl -L -o ~/.knowledge-mcp/models/multilingual-e5-small/sentencepiece.bpe.model \
  https://huggingface.co/Xenova/multilingual-e5-small/resolve/main/sentencepiece.bpe.model

# Collect initial data & build vector index
~/.knowledge-mcp/KnowledgeMcp collect --db ~/.knowledge-mcp/knowledge.sqlite
```

### Windows (PowerShell)

```powershell
Expand-Archive knowledge-mcp-v1.0.0-win-x64.zip -DestinationPath "$env:USERPROFILE\.knowledge-mcp" -Force

# (Optional, recommended for semantic hybrid search) Download local multilingual-e5-small ONNX (~123 MB)
$modelDir = "$env:USERPROFILE\.knowledge-mcp\models\multilingual-e5-small"
New-Item -ItemType Directory -Force -Path $modelDir | Out-Null
Invoke-WebRequest -Uri "https://huggingface.co/Xenova/multilingual-e5-small/resolve/main/onnx/model_quantized.onnx" -OutFile "$modelDir\model_quantized.onnx"
Invoke-WebRequest -Uri "https://huggingface.co/Xenova/multilingual-e5-small/resolve/main/sentencepiece.bpe.model" -OutFile "$modelDir\sentencepiece.bpe.model"

# Collect initial data & build vector index
& "$env:USERPROFILE\.knowledge-mcp\KnowledgeMcp.exe" collect --db "$env:USERPROFILE\.knowledge-mcp\knowledge.sqlite"
```

---

## MCP Client Configuration

### Antigravity / Claude Desktop (`mcp_config.json`)

**macOS / Linux:**
```json
{
  "mcpServers": {
    "knowledge": {
      "command": "/Users/<you>/.knowledge-mcp/KnowledgeMcp",
      "args": ["serve", "--db", "/Users/<you>/.knowledge-mcp/knowledge.sqlite"]
    }
  }
}
```

**Windows:**
```json
{
  "mcpServers": {
    "knowledge": {
      "command": "C:\\Users\\<you>\\.knowledge-mcp\\KnowledgeMcp.exe",
      "args": ["serve", "--db", "C:\\Users\\<you>\\.knowledge-mcp\\knowledge.sqlite"]
    }
  }
}
```

### Gemini CLI

```bash
# macOS / Linux
gemini mcp add -s user --trust knowledge "$HOME/.knowledge-mcp/KnowledgeMcp" -- serve --db "$HOME/.knowledge-mcp/knowledge.sqlite"
```

```powershell
# Windows
gemini mcp add -s user --trust knowledge "$env:USERPROFILE\.knowledge-mcp\KnowledgeMcp.exe" -- serve --db "$env:USERPROFILE\.knowledge-mcp\knowledge.sqlite"
```

---

## CLI Commands

```bash
# Run STDIO MCP server (default DB: ~/.knowledge-mcp/knowledge.sqlite or KNOWLEDGE_MCP_DB)
KnowledgeMcp serve [--db <path>]

# Collect HN + GitHub Trends/Skills + Releases (idempotent upsert + auto-embed)
KnowledgeMcp collect [--db <path>]

# Import a local Markdown ADR/notes directory recursively (idempotent upsert + auto-embed)
KnowledgeMcp import-notes <dir> [--db <path>]

# Backfill missing vector embeddings (--reindex to rebuild all vectors)
KnowledgeMcp embed [--db <path>] [--reindex]
```

> **Tip for corporate / restricted environments without MCP:** You can use `import-notes` on internal Markdown ADRs/docs and invoke `KnowledgeMcp` or SQLite directly without external `collect` calls.

---

## MCP Tools (5 Tools)

| Tool | Parameters | Description |
| :--- | :--- | :--- |
| `search_tech_radar` | `query`, `kind?`, `limit=5` (max 10) | Hybrid FTS5 + `sqlite-vec` RRF search returning IDs and ≤ 240-char summaries (no body) |
| `get_item` | `id`, `section?` | Returns full markdown (capped at 32,000 chars), `headings` TOC, tags, and URL; pass `section` to extract only one `##`/`###` section |
| `get_recent` | `kind?`, `since_days=7`, `limit=10` | Recent items ordered by `published_at DESC` |
| `get_architecture_note` | `topic`, `limit=5` | Hybrid search scoped strictly to `kind='note'` (empty `topic` lists recent notes) |
| `add_note` | `title`, `body_md`, `tags?` | Persists an ADR/troubleshooting note with deterministic slug ID and updates its vector index immediately |

Allowed `kind` values: `trend`, `hn`, `release`, `skill`, `note`.

---

## Build from Source

Requires [.NET 11 SDK](https://dotnet.microsoft.com/download).

```bash
# Run all unit, sqlite-vec, ONNX, and STDIO E2E tests
dotnet test KnowledgeMcp.sln

# Publish self-contained single-file binary
dotnet publish src/KnowledgeMcp/KnowledgeMcp.csproj -c Release -r osx-arm64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ./dist/osx-arm64
dotnet publish src/KnowledgeMcp/KnowledgeMcp.csproj -c Release -r win-x64   --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ./dist/win-x64
dotnet publish src/KnowledgeMcp/KnowledgeMcp.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ./dist/linux-x64
```

## License

[MIT](LICENSE)
