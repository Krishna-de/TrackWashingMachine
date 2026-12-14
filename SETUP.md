# TrackWashingMachine — Setup & Deployment Guide

## Overview

ASP.NET Core 9 app running on Raspberry Pi. Monitors two Tapo smart plugs (Washer + Dryer),
tracks cycles per user, bills by time, stores data in SQLite.

- **App port:** 8080
- **DB:** `/opt/trackwashingmachine/washer.db`
- **Logs:** `/opt/trackwashingmachine/Logs/`
- **Power logs (CSV):** `/opt/trackwashingmachine/PowerLogs/`
- **Archives:** `/opt/trackwashingmachine_archive/YYYYMMDD_HHMMSS/`
- **Service:** `trackwashingmachine` (systemd, auto-starts on boot)

---

## 1. Prerequisites

**Windows dev machine:**
- .NET 9 SDK
- OpenSSH client (built into Windows 10/11)
- Raspberry Pi Imager (for flashing SD card)

**Raspberry Pi:**
- Fresh Raspberry Pi OS (64-bit recommended)
- SSH enabled
- Static IP or reserved DHCP lease
- User: `laundry`

---

## 2. One-Time Windows Setup — SSH Key

Generate SSH key with no passphrase (automation requires no prompts):

```powershell
ssh-keygen -t ed25519 -f "C:\Users\<you>\.ssh\id_ed25519" -N '""'
```

Then add to Windows ssh-agent (enter passphrase once per session if you used one):

```powershell
Set-Service ssh-agent -StartupType Automatic
Start-Service ssh-agent
ssh-add C:\Users\<you>\.ssh\id_ed25519
```

Copy public key to Pi (enter Pi password this one time):

```powershell
Get-Content C:\Users\<you>\.ssh\id_ed25519.pub | ssh.exe laundry@<PI_IP> "mkdir -p ~/.ssh && cat >> ~/.ssh/authorized_keys && chmod 600 ~/.ssh/authorized_keys && chmod 700 ~/.ssh"
```

`deploy.ps1` uses `C:\Users\<you>\.ssh\id_ed25519_laundry` if that file exists (or any key you
pass with `-KeyFile`), and otherwise SSH's default key names such as `id_ed25519`. A key with any
other name is never tried automatically.

---

## 3. One-Time Pi Setup — Passwordless Sudo

SSH in manually:

```powershell
ssh.exe laundry@<PI_IP>
```

On Pi:

```bash
echo 'laundry ALL=(ALL) NOPASSWD: ALL' | sudo tee /etc/sudoers.d/laundry-nopasswd
sudo chmod 440 /etc/sudoers.d/laundry-nopasswd
exit
```

---

## 4. Build App (Windows)

```powershell
cd E:\TrackWashingMachine
dotnet publish TrackWashingMachine\TrackWashingMachine.csproj -c Release -r linux-arm64 --self-contained true -o publish\linux-arm64
```

Output goes to `publish\linux-arm64\`. Contains full .NET runtime — Pi needs no dotnet installed.

---

## 5. First-Time Deploy to Fresh Pi

Run once on a new Pi image. Creates directory, writes config, installs systemd service, starts app.

```powershell
cd E:\TrackWashingMachine
.\setup-pi.ps1 -PiHost <PI_IP> -TapoUsername "<tapo-account>" -TapoPassword "<tapo-password>"
```

**What it does:**
1. Creates `/opt/trackwashingmachine`
2. Copies app via SCP
3. Writes production `appsettings.json` (Tapo IPs + credentials)
4. Installs and enables systemd service
5. Starts service and shows status

**Default credentials baked into script:**
- Tapo username: `<your-tapo-account@example.com>`
- Washer IP: `<WASHER_IP>`
- Dryer IP: `<DRYER_IP>`
- App login: `admin` / `<set-at-first-login>` — **change after first login**

---

## 6. Updating the App (Future Deploys)

After making code changes on Windows:

```powershell
# 1. Build
dotnet publish TrackWashingMachine\TrackWashingMachine.csproj -c Release -r linux-arm64 --self-contained true -o publish\linux-arm64

