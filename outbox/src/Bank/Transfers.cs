using Npgsql;

namespace Lab.Bank;

public record NewTransfer(Guid PaymentRef, decimal Amount, string Currency, string Payee);

public record Transfer(Guid Id, Guid PaymentRef, decimal Amount, string Currency, string Payee, bool Replayed);

/// The bank's ledger. The unique index on idempotency_key decides a race: the insert that loses reads the winner's row.
public sealed class TransferStore(NpgsqlDataSource db)
{
    /// Config key `Db` (a full connection string) wins; otherwise the lab's own: host postgres, role bank, DB_PASSWORD.
    public static TransferStore FromConfig(IConfiguration config) => new(NpgsqlDataSource.Create(
        config["Db"] ?? new NpgsqlConnectionStringBuilder
        {
            Host = "postgres",
            Database = "lab",
            Username = "bank",
            Password = Environment.GetEnvironmentVariable("DB_PASSWORD"),
        }.ConnectionString));

    public async Task CreateTable()
    {
        await using var cmd = db.CreateCommand("""
            -- Only when missing: in the lab the schema exists (init.sql) and the role may not CREATE in the database,
            -- which CREATE SCHEMA IF NOT EXISTS checks before it looks.
            DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_namespace WHERE nspname = 'bank') THEN CREATE SCHEMA bank; END IF; END $$;
            CREATE TABLE IF NOT EXISTS bank.transfers (
                id              uuid PRIMARY KEY,
                idempotency_key text UNIQUE NULL,
                payment_ref     uuid NOT NULL,
                amount          numeric NOT NULL,
                currency        text NOT NULL,
                payee           text NOT NULL,
                created_at      timestamptz NOT NULL DEFAULT now()
            )
            """);
        await cmd.ExecuteNonQueryAsync();
    }

    /// Stores the transfer and commits (one statement). With a key already seen, returns the first transfer, Replayed true.
    public async Task<Transfer> Add(NewTransfer t, string? key)
    {
        var id = Guid.NewGuid();
        await using var cmd = db.CreateCommand("""
            INSERT INTO bank.transfers (id, idempotency_key, payment_ref, amount, currency, payee)
            VALUES ($1, $2, $3, $4, $5, $6)
            ON CONFLICT (idempotency_key) DO NOTHING
            RETURNING id
            """);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(key is null ? DBNull.Value : key);
        cmd.Parameters.AddWithValue(t.PaymentRef);
        cmd.Parameters.AddWithValue(t.Amount);
        cmd.Parameters.AddWithValue(t.Currency);
        cmd.Parameters.AddWithValue(t.Payee);
        if (await cmd.ExecuteScalarAsync() is not null)
            return new Transfer(id, t.PaymentRef, t.Amount, t.Currency, t.Payee, false);

        // Lost to a row with this key (the insert waited for the winner to commit, so it is visible now).
        await using var read = db.CreateCommand(
            "SELECT id, payment_ref, amount, currency, payee FROM bank.transfers WHERE idempotency_key = $1");
        read.Parameters.AddWithValue(key!);
        await using var r = await read.ExecuteReaderAsync();
        await r.ReadAsync();
        return new Transfer(r.GetGuid(0), r.GetGuid(1), r.GetDecimal(2), r.GetString(3), r.GetString(4), true);
    }

    public async Task<List<Transfer>> ForPayment(Guid paymentRef)
    {
        await using var cmd = db.CreateCommand(
            "SELECT id, payment_ref, amount, currency, payee FROM bank.transfers WHERE payment_ref = $1 ORDER BY created_at, id");
        cmd.Parameters.AddWithValue(paymentRef);
        await using var r = await cmd.ExecuteReaderAsync();
        var rows = new List<Transfer>();
        while (await r.ReadAsync())
            rows.Add(new Transfer(r.GetGuid(0), r.GetGuid(1), r.GetDecimal(2), r.GetString(3), r.GetString(4), false));
        return rows;
    }

    public async Task Reset()
    {
        await using var cmd = db.CreateCommand("TRUNCATE bank.transfers");
        await cmd.ExecuteNonQueryAsync();
    }
}
