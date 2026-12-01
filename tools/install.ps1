<#
.SYNOPSIS
    Packs MindAttic.Tickets (library) and MindAttic.Tickets.Cli (the `tickets` global tool) into
    C:\LocalNuGet, then installs or updates the tool so `tickets` is on PATH.
.DESCRIPTION
    The version comes from the csproj (HOUSE-LAW-1: whole numbers, major-only bumps). Packing the
    same version again overwrites the local package, so the tool is updated in place.

    Packs from a clean export of HEAD, never the shared working tree (M.TIX-T620): this checkout is
    shared with other agent sessions that may hold uncommitted edits under src\MindAttic.Tickets* at
    any time, and those lines must never ship in the installed tool. `git archive HEAD` is zipped to a
    scratch folder and expanded there, and built/packed from that clean copy instead.

    The global tool is reinstalled only when no `tickets` process is running (M.TIX-T620): another
    agent may be mid-call, and `dotnet tool uninstall` can't replace a locked exe anyway. Pass -Force
    to reinstall regardless (the caller is certain nothing is using it).

    The busy-check only guards the moment this script starts; another agent can still start a `tickets`
    call in the gap before the uninstall runs, locking the exe mid-swap. `dotnet tool uninstall`/`install`
    fail quietly in that case (an "Unhandled exception: The file exists." on their own output, exit code
    aside), so every such call here is exit-code-checked and retried a few times, and the installed exe's
    write time is compared before and after to prove the swap actually happened - not just that the
    script reached its last line (M.TIX-T677: this silent window is very likely why earlier fixes kept
    "not reaching the installed tool").
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\install.ps1
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\install.ps1 -Force
#>
param(
    [switch]$Force
)
$ErrorActionPreference = 'Stop'
$repo    = Resolve-Path (Join-Path $PSScriptRoot '..')
$feed    = 'C:\LocalNuGet'
$toolDir = Join-Path $env:USERPROFILE '.dotnet\tools'
$toolExe = Join-Path $toolDir 'tickets.exe'

# Retries a `dotnet tool` call a few times when it fails: in this fleet another agent can lock the
# installed exe mid-swap, which fails the call quietly rather than refusing outright (M.TIX-T677).
function Invoke-DotnetTool([string[]]$Arguments, [string]$Description) {
    for ($attempt = 1; $attempt -le 5; $attempt++) {
        dotnet @Arguments
        if ($LASTEXITCODE -eq 0) { return }
        if ($attempt -eq 5) { throw "$Description kept failing (exit $LASTEXITCODE) after $attempt tries - likely locked by another agent; rerun once tickets is idle." }
        Write-Host "$Description failed (exit $LASTEXITCODE), probably locked by another agent; waiting and retrying ($attempt/5)..." -ForegroundColor Yellow
        Start-Sleep -Seconds 5
    }
}

# Pack from a clean export of HEAD, never the shared working tree: another session's uncommitted
# edits to src\MindAttic.Tickets* must never reach the installed global tool (M.TIX-T620). Archived
# to a zip and expanded, not piped through the pipeline: PowerShell mangles binary data in transit.
$stamp = "mindattic-tickets-clean-$([guid]::NewGuid().ToString('N'))"
$zip   = Join-Path ([IO.Path]::GetTempPath()) "$stamp.zip"
$clean = Join-Path ([IO.Path]::GetTempPath()) $stamp
try {
    # data/ (the ticket database, its dump and attachments: ~400 MB, ~900 files) is never built or packed, and copying
    # it out made each install take tens of minutes on a busy scratch disk (M.TIX-T708), so it is left out.
    git -C $repo archive --format=zip -o $zip HEAD -- . ':(exclude)data'
    if ($LASTEXITCODE -ne 0) { throw 'git archive HEAD failed; not packing.' }
    # Not Expand-Archive: on Windows PowerShell 5.1 it took 30-60 minutes for this ~500 MB, ~1000-file export
    # (20-40 files a minute), long enough that fixes never reached the installed tool (M.TIX-T708).
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $clean)

    # Build, never test: the suite runs only when asked for (/test), not on every install (M.TIX-T409).
    dotnet build (Join-Path $clean 'MindAttic.Tickets.slnx') --configuration Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Build failed; not packing.' }

    foreach ($proj in 'src\MindAttic.Tickets\MindAttic.Tickets.csproj', 'src\MindAttic.Tickets.Cli\MindAttic.Tickets.Cli.csproj') {
        dotnet pack (Join-Path $clean $proj) --configuration Release --output $feed --nologo
        if ($LASTEXITCODE -ne 0) { throw "Pack failed: $proj" }
    }
} finally {
    Remove-Item $clean -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $zip -Force -ErrorAction SilentlyContinue
}

