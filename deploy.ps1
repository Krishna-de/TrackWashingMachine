#Requires -Version 5.1
param(
    [string]$PiHost      = "laundry.local",
    [string]$PiUser      = "laundry",
    [string]$DeployPath  = "/opt/trackwashingmachine",
    [string]$ArchivePath = "/opt/trackwashingmachine_archive",
    [string]$ServiceName = "trackwashingmachine",
    [string]$PublishDir  = "$PSScriptRoot\publish",
    # Archive choice. Left alone the script asks, as before; -Archive or -NoArchive answers
    # it up front so a deploy can run unattended (and so it can be driven by a tool that
    # cannot type into the prompt).
    [switch]$Archive,
    [switch]$NoArchive,
    # SSH key for the Pi. SSH only tries standard key names on its own, so the key is
    # passed explicitly. If this default file doesn't exist, SSH's own defaults are used.
    [string]$KeyFile     = "$env:USERPROFILE\.ssh\id_ed25519_laundry"
)

$ErrorActionPreference = "Stop"
$date   = Get-Date -Format "yyyyMMdd_HHmmss"
$target = "${PiUser}@${PiHost}"
$leaf   = Split-Path $PublishDir -Leaf
$tmpDir = "/tmp/tw_deploy_$date"

# Every ssh/scp call logs in with the SSH key (or ssh-agent) and never asks for a password.
# Without this, a key that isn't accepted made the script ask for the Pi password on each of
# its ~15 connections; now it stops at the first check with a message saying what to fix.
$sshOpts = @('-o', 'BatchMode=yes', '-o', 'ConnectTimeout=10')
if (Test-Path $KeyFile) {
    # IdentitiesOnly: offer this key only, not every key ssh-agent happens to hold.
    $sshOpts += @('-i', $KeyFile, '-o', 'IdentitiesOnly=yes')
    $keyLabel = $KeyFile
} elseif ($PSBoundParameters.ContainsKey('KeyFile')) {
    Write-Host "ERROR: SSH key not found: $KeyFile" -ForegroundColor Red
    exit 1
} else {
    $keyLabel = "SSH defaults (no $KeyFile)"
}

function Invoke-SSH {
    param([string]$Command, [switch]$NoThrow)
    Write-Host "  pi> $Command" -ForegroundColor DarkGray
    & ssh.exe @sshOpts $target $Command
    if (-not $NoThrow -and $LASTEXITCODE -ne 0) {
        throw "SSH failed (exit $LASTEXITCODE): $Command"
    }
}

Write-Host ""
Write-Host "================================================" -ForegroundColor Cyan
Write-Host " TrackWashingMachine - Pi Deploy" -ForegroundColor Cyan
Write-Host "================================================" -ForegroundColor Cyan
Write-Host " Host    : $target"
Write-Host " Deploy  : $DeployPath"
Write-Host " Archive : $ArchivePath/$date"
Write-Host " Source  : $PublishDir"
Write-Host " Service : $ServiceName"
Write-Host " SSH key : $keyLabel"
Write-Host ""

# [0/5] Build
Write-Host "[0/5] Building..." -ForegroundColor Yellow
& dotnet publish "$PSScriptRoot\TrackWashingMachine\TrackWashingMachine.csproj" -c Release -r linux-arm64 --self-contained -o "$PublishDir" --nologo
if ($LASTEXITCODE -ne 0) { Write-Host "ERROR: Build failed" -ForegroundColor Red; exit 1 }

if (-not (Test-Path $PublishDir)) {
    Write-Host "ERROR: Publish folder not found after build: $PublishDir" -ForegroundColor Red
    exit 1
}

