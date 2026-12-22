using Npgsql;

namespace Lab.Tests;

public static class TestDb
{
    /// A fresh database on the Postgres named by TEST_PG (an admin connection string). Returns its connection string.
    public static async Task<string> NewDatabase()
    {
        var admin = Environment.GetEnvironmentVariable("TEST_PG")
            ?? throw new InvalidOperationException("TEST_PG is not set: run outbox/test.sh");
        var name = "t" + Guid.NewGuid().ToString("N");
        await using (var conn = new NpgsqlConnection(admin))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE {name}", conn);
            await cmd.ExecuteNonQueryAsync();
        }
        return new NpgsqlConnectionStringBuilder(admin) { Database = name, Pooling = false }.ConnectionString;
    }
}
