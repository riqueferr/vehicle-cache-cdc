using Npgsql;

namespace NsTech.VehicleCache.Writers;

/// <summary>The write contract of ADR-0001 plus the position insert. Writes only to PostgreSQL (AC-07).</summary>
public sealed class PostgresWriter(NpgsqlDataSource db)
{
    public Task InsertVehicleAsync(InsertVehicle v, CancellationToken ct) => ExecuteAsync(
        db.CreateCommand("INSERT INTO vehicles (vehicle_id, state, updated_at) VALUES ($1, $2, $3)"),
        ct, v.VehicleId, v.State, v.UpdatedAt);

    /// <returns><c>false</c> when no row was written: it is missing or, under the guard, not older (the out-of-order
    /// update is refused).</returns>
    public async Task<bool> UpdateVehicleAsync(UpdateVehicle v, CancellationToken ct) => await ExecuteAsync(
        db.CreateCommand("UPDATE vehicles SET state = $2, updated_at = $3 WHERE vehicle_id = $1"
            + (v.BypassGuard ? "" : " AND updated_at < $3")),
        ct, v.VehicleId, v.State, v.UpdatedAt) > 0;

    /// <summary>Records the delete instant on the row before deleting it, in one transaction (ADR-0001).</summary>
    /// <returns><c>false</c> when there was no row to delete.</returns>
    public async Task<bool> DeleteVehicleAsync(DeleteVehicle d, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await ExecuteAsync(
            new NpgsqlCommand("UPDATE vehicles SET updated_at = $2 WHERE vehicle_id = $1 AND updated_at < $2", connection, transaction),
            ct, d.VehicleId, d.DeletedAt);
        var deleted = await ExecuteAsync(
            new NpgsqlCommand("DELETE FROM vehicles WHERE vehicle_id = $1", connection, transaction),
            ct, d.VehicleId);
        await transaction.CommitAsync(ct);
        return deleted > 0;
    }

    public Task InsertPositionAsync(PositionInsert p, CancellationToken ct) => ExecuteAsync(
        db.CreateCommand("INSERT INTO positions (vehicle_id, lat, lng, recorded_at) VALUES ($1, $2, $3, $4)"),
        ct, p.VehicleId, p.Lat, p.Lng, p.RecordedAt);

    private static async Task<int> ExecuteAsync(NpgsqlCommand command, CancellationToken ct, params object[] values)
    {
        await using (command)
        {
            foreach (var value in values)
                command.Parameters.Add(new NpgsqlParameter { Value = value });
            return await command.ExecuteNonQueryAsync(ct);
        }
    }
}