# A same-version repack isn't picked up from the NuGet cache, so drop the cached copies first
# (the library's too, so consumers like the Launcher restore the new build).
foreach ($id in 'mindattic.tickets.cli', 'mindattic.tickets') {
    $cache = Join-Path $env:USERPROFILE ".nuget\packages\$id"
    if (Test-Path $cache) { Remove-Item $cache -Recurse -Force }
}

# Reinstall only when safe: a running `tickets` process may be another agent mid-call, and the
# uninstall below can't replace its locked exe anyway (M.TIX-T620). -Force skips this check.
$busy = Get-Process -Name 'tickets' -ErrorAction SilentlyContinue
if ($busy -and -not $Force) {
    Write-Host "Packed to $feed, but skipped the global tool reinstall: tickets is running (PID $($busy.Id -join ', ')) - another agent may be mid-call. Rerun once it's idle, or pass -Force." -ForegroundColor Yellow
    return
}

# `tool update` skips a same-version repack ("already installed"), so reinstall instead. The tool was
# MindAttic.Workflow.Cli (command `workflow`) before the rename (M.TIX-T120); that one goes too.
$beforeTime = if (Test-Path $toolExe) { (Get-Item $toolExe).LastWriteTimeUtc } else { $null }
$tools = dotnet tool list --global
if ($tools | Select-String -Pattern '^mindattic\.workflow\.cli\s') {
    Invoke-DotnetTool @('tool', 'uninstall', '--global', 'MindAttic.Workflow.Cli') 'dotnet tool uninstall --global MindAttic.Workflow.Cli'
}
if ($tools | Select-String -Pattern '^mindattic\.tickets\.cli\s') {
    Invoke-DotnetTool @('tool', 'uninstall', '--global', 'MindAttic.Tickets.Cli') 'dotnet tool uninstall --global MindAttic.Tickets.Cli'
}
Invoke-DotnetTool @('tool', 'install', '--global', 'MindAttic.Tickets.Cli', '--add-source', $feed) 'dotnet tool install --global MindAttic.Tickets.Cli'

# Reaching here proves only that the commands returned 0, not that the exe was actually replaced (a
# lock can make dotnet report success without rewriting it, M.TIX-T677) - so check its write time moved.
if (-not (Test-Path $toolExe)) { throw "Tool install reported success but $toolExe doesn't exist." }
$afterTime = (Get-Item $toolExe).LastWriteTimeUtc
if ($beforeTime -and $afterTime -le $beforeTime) {
    throw "Tool install reported success but $toolExe's write time didn't advance ($afterTime) - the swap likely didn't happen (the exe may have been locked mid-install); rerun once tickets is idle."
}

# Temporary: a `workflow` shim beside the tool forwards to `tickets`, so callers not yet moved to the new name keep
# working (workflow.cmd for PowerShell and cmd, an extensionless script for Git Bash and the commit-msg hook).
Set-Content -Path (Join-Path $toolDir 'workflow.cmd') -Encoding ascii -Value "@echo off`r`nrem Temporary shim: MindAttic.Workflow was renamed MindAttic.Tickets (M.TIX-T120). Use 'tickets'.`r`ntickets %*"
[IO.File]::WriteAllText((Join-Path $toolDir 'workflow'), "#!/bin/sh`n# Temporary shim: MindAttic.Workflow was renamed MindAttic.Tickets (M.TIX-T120). Use 'tickets'.`nexec tickets `"`$@`"`n")

Write-Host "Installed: $toolExe (verified: write time advanced to $afterTime; and the temporary workflow shim)"
