using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TrackWashingMachine.Data;
using TrackWashingMachine.Services;

namespace TrackWashingMachine.Tests;

/// <summary>
/// Tests for MachineMonitorService cycle-tracking logic using an in-memory
/// SQLite database and a mocked ITapoService — no real device required.
/// </summary>
public class MachineMonitorServiceTests : IAsyncLifetime
{
    // ── Test fixtures ──────────────────────────────────────────────────────
    private readonly ITapoService      _tapo      = Substitute.For<ITapoService>();
    private readonly MachineEventLog   _eventLog  = new();
    private readonly SqliteConnection  _keepAlive;   // keeps the :memory: DB alive
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration       _config;
    private          MachineMonitorService _sut = null!;

    private const int TestUserId   = 1;
    private const string TestUser  = "alice";

    public MachineMonitorServiceTests()
    {
        // Named in-memory database — survives multiple SqliteConnection opens
        var dbName  = $"test_{Guid.NewGuid():N}";
        var connStr = $"Data Source={dbName};Mode=Memory;Cache=Shared";

        _keepAlive = new SqliteConnection(connStr);
        _keepAlive.Open();   // keep at least one connection open so DB isn't destroyed

        _config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = connStr,
                ["Washer:StartThresholdW"]    = "10",  // > 10 W → cycle starts
                ["Washer:EndThresholdW"]      = "3",   // < 3 W → low-power counter
                ["Washer:EndDelaySeconds"]    = "15",  // 15 s of low power → cycle ends
                // These tests drive single-poll transitions; the 3-poll start debounce and
                // deep-off fast path are tuning features with their own defaults.
                ["Washer:StartDebounceSamples"] = "1",
                ["Washer:DeepOffSeconds"]       = "0"
            })
            .Build();

        var db = new SqliteDb(_config);

        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddSingleton<IConfiguration>(_config);
        services.AddTransient<ConsumptionRepository>();
        services.AddTransient<MachineStateRepository>();
        _scopeFactory = services.BuildServiceProvider()
                                .GetRequiredService<IServiceScopeFactory>();
    }

    // ── xUnit lifecycle ────────────────────────────────────────────────────
    public async Task InitializeAsync()
    {
        // Create schema and seed a test user
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SqliteDb>();
        await db.InitializeAsync();

        using var conn = new SqliteConnection(_keepAlive.ConnectionString);
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO Users (Id, Username, PasswordHash, Apartment, IsAdmin)
            VALUES ($id, $u, 'test', 'Apt1', 0)
        """;
        cmd.Parameters.AddWithValue("$id", TestUserId);
        cmd.Parameters.AddWithValue("$u",  TestUser);
        await cmd.ExecuteNonQueryAsync();

        // Fresh service for each test
        _sut = new MachineMonitorService(
            "Washer", "Washer", _tapo, _scopeFactory, _config,
            NullLogger<MachineMonitorService>.Instance, _eventLog);
    }

    public Task DisposeAsync()
    {
        _keepAlive.Dispose();
        return Task.CompletedTask;
    }

    // ── Helpers ────────────────────────────────────────────────────────────
    /// <summary>
    /// Simulate PlugOn = true with the given watts for N consecutive ticks.
    /// </summary>
    private async Task TickAsync(bool plugOn, double powerW, int times = 1)
    {
        _tapo.TryIsOnAsync().Returns((bool?)plugOn);
        _tapo.GetCurrentPowerAsync().Returns(powerW);
        // The monitor reads TryGetCurrentPowerAsync (null = unreachable); an unmocked call
        // returns null and every tick is skipped.
        _tapo.TryGetCurrentPowerAsync().Returns((double?)powerW);
        for (var i = 0; i < times; i++)
            await _sut.TickAsync();
    }

    // ──────────────────────────────────────────────────────────────────────
    // Fix 1 — Plug-off debounce
    // ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SinglePlugOffDuringCycle_DoesNotEndCycle()
    {
        // Arrange: claim + start a cycle
        await _sut.StartCycleAsync(TestUserId, TestUser);
        await TickAsync(plugOn: true, powerW: 300);   // cycle starts (300 W > 10 W threshold)
        Assert.True(_sut.CycleRunning);

        // Act: one tick where plug appears off (KLAP glitch)
        await TickAsync(plugOn: false, powerW: 0);

        // Assert: cycle still running — single false reading not enough
        Assert.True(_sut.CycleRunning);
        Assert.Equal(TestUserId, _sut.CurrentUserId);
    }

    [Fact]
    public async Task TwoPlugOffsDuringCycle_DoNotEndCycle()
    {
        await _sut.StartCycleAsync(TestUserId, TestUser);
        await TickAsync(plugOn: true,  powerW: 300);
        Assert.True(_sut.CycleRunning);

        await TickAsync(plugOn: false, powerW: 0, times: 2);  // 2 < debounce of 3

        Assert.True(_sut.CycleRunning);
    }

    [Fact]
    public async Task ThreeConsecutivePlugOffsDuringCycle_EndsCycle()
    {
        await _sut.StartCycleAsync(TestUserId, TestUser);
        await TickAsync(plugOn: true,  powerW: 300);
        Assert.True(_sut.CycleRunning);

        // Act: 3 consecutive plug-off readings → debounce fires
        await TickAsync(plugOn: false, powerW: 0, times: 3);

        // Assert: cycle ended
        Assert.False(_sut.CycleRunning);
        Assert.Equal(0, _sut.CurrentUserId);
    }

    [Fact]
    public async Task PlugOffCountResets_WhenPlugComesBackOn()
    {
        await _sut.StartCycleAsync(TestUserId, TestUser);
        await TickAsync(plugOn: true,  powerW: 300);

        // 2 false readings (not yet at debounce threshold)
        await TickAsync(plugOn: false, powerW: 0, times: 2);
        Assert.True(_sut.CycleRunning);

        // Plug recovers → count resets
        await TickAsync(plugOn: true,  powerW: 300);
        Assert.True(_sut.CycleRunning);

        // Another 2 false readings — still not 3 consecutive
        await TickAsync(plugOn: false, powerW: 0, times: 2);
        Assert.True(_sut.CycleRunning);
    }

    // ──────────────────────────────────────────────────────────────────────
    // Fix 2 — Auto-resume
    // ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AfterDebounceAbort_PlugComesBackOnAtFullPower_ResumesUser()
    {
        // Arrange: run a cycle, then trigger debounce abort
        await _sut.StartCycleAsync(TestUserId, TestUser);
        await TickAsync(plugOn: true,  powerW: 300);
        await TickAsync(plugOn: false, powerW: 0, times: 3);   // cycle aborted via debounce
        Assert.False(_sut.CycleRunning);

        // Act: plug comes back on at full power (within resume window)
        await TickAsync(plugOn: true, powerW: 300);

        // Assert: user automatically re-attached and a new cycle started
        Assert.Equal(TestUserId, _sut.CurrentUserId);
        Assert.Equal(TestUser,   _sut.CurrentUsername);
        Assert.True(_sut.CycleRunning);
    }

    [Fact]
    public async Task AfterDebounceAbort_PlugComesBackAtLowPower_ResumesClaimBeforeCycleStarts()
    {
        // Simulates washer filling with cold water — barely drawing any watts
        await _sut.StartCycleAsync(TestUserId, TestUser);
        await TickAsync(plugOn: true,  powerW: 300);
        await TickAsync(plugOn: false, powerW: 0, times: 3);
        Assert.False(_sut.CycleRunning);

        // Act: plug returns but power is very low (washer filling, <10 W)
        await TickAsync(plugOn: true, powerW: 2);

        // Assert: claim restored even at low power — cycle will start once power rises
        Assert.Equal(TestUserId, _sut.CurrentUserId);
        Assert.Equal(TestUser,   _sut.CurrentUsername);
        // Cycle not yet started (power below threshold) — that's expected
        Assert.False(_sut.CycleRunning);

        // Once power rises, cycle starts automatically
        await TickAsync(plugOn: true, powerW: 300);
        Assert.True(_sut.CycleRunning);
    }

    // ──────────────────────────────────────────────────────────────────────
    // Normal cycle lifecycle
    // ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task NormalCycle_StartsWhenPowerCrossesThreshold()
    {
        await _sut.StartCycleAsync(TestUserId, TestUser);

        // Low power — cycle should NOT start yet
        await TickAsync(plugOn: true, powerW: 5);
        Assert.False(_sut.CycleRunning);

        // Power crosses start threshold
        await TickAsync(plugOn: true, powerW: 200);
        Assert.True(_sut.CycleRunning);
        Assert.Equal(TestUserId, _sut.CurrentUserId);
    }

    [Fact]
    public async Task NormalCycle_EndsAfterLowPowerDelay()
    {
        // EndDelaySeconds = 15 s, PollSeconds = 5 → need 3 consecutive low-power ticks
        await _sut.StartCycleAsync(TestUserId, TestUser);
        await TickAsync(plugOn: true, powerW: 300);
        Assert.True(_sut.CycleRunning);

        // 3 ticks below 3 W end threshold = 15 s accumulated
        await TickAsync(plugOn: true, powerW: 1, times: 3);

        Assert.False(_sut.CycleRunning);
        Assert.Equal(0, _sut.CurrentUserId);
    }

    [Fact]
    public async Task LowPowerCounter_ResetsWhenPowerRisesAgain()
    {
        await _sut.StartCycleAsync(TestUserId, TestUser);
        await TickAsync(plugOn: true, powerW: 300);

        // 2 low-power ticks (not enough to end cycle)
        await TickAsync(plugOn: true, powerW: 1, times: 2);
        Assert.True(_sut.CycleRunning);

        // Power returns → counter resets
        await TickAsync(plugOn: true, powerW: 300);
        Assert.True(_sut.CycleRunning);

        // Need another 3 consecutive low-power ticks to end now
        await TickAsync(plugOn: true, powerW: 1, times: 2);
        Assert.True(_sut.CycleRunning);   // only 2 so far

        await TickAsync(plugOn: true, powerW: 1);
        Assert.False(_sut.CycleRunning);  // 3rd tick → ended
    }

    // ──────────────────────────────────────────────────────────────────────
    // Idle auto-off
    // ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task IdleAutoOff_DoesNotFireDuringGracePeriod()
    {
        // User claims but machine draws very little (fill phase) — must NOT auto-off
        await _sut.StartCycleAsync(TestUserId, TestUser);

        // Simulate many idle ticks (120 × 5 s = 600 s = 10 min idle shutoff)
        // but we're within the 30-min grace period so it should not fire
        await TickAsync(plugOn: true, powerW: 0.5, times: 120);

        // Plug should still be on, claim still active
        Assert.True(_sut.PlugOn);
        Assert.Equal(TestUserId, _sut.CurrentUserId);
        await _tapo.DidNotReceive().TurnOffAsync();
    }

    [Fact]
    public async Task IdleAutoOff_FiresWhenNoUserClaimed_AfterIdleThreshold()
    {
        // No user claim — plug is on but idle (machine left running with no laundry)
        _tapo.TryIsOnAsync().Returns((bool?)true);
        _tapo.GetCurrentPowerAsync().Returns(0.5);
        _tapo.TryGetCurrentPowerAsync().Returns((double?)0.5);

        // 120 ticks × 5 s = 600 s = exactly the IdleShutoffSeconds threshold
        for (var i = 0; i < 120; i++)
            await _sut.TickAsync();

        await _tapo.Received().TurnOffAsync();
    }

    // ──────────────────────────────────────────────────────────────────────
    // Unreachable plug is not a plug that was switched off
    // ──────────────────────────────────────────────────────────────────────

    /// <summary>Simulate polls where the plug does not answer at all.</summary>
    private async Task UnreachableAsync(int times = 1)
    {
        _tapo.TryIsOnAsync().Returns((bool?)null);
        _tapo.TryGetCurrentPowerAsync().Returns((double?)null);
        for (var i = 0; i < times; i++)
            await _sut.TickAsync();
    }

    private async Task<List<(DateTime Start, DateTime? End, double? Kwh)>> RecordsAsync()
    {
        var cmd = _keepAlive.CreateCommand();
        cmd.CommandText = "SELECT StartTime, EndTime, EnergyUsedKWh FROM ConsumptionRecords ORDER BY Id";
        var list = new List<(DateTime, DateTime?, double?)>();
        using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add((DateTime.Parse(r.GetString(0), null, System.Globalization.DateTimeStyles.RoundtripKind),
                      r.IsDBNull(1) ? null : DateTime.Parse(r.GetString(1), null, System.Globalization.DateTimeStyles.RoundtripKind),
                      r.IsDBNull(2) ? null : r.GetDouble(2)));
        return list;
    }

    [Fact]
    public async Task UnreachablePlug_MidCycle_KeepsOneRecord()
    {
        // The 28 Nov case: one drying session, Wi-Fi drops for longer than the 3-poll
        // plug-off debounce. It used to end the cycle and auto-resume opened a new one.
        await _sut.StartCycleAsync(TestUserId, TestUser);
        await TickAsync(plugOn: true, powerW: 300);
        Assert.True(_sut.CycleRunning);

        await UnreachableAsync(times: 10);              // ~50 s without an answer
        Assert.True(_sut.CycleRunning);

        await TickAsync(plugOn: true, powerW: 300);     // back, still drying
        await TickAsync(plugOn: true, powerW: 0.5, times: 3);   // finishes normally (15 s end delay)

        var rec = Assert.Single(await RecordsAsync());
        Assert.NotNull(rec.End);
        Assert.True(rec.Kwh > 0);
    }

    [Fact]
    public async Task UnreachableFor10Minutes_ClosesCycleAtLastActivity()
    {
        var clock = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        _sut.UtcNow = () => clock;

        await _sut.StartCycleAsync(TestUserId, TestUser);
        await TickAsync(plugOn: true, powerW: 300);         // 12:00 starts
        clock = clock.AddMinutes(30);
        await TickAsync(plugOn: true, powerW: 300);         // 12:30 last real activity

        clock = clock.AddMinutes(1);
        await UnreachableAsync();                           // 12:31 plug goes silent
        clock = clock.AddMinutes(9);
        await UnreachableAsync();                           // 12:40 — 9 min: still held
        Assert.True(_sut.CycleRunning);

        clock = clock.AddMinutes(1);
        await UnreachableAsync();                           // 12:41 — 10 min: closed
        Assert.False(_sut.CycleRunning);

        var rec = Assert.Single(await RecordsAsync());
        Assert.Equal(new DateTime(2026, 11, 28, 12, 30, 0, DateTimeKind.Utc), rec.End);   // not 12:41
        Assert.True(rec.Kwh > 0);
    }

    [Fact]
    public async Task PlugSwitchedOff_ClosedCycleKeepsItsEnergy()
    {
        await _sut.StartCycleAsync(TestUserId, TestUser);
        await TickAsync(plugOn: true,  powerW: 1800, times: 12);  // one minute at 1.8 kW
        await TickAsync(plugOn: false, powerW: 0,    times: 3);   // really switched off

        Assert.False(_sut.CycleRunning);
        var rec = Assert.Single(await RecordsAsync());
        Assert.NotNull(rec.End);
        // 12 polls × 5 s × 1800 W = 0.030 kWh. It used to be stored as 0, which a dispute
        // reads as "the machine never ran".
        Assert.Equal(0.030, rec.Kwh!.Value, 3);
    }

    // ──────────────────────────────────────────────────────────────────────
    // Dryer anti-crease (shapes from the Nov 2026 power logs)
    // ──────────────────────────────────────────────────────────────────────

    private MachineMonitorService _dryer = null!;
    private DateTime _clock;

    /// <summary>A dryer monitor on its shipped defaults, driven by a 5 s clock.</summary>
    private void UseDryer()
    {
        _clock = new DateTime(2026, 11, 12, 13, 40, 0, DateTimeKind.Utc);
        _dryer = new MachineMonitorService(
            "Dryer", "Dryer", _tapo, _scopeFactory, _config,
            NullLogger<MachineMonitorService>.Instance, _eventLog) { UtcNow = () => _clock };
    }

    private async Task DryerTickAsync(double powerW, int times = 1, bool plugOn = true)
    {
        _tapo.TryIsOnAsync().Returns((bool?)plugOn);
        _tapo.TryGetCurrentPowerAsync().Returns((double?)powerW);
        for (var i = 0; i < times; i++)
        {
            _clock = _clock.AddSeconds(5);
            await _dryer.TickAsync();
        }
    }

    /// <summary>30 min drying at ~450 W, then the 9 min cool-down tumble at ~100 W.
    /// Returns the time of the last cool-down poll: where the bill should stop.</summary>
    private async Task<DateTime> DryAndCoolAsync()
    {
        await _dryer.StartCycleAsync(TestUserId, TestUser);
        await DryerTickAsync(450, times: 360);
        await DryerTickAsync(100, times: 108);
        Assert.True(_dryer.CycleRunning);
        return _clock;
    }

    /// <summary>Anti-crease: ~4.3 W rest with a two-poll ~90 W tumble every 90 s.</summary>
    private async Task AntiCreaseAsync(int minutes)
    {
        for (var i = 0; i < minutes * 60 / 90; i++)
        {
            await DryerTickAsync(4.3, times: 16);
            await DryerTickAsync(90, times: 2);
        }
    }

    [Fact]
    public async Task Dryer_AntiCrease_DoesNotHoldCycleOpen_AndBillsToCoolDownEnd()
    {
        UseDryer();
        var coolDownEnd = await DryAndCoolAsync();

        await AntiCreaseAsync(minutes: 15);

        // Ended 7 min (the end delay) into anti-crease instead of running to the 4 h guard.
        Assert.False(_dryer.CycleRunning);
        var rec = Assert.Single(await RecordsAsync());
        Assert.Equal(coolDownEnd, rec.End);
        // ...and the drum is still allowed to turn.
        Assert.True(_dryer.AntiCreaseHold);
        await _tapo.DidNotReceive().TurnOffAsync();
    }

    [Fact]
    public async Task Dryer_AntiCrease_PlugStaysOnAboveOffWatts()
    {
        UseDryer();
        await DryAndCoolAsync();

        await AntiCreaseAsync(minutes: 120);              // the longest seen ran 119 min
        await DryerTickAsync(4.3, times: 360);             // 30 min resting at 4.3 W
        await _tapo.DidNotReceive().TurnOffAsync();
        Assert.True(_dryer.AntiCreaseHold);
    }

    [Fact]
    public async Task Dryer_AntiCrease_ZeroReadGlitch_DoesNotSwitchOff()
    {
        UseDryer();
        await DryAndCoolAsync();
        await AntiCreaseAsync(minutes: 10);

        await DryerTickAsync(0, times: 4);                 // 20 s of 0 W reads, as on 29 Nov
        await AntiCreaseAsync(minutes: 10);
        await _tapo.DidNotReceive().TurnOffAsync();
    }

    [Fact]
    public async Task Dryer_AntiCrease_BelowOffWatts_SwitchesOffAfterDelay()
    {
        UseDryer();
        await DryAndCoolAsync();
        await AntiCreaseAsync(minutes: 20);

        await DryerTickAsync(1.5, times: 11);              // standby (door opened), 55 s
        await _tapo.DidNotReceive().TurnOffAsync();
        await DryerTickAsync(1.5, times: 1);               // 60 s below 3 W
        await _tapo.Received(1).TurnOffAsync();
        Assert.False(_dryer.AntiCreaseHold);
    }

    [Fact]
    public async Task Dryer_AntiCrease_MaxHold_SwitchesOff()
    {
        UseDryer();
        await DryAndCoolAsync();
        await AntiCreaseAsync(minutes: 15);                // hold starts 7 min in
        await DryerTickAsync(4.3, times: 12 * 60 * 3);     // 3 h resting at 4.3 W
        await _tapo.Received(1).TurnOffAsync();
        Assert.False(_dryer.AntiCreaseHold);
    }

    [Fact]
    public async Task Dryer_AntiCrease_NewClaimEndsHoldWithoutCuttingPlug()
    {
        UseDryer();
        await DryAndCoolAsync();
        await AntiCreaseAsync(minutes: 10);
        Assert.True(_dryer.AntiCreaseHold);

        await _dryer.StartCycleAsync(TestUserId, TestUser);
        await DryerTickAsync(4.3);
        Assert.False(_dryer.AntiCreaseHold);
        await _tapo.DidNotReceive().TurnOffAsync();

        // Bursts alone (two polls) never pass the three-poll start debounce.
        await AntiCreaseAsync(minutes: 5);
        Assert.False(_dryer.CycleRunning);
    }

    [Fact]
    public async Task Dryer_NoAntiCrease_SwitchesOffAtEndAsBefore()
    {
        UseDryer();
        var coolDownEnd = await DryAndCoolAsync();

        await DryerTickAsync(1.5, times: 84);              // standby straight after cool-down

        Assert.False(_dryer.CycleRunning);
        Assert.False(_dryer.AntiCreaseHold);
        await _tapo.Received(1).TurnOffAsync();
        Assert.Equal(coolDownEnd, Assert.Single(await RecordsAsync()).End);
    }
}
