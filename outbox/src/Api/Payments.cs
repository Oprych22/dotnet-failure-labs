using System.Text.Json;
using Lab.Common;
using Npgsql;
using NpgsqlTypes;

namespace Lab.Api;

public record NewPayment(decimal? Amount, string? Currency, string? Payee)
{
    public static string? Check(NewPayment? body) => body is null ? "a JSON body is required" : body.Problem();

    /// Null when the body is good; otherwise what is wrong.
    public string? Problem() =>
        Amount is null or <= 0 ? "amount must be above 0"
        : Currency is null || Currency.Length != 3 || !Currency.All(char.IsLetter) ? "currency must be 3 letters"
        : string.IsNullOrWhiteSpace(Payee) ? "payee is required"
        : null;

    /// The body the hash is taken of: the parsed request written out the same way every time (key order, case of the
    /// amount's trailing zeros), not the client's raw bytes.
    public string Canonical() => JsonSerializer.Serialize(
        new { amount = Amount!.Value / 1.0000000000000000000000000000m, currency = Currency!.ToUpperInvariant(), payee = Payee });
}

public record Payment(Guid Id, string Status, decimal Amount, string Currency, string Payee);

/// The API's database: a data source, and the tables (created at start). The relay reads api.outbox and updates
/// api.payments.status as this same role.
public sealed class ApiDb(NpgsqlDataSource source)
{
    public NpgsqlDataSource Source { get; } = source;

    /// Config key `Db` (a full connection string) wins; otherwise the lab's own: host postgres, role api, DB_PASSWORD.
    public static ApiDb FromConfig(IConfiguration config) => new(NpgsqlDataSource.Create(
        config["Db"] ?? new NpgsqlConnectionStringBuilder
        {
            Host = "postgres",
            Database = "lab",
            Username = "api",
            Password = Environment.GetEnvironmentVariable("DB_PASSWORD"),
        }.ConnectionString));

    public async Task CreateTables()
    {
        await using var cmd = Source.CreateCommand("""
            -- Only when missing: in the lab the schema exists (init.sql) and the role may not CREATE in the database,
            -- which CREATE SCHEMA IF NOT EXISTS checks before it looks.
            DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_namespace WHERE nspname = 'api') THEN CREATE SCHEMA api; END IF; END $$;
            CREATE TABLE IF NOT EXISTS api.payments (
                id         uuid PRIMARY KEY,
                amount     numeric NOT NULL,
                currency   text NOT NULL,
                payee      text NOT NULL,
                status     text NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS api.outbox (
                id           bigserial PRIMARY KEY,
                payment_id   uuid NOT NULL,
                type         text NOT NULL,
                body         jsonb NOT NULL,
                traceparent  text NULL,
                created_at   timestamptz NOT NULL DEFAULT now(),
                published_at timestamptz NULL
            );
            CREATE TABLE IF NOT EXISTS api.idempotency (
                key             text PRIMARY KEY,
                claim_id        uuid NULL,
                request_hash    text NOT NULL,
                status          text NOT NULL,
                response_status int NULL,
                response_body   text NULL,
                created_at      timestamptz NOT NULL DEFAULT now()
            )
            """);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task Reset()
    {
        await using var cmd = Source.CreateCommand("TRUNCATE api.payments, api.outbox, api.idempotency");
        await cmd.ExecuteNonQueryAsync();
    }
}

public sealed class PaymentStore(ApiDb db)
{
    public static string BodyJson(Payment p) =>
        JsonSerializer.Serialize(new { id = p.Id, status = p.Status, amount = p.Amount, currency = p.Currency, payee = p.Payee },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

    /// The one transaction: the payment, its outbox row, and the key marked done with the response. All or nothing.
    /// Null when our claim is no longer the key's (the lease ran out and another request took it over): nothing is committed.
    public async Task<(Payment Payment, string Body)?> Create(NewPayment n, string key, Guid token)
    {
        var p = new Payment(Guid.NewGuid(), "accepted", n.Amount!.Value, n.Currency!.ToUpperInvariant(), n.Payee!);
        var body = BodyJson(p);
        await using var conn = await db.Source.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await Insert(conn, tx, p);

        await using (var outbox = new NpgsqlCommand("""
            INSERT INTO api.outbox (payment_id, type, body, traceparent) VALUES ($1, 'payment.accepted', $2, $3)
            """, conn, tx))
        {
            outbox.Parameters.AddWithValue(p.Id);
            outbox.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = body });
            outbox.Parameters.AddWithValue(Propagation.Current() is { } tp ? tp : DBNull.Value);
            await outbox.ExecuteNonQueryAsync();
        }

        await using (var done = new NpgsqlCommand("""
            UPDATE api.idempotency SET status = 'done', response_status = 201, response_body = $2
            WHERE key = $1 AND status = 'in_progress' AND claim_id = $3
            """, conn, tx))
        {
            done.Parameters.AddWithValue(key);
            done.Parameters.AddWithValue(body);
            done.Parameters.AddWithValue(token);
            if (await done.ExecuteNonQueryAsync() == 0)
            {
                await tx.RollbackAsync(); // the payment and the outbox row go with it
                return null;
            }
        }

        await tx.CommitAsync();
        return (p, body);
    }

    /// The naive way, for the dual-write step: save the payment and commit; no outbox row.
    public async Task CreateOnly(Payment p)
    {
        await using var conn = await db.Source.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await Insert(conn, tx, p);
        await tx.CommitAsync();
    }

    static async Task Insert(NpgsqlConnection conn, NpgsqlTransaction tx, Payment p)
    {
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO api.payments (id, amount, currency, payee, status) VALUES ($1, $2, $3, $4, $5)", conn, tx);
        cmd.Parameters.AddWithValue(p.Id);
        cmd.Parameters.AddWithValue(p.Amount);
        cmd.Parameters.AddWithValue(p.Currency);
        cmd.Parameters.AddWithValue(p.Payee);
        cmd.Parameters.AddWithValue(p.Status);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<Payment?> Get(Guid id)
    {
        await using var cmd = db.Source.CreateCommand("SELECT id, status, amount, currency, payee FROM api.payments WHERE id = $1");
        cmd.Parameters.AddWithValue(id);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? new Payment(r.GetGuid(0), r.GetString(1), r.GetDecimal(2), r.GetString(3), r.GetString(4)) : null;
    }
}
