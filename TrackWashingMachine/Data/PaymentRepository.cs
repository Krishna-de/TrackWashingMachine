using System.Globalization;
using Microsoft.Data.Sqlite;
using TrackWashingMachine.Models;

namespace TrackWashingMachine.Data;

/// <summary>
/// Tenant accounts. A balance is always "every cycle charge minus every payment and
/// correction", computed at query time from <c>ConsumptionRecords</c> and
/// <c>PaymentEntries</c>. Nothing is stored per month, so no two screens can disagree.
/// </summary>
public class PaymentRepository
{
    private readonly SqliteDb _db;
    public PaymentRepository(SqliteDb db) => _db = db;

    /// <summary>Clock for "current month" decisions; replaceable in tests.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    private static readonly string Billable = BillingRules.BillableSql("c");
    private static readonly string Charge   = BillingRules.ChargeSql("c");
    private static readonly string Minutes  = BillingRules.MinutesSql("c");

    static DateTime ParseUtc(string s) =>
        DateTime.Parse(s, CultureInfo.InvariantCulture,
                       DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    // ── Accounts ────────────────────────────────────────────────────────────

    /// <summary>Account position for every tenant (archived included), apartment order.</summary>
    public Task<List<AccountSummary>> GetAccountsAsync() => QueryAccountsAsync(null);

    /// <summary>Account position for one tenant, or null if they do not exist / are an admin.</summary>
    public async Task<AccountSummary?> GetAccountAsync(int userId) =>
        (await QueryAccountsAsync(userId)).FirstOrDefault();

    private async Task<List<AccountSummary>> QueryAccountsAsync(int? userId)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            WITH ch AS (
                SELECT c.UserId,
                       COUNT(*)                                                         AS Cycles,
                       SUM({Charge})                                                    AS Charged,
                       SUM(CASE WHEN substr(c.StartTime, 1, 7) < $curr THEN {Charge} ELSE 0 END) AS ChargedBefore
                FROM ConsumptionRecords c
                WHERE {Billable}
                GROUP BY c.UserId
            ),
            pe AS (
                SELECT UserId, SUM(Amount) AS Paid FROM PaymentEntries GROUP BY UserId
            ),
            lp AS (
                SELECT e.UserId, e.PaidAt, e.Amount
                FROM PaymentEntries e
                WHERE e.Id = (SELECT x.Id FROM PaymentEntries x
                              WHERE x.UserId = e.UserId AND x.Kind = 'payment'
                              ORDER BY julianday(x.PaidAt) DESC, x.Id DESC LIMIT 1)
            )
            SELECT u.Id, u.Username, COALESCE(u.Apartment, ''), u.IsArchived,
                   COALESCE(ch.Cycles, 0), COALESCE(ch.Charged, 0), COALESCE(ch.ChargedBefore, 0),
                   COALESCE(pe.Paid, 0), lp.PaidAt, lp.Amount
            FROM Users u
            LEFT JOIN ch ON ch.UserId = u.Id
            LEFT JOIN pe ON pe.UserId = u.Id
            LEFT JOIN lp ON lp.UserId = u.Id
            WHERE u.IsAdmin = 0 {(userId.HasValue ? "AND u.Id = $uid" : "")}
            ORDER BY COALESCE(u.Apartment, ''), u.Username
        """;
        cmd.Parameters.AddWithValue("$curr", UtcNow().ToString("yyyy-MM", CultureInfo.InvariantCulture));
        if (userId.HasValue) cmd.Parameters.AddWithValue("$uid", userId.Value);

        using var r = await cmd.ExecuteReaderAsync();
        var list = new List<AccountSummary>();
        while (await r.ReadAsync())
        {
            var charged       = Math.Round(r.GetDouble(5), 2);
            var chargedBefore = Math.Round(r.GetDouble(6), 2);
            var paid          = Math.Round(r.GetDouble(7), 2);
            list.Add(new AccountSummary
            {
                UserId       = r.GetInt32(0),
                Username     = r.GetString(1),
                Apartment    = r.GetString(2),
                IsArchived   = r.GetInt32(3) != 0,
                CycleCount   = r.GetInt32(4),
                TotalCharged = charged,
                TotalPaid    = paid,
                // Payments settle the oldest charges first, so whatever is left of the
                // charges from before this month is late.
                Overdue      = Math.Max(0, Math.Round(chargedBefore - paid, 2)),
                LastPaymentAt     = r.IsDBNull(8) ? null : ParseUtc(r.GetString(8)),
                LastPaymentAmount = r.IsDBNull(9) ? null : Math.Round(r.GetDouble(9), 2)
            });
        }
        return list;
    }

    // ── Month view ──────────────────────────────────────────────────────────

    /// <summary>
    /// The billing page for one month (yyyy-MM): each tenant's usage and charges that
    /// month, what they paid that month, and their balance before, after and today.
    /// Current tenants are always listed; moved-out tenants only while they still have
    /// activity in the month or a balance either way.
    /// </summary>
    public async Task<List<MonthlyBill>> GetMonthlyBillsAsync(string month)
    {
        var accounts = (await GetAccountsAsync()).ToDictionary(a => a.UserId);

        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            WITH chm AS (
                SELECT c.UserId, COUNT(*) AS Cycles, SUM({Minutes}) / 60.0 AS Hours,
                       SUM(COALESCE(c.EnergyUsedKWh, 0)) AS Kwh, SUM({Charge}) AS Charged
                FROM ConsumptionRecords c
                WHERE {Billable} AND substr(c.StartTime, 1, 7) = $month
                GROUP BY c.UserId
            ),
            chb AS (
                SELECT c.UserId, SUM({Charge}) AS Charged
                FROM ConsumptionRecords c
                WHERE {Billable} AND substr(c.StartTime, 1, 7) < $month
                GROUP BY c.UserId
            ),
            pem AS (SELECT UserId, SUM(Amount) AS Paid FROM PaymentEntries
                    WHERE substr(PaidAt, 1, 7) = $month GROUP BY UserId),
            peb AS (SELECT UserId, SUM(Amount) AS Paid FROM PaymentEntries
                    WHERE substr(PaidAt, 1, 7) < $month GROUP BY UserId)
            SELECT u.Id,
                   COALESCE(chm.Cycles, 0), COALESCE(chm.Hours, 0), COALESCE(chm.Kwh, 0),
                   COALESCE(chm.Charged, 0), COALESCE(pem.Paid, 0),
                   COALESCE(chb.Charged, 0) - COALESCE(peb.Paid, 0) AS Opening
            FROM Users u
            LEFT JOIN chm ON chm.UserId = u.Id
            LEFT JOIN chb ON chb.UserId = u.Id
            LEFT JOIN pem ON pem.UserId = u.Id
            LEFT JOIN peb ON peb.UserId = u.Id
            WHERE u.IsAdmin = 0
        """;
        cmd.Parameters.AddWithValue("$month", month);

        using var r = await cmd.ExecuteReaderAsync();
        var list = new List<MonthlyBill>();
        while (await r.ReadAsync())
        {
            if (!accounts.TryGetValue(r.GetInt32(0), out var acct)) continue;
            var bill = new MonthlyBill
            {
                UserId         = acct.UserId,
                Username       = acct.Username,
                Apartment      = acct.Apartment,
                IsArchived     = acct.IsArchived,
                Month          = month,
                CycleCount     = r.GetInt32(1),
                TotalHours     = r.GetDouble(2),
                TotalKWh       = r.GetDouble(3),
                Charged        = Math.Round(r.GetDouble(4), 2),
                Paid           = Math.Round(r.GetDouble(5), 2),
                OpeningBalance = Math.Round(r.GetDouble(6), 2),
                Balance        = acct.Balance,
                Overdue        = acct.Overdue
            };
            var active = bill.CycleCount > 0 || Math.Abs(bill.Paid) > 0.001 || Math.Abs(bill.Balance) > 0.001;
            if (!acct.IsArchived || active) list.Add(bill);
        }
        return list.OrderBy(b => b.IsArchived).ThenBy(b => b.Apartment).ThenBy(b => b.Username).ToList();
    }