# 2. Deploy (default host is laundry.local — no flag needed)
.\deploy.ps1
```

**What deploy.ps1 does:**
1. Archives current deployment to `/opt/trackwashingmachine_archive/YYYYMMDD_HHMMSS/`
2. Backs up `appsettings.json` (has real credentials — must not be overwritten)
3. Stops service
4. Copies new build
5. Restores `appsettings.json`
6. Starts service

---

## 7. Useful Pi Commands

```bash
# Service status
sudo systemctl status trackwashingmachine

# Live logs
sudo journalctl -u trackwashingmachine -f

# Restart
sudo systemctl restart trackwashingmachine

# Stop / Start
sudo systemctl stop trackwashingmachine
sudo systemctl start trackwashingmachine
```

---

## 8. DB Backup to Google Drive

### Setup rclone (once per Pi image)

**On Windows — authorize Google Drive:**

```powershell
winget install Rclone.Rclone
rclone authorize "drive"
```

Browser opens, sign in, copy the token JSON it prints.

**On Pi — configure remote:**

```bash
sudo apt install rclone -y
rclone config
```

Answers:
```
n                    # new remote
gdrive               # name
18                   # Google Drive
[Enter]              # client_id blank
[Enter]              # client_secret blank
1                    # scope: full access
[Enter]              # root_folder_id blank
[Enter]              # service_account blank
n                    # no advanced config
n                    # no auto config (headless)
[paste token JSON]   # paste from Windows rclone authorize output
n                    # not shared drive
```

Test:
```bash
rclone ls "gdrive:LaundryBackups/"
```

### Backup script

The script lives in the repo at `TrackWashingMachine/Scripts/backup-db.sh` and ships with
every publish. `deploy.ps1` installs it as `/opt/trackwashingmachine/backup-db.sh`, makes it
executable and points the daily 3 AM cron job at it (output goes to
`/opt/trackwashingmachine/Logs/backup.log`). The admin **Backup** button runs the same script.
It keeps 30 days of backups in `gdrive:LaundryBackups/`.

It needs `sqlite3` (for a consistent snapshot while the app is running) and the rclone remote above:

```bash
sudo apt install sqlite3 -y
```

To use a script somewhere else, set `"Backup": { "ScriptPath": "/path/to/backup-db.sh" }` in the
Pi's `appsettings.json`.

Verify:
```bash
crontab -l
cat /opt/trackwashingmachine/backup-db.sh
```

Test manually:
```bash
/opt/trackwashingmachine/backup-db.sh && rclone ls "gdrive:LaundryBackups/"
```

---

## 9. Restore DB from Google Drive Backup

```bash
# List available backups
rclone ls "gdrive:LaundryBackups/"

# Download
rclone copy "gdrive:LaundryBackups/laundry-backup-2026-06-23.db" /tmp/

# Restore
sudo systemctl stop trackwashingmachine
sudo cp /opt/trackwashingmachine/washer.db /opt/trackwashingmachine/washer.db.bak
sudo cp /tmp/laundry-backup-2026-06-23.db /opt/trackwashingmachine/washer.db
sudo chown laundry:laundry /opt/trackwashingmachine/washer.db
sudo systemctl start trackwashingmachine
```

### Restore from local archive (deploy archives)

```bash
# List archives
ls /opt/trackwashingmachine_archive/

