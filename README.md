# TrackWashingMachine

Shared-laundry tracker for an apartment building. A Raspberry Pi watches two
Tapo P110 smart plugs, detects washer and dryer cycles from their power draw,
bills each tenant automatically, and lets the admin run the whole thing from a
phone or over Telegram.

ASP.NET Core 9 (Razor Pages + minimal API), SQLite, self-contained
`linux-arm64` publish, fronted by nginx.

## What it does

**Cycle detection.** Each plug is polled every 5 seconds. A cycle opens once
power stays above the start threshold for several consecutive polls, and closes
once it drops away again. Thresholds are per machine and were derived from 40
real power traces — see [docs/MACHINE-TUNING.md](docs/MACHINE-TUNING.md).

**Billing.** A rate per started hour (€0.50 to begin with, changed by the admin on
the Prices page with a start date, so past cycles keep their price), first 5 minutes free. A cycle is billed to
the last poll that drew real power, so the wind-down after a machine finishes is
never charged. A Start the machine does not follow with power draw within 15
minutes is cancelled: no charge, plug off, and the tenant presses Start again.

**End-of-cycle log.** Why and when each cycle ended (finished, anti-crease,
claim expired, plug cut, unreachable, force-ended, stopped by an admin) is
saved in the `CycleEndLog` table for 30 days, then pruned automatically.
Admins can read it at `/api/admin/cycle-end-log?machine=Dryer`.

**Finish estimate.** The home screen's countdown comes from what the machine
is doing: heated washes take about 82 min, washes without the heater about 50;
a dryer's drying phase usually takes 140 min, then a 9-minute cool-down that is
counted down exactly once it starts. See `Services/CycleEstimator.cs`.

Each tenant has one account, like a bank account: every cycle is a charge, every
payment or correction is its own entry, and the balance is charges minus entries.
Every screen — tenant and admin — shows that same balance. Payments settle the
oldest charges first, so "overdue" only counts charges from earlier months that
are still unpaid.

**Tenants** see live machine status, their account balance (owed or in credit),
and a bank-style list of every charge and payment with the running balance. They
can report any cycle that looks wrong.

**Admins** get every tenant's account, can record a payment (with the date it was
received), add a correction with a reason (credit for a faulty cycle, or undo a
payment entered by mistake), or delete a single wrong entry. Plus per-apartment
balances, tenant dispute resolution, machine tuning, and power-log export.

**Telegram** (optional) pushes cycle start/finish and tenant disputes to an admin
chat, with inline buttons to delete or trim a disputed cycle, plus `/status`,
`/health` and `/reports` commands.

## Running it locally

```bash
cp TrackWashingMachine/appsettings.Example.json TrackWashingMachine/appsettings.json
# fill in the Tapo IPs and account, then:
dotnet run --project TrackWashingMachine
```

`appsettings.json` is git-ignored because it holds live credentials. Without
Tapo details configured the app still runs and simulates power readings.

## Deploying to a Pi

First time, then for every update afterwards:

```powershell
.\setup-pi.ps1 -PiHost <PI_IP> -TapoUsername "<account>" -TapoPassword "<password>"
.\deploy.ps1
```

`deploy.ps1` builds, syncs only changed files, preserves the Pi's own
`appsettings.json`, and refuses to report success unless the service is actually
serving. Full walkthrough in [SETUP.md](SETUP.md).

## Configuration

Machine thresholds live in the **database**, not `appsettings.json` — the deploy
script restores production config on every release, so anything edited through
the admin UI at `/Admin/Tuning` would otherwise be reverted. Values in
`appsettings.json` are seed defaults only.

## Layout

```
TrackWashingMachine/
  Data/        SQLite repositories and versioned migrations
  Services/    Tapo client, machine monitors, Telegram, health
  Pages/       Razor Pages (tenant + admin)
  Models/
docs/          Machine tuning: measurements and rationale
deploy.ps1     Incremental deploy with health check
setup-pi.ps1   First-time Pi provisioning
```
