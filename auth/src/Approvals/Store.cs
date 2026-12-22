using Npgsql;

namespace Lab.Approvals;

public interface IApprovalStore
{
    /// The caller's approval limit, or null if they have none.
    Task<decimal?> Limit(string sub);

    /// Marks the payment approved by this user. False if it was approved already (one approval per payment).
    Task<bool> Claim(Guid paymentId, string approvedBy);

    /// Takes the mark away again, when the ledger did not take the entry.
    Task Release(Guid paymentId);

    /// Notes the ledger entry the approval wrote.
    Task Recorded(Guid paymentId, Guid ledgerEntry);
}

/// approvals.limits and approvals.approvals in the lab's Postgres (postgres/init.sql), as the approvals role: it can
/// see no other schema.
public sealed class PgApprovalStore(NpgsqlDataSource db) : IApprovalStore
{
    public static PgApprovalStore FromEnvironment() => new(NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder
    {
        Host = "postgres",
        Database = "lab",
        Username = "approvals",
        Password = Environment.GetEnvironmentVariable("DB_PASSWORD"),
    }.ConnectionString));

    public async Task<decimal?> Limit(string sub)
    {
        if (!Guid.TryParse(sub, out var userId))
            return null;
        await using var cmd = db.CreateCommand("SELECT amount FROM approvals.limits WHERE user_id = $1");
        cmd.Parameters.Add(new() { Value = userId });
        return await cmd.ExecuteScalarAsync() is decimal amount ? amount : null;
    }

    public async Task<bool> Claim(Guid paymentId, string approvedBy)
    {
        await using var cmd = db.CreateCommand(
            "INSERT INTO approvals.approvals (payment_id, approved_by) VALUES ($1, $2) ON CONFLICT DO NOTHING");
        cmd.Parameters.Add(new() { Value = paymentId });
        cmd.Parameters.Add(new() { Value = approvedBy });
        return await cmd.ExecuteNonQueryAsync() == 1;
    }

    public async Task Release(Guid paymentId)
    {
        await using var cmd = db.CreateCommand("DELETE FROM approvals.approvals WHERE payment_id = $1");
        cmd.Parameters.Add(new() { Value = paymentId });
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task Recorded(Guid paymentId, Guid ledgerEntry)
    {
        await using var cmd = db.CreateCommand(
            "UPDATE approvals.approvals SET ledger_entry = $2 WHERE payment_id = $1");
        cmd.Parameters.Add(new() { Value = paymentId });
        cmd.Parameters.Add(new() { Value = ledgerEntry });
        await cmd.ExecuteNonQueryAsync();
    }
}
