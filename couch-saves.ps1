param([switch]$SyncWhenClosed)
$ErrorActionPreference = "Stop"

# The host window is the owner's: it saves under the Steam account's modded\ folder when it
# hosts through Steam, or under user://default/1/modded/ offline. Its progress is copied into
# the Steam profile when the game closes, so unlocks, epochs, discoveries and stats carry into
# normal play. Other seats run with Steam off under user://default/<net id>/modded/; their
# saves are throwaway copies of the owner's progress.

$userData = Join-Path $env:APPDATA "SlayTheSpire2"
$logDir = Join-Path $userData "logs"
$workDir = Join-Path $env:LOCALAPPDATA "sts2-couch"
$couchProfile = "modded\profile1"
$seedMarker = Join-Path $workDir "seed.json"
New-Item -ItemType Directory -Force -Path $logDir, $workDir | Out-Null

# Not Get-Content: Windows PowerShell 5 reads a file without a BOM as ANSI, which garbles the
# game's UTF-8 saves and any path under a non-ASCII user name.
function Read-Json([string]$path) { [IO.File]::ReadAllText($path) | ConvertFrom-Json }

$steamAccount = Get-ChildItem (Join-Path $userData "steam") -Directory -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $steamAccount) { throw "No Steam save folder under $userData\steam. Run the game through Steam once first." }
$profileId = (Read-Json (Join-Path $steamAccount.FullName "profile.save")).last_profile_id
$steamId = $steamAccount.Name
$steamSettings = Join-Path $steamAccount.FullName "settings.save"
$steamSettingsBackup = Join-Path $workDir "steam-settings.save"

# The backup exists while a Steam-hosted session runs on couch settings.
function Test-OwnerPlaysModded {
    $settings = if (Test-Path $steamSettingsBackup) { $steamSettingsBackup } else { $steamSettings }
    try { [bool](Read-Json $settings).mod_settings.mods_enabled } catch { $false }
}

# The owner's own progress. With mods on in normal play the game keeps it under modded\, which is
# then also where a Steam-hosted couch host saves.
$ownerPlaysModded = Test-OwnerPlaysModded
$steamSaves = Join-Path $steamAccount.FullName "$(if ($ownerPlaysModded) { 'modded\' })profile$profileId\saves"

function Get-CouchSaves([int]$netId) { Join-Path $userData "default\$netId\$couchProfile\saves" }

# A Steam-hosted couch host is the Steam account running modded, which the game keeps apart
# from normal play under modded\.
function Get-SteamHostSaves { Join-Path $steamAccount.FullName "modded\profile$profileId\saves" }

function Write-SyncLog([string]$message) {
    Write-Host $message
    Add-Content (Join-Path $logDir "couch_sync.log") "$(Get-Date -Format s) $message"
}

function Get-FileSha([string]$path) { (Get-FileHash -Algorithm SHA256 $path).Hash }

# Records both files as last seen in step, so a later sync can tell the host save moved and the
# Steam save did not.
function Write-SeedMarker([string]$hostSaves, [string]$steamHash, [string]$hostHash) {
    $marker = @{ hostSaves = $hostSaves; steamHash = $steamHash; hostHash = $hostHash }
    [IO.File]::WriteAllText($seedMarker, (ConvertTo-Json $marker))
}

# Only the holder reads or writes the seeded saves and settings: the launcher until the host
# window is up, then whichever watcher finds every window closed.
function Enter-SaveLock {
    $lock = New-Object Threading.Mutex($false, "sts2-couch-saves")
    # Thrown when a launcher died holding the lock. The lock is still acquired, and cleaning up
    # after that launcher is what the watcher is for.
    try { [void]$lock.WaitOne() } catch [Threading.AbandonedMutexException] { }
    return $lock
}

# The Steam-hosted couch host runs on the account's real settings.save (mods on, couch window
# layout), so the launcher keeps the owner's copy here until the session closes.
function Backup-SteamSettings { Copy-Item $steamSettings $steamSettingsBackup -Force }

function Restore-SteamSettings {
    if (-not (Test-Path $steamSettingsBackup)) { return }
    # The game falls back to settings.save.backup when settings.save fails to parse, so both get the owner's copy.
    foreach ($target in $steamSettings, "$steamSettings.backup") { Copy-Item $steamSettingsBackup $target -Force }
    Remove-Item $steamSettingsBackup
    Write-SyncLog "Restored the Steam profile's settings after a Steam-hosted couch session."
}

