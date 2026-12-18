using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using TrackWashingMachine.Data;

namespace TrackWashingMachine.Tests;

/// <summary>
/// The hourly rate is an admin setting with a start date: cycles are priced at the rate on
/// the day they started, and a rate can only be set for the future, so nobody's balance
/// changes after the fact.
/// </summary>
public class BillingRateTests : IAsyncLifetime
{
    private readonly SqliteConnection _keepAlive;
    private readonly SqliteDb _db;
    private readonly BillingRateRepository _rates;
    private readonly PaymentRepository _payments;
    private const int Alice = 7;

    // "Today" in these tests. The repository refuses rates that are not in the future, so
    // the clock is moved forward when a test needs a rate to have started.
    private DateTime _now = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);

    public BillingRateTests()
    {
        var connStr = $"Data Source=rate_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(connStr);
        _keepAlive.Open();
        _db = new SqliteDb(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:Default"] = connStr }).Build());
        _rates    = new BillingRateRepository(_db) { UtcNow = () => _now };
        _payments = new PaymentRepository(_db)     { UtcNow = () => _now };
    }

    public async Task InitializeAsync()
    {
        await _db.InitializeAsync();
        await Exec("INSERT INTO Users (Id, Username, PasswordHash, Apartment, IsAdmin) VALUES (7, 'alice', 'x', 'Apt 1', 0)");
    }

    public async Task DisposeAsync()
    {
        _keepAlive.Dispose();
        // SaveAsync/DeleteAsync refresh the shared in-memory copy; put the default back.
        BillingRules.SetRates([new BillingRate { ValidFrom = "2000-01-01", PerHour = BillingRules.DefaultRate }]);
        await Task.CompletedTask;
    }

    private async Task Exec(string sql)
    {
        var cmd = _keepAlive.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>A finished 70-minute cycle (two started hours) on <paramref name="day"/>.</summary>
    private Task TwoHourCycle(string day) =>
        Exec($"""
            INSERT INTO ConsumptionRecords (UserId, StartTime, EndTime, MachineType, EnergyUsedKWh)
            VALUES ({Alice}, '{day}T10:00:00.0000000Z', '{day}T11:10:00.0000000Z', 'Washer', 0.6)
        """);

    [Fact]
    public async Task FreshDatabase_ChargesTheOriginalFiftyCents()
    {
        var r = Assert.Single(await _rates.GetAllAsync());
        Assert.Equal(0.50, r.PerHour);
        Assert.Equal("2000-01-01", r.ValidFrom);

        await TwoHourCycle("2026-12-10");
        Assert.Equal(1.00, (await _payments.GetAccountAsync(Alice))!.TotalCharged);
    }

    [Fact]
    public async Task NewRate_PricesOnlyCyclesFromItsStartDay()
    {
        await TwoHourCycle("2026-12-31");
        Assert.Null((await _rates.SaveAsync(new DateOnly(2027, 1, 1), 0.70, "new contract")).Error);
        await TwoHourCycle("2027-01-01");
        await TwoHourCycle("2027-01-20");

        // Before the new year: 2 × €0.50. From 1 January: 2 × €0.70, twice.
        Assert.Equal(1.00 + 1.40 + 1.40, (await _payments.GetAccountAsync(Alice))!.TotalCharged, 2);

        var jan = (await _payments.GetMonthlyBillsAsync("2027-01")).Single(b => b.UserId == Alice);
        Assert.Equal(2.80, jan.Charged, 2);
    }

    [Fact]
    public async Task RateCannotStartInThePast()
    {
        await TwoHourCycle("2026-12-10");
        Assert.NotNull((await _rates.SaveAsync(new DateOnly(2026, 12, 1), 0.70, null)).Error);
        Assert.Equal(1.00, (await _payments.GetAccountAsync(Alice))!.TotalCharged);
    }

    [Fact]
    public async Task RateSetToday_StartsNow_CyclesThatAlreadyStartedKeepTheirPrice()
    {
        await TwoHourCycle("2026-12-15");                                  // 10:00 today
        var (from, error) = await _rates.SaveAsync(new DateOnly(2026, 12, 15), 0.75, null);   // at 12:00
        Assert.Null(error);
        Assert.Equal("2026-12-15T12:00:00", from);
        await Exec($"""
            INSERT INTO ConsumptionRecords (UserId, StartTime, EndTime, MachineType, EnergyUsedKWh)
            VALUES ({Alice}, '2026-12-15T12:30:00.0000000Z', '2026-12-15T13:40:00.0000000Z', 'Washer', 0.6)
        """);                                                              // 12:30, after it

        Assert.Equal(1.00 + 1.50, (await _payments.GetAccountAsync(Alice))!.TotalCharged, 2);
    }

    [Fact]
    public async Task UpcomingRate_CanBeReplacedOrDeleted_ButNotOnceACycleUsedIt()
    {
        Assert.Null((await _rates.SaveAsync(new DateOnly(2027, 1, 1), 0.70, null)).Error);
        Assert.Null((await _rates.SaveAsync(new DateOnly(2027, 1, 1), 0.65, "rounded down")).Error);
        var upcoming = (await _rates.GetAllAsync()).Single(r => r.ValidFrom == "2027-01-01");
        Assert.Equal(0.65, upcoming.PerHour);

        _now = new DateTime(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);   // it has started
        await TwoHourCycle("2027-01-02");                               // and been used
        Assert.False(await _rates.DeleteAsync(upcoming.Id));
        Assert.NotNull((await _rates.SaveAsync(new DateOnly(2027, 1, 1), 0.90, null)).Error);

        var original = (await _rates.GetAllAsync()).Single(r => r.ValidFrom == "2000-01-01");
        Assert.False(await _rates.DeleteAsync(original.Id));
    }

    [Fact]
    public async Task RateNoCycleUsedYet_CanBeDeleted_EvenAfterItStarted()
    {
        // A price typed by mistake "from now" can be taken back while nobody has used it.
        var (from, _) = await _rates.SaveAsync(new DateOnly(2026, 12, 15), 7.50, null);
        var id = (await _rates.GetAllAsync()).Single(r => r.ValidFrom == from).Id;
        _now = _now.AddMinutes(10);
        Assert.True(await _rates.DeleteAsync(id));
        Assert.Single(await _rates.GetAllAsync());
    }

    [Fact]
    public void MessagesUseTheRateOfTheCyclesDay()
    {
        var rates = new[]
        {
            new BillingRate { ValidFrom = "2000-01-01", PerHour = 0.50 },
            new BillingRate { ValidFrom = "2027-01-01", PerHour = 0.70 }
        };
        Assert.Equal(0.50, BillingRules.RateOn(rates, new DateOnly(2026, 12, 31)));
        Assert.Equal(0.70, BillingRules.RateOn(rates, new DateOnly(2027, 1, 1)));
        Assert.Equal(1.40, BillingRules.ChargeFor(70, 0.70), 2);
        Assert.Equal(0, BillingRules.ChargeFor(4, 0.70));
    }

    [Fact]
    public async Task MonthUsage_CountsTenantsStartedHours()
    {
        await TwoHourCycle("2026-11-03");
        await TwoHourCycle("2026-11-20");
        await Exec("""
            INSERT INTO ConsumptionRecords (UserId, StartTime, EndTime, MachineType, EnergyUsedKWh)
            VALUES (1, '2026-11-05T10:00:00Z', '2026-11-05T12:00:00Z', 'Dryer', 1.2)
        """);   // the admin's own: not billed

        var (blocks, charged) = await _rates.GetMonthUsageAsync(2026, 11);
        Assert.Equal(4, blocks);
        Assert.Equal(2.00, charged);
    }
}
