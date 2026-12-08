#!/usr/bin/env bash
set -euo pipefail

REPO="tjdskaqks/knowledge-mcp"
INSTALL_DIR="${KNOWLEDGE_MCP_HOME:-$HOME/.knowledge-mcp}"
VERSION="${KNOWLEDGE_MCP_VERSION:-}"

detect_rid() {
  local os arch
  os="$(uname -s)"
  arch="$(uname -m)"

  case "$os" in
    Darwin)
      case "$arch" in
        arm64|aarch64) echo "osx-arm64" ;;
        *)
          echo "Unsupported macOS architecture: $arch (prebuilt binaries target Apple Silicon osx-arm64)." >&2
          exit 1
          ;;
      esac
      ;;
    Linux)
      case "$arch" in
        x86_64|amd64) echo "linux-x64" ;;
        aarch64|arm64) echo "linux-arm64" ;;
        *)
          echo "Unsupported Linux architecture: $arch" >&2
          exit 1
          ;;
      esac
      ;;
    *)
      echo "Unsupported OS: $os. On Windows, use scripts/install.ps1 instead." >&2
      exit 1
      ;;
  esac
}

resolve_version() {
  if [[ -n "$VERSION" ]]; then
    echo "$VERSION"
    return
  fi

  local effective_url tag
  effective_url="$(curl -fsSLI -o /dev/null -w '%{url_effective}' "https://github.com/${REPO}/releases/latest")"
  tag="${effective_url##*/}"
  if [[ -z "$tag" || "$tag" == "latest" ]]; then
    echo "Failed to resolve latest release tag from GitHub." >&2
    exit 1
  fi
  echo "$tag"
}

RID="$(detect_rid)"
TAG="$(resolve_version)"
ASSET="knowledge-mcp-${TAG}-${RID}.tar.gz"
DOWNLOAD_URL="https://github.com/${REPO}/releases/download/${TAG}/${ASSET}"

echo "Installing KnowledgeMcp ${TAG} (${RID}) into ${INSTALL_DIR}..."
mkdir -p "$INSTALL_DIR"

TMP_DIR="$(mktemp -d)"
trap 'rm -rf "$TMP_DIR"' EXIT

curl -fSL "$DOWNLOAD_URL" -o "${TMP_DIR}/${ASSET}"
tar -xzf "${TMP_DIR}/${ASSET}" -C "$INSTALL_DIR"

chmod +x "${INSTALL_DIR}/KnowledgeMcp"
if [[ -f "${INSTALL_DIR}/plugins/solo-goal-harness/scripts/run-py.cmd" ]]; then
  chmod +x "${INSTALL_DIR}/plugins/solo-goal-harness/scripts/run-py.cmd" || true
fi

if [[ "$(uname -s)" == "Darwin" ]]; then
  xattr -dr com.apple.quarantine "$INSTALL_DIR" 2>/dev/null || true
fi

echo ""
echo "Running KnowledgeMcp setup..."
"${INSTALL_DIR}/KnowledgeMcp" setup "$@"

echo ""
echo "Running KnowledgeMcp doctor..."
"${INSTALL_DIR}/KnowledgeMcp" doctor
