using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using TrackWashingMachine.Data;
using TrackWashingMachine.Models;

namespace TrackWashingMachine.Tests;

/// <summary>
/// Tenant accounts: one balance (charges minus payment entries) that every view agrees on.
/// Runs against a real in-memory SQLite database with the app's own schema and migrations.
/// </summary>
public class PaymentRepositoryTests : IAsyncLifetime
{
    private readonly SqliteConnection _keepAlive;
    private readonly SqliteDb _db;
    private readonly PaymentRepository _repo;
    private const int Alice = 7, Bob = 8;

    public PaymentRepositoryTests()
    {
        var connStr = $"Data Source=pay_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(connStr);
        _keepAlive.Open();
        _db = new SqliteDb(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:Default"] = connStr }).Build());
        _repo = new PaymentRepository(_db) { UtcNow = () => new DateTime(2026, 5, 10, 12, 0, 0, DateTimeKind.Utc) };
    }

    public async Task InitializeAsync()
    {
        await _db.InitializeAsync();
        await Exec("""
            INSERT INTO Users (Id, Username, PasswordHash, Apartment, IsAdmin) VALUES
                (7, 'alice', 'x', 'Apt 1', 0),
                (8, 'bob',   'x', 'Apt 2', 0)
        """);
    }

    public Task DisposeAsync() { _keepAlive.Dispose(); return Task.CompletedTask; }

    // ── helpers ────────────────────────────────────────────────────────────

    private async Task Exec(string sql, params (string, object)[] p)
    {
        var cmd = _keepAlive.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in p) cmd.Parameters.AddWithValue(k, v);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>A finished cycle of exactly <paramref name="minutes"/> starting at <paramref name="startUtc"/>.</summary>
    private Task Cycle(int userId, string startUtc, double minutes, string machine = "Washer")
    {
        var start = DateTime.Parse(startUtc, null, System.Globalization.DateTimeStyles.AdjustToUniversal);
        return Exec("INSERT INTO ConsumptionRecords (UserId, StartTime, EndTime, MachineType, EnergyUsedKWh) VALUES ($u, $s, $e, $m, 0.5)",
            ("$u", userId), ("$s", start.ToString("o")), ("$e", start.AddMinutes(minutes).ToString("o")), ("$m", machine));
    }

    private Task<int> Pay(int userId, double amount, string dateUtc, string notes = "") =>
        _repo.AddEntryAsync(userId, EntryKinds.Payment, amount,
            DateTime.Parse(dateUtc, null, System.Globalization.DateTimeStyles.AdjustToUniversal), notes);

    private async Task<AccountSummary> Account(int userId) => (await _repo.GetAccountAsync(userId))!;

    // ── billing rule ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(4.9, 0.00)]     // under 5 minutes: not billed
    [InlineData(5.0, 0.00)]     // exactly the free 5 minutes
    [InlineData(5.5, 0.50)]
    [InlineData(65.0, 0.50)]    // exactly one hour after the grace — must not round to two
    [InlineData(65.1, 1.00)]
    [InlineData(125.0, 1.00)]
    [InlineData(185.0, 1.50)]
    public async Task CycleCharge_FollowsTheRule_EvenOnExactMinuteBoundaries(double minutes, double expected)
    {
        // Whole-minute times are what manual cycles produce; julianday() used to see 65 min
        // as 65.00000015 and bill a second hour.
        await Cycle(Alice, "2026-03-01T10:00:00Z", minutes);

        Assert.Equal(expected, (await Account(Alice)).TotalCharged);
        Assert.Equal(expected, BillingRules.ChargeFor(minutes, 0.50));
    }

    // ── one balance everywhere ─────────────────────────────────────────────

    [Fact]
    public async Task Overpayment_IsCreditUsedOnce_NotReappliedEveryMonth()
    {
        // January: one 50-min wash (€0.50), tenant pays €3.00 → €2.50 credit.
        await Cycle(Alice, "2026-01-10T09:00:00Z", 50);
        await Pay(Alice, 3.00, "2026-01-12T09:00:00Z");
        // Feb, Mar, Apr: €1.00 of washing each month, nothing paid.
        foreach (var m in new[] { "02", "03", "04" })
        {
            await Cycle(Alice, $"2026-{m}-05T09:00:00Z", 50);
            await Cycle(Alice, $"2026-{m}-20T09:00:00Z", 50);
        }

        var acct = await Account(Alice);
        Assert.Equal(3.50, acct.TotalCharged);
        Assert.Equal(0.50, acct.Balance);          // the credit covered €2.50 of it, once
        Assert.Equal(0.50, acct.Overdue);          // all of it is from before May

        // Month view: April opens owing €0.50 - €1.00 + ... i.e. each month carries forward.
        var feb = (await _repo.GetMonthlyBillsAsync("2026-02")).Single(b => b.UserId == Alice);
        var apr = (await _repo.GetMonthlyBillsAsync("2026-04")).Single(b => b.UserId == Alice);
        Assert.Equal(-2.50, feb.OpeningBalance);
        Assert.Equal(-1.50, feb.ClosingBalance);
        Assert.Equal(-0.50, apr.OpeningBalance);
        Assert.Equal(0.50, apr.ClosingBalance);
        Assert.Equal(acct.Balance, apr.Balance);

        // Statement ends on the same figure.
        var ledger = await _repo.GetLedgerAsync(Alice);
        Assert.Equal(acct.Balance, ledger[^1].Balance);
    }

    [Fact]
    public async Task Overdue_IsZero_WhenCatchUpPaymentWasRecordedLater()
    {
        // March unpaid, then paid off (and then some) in April: nothing is late any more.
        await Cycle(Bob, "2026-03-03T10:00:00Z", 150);   // €1.50
        await Pay(Bob, 5.00, "2026-04-25T10:00:00Z");    // pays it and leaves €3.50 credit

        var acct = await Account(Bob);
        Assert.Equal(-3.50, acct.Balance);
        Assert.Equal(0, acct.Overdue);
        Assert.Equal(3.50, acct.Credit);
    }

    [Fact]
    public async Task PayingMoreThanOwed_KeepsEveryCentAsCredit()
    {
        await Cycle(Alice, "2026-02-01T10:00:00Z", 50);   // €0.50 owed
        await Pay(Alice, 5.00, "2026-05-01T10:00:00Z", "Move-out settlement");

        var acct = await Account(Alice);
        Assert.Equal(5.00, acct.TotalPaid);
        Assert.Equal(-4.50, acct.Balance);
        Assert.Equal(5.00, await _repo.GetTotalCollectedAsync());
    }

    // ── mistakes ───────────────────────────────────────────────────────────

    [Fact]
    public async Task DeletingAMistakenPayment_RemovesOnlyThatEntry()
    {
        await Cycle(Alice, "2026-04-01T10:00:00Z", 100);          // €1.00
        await Pay(Alice, 2.00, "2026-04-02T10:00:00Z", "cash");    // real
        var typo = await Pay(Alice, 20.00, "2026-04-02T11:00:00Z", "typo");

        var removed = await _repo.DeleteEntryAsync(typo);
        Assert.NotNull(removed);
        Assert.Equal(20.00, removed!.Amount);
        Assert.Equal("typo", removed.Notes);

        var acct = await Account(Alice);
        Assert.Equal(2.00, acct.TotalPaid);        // the genuine €2 survives
        Assert.Equal(-1.00, acct.Balance);
        Assert.Null(await _repo.DeleteEntryAsync(typo));   // already gone
    }

    [Fact]
    public async Task Corrections_MoveTheBalanceBothWays_AndShowOnTheStatement()
    {
        await Cycle(Alice, "2026-04-01T10:00:00Z", 240, "Dryer");  // €2.00
        await _repo.AddEntryAsync(Alice, EntryKinds.Correction, 1.00,
            new DateTime(2026, 4, 3, 0, 0, 0, DateTimeKind.Utc), "Dryer stopped by 4-h guard");
        Assert.Equal(1.00, (await Account(Alice)).Balance);

        await Pay(Alice, 10.00, "2026-04-04T10:00:00Z");
        await _repo.AddEntryAsync(Alice, EntryKinds.Correction, -8.00,
            new DateTime(2026, 4, 5, 0, 0, 0, DateTimeKind.Utc), "Paid €2, not €10");

        var acct = await Account(Alice);
        Assert.Equal(-1.00, acct.Balance);
        Assert.Equal(2.00, await _repo.GetTotalCollectedAsync());  // a credit is not money in

        var ledger = await _repo.GetLedgerAsync(Alice);
        Assert.Equal(new[] { "charge", "correction", "payment", "correction" }, ledger.Select(l => l.Kind));
        Assert.Equal(new[] { 2.00, 1.00, -9.00, -1.00 }, ledger.Select(l => l.Balance));
        Assert.Equal("Paid €2, not €10", ledger[^1].Notes);
    }

    [Fact]
    public async Task AddEntry_RejectsUnknownKind()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _repo.AddEntryAsync(Alice, "refund", 1, DateTime.UtcNow, ""));
    }

    // ── month view ─────────────────────────────────────────────────────────

    [Fact]
    public async Task MonthView_ShowsMovedOutTenantsOnlyWhileTheyHaveABalanceOrActivity()
    {
        await Exec("UPDATE Users SET IsArchived = 1 WHERE Id = 8");
        var bills = await _repo.GetMonthlyBillsAsync("2026-05");
        Assert.DoesNotContain(bills, b => b.UserId == Bob);       // settled and gone

        await Cycle(Bob, "2026-03-03T10:00:00Z", 50);              // left owing €0.50
        bills = await _repo.GetMonthlyBillsAsync("2026-05");
        var bob = Assert.Single(bills, b => b.UserId == Bob);
        Assert.True(bob.IsArchived);
        Assert.Equal(0.50, bob.Balance);
    }

    [Fact]
    public async Task MonthView_TreatsMonthAsData_NotSql()
    {
        await Pay(Alice, 2.00, "2026-01-12T09:00:00Z");
        var bills = await _repo.GetMonthlyBillsAsync(
            "2026-02' GROUP BY p.UserId; UPDATE PaymentEntries SET Amount = 999; SELECT '");

        Assert.All(bills, b => Assert.Equal(0, b.CycleCount));
        Assert.Equal(2.00, (await Account(Alice)).TotalPaid);
    }

    // ── migration ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Migration_TurnsMonthlyTotalsIntoEntries_KeepingEveryBalance()
    {
        // Rewind to the pre-v11 world: per-month totals in Payments, no entries.
        await Exec("DELETE FROM PaymentEntries");
        await Exec("""
            INSERT INTO Payments (UserId, Month, AmountPaid, PaidAt, Notes) VALUES
                (7, '2026-03', 2.00, '2026-03-31T10:00:00Z',               'Paid in full'),
                (7, '2026-04', 5.50, '2026-08-01T12:37:32.3181269Z',       'Move-out settlement'),
                (7, '2026-08', 0.00, NULL,                                 ''),
                (8, '2026-06', 6.00, '',                                   'legacy blank date')
        """);
        await Exec("PRAGMA user_version = 10");

        await _db.InitializeAsync();

        var entries = new List<(int, double, string, string, string?)>();
        var cmd = _keepAlive.CreateCommand();
        cmd.CommandText = "SELECT UserId, Amount, PaidAt, Notes, LegacyMonth FROM PaymentEntries ORDER BY Id";
        using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
                entries.Add((r.GetInt32(0), r.GetDouble(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));

        Assert.Equal(3, entries.Count);                                  // the €0.00 row is dropped
        Assert.Equal((7, 2.00, "2026-03-31T10:00:00Z", "Paid in full", "2026-03"), entries[0]);
        Assert.Equal(8, entries[1].Item1);                               // ordered by date: Jun 28 before Aug 1
        Assert.Equal("2026-06-28T12:00:00.0000000Z", entries[1].Item3);  // blank date → late in its month
        Assert.Equal(5.50, entries[2].Item2);

        Assert.Equal(7.50, (await Account(Alice)).TotalPaid);
        Assert.Equal(6.00, (await Account(Bob)).TotalPaid);

        var ver = _keepAlive.CreateCommand();
        ver.CommandText = "PRAGMA user_version";
        Assert.Equal(15L, (long)(await ver.ExecuteScalarAsync())!);   // 12 CycleEndLog, 13 ElectricityTariffs, 14 BillingRates, 15 new contract
    }
}
