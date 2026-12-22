using Lab.Api;
using Lab.Bank;
using Lab.Sender;
using Npgsql;

namespace Lab.Tests;

/// In the lab each service logs in as its own role, which owns its schema (postgres/init.sql) and may not create
/// anything else in the database. The services create their tables at start under exactly that role.
public class RoleTests
{
    [Fact]
    public async Task Each_service_creates_its_tables_as_a_role_that_only_owns_its_schema()
    {
        var db = await TestDb.NewDatabase();
        var role = "r" + Guid.NewGuid().ToString("N")[..12];
        await using (var admin = new NpgsqlConnection(db))
        {
            await admin.OpenAsync();
            // As init.sql: a login role, no CREATE on the database, owner of the three schemas made for it.
            await using var setup = new NpgsqlCommand($"""
                CREATE ROLE {role} LOGIN PASSWORD 'pw';
                REVOKE ALL ON SCHEMA public FROM PUBLIC;
                CREATE SCHEMA api AUTHORIZATION {role};
                CREATE SCHEMA sender AUTHORIZATION {role};
                CREATE SCHEMA bank AUTHORIZATION {role};
                """, admin);
            await setup.ExecuteNonQueryAsync();
        }
        var asRole = new NpgsqlConnectionStringBuilder(db) { Username = role, Password = "pw" }.ConnectionString;
        await using var source = NpgsqlDataSource.Create(asRole);

        await new ApiDb(source).CreateTables();
        await new Inbox(source).CreateTables();
        await new TransferStore(source).CreateTable();

        await using var check = source.CreateCommand(
            "SELECT count(*) FROM pg_tables WHERE schemaname IN ('api', 'sender', 'bank')");
        Assert.True((long)(await check.ExecuteScalarAsync())! >= 6);
    }
}
