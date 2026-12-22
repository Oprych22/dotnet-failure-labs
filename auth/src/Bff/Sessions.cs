using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;

namespace Lab.Bff;

/// A sign-in under way: what /login remembers until the browser comes back to /callback.
public record PendingLogin(string State, string Nonce, string Verifier, DateTimeOffset Expires);

/// A signed-in browser. The cookie holds only Id; the tokens stay here. ExpiresAt is the refresh token's expiry.
public record Session(string Id, Tokens Tokens, DateTimeOffset ExpiresAt);

public interface ISessionStore
{
    Task SaveLogin(PendingLogin p);
    /// Single use: returns the login and deletes it, so a replayed state finds nothing.
    Task<PendingLogin?> TakeLogin(string state);
    Task<string> Create(Tokens t);
    /// Null if there is no such session or it has expired.
    Task<Session?> Find(string id);
    Task Update(string id, Tokens t);
    Task Delete(string id);
}

public static class SessionIds
{
    /// An unguessable id: 32 random bytes, base64url.
    public static string New() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
}

public sealed class MemorySessionStore(TimeProvider? clock = null) : ISessionStore
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, PendingLogin> _logins = new();
    private readonly ConcurrentDictionary<string, Session> _sessions = new();

    public Task SaveLogin(PendingLogin p)
    {
        _logins[p.State] = p;
        return Task.CompletedTask;
    }

    public Task<PendingLogin?> TakeLogin(string state) =>
        Task.FromResult(_logins.TryRemove(state, out var p) && p.Expires > _clock.GetUtcNow() ? p : null);

    public Task<string> Create(Tokens t)
    {
        var id = SessionIds.New();
        _sessions[id] = new Session(id, t, t.RefreshExpires);
        return Task.FromResult(id);
    }

    public Task<Session?> Find(string id) =>
        Task.FromResult(_sessions.TryGetValue(id, out var s) && s.ExpiresAt > _clock.GetUtcNow() ? s : null);

    public Task Update(string id, Tokens t)
    {
        _sessions[id] = new Session(id, t, t.RefreshExpires);
        return Task.CompletedTask;
    }

    public Task Delete(string id)
    {
        _sessions.TryRemove(id, out _);
        return Task.CompletedTask;
    }
}

/// bff.logins and bff.sessions in the lab's Postgres, as the bff role (it can see no other schema).
public sealed class PgSessionStore(NpgsqlDataSource db) : ISessionStore
{
    public static PgSessionStore FromEnvironment() => new(NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder
    {
        Host = "postgres",
        Database = "lab",
        Username = "bff",
        Password = Environment.GetEnvironmentVariable("DB_PASSWORD"),
    }.ConnectionString));

    public async Task CreateTables()
    {
        await using var cmd = db.CreateCommand("""
            CREATE TABLE IF NOT EXISTS bff.logins (
                state    text PRIMARY KEY,
                nonce    text NOT NULL,
                verifier text NOT NULL,
                expires  timestamptz NOT NULL
            );
            CREATE TABLE IF NOT EXISTS bff.sessions (
                id              text PRIMARY KEY,
                access          text NOT NULL,
                refresh         text NOT NULL,
                id_token        text NOT NULL,
                access_expires  timestamptz NOT NULL,
                refresh_expires timestamptz NOT NULL
            )
            """);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task SaveLogin(PendingLogin p)
    {
        await using var cmd = db.CreateCommand(
            "INSERT INTO bff.logins (state, nonce, verifier, expires) VALUES ($1, $2, $3, $4)");
        cmd.Parameters.Add(new() { Value = p.State });
        cmd.Parameters.Add(new() { Value = p.Nonce });
        cmd.Parameters.Add(new() { Value = p.Verifier });
        cmd.Parameters.Add(new() { Value = p.Expires });
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<PendingLogin?> TakeLogin(string state)
    {
        // One statement finds and deletes, so two callbacks with the same state cannot both win.
        await using var cmd = db.CreateCommand(
            "DELETE FROM bff.logins WHERE state = $1 RETURNING state, nonce, verifier, expires");
        cmd.Parameters.Add(new() { Value = state });
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync())
            return null;
        var login = new PendingLogin(r.GetString(0), r.GetString(1), r.GetString(2), r.GetFieldValue<DateTimeOffset>(3));
        return login.Expires > DateTimeOffset.UtcNow ? login : null;
    }

    public async Task<string> Create(Tokens t)
    {
        var id = SessionIds.New();
        await using var cmd = db.CreateCommand(
            "INSERT INTO bff.sessions (id, access, refresh, id_token, access_expires, refresh_expires) VALUES ($1, $2, $3, $4, $5, $6)");
        Fill(cmd, id, t);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<Session?> Find(string id)
    {
        await using var cmd = db.CreateCommand(
            "SELECT access, refresh, id_token, access_expires, refresh_expires FROM bff.sessions WHERE id = $1 AND refresh_expires > now()");
        cmd.Parameters.Add(new() { Value = id });
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync())
            return null;
        var refreshExpires = r.GetFieldValue<DateTimeOffset>(4);
        return new Session(id,
            new Tokens(r.GetString(0), r.GetString(1), r.GetString(2), r.GetFieldValue<DateTimeOffset>(3), refreshExpires),
            refreshExpires);
    }

    public async Task Update(string id, Tokens t)
    {
        await using var cmd = db.CreateCommand(
            "UPDATE bff.sessions SET access = $2, refresh = $3, id_token = $4, access_expires = $5, refresh_expires = $6 WHERE id = $1");
        Fill(cmd, id, t);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task Delete(string id)
    {
        await using var cmd = db.CreateCommand("DELETE FROM bff.sessions WHERE id = $1");
        cmd.Parameters.Add(new() { Value = id });
        await cmd.ExecuteNonQueryAsync();
    }

    private static void Fill(NpgsqlCommand cmd, string id, Tokens t)
    {
        cmd.Parameters.Add(new() { Value = id });
        cmd.Parameters.Add(new() { Value = t.Access });
        cmd.Parameters.Add(new() { Value = t.Refresh });
        cmd.Parameters.Add(new() { Value = t.Id });
        cmd.Parameters.Add(new() { Value = t.AccessExpires });
        cmd.Parameters.Add(new() { Value = t.RefreshExpires });
    }
}
