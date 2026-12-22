using Npgsql;

namespace Lab.Ledger;

public record LedgerEntry(Guid Id, Guid PaymentId, decimal Amount, string OnBehalfOf, string WrittenBy,
    string VouchedBy);

public interface ILedgerStore
{
    Task Add(LedgerEntry entry);
}

/// ledger.entries in the lab's Postgres, as the ledger role (it can see no other schema).
public sealed class PgLedgerStore(NpgsqlDataSource db) : ILedgerStore
{
    public static PgLedgerStore FromEnvironment() => new(NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder
    {
        Host = "postgres",
        Database = "lab",
        Username = "ledger",
        Password = Environment.GetEnvironmentVariable("DB_PASSWORD"),
    }.ConnectionString));

    public async Task CreateTable()
    {
        await using var cmd = db.CreateCommand("""
            CREATE TABLE IF NOT EXISTS ledger.entries (
                id           uuid PRIMARY KEY,
                payment_id   uuid NOT NULL,
                amount       numeric(12, 2) NOT NULL,
                on_behalf_of text NOT NULL,
                written_by   text NOT NULL,
                vouched_by   text NOT NULL,
                created_at   timestamptz NOT NULL DEFAULT now()
            )
            """);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task Add(LedgerEntry e)
    {
        await using var cmd = db.CreateCommand(
            "INSERT INTO ledger.entries (id, payment_id, amount, on_behalf_of, written_by, vouched_by) VALUES ($1, $2, $3, $4, $5, $6)");
        cmd.Parameters.Add(new() { Value = e.Id });
        cmd.Parameters.Add(new() { Value = e.PaymentId });
        cmd.Parameters.Add(new() { Value = e.Amount });
        cmd.Parameters.Add(new() { Value = e.OnBehalfOf });
        cmd.Parameters.Add(new() { Value = e.WrittenBy });
        cmd.Parameters.Add(new() { Value = e.VouchedBy });
        await cmd.ExecuteNonQueryAsync();
    }
}
