using System.Reflection;
using Dapper;
using Npgsql;

namespace Hookline.Core.Data;

/// <summary>Runs the embedded SQL files that the database does not have yet, in the order of their names.</summary>
public sealed class Migrator(NpgsqlDataSource db)
{
    private const long LockId = 4_702_111_734;

    public async Task RunAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // The API and the workers can start at the same time. The lock lets one of them migrate.
        await connection.ExecuteAsync("select pg_advisory_xact_lock(@LockId)", new { LockId }, tx);
        await connection.ExecuteAsync(
            "create table if not exists schema_migrations (name text primary key, applied_at timestamptz not null default now())",
            transaction: tx);
        var applied = (await connection.QueryAsync<string>("select name from schema_migrations", transaction: tx)).ToHashSet();

        var assembly = Assembly.GetExecutingAssembly();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql")).Order(StringComparer.Ordinal))
        {
            if (applied.Contains(name)) continue;
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            await connection.ExecuteAsync(await reader.ReadToEndAsync(ct), transaction: tx);
            await connection.ExecuteAsync("insert into schema_migrations (name) values (@name)", new { name }, tx);
        }
        await tx.CommitAsync(ct);
    }
}
