using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;

namespace BarkCard;

internal sealed class CardStore
{
    private readonly string connectionString;
    private readonly TimeProvider clock;
    public string DirectoryPath { get; }

    public CardStore(string directory, TimeProvider? clock = null)
    {
        DirectoryPath = directory;
        this.clock = clock ?? TimeProvider.System;
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "cards.sqlite3"), Pooling = false
        }.ToString();
        using var db = Open();
        db.Execute("""
            CREATE TABLE IF NOT EXISTS cards (
                id TEXT PRIMARY KEY, uid BLOB NOT NULL UNIQUE,
                meta BLOB NOT NULL, read_key BLOB NOT NULL,
                last_counter INTEGER NOT NULL DEFAULT -1,
                challenge BLOB UNIQUE, expires INTEGER
            );
            CREATE TABLE IF NOT EXISTS payments (
                payment_hash TEXT PRIMARY KEY, card TEXT NOT NULL,
                amount_sat INTEGER NOT NULL, created INTEGER NOT NULL, state TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS enrolling (
                id TEXT PRIMARY KEY, uid BLOB, meta BLOB NOT NULL, read_key BLOB NOT NULL
            );
            """);
        EnsureColumn(db, "cards", "name", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(db, "cards", "enabled", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumn(db, "cards", "max_tx_sat", "INTEGER");
        EnsureColumn(db, "cards", "max_day_sat", "INTEGER");
        EnsureColumn(db, "enrolling", "name", "TEXT NOT NULL DEFAULT ''");
    }

    private static void EnsureColumn(SqliteConnection db, string table, string column, string definition)
    {
        var columns = db.Query<string>($"SELECT name FROM pragma_table_info('{table}')");
        if (!columns.Contains(column, StringComparer.OrdinalIgnoreCase))
            db.Execute($"ALTER TABLE {table} ADD COLUMN {column} {definition}");
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }

    private static byte[] Digest(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    public void Enroll(string id, byte[]? uid, byte[] meta, byte[] readKey, string name = "")
    {
        using var db = Open();
        db.Execute("INSERT INTO enrolling (id,uid,meta,read_key,name) VALUES (@id,@uid,@meta,@readKey,@name)",
            new { id, uid, meta, readKey, name });
    }

    private sealed record CardRow(
        byte[]? Uid, byte[] Meta, byte[] ReadKey, long Enrolling,
        long Enabled, long? MaxTxSat, long? MaxDaySat, string Name);

    internal sealed record TapAuth(string Challenge, long MaxWithdrawableSat);

    public TapAuth? Authorize(string id, string encrypted, string signature,
        long defaultMaxTxSat = 5_000, long defaultMaxDaySat = 25_000)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var card = db.QuerySingleOrDefault<CardRow>("""
            SELECT uid,meta,read_key AS ReadKey,0 AS Enrolling,enabled,max_tx_sat AS MaxTxSat,max_day_sat AS MaxDaySat,name
            FROM cards WHERE id=@id
            UNION ALL
            SELECT uid,meta,read_key,1,1,NULL,NULL,name FROM enrolling WHERE id=@id
            """, new { id }, tx);
        if (card is null || card.Enabled == 0) return null;
        var tap = Sdm.Verify(card.Meta, card.ReadKey, encrypted, signature);
        if (tap is null || (card.Uid != null && !card.Uid.SequenceEqual(tap.Uid))) return null;

        if (card.Enrolling == 1)
        {
            if (db.Execute("""
                INSERT OR IGNORE INTO cards (id,uid,meta,read_key,name) VALUES (@id,@Uid,@Meta,@ReadKey,@Name)
                """, new { id, tap.Uid, card.Meta, card.ReadKey, card.Name }, tx) != 1) return null;
            db.Execute("DELETE FROM enrolling WHERE id=@id", new { id }, tx);
        }

        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var spentDay = SpentLast24h(db, id, now, tx);
        var maxTx = card.MaxTxSat ?? defaultMaxTxSat;
        var maxDay = card.MaxDaySat ?? defaultMaxDaySat;
        var remainingDay = Math.Max(0, maxDay - spentDay);
        var maxWithdrawable = Math.Min(maxTx, remainingDay);

        var challenge = RandomNumberGenerator.GetHexString(64, lowercase: true);
        var expires = now + 60;
        if (db.Execute("""
            UPDATE cards SET last_counter=@Counter, challenge=@hash, expires=@expires
            WHERE id=@id AND enabled=1 AND last_counter < @Counter
            """, new { id, tap.Counter, hash = Digest(challenge), expires }, tx) != 1) return null;
        tx.Commit();
        return new TapAuth(challenge, maxWithdrawable);
    }

    private sealed record ReservedCard(string Id, long? MaxTxSat, long? MaxDaySat);

    public string? Reserve(string challenge, string paymentHash, long sats,
        long minSat = 1_000, long defaultMaxTxSat = 5_000, long defaultMaxDaySat = 25_000)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var card = db.QuerySingleOrDefault<ReservedCard>("""
            UPDATE cards SET challenge=NULL, expires=NULL
            WHERE challenge=@hash AND expires > @now AND enabled=1
            RETURNING id, max_tx_sat AS MaxTxSat, max_day_sat AS MaxDaySat
            """, new { hash = Digest(challenge), now }, tx);
        if (card is null) return "Tap again: challenge expired, used, or card frozen";

        var maxTx = card.MaxTxSat ?? defaultMaxTxSat;
        var maxDay = card.MaxDaySat ?? defaultMaxDaySat;
        if (sats < minSat || sats > maxTx)
        {
            tx.Commit();
            return $"Amount must be between {minSat:N0} and {maxTx:N0} sats";
        }
        var spentDay = SpentLast24h(db, card.Id, now, tx);
        if (spentDay + sats > maxDay)
        {
            tx.Commit();
            return $"Daily card limit reached ({maxDay:N0} sats/24h)";
        }

        var rows = db.Execute("""
            INSERT OR IGNORE INTO payments (payment_hash,card,amount_sat,created,state)
            VALUES (@paymentHash,@Id,@sats,@now,'pending')
            """, new { paymentHash, card.Id, sats, now }, tx);
        tx.Commit();
        return rows == 1 ? null : "Invoice already submitted";
    }

    private static long SpentLast24h(SqliteConnection db, string cardId, long now, SqliteTransaction? tx = null) =>
        db.ExecuteScalar<long>("""
            SELECT COALESCE(SUM(amount_sat), 0) FROM payments
            WHERE card=@cardId AND created > @cutoff AND state IN ('pending','submitted','paid')
            """, new { cardId, cutoff = now - 86_400 }, tx);

    public void MarkSubmitted(string hash)
    {
        using var db = Open();
        db.Execute("UPDATE payments SET state='submitted' WHERE payment_hash=@hash AND state='pending'", new { hash });
    }

    public sealed record Total(string State, long Count, long Sats);

    public async Task<IEnumerable<Total>> ReconcileAsync(Func<string, Task<SendState>> getState)
    {
        using var db = Open();
        var active = db.Query<string>("SELECT payment_hash FROM payments WHERE state IN ('pending','submitted')").ToList();
        foreach (var hash in active)
        {
            var state = await getState(hash);
            if (state == SendState.Paid)
                db.Execute("UPDATE payments SET state='paid' WHERE payment_hash=@hash", new { hash });
            else if (state == SendState.Failed)
                db.Execute("UPDATE payments SET state='failed' WHERE payment_hash=@hash", new { hash });
        }
        return db.Query<Total>("SELECT state, count(*) AS Count, sum(amount_sat) AS Sats FROM payments GROUP BY state");
    }

    public sealed record CardSummary(
        string Id, string Name, bool Enabled, long LastCounter,
        long MaxTxSat, long MaxDaySat, long Spent24h);

    public IReadOnlyList<CardSummary> ListCards(long defaultMaxTxSat = 5_000, long defaultMaxDaySat = 25_000)
    {
        using var db = Open();
        var cutoff = clock.GetUtcNow().ToUnixTimeSeconds() - 86_400;
        var rows = db.Query<(string Id, string Name, long Enabled, long LastCounter, long? MaxTx, long? MaxDay, long Spent)>("""
            SELECT c.id, c.name, c.enabled, c.last_counter, c.max_tx_sat, c.max_day_sat,
                   COALESCE((SELECT SUM(p.amount_sat) FROM payments p
                             WHERE p.card=c.id AND p.created > @cutoff AND p.state IN ('pending','submitted','paid')), 0)
            FROM cards c ORDER BY c.id
            """, new { cutoff });
        return rows.Select(r => new CardSummary(
            r.Id, r.Name, r.Enabled != 0, r.LastCounter,
            r.MaxTx ?? defaultMaxTxSat, r.MaxDay ?? defaultMaxDaySat, r.Spent)).ToList();
    }

    public string ResolveCardId(string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
            throw new ArgumentException("Card ID prefix is required");
        using var db = Open();
        var matches = db.Query<string>("SELECT id FROM cards WHERE id LIKE @pattern",
            new { pattern = prefix + "%" }).ToList();
        return matches.Count switch
        {
            0 => throw new InvalidOperationException($"No card matching '{prefix}'"),
            1 => matches[0],
            _ => throw new InvalidOperationException($"Prefix '{prefix}' matches {matches.Count} cards; provide more characters")
        };
    }

    public string SetEnabled(string prefix, bool enabled)
    {
        var id = ResolveCardId(prefix);
        using var db = Open();
        db.Execute("""
            UPDATE cards SET enabled=@enabled,
                challenge = CASE WHEN @enabled=0 THEN NULL ELSE challenge END,
                expires   = CASE WHEN @enabled=0 THEN NULL ELSE expires END
            WHERE id=@id
            """, new { id, enabled = enabled ? 1 : 0 });
        return id;
    }

    public string SetLimits(string prefix, long maxTxSat, long maxDaySat)
    {
        if (maxTxSat <= 0 || maxDaySat < maxTxSat)
            throw new ArgumentException("Limits must be positive with daily limit >= per-tx limit");
        var id = ResolveCardId(prefix);
        using var db = Open();
        db.Execute("UPDATE cards SET max_tx_sat=@maxTxSat, max_day_sat=@maxDaySat WHERE id=@id",
            new { id, maxTxSat, maxDaySat });
        return id;
    }

    public string DemoUrl(string origin)
    {
        using var db = Open();
        db.Execute("""
            INSERT OR IGNORE INTO cards (id,uid,meta,read_key) VALUES ('demo',@uid,@meta,@readKey)
            """, new { uid = RandomNumberGenerator.GetBytes(7), meta = RandomNumberGenerator.GetBytes(16),
                readKey = RandomNumberGenerator.GetBytes(16) });
        var (uid, meta, readKey, counter) = db.QuerySingle<(byte[], byte[], byte[], int)>(
            "SELECT uid,meta,read_key,last_counter FROM cards WHERE id='demo'");
        var (encrypted, signature) = Sdm.Simulate(meta, readKey, uid, counter + 1);
        return $"{origin}/card/demo?p={encrypted}&c={signature}";
    }
}