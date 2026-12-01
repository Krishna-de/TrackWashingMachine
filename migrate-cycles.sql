-- Migration: fix bad historical cycle data
-- 1. Cap completed cycles longer than 5 hours → EndTime = StartTime + 5h
-- 2. Close stuck open cycles older than 5 hours → EndTime = StartTime + 5h
--
-- Run on Pi:
--   sqlite3 /opt/trackwashingmachine/washer.db < migrate-cycles.sql
--
-- Preview first (no changes):
--   sqlite3 /opt/trackwashingmachine/washer.db < migrate-cycles.sql | head -40

-- ── Preview affected rows ──────────────────────────────────────────────────

SELECT
    'CAP' AS Action,
    Id,
    MachineType,
    StartTime,
    EndTime,
    ROUND((julianday(EndTime) - julianday(StartTime)) * 24, 2) AS HoursDuration
FROM ConsumptionRecords
WHERE EndTime IS NOT NULL
  AND (julianday(EndTime) - julianday(StartTime)) * 24 > 5
ORDER BY StartTime DESC;

SELECT
    'CLOSE' AS Action,
    Id,
    MachineType,
    StartTime,
    NULL AS EndTime,
    ROUND((julianday('now') - julianday(StartTime)) * 24, 2) AS HoursOpen
FROM ConsumptionRecords
WHERE EndTime IS NULL
  AND (julianday('now') - julianday(StartTime)) * 24 > 5
ORDER BY StartTime DESC;

-- ── Apply fixes ────────────────────────────────────────────────────────────

-- Cap completed cycles > 5h
UPDATE ConsumptionRecords
SET EndTime = datetime(StartTime, '+5 hours')
WHERE EndTime IS NOT NULL
  AND (julianday(EndTime) - julianday(StartTime)) * 24 > 5;

SELECT 'Capped ' || changes() || ' completed cycles > 5h' AS Result;

-- Close open cycles stuck > 5h
UPDATE ConsumptionRecords
SET EndTime = datetime(StartTime, '+5 hours'), EnergyUsedKWh = 0
WHERE EndTime IS NULL
  AND (julianday('now') - julianday(StartTime)) * 24 > 5;

SELECT 'Closed ' || changes() || ' stuck open cycles > 5h' AS Result;
