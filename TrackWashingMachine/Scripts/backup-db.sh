#!/usr/bin/env bash
# Back up the laundry database to Google Drive.
#
# Shipped with the app and installed next to it by deploy.ps1
# (/opt/trackwashingmachine/backup-db.sh). Run by:
#   - the admin "Backup" button (POST /api/admin/backup), as the service user
#   - cron, daily at 3 AM (deploy.ps1 installs the crontab line)
#
# Needs: sqlite3 (sudo apt install sqlite3) and an rclone remote named "gdrive"
# configured for the service user (see SETUP.md section 8).
#
# Optional environment overrides:
#   BACKUP_DB          database file      (default: washer.db next to this script)
#   BACKUP_REMOTE      rclone destination (default: gdrive:LaundryBackups)
#   BACKUP_KEEP_DAYS   days to keep       (default: 30)
set -euo pipefail

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
db="${BACKUP_DB:-$script_dir/washer.db}"
remote="${BACKUP_REMOTE:-gdrive:LaundryBackups}"
keep_days="${BACKUP_KEEP_DAYS:-30}"
name="laundry-backup-$(date +%Y-%m-%d).db"

fail() { echo "backup-db: $*" >&2; exit 1; }

[ -f "$db" ]                    || fail "database not found: $db"
command -v sqlite3 >/dev/null   || fail "sqlite3 is not installed (run: sudo apt install sqlite3 -y)"
command -v rclone  >/dev/null   || fail "rclone is not installed (see SETUP.md section 8)"

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

# .backup takes a consistent snapshot even while the app is writing (WAL mode);
# a plain cp of washer.db could miss recent writes or copy a torn file.
sqlite3 "$db" ".backup '$tmp/$name'" || fail "sqlite3 snapshot failed"
sqlite3 "$tmp/$name" "PRAGMA integrity_check;" | grep -qx ok || fail "snapshot failed integrity check"

rclone copyto "$tmp/$name" "$remote/$name" || fail "upload to $remote failed (is the rclone remote configured for user $(id -un)?)"

# Prune old copies. A failure here is not worth failing the backup for.
rclone delete --min-age "${keep_days}d" --include "laundry-backup-*.db" "$remote/" 2>/dev/null || echo "backup-db: warning: could not prune backups older than ${keep_days} days" >&2

size="$(du -h "$tmp/$name" | cut -f1)"
echo "Backed up $db ($size) to $remote/$name"
