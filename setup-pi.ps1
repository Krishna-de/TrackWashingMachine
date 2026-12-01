#Requires -Version 5.1
param(
    [Parameter(Mandatory)]
    [string]$PiHost,
    [string]$PiUser       = "laundry",
    [string]$DeployPath   = "/opt/trackwashingmachine",
    [string]$ServiceName  = "trackwashingmachine",
    [string]$PublishDir   = "$PSScriptRoot\publish",
    # No credential defaults: these used to be hard-coded here, which put a live
    # Tapo password into every copy of the repo.
    [Parameter(Mandatory)][string]$TapoUsername,
    [Parameter(Mandatory)][string]$TapoPassword,
    [Parameter(Mandatory)][string]$WasherIp,
    [Parameter(Mandatory)][string]$DryerIp
)

$ErrorActionPreference = "Stop"
$target = "${PiUser}@${PiHost}"

function SSH($cmd) {
    Write-Host "  >> $cmd" -ForegroundColor DarkGray
    & ssh.exe $target $cmd
    if ($LASTEXITCODE -ne 0) { throw "SSH failed: $cmd" }
}
function SSHq($cmd) {
    Write-Host "  >> $cmd" -ForegroundColor DarkGray
    & ssh.exe $target $cmd
}

# ── Pre-flight ─────────────────────────────────────────────────────────────

Write-Host ""
Write-Host "========================================" -ForegroundColor Cyan
Write-Host " TrackWashingMachine - Pi First Setup" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan
Write-Host " Host    : $target"
Write-Host " Deploy  : $DeployPath"
Write-Host " Service : $ServiceName"
Write-Host " Washer  : $WasherIp"
Write-Host " Dryer   : $DryerIp"
Write-Host ""

if (-not (Test-Path $PublishDir)) {
    Write-Host "ERROR: Publish folder not found: $PublishDir" -ForegroundColor Red
    Write-Host "Run: dotnet publish TrackWashingMachine\TrackWashingMachine.csproj -c Release -r linux-arm64 --self-contained true -o publish\linux-arm64" -ForegroundColor Yellow
    exit 1
}

Write-Host "Testing SSH..." -ForegroundColor DarkGray
& ssh.exe -o ConnectTimeout=8 $target "echo SSH_OK"
if ($LASTEXITCODE -ne 0) { Write-Host "Cannot reach Pi." -ForegroundColor Red; exit 1 }

# ── Step 1: Create directory ───────────────────────────────────────────────

Write-Host ""
Write-Host "[1/5] Creating $DeployPath" -ForegroundColor Yellow
SSH "sudo mkdir -p $DeployPath && sudo chown ${PiUser}:${PiUser} $DeployPath && echo dir_ok"

# ── Step 2: Copy app ───────────────────────────────────────────────────────

Write-Host ""
Write-Host "[2/5] Copying app..." -ForegroundColor Yellow
$leaf   = Split-Path $PublishDir -Leaf
$tmpDir = "/tmp/tw_setup"
SSH "mkdir -p $tmpDir"   # pre-create so scp nests as $tmpDir/$leaf/ not $tmpDir/
& scp.exe -r "$PublishDir" "${target}:${tmpDir}/"
if ($LASTEXITCODE -ne 0) { throw "SCP failed" }
SSH "cp -rf $tmpDir/$leaf/. $DeployPath/ && rm -rf $tmpDir && chmod +x $DeployPath/TrackWashingMachine && echo copy_ok"

# ── Step 3: Write appsettings.json ─────────────────────────────────────────

Write-Host ""
Write-Host "[3/5] Writing production appsettings.json..." -ForegroundColor Yellow

