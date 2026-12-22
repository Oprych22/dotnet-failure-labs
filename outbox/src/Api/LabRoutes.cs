using Lab.Common;
using Microsoft.AspNetCore.Mvc;

namespace Lab.Api;

/// Reads for the scenario and the reset. Lab network only (no host port reaches the api).
public static class LabRoutes
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/lab/payments", async ([FromQuery] string payee, ApiDb db) =>
        {
            await using var cmd = db.Source.CreateCommand(
                "SELECT id, status, created_at FROM api.payments WHERE payee = $1 ORDER BY created_at, id");
            cmd.Parameters.AddWithValue(payee);
            await using var r = await cmd.ExecuteReaderAsync();
            var rows = new List<object>();
            while (await r.ReadAsync())
                rows.Add(new { id = r.GetGuid(0), status = r.GetString(1), created_at = r.GetFieldValue<DateTime>(2) });
            return Results.Ok(rows);
        });

        app.MapGet("/lab/outbox", async ([FromQuery] Guid payment, ApiDb db) =>
        {
            await using var cmd = db.Source.CreateCommand(
                "SELECT id, created_at, published_at FROM api.outbox WHERE payment_id = $1 ORDER BY id");
            cmd.Parameters.AddWithValue(payment);
            await using var r = await cmd.ExecuteReaderAsync();
            var rows = new List<object>();
            while (await r.ReadAsync())
                rows.Add(new
                {
                    id = r.GetInt64(0),
                    created_at = r.GetFieldValue<DateTime>(1),
                    published_at = r.IsDBNull(2) ? (DateTime?)null : r.GetFieldValue<DateTime>(2),
                });
            return Results.Ok(rows);
        });

        app.MapGet("/lab/idempotency/{key}", async (string key, ApiDb db) =>
        {
            await using var cmd = db.Source.CreateCommand("SELECT status, created_at FROM api.idempotency WHERE key = $1");
            cmd.Parameters.AddWithValue(key);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync()
                ? Results.Ok(new { status = r.GetString(0), created_at = r.GetFieldValue<DateTime>(1) })
                : Results.NotFound();
        });

        app.MapPost("/lab/reset", async (ApiDb db, Faults faults) =>
        {
            await db.Reset();
            faults.Clear();
            return Results.Ok();
        });
    }
}
