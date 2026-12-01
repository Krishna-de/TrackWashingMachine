using System.Globalization;
using TrackWashingMachine.Models;

namespace TrackWashingMachine.Data;

public class PaymentRepository
{
    static DateTime? ParsePaidAt(System.Data.Common.DbDataReader r, int col) =>
        r.IsDBNull(col) || r.GetString(col).Length == 0
            ? null
            : DateTime.Parse(r.GetString(col), null, DateTimeStyles.RoundtripKind);
    private readonly SqliteDb _db;
    private const int    MinCycleMinutes = 5;     // cycles ≤ 5 min are free
    private const double BlockMinutes    = 60.0;  // each billing block = 60 min
    private const double BlockRate       = 0.50;  // €0.50 per 60-min block

    public PaymentRepository(SqliteDb db) => _db = db;

    /// <summary>Returns billing summary for every non-admin user for the given month (yyyy-MM).</summary>
    public async Task<List<MonthlyBill>> GetMonthlyBillsAsync(string month)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();

        // Sum completed cycle durations per user for the month
        var cmd = conn.CreateCommand();
        // Query 1: main billing per user for the month
        cmd.CommandText = """
            SELECT
                u.Id,
                u.Username,
                u.Apartment,
                COUNT(c.Id)                                                                                    AS CycleCount,
                COALESCE(SUM((julianday(c.EndTime)-julianday(c.StartTime))*24.0), 0)                           AS TotalHours,
                COALESCE(SUM(c.EnergyUsedKWh), 0)                                                             AS TotalKWh,
                COALESCE(SUM(CEIL(MAX(0.0,((julianday(c.EndTime)-julianday(c.StartTime))*1440-5)/60.0))*0.50), 0) AS AmountDue,
                p.Id                                                                                           AS PaymentId,
                COALESCE(p.AmountPaid, 0)                                                                      AS AmountPaid,
                COALESCE(p.Notes, '')                                                                          AS Notes,
                p.PaidAt                                                                                       AS PaidAt
            FROM Users u
            LEFT JOIN ConsumptionRecords c
                ON c.UserId = u.Id
                AND c.EndTime IS NOT NULL
                AND substr(c.StartTime, 1, 7) = $month
                AND (julianday(c.EndTime)-julianday(c.StartTime))*1440 >= $minMin
            LEFT JOIN Payments p ON p.UserId = u.Id AND p.Month = $month
            WHERE u.IsAdmin = 0 AND u.IsArchived = 0
            GROUP BY u.Id
            ORDER BY u.Apartment, u.Username
        """;
        cmd.Parameters.AddWithValue("$month",  month);
        cmd.Parameters.AddWithValue("$minMin", MinCycleMinutes);

        using var r = await cmd.ExecuteReaderAsync();
        var list = new List<MonthlyBill>();
        while (await r.ReadAsync())
        {
            list.Add(new MonthlyBill
            {
                UserId     = r.GetInt32(0),
                Username   = r.GetString(1),
                Apartment  = r.IsDBNull(2) ? "" : r.GetString(2),
                Month      = month,
                CycleCount = r.GetInt32(3),
                TotalHours = r.GetDouble(4),
                TotalKWh   = r.GetDouble(5),
                AmountDue  = Math.Round(r.GetDouble(6), 2),
                PaymentId  = r.IsDBNull(7) ? null : r.GetInt32(7),
                AmountPaid = r.GetDouble(8),
                Notes      = r.IsDBNull(9) ? "" : r.GetString(9),
                PaidAt     = ParsePaidAt(r, 10)
            });
        }

