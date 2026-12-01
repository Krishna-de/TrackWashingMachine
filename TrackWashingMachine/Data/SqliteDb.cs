using Microsoft.Data.Sqlite;

namespace TrackWashingMachine.Data;

public class SqliteDb
{
    private readonly string _connectionString;

    public SqliteDb(IConfiguration config)
    {
        _connectionString = config.GetConnectionString("Default") ?? "Data Source=washer.db";
    }

    public SqliteConnection GetConnection() => new(_connectionString);

    public async Task InitializeAsync()
    {
        using var conn = GetConnection();
        await conn.OpenAsync();

        // Base schema
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;

            CREATE TABLE IF NOT EXISTS Users (
                Id           INTEGER PRIMARY KEY AUTOINCREMENT,
                Username     TEXT    NOT NULL UNIQUE,
                PasswordHash TEXT    NOT NULL
            );

            CREATE TABLE IF NOT EXISTS ConsumptionRecords (
                Id            INTEGER PRIMARY KEY AUTOINCREMENT,
                UserId        INTEGER NOT NULL,
                StartTime     TEXT    NOT NULL,
                EndTime       TEXT,
                EnergyUsedKWh REAL,
                FOREIGN KEY(UserId) REFERENCES Users(Id)
            );
        """;
        await cmd.ExecuteNonQueryAsync();

        // Versioned migrations
        await RunMigrationsAsync(conn);

        // Seed admin if empty
        var countCmd = conn.CreateCommand();
        countCmd.CommandText = "SELECT COUNT(*) FROM Users";
        var count = (long)(await countCmd.ExecuteScalarAsync() ?? 0L);
        if (count == 0)
        {
            var seed = conn.CreateCommand();
            seed.CommandText = """
                INSERT INTO Users (Username, PasswordHash, Apartment, IsAdmin)
                VALUES ($u, $p, 'Admin', 1)
            """;
            seed.Parameters.AddWithValue("$u", "admin");
            seed.Parameters.AddWithValue("$p", BCrypt.Net.BCrypt.HashPassword("admin123"));
            await seed.ExecuteNonQueryAsync();
        }
    }

    private static async Task RunMigrationsAsync(SqliteConnection conn)
    {
        var verCmd = conn.CreateCommand();
        verCmd.CommandText = "PRAGMA user_version";
        var version = (long)(await verCmd.ExecuteScalarAsync() ?? 0L);

        if (version < 1)
        {
            // Add Apartment + IsAdmin to Users, create Payments table
            var m = conn.CreateCommand();
            m.CommandText = """
                ALTER TABLE Users ADD COLUMN Apartment TEXT NOT NULL DEFAULT '';
                ALTER TABLE Users ADD COLUMN IsAdmin   INTEGER NOT NULL DEFAULT 0;

                -- Promote the seeded admin account so it can access admin pages
                UPDATE Users SET IsAdmin = 1, Apartment = 'Admin' WHERE Username = 'admin' AND IsAdmin = 0;

                CREATE TABLE IF NOT EXISTS Payments (
                    Id          INTEGER PRIMARY KEY AUTOINCREMENT,
                    UserId      INTEGER NOT NULL,
                    Month       TEXT    NOT NULL,
                    AmountPaid  REAL    NOT NULL DEFAULT 0,
                    PaidAt      TEXT,
                    Notes       TEXT    NOT NULL DEFAULT '',
                    UNIQUE(UserId, Month),
                    FOREIGN KEY(UserId) REFERENCES Users(Id)
                );

                PRAGMA user_version = 1;
            """;
            await m.ExecuteNonQueryAsync();
        }

        if (version < 2)
        {
            var m = conn.CreateCommand();
            m.CommandText = """
                ALTER TABLE ConsumptionRecords ADD COLUMN MachineType TEXT NOT NULL DEFAULT 'Washer';
                PRAGMA user_version = 2;
            """;
            await m.ExecuteNonQueryAsync();
        }

        if (version < 3)
        {
            var m = conn.CreateCommand();
            m.CommandText = """
                CREATE TABLE IF NOT EXISTS MachineState (
                    MachineName TEXT PRIMARY KEY,
                    UserId      INTEGER NOT NULL,
                    Username    TEXT    NOT NULL,
                    ClaimedAt   TEXT    NOT NULL
                );
                PRAGMA user_version = 3;
            """;
            await m.ExecuteNonQueryAsync();
        }

        if (version < 4)
        {
            var m = conn.CreateCommand();
            m.CommandText = """
                ALTER TABLE ConsumptionRecords ADD COLUMN EnergyMerged INTEGER NOT NULL DEFAULT 0;
                PRAGMA user_version = 4;
            """;
            await m.ExecuteNonQueryAsync();
        }

        if (version < 5)
        {
            var m = conn.CreateCommand();
            m.CommandText = """
                ALTER TABLE Users ADD COLUMN CreatedAt TEXT;

                UPDATE Users SET CreatedAt = (
                    SELECT MIN(c.StartTime) FROM ConsumptionRecords c WHERE c.UserId = Users.Id
                ) WHERE CreatedAt IS NULL;

                UPDATE Users SET CreatedAt = datetime('now') WHERE CreatedAt IS NULL;

                PRAGMA user_version = 5;
            """;
            await m.ExecuteNonQueryAsync();
        }

        if (version < 6)
        {
            // Use separate commands so a partial prior run doesn't crash on duplicate column
            var cols = conn.CreateCommand();
            cols.CommandText = "SELECT name FROM pragma_table_info('Users')";
            using var colsR = await cols.ExecuteReaderAsync();
            var existing = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (await colsR.ReadAsync()) existing.Add(colsR.GetString(0));
            colsR.Close();

            if (!existing.Contains("IsArchived"))
            {
                var m = conn.CreateCommand();
                m.CommandText = "ALTER TABLE Users ADD COLUMN IsArchived INTEGER NOT NULL DEFAULT 0";
                await m.ExecuteNonQueryAsync();
            }
            if (!existing.Contains("ArchivedAt"))
            {
                var m = conn.CreateCommand();
                m.CommandText = "ALTER TABLE Users ADD COLUMN ArchivedAt TEXT";
                await m.ExecuteNonQueryAsync();
            }
            var ver = conn.CreateCommand();
            ver.CommandText = "PRAGMA user_version = 6";
            await ver.ExecuteNonQueryAsync();
        }

        if (version < 7)
        {
            // Tenant-filed disputes about a cycle, resolved by the admin over Telegram.
            var m = conn.CreateCommand();
            m.CommandText = """
                CREATE TABLE IF NOT EXISTS CycleReports (
                    Id         INTEGER PRIMARY KEY AUTOINCREMENT,
                    RecordId   INTEGER NOT NULL,
                    UserId     INTEGER NOT NULL,
                    Comment    TEXT    NOT NULL,
                    CreatedAt  TEXT    NOT NULL,
                    Status     TEXT    NOT NULL DEFAULT 'open',
                    Resolution TEXT,
                    ResolvedAt TEXT,
                    FOREIGN KEY(RecordId) REFERENCES ConsumptionRecords(Id),
                    FOREIGN KEY(UserId)   REFERENCES Users(Id)
                );
                CREATE INDEX IF NOT EXISTS IX_CycleReports_Status   ON CycleReports(Status);
                CREATE INDEX IF NOT EXISTS IX_CycleReports_RecordId ON CycleReports(RecordId);
                PRAGMA user_version = 7;
            """;
            await m.ExecuteNonQueryAsync();
        }

        if (version < 8)
        {
            // v7 gave CycleReports foreign keys onto ConsumptionRecords and Users, which
            // made a report block deletion of the very cycle it disputes ("FOREIGN KEY
            // constraint failed"). A report is an audit record: it must outlive both the
            // cycle it refers to and the tenant who filed it. SQLite cannot drop a
            // constraint in place, so rebuild the table without them.
            var m = conn.CreateCommand();
            m.CommandText = """
                CREATE TABLE CycleReports_new (
                    Id         INTEGER PRIMARY KEY AUTOINCREMENT,
                    RecordId   INTEGER NOT NULL,
                    UserId     INTEGER NOT NULL,
                    Comment    TEXT    NOT NULL,
                    CreatedAt  TEXT    NOT NULL,
                    Status     TEXT    NOT NULL DEFAULT 'open',
                    Resolution TEXT,
                    ResolvedAt TEXT
                );
                INSERT INTO CycleReports_new
                    (Id, RecordId, UserId, Comment, CreatedAt, Status, Resolution, ResolvedAt)
                SELECT Id, RecordId, UserId, Comment, CreatedAt, Status, Resolution, ResolvedAt
                FROM CycleReports;
                DROP TABLE CycleReports;
                ALTER TABLE CycleReports_new RENAME TO CycleReports;
                CREATE INDEX IF NOT EXISTS IX_CycleReports_Status   ON CycleReports(Status);
                CREATE INDEX IF NOT EXISTS IX_CycleReports_RecordId ON CycleReports(RecordId);
                PRAGMA user_version = 8;
            """;
            await m.ExecuteNonQueryAsync();
        }

        if (version < 9)
        {
            // Machine thresholds live in the DB rather than appsettings.json because the
            // deploy script restores production appsettings on every release — anything
            // edited through the admin UI would be silently reverted.
            var m = conn.CreateCommand();
            m.CommandText = """
                CREATE TABLE IF NOT EXISTS AppSettings (
                    Key       TEXT PRIMARY KEY,
                    Value     TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );
                PRAGMA user_version = 9;
            """;
            await m.ExecuteNonQueryAsync();
        }

        if (version < 10)
        {
            // Announcements shown to tenants until each one acknowledges it.
            // Acks are per user and per announcement, so re-posting a notice re-prompts
            // everyone without affecting who already saw the previous one.
            var m = conn.CreateCommand();
            m.CommandText = """
                CREATE TABLE IF NOT EXISTS Announcements (
                    Id        INTEGER PRIMARY KEY AUTOINCREMENT,
                    Title     TEXT    NOT NULL,
                    Body      TEXT    NOT NULL,
                    CreatedAt TEXT    NOT NULL,
                    IsActive  INTEGER NOT NULL DEFAULT 1
                );
                CREATE TABLE IF NOT EXISTS AnnouncementAcks (
                    AnnouncementId INTEGER NOT NULL,
                    UserId         INTEGER NOT NULL,
                    AckedAt        TEXT    NOT NULL,
                    PRIMARY KEY (AnnouncementId, UserId)
                );
                PRAGMA user_version = 10;
            """;
            await m.ExecuteNonQueryAsync();
        }
    }
}
