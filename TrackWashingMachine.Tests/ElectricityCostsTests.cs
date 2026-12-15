using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using TrackWashingMachine.Data;

namespace TrackWashingMachine.Tests;

/// <summary>
/// What the laundry's electricity costs: a fixed monthly charge plus a price per kWh,
/// with price changes applying only from their start date.
/// </summary>
public class ElectricityCostsTests : IAsyncLifetime
{
    private readonly SqliteConnection _keepAlive;
    private readonly SqliteDb _db;
    private readonly TariffRepository _repo;
    private static readonly DateTime Now = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);

    public ElectricityCostsTests()
    {
        var connStr = $"Data Source=cost_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(connStr);
        _keepAlive.Open();
        _db = new SqliteDb(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:Default"] = connStr }).Build());
        _repo = new TariffRepository(_db) { UtcNow = () => Now };
    }

    public async Task InitializeAsync()
    {
        await _db.InitializeAsync();
        await Exec("""
            INSERT INTO Users (Id, Username, PasswordHash, Apartment, IsAdmin) VALUES
                (50, 'boss', 'x', '', 1),
                (7, 'alice', 'x', 'Apt 1', 0)
        """);
    }

    public Task DisposeAsync() { _keepAlive.Dispose(); return Task.CompletedTask; }

    private async Task Exec(string sql)
    {
        var cmd = _keepAlive.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private Task Cycle(int userId, string startUtc, double kwh) =>
        Exec($"""
            INSERT INTO ConsumptionRecords (UserId, StartTime, EndTime, MachineType, EnergyUsedKWh)
            VALUES ({userId}, '{startUtc}', '{startUtc.Replace("T10:", "T11:")}', 'Washer', {kwh.ToString(System.Globalization.CultureInfo.InvariantCulture)})
        """);

    private static Tariff T(string from, double price, double fixedCharge) =>
        new() { ValidFrom = from, PricePerKwh = price, FixedPerMonth = fixedCharge };

    private static DateOnly D(string iso) => DateOnly.Parse(iso);

    // ── arithmetic ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData("2026-09-01", "2026-10-01")]   // 30 days
    [InlineData("2026-10-01", "2026-11-01")]   // 31 days
    [InlineData("2026-02-01", "2026-03-01")]   // 28 days
    public void WholeMonth_CostsExactlyTheFixedCharge(string from, string to)
    {
        var tariffs = new[] { T("2026-01-01", 0.276, 17.90) };
        var c = ElectricityCosts.For(tariffs, D(from), D(to), D("2026-12-15"), []);
        Assert.Equal(17.90, c.FixedCost);
        Assert.False(c.Partial);
    }

    [Fact]
    public void PriceChangeMidMonth_SplitsFixedByDays_AndPricesEachCycleByItsDay()
    {
        // November 2026: the old contract to the 16th, the new one from the 17th.
        var tariffs = new[] { T("2025-10-24", 0.276, 17.90), T("2026-11-17", 0.30, 12.00) };
        var cycles = new[] { (D("2026-11-16"), 1.0), (D("2026-11-17"), 1.0) };

        var c = ElectricityCosts.For(tariffs, D("2026-11-01"), D("2026-12-01"), D("2026-12-15"), cycles);

        Assert.Equal(Math.Round(17.90 * 16 / 30 + 12.00 * 14 / 30, 2), c.FixedCost);
        Assert.Equal(0.58, c.EnergyCost);            // 0.276 + 0.30
        Assert.Equal(2.0, c.Kwh);
        Assert.Equal(Math.Round(c.FixedCost + c.EnergyCost, 2), c.Total);
    }

    [Fact]
    public void NothingIsCounted_BeforeTheFirstPrices()
    {
        var tariffs = new[] { T("2026-03-10", 0.276, 31.00) };
        var cycles = new[] { (D("2026-03-05"), 2.0), (D("2026-03-10"), 1.0) };

        var c = ElectricityCosts.For(tariffs, D("2026-03-01"), D("2026-04-01"), D("2026-12-15"), cycles);

        Assert.Equal("2026-03-10", c.From);
        Assert.Equal(22, c.Days);                    // 10th to 31st
        Assert.Equal(22.00, c.FixedCost);            // €31 / 31 days × 22
        Assert.Equal(1.0, c.Kwh);
    }

    [Fact]
    public void CurrentMonth_CountsTheFixedChargeOnlyUpToToday()
    {
        var tariffs = new[] { T("2026-01-01", 0.276, 31.00) };
        var c = ElectricityCosts.For(tariffs, D("2026-12-01"), D("2027-01-01"), D("2026-12-15"), []);
        Assert.True(c.Partial);
        Assert.Equal(15, c.Days);
        Assert.Equal(15.00, c.FixedCost);
    }

    [Fact]
    public void FutureMonth_CostsNothing()
    {
        var tariffs = new[] { T("2026-01-01", 0.276, 17.90) };
        var c = ElectricityCosts.For(tariffs, D("2027-02-01"), D("2027-03-01"), D("2026-12-15"), []);
        Assert.Equal(0, c.Total);
        Assert.Equal(0, c.Days);
    }

    // ── database ───────────────────────────────────────────────────────────

    [Fact]
    public async Task FreshDatabase_StartsWithTheBillsPrices()
    {
        var t = Assert.Single(await _repo.GetAllAsync());
        Assert.Equal(0.276, t.PricePerKwh);
        Assert.Equal(17.90, t.FixedPerMonth);
    }

    [Fact]
    public async Task MonthCost_LeavesOutTheAdminsOwnCycles()
    {
        await _repo.SaveAsync(D("2026-01-01"), 0.25, 20.00, null);
        await Exec("DELETE FROM ElectricityTariffs WHERE ValidFrom <> '2026-01-01'");
        await Cycle(7, "2026-09-03T10:00:00Z", 1.0);
        await Cycle(50, "2026-09-04T10:00:00Z", 3.0);   // the admin's own laundry: left out
        await Cycle(7, "2026-10-01T10:00:00Z", 5.0);   // next month

        var c = await _repo.GetMonthCostAsync(2026, 9);

        Assert.Equal(1.0, c.Kwh);
        Assert.Equal(0.25, c.EnergyCost);
        Assert.Equal(20.00, c.FixedCost);
        Assert.Equal(20.25, c.Total);
    }

    [Fact]
    public async Task SavingTheSameStartDate_ReplacesThosePrices()
    {
        await _repo.SaveAsync(D("2026-11-17"), 0.30, 12.00, "new supplier");
        await _repo.SaveAsync(D("2026-11-17"), 0.31, 12.50, "corrected");

        var t = (await _repo.GetAllAsync()).Single(x => x.ValidFrom == "2026-11-17");
        Assert.Equal(0.31, t.PricePerKwh);
        Assert.Equal("corrected", t.Notes);
    }

    [Fact]
    public async Task TheLastPrices_CannotBeDeleted()
    {
        var only = Assert.Single(await _repo.GetAllAsync());
        Assert.False(await _repo.DeleteAsync(only.Id));

        var id = await _repo.SaveAsync(D("2026-11-17"), 0.30, 12.00, null);
        Assert.True(await _repo.DeleteAsync(id));
        Assert.Single(await _repo.GetAllAsync());
    }

    [Fact]
    public async Task AllTime_RunsFromTheFirstPricesToToday()
    {
        await Exec("UPDATE ElectricityTariffs SET ValidFrom = '2026-12-01', FixedPerMonth = 31.00");
        await Cycle(7, "2026-11-30T10:00:00Z", 9.0);    // before costs start
        await Cycle(7, "2026-12-02T10:00:00Z", 1.0);

        var c = await _repo.GetAllTimeCostAsync();

        Assert.Equal("2026-12-01", c.From);
        Assert.Equal(15, c.Days);
        Assert.Equal(15.00, c.FixedCost);
        Assert.Equal(1.0, c.Kwh);
    }

    [Fact]
    public async Task ExistingInstallation_GetsTheNewContract_FreshOneDoesNot()
    {
        // Fresh database: only the starting tariff.
        Assert.DoesNotContain(await _repo.GetAllAsync(), t => t.ValidFrom == "2026-11-17");

        // An installation with history, upgraded from v14.
        await Cycle(7, "2026-09-03T10:00:00Z", 1.0);
        await Exec("PRAGMA user_version = 14");
        await _db.InitializeAsync();

        var yello = (await _repo.GetAllAsync()).Single(t => t.ValidFrom == "2026-11-17");
        Assert.Equal(0.315, yello.PricePerKwh);
        Assert.Equal(16.175, yello.FixedPerMonth);   // €194.10 a year

        // The €0.60 rate is only ever added for 1 January, and only while that is ahead.
        var rates = await new BillingRateRepository(_db).GetAllAsync();
        var jan = rates.SingleOrDefault(r => r.ValidFrom == "2027-01-01");
        if (DateTime.UtcNow < new DateTime(2027, 1, 1)) Assert.Equal(0.60, jan!.PerHour);
        else Assert.Null(jan);
        Assert.Equal(rates.Count, rates.Select(r => r.ValidFrom).Distinct().Count());
    }

    [Fact]
    public void NewContract_AWholeYearCostsTheYearlyCharge()
    {
        var tariffs = new[] { T("2026-11-17", 0.315, 16.175) };
        var c = ElectricityCosts.For(tariffs, D("2026-11-17"), D("2027-11-17"), D("2028-01-01"), []);
        Assert.Equal(194.10, c.FixedCost, 1);
    }
}
