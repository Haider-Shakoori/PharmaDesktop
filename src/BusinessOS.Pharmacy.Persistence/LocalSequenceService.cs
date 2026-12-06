using System.Data;
using System.Data.Common;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence;

public sealed class LocalSequenceService : ILocalSequenceService
{
    private readonly IDbContextFactory<PharmacyDbContext> _contextFactory;
    private readonly IClock _clock;

    public LocalSequenceService(
        IDbContextFactory<PharmacyDbContext> contextFactory,
        IClock clock)
    {
        _contextFactory = contextFactory;
        _clock = clock;
    }

    public async Task<long> NextAsync(
        string sequenceKey,
        CancellationToken cancellationToken = default)
    {
        ValidateSequenceKey(sequenceKey);
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var connection = context.Database.GetDbConnection();
        if (context.StandaloneWriteGuard is not null)
        {
            await using var tx = await InventoryWriteTransaction.BeginAsync(context, cancellationToken);
            var next = await AllocateAsync(connection, tx, sequenceKey, _clock.UtcNow, cancellationToken);
            await InventoryWriteTransaction.CommitAsync(context, tx, cancellationToken);
            return next;
        }

        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        return await AllocateAsync(connection, null, sequenceKey, _clock.UtcNow, cancellationToken);
    }

    internal static Task<long> NextInTransactionAsync(
        DbTransaction transaction, string sequenceKey, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ValidateSequenceKey(sequenceKey);
        var connection = transaction.Connection ?? throw new InvalidOperationException("The sequence requires an active transaction.");
        return AllocateAsync(connection, transaction, sequenceKey, now, cancellationToken);
    }

    private static async Task<long> AllocateAsync(
        DbConnection connection, DbTransaction? transaction, string sequenceKey, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO local_sequences ("Key", "CurrentValue", "UpdatedAt")
            VALUES ($key, 1, $updatedAt)
            ON CONFLICT("Key") DO UPDATE SET
                "CurrentValue" = "CurrentValue" + 1,
                "UpdatedAt" = excluded."UpdatedAt"
            RETURNING "CurrentValue";
            """;

        var keyParameter = command.CreateParameter();
        keyParameter.ParameterName = "$key";
        keyParameter.Value = sequenceKey;
        command.Parameters.Add(keyParameter);

        var updatedAtParameter = command.CreateParameter();
        updatedAtParameter.ParameterName = "$updatedAt";
        updatedAtParameter.Value = now.ToString("O");
        command.Parameters.Add(updatedAtParameter);

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void ValidateSequenceKey(string sequenceKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sequenceKey);
        if (sequenceKey.Length > 120)
            throw new ArgumentOutOfRangeException(nameof(sequenceKey));
    }
}
