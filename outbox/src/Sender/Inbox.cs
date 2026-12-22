using Npgsql;

namespace Lab.Sender;

/// The sender's own tables. The inbox holds the payments already paid: a second message for one of them is a duplicate.
/// `deliveries` is a record of every receive, for the page.
public sealed class Inbox(NpgsqlDataSource db)
{
    /// Config key `Db` (a full connection string) wins; otherwise the lab's own: host postgres, role sender, DB_PASSWORD.
    public static Inbox FromConfig(IConfiguration config) => new(NpgsqlDataSource.Create(
        config["Db"] ?? new NpgsqlConnectionStringBuilder
        {
            Host = "postgres",
            Database = "lab",
            Username = "sender",
            Password = Environment.GetEnvironmentVariable("DB_PASSWORD"),
        }.ConnectionString));

    public async Task CreateTables()
    {
        await using var cmd = db.CreateCommand("""
            -- Only when missing: in the lab the schema exists (init.sql) and the role may not CREATE in the database,
            -- which CREATE SCHEMA IF NOT EXISTS checks before it looks.
            DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_namespace WHERE nspname = 'sender') THEN CREATE SCHEMA sender; END IF; END $$;
            CREATE TABLE IF NOT EXISTS sender.inbox (
                payment_id        uuid PRIMARY KEY,
                bank_transfer_id  uuid NULL,
                done_at           timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS sender.deliveries (
                id             bigserial PRIMARY KEY,
                payment_id     uuid NULL,
                message_id     text NOT NULL,
                receive_count  int NOT NULL,
                outcome        text NOT NULL,
                at             timestamptz NOT NULL DEFAULT now()
            )
            """);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<bool> Has(Guid paymentId)
    {
        await using var cmd = db.CreateCommand("SELECT 1 FROM sender.inbox WHERE payment_id = $1");
        cmd.Parameters.AddWithValue(paymentId);
        return await cmd.ExecuteScalarAsync() is not null;
    }

    public async Task Add(Guid paymentId, Guid? bankTransferId)
    {
        await using var cmd = db.CreateCommand(
            "INSERT INTO sender.inbox (payment_id, bank_transfer_id) VALUES ($1, $2) ON CONFLICT DO NOTHING");
        cmd.Parameters.AddWithValue(paymentId);
        cmd.Parameters.AddWithValue(bankTransferId is { } t ? t : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task Record(Guid? paymentId, string messageId, int receiveCount, string outcome)
    {
        await using var cmd = db.CreateCommand(
            "INSERT INTO sender.deliveries (payment_id, message_id, receive_count, outcome) VALUES ($1, $2, $3, $4)");
        cmd.Parameters.AddWithValue(paymentId is { } p ? p : DBNull.Value);
        cmd.Parameters.AddWithValue(messageId);
        cmd.Parameters.AddWithValue(receiveCount);
        cmd.Parameters.AddWithValue(outcome);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<List<object>> Deliveries(Guid payment)
    {
        await using var cmd = db.CreateCommand(
            "SELECT receive_count, outcome, at FROM sender.deliveries WHERE payment_id = $1 ORDER BY id");
        cmd.Parameters.AddWithValue(payment);
        await using var r = await cmd.ExecuteReaderAsync();
        var rows = new List<object>();
        while (await r.ReadAsync())
            rows.Add(new { receive_count = r.GetInt32(0), outcome = r.GetString(1), at = r.GetFieldValue<DateTime>(2) });
        return rows;
    }

    public async Task Reset()
    {
        await using var cmd = db.CreateCommand("TRUNCATE sender.inbox, sender.deliveries");
        await cmd.ExecuteNonQueryAsync();
    }
}