$tmpLocal = "$env:TEMP\appsettings_pi.json"
$json = @'
{
  "Urls": "http://0.0.0.0:8080",
  "Serilog": {
    "Using": [ "Serilog.Sinks.Console", "Serilog.Sinks.File" ],
    "MinimumLevel": {
      "Default": "Information",
      "Override": {
        "Microsoft": "Warning",
        "Microsoft.AspNetCore": "Warning",
        "System": "Warning"
      }
    },
    "WriteTo": [
      { "Name": "Console", "Args": { "outputTemplate": "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}" } },
      { "Name": "File",    "Args": { "path": "Logs/washer-.log", "rollingInterval": "Day", "retainedFileCountLimit": 14,
          "outputTemplate": "[{Timestamp:yyyy-MM-dd HH:mm:ss} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}" } }
    ],
    "Enrich": [ "FromLogContext" ]
  },
  "AllowedHosts": "*",
  "ConnectionStrings": { "Default": "Data Source=DEPLOYPATH/washer.db" },
  "Tapo": {
    "Washer": { "Ip": "WASHERIP", "Username": "TAPOUSERNAME", "Password": "TAPOPASSWORD", "StartThresholdW": 10, "EndThresholdW": 4, "EndDelaySeconds": 600 },
    "Dryer":  { "Ip": "DRYERIP",  "Username": "TAPOUSERNAME", "Password": "TAPOPASSWORD", "StartThresholdW": 10, "EndThresholdW": 4, "EndDelaySeconds": 600 }
  }
}
'@

# Substitute placeholders (avoids variable expansion inside single-quoted here-string)
$json = $json `
    -replace "DEPLOYPATH",   $DeployPath `
    -replace "WASHERIP",     $WasherIp `
    -replace "DRYERIP",      $DryerIp `
    -replace "TAPOUSERNAME", $TapoUsername `
    -replace "TAPOPASSWORD", $TapoPassword

[System.IO.File]::WriteAllText($tmpLocal, $json, [System.Text.Encoding]::UTF8)
& scp "$tmpLocal" "${target}:/tmp/appsettings_pi.json"
if ($LASTEXITCODE -ne 0) { throw "SCP appsettings failed" }
Remove-Item $tmpLocal -Force
SSH "cp /tmp/appsettings_pi.json $DeployPath/appsettings.json && rm /tmp/appsettings_pi.json && echo config_ok"

# ── Step 4: Install systemd service ───────────────────────────────────────

Write-Host ""
Write-Host "[4/5] Installing systemd service..." -ForegroundColor Yellow

$svcLocal = "$env:TEMP\${ServiceName}.service"
$svcContent = @"
[Unit]
Description=Track Washing Machine
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=$PiUser
WorkingDirectory=$DeployPath
ExecStart=$DeployPath/TrackWashingMachine
Restart=always
RestartSec=10
Environment=ASPNETCORE_ENVIRONMENT=Production
Environment=DOTNET_PRINT_TELEMETRY_MESSAGE=false
StandardOutput=null
StandardError=journal

[Install]
WantedBy=multi-user.target
"@

[System.IO.File]::WriteAllText($svcLocal, $svcContent, [System.Text.Encoding]::UTF8)
& scp "$svcLocal" "${target}:/tmp/${ServiceName}.service"
if ($LASTEXITCODE -ne 0) { throw "SCP service file failed" }
Remove-Item $svcLocal -Force

SSH "sudo mv /tmp/${ServiceName}.service /etc/systemd/system/${ServiceName}.service"
SSH "sudo systemctl daemon-reload"
SSH "sudo systemctl enable $ServiceName && echo enabled_ok"

# ── Step 5: Start service ──────────────────────────────────────────────────

Write-Host ""
Write-Host "[5/5] Starting service..." -ForegroundColor Yellow
SSH "sudo systemctl start $ServiceName"
Start-Sleep -Seconds 4

Write-Host ""
Write-Host "--- Service Status ---" -ForegroundColor DarkGray
SSHq "sudo systemctl status $ServiceName --no-pager -l"

Write-Host ""
Write-Host "--- Recent logs ---" -ForegroundColor DarkGray
SSHq "sudo journalctl -u $ServiceName -n 20 --no-pager"

# ── Done ───────────────────────────────────────────────────────────────────

Write-Host ""
Write-Host "========================================" -ForegroundColor Green
Write-Host " Setup complete!" -ForegroundColor Green
Write-Host " URL     : http://${PiHost}:8080" -ForegroundColor Green
Write-Host " Login   : admin / admin123  <- change this!" -ForegroundColor Yellow
Write-Host " Updates : run .\deploy.ps1 -PiHost $PiHost" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Green
