using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using YapiMarket.Application.Stock;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>
/// Idempotency records of stock-affecting POSTs (ADR-040 D6, contract <c>postOpeningBalance</c>).
/// <para><b>Protocol.</b> <see cref="BeginAsync"/> takes a transaction-scoped exclusive application lock
/// (<c>sp_getapplock</c>, owner Transaction) named after the SHA-256 of the exact (user, operation, key) and then reads the committed
/// record. A concurrent request with the same scope therefore waits (bounded by <see cref="WaitTimeout"/>) until the first one commits or
/// rolls back, and is evaluated afterwards: first committed -> Replay (same hash) or KeyReused (other hash); first rolled back -> Proceed.
/// <see cref="CompleteAsync"/> inserts the record in the SAME transaction, so a row exists if and only if the command committed and a
/// committed row is always complete. The unique index on (UserId, Operation, IdempotencyKey, case-sensitive) is the backstop.</para>
/// <para>Design note: the original brief suggested "insert-first". The applock variant was chosen because it never leaves an incomplete
/// placeholder row, needs no session-level LOCK_TIMEOUT, and has a native bounded wait; behaviour towards callers is identical.</para>
/// <para>Recommended call order in the post handler: document row lock (<see cref="OpeningBalanceRepository.GetForUpdateAsync"/>) ->
/// Begin -> ETag/state checks -> domain post -> ledger -> repository save -> Complete -> commit. The idempotency check must come before the
/// STALE_VERSION comparison (a retry carries an outdated If-Match).</para>
/// </summary>
public sealed class IdempotencyStore : IIdempotencyStore
{
    /// <summary>Chosen bounded wait for a concurrent same-key request: 10 s (below the 30 s default command timeout; a 1000-line post takes far less).</summary>
    public static readonly TimeSpan DefaultWaitTimeout = TimeSpan.FromSeconds(10);

    private readonly YapiMarketDbContext _db;

    public IdempotencyStore(YapiMarketDbContext db, TimeSpan? waitTimeout = null)
    {
        _db = db;
        WaitTimeout = waitTimeout ?? DefaultWaitTimeout;
        if (WaitTimeout <= TimeSpan.Zero || WaitTimeout > TimeSpan.FromSeconds(60))
        {
            throw new ArgumentOutOfRangeException(nameof(waitTimeout), waitTimeout, "The wait must be > 0 and <= 60 s.");
        }
    }

    public TimeSpan WaitTimeout { get; }

    public async Task<IdempotencyBeginResult> BeginAsync(IdempotencyScope scope, string requestHash, CancellationToken cancellationToken = default)
    {
        Validate(scope, requestHash);
        RequireTransaction();

        var resource = ResourceName(scope);
        if (!await AcquireAsync(resource, cancellationToken))
        {
            return new IdempotencyBeginResult.Busy(); // nothing claimed: the caller rolls back and answers 503 SERVICE_BUSY (ADR-042 D-2)
        }

        var existing = await _db.IdempotencyRecords.AsNoTracking()
            .Where(r => r.UserId == scope.UserId && r.Operation == scope.Operation && r.Key == scope.Key)
            .Select(r => new { r.RequestHash, r.ResponseStatusCode, r.ResponseContentType, r.ResponseBody, r.ResponseETag })
            .SingleOrDefaultAsync(cancellationToken);
        if (existing is null)
        {
            return new IdempotencyBeginResult.Proceed();
        }

        return string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal)
            ? new IdempotencyBeginResult.Replay(new StoredResponse(existing.ResponseStatusCode, existing.ResponseContentType, existing.ResponseBody, existing.ResponseETag))
            : new IdempotencyBeginResult.KeyReused();
    }

    public async Task CompleteAsync(
        IdempotencyScope scope, string requestHash, StoredResponse response, DateTimeOffset createdAt, CancellationToken cancellationToken = default)
    {
        Validate(scope, requestHash);
        ArgumentNullException.ThrowIfNull(response);
        if (createdAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("Instants must be UTC (ADR-032).", nameof(createdAt));
        }

        RequireTransaction();
        var resource = ResourceName(scope);
        var mode = await _db.Database
            .SqlQuery<string>($"SELECT ISNULL(APPLOCK_MODE(N'public', {resource}, N'Transaction'), N'NoLock') AS [Value]")
            .SingleAsync(cancellationToken);
        if (!string.Equals(mode, "Exclusive", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("CompleteAsync requires BeginAsync(Proceed) for the same scope in the same transaction.");
        }

        var record = new IdempotencyRecord
        {
            UserId = scope.UserId,
            Operation = scope.Operation,
            Key = scope.Key,
            RequestHash = requestHash,
            ResponseStatusCode = response.StatusCode,
            ResponseContentType = response.ContentType,
            ResponseBody = response.Body,
            ResponseETag = response.ETag,
            CreatedAt = createdAt,
        };
        _db.IdempotencyRecords.Add(record);
        await _db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>True when the lock is held. False (= busy): timed out (-1) or chosen as deadlock victim (-3); other codes are programming errors.</summary>
    private async Task<bool> AcquireAsync(string resource, CancellationToken ct)
    {
        var connection = (SqlConnection)_db.Database.GetDbConnection();
        var transaction = (SqlTransaction)_db.Database.CurrentTransaction!.GetDbTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = (int)WaitTimeout.TotalSeconds + 20;
        command.CommandText =
            "DECLARE @r int; EXEC @r = sp_getapplock @Resource = @res, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = @timeout; SELECT @r;";
        command.Parameters.Add(new SqlParameter("@res", SqlDbType.NVarChar, 255) { Value = resource });
        command.Parameters.Add(new SqlParameter("@timeout", SqlDbType.Int) { Value = (int)WaitTimeout.TotalMilliseconds });
        var code = Convert.ToInt32(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
        if (code >= 0)
        {
            return true;
        }

        return code is -1 or -3
            ? false
            : throw new InvalidOperationException($"The idempotency lock could not be acquired (sp_getapplock returned {code}).");
    }

    private void RequireTransaction()
    {
        if (_db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("The idempotency store requires an active transaction owned by the caller (record and command commit together).");
        }
    }

    private static void Validate(IdempotencyScope scope, string requestHash)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.UserId == Guid.Empty)
        {
            throw new ArgumentException("A user id is required.", nameof(scope));
        }

        if (string.IsNullOrEmpty(scope.Operation) || scope.Operation.Length > IdempotencyRecord.OperationMaxLength || !scope.Operation.All(char.IsAsciiLetterOrDigit))
        {
            throw new ArgumentException("The operation must be 1..64 ASCII letters or digits.", nameof(scope));
        }

        if (!IdempotencyKeyRules.IsValid(scope.Key))
        {
            throw new ArgumentException("The key must be 1..128 visible ASCII characters.", nameof(scope));
        }

        if (requestHash is null || requestHash.Length != IdempotencyRecord.RequestHashLength || !requestHash.All(char.IsAsciiHexDigitLower))
        {
            throw new ArgumentException("The request hash must be 64 lower-case hex characters (RequestHash.Compute).", nameof(requestHash));
        }
    }

    /// <summary>Hashed so the case-sensitive exact scope maps to a fixed-length, collation-independent resource name (&lt;= 255 chars).</summary>
    private static string ResourceName(IdempotencyScope scope)
    {
        var text = $"{scope.UserId:N}\n{scope.Operation}\n{scope.Key}";
        return "idem:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
