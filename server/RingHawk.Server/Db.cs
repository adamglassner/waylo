using Microsoft.Data.Sqlite;

namespace RingHawk.Server;

/// <summary>The server's SQLite database (ringhawk.db in the data folder; shared files in blobs/). Schema changes go in <see cref="Migrations"/>.</summary>
public sealed class Db
{
    public string Path { get; }
    private readonly string _connectionString;

    public Db(ServerConfig config)
    {
        Path = System.IO.Path.Combine(config.DataFolder, "ringhawk.db");
        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path, Cache = SqliteCacheMode.Shared, DefaultTimeout = 30 }.ToString();
        Migrate();
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys = ON;";
        cmd.ExecuteNonQuery();
        return c;
    }

    private static readonly string[] Migrations =
    [
        // 1: first version
        """
        CREATE TABLE users (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            username TEXT NOT NULL UNIQUE COLLATE NOCASE,
            auth_hash BLOB NOT NULL, auth_salt BLOB NOT NULL,
            kdf_salt TEXT NOT NULL, kdf_iterations INTEGER NOT NULL,
            wrapped_key TEXT NOT NULL,
            recovery_hash BLOB NOT NULL, recovery_salt BLOB NOT NULL, recovery_wrapped_key TEXT NOT NULL,
            seq INTEGER NOT NULL DEFAULT 0,
            disabled INTEGER NOT NULL DEFAULT 0,
            created_at TEXT NOT NULL, last_seen_at TEXT
        );
        CREATE TABLE sessions (
            id TEXT PRIMARY KEY,
            token_hash BLOB NOT NULL UNIQUE,
            user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            device_name TEXT NOT NULL, platform TEXT NOT NULL, app_version TEXT NOT NULL,
            ip TEXT, created_at TEXT NOT NULL, last_seen_at TEXT NOT NULL
        );
        CREATE TABLE records (
            user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            collection TEXT NOT NULL, id TEXT NOT NULL,
            seq INTEGER NOT NULL, modified INTEGER NOT NULL, deleted INTEGER NOT NULL,
            payload TEXT,
            PRIMARY KEY (user_id, collection, id)
        );
        CREATE INDEX records_by_seq ON records(user_id, seq);
        CREATE TABLE files (
            user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            name TEXT NOT NULL, size INTEGER NOT NULL, uploaded_at TEXT NOT NULL,
            PRIMARY KEY (user_id, name)
        );
        CREATE TABLE invites (
            code TEXT PRIMARY KEY,
            username TEXT, note TEXT,
            uses_left INTEGER NOT NULL, created_at TEXT NOT NULL, expires_at TEXT,
            used_by TEXT
        );
        CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE admins (
            username TEXT PRIMARY KEY COLLATE NOCASE,
            hash BLOB NOT NULL, salt BLOB NOT NULL, iterations INTEGER NOT NULL, created_at TEXT NOT NULL
        );
        CREATE TABLE admin_sessions (
            token_hash BLOB PRIMARY KEY, username TEXT NOT NULL, expires_at TEXT NOT NULL
        );
        CREATE TABLE activity (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            at TEXT NOT NULL, kind TEXT NOT NULL, username TEXT, detail TEXT NOT NULL
        );
        """,
        // 2: RingHawk people, chats, calls, meetings and voicemail
        """
        ALTER TABLE users ADD COLUMN display_name TEXT;
        ALTER TABLE users ADD COLUMN identity_public TEXT;
        ALTER TABLE users ADD COLUMN identity_sealed TEXT;
        ALTER TABLE users ADD COLUMN status TEXT NOT NULL DEFAULT 'available';
        ALTER TABLE users ADD COLUMN status_message TEXT;
        ALTER TABLE users ADD COLUMN avatar BLOB;
        ALTER TABLE users ADD COLUMN who_can_call TEXT NOT NULL DEFAULT 'contacts';
        ALTER TABLE users ADD COLUMN read_receipts INTEGER NOT NULL DEFAULT 1;
        ALTER TABLE users ADD COLUMN discoverable INTEGER NOT NULL DEFAULT 1;

        CREATE TABLE contacts (
            user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            contact_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            state TEXT NOT NULL,             -- accepted | incoming | outgoing | blocked
            favorite INTEGER NOT NULL DEFAULT 0,
            since TEXT NOT NULL,
            PRIMARY KEY (user_id, contact_id)
        );

        CREATE TABLE conversations (
            id TEXT PRIMARY KEY,
            kind TEXT NOT NULL,              -- direct | group | meeting
            direct_key TEXT UNIQUE,          -- "lowId:highId" for direct chats, so there is only one per pair
            sealed_title TEXT,
            epoch INTEGER NOT NULL DEFAULT 1,
            last_seq INTEGER NOT NULL DEFAULT 0,
            last_at TEXT, last_sender_id INTEGER,
            created_by INTEGER, created_at TEXT NOT NULL
        );
        CREATE TABLE conversation_members (
            conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
            user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            role TEXT NOT NULL DEFAULT 'member',  -- owner | member
            joined_seq INTEGER NOT NULL DEFAULT 0,
            read_seq INTEGER NOT NULL DEFAULT 0,
            muted INTEGER NOT NULL DEFAULT 0,
            joined_at TEXT NOT NULL,
            PRIMARY KEY (conversation_id, user_id)
        );
        CREATE INDEX members_by_user ON conversation_members(user_id);
        CREATE TABLE conversation_keys (
            conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
            epoch INTEGER NOT NULL,
            user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            wrapped TEXT NOT NULL,
            PRIMARY KEY (conversation_id, epoch, user_id)
        );
        CREATE TABLE messages (
            conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
            seq INTEGER NOT NULL,
            id TEXT NOT NULL UNIQUE,
            sender_id INTEGER,
            epoch INTEGER NOT NULL,
            kind TEXT NOT NULL DEFAULT 'message',
            payload TEXT,
            sent_at TEXT NOT NULL, edited_at TEXT,
            deleted INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (conversation_id, seq)
        );
        CREATE INDEX messages_by_kind ON messages(kind, conversation_id);
        CREATE TABLE blobs (
            id TEXT PRIMARY KEY,
            conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
            uploader_id INTEGER,
            message_id TEXT,
            size INTEGER NOT NULL,
            created_at TEXT NOT NULL
        );
        CREATE TABLE voicemail_state (
            message_id TEXT NOT NULL,
            user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            heard INTEGER NOT NULL DEFAULT 0,
            hidden INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (message_id, user_id)
        );

        CREATE TABLE calls (
            id TEXT PRIMARY KEY,
            conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
            video INTEGER NOT NULL,
            started_by INTEGER,
            meeting_id TEXT,
            status TEXT NOT NULL,            -- ringing | active | ended | missed | declined | canceled
            invited INTEGER NOT NULL DEFAULT 0,
            started_at TEXT NOT NULL, answered_at TEXT, ended_at TEXT
        );
        CREATE TABLE call_log (
            call_id TEXT NOT NULL REFERENCES calls(id) ON DELETE CASCADE,
            user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            joined INTEGER NOT NULL DEFAULT 0,
            hidden INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (call_id, user_id)
        );
        CREATE INDEX call_log_by_user ON call_log(user_id);

        CREATE TABLE meetings (
            id TEXT PRIMARY KEY,
            code TEXT NOT NULL UNIQUE,
            conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
            host_id INTEGER,
            starts_at TEXT NOT NULL,
            duration_minutes INTEGER NOT NULL,
            canceled INTEGER NOT NULL DEFAULT 0,
            created_at TEXT NOT NULL
        );
        """,
    ];

    private void Migrate()
    {
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        using var c = Open();
        Exec(c, "PRAGMA journal_mode = WAL;");
        long version = (long)Scalar(c, "PRAGMA user_version;")!;
        for (int v = (int)version; v < Migrations.Length; v++)
        {
            using var tx = c.BeginTransaction();
            Exec(c, Migrations[v], tx: tx);
            Exec(c, $"PRAGMA user_version = {v + 1};", tx: tx);
            tx.Commit();
        }
    }

    public static int Exec(SqliteConnection c, string sql, object? args = null, SqliteTransaction? tx = null)
    {
        using var cmd = Command(c, sql, args, tx);
        return cmd.ExecuteNonQuery();
    }

    public static object? Scalar(SqliteConnection c, string sql, object? args = null, SqliteTransaction? tx = null)
    {
        using var cmd = Command(c, sql, args, tx);
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    public static List<T> Query<T>(SqliteConnection c, string sql, Func<SqliteDataReader, T> map, object? args = null, SqliteTransaction? tx = null)
    {
        using var cmd = Command(c, sql, args, tx);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }

    /// <summary>Parameters come from an anonymous object: new { id = 1 } binds $id.</summary>
    public static SqliteCommand Command(SqliteConnection c, string sql, object? args, SqliteTransaction? tx)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        if (args != null)
            foreach (var p in args.GetType().GetProperties())
                cmd.Parameters.AddWithValue("$" + p.Name, p.GetValue(args) ?? DBNull.Value);
        return cmd;
    }

    public static string Now() => DateTime.UtcNow.ToString("O");
    public static DateTime? Date(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : DateTime.Parse(r.GetString(i), null, System.Globalization.DateTimeStyles.RoundtripKind);

    /// <summary>A consistent copy of the database (for the admin "Download backup").</summary>
    public string BackupTo(string folder)
    {
        string file = System.IO.Path.Combine(folder, $"ringhawk-backup-{DateTime.UtcNow:yyyyMMdd-HHmmss}.db");
        using var c = Open();
        Exec(c, "VACUUM INTO $file;", new { file });
        return file;
    }
}