# Copies only when the Steam save is exactly what the couch save was seeded from: if the owner
# played normally in between, the couch save is stale and would erase that progress. It is then
# kept under the work folder instead, for manual recovery.
#
# The copy keeps the Steam file's timestamp. On launch the Steam game replaces any local save
# whose timestamp differs from the cloud copy's, and the local timestamp is the cloud's after
# every game write; a matching timestamp keeps the couch progress, which the game uploads on
# its next progress write. Run history cannot cross over: the same sync deletes local run files
# the cloud lacks, and only the game can upload one.
function Sync-HostProgressToSteam {
    if (-not (Test-Path $seedMarker)) { return }
    $marker = Read-Json $seedMarker
    if ($marker.closed) { return }
    $hostProgress = Join-Path $marker.hostSaves "progress.save"
    $steamProgress = Join-Path $steamSaves "progress.save"
    if (-not (Test-Path $hostProgress)) { return }
    $hostHash = Get-FileSha $hostProgress
    if ($hostHash -eq $marker.hostHash) { return }
    if ((Get-FileSha $steamProgress) -ne $marker.steamHash) {
        $kept = Join-Path $workDir "unsynced\progress-$(Get-Date -Format yyyyMMdd-HHmmss).save"
        New-Item -ItemType Directory -Force -Path (Split-Path $kept) | Out-Null
        Copy-Item $hostProgress $kept
        Write-SeedMarker $marker.hostSaves $marker.steamHash $hostHash
        Write-SyncLog "Steam progress changed since the couch session was seeded; couch progress was NOT copied to Steam. Kept at $kept"
        return
    }
    try { [void](ConvertFrom-Json ([IO.File]::ReadAllText($hostProgress))) }
    catch { Write-SyncLog "Couch host progress.save does not parse; not copied to Steam."; return }
    $cloudTime = (Get-Item $steamProgress).LastWriteTimeUtc
    $staged = "$steamProgress.couch.tmp"
    Copy-Item $hostProgress $staged -Force
    [IO.File]::SetLastWriteTimeUtc($staged, $cloudTime)
    Move-Item $staged $steamProgress -Force
    Write-SeedMarker $marker.hostSaves $hostHash $hostHash
    Write-SyncLog "Copied couch host progress to the Steam profile."
}

# Settings first: a sync that fails must not leave the owner's normal play on couch settings.
function Complete-CouchSession {
    Restore-SteamSettings
    Sync-HostProgressToSteam
    Close-SeedMarker
}

# After its session, a change to the host save is the owner's own modded play, which must not
# reach the Steam profile.
function Close-SeedMarker {
    if (-not (Test-Path $seedMarker)) { return }
    $marker = Read-Json $seedMarker | Add-Member -Force -PassThru -NotePropertyName closed -NotePropertyValue $true
    [IO.File]::WriteAllText($seedMarker, (ConvertTo-Json $marker))
}

# A Steam-hosted launch replaces the progress of the profile that the owner's own modded play uses.
function Backup-ModdedProgress([string]$lastCouchHash) {
    $progress = Join-Path (Get-SteamHostSaves) "progress.save"
    if (-not (Test-Path $progress)) { return }
    $backups = New-Item -ItemType Directory -Force -Path (Join-Path $workDir "modded-progress")
    $known = @($lastCouchHash) + @(Get-ChildItem $backups -File | ForEach-Object { Get-FileSha $_.FullName })
    if ($known -contains (Get-FileSha $progress)) { return }
    $kept = Join-Path $backups "progress-$(Get-Date -Format yyyyMMdd-HHmmss).save"
    Copy-Item $progress $kept
    Write-SyncLog "Kept the modded profile's progress at $kept"
}

function Test-GameRunning { [bool](Get-Process -Name SlayTheSpire2 -ErrorAction SilentlyContinue) }

if ($SyncWhenClosed) {
    do {
        while (Test-GameRunning) { Start-Sleep -Seconds 5 }
        $lock = Enter-SaveLock
        # A launcher may have started the next session while this watcher waited for the lock.
        $closed = -not (Test-GameRunning)
        if ($closed) { Complete-CouchSession }
        $lock.ReleaseMutex()
    } until ($closed)
}
