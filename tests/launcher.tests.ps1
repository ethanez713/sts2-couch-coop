# Runs launch.ps1 end to end against a throwaway profile and a stub SlayTheSpire2.exe, in
# Windows PowerShell 5.1:
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests\launcher.tests.ps1
param([string]$Repo = (Split-Path $PSScriptRoot))
$ErrorActionPreference = "Stop"

if (Get-Process -Name SlayTheSpire2 -ErrorAction SilentlyContinue) { throw "Close Slay the Spire 2 first." }

$steamId = "76561190000000001"
# A space and a non-ASCII letter, as a Windows user name can have.
$sandbox = Join-Path $env:TEMP "sts2-couch tests $([char]0xEB) $PID"
$script:failures = 0
$script:stubSteam = $null

function Assert([bool]$ok, [string]$what) {
    if ($ok) { Write-Host "  ok    $what" } else { Write-Host "  FAIL  $what"; $script:failures++ }
}

function New-StubExe([string]$path) {
    Add-Type -OutputAssembly $path -OutputType ConsoleApplication -TypeDefinition @'
using System; using System.IO; using System.Threading;
static class Stub {
    static void Main(string[] args) {
        int log = Array.IndexOf(args, "--log-file");
        if (log >= 0) File.WriteAllText(args[log + 1], string.Join(" ", args));
        Thread.Sleep(int.Parse(Environment.GetEnvironmentVariable("STUB_SECONDS") ?? "0") * 1000);
    }
}
'@
}

function Write-Text([string]$path, [string]$text) {
    New-Item -ItemType Directory -Force -Path (Split-Path $path) | Out-Null
    [IO.File]::WriteAllText($path, $text)
}

function Get-Progress([int]$ascension, [string]$note) {
    "{`"max_multiplayer_ascension`": $ascension, `"preferred_multiplayer_ascension`": 0, `"note`": `"$note`"}"
}

# Each test gets a fresh profile, game folder and copy of the launcher.
function New-Sandbox {
    if (Test-Path $sandbox) { Remove-Item -Recurse -Force $sandbox }
    $env:APPDATA = Join-Path $sandbox "Roaming"
    $env:LOCALAPPDATA = Join-Path $sandbox "Local"
    $script:app = Join-Path $sandbox "app"
    $script:game = Join-Path $sandbox "steamapps\common\Slay the Spire 2"
    $script:user = Join-Path $env:APPDATA "SlayTheSpire2"
    $script:account = Join-Path $user "steam\$steamId"
    $script:steamProgress = Join-Path $account "profile1\saves\progress.save"
    $script:steamHostProgress = Join-Path $account "modded\profile1\saves\progress.save"
    $script:offlineHostProgress = Join-Path $user "default\1\modded\profile1\saves\progress.save"
    $script:clientProgress = Join-Path $user "default\1000\modded\profile1\saves\progress.save"
    $script:hostLog = Join-Path $user "logs\couch_host.log"
    $script:clientLog = Join-Path $user "logs\couch_client.log"
    Write-Text (Join-Path $app "mod\bin\CouchCoop\CouchCoop.dll") "stub"
    Copy-Item (Join-Path $Repo "launch.ps1"), (Join-Path $Repo "couch-saves.ps1") $app
    New-Item -ItemType Directory -Force -Path $game | Out-Null
    Copy-Item $script:stub (Join-Path $game "SlayTheSpire2.exe")
    Write-Text (Join-Path $account "profile.save") '{"last_profile_id": 1}'
    Write-Text (Join-Path $account "settings.save") "{`"fullscreen`": true, `"note`": `"caf$([char]0xE9)`"}"
    Write-Text $steamProgress (Get-Progress 3 "steam")
    Write-Text (Join-Path $account "profile1\saves\prefs.save") "{}"
    (Get-Item $steamProgress).LastWriteTimeUtc = [datetime]"2026-01-02T03:04:05Z"
}

function Invoke-Launcher([int]$stubSeconds, [string[]]$more) {
    $env:STUB_SECONDS = "$stubSeconds"
    $ErrorActionPreference = "Continue"
    $script:output = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $app "launch.ps1") `
        -GameDir $game -HostStartSeconds 1 @more 2>&1 | Out-String
    $script:exitCode = $LASTEXITCODE
    if ($exitCode -eq 0) { [void](Wait-Until { Test-Path $clientLog } 5) }
}

function Wait-Until([scriptblock]$condition, [int]$seconds = 20) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) { if (& $condition) { return $true }; Start-Sleep -Milliseconds 200 }
    return $false
}