# Restore DB from specific archive
sudo systemctl stop trackwashingmachine
sudo cp /opt/trackwashingmachine_archive/20260626_143022/washer.db /opt/trackwashingmachine/washer.db
sudo systemctl start trackwashingmachine
```

---

## 10. Full SD Card Backup (Clone to New Card)

Pull image from Pi to Windows over SSH:

```powershell
& ssh.exe laundry@<PI_IP> "sudo dd if=/dev/mmcblk0 bs=4M | gzip -c" | Set-Content "<repo>\pi-backup.img.gz" -Encoding Byte
```

Takes 10-30 min. Flash to new SD card with **Raspberry Pi Imager** (Choose OS → Use custom → pick `.img.gz`).

New card boots with everything: app, DB, rclone, service, cron — no setup needed.

> New SD card must be same size or larger than original.

---

## 11. Appsettings Reference

Production config lives at `/opt/trackwashingmachine/appsettings.json` on Pi.
**Never overwrite manually** — deploy.ps1 preserves it automatically.

Key settings:

| Setting | Value |
|---|---|
| Port | 8080 |
| DB | `Data Source=/opt/trackwashingmachine/washer.db` |
| Washer IP | <WASHER_IP> |
| Dryer IP | <DRYER_IP> |
| StartThresholdW | 10W |
| EndThresholdW | 4W |
| EndDelaySeconds | 600 (10 min) |
| Log retention | 14 days |

---

## 12. Hostname & Port Setup

### Set Pi hostname to `laundry`

```bash
sudo hostnamectl set-hostname laundry
sudo sed -i 's/127.0.1.1.*/127.0.1.1\tlaundry/' /etc/hosts
sudo reboot
```

After reboot: `http://laundry.local:8080`

### Hide port with nginx (access via `http://laundry.local`)

```bash
sudo apt-get install -y nginx

sudo tee /etc/nginx/sites-available/laundry << 'EOF'
server {
    listen 80 default_server;
    server_name laundry.local;

    location / {
        proxy_pass         http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_set_header   Host              $host;
        proxy_set_header   X-Real-IP         $remote_addr;
        proxy_set_header   X-Forwarded-For   $proxy_add_x_forwarded_for;
        proxy_set_header   Upgrade           $http_upgrade;
        proxy_set_header   Connection        keep-alive;
        proxy_read_timeout 300s;
    }
}
EOF

sudo ln -sf /etc/nginx/sites-available/laundry /etc/nginx/sites-enabled/laundry
sudo rm -f /etc/nginx/sites-enabled/default
sudo nginx -t
sudo systemctl enable nginx
sudo systemctl restart nginx
```

Users access via `http://laundry.local` — no port needed.

---

## 13. Troubleshooting

| Problem | Fix |
|---|---|
| Service won't start | `sudo journalctl -u trackwashingmachine -n 50 --no-pager` |
| `laundry.local` not resolving | Check avahi: `sudo systemctl status avahi-daemon` |
| nginx 502 Bad Gateway | App not running: `sudo systemctl status trackwashingmachine` |
| Port 8080 not reachable | `sudo systemctl status trackwashingmachine` |
| Tapo device not responding | Check IP in appsettings.json, ping device |
| DB locked / corrupt | Restore from Google Drive backup (section 9) |
| deploy.ps1 SSH fails | Verify key: `ssh.exe -v laundry@laundry.local "echo ok"` and read which line fails (rows below) |
| SSH asks `laundry@...'s password` | The Pi doesn't have this PC's public key: re-run the copy step in section 2 from this PC, for the `laundry` user |
| SSH says `UNPROTECTED PRIVATE KEY FILE` | Key copied from another PC with loose permissions: `icacls $HOME\.ssh\id_ed25519 /inheritance:r /grant:r "$($env:USERNAME):R"` |
| SSH asks `Enter passphrase for key` | Key has a passphrase: `Start-Service ssh-agent` then `ssh-add $HOME\.ssh\id_ed25519` (once per login), or make a key without one (section 2) |
| sudo asks password | Re-run section 3 (NOPASSWD sudoers) |
| `sudo: unable to resolve host` | Run: `sudo sed -i 's/127.0.1.1.*/127.0.1.1\tlaundry/' /etc/hosts` |
