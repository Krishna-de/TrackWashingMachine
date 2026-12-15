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
    public async Task Dryer_AntiCrease_EndsCycleAndSwitchesOff_BilledToCoolDownEnd()
    {
        UseDryer();
        var coolDownEnd = await DryAndCoolAsync();

        // Two tumbles (at 1.5 and 3 min) mark anti-crease; the 5 min cool-down guard
        // then decides when the plug may be cut.
        await AntiCreaseAsync(minutes: 3);
        Assert.True(_dryer.CycleRunning);
        await DryerTickAsync(4.3, times: 24);              // 5 min after the cool-down

        Assert.False(_dryer.CycleRunning);
        await _tapo.Received(1).TurnOffAsync();
        var rec = Assert.Single(await RecordsAsync());
        Assert.Equal(coolDownEnd, rec.End);
    }

    [Fact]
    public async Task Dryer_OneShortBlip_DoesNotEndCycle()
    {
        UseDryer();
        await _dryer.StartCycleAsync(TestUserId, TestUser);
        await DryerTickAsync(450, times: 120);
        await DryerTickAsync(0);                           // zero-read glitch mid-drying
        await DryerTickAsync(450, times: 1);
        await DryerTickAsync(0);
        await DryerTickAsync(450, times: 120);

        Assert.True(_dryer.CycleRunning);
        await _tapo.DidNotReceive().TurnOffAsync();
    }

    [Fact]
    public async Task Dryer_AntiCreaseBurstsToEnd_IsTunable()
    {
        UseDryer();
        var t = _dryer.GetTuning();
        t.AntiCreaseBurstsToEnd = 4;
        _dryer.ApplyTuning(t);
        await DryAndCoolAsync();

        await AntiCreaseAsync(minutes: 5);                 // three tumbles, guard passed
        await DryerTickAsync(4.3);
        Assert.True(_dryer.CycleRunning);
        await AntiCreaseAsync(minutes: 2);                 // fourth
        await DryerTickAsync(4.3);                         // counted once it is over
        Assert.False(_dryer.CycleRunning);
        await _tapo.Received(1).TurnOffAsync();
    }

    [Fact]
    public async Task Washer_ShortBursts_DoNotEndCycle_AntiCreaseIsOff()
    {
        // The washer's defaults leave anti-crease handling off: short draws count as work.
        await _sut.StartCycleAsync(TestUserId, TestUser);
        await TickAsync(plugOn: true, powerW: 300, times: 3);
        for (var i = 0; i < 5; i++)
        {
            await TickAsync(plugOn: true, powerW: 1,  times: 2);   // under its 15 s end delay
            await TickAsync(plugOn: true, powerW: 50, times: 1);
        }
        Assert.True(_sut.CycleRunning);
    }

    [Fact]
    public async Task Dryer_NoAntiCrease_SwitchesOffAtEndAsBefore()
    {
        UseDryer();
        var coolDownEnd = await DryAndCoolAsync();

        await DryerTickAsync(1.5, times: 84);              // standby straight after cool-down

        Assert.False(_dryer.CycleRunning);
        await _tapo.Received(1).TurnOffAsync();
        Assert.Equal(coolDownEnd, Assert.Single(await RecordsAsync()).End);
    }

    // ──────────────────────────────────────────────────────────────────────
    // Claim timeout: Start pressed, machine never started
    // ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Claim_NoPowerFor15Minutes_IsCancelledWithoutCharge()
    {
        UseDryer();
        await _dryer.StartCycleAsync(TestUserId, TestUser);
        Assert.NotNull(_dryer.ClaimExpiresAt);

        await DryerTickAsync(1.5, times: 179);                 // 14 min 55 s: still waiting
        Assert.Equal(TestUserId, _dryer.CurrentUserId);
        await _tapo.DidNotReceive().TurnOffAsync();

        await DryerTickAsync(1.5);                             // 15 min
        Assert.Equal(0, _dryer.CurrentUserId);
        Assert.False(_dryer.CycleRunning);
        Assert.Null(_dryer.ClaimExpiresAt);
        await _tapo.Received(1).TurnOffAsync();
        Assert.Empty(await RecordsAsync());                    // nothing to bill

        // Laundry goes in later: the plug coming back on must not re-claim on its own.
        await DryerTickAsync(450, times: 5);
        Assert.False(_dryer.CycleRunning);
        Assert.Equal(0, _dryer.CurrentUserId);
    }

    [Fact]
    public async Task Claim_MachineStartsWithin15Minutes_RunsNormally()
    {
        UseDryer();
        await _dryer.StartCycleAsync(TestUserId, TestUser);
        await DryerTickAsync(1.5, times: 150);                 // 12.5 min loading
        await DryerTickAsync(450, times: 200);                 // starts and keeps drying past 15 min
        Assert.True(_dryer.CycleRunning);
        Assert.Equal(TestUserId, _dryer.CurrentUserId);
        Assert.Null(_dryer.ClaimExpiresAt);
        Assert.Single(await RecordsAsync());
    }

    // ──────────────────────────────────────────────────────────────────────
    // Finish estimate
    // ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Dryer_Estimate_TypicalDryThenExactCoolDown()
    {
        UseDryer();
        await _dryer.StartCycleAsync(TestUserId, TestUser);
        await DryerTickAsync(450, times: 3);                   // started
        var started = _clock;
        Assert.Equal("drying", _dryer.Phase);
        var est = _dryer.EstimatedEndUtc!.Value;
        // One conservative drying length (195 min) + 9 min cool-down, within a poll
        Assert.InRange((est - started).TotalMinutes, 203.5, 204.5);

        // A cool-down is only believed after CoolDownNotBefore, because drying dips into the
        // same power band and back for minutes at a time earlier on.
        await DryerTickAsync(450, times: 12 * 60);             // 60 min in: too early
        await DryerTickAsync(100, times: 12);
        Assert.Equal("drying", _dryer.Phase);

        await DryerTickAsync(450, times: 12 * 60);             // past 110 min of drying
        await DryerTickAsync(100, times: 12);                  // 1 min into the cool-down
        Assert.Equal("cooling", _dryer.Phase);
        // Confirming the cool-down moves the finish earlier, which the clamp allows, and
        // pins it to within about a minute.
        Assert.InRange((_dryer.EstimatedEndUtc!.Value - _clock).TotalMinutes, 7.5, 8.5);
        Assert.True(_dryer.EstimatedEndUtc!.Value < est);
    }

    [Fact]
    public void Washer_Estimate_HeatedVsCold()
    {
        var t0 = new DateTime(2026, 11, 7, 9, 0, 0, DateTimeKind.Utc);
        var heated = new CycleEstimator("Washer", t0);
        heated.Add(t0.AddMinutes(1), 20);
        Assert.Equal(t0.AddMinutes(90), heated.EstimatedEnd);  // heater not due yet: assume heated
        heated.Add(t0.AddMinutes(3), 2000);
        heated.Add(t0.AddMinutes(30), 25);
        Assert.Equal(t0.AddMinutes(90), heated.EstimatedEnd);
        heated.Add(t0.AddMinutes(89), 25);                     // still inside the estimate
        Assert.Equal(t0.AddMinutes(90), heated.EstimatedEnd);
        heated.Add(t0.AddMinutes(95), 25);                     // ran past it
        Assert.Null(heated.EstimatedEnd);                      // no figure beats a wrong one

        // The heater has been seen as late as 13.7 min in, so a program counts as unheated
        // only once the whole window has passed without it. Calling it cold sooner would mean
        // pushing the estimate back out when the heater does arrive.
        var lateHeat = new CycleEstimator("Washer", t0);
        lateHeat.Add(t0.AddMinutes(14), 25);
        Assert.Equal(t0.AddMinutes(90), lateHeat.EstimatedEnd);

        var cold = new CycleEstimator("Washer", t0);
        cold.Add(t0.AddMinutes(16), 25);                       // no heater in the whole window
        Assert.Equal(t0.AddMinutes(55), cold.EstimatedEnd);
    }

    [Fact]
    public void Estimate_NeverMovesLater()
    {
        // A countdown that goes up tells the tenant the last number was wrong. Whatever the
        // machine does, the promised finish may only be pulled in.
        var t0 = new DateTime(2026, 11, 7, 9, 0, 0, DateTimeKind.Utc);
        foreach (var machine in new[] { "Washer", "Dryer" })
        {
            var est  = new CycleEstimator(machine, t0);
            var seen = DateTime.MaxValue;
            // Going past the estimate clears the figure from the tile, and a later one may
            // then be taken up: that is not a countdown running backwards, so the comparison
            // restarts whenever no figure is being shown.
            // Drying/washing, a stall, a burst, the cool-down band, then the quiet tail.
            double[] profile = [2000, 450, 450, 4, 4, 60, 450, 100, 100, 100, 100, 4, 60, 4, 4];
            for (var minute = 0; minute < 240; minute++)
            {
                est.Add(t0.AddMinutes(minute), profile[minute % profile.Length]);
                if (est.EstimatedEnd is not { } end) { seen = DateTime.MaxValue; continue; }
                Assert.True(end <= seen,
                    $"{machine}: estimate moved later at minute {minute} ({seen:HH:mm} -> {end:HH:mm})");
                seen = end;
            }
        }
    }

    // ──────────────────────────────────────────────────────────────────────
    // End-of-cycle log
    // ──────────────────────────────────────────────────────────────────────

    private async Task<List<CycleEndLogEntry>> EndLogAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        return await new CycleEndLogRepository(scope.ServiceProvider.GetRequiredService<SqliteDb>())
            .GetRecentAsync();
    }

    private CycleEndLogger NewEndLogger()
    {
        using var scope = _scopeFactory.CreateScope();
        return new CycleEndLogger(_eventLog, scope.ServiceProvider.GetRequiredService<SqliteDb>(),
                                  NullLogger<CycleEndLogger>.Instance);
    }

    [Fact]
    public async Task EndLog_RecordsWhyAndWhenEachCycleEnded()
    {
        var logger = NewEndLogger();
        UseDryer();

        // 1: a claim that never started
        await _dryer.StartCycleAsync(TestUserId, TestUser);
        await DryerTickAsync(1.5, times: 180);
        // 2: a full dry ending in anti-crease
        await DryAndCoolAsync();
        await AntiCreaseAsync(minutes: 10);
        Assert.False(_dryer.CycleRunning);
        await logger.DrainAsync();

        var log = await EndLogAsync();
        Assert.Equal(2, log.Count);
        Assert.Equal("cycle_ended", log[0].Reason);
        Assert.Equal("anti_crease", log[0].Detail);
        Assert.Equal("Dryer", log[0].Machine);
        Assert.Equal(TestUser, log[0].Username);
        Assert.True(log[0].DurationMin > 30);
        Assert.Equal("claim_expired", log[1].Reason);
        Assert.Equal(0, log[1].AmountDue);
    }

    [Fact]
    public async Task EndLog_KeepsThirtyDays()
    {
        var logger = NewEndLogger();
        var now = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
        using (var scope = _scopeFactory.CreateScope())
        {
            var repo = new CycleEndLogRepository(scope.ServiceProvider.GetRequiredService<SqliteDb>());
            var p = System.Text.Json.JsonSerializer.SerializeToElement(new { username = TestUser });
            await repo.AddAsync(now.AddDays(-31), "cycle_ended", "Washer", p);
            await repo.AddAsync(now.AddDays(-29), "cycle_ended", "Washer", p);
        }

        logger.UtcNow = () => now;
        await logger.PruneAsync();

        var left = Assert.Single(await EndLogAsync());
        Assert.Equal(now.AddDays(-29), left.LoggedAt);
    }

    [Fact]
    public async Task EndLog_IgnoresIdleOffWithNobodyAndOtherEvents()
    {
        var logger = NewEndLogger();
        _eventLog.Write("idle_auto_off", "Washer", new { idle_seconds = 600 });
        _eventLog.Write("cycle_started", "Washer", new { user_id = 1 });
        _eventLog.Write("plug_on", "Washer", new { power_w = 1.0 });
        await logger.DrainAsync();
        Assert.Empty(await EndLogAsync());
    }
}
