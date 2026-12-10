<#
.SYNOPSIS
  Moves Desktop sessions that v0.0.3 restored to the wrong folder into the one the Store build of Claude reads.

.DESCRIPTION
  The Store (MSIX) build of Claude Desktop keeps its data in
  %LOCALAPPDATA%\Claude-Data\claude_<id>\ instead of %APPDATA%\Claude\. Account Switcher v0.0.3 always
  restored to %APPDATA%\Claude, so the sessions were on disk but Claude never showed them.

  This copies %APPDATA%\Claude\claude-code-sessions into the Store build's claude-code-sessions folder.
  It only adds files that are missing there and never replaces one that exists, so sessions made on this
  PC are left alone. archived-sessions.idx is merged (union of both lists). A deleted_<id> marker is not
  copied next to a live local_<id>.json, since it would hide that session. Safe to run more than once.

  Quit Claude Desktop first (tray icon -> Quit), then start it again after this finishes.

.PARAMETER WhatIf
  Only report what would be copied.
#>
param([switch]$WhatIf)

$ErrorActionPreference = 'Stop'
$src = Join-Path $env:APPDATA 'Claude\claude-code-sessions'
$dataRoot = Join-Path $env:LOCALAPPDATA 'Claude-Data'

if (-not (Test-Path -LiteralPath $src)) { Write-Host "Nothing to copy: $src does not exist."; exit 0 }

$stores = @(Get-ChildItem -LiteralPath $dataRoot -Directory -Filter 'claude_*' -ErrorAction SilentlyContinue)
if ($stores.Count -eq 0) { Write-Host "No Store build data folder under $dataRoot. Claude reads $src already."; exit 0 }
# More than one (e.g. a beta build): use the one Claude used last.
$store = $stores | Sort-Object {
    $cfg = Join-Path $_.FullName 'config.json'
    if (Test-Path -LiteralPath $cfg) { (Get-Item -LiteralPath $cfg).LastWriteTimeUtc } else { $_.LastWriteTimeUtc }
} -Descending | Select-Object -First 1
$dst = Join-Path $store.FullName 'claude-code-sessions'

Write-Host "From: $src"
Write-Host "To:   $dst"

$utf8 = New-Object System.Text.UTF8Encoding $false
$copied = 0; $kept = 0; $merged = 0; $skippedMarkers = 0

foreach ($f in Get-ChildItem -LiteralPath $src -Recurse -File) {
    if ($f.Name -like '*.cas-tmp') { continue }
    $rel = $f.FullName.Substring($src.Length).TrimStart('\')
    $target = Join-Path $dst $rel
    $targetDir = Split-Path $target -Parent

    if ($f.Name -eq 'archived-sessions.idx' -and (Test-Path -LiteralPath $target)) {
        $live = Get-Content -LiteralPath $target -Raw -Encoding UTF8 | ConvertFrom-Json
        $old = Get-Content -LiteralPath $f.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
        $union = @(@($live.archived) + @($old.archived) | Where-Object { $_ } | Select-Object -Unique)
        if ($union.Count -gt @($live.archived).Count) {
            $live.archived = $union
            if (-not $WhatIf) {
                $tmp = "$target.cas-tmp"
                [IO.File]::WriteAllText($tmp, ($live | ConvertTo-Json -Compress -Depth 10), $utf8)
                Move-Item -LiteralPath $tmp -Destination $target -Force
            }
            $merged++
        }
        continue
    }

    if (Test-Path -LiteralPath $target) { $kept++; continue }

    if ($f.Name -like 'deleted_*') {
        $id = $f.Name.Substring('deleted_'.Length)
        if (Test-Path -LiteralPath (Join-Path $targetDir "local_$id.json")) { $skippedMarkers++; continue }
    }

    if (-not $WhatIf) {
        New-Item -ItemType Directory -Force -Path $targetDir | Out-Null
        Copy-Item -LiteralPath $f.FullName -Destination $target
    }
    $copied++
}

$verb = if ($WhatIf) { 'Would copy' } else { 'Copied' }
Write-Host "$verb $copied file(s); kept $kept that were already there; merged $merged archive list(s); skipped $skippedMarkers delete marker(s)."
foreach ($acc in Get-ChildItem -LiteralPath $dst -Directory) {
    foreach ($org in Get-ChildItem -LiteralPath $acc.FullName -Directory) {
        $n = @(Get-ChildItem -LiteralPath $org.FullName -Filter 'local_*.json' -File).Count
        Write-Host ("  {0}\{1}: {2} sessions" -f $acc.Name.Substring(0, 8), $org.Name.Substring(0, 8), $n)
    }
}
if (-not $WhatIf) { Write-Host "Now start Claude Desktop (quit it first if it was running) to see them." }
