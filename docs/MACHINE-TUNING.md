# Machine Tuning

How cycle detection works, what each setting does, and why the current values were chosen.

Edit at **`/Admin/Tuning`** (admin only). Changes take effect on the next 5-second poll —
no restart.

---

## Current settings

Applied 2026-09-26, derived from 40 real power traces (Aug–Sep 2026).

| Setting | Washer | Dryer | Meaning |
|---|---|---|---|
| Start threshold | **15 W** | **15 W** | Power must reach this to begin a cycle |
| Start debounce | **3 polls** (15 s) | **3 polls** (15 s) | Consecutive polls above the threshold before a cycle is accepted |
| End threshold | **6 W** | **8 W** | Below this counts as "not working" |
| End delay | **720 s** (12 min) | **420 s** (7 min) | How long below the end threshold before the cycle closes |
| Idle watts | **6 W** | **8 W** | Below this, with no cycle running, counts as idle |
| Idle shutoff | **600 s** (10 min) | **600 s** (10 min) | How long idle before the plug is switched off |
| Deep-off watts | **2 W** | **2 W** | Near-zero means finished, not paused |
| Deep-off delay | **300 s** (5 min) | **180 s** (3 min) | Closes the cycle early at that level |
| Algorithm | **v2** | **v2** | `v2` or `legacy` — see [Switching algorithms](#switching-algorithms) |

### Previous settings (until 2026-09-26)

Both machines shared `start 10 W / end 4 W / delay 600 s`, with idle hardcoded at 3 W.
Three things were wrong with that — see [Why these values](#why-these-values).

---

## How detection works

1. **Claim.** A tenant presses Start. A 30-minute grace period begins so a washer can fill
   with water without being treated as idle.
2. **Cycle start.** Once power stays at or above *start threshold* for *start debounce*
   consecutive polls, the cycle opens and power sampling begins.
3. **Running.** Every poll at or above the *end threshold* marks the machine as actively
   working and resets the end-delay counter.
4. **Cycle end.** Once power stays below the *end threshold* for *end delay*, the cycle
   closes and the plug is switched off.
5. **Billing.** The cycle is billed from start to the **last poll that drew real power** —
   not to when the end delay expired. The delay is detection headroom and is never charged.
6. **Idle shutoff.** With no cycle running, if power stays below *idle watts* for
   *idle shutoff*, the plug is switched off. Suppressed during the 30-minute claim grace.

---

## Why these values

### Standby differs per machine

Measured across 52,537 samples:

| | Washer | Dryer |
|---|---|---|
| Off | 0 W | 0 W |
| Standby plateau | 3.0–3.4 W (peaks 3.9 W) | 1.5–1.6 W **and 4.2–4.5 W** |
| In-cycle low phase | 10.3–10.8 W (soak/drain) | — |
| Running peak | ~2,100 W | ~520 W |

Three consequences:

**The dryer could not end its cycle.** Its standby plateau of 4.2–4.5 W sits *above* the old
4 W end threshold, so the low-power counter never accumulated and the cycle ran until the
4-hour stale guard. `Dryer_20260920_085413` and `Dryer_20260829_090504` are both exactly
240.0 minutes with a 4.4 W tail — billed €2.00 instead of ~€1.00.

**The plug never auto-switched off.** Idle was hardcoded at 3 W, but washer standby reaches
3.9 W and dryer 4.5 W. Neither ever drops below 3 W while idle, so the idle counter never
completed.

**The washer had 0.1 W of margin.** Standby peaked at 3.9 W against a 4 W threshold. It
worked by luck.

The new end thresholds (6 W washer, 8 W dryer) clear each machine's standby peak with real
margin, while staying below the washer's genuine 10.3–10.8 W in-cycle soak phase — which
occurs 1–94% of the way through a trace and must *not* be mistaken for standby.

### End delay is set by mid-cycle pauses

The longest genuine pause below 20 W during a real cycle:

- Washer: **8.6 minutes** → 720 s delay
- Dryer: **2.4 minutes** → 420 s delay

Shortening these would split a real cycle into two billable ones. Lengthening them costs
nothing now that billing stops at last activity.

### Start debounce kills phantom cycles

A single spike above the old 10 W threshold opened a cycle that then sat at standby until
the end delay expired — producing a ~10 minute record with near-zero energy and a €0.50
charge. Raising the threshold alone does not fix this; the spike is brief but tall.

Requiring 3 consecutive polls separates them cleanly. Longest consecutive run at or above
15 W, across all 40 traces:

| | Longest run | Peak |
|---|---|---|
| Rejected (5 traces) | 0–2 samples | 0–97 W |
| Accepted (35 traces) | **36–2,694 samples** | 460–2,135 W |

The smallest genuine cycle has a 36-sample run — 12× the requirement. No real cycle is at
risk.

Two of the five rejections are the dryer's **anti-crease tumble**: brief 20–97 W motor
pulses every ~140 s that ran back-to-back after a real 170-minute cycle. The old threshold
re-detected them as two new billable cycles (€1.50 total).

---

## The billing rule

Unchanged by the tuning work, and identical under both algorithms:

```
minutes < 5            ->  free
otherwise              ->  ceil((minutes - 5) / 60) x EUR 0.50
```

So the first 5 minutes are free, and every *started* hour after that costs EUR 0.50.
A 40-minute wash and a 64-minute wash both cost EUR 0.50; 66 minutes costs EUR 1.00.

What the two algorithms change is **which minutes get counted**:

| | Cycle starts | Cycle billed until |
|---|---|---|
| **v2** | 3 consecutive polls above the start threshold | the last poll that drew real power |
| **legacy** | the first single poll above the start threshold | the moment the end delay expired |

Under legacy, the cool-down is inside the billed duration, so every cycle carried an extra
7-12 minutes of dead time and a single power spike became a billable ~10 minute run.

## Switching algorithms

`/Admin/Tuning` has a **Detection algorithm** toggle per machine: **Improved (v2)** or
**Legacy**. Switching replaces every value for that machine with the matching preset, so
the two are compared as they actually shipped rather than half-mixed. It takes effect on
the next poll.

| | Legacy | v2 |
|---|---|---|
| Start threshold | 10 W, no debounce | 15 W, 3 polls |
| End threshold / delay | 4 W / 600 s | 6 W / 720 s (washer), 8 W / 420 s (dryer) |
| Deep-off | none | 2 W for 300 s / 180 s |
| Idle watts | 3 W | 6 W / 8 W |
| Billed until | cool-down expiry | last real power draw |

Each completed cycle records which path closed it: the `cycle_ended` event carries
`ended_by` (`deep_off` or `end_delay`) and `cooldown_sec`.

## Plug shut-off latency

The end delay exists so a mid-cycle pause is not mistaken for the end. It also gated the
plug switching off, so the plug stayed powered for the full delay after the laundry
finished.

The deep-off fast path fixes that. Measured across all traces, mid-cycle pauses hold a few
watts (washer ~3.3 W, dryer ~4.4 W) while a finished machine falls to near zero:

| | Longest genuine mid-cycle pause below 2 W | Deep-off delay | Plug off after |
|---|---|---|---|
| Washer | 0.1 min | 300 s | 12 min -> **5 min** |
| Dryer | 0.0 min | 180 s | 7 min -> **3 min** |

The shallower 2-6 W band still falls through to the full end delay, so the 8.5 minute
washer pause is unaffected.

## Failed plug reads no longer look like zero

`GetCurrentPowerAsync` returned `0` when the plug could not be reached, which is
indistinguishable from a dead machine — a run of failures advanced the end-delay and idle
timers as though the cycle had finished. `Washer_20260828_070405` contains 68 consecutive
readings of *exactly* `0.00 W`, which is not a real measurement: an idle washer reads
~3.1 W.

`TryGetCurrentPowerAsync` now returns `null` on failure and the monitor skips the tick
entirely, holding all timers. Consecutive failures are logged.

## Billing impact

Replaying all 40 traces through the new rules:

```
billing  old €46.00  ->  new €42.50   (-€3.50, -7.6%)
real cycles wrongly split:  0
phantom cycles rejected:    4
```

Only cycles that were genuinely mis-measured change. This applies **going forward only** —
historical charges are untouched.

---

## Where settings live

In the **database** (`AppSettings` table), not `appsettings.json`.

This matters: `deploy.ps1` backs up and restores production `appsettings.json` on every
release, so anything edited there through the UI would be silently reverted by the next
deploy. Precedence is:

```
MachineTuning.Default(machine)  ->  appsettings.json  ->  AppSettings table (wins)
```

The Pi's `appsettings.json` still contains the old 10 W / 4 W / 600 s values. They are
overridden by the database and can be left alone.

### Guard rails

The API rejects values that would break detection:

- Thresholds must be greater than 0 W
- End threshold must be **below** the start threshold (otherwise a cycle ends the instant
  it begins)
- End delay: 60–3600 s
- Idle shutoff: 60–7200 s
- Start debounce: 1–60 samples

---

## Known issue: wall-clock steps

`Washer_20260926_221128.csv` recorded **negative** elapsed seconds (−6785 s) after an NTP
correction stepped the clock backwards mid-cycle. Durations are derived from wall-clock
subtraction, so such a step corrupts the record.

Partially mitigated: `EndTime` is now clamped to be no earlier than `StartTime`, so a
backwards step can no longer store a negative duration. A full fix would use a monotonic
timer for elapsed time.

---

## Re-running the analysis

Download every trace from **`/Admin/PowerLogs` → Download all**, then compare each
machine's low-power histogram against its thresholds. Traces are pruned after 31 days, so
pull them before re-tuning.

The key checks:

1. Standby plateau must sit **below** the end threshold, with margin.
2. Longest mid-cycle pause must sit **below** the end delay.
3. Longest consecutive run above the start threshold must **exceed** the debounce count for
   every genuine cycle.
