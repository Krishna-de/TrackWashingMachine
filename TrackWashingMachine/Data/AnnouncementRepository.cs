using System.Globalization;

namespace TrackWashingMachine.Data;

public sealed class Announcement
{
    public int      Id        { get; set; }
    public string   Title     { get; set; } = "";
    public string   Body      { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public bool     IsActive  { get; set; }
    /// <summary>How many non-admin tenants have acknowledged it.</summary>
    public int AckCount   { get; set; }
    public int TenantCount { get; set; }
}

/// <summary>
/// Notices shown to tenants until each one acknowledges. Acknowledgement is per user and
/// per announcement, so posting a new notice re-prompts everyone without disturbing the
/// record of who saw the previous one.
/// </summary>
public class AnnouncementRepository
{
    private readonly SqliteDb _db;
    public AnnouncementRepository(SqliteDb db) => _db = db;

    /// <summary>The oldest active announcement this user has not yet acknowledged.</summary>
    public async Task<Announcement?> GetPendingForUserAsync(int userId)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT a.Id, a.Title, a.Body, a.CreatedAt
            FROM Announcements a
            WHERE a.IsActive = 1
              AND NOT EXISTS (SELECT 1 FROM AnnouncementAcks k
                               WHERE k.AnnouncementId = a.Id AND k.UserId = $uid)
            ORDER BY a.CreatedAt ASC
            LIMIT 1
        """;
        cmd.Parameters.AddWithValue("$uid", userId);
        using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;
        return new Announcement
        {
            Id        = r.GetInt32(0),
            Title     = r.GetString(1),
            Body      = r.GetString(2),
            CreatedAt = DateTime.Parse(r.GetString(3), null, DateTimeStyles.RoundtripKind),
            IsActive  = true
        };
    }

    public async Task AcknowledgeAsync(int announcementId, int userId)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO AnnouncementAcks (AnnouncementId, UserId, AckedAt)
            VALUES ($a, $u, $at)
            ON CONFLICT(AnnouncementId, UserId) DO NOTHING
        """;
        cmd.Parameters.AddWithValue("$a",  announcementId);
        cmd.Parameters.AddWithValue("$u",  userId);
        cmd.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("o"));
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<int> CreateAsync(string title, string body)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Announcements (Title, Body, CreatedAt, IsActive)
            VALUES ($t, $b, $at, 1);
            SELECT last_insert_rowid();
        """;
        cmd.Parameters.AddWithValue("$t",  title);
        cmd.Parameters.AddWithValue("$b",  body);
        cmd.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("o"));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    /// <summary>All announcements with read counts, for the admin view.</summary>
    public async Task<List<Announcement>> GetAllAsync()
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT a.Id, a.Title, a.Body, a.CreatedAt, a.IsActive,
                   (SELECT COUNT(*) FROM AnnouncementAcks k
                     JOIN Users u ON u.Id = k.UserId AND u.IsAdmin = 0 AND u.IsArchived = 0
                    WHERE k.AnnouncementId = a.Id),
                   (SELECT COUNT(*) FROM Users WHERE IsAdmin = 0 AND IsArchived = 0)
            FROM Announcements a
            ORDER BY a.CreatedAt DESC
        """;
        using var r = await cmd.ExecuteReaderAsync();
        var list = new List<Announcement>();
        while (await r.ReadAsync())
            list.Add(new Announcement
            {
                Id          = r.GetInt32(0),
                Title       = r.GetString(1),
                Body        = r.GetString(2),
                CreatedAt   = DateTime.Parse(r.GetString(3), null, DateTimeStyles.RoundtripKind),
                IsActive    = r.GetInt32(4) != 0,
                AckCount    = r.GetInt32(5),
                TenantCount = r.GetInt32(6)
            });
        return list;
    }

    /// <summary>
    /// Rewrites a notice in place. Intended for correcting wording before tenants have
    /// seen it; existing acknowledgements are left alone, so anyone who already accepted
    /// it is not re-prompted.
    /// </summary>
    public async Task UpdateAsync(int id, string title, string body)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Announcements SET Title = $t, Body = $b WHERE Id = $id";
        cmd.Parameters.AddWithValue("$t",  title);
        cmd.Parameters.AddWithValue("$b",  body);
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task SetActiveAsync(int id, bool active)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Announcements SET IsActive = $a WHERE Id = $id";
        cmd.Parameters.AddWithValue("$a",  active ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync();
    }
}
