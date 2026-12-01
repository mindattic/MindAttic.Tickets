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
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\install.ps1
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\install.ps1 -Force
#>
param(
    [switch]$Force
)
$ErrorActionPreference = 'Stop'
$repo   = Resolve-Path (Join-Path $PSScriptRoot '..')
$feed   = 'C:\LocalNuGet'

# Pack from a clean export of HEAD, never the shared working tree: another session's uncommitted
# edits to src\MindAttic.Tickets* must never reach the installed global tool (M.TIX-T620). Archived
# to a zip and expanded, not piped through the pipeline: PowerShell mangles binary data in transit.
$stamp = "mindattic-tickets-clean-$([guid]::NewGuid().ToString('N'))"
$zip   = Join-Path ([IO.Path]::GetTempPath()) "$stamp.zip"
$clean = Join-Path ([IO.Path]::GetTempPath()) $stamp
try {
    git -C $repo archive --format=zip -o $zip HEAD
    if ($LASTEXITCODE -ne 0) { throw 'git archive HEAD failed; not packing.' }
    Expand-Archive -Path $zip -DestinationPath $clean -Force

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
$tools = dotnet tool list --global
if ($tools | Select-String -Pattern '^mindattic\.workflow\.cli\s') { dotnet tool uninstall --global MindAttic.Workflow.Cli | Out-Null }
if ($tools | Select-String -Pattern '^mindattic\.tickets\.cli\s') { dotnet tool uninstall --global MindAttic.Tickets.Cli | Out-Null }
dotnet tool install --global MindAttic.Tickets.Cli --add-source $feed
if ($LASTEXITCODE -ne 0) { throw 'Tool install/update failed.' }

# Temporary: a `workflow` shim beside the tool forwards to `tickets`, so callers not yet moved to the new name keep
# working (workflow.cmd for PowerShell and cmd, an extensionless script for Git Bash and the commit-msg hook).
$toolDir = Join-Path $env:USERPROFILE '.dotnet\tools'
Set-Content -Path (Join-Path $toolDir 'workflow.cmd') -Encoding ascii -Value "@echo off`r`nrem Temporary shim: MindAttic.Workflow was renamed MindAttic.Tickets (M.TIX-T120). Use 'tickets'.`r`ntickets %*"
[IO.File]::WriteAllText((Join-Path $toolDir 'workflow'), "#!/bin/sh`n# Temporary shim: MindAttic.Workflow was renamed MindAttic.Tickets (M.TIX-T120). Use 'tickets'.`nexec tickets `"`$@`"`n")

Write-Host "Installed: $(Get-Command tickets -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source) (and the temporary workflow shim)"
