using Npgsql;

namespace Lab.Payments;

public record Payment(Guid Id, decimal Amount, string Currency, string Org, string CreatedBy);

public interface IPaymentStore
{
    Task Add(Payment payment);
    Task<Payment?> Find(Guid id);
}

/// payments.payments in the lab's Postgres, as the payments role (it can see no other schema).
public sealed class PgPaymentStore(NpgsqlDataSource db) : IPaymentStore
{
    public static PgPaymentStore FromEnvironment() => new(NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder
    {
        Host = "postgres",
        Database = "lab",
        Username = "payments",
        Password = Environment.GetEnvironmentVariable("DB_PASSWORD"),
    }.ConnectionString));

    public async Task CreateTable()
    {
        await using var cmd = db.CreateCommand("""
            CREATE TABLE IF NOT EXISTS payments.payments (
                id         uuid PRIMARY KEY,
                amount     numeric(12, 2) NOT NULL,
                currency   text NOT NULL,
                org        text NOT NULL,
                created_by text NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now()
            )
            """);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task Add(Payment p)
    {
        await using var cmd = db.CreateCommand(
            "INSERT INTO payments.payments (id, amount, currency, org, created_by) VALUES ($1, $2, $3, $4, $5)");
        cmd.Parameters.Add(new() { Value = p.Id });
        cmd.Parameters.Add(new() { Value = p.Amount });
        cmd.Parameters.Add(new() { Value = p.Currency });
        cmd.Parameters.Add(new() { Value = p.Org });
        cmd.Parameters.Add(new() { Value = p.CreatedBy });
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<Payment?> Find(Guid id)
    {
        await using var cmd = db.CreateCommand(
            "SELECT id, amount, currency, org, created_by FROM payments.payments WHERE id = $1");
        cmd.Parameters.Add(new() { Value = id });
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync()
            ? new Payment(r.GetGuid(0), r.GetDecimal(1), r.GetString(2), r.GetString(3), r.GetString(4))
            : null;
    }
}
