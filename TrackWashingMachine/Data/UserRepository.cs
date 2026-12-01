using TrackWashingMachine.Models;

namespace TrackWashingMachine.Data;

public class UserRepository
{
    private readonly SqliteDb _db;

    public UserRepository(SqliteDb db) => _db = db;

    // ── Queries ────────────────────────────────────────────────────────────

    public async Task<User?> GetByUsernameAsync(string username)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Username, PasswordHash, Apartment, IsAdmin, CreatedAt, IsArchived, ArchivedAt FROM Users WHERE Username = $u COLLATE NOCASE";
        cmd.Parameters.AddWithValue("$u", username);
        using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? MapUser(r) : null;
    }

    public async Task<User?> GetByIdAsync(int id)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Username, PasswordHash, Apartment, IsAdmin, CreatedAt, IsArchived, ArchivedAt FROM Users WHERE Id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? MapUser(r) : null;
    }

    public async Task<List<User>> GetAllAsync()
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Username, PasswordHash, Apartment, IsAdmin, CreatedAt, IsArchived, ArchivedAt FROM Users ORDER BY IsAdmin DESC, Username";
        using var r = await cmd.ExecuteReaderAsync();
        var list = new List<User>();
        while (await r.ReadAsync()) list.Add(MapUser(r));
        return list;
    }

    // ── Commands ───────────────────────────────────────────────────────────

    public async Task<int> CreateAsync(string username, string passwordHash, string apartment, bool isAdmin = false)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Users (Username, PasswordHash, Apartment, IsAdmin, CreatedAt)
            VALUES ($u, $p, $apt, $admin, datetime('now'));
            SELECT last_insert_rowid();
        """;
        cmd.Parameters.AddWithValue("$u", username);
        cmd.Parameters.AddWithValue("$p", passwordHash);
        cmd.Parameters.AddWithValue("$apt", apartment);
        cmd.Parameters.AddWithValue("$admin", isAdmin ? 1 : 0);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    public async Task UpdateAsync(int id, string username, string apartment, bool isAdmin)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET Username = $u, Apartment = $apt, IsAdmin = $admin WHERE Id = $id";
        cmd.Parameters.AddWithValue("$u", username);
        cmd.Parameters.AddWithValue("$apt", apartment);
        cmd.Parameters.AddWithValue("$admin", isAdmin ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpdatePasswordAsync(int userId, string passwordHash)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET PasswordHash = $p WHERE Id = $id";
        cmd.Parameters.AddWithValue("$p", passwordHash);
        cmd.Parameters.AddWithValue("$id", userId);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task SetArchivedAsync(int id, bool archived)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET IsArchived = $a, ArchivedAt = $at WHERE Id = $id";
        cmd.Parameters.AddWithValue("$a",  archived ? 1 : 0);
        cmd.Parameters.AddWithValue("$at", archived ? DateTime.UtcNow.ToString("o") : "");
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task DeleteAsync(int id)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Users WHERE Id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    // ── Mapper ─────────────────────────────────────────────────────────────

    private static User MapUser(Microsoft.Data.Sqlite.SqliteDataReader r) => new()
    {
        Id           = r.GetInt32(0),
        Username     = r.GetString(1),
        PasswordHash = r.GetString(2),
        Apartment    = r.IsDBNull(3) ? "" : r.GetString(3),
        IsAdmin      = r.GetInt32(4) == 1,
        CreatedAt    = r.IsDBNull(5) ? null : DateTime.Parse(r.GetString(5), null, System.Globalization.DateTimeStyles.RoundtripKind),
        IsArchived   = r.GetInt32(6) == 1,
        ArchivedAt   = r.IsDBNull(7) ? null : DateTime.Parse(r.GetString(7), null, System.Globalization.DateTimeStyles.RoundtripKind)
    };
}
