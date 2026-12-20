using Microsoft.Data.Sqlite;

// Um arquivo e um processo por instância de teste. Os horários são Unix em segundos, UTC.
public sealed class Store
{
    private readonly string connectionString;
    private readonly object gate = new();
    public static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public Store(string path)
    {
        connectionString = new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true }.ToString();
        using var c = Open();
        using var init = Command(c, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS devices(
                id TEXT PRIMARY KEY, secret_hash TEXT UNIQUE NOT NULL, endpoint TEXT UNIQUE,
                p256dh TEXT, auth TEXT);
            CREATE TABLE IF NOT EXISTS messages(
                id TEXT PRIMARY KEY, device TEXT NOT NULL REFERENCES devices(id), idem TEXT NOT NULL,
                channel TEXT NOT NULL, title TEXT NOT NULL, body TEXT NOT NULL, delay INTEGER NOT NULL,
                due INTEGER NOT NULL, next_try INTEGER NOT NULL, state TEXT NOT NULL DEFAULT 'pending',
                attempts INTEGER NOT NULL DEFAULT 0, code INTEGER, UNIQUE(device,idem));
            CREATE INDEX IF NOT EXISTS waiting ON messages(state,next_try);
            CREATE INDEX IF NOT EXISTS history ON messages(device,due);
            """);
        init.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(connectionString);
        c.Open();
        return c;
    }
    private static SqliteCommand Command(SqliteConnection c, string sql, params object?[] values)
    {
        var q = c.CreateCommand();
        q.CommandText = sql;
        for (int i = 0; i < values.Length; i++) q.Parameters.AddWithValue($"@p{i}", values[i] ?? DBNull.Value);
        return q;
    }

    public string Register(string digest)
    {
        string id = Guid.NewGuid().ToString("N");
        using var c = Open();
        using var q = Command(c, "INSERT INTO devices(id,secret_hash) VALUES(@p0,@p1)", id, digest);
        q.ExecuteNonQuery();
        return id;
    }
    public string? FindDevice(string digest)
    {
        using var c = Open();
        using var q = Command(c, "SELECT id FROM devices WHERE secret_hash=@p0", digest);
        return q.ExecuteScalar() as string;
    }
    public bool Subscribed(string device)
    {
        using var c = Open();
        using var q = Command(c, "SELECT 1 FROM devices WHERE id=@p0 AND endpoint IS NOT NULL", device);
        return q.ExecuteScalar() != null;
    }
    public bool Subscribe(string device, BrowserSubscription s)
    {
        lock (gate)
        {
            using var c = Open();
            using var q = Command(c, "UPDATE devices SET endpoint=@p1,p256dh=@p2,auth=@p3 WHERE id=@p0",
                device, s.Endpoint, s.Keys.P256dh, s.Keys.Auth);
            try { return q.ExecuteNonQuery() == 1; }
            catch (SqliteException e) when (e.SqliteExtendedErrorCode == 2067) { return false; }
        }
    }
    public void Unsubscribe(string device, string? onlyEndpoint = null)
    {
        lock (gate)
        {
            using var c = Open();
            using var t = c.BeginTransaction();
            using var clear = Command(c, """
                UPDATE devices SET endpoint=NULL,p256dh=NULL,auth=NULL
                WHERE id=@p0 AND (@p1 IS NULL OR endpoint=@p1)
                """, device, onlyEndpoint);
            clear.Transaction = t;
            if (clear.ExecuteNonQuery() > 0)
            {
                using var cancel = Command(c, """
                    UPDATE messages SET state='cancelled'
                    WHERE device=@p0 AND channel='push' AND state='pending'
                    """, device);
                cancel.Transaction = t;
                cancel.ExecuteNonQuery();
            }
            t.Commit();
        }
    }
    public string Enqueue(SendRequest input, string key)
    {
        lock (gate)
        {
            using var c = Open();
            using var exists = Command(c, """
                SELECT id, title, body, channel, delay FROM messages WHERE device=@p0 AND idem=@p1
                """, input.DeviceId, key);
            using (var r = exists.ExecuteReader())
            {
                if (r.Read()) return r.GetString(1) == input.Title && r.GetString(2) == input.Body &&
                    r.GetString(3) == input.Channel && r.GetInt32(4) == input.DelaySeconds ? r.GetString(0) : "conflict";
            }
            using var device = Command(c, "SELECT endpoint IS NOT NULL FROM devices WHERE id=@p0", input.DeviceId);
            if (device.ExecuteScalar() is not long push) return "missing";
            if (input.Channel == "push" && push == 0) return "unsubscribed";
            var id = Guid.NewGuid().ToString("N");
            var due = Now + input.DelaySeconds;
            using var q = Command(c, """
                INSERT INTO messages(id,device,idem,channel,title,body,delay,due,next_try)
                VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p7)
                """, id, input.DeviceId, key, input.Channel, input.Title, input.Body, input.DelaySeconds, due);
            q.ExecuteNonQuery();
            return id;
        }
    }

    private static Notice Read(SqliteDataReader r) => new(r.GetString(0), r.GetString(1),
        r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetString(5), r.GetInt32(6),
        r.IsDBNull(7) ? null : r.GetInt32(7));
    public List<Notice> History(string device)
    {
        using var c = Open();
        using var q = Command(c, """
            SELECT id,channel,title,body,due,state,attempts,code FROM messages
            WHERE device=@p0 ORDER BY rowid DESC LIMIT 30
            """, device);
        using var r = q.ExecuteReader();
        var result = new List<Notice>();
        while (r.Read()) result.Add(Read(r));
        return result;
    }

    // Apenas o consumidor único chama Next. Em queda, o item volta a ser lido na inicialização.
    public Pending? Next()
    {
        using var c = Open();
        using var q = Command(c, """
            SELECT m.id,channel,title,body,due,state,attempts,code,device,endpoint,p256dh,auth
            FROM messages m JOIN devices d ON d.id=m.device
            WHERE state='pending' AND next_try<=@p0 ORDER BY next_try,m.rowid LIMIT 1
            """, Now);
        using var r = q.ExecuteReader();
        return r.Read() ? new Pending(r.GetString(8), Read(r),
            r.IsDBNull(9) ? null : new(r.GetString(9), new(r.GetString(10), r.GetString(11)))) : null;
    }

    public void Complete(Pending p, Outcome result)
    {
        lock (gate)
        {
            using var c = Open();
            using var q = Command(c, """
                UPDATE messages SET state=@p1,code=@p2,attempts=attempts+1,next_try=@p3
                WHERE id=@p0 AND state='pending'
                """, p.Notice.Id, result.State, result.Code, Now + result.RetrySeconds);
            q.ExecuteNonQuery();
            if (result.State == "expired" && p.Subscription != null)
                Unsubscribe(p.DeviceId, p.Subscription.Endpoint);
        }
    }
}
