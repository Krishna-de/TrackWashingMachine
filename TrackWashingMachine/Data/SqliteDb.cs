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

        if (version < 11)
        {
            // Payments used to be one running total per tenant per month, overwritten on
            // every save. That lost every individual payment, could not express a correction,
            // and let each screen net months against each other differently. From here on a
            // tenant's account is a list of entries — each payment or correction its own row —
            // and every screen derives the same balance from charges minus entries.
            //
            // Each non-zero monthly total becomes one entry, dated when it was recorded, so
            // every tenant's lifetime balance is unchanged by the migration. The old Payments
            // table is left in place untouched as a pre-migration snapshot; nothing reads it.
            using var tx = conn.BeginTransaction();
            var m = conn.CreateCommand();
            m.Transaction = tx;
            m.CommandText = """
                CREATE TABLE IF NOT EXISTS PaymentEntries (
                    Id          INTEGER PRIMARY KEY AUTOINCREMENT,
                    UserId      INTEGER NOT NULL,
                    Kind        TEXT    NOT NULL DEFAULT 'payment',  -- 'payment' | 'correction'
                    Amount      REAL    NOT NULL,                    -- + lowers what the tenant owes, − raises it
                    PaidAt      TEXT    NOT NULL,                    -- when the money moved (UTC)
                    Notes       TEXT    NOT NULL DEFAULT '',
                    CreatedAt   TEXT    NOT NULL,                    -- when it was entered (UTC)
                    LegacyMonth TEXT,                                -- set only on rows migrated from Payments
                    FOREIGN KEY(UserId) REFERENCES Users(Id)
                );
                CREATE INDEX IF NOT EXISTS IX_PaymentEntries_User ON PaymentEntries(UserId, PaidAt);

                INSERT INTO PaymentEntries (UserId, Kind, Amount, PaidAt, Notes, CreatedAt, LegacyMonth)
                SELECT UserId,
                       CASE WHEN AmountPaid < 0 THEN 'correction' ELSE 'payment' END,
                       ROUND(AmountPaid, 2),
                       COALESCE(NULLIF(PaidAt, ''), Month || '-28T12:00:00.0000000Z'),
                       COALESCE(Notes, ''),
                       COALESCE(NULLIF(PaidAt, ''), Month || '-28T12:00:00.0000000Z'),
                       Month
                FROM Payments
                WHERE AmountPaid <> 0
                ORDER BY COALESCE(NULLIF(PaidAt, ''), Month || '-28T12:00:00.0000000Z'), Id;

                PRAGMA user_version = 11;
            """;
            await m.ExecuteNonQueryAsync();
            tx.Commit();
        }

        if (version < 12)
        {
            // Why and when each cycle ended (normal finish, anti-crease, claim expired, plug
            // cut, ...). Kept 30 days and pruned by CycleEndLogger; nothing else reads it.
            var m = conn.CreateCommand();
            m.CommandText = """
                CREATE TABLE IF NOT EXISTS CycleEndLog (
                    Id          INTEGER PRIMARY KEY AUTOINCREMENT,
                    LoggedAt    TEXT    NOT NULL,   -- UTC, when the end was detected
                    Machine     TEXT    NOT NULL,
                    Reason      TEXT    NOT NULL,   -- event type, e.g. cycle_ended, claim_expired
                    Detail      TEXT,               -- e.g. anti_crease, deep_off, end_delay
                    UserId      INTEGER,
                    Username    TEXT,
                    StartedAt   TEXT,
                    EndedAt     TEXT,               -- billed end
                    DurationMin REAL,
                    EnergyKWh   REAL,
                    AmountDue   REAL,
                    Payload     TEXT    NOT NULL    -- the full event, as JSON
                );
                CREATE INDEX IF NOT EXISTS IX_CycleEndLog_LoggedAt ON CycleEndLog(LoggedAt);
                PRAGMA user_version = 12;
            """;
            await m.ExecuteNonQueryAsync();
        }

        if (version < 13)
        {
            // What the laundry's electricity costs: a price per kWh and a fixed monthly
            // charge (Grundpreis), both including tax. Each row applies from ValidFrom
            // until the next row, so a supplier or price change keeps old months at the
            // prices they were actually billed at. Nothing is counted before the first row.
            // Seeded from the 2025/26 bill (27.6 ct/kWh, €17.90/month), starting on the
            // first recorded cycle so costs and charges cover the same period.
            var m = conn.CreateCommand();
            m.CommandText = """
                CREATE TABLE IF NOT EXISTS ElectricityTariffs (
                    Id            INTEGER PRIMARY KEY AUTOINCREMENT,
                    ValidFrom     TEXT    NOT NULL UNIQUE,   -- yyyy-MM-dd (UTC day)
                    PricePerKwh   REAL    NOT NULL,          -- €, tax included
                    FixedPerMonth REAL    NOT NULL,          -- €, tax included
                    Notes         TEXT,
                    CreatedAt     TEXT    NOT NULL
                );
                INSERT INTO ElectricityTariffs (ValidFrom, PricePerKwh, FixedPerMonth, Notes, CreatedAt)
                SELECT COALESCE((SELECT substr(MIN(StartTime), 1, 10) FROM ConsumptionRecords),
                                strftime('%Y-%m-%d', 'now')),
                       0.276, 17.90, 'Starting tariff', strftime('%Y-%m-%dT%H:%M:%SZ', 'now')
                WHERE NOT EXISTS (SELECT 1 FROM ElectricityTariffs);
                PRAGMA user_version = 13;
            """;
            await m.ExecuteNonQueryAsync();
        }

        if (version < 14)
        {
            // The hourly rate tenants pay, each from a start day until the next. Pricing SQL
            // takes the rate on the day a cycle started (BillingRules.RateSql), so raising the
            // rate leaves every cycle that already ran at the price it was billed at. Seeded
            // with the €0.50 that was built in until now, from before the first cycle.
            var m = conn.CreateCommand();
            m.CommandText = """
                CREATE TABLE IF NOT EXISTS BillingRates (
                    Id         INTEGER PRIMARY KEY AUTOINCREMENT,
                    ValidFrom  TEXT    NOT NULL UNIQUE,   -- yyyy-MM-dd (UTC day a cycle starts)
                    PerHour    REAL    NOT NULL,          -- € per started hour
                    Notes      TEXT,
                    CreatedAt  TEXT    NOT NULL
                );
                INSERT INTO BillingRates (ValidFrom, PerHour, Notes, CreatedAt)
                SELECT '2000-01-01', 0.50, 'Original rate', strftime('%Y-%m-%dT%H:%M:%SZ', 'now')
                WHERE NOT EXISTS (SELECT 1 FROM BillingRates);
                PRAGMA user_version = 14;
            """;
            await m.ExecuteNonQueryAsync();
        }

        if (version < 15)
        {
            // The laundry's new electricity contract and the rate that follows from it, for
            // this installation only (a fresh database, with no cycles yet, starts clean).
            //  - Yello Strom Lite from 17 Nov 2026, the day after Vattenfall's supply ended:
            //    31.50 ct/kWh and €194.10 a year, both gross, guaranteed for 12 months.
            //  - €0.60 per started hour from 1 Jan 2027. At April–September usage that is
            //    about €27.50 a month from tenants, above their share of the bill (~€16–21)
            //    once the admin's own laundry is set aside. Only added while 1 January is
            //    still ahead, so no cycle that already ran is re-priced; after that the rate
            //    is set in Tuning, which allows future dates only.
            var m = conn.CreateCommand();
            m.CommandText = """
                INSERT INTO ElectricityTariffs (ValidFrom, PricePerKwh, FixedPerMonth, Notes, CreatedAt)
                SELECT '2026-11-17', 0.315, 16.175, 'Yello Strom Lite, price guarantee to Nov 2027',
                       strftime('%Y-%m-%dT%H:%M:%SZ', 'now')
                WHERE EXISTS (SELECT 1 FROM ConsumptionRecords)
                  AND NOT EXISTS (SELECT 1 FROM ElectricityTariffs WHERE ValidFrom = '2026-11-17');

                INSERT INTO BillingRates (ValidFrom, PerHour, Notes, CreatedAt)
                SELECT '2027-01-01', 0.60, 'New electricity contract',
                       strftime('%Y-%m-%dT%H:%M:%SZ', 'now')
                WHERE EXISTS (SELECT 1 FROM ConsumptionRecords)
                  AND strftime('%Y-%m-%d', 'now') < '2027-01-01'
                  AND NOT EXISTS (SELECT 1 FROM BillingRates WHERE ValidFrom = '2027-01-01');

                PRAGMA user_version = 15;
            """;
            await m.ExecuteNonQueryAsync();
        }
    }
}
