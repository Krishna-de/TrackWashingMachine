using TrackWashingMachine.Models;

namespace TrackWashingMachine.Data;

public class ConsumptionRepository
{
    private readonly SqliteDb _db;

    public ConsumptionRepository(SqliteDb db) => _db = db;

    public async Task<int> StartRecordAsync(int userId, DateTime startTime, string machineType)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ConsumptionRecords (UserId, StartTime, MachineType)
            VALUES ($uid, $start, $machine);
            SELECT last_insert_rowid();
        """;
        cmd.Parameters.AddWithValue("$uid",     userId);
        cmd.Parameters.AddWithValue("$start",   startTime.ToString("o"));
        cmd.Parameters.AddWithValue("$machine", machineType);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    public async Task EndRecordAsync(int recordId, DateTime endTime, double energyKWh)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE ConsumptionRecords
            SET EndTime = $end, EnergyUsedKWh = $energy
            WHERE Id = $id
        """;
        cmd.Parameters.AddWithValue("$end",    endTime.ToString("o"));
        cmd.Parameters.AddWithValue("$energy", energyKWh);
        cmd.Parameters.AddWithValue("$id",     recordId);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<List<ConsumptionRecord>> GetByUserAsync(int userId)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT c.Id, c.UserId, u.Username, c.MachineType, c.StartTime, c.EndTime, c.EnergyUsedKWh, c.EnergyMerged
            FROM ConsumptionRecords c
            JOIN Users u ON u.Id = c.UserId
            WHERE c.UserId = $uid
            ORDER BY c.StartTime DESC
        """;
        cmd.Parameters.AddWithValue("$uid", userId);
        return await ReadRecordsAsync(cmd);
    }

    public async Task<List<ConsumptionRecord>> GetAllAsync()
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT c.Id, c.UserId, u.Username, c.MachineType, c.StartTime, c.EndTime, c.EnergyUsedKWh, c.EnergyMerged
            FROM ConsumptionRecords c
            JOIN Users u ON u.Id = c.UserId
            ORDER BY c.StartTime DESC
            LIMIT 200
        """;
        return await ReadRecordsAsync(cmd);
    }

    /// <summary>
    /// Returns per-machine stats for a user:
    /// average cycle seconds (all-time) and this-month cycle counts + hours.
    /// </summary>
    public async Task<List<MachineStats>> GetUserStatsAsync(int userId, string month)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                MachineType,
                COUNT(*)                                                               AS TotalCycles,
                AVG((julianday(EndTime) - julianday(StartTime)) * 86400.0)            AS AvgSeconds,
                SUM(CASE WHEN substr(StartTime,1,7) = $month THEN 1   ELSE 0 END)     AS MonthCycles,
                SUM(CASE WHEN substr(StartTime,1,7) = $month
                         THEN (julianday(EndTime) - julianday(StartTime)) * 24.0
                         ELSE 0 END)                                                   AS MonthHours
            FROM ConsumptionRecords
            WHERE UserId = $uid AND EndTime IS NOT NULL
            GROUP BY MachineType
        """;
        cmd.Parameters.AddWithValue("$uid",   userId);
        cmd.Parameters.AddWithValue("$month", month);

        using var r = await cmd.ExecuteReaderAsync();
        var list = new List<MachineStats>();
        while (await r.ReadAsync())
            list.Add(new MachineStats
            {
                MachineType  = r.GetString(0),
                TotalCycles  = r.GetInt32(1),
                AvgSeconds   = r.IsDBNull(2) ? 0 : r.GetDouble(2),
                MonthCycles  = r.GetInt32(3),
                MonthHours   = r.GetDouble(4)
            });
        return list;
    }

    public async Task DeleteOrphanedOpenRecordsAsync(string machineType, int keepId)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM ConsumptionRecords
            WHERE MachineType = $machine AND EndTime IS NULL AND Id != $keepId
        """;
        cmd.Parameters.AddWithValue("$machine", machineType);
        cmd.Parameters.AddWithValue("$keepId",  keepId);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<ConsumptionRecord?> GetOpenRecordAsync(string machineType)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT c.Id, c.UserId, u.Username, c.MachineType, c.StartTime, c.EndTime, c.EnergyUsedKWh, c.EnergyMerged
            FROM ConsumptionRecords c
            JOIN Users u ON u.Id = c.UserId
            WHERE c.MachineType = $machine AND c.EndTime IS NULL
            ORDER BY c.StartTime ASC
            LIMIT 1
        """;
        cmd.Parameters.AddWithValue("$machine", machineType);
        var list = await ReadRecordsAsync(cmd);
        return list.Count > 0 ? list[0] : null;
    }

    public async Task<ConsumptionRecord?> GetByIdAsync(int id)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT c.Id, c.UserId, u.Username, c.MachineType, c.StartTime, c.EndTime, c.EnergyUsedKWh, c.EnergyMerged
            FROM ConsumptionRecords c
            JOIN Users u ON u.Id = c.UserId
            WHERE c.Id = $id
        """;
        cmd.Parameters.AddWithValue("$id", id);
        var list = await ReadRecordsAsync(cmd);
        return list.Count > 0 ? list[0] : null;
    }

    public async Task AddManualRecordAsync(int userId, string machineType, DateTime startTime, DateTime endTime)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ConsumptionRecords (UserId, MachineType, StartTime, EndTime, EnergyUsedKWh)
            VALUES ($uid, $machine, $start, $end, 0)
        """;
        cmd.Parameters.AddWithValue("$uid",     userId);
        cmd.Parameters.AddWithValue("$machine", machineType);
        cmd.Parameters.AddWithValue("$start",   startTime.ToString("o"));
        cmd.Parameters.AddWithValue("$end",     endTime.ToString("o"));
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<DateTime?> GetLastEndTimeAsync(string machineType)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT EndTime FROM ConsumptionRecords
            WHERE MachineType = $machine AND EndTime IS NOT NULL
            ORDER BY EndTime DESC
            LIMIT 1
        """;
        cmd.Parameters.AddWithValue("$machine", machineType);
        var result = await cmd.ExecuteScalarAsync();
        if (result is null || result is DBNull) return null;
        return DateTime.Parse((string)result);
    }

    /// <summary>Monthly kWh totals per machine from completed cycles, newest first.</summary>
    public async Task<List<MonthlyEnergyTotal>> GetMonthlyTotalsAsync()
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                substr(StartTime, 1, 7)  AS Month,
                MachineType,
                COUNT(*)                 AS Cycles,
                COALESCE(SUM(EnergyUsedKWh), 0) AS TotalKwh
            FROM ConsumptionRecords
            WHERE EndTime IS NOT NULL
            GROUP BY Month, MachineType
            ORDER BY Month DESC, MachineType
        """;
        using var reader = await cmd.ExecuteReaderAsync();
        var list = new List<MonthlyEnergyTotal>();
        while (await reader.ReadAsync())
            list.Add(new MonthlyEnergyTotal
            {
                Month       = reader.GetString(0),
                MachineType = reader.GetString(1),
                Cycles      = reader.GetInt32(2),
                DbKwh       = reader.GetDouble(3)
            });
        return list;
    }

    public async Task MergeEnergyAsync(int id, double energyKWh)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE ConsumptionRecords
            SET EnergyUsedKWh = $energy, EnergyMerged = 1
            WHERE Id = $id
        """;
        cmd.Parameters.AddWithValue("$energy", energyKWh);
        cmd.Parameters.AddWithValue("$id",     id);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<List<ConsumptionRecord>> ReadRecordsAsync(Microsoft.Data.Sqlite.SqliteCommand cmd)
    {
        using var reader = await cmd.ExecuteReaderAsync();
        var list = new List<ConsumptionRecord>();
        while (await reader.ReadAsync())
        {
            list.Add(new ConsumptionRecord
            {
                Id            = reader.GetInt32(0),
                UserId        = reader.GetInt32(1),
                Username      = reader.GetString(2),
                MachineType   = reader.IsDBNull(3) ? "Washer" : reader.GetString(3),
                StartTime     = DateTime.Parse(reader.GetString(4)),
                EndTime       = reader.IsDBNull(5) ? null : DateTime.Parse(reader.GetString(5)),
                EnergyUsedKWh = reader.IsDBNull(6) ? null : reader.GetDouble(6),
                EnergyMerged  = !reader.IsDBNull(7) && reader.GetInt32(7) != 0
            });
        }
        return list;
    }
}