Write-Host "Testing SSH key login..." -ForegroundColor DarkGray
& ssh.exe @sshOpts $target "echo SSH_OK"
if ($LASTEXITCODE -ne 0) {
    Write-Host ""
    Write-Host "ERROR: Cannot log in to $target with an SSH key (this script never types passwords)." -ForegroundColor Red
    Write-Host "  Run this to see which step fails, then see SETUP.md section 2:" -ForegroundColor Yellow
    $keyArg = if (Test-Path $KeyFile) { "-i `"$KeyFile`" " } else { "" }
    Write-Host "    ssh.exe -v $keyArg$target `"echo ok`""
    Write-Host "  'Permission denied (publickey,password)' -> the Pi does not have this PC's public key"
    Write-Host "  'UNPROTECTED PRIVATE KEY FILE'           -> fix the key file's Windows permissions"
    Write-Host "  'Enter passphrase for key'               -> start ssh-agent and run ssh-add once"
    exit 1
}

# [1/5] Archive (optional)
Write-Host ""
if ($Archive -and $NoArchive) {
    Write-Host "ERROR: pass -Archive or -NoArchive, not both." -ForegroundColor Red
    exit 1
}
if     ($Archive)   { $doArchive = $true;  Write-Host "[1/5] Archiving (-Archive)." }
elseif ($NoArchive) { $doArchive = $false; Write-Host "[1/5] Skipping archive (-NoArchive)." }
else {
    $ans = Read-Host "[1/5] Archive current deployment before updating? [Y/n]"
    $doArchive = ($ans -ne 'n' -and $ans -ne 'N')
}
if ($doArchive) {
    Write-Host "  Archiving to $ArchivePath/$date ..." -ForegroundColor Yellow
    Invoke-SSH "sudo mkdir -p $ArchivePath && sudo cp -r $DeployPath $ArchivePath/$date && echo archive_ok"
} else {
    Write-Host "  Skipped." -ForegroundColor DarkGray
}

# [2/5] Backup appsettings.json
Write-Host ""
Write-Host "[2/5] Backing up appsettings.json..." -ForegroundColor Yellow
Invoke-SSH "sudo cp $DeployPath/appsettings.json /tmp/appsettings_bak_$date.json && echo config_backed_up"

# [3/5] Stop service
Write-Host ""
Write-Host "[3/5] Stopping service..." -ForegroundColor Yellow
Invoke-SSH "sudo systemctl stop $ServiceName && echo stopped"

# [4/5] Upload and sync only changed files
Write-Host ""
Write-Host "[4/5] Uploading..." -ForegroundColor Yellow
Invoke-SSH "sudo mkdir -p $tmpDir && sudo chown ${PiUser}:${PiUser} $tmpDir"
& scp.exe @sshOpts -C -r "$PublishDir" "${target}:${tmpDir}/"
if ($LASTEXITCODE -ne 0) { throw "SCP failed" }

# rsync on Pi: only overwrite files that differ (checksum-based)
Write-Host "  Syncing changed files only..." -ForegroundColor DarkGray
$changed = @(& ssh.exe @sshOpts $target "sudo rsync -rl --checksum --out-format='%n' $tmpDir/$leaf/. $DeployPath/")
if ($LASTEXITCODE -ne 0) { throw "rsync failed on Pi (is rsync installed?)" }
& ssh.exe @sshOpts $target "sudo rm -rf $tmpDir" | Out-Null

if ($changed.Count -eq 0) {
    Write-Host "  No files changed - already up to date." -ForegroundColor DarkGray
} else {
    Write-Host "  Updated $($changed.Count) file(s):" -ForegroundColor DarkGray
    $changed | ForEach-Object { Write-Host "    $_" -ForegroundColor DarkGray }
}

# Restore production appsettings.json
Invoke-SSH "sudo cp /tmp/appsettings_bak_$date.json $DeployPath/appsettings.json && sudo rm /tmp/appsettings_bak_$date.json && echo config_restored"

# Fix permissions; re-apply setcap only if binary was replaced
Invoke-SSH "sudo chown -R ${PiUser}:${PiUser} $DeployPath && sudo chmod +x $DeployPath/TrackWashingMachine && echo perms_ok"
# No setcap needed: the app binds 127.0.0.1:8080 and nginx serves :80.

# Database backup script: shipped in the publish output, run by the admin Backup button
# and by cron. Strip any CRLF a Windows checkout may have added, make it executable, and
# point the 3 AM cron job at this copy (replacing any older backup-db.sh line).
Write-Host "  Installing backup script and cron job..." -ForegroundColor DarkGray
Invoke-SSH "sed -i 's/\r`$//' $DeployPath/backup-db.sh && chmod +x $DeployPath/backup-db.sh && echo backup_script_ok"
Invoke-SSH "(crontab -l 2>/dev/null | grep -v 'backup-db.sh'; echo '0 3 * * * $DeployPath/backup-db.sh >> $DeployPath/Logs/backup.log 2>&1') | crontab - && echo backup_cron_ok"
# When nothing is missing the remote command prints nothing at all, and ssh then returns
# $null. Calling .Trim() on that threw, and with $ErrorActionPreference = "Stop" the script
# died here -- after the service had been stopped and before it was started again, leaving
# the app down and nginx serving 502 with no error shown beyond this line. Out-String gives
# a string whatever comes back, including nothing.
$missing = ((& ssh.exe @sshOpts $target "for t in sqlite3 rclone; do command -v `$t >/dev/null || printf '%s ' `$t; done") | Out-String).Trim()
if ($missing) {
    Write-Host "  WARNING: backups will fail until these are installed on the Pi: $missing" -ForegroundColor Yellow
    Write-Host "    sqlite3: sudo apt install sqlite3 -y    rclone: see SETUP.md section 8" -ForegroundColor Yellow
}

# [5/5] Start service
Write-Host ""
Write-Host "[5/5] Starting service..." -ForegroundColor Yellow
# Clear any crash-loop backoff left over from a previous bad deploy.
Invoke-SSH "sudo systemctl reset-failed $ServiceName" -NoThrow
Invoke-SSH "sudo systemctl start $ServiceName"
Start-Sleep -Seconds 8

# Health check. The service can report 'started' and then crash-loop, so verify it is
# genuinely up and serving before declaring success -- otherwise a broken deploy looks green.
Write-Host ""
Write-Host "Verifying..." -ForegroundColor Yellow
$state = (& ssh.exe @sshOpts $target "systemctl is-active $ServiceName").Trim()
$code  = (& ssh.exe @sshOpts $target "curl -s -o /dev/null -w '%{http_code}' --max-time 10 http://127.0.0.1/").Trim()

$healthy = ($state -eq 'active') -and ($code -match '^(2|3)\d\d$')
if ($healthy) {
    Write-Host "  Service active, HTTP $code via nginx." -ForegroundColor Green
} else {
    Write-Host ""
    Write-Host "================================================" -ForegroundColor Red
    Write-Host " DEPLOY FAILED - service is not serving" -ForegroundColor Red
    Write-Host "================================================" -ForegroundColor Red
    Write-Host " systemctl is-active : $state"
    Write-Host " HTTP via nginx      : $code"
    Write-Host ""
    Write-Host "--- Recent errors ---" -ForegroundColor DarkGray
    Invoke-SSH "sudo journalctl -u $ServiceName -n 25 --no-pager" -NoThrow
    Write-Host ""
    Write-Host "Roll back with:" -ForegroundColor Yellow
    Write-Host "  ssh $target `"sudo systemctl stop $ServiceName && sudo cp -rf $ArchivePath/$date/. $DeployPath/ && sudo systemctl start $ServiceName`""
    exit 1
}

Write-Host ""
Write-Host "================================================" -ForegroundColor Green
Write-Host " Deploy complete!" -ForegroundColor Green
if ($changed.Count -gt 0) {
    Write-Host " Changed : $($changed.Count) file(s)" -ForegroundColor Green
} else {
    Write-Host " Changed : none (already up to date)" -ForegroundColor Green
}
Write-Host " Archive : $ArchivePath/$date" -ForegroundColor Green
Write-Host " URL     : http://${PiHost}" -ForegroundColor Green
Write-Host "================================================" -ForegroundColor Green