function Wait-SessionClosed {
    [void](Wait-Until { -not (Get-Process -Name SlayTheSpire2 -ErrorAction SilentlyContinue) })
    [void](Wait-Until { -not (Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" | Where-Object { $_.CommandLine -like "*couch-saves.ps1*-SyncWhenClosed*" }) })
}

function Get-Text([string]$path) { [IO.File]::ReadAllText($path) }

function Test-OfflineSession {
    New-Sandbox
    Write-Text $clientProgress (Get-Progress 7 "old client")
    $settings = Get-Text (Join-Path $account "settings.save")
    Invoke-Launcher 5 -more "-Offline", "-Player1", "Ann"
    Assert ($exitCode -eq 0) "launcher succeeds: $output"
    Assert ((Get-Text $hostLog) -match "--couch-seat 0 .*--clientId 1 --fastmp host_standard") "host starts a new loopback lobby"
    Assert ((Get-Text $clientLog) -match "--couch-seat 1 .*--clientId 1000 --fastmp join") "client joins"
    Assert ((Get-Text $offlineHostProgress) -eq '{"max_multiplayer_ascension": 7, "preferred_multiplayer_ascension": 0, "note": "steam"}') "host gets Steam progress with the best co-op ascension"
    Assert ((Get-Text $clientProgress) -eq (Get-Text $offlineHostProgress)) "client gets the same progress"
    $clientSettings = Get-Text (Join-Path $user "default\1000\settings.save") | ConvertFrom-Json
    Assert ($clientSettings.note -eq "caf$([char]0xE9)" -and $clientSettings.mod_settings.mods_enabled) "client settings keep the owner's text and enable mods"
    Write-Text $offlineHostProgress (Get-Progress 8 "earned")
    Wait-SessionClosed
    Assert ((Get-Text $steamProgress) -match "earned") "host progress reaches the Steam profile"
    Assert ((Get-Item $steamProgress).LastWriteTimeUtc -eq [datetime]::Parse("2026-01-02T03:04:05Z").ToUniversalTime()) "Steam progress keeps its cloud timestamp"
    Assert ((Get-Text (Join-Path $account "settings.save")) -eq $settings) "Steam settings are untouched"
}

function Test-SteamSession {
    New-Sandbox
    $settings = Get-Text (Join-Path $account "settings.save")
    Write-Text (Join-Path (Split-Path $steamHostProgress) "current_run_mp.save.backup") "{}"
    Invoke-Launcher 5
    Assert ($exitCode -eq 0) "launcher succeeds: $output"
    Assert ((Get-Text $hostLog) -match "--couch-host load --couch-seats 2") "host resumes the run left as a .backup"
    Assert ((Get-Text $clientLog) -match "--fastmp join --couch-host-id $steamId") "client is told the host's Steam id"
    Assert ((Get-Text (Join-Path $account "settings.save") | ConvertFrom-Json).mod_settings.mods_enabled) "Steam settings carry the couch setup during the session"
    Write-Text $steamHostProgress (Get-Progress 4 "earned")
    Write-Text $steamProgress (Get-Progress 3 "played normally meanwhile")
    Wait-SessionClosed
    Assert ((Get-Text (Join-Path $account "settings.save")) -eq $settings) "Steam settings are restored exactly"
    Assert ((Get-Text $steamProgress) -match "played normally") "newer Steam progress is not overwritten"
    Assert ((Get-ChildItem (Join-Path $env:LOCALAPPDATA "sts2-couch\unsynced") | Get-Content -Raw) -match "earned") "the couch progress is kept aside"
}

function Test-OwnModdedPlayIsKept {
    New-Sandbox
    $backups = Join-Path $env:LOCALAPPDATA "sts2-couch\modded-progress"
    Invoke-Launcher 2
    Wait-SessionClosed
    Assert (-not (Get-ChildItem $backups -ErrorAction SilentlyContinue)) "a couch session alone leaves nothing to keep"
    Assert ((Get-Text $hostLog) -notmatch "--couch-perf") "frame timing is off by default"
    Write-Text $steamHostProgress (Get-Progress 5 "own modded play")
    Invoke-Launcher 2 -more "-PerfLog"
    Wait-SessionClosed
    Assert ((Get-ChildItem $backups | Get-Content -Raw) -match "own modded play") "progress from the owner's modded play is kept"
    Assert ((Get-Text $steamProgress) -notmatch "own modded play") "and never reaches the Steam profile"
    Assert ((Get-Text $hostLog) -match "--couch-perf") "-PerfLog turns frame timing on"
}

# With mods on in normal play the modded profile is the owner's own, never a copy to replace.
function Test-OwnerWhoPlaysModded {
    New-Sandbox
    Write-Text (Join-Path $account "settings.save") '{"mod_settings": {"mods_enabled": true}}'
    Write-Text $steamHostProgress (Get-Progress 5 "own modded play")
    (Get-Item $steamHostProgress).LastWriteTimeUtc = [datetime]"2026-01-02T03:04:05Z"
    Write-Text $clientProgress (Get-Progress 7 "old client")
    $unmodded = Get-Text $steamProgress
    Invoke-Launcher 5
    Assert ($exitCode -eq 0) "launcher succeeds: $output"
    Assert ((Get-Text $steamHostProgress) -match '": 7, .*own modded play') "a Steam-hosted host plays on the owner's modded progress"
    Assert ((Get-Item $steamHostProgress).LastWriteTimeUtc -eq [datetime]::Parse("2026-01-02T03:04:05Z").ToUniversalTime()) "which keeps its cloud timestamp"
    Assert ((Get-Text $clientProgress) -match "own modded play") "player 2 starts from it"
    Write-Text $steamHostProgress (Get-Progress 8 "earned with Steam")
    Wait-SessionClosed
    Assert ((Get-Text $steamHostProgress) -match "earned with Steam") "what the host earns stays"
    Assert (-not (Test-Path (Join-Path $env:LOCALAPPDATA "sts2-couch\unsynced"))) "nothing is reported as unsynced"
    Invoke-Launcher 5 -more "-Offline"
    Write-Text $offlineHostProgress (Get-Progress 9 "earned offline")
    Wait-SessionClosed
    Assert ((Get-Text $steamHostProgress) -match "earned offline") "offline progress reaches the modded profile"
    Assert ((Get-Text $steamProgress) -eq $unmodded) "the unmodded profile is untouched"
}

function Test-OneLogFromLastSession {
    New-Sandbox
    Write-Text $hostLog "last session"
    Invoke-Launcher 0 -more "-Offline"
    Assert ($exitCode -eq 0) "launcher succeeds: $output"
    Assert (@(Get-ChildItem (Join-Path $user "logs\couch-history") -Recurse -Filter couch_host.log).Count -eq 1) "the lone log is archived"
    Wait-SessionClosed
}

function Test-GameFailsToStart {
    New-Sandbox
    $settings = Get-Text (Join-Path $account "settings.save")
    Write-Text (Join-Path $game "SlayTheSpire2.exe") "not an executable"
    Invoke-Launcher 0
    Assert ($exitCode -ne 0) "launcher reports the failure"
    Wait-SessionClosed
    Assert ((Get-Text (Join-Path $account "settings.save")) -eq $settings) "Steam settings are restored"
}

# A watcher that finds the game closed while the next launch is still seeding must not touch
# that launch's settings; here the test plays the launcher by holding its lock.
function Test-WatcherWaitsForLauncher {
    New-Sandbox
    $backup = Join-Path $env:LOCALAPPDATA "sts2-couch\steam-settings.save"
    Write-Text $backup "owner settings"
    $lock = New-Object Threading.Mutex($false, "sts2-couch-saves")
    [void]$lock.WaitOne()
    try {
        Start-Process powershell.exe -WindowStyle Hidden -ArgumentList @(
            "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$app\couch-saves.ps1`"", "-SyncWhenClosed")
        Start-Sleep -Seconds 4
        Assert (Test-Path $backup) "watcher leaves the settings alone while a launcher holds the lock"
    } finally { $lock.ReleaseMutex() }
    Assert (Wait-Until { -not (Test-Path $backup) }) "watcher restores them once the lock is free"
    Wait-SessionClosed
}

$realEnv = $env:APPDATA, $env:LOCALAPPDATA
$script:stub = Join-Path ([IO.Path]::GetTempPath()) "sts2-couch-stub-$PID.exe"
New-StubExe $stub
try {
    # The launcher hosts through Steam only while a steam process runs.
    if (-not (Get-Process -Name steam -ErrorAction SilentlyContinue)) {
        $steamExe = Join-Path (New-Item -ItemType Directory -Force "$stub.d") "steam.exe"
        Copy-Item $stub $steamExe
        $env:STUB_SECONDS = "600"
        $script:stubSteam = Start-Process $steamExe -PassThru -WindowStyle Hidden
    }
    foreach ($test in "Test-OfflineSession", "Test-SteamSession", "Test-OwnModdedPlayIsKept", "Test-OwnerWhoPlaysModded", "Test-OneLogFromLastSession", "Test-GameFailsToStart", "Test-WatcherWaitsForLauncher") {
        Write-Host $test
        try { & $test } catch { Assert $false "$test threw: $_ $($_.ScriptStackTrace)" }
    }
} finally {
    Wait-SessionClosed
    $env:APPDATA, $env:LOCALAPPDATA = $realEnv
    if ($stubSteam) { Stop-Process -InputObject $stubSteam -Force; $stubSteam.WaitForExit() }
    Remove-Item -Recurse -Force $sandbox, $stub, "$stub.d" -ErrorAction SilentlyContinue
}
if ($failures) { Write-Host "$failures failed"; exit 1 }
Write-Host "all passed"
