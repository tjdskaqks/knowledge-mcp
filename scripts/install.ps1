[CmdletBinding()]
param(
    [string]$Version = $env:KNOWLEDGE_MCP_VERSION,
    [string]$InstallDir = $(if ($env:KNOWLEDGE_MCP_HOME) { $env:KNOWLEDGE_MCP_HOME } else { Join-Path $env:USERPROFILE ".knowledge-mcp" }),
    [string[]]$SetupArgs = @()
)

$ErrorActionPreference = "Stop"
$Repo = "tjdskaqks/knowledge-mcp"
$Rid = "win-x64"

if ($SetupArgs.Count -eq 0 -and $env:KNOWLEDGE_MCP_SETUP_ARGS) {
    $SetupArgs = $env:KNOWLEDGE_MCP_SETUP_ARGS -split '\s+' | Where-Object { $_ }
}

function Resolve-LatestTag {
    param([string]$Requested)
    if ($Requested) { return $Requested }

    $headers = @{ "User-Agent" = "KnowledgeMcp-Installer" }
    try {
        $req = [System.Net.HttpWebRequest]::Create("https://github.com/$Repo/releases/latest")
        $req.UserAgent = "KnowledgeMcp-Installer"
        $req.AllowAutoRedirect = $true
        $resp = $req.GetResponse()
        $finalUri = $resp.ResponseUri.AbsoluteUri
        $resp.Close()
        $tag = ($finalUri.TrimEnd('/') -split '/')[-1]
        if ($tag -and $tag -ne "latest") { return $tag }
    } catch {
        # Fallback to GitHub REST API
    }

    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repo/releases/latest" -Headers $headers
    if (-not $release.tag_name) {
        throw "Failed to resolve latest release tag for $Repo."
    }
    return $release.tag_name
}

$Tag = Resolve-LatestTag -Requested $Version
$Asset = "knowledge-mcp-$Tag-$Rid.zip"
$DownloadUrl = "https://github.com/$Repo/releases/download/$Tag/$Asset"

Write-Host "Installing KnowledgeMcp $Tag ($Rid) into $InstallDir..."
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null

# Stop existing KnowledgeMcp binary cleanly before replacing executable
Get-Process -Name "KnowledgeMcp" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

$TempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("knowledge-mcp-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $TempDir | Out-Null

try {
    $ZipPath = Join-Path $TempDir $Asset
    Invoke-WebRequest -Uri $DownloadUrl -OutFile $ZipPath -UseBasicParsing
    Expand-Archive -Path $ZipPath -DestinationPath $InstallDir -Force
} finally {
    Remove-Item -Path $TempDir -Recurse -Force -ErrorAction SilentlyContinue
}

$ExePath = Join-Path $InstallDir "KnowledgeMcp.exe"
if (-not (Test-Path $ExePath)) {
    throw "KnowledgeMcp.exe was not found after extraction at $ExePath"
}

Write-Host ""
Write-Host "Running KnowledgeMcp setup..."
& $ExePath setup @SetupArgs
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

Write-Host ""
Write-Host "Running KnowledgeMcp doctor..."
& $ExePath doctor
exit $LASTEXITCODE
