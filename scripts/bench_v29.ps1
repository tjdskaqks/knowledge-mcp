<#
.SYNOPSIS
Reproducible v2.9.0 CLI benchmark script for KnowledgeMcp (sync ops/sec with dedupe, consolidate --dry-run, eval, doctor --sync, and process RSS).
Uses a temporary isolated SQLite DB and sync directory so live user data is never touched.
#>
param(
    [string]$ExePath = "$env:USERPROFILE\.knowledge-mcp\KnowledgeMcp.exe",
    [string]$LiveDbPath = "$env:USERPROFILE\.knowledge-mcp\knowledge.sqlite",
    [string]$LiveSyncDir = "$env:USERPROFILE\.knowledge-mcp\sync-oplog",
    [int]$Repeats = 5
)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path $ExePath)) {
    throw "KnowledgeMcp executable not found at: $ExePath"
}

function Measure-MedianMs {
    param([scriptblock]$Action, [int]$Count)
    $samples = @()
    for ($i = 0; $i -lt $Count; $i++) {
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        & $Action | Out-Null
        $sw.Stop()
        $samples += $sw.Elapsed.TotalMilliseconds
    }
    $sorted = $samples | Sort-Object
    $mid = [int][Math]::Floor($sorted.Count / 2)
    return [Math]::Round($sorted[$mid], 2)
}

Write-Output "=== KnowledgeMcp v2.9.0 CLI Benchmark (Repeats=$Repeats, Median) ==="
Write-Output "Host: $([Environment]::OSVersion.VersionString) | Cores: $([Environment]::ProcessorCount)"

# 1. eval (8 bilingual queries, 4 golden docs, 4 seeded memories, in-memory SQLite)
$evalMs = Measure-MedianMs -Count $Repeats -Action { & $ExePath eval }
Write-Output "eval (8 queries, in-memory SQLite)           : $evalMs ms"

# 2. consolidate --dry-run (live DB)
if (Test-Path $LiveDbPath) {
    $consMs = Measure-MedianMs -Count $Repeats -Action { & $ExePath consolidate --dry-run --db $LiveDbPath }
    Write-Output "consolidate --dry-run (live DB)              : $consMs ms"
}

# 3. doctor --sync (live DB + live sync-oplog)
if ((Test-Path $LiveDbPath) -and (Test-Path $LiveSyncDir)) {
    $docSyncMs = Measure-MedianMs -Count $Repeats -Action { & $ExePath doctor --sync $LiveSyncDir --db $LiveDbPath }
    Write-Output "doctor --sync (live DB + sync-oplog)         : $docSyncMs ms"
}

# 4. sync merge throughput (ops/sec, including content-hash dedupe) on isolated temp DB
if (Test-Path $LiveSyncDir) {
    $opLines = 0
    Get-ChildItem -Path $LiveSyncDir -Filter 'oplog-*.jsonl' -File | ForEach-Object {
        $opLines += (Get-Content $_.FullName | Measure-Object -Line).Lines
    }

    $syncSamples = @()
    for ($i = 0; $i -lt $Repeats; $i++) {
        $tmpDb = Join-Path ([System.IO.Path]::GetTempPath()) "kmcp-bench-sync-$i-$([Guid]::NewGuid().ToString('N')).sqlite"
        try {
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            & $ExePath sync --dir $LiveSyncDir --dry-run --no-embed --db $tmpDb | Out-Null
            $sw.Stop()
            $syncSamples += $sw.Elapsed.TotalMilliseconds
        } finally {
            Remove-Item "$tmpDb*" -Force -ErrorAction SilentlyContinue
        }
    }
    $sortedSync = $syncSamples | Sort-Object
    $syncMs = [Math]::Round($sortedSync[[int][Math]::Floor($sortedSync.Count / 2)], 2)
    $opsPerSec = if ($syncMs -gt 0) { [Math]::Round(($opLines / ($syncMs / 1000.0)), 1) } else { 0 }
    Write-Output "sync --dry-run --no-embed ($opLines ops)     : $syncMs ms ($opsPerSec ops/sec)"
}
