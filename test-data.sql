-- Test data for "test" user to demo total outstanding balance feature.
-- Login: test / admin123
--
-- Expected result:
--   Mar 2026: €2.00 due, fully paid     -> NOT shown in outstanding
--   Apr 2026: €4.00 due, €1.50 paid     -> €2.50 outstanding
--   May 2026: €2.50 due, €0.00 paid     -> €2.50 outstanding
--   Jun 2026: €2.00 due, €0.00 paid     -> €2.00 outstanding
--   TOTAL OUTSTANDING: €7.00  (Apr €2.50 + May €2.50 + Jun €2.00)
--
-- Run on Pi:
--   sqlite3 /opt/trackwashingmachine/washer.db < test-data.sql

-- Create test user (copies admin password hash so password = admin123)
INSERT OR IGNORE INTO Users (Username, PasswordHash, Apartment, IsAdmin)
SELECT 'test', PasswordHash, 'Apt 1', 0 FROM Users WHERE Username = 'admin';

-- ── March 2026: 2 cycles, fully paid ──────────────────────────────────────

-- 2h washer  → CEIL((120-5)/60)*0.50 = €1.00
INSERT INTO ConsumptionRecords (UserId, StartTime, EndTime, EnergyUsedKWh, MachineType)
SELECT Id, '2026-03-10T09:00:00Z', '2026-03-10T11:00:00Z', 0.52, 'Washer'
FROM Users WHERE Username = 'test';

-- 2h dryer   → €1.00
INSERT INTO ConsumptionRecords (UserId, StartTime, EndTime, EnergyUsedKWh, MachineType)
SELECT Id, '2026-03-18T14:00:00Z', '2026-03-18T16:00:00Z', 0.48, 'Dryer'
FROM Users WHERE Username = 'test';

-- Paid in full (€2.00)
INSERT OR REPLACE INTO Payments (UserId, Month, AmountPaid, PaidAt, Notes)
SELECT Id, '2026-03', 2.00, '2026-03-31T10:00:00Z', 'Paid in full'
FROM Users WHERE Username = 'test';

-- ── April 2026: 3 cycles, partially paid ──────────────────────────────────

-- 3h washer  → CEIL((180-5)/60)*0.50 = €1.50
INSERT INTO ConsumptionRecords (UserId, StartTime, EndTime, EnergyUsedKWh, MachineType)
SELECT Id, '2026-04-05T10:00:00Z', '2026-04-05T13:00:00Z', 0.78, 'Washer'
FROM Users WHERE Username = 'test';

-- 3h dryer   → €1.50
INSERT INTO ConsumptionRecords (UserId, StartTime, EndTime, EnergyUsedKWh, MachineType)
SELECT Id, '2026-04-12T09:00:00Z', '2026-04-12T12:00:00Z', 0.71, 'Dryer'
FROM Users WHERE Username = 'test';

-- 2h washer  → €1.00
INSERT INTO ConsumptionRecords (UserId, StartTime, EndTime, EnergyUsedKWh, MachineType)
SELECT Id, '2026-04-22T15:00:00Z', '2026-04-22T17:00:00Z', 0.53, 'Washer'
FROM Users WHERE Username = 'test';

-- Partially paid €1.50 → outstanding €2.50
INSERT OR REPLACE INTO Payments (UserId, Month, AmountPaid, PaidAt, Notes)
SELECT Id, '2026-04', 1.50, '2026-04-30T10:00:00Z', 'Partial payment'
FROM Users WHERE Username = 'test';

-- ── May 2026: 2 cycles, unpaid ────────────────────────────────────────────

-- 3h washer  → €1.50
INSERT INTO ConsumptionRecords (UserId, StartTime, EndTime, EnergyUsedKWh, MachineType)
SELECT Id, '2026-05-07T10:00:00Z', '2026-05-07T13:00:00Z', 0.75, 'Washer'
FROM Users WHERE Username = 'test';

-- 2h dryer   → €1.00
INSERT INTO ConsumptionRecords (UserId, StartTime, EndTime, EnergyUsedKWh, MachineType)
SELECT Id, '2026-05-20T14:00:00Z', '2026-05-20T16:00:00Z', 0.50, 'Dryer'
FROM Users WHERE Username = 'test';

-- No payment row → outstanding €2.50

-- ── June 2026: 2 cycles, unpaid ───────────────────────────────────────────

-- 2h washer  → €1.00
INSERT INTO ConsumptionRecords (UserId, StartTime, EndTime, EnergyUsedKWh, MachineType)
SELECT Id, '2026-06-10T09:00:00Z', '2026-06-10T11:00:00Z', 0.51, 'Washer'
FROM Users WHERE Username = 'test';

-- 2h dryer   → €1.00
INSERT INTO ConsumptionRecords (UserId, StartTime, EndTime, EnergyUsedKWh, MachineType)
SELECT Id, '2026-06-20T14:00:00Z', '2026-06-20T16:00:00Z', 0.48, 'Dryer'
FROM Users WHERE Username = 'test';

-- No payment row → outstanding €2.00
