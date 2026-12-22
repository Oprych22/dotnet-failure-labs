using Npgsql;

namespace Lab.Api;

/// What the idempotency table says about a request's key.
public abstract record Claim
{
    /// The key is ours: run the payment. The token says which claim is ours: a takeover issues a new one, so a slow
    /// first owner can no longer finish or release the key.
    public sealed record New(Guid Token) : Claim;
    /// The same request already finished: answer with what it answered.
    public sealed record Replay(int Status, string Body) : Claim;
    /// The same request is running now (or ran, and died less than the lease ago).
    public sealed record InProgress : Claim;
    /// The key was used for a different request.
    public sealed record Mismatch : Claim;
}

/// The three steps of an idempotency key: claim it (its own short transaction), finish it (inside the payment's
/// transaction, see PaymentStore.Create), release it when the payment failed.
public sealed class IdempotencyStore(ApiDb db, IConfiguration config)
{
    /// How long a key may stay `in_progress` before the next request with the same body takes it over. One place; tests
    /// can change it with config Api:LeaseSeconds.
    public int LeaseSeconds { get; } = config.GetValue("Api:LeaseSeconds", 30);

    public async Task<Claim> Claim(string key, string hash)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var token = Guid.NewGuid();
            await using (var insert = db.Source.CreateCommand("""
                INSERT INTO api.idempotency (key, request_hash, status, claim_id) VALUES ($1, $2, 'in_progress', $3)
                ON CONFLICT (key) DO NOTHING RETURNING key
                """))
            {
                insert.Parameters.AddWithValue(key);
                insert.Parameters.AddWithValue(hash);
                insert.Parameters.AddWithValue(token);
                if (await insert.ExecuteScalarAsync() is not null) return new Claim.New(token);
            }

            string? storedHash, status, body = null;
            int? responseStatus;
            await using (var read = db.Source.CreateCommand(
                "SELECT request_hash, status, response_status, response_body FROM api.idempotency WHERE key = $1"))
            {
                read.Parameters.AddWithValue(key);
                await using var r = await read.ExecuteReaderAsync();
                if (!await r.ReadAsync()) continue; // released between our insert and our read: try again
                storedHash = r.GetString(0);
                status = r.GetString(1);
                responseStatus = r.IsDBNull(2) ? null : r.GetInt32(2);
                body = r.IsDBNull(3) ? null : r.GetString(3);
            }

            if (storedHash != hash) return new Claim.Mismatch();
            if (status == "done") return new Claim.Replay(responseStatus ?? 201, body ?? "");

            // in_progress. Older than the lease: the API that claimed it died. One UPDATE decides who takes it over.
            await using var take = db.Source.CreateCommand("""
                UPDATE api.idempotency SET created_at = now(), claim_id = $3
                WHERE key = $1 AND status = 'in_progress' AND created_at < now() - make_interval(secs => $2)
                RETURNING key
                """);
            take.Parameters.AddWithValue(key);
            take.Parameters.AddWithValue((double)LeaseSeconds);
            take.Parameters.AddWithValue(token);
            return await take.ExecuteScalarAsync() is not null ? new Claim.New(token) : new Claim.InProgress();
        }
        return new Claim.InProgress();
    }

    /// The stored answer if the key is done; never claims or takes over anything.
    public async Task<Claim.Replay?> Done(string key)
    {
        await using var cmd = db.Source.CreateCommand(
            "SELECT response_status, response_body FROM api.idempotency WHERE key = $1 AND status = 'done'");
        cmd.Parameters.AddWithValue(key);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? new Claim.Replay(r.GetInt32(0), r.GetString(1)) : null;
    }

    /// The payment failed: delete the key so a retry can run. Only our own claim: a takeover's claim stays.
    public async Task Release(string key, Guid token)
    {
        await using var cmd = db.Source.CreateCommand(
            "DELETE FROM api.idempotency WHERE key = $1 AND status = 'in_progress' AND claim_id = $2");
        cmd.Parameters.AddWithValue(key);
        cmd.Parameters.AddWithValue(token);
        await cmd.ExecuteNonQueryAsync();
    }
}