        // Query 2: available credit per user (overpaid months other than current)
        var creditCmd = conn.CreateCommand();
        creditCmd.CommandText = $"""
            SELECT p.UserId, ROUND(SUM(p.AmountPaid - due.MonthDue), 2) AS Credit
            FROM Payments p
            JOIN (
                SELECT UserId, substr(StartTime,1,7) AS Month,
                       SUM(CEIL(MAX(0.0,((julianday(EndTime)-julianday(StartTime))*1440-5)/60.0))*0.50) AS MonthDue
                FROM ConsumptionRecords
                WHERE EndTime IS NOT NULL
                  AND (julianday(EndTime)-julianday(StartTime))*1440 >= {MinCycleMinutes}
                GROUP BY UserId, substr(StartTime,1,7)
            ) due ON due.UserId = p.UserId AND due.Month = p.Month
            WHERE p.AmountPaid > due.MonthDue + 0.001
              AND p.Month != '{month}'
            GROUP BY p.UserId
        """;
        using var cr = await creditCmd.ExecuteReaderAsync();
        var credits = new Dictionary<int, double>();
        while (await cr.ReadAsync())
            credits[cr.GetInt32(0)] = Math.Round(cr.GetDouble(1), 2);

        foreach (var b in list)
            b.AvailableCredit = credits.GetValueOrDefault(b.UserId, 0);

        return list;
    }

    /// <summary>Upsert payment record for a user+month.</summary>
    public async Task UpsertPaymentAsync(int userId, string month, double amountPaid, string notes)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Payments (UserId, Month, AmountPaid, PaidAt, Notes)
            VALUES ($uid, $month, $paid, $at, $notes)
            ON CONFLICT(UserId, Month) DO UPDATE SET
                AmountPaid = excluded.AmountPaid,
                PaidAt     = excluded.PaidAt,
                Notes      = excluded.Notes
        """;
        cmd.Parameters.AddWithValue("$uid",   userId);
        cmd.Parameters.AddWithValue("$month", month);
        cmd.Parameters.AddWithValue("$paid",  amountPaid);
        cmd.Parameters.AddWithValue("$at",    amountPaid > 0 ? (object)DateTime.UtcNow.ToString("o") : DBNull.Value);
        cmd.Parameters.AddWithValue("$notes", notes);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Removes a payment entirely, for a mis-entered amount. Setting the amount to 0
    /// would leave a zero row that still reads as "a payment was recorded"; deleting it
    /// restores the month to never-paid, which is what correcting a mistake means.
    /// Returns true if a row was actually removed.
    /// </summary>
    public async Task<bool> DeletePaymentAsync(int userId, string month)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Payments WHERE UserId = $uid AND Month = $month";
        cmd.Parameters.AddWithValue("$uid",   userId);
        cmd.Parameters.AddWithValue("$month", month);
        return await cmd.ExecuteNonQueryAsync() > 0;
    }

    /// <summary>Billing summary for a single user for a given month.</summary>
    public async Task<MonthlyBill?> GetUserMonthlyBillAsync(int userId, string month)
    {
        var all = await GetMonthlyBillsForUserAsync(userId, month);
        return all.FirstOrDefault();
    }

    private async Task<List<MonthlyBill>> GetMonthlyBillsForUserAsync(int userId, string month)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                u.Id, u.Username, u.Apartment,
                COUNT(c.Id),
                COALESCE(SUM((julianday(c.EndTime)-julianday(c.StartTime))*24.0), 0),
                COALESCE(SUM(c.EnergyUsedKWh), 0),
                COALESCE(SUM(CEIL(MAX(0.0,((julianday(c.EndTime)-julianday(c.StartTime))*1440-5)/60.0))*0.50),0),
                p.Id,
                COALESCE(p.AmountPaid, 0),
                COALESCE(p.Notes, ''),
                p.PaidAt
            FROM Users u
            LEFT JOIN ConsumptionRecords c
                ON c.UserId = u.Id AND c.EndTime IS NOT NULL
                AND substr(c.StartTime, 1, 7) = $month
                AND (julianday(c.EndTime)-julianday(c.StartTime))*1440 >= $minMin
            LEFT JOIN Payments p ON p.UserId = u.Id AND p.Month = $month
            WHERE u.Id = $uid
            GROUP BY u.Id
        """;
        cmd.Parameters.AddWithValue("$month", month);
        cmd.Parameters.AddWithValue("$uid", userId);
        cmd.Parameters.AddWithValue("$minMin", MinCycleMinutes);

        using var r = await cmd.ExecuteReaderAsync();
        var list = new List<MonthlyBill>();
        while (await r.ReadAsync())
            list.Add(new MonthlyBill
            {
                UserId     = r.GetInt32(0),
                Username   = r.GetString(1),
                Apartment  = r.IsDBNull(2) ? "" : r.GetString(2),
                Month      = month,
                CycleCount = r.GetInt32(3),
                TotalHours = r.GetDouble(4),
                TotalKWh   = r.GetDouble(5),
                AmountDue  = Math.Round(r.GetDouble(6), 2),
                PaymentId  = r.IsDBNull(7) ? null : r.GetInt32(7),
                AmountPaid = r.GetDouble(8),
                Notes      = r.IsDBNull(9) ? "" : r.GetString(9),
                PaidAt     = ParsePaidAt(r, 10)
            });
        return list;
    }

    /// <summary>
    /// Cumulative lifetime balance for every non-admin user (archived included).
    /// Months come from a UNION of usage months and payment months, so a month that has a
    /// payment but no cycles — e.g. a move-out settlement — is still counted. Credits from
    /// overpaid months net against debts from unpaid ones, giving the true amount owed.
    /// </summary>
    public async Task<List<UserBalance>> GetUserBalancesAsync()
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH usage AS (
                SELECT UserId,
                       substr(StartTime, 1, 7)                                                       AS Month,
                       COUNT(*)                                                                      AS CycleCount,
                       SUM((julianday(EndTime)-julianday(StartTime))*24.0)                           AS TotalHours,
                       COALESCE(SUM(EnergyUsedKWh), 0)                                               AS TotalKWh,
                       SUM(CEIL(MAX(0.0,((julianday(EndTime)-julianday(StartTime))*1440-5)/60.0))*0.50) AS AmountDue
                FROM ConsumptionRecords
                WHERE EndTime IS NOT NULL
                  AND (julianday(EndTime)-julianday(StartTime))*1440 >= $minMin
                GROUP BY UserId, Month
            ),
            ledger AS (
                SELECT UserId, Month FROM usage
                UNION
                SELECT UserId, Month FROM Payments
            )
            SELECT
                u.Id, u.Username, COALESCE(u.Apartment, ''), u.IsArchived,
                l.Month,
                COALESCE(g.CycleCount, 0),
                COALESCE(g.TotalHours, 0),
                COALESCE(g.TotalKWh,   0),
                COALESCE(g.AmountDue,  0),
                COALESCE(p.AmountPaid, 0),
                COALESCE(p.Notes, ''),
                p.PaidAt
            FROM ledger l
            JOIN Users u    ON u.Id = l.UserId AND u.IsAdmin = 0
            LEFT JOIN usage g   ON g.UserId = l.UserId AND g.Month = l.Month
            LEFT JOIN Payments p ON p.UserId = l.UserId AND p.Month = l.Month
            ORDER BY u.Apartment, u.Username, l.Month
        """;
        cmd.Parameters.AddWithValue("$minMin", MinCycleMinutes);

        using var r = await cmd.ExecuteReaderAsync();
        var byUser = new Dictionary<int, UserBalance>();
        while (await r.ReadAsync())
        {
            var id = r.GetInt32(0);
            if (!byUser.TryGetValue(id, out var ub))
            {
                ub = new UserBalance
                {
                    UserId     = id,
                    Username   = r.GetString(1),
                    Apartment  = r.GetString(2),
                    IsArchived = r.GetInt32(3) != 0
                };
                byUser[id] = ub;
            }

            var due  = Math.Round(r.GetDouble(8), 2);
            var paid = Math.Round(r.GetDouble(9), 2);
            ub.TotalDue  = Math.Round(ub.TotalDue  + due,  2);
            ub.TotalPaid = Math.Round(ub.TotalPaid + paid, 2);
            ub.Months.Add(new UserMonthHistory
            {
                Month      = r.GetString(4),
                CycleCount = r.GetInt32(5),
                TotalHours = r.GetDouble(6),
                TotalKWh   = r.GetDouble(7),
                AmountDue  = due,
                AmountPaid = paid,
                Notes      = r.IsDBNull(10) ? "" : r.GetString(10),
                PaidAt     = ParsePaidAt(r, 11)
            });
        }
        return byUser.Values
            .OrderBy(b => b.Apartment)
            .ThenBy(b => b.Username)
            .ToList();
    }

    /// <summary>Returns unpaid bills from prior months across all non-admin users.</summary>
    public async Task<List<OverdueBill>> GetOutstandingAsync()
    {
        var currentMonth = DateTime.UtcNow.ToString("yyyy-MM");
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                u.Id, u.Username, u.Apartment,
                substr(c.StartTime, 1, 7) AS Month,
                SUM(CEIL(MAX(0.0,((julianday(c.EndTime)-julianday(c.StartTime))*1440-5)/60.0))*0.50) AS AmountDue,
                COALESCE(p.AmountPaid, 0) AS AmountPaid
            FROM Users u
            JOIN ConsumptionRecords c ON c.UserId = u.Id AND c.EndTime IS NOT NULL
                AND (julianday(c.EndTime)-julianday(c.StartTime))*1440 >= $minMin
            LEFT JOIN Payments p ON p.UserId = u.Id AND p.Month = substr(c.StartTime, 1, 7)
            WHERE u.IsAdmin = 0
              AND substr(c.StartTime, 1, 7) < $curr
            GROUP BY u.Id, substr(c.StartTime, 1, 7)
            ORDER BY Month DESC, u.Apartment, u.Username
        """;
        cmd.Parameters.AddWithValue("$curr",   currentMonth);
        cmd.Parameters.AddWithValue("$minMin", MinCycleMinutes);
        using var r = await cmd.ExecuteReaderAsync();
        var list = new List<OverdueBill>();
        while (await r.ReadAsync())
        {
            var amountDue  = Math.Round(r.GetDouble(4), 2);
            var amountPaid = r.GetDouble(5);
            var balance    = Math.Round(amountDue - amountPaid, 2);
            if (balance > 0.001)
                list.Add(new OverdueBill
                {
                    UserId    = r.GetInt32(0),
                    Username  = r.GetString(1),
                    Apartment = r.IsDBNull(2) ? "" : r.GetString(2),
                    Month     = r.GetString(3),
                    Balance   = balance
                });
        }
        return list;
    }

    /// <summary>Outstanding (unpaid) months for a single user, oldest first.</summary>
    public async Task<List<UserMonthHistory>> GetUserOutstandingAsync(int userId)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                substr(c.StartTime, 1, 7) AS Month,
                COUNT(c.Id),
                SUM((julianday(c.EndTime)-julianday(c.StartTime))*24.0),
                COALESCE(SUM(c.EnergyUsedKWh), 0),
                SUM(CEIL(MAX(0.0,((julianday(c.EndTime)-julianday(c.StartTime))*1440-5)/60.0))*0.50) AS AmountDue,
                COALESCE(p.AmountPaid, 0) AS AmountPaid,
                COALESCE(p.Notes, ''),
                p.PaidAt
            FROM ConsumptionRecords c
            LEFT JOIN Payments p ON p.UserId = c.UserId AND p.Month = substr(c.StartTime, 1, 7)
            WHERE c.UserId = $uid AND c.EndTime IS NOT NULL
              AND (julianday(c.EndTime)-julianday(c.StartTime))*1440 >= $minMin
            GROUP BY substr(c.StartTime, 1, 7)
            HAVING AmountDue - COALESCE(p.AmountPaid, 0) > 0.001
            ORDER BY Month ASC
        """;
        cmd.Parameters.AddWithValue("$uid",    userId);
        cmd.Parameters.AddWithValue("$minMin", MinCycleMinutes);
        using var r = await cmd.ExecuteReaderAsync();
        var list = new List<UserMonthHistory>();
        while (await r.ReadAsync())
            list.Add(new UserMonthHistory
            {
                Month      = r.GetString(0),
                CycleCount = r.GetInt32(1),
                TotalHours = r.IsDBNull(2) ? 0 : r.GetDouble(2),
                TotalKWh   = r.GetDouble(3),
                AmountDue  = Math.Round(r.GetDouble(4), 2),
                AmountPaid = r.GetDouble(5),
                Notes      = r.IsDBNull(6) ? "" : r.GetString(6),
                PaidAt     = ParsePaidAt(r, 7)
            });
        return list;
    }

    /// <summary>Record a settlement payment distributed oldest-month-first.</summary>
    public async Task SettleUserDebtsAsync(int userId, double totalAmount, string notes)
    {
        var months = await GetUserOutstandingAsync(userId);
        var remaining = totalAmount;
        foreach (var m in months)
        {
            if (remaining <= 0.001) break;
            var balance = Math.Round(m.AmountDue - m.AmountPaid, 2);
            var pay     = Math.Round(Math.Min(remaining, balance), 2);
            await UpsertPaymentAsync(userId, m.Month, Math.Round(m.AmountPaid + pay, 2), notes);
            remaining = Math.Round(remaining - pay, 2);
        }
    }

    /// <summary>
    /// Full billing history for a user. Months come from a UNION of usage months and payment
    /// months so a payment recorded against a month with no cycles — e.g. a move-out
    /// settlement — still shows up instead of silently vanishing from the statement.
    /// </summary>
    public async Task<List<UserMonthHistory>> GetUserFullHistoryAsync(int userId)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH usage AS (
                SELECT substr(StartTime, 1, 7)                                                       AS Month,
                       COUNT(*)                                                                      AS CycleCount,
                       SUM((julianday(EndTime)-julianday(StartTime))*24.0)                           AS TotalHours,
                       COALESCE(SUM(EnergyUsedKWh), 0)                                               AS TotalKWh,
                       SUM(CEIL(MAX(0.0,((julianday(EndTime)-julianday(StartTime))*1440-5)/60.0))*0.50) AS AmountDue
                FROM ConsumptionRecords
                WHERE UserId = $uid AND EndTime IS NOT NULL
                  AND (julianday(EndTime)-julianday(StartTime))*1440 >= $minMin
                GROUP BY Month
            ),
            ledger AS (
                SELECT Month FROM usage
                UNION
                SELECT Month FROM Payments WHERE UserId = $uid
            )
            SELECT
                l.Month,
                COALESCE(g.CycleCount, 0),
                COALESCE(g.TotalHours, 0),
                COALESCE(g.TotalKWh,   0),
                COALESCE(g.AmountDue,  0),
                COALESCE(p.AmountPaid, 0),
                COALESCE(p.Notes, ''),
                p.PaidAt
            FROM ledger l
            LEFT JOIN usage g    ON g.Month = l.Month
            LEFT JOIN Payments p ON p.Month = l.Month AND p.UserId = $uid
            ORDER BY l.Month DESC
        """;
        cmd.Parameters.AddWithValue("$uid",    userId);
        cmd.Parameters.AddWithValue("$minMin", MinCycleMinutes);
        using var r = await cmd.ExecuteReaderAsync();
        var list = new List<UserMonthHistory>();
        while (await r.ReadAsync())
            list.Add(new UserMonthHistory
            {
                Month      = r.GetString(0),
                CycleCount = r.GetInt32(1),
                TotalHours = r.IsDBNull(2) ? 0 : r.GetDouble(2),
                TotalKWh   = r.GetDouble(3),
                AmountDue  = Math.Round(r.GetDouble(4), 2),
                AmountPaid = r.GetDouble(5),
                Notes      = r.IsDBNull(6) ? "" : r.GetString(6),
                PaidAt     = ParsePaidAt(r, 7)
            });
        return list;
    }

    /// <summary>
    /// Bank-statement ledger for one user: every cycle as a charge and every payment as a
    /// credit, oldest first, with a running balance. Because the billing ceiling is applied
    /// per cycle and then summed, the charges within a month add up exactly to that month's
    /// AmountDue, so this reconciles with the monthly views rather than drifting from them.
    /// </summary>
    public async Task<List<LedgerEntry>> GetUserLedgerAsync(int userId)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT 'charge'                                                                 AS Kind,
                   c.StartTime                                                              AS Dt,
                   c.Id                                                                     AS RecordId,
                   c.MachineType                                                            AS Machine,
                   (julianday(c.EndTime)-julianday(c.StartTime))*1440                       AS Minutes,
                   COALESCE(c.EnergyUsedKWh, 0)                                             AS Kwh,
                   CEIL(MAX(0.0,((julianday(c.EndTime)-julianday(c.StartTime))*1440-5)/60.0))*0.50 AS Amount,
                   NULL                                                                     AS Mon,
                   NULL                                                                     AS Notes
            FROM ConsumptionRecords c
            WHERE c.UserId = $uid AND c.EndTime IS NOT NULL
              AND (julianday(c.EndTime)-julianday(c.StartTime))*1440 >= $minMin

            UNION ALL

            -- A payment with no PaidAt (legacy rows stored "") still needs a sortable
            -- position; place it late in the month it was recorded against.
            SELECT 'payment',
                   COALESCE(NULLIF(p.PaidAt, ''), p.Month || '-28T12:00:00.0000000Z'),
                   NULL, NULL, NULL, NULL,
                   p.AmountPaid,
                   p.Month,
                   COALESCE(p.Notes, '')
            FROM Payments p
            WHERE p.UserId = $uid AND p.AmountPaid > 0

            ORDER BY Dt ASC
        """;
        cmd.Parameters.AddWithValue("$uid",    userId);
        cmd.Parameters.AddWithValue("$minMin", MinCycleMinutes);

        using var r = await cmd.ExecuteReaderAsync();
        var list    = new List<LedgerEntry>();
        double running = 0;

        while (await r.ReadAsync())
        {
            var kind   = r.GetString(0);
            var amount = Math.Round(r.IsDBNull(6) ? 0 : r.GetDouble(6), 2);
            var isCharge = kind == "charge";

            running = Math.Round(running + (isCharge ? amount : -amount), 2);

            list.Add(new LedgerEntry
            {
                Date     = DateTime.Parse(r.GetString(1), null, DateTimeStyles.RoundtripKind),
                Kind     = kind,
                Charge   = isCharge ? amount : 0,
                Payment  = isCharge ? 0 : amount,
                Balance  = running,
                RecordId = r.IsDBNull(2) ? null : r.GetInt32(2),
                Machine  = r.IsDBNull(3) ? null : r.GetString(3),
                Minutes  = r.IsDBNull(4) ? null : Math.Round(r.GetDouble(4), 1),
                Kwh      = r.IsDBNull(5) ? null : Math.Round(r.GetDouble(5), 4),
                Month    = r.IsDBNull(7) ? null : r.GetString(7),
                Notes    = r.IsDBNull(8) ? null : r.GetString(8)
            });
        }
        return list;
    }

    /// <summary>Per-user payment history across all months.</summary>
    public async Task<List<Payment>> GetPaymentHistoryAsync(int userId)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, UserId, Month, AmountPaid, PaidAt, Notes
            FROM Payments
            WHERE UserId = $uid
            ORDER BY Month DESC
        """;
        cmd.Parameters.AddWithValue("$uid", userId);
        using var r = await cmd.ExecuteReaderAsync();
        var list = new List<Payment>();
        while (await r.ReadAsync())
            list.Add(new Payment
            {
                Id         = r.GetInt32(0),
                UserId     = r.GetInt32(1),
                Month      = r.GetString(2),
                AmountPaid = r.GetDouble(3),
                PaidAt     = ParsePaidAt(r, 4),
                Notes      = r.IsDBNull(5) ? "" : r.GetString(5)
            });
        return list;
    }
}