    // ── Statement ───────────────────────────────────────────────────────────

    /// <summary>
    /// Bank-style statement: every billable cycle as a charge and every payment and
    /// correction, oldest first, with the running balance after each line.
    /// </summary>
    public async Task<List<LedgerEntry>> GetLedgerAsync(int userId)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT 'charge' AS Kind, c.StartTime AS Dt, c.Id AS RecordId, c.MachineType,
                   {Minutes} AS Minutes, COALESCE(c.EnergyUsedKWh, 0) AS Kwh,
                   -{Charge} AS Amount, NULL AS EntryId, NULL AS Notes, NULL AS LegacyMonth,
                   0 AS Ord, c.Id AS Seq,
                   -- Sort on julianday, not the raw string: stored timestamps carry
                   -- different offsets and precision.
                   julianday(c.StartTime) AS Jd
            FROM ConsumptionRecords c
            WHERE c.UserId = $uid AND {Billable}

            UNION ALL

            SELECT e.Kind, e.PaidAt, NULL, NULL, NULL, NULL,
                   e.Amount, e.Id, e.Notes, e.LegacyMonth,
                   1, e.Id, julianday(e.PaidAt)
            FROM PaymentEntries e
            WHERE e.UserId = $uid

            ORDER BY Jd, Ord, Seq
        """;
        cmd.Parameters.AddWithValue("$uid", userId);

        using var r = await cmd.ExecuteReaderAsync();
        var list = new List<LedgerEntry>();
        double running = 0;
        while (await r.ReadAsync())
        {
            var amount = Math.Round(r.GetDouble(6), 2);
            running = Math.Round(running - amount, 2);
            list.Add(new LedgerEntry
            {
                Kind        = r.GetString(0),
                Date        = ParseUtc(r.GetString(1)),
                RecordId    = r.IsDBNull(2) ? null : r.GetInt32(2),
                Machine     = r.IsDBNull(3) ? null : r.GetString(3),
                Minutes     = r.IsDBNull(4) ? null : Math.Round(r.GetDouble(4), 1),
                Kwh         = r.IsDBNull(5) ? null : Math.Round(r.GetDouble(5), 4),
                Amount      = amount,
                Balance     = running,
                EntryId     = r.IsDBNull(7) ? null : r.GetInt32(7),
                Notes       = r.IsDBNull(8) ? null : r.GetString(8),
                LegacyMonth = r.IsDBNull(9) ? null : r.GetString(9)
            });
        }
        return list;
    }

    /// <summary>Summary plus full statement, or null for an unknown or admin user.</summary>
    public async Task<AccountView?> GetAccountViewAsync(int userId)
    {
        var summary = await GetAccountAsync(userId);
        if (summary is null) return null;
        return new AccountView { Summary = summary, Entries = await GetLedgerAsync(userId) };
    }

    // ── Entries ─────────────────────────────────────────────────────────────

    /// <summary>Adds a payment or correction. Returns the new entry id.</summary>
    public async Task<int> AddEntryAsync(int userId, string kind, double amount, DateTime paidAtUtc, string notes)
    {
        if (kind is not (EntryKinds.Payment or EntryKinds.Correction))
            throw new ArgumentException($"Unknown entry kind '{kind}'", nameof(kind));

        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO PaymentEntries (UserId, Kind, Amount, PaidAt, Notes, CreatedAt)
            VALUES ($uid, $kind, $amount, $paidAt, $notes, $created);
            SELECT last_insert_rowid();
        """;
        cmd.Parameters.AddWithValue("$uid",     userId);
        cmd.Parameters.AddWithValue("$kind",    kind);
        cmd.Parameters.AddWithValue("$amount",  Math.Round(amount, 2));
        cmd.Parameters.AddWithValue("$paidAt",  paidAtUtc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$notes",   notes);
        cmd.Parameters.AddWithValue("$created", UtcNow().ToString("o", CultureInfo.InvariantCulture));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    public async Task<PaymentEntry?> GetEntryAsync(int id)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, UserId, Kind, Amount, PaidAt, Notes, CreatedAt, LegacyMonth
            FROM PaymentEntries WHERE Id = $id
        """;
        cmd.Parameters.AddWithValue("$id", id);
        using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? MapEntry(r) : null;
    }

    /// <summary>Removes one entry entered by mistake. Returns what was removed, or null.</summary>
    public async Task<PaymentEntry?> DeleteEntryAsync(int id)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM PaymentEntries WHERE Id = $id
            RETURNING Id, UserId, Kind, Amount, PaidAt, Notes, CreatedAt, LegacyMonth
        """;
        cmd.Parameters.AddWithValue("$id", id);
        using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? MapEntry(r) : null;
    }

    private static PaymentEntry MapEntry(SqliteDataReader r) => new()
    {
        Id          = r.GetInt32(0),
        UserId      = r.GetInt32(1),
        Kind        = r.GetString(2),
        Amount      = r.GetDouble(3),
        PaidAt      = ParseUtc(r.GetString(4)),
        Notes       = r.GetString(5),
        CreatedAt   = ParseUtc(r.GetString(6)),
        LegacyMonth = r.IsDBNull(7) ? null : r.GetString(7)
    };

    /// <summary>
    /// Money actually received, all time: payments, less corrections that took money back
    /// off an account (a payment recorded by mistake). Credits given for faulty cycles are
    /// not money in, so they do not count.
    /// </summary>
    public async Task<double> GetTotalCollectedAsync()
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE(SUM(Amount), 0) FROM PaymentEntries
            WHERE Kind = 'payment' OR Amount < 0
        """;
        return Math.Round(Convert.ToDouble(await cmd.ExecuteScalarAsync()), 2);
    }
}
