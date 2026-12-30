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
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }

    private static byte[] Digest(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    public void Enroll(string id, byte[]? uid, byte[] meta, byte[] readKey)
    {
        using var db = Open();
        db.Execute("INSERT INTO enrolling (id,uid,meta,read_key) VALUES (@id,@uid,@meta,@readKey)",
            new { id, uid, meta, readKey });
    }

    private sealed record Card(byte[]? Uid, byte[] Meta, byte[] ReadKey, long Enrolling);

    public string? Authorize(string id, string encrypted, string signature)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var card = db.QuerySingleOrDefault<Card>("""
            SELECT uid,meta,read_key AS ReadKey,0 AS Enrolling FROM cards WHERE id=@id
            UNION ALL SELECT uid,meta,read_key,1 FROM enrolling WHERE id=@id
            """, new { id }, tx);
        if (card is null) return null;
        var tap = Sdm.Verify(card.Meta, card.ReadKey, encrypted, signature);
        if (tap is null || (card.Uid != null && !card.Uid.SequenceEqual(tap.Uid))) return null;

        if (card.Enrolling == 1)
        {
            if (db.Execute("""
                INSERT OR IGNORE INTO cards (id,uid,meta,read_key) VALUES (@id,@Uid,@Meta,@ReadKey)
                """, new { id, tap.Uid, card.Meta, card.ReadKey }, tx) != 1) return null;
            db.Execute("DELETE FROM enrolling WHERE id=@id", new { id }, tx);
        }

        var challenge = RandomNumberGenerator.GetHexString(64, lowercase: true);
        var expires = clock.GetUtcNow().ToUnixTimeSeconds() + 60;
        if (db.Execute("""
            UPDATE cards SET last_counter=@Counter, challenge=@hash, expires=@expires
            WHERE id=@id AND last_counter < @Counter
            """, new { id, tap.Counter, hash = Digest(challenge), expires }, tx) != 1) return null;
        tx.Commit();
        return challenge;
    }

    public string? Reserve(string challenge, string paymentHash, long sats)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var id = db.QuerySingleOrDefault<string>("""
            UPDATE cards SET challenge=NULL, expires=NULL
            WHERE challenge=@hash AND expires > @now RETURNING id
            """, new { hash = Digest(challenge), now }, tx);
        if (id is null) return "Tap again: challenge expired or used";
        var rows = db.Execute("""
            INSERT OR IGNORE INTO payments (payment_hash,card,amount_sat,created,state)
            VALUES (@paymentHash,@id,@sats,@now,'pending')
            """, new { paymentHash, id, sats, now }, tx);
        tx.Commit();
        return rows == 1 ? null : "Invoice already submitted";
    }

    public void MarkSubmitted(string hash)
    {
        using var db = Open();
        db.Execute("UPDATE payments SET state='submitted' WHERE payment_hash=@hash AND state='pending'", new { hash });
    }

    public sealed record Total(string State, long Count, long Sats);

    public async Task<IEnumerable<Total>> ReconcileAsync(Func<string, Task<bool>> isPaid)
    {
        using var db = Open();
        var pending = db.Query<string>("SELECT payment_hash FROM payments WHERE state!='paid'");
        foreach (var hash in pending)
        {
            if (await isPaid(hash))
                db.Execute("UPDATE payments SET state='paid' WHERE payment_hash=@hash", new { hash });
        }
        return db.Query<Total>("SELECT state, count(*) AS Count, sum(amount_sat) AS Sats FROM payments GROUP BY state");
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