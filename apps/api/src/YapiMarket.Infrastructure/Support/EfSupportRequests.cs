using System.Data;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using YapiMarket.Application;
using YapiMarket.Application.Stock;
using YapiMarket.Application.Support;
using YapiMarket.Domain.Support;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Support;

/// <summary>
/// <see cref="ISupportRequests"/> over the <c>support</c> schema (ADR-057 P2). Scoped on the request's DbContext.
/// <para><b>Transaction shape.</b> Every write runs through <see cref="ITransactionRunner"/> (one transaction, execution strategy, lock timeout):
/// [per-user applock for create and reply, so the hourly limits cannot be overshot by parallel calls] -> the request row read WITH (UPDLOCK) ->
/// 404 / 403 / 428 / STALE_VERSION / INVALID_STATE_TRANSITION / 429 -> insert message and event -> column-limited UPDATE (the only columns the
/// runtime principal may change: Status, Priority, Version, UpdatedAt, LastTraceId), guarded by the Version that was read -> commit.</para>
/// <para><b>Privacy.</b> RequesterUserId is only ever compared in SQL (<c>IsOwn</c>); no response carries a user id, and no platform user id is selected.</para>
/// </summary>
public sealed class EfSupportRequests(YapiMarketDbContext db, ITransactionRunner runner, TimeProvider time) : ISupportRequests
{
    private const int LockTimeoutMilliseconds = 5_000;
    private static readonly TimeSpan Window = TimeSpan.FromHours(1);

    private sealed record Head(
        Guid Id, int Number, string Category, string Priority, string Title, string Status, string RequesterDisplayName, bool IsOwn,
        DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int Version)
    {
        public SupportRequestSummary ToSummary() => new(Id, Number, Category, Priority, Title, Status, RequesterDisplayName, IsOwn, CreatedAt, UpdatedAt, Tag(Version));
    }

    private static EntityTag Tag(int version) => EntityTag.FromRowVersion(BitConverter.GetBytes(version));

    private IQueryable<Head> Heads(IQueryable<SupportRequestRow> rows, Guid userId) => rows.AsNoTracking().Select(r => new Head(
        r.Id, r.Number, r.Category, r.Priority, r.Title, r.Status, r.RequesterDisplayName, r.RequesterUserId == userId, r.CreatedAt, r.UpdatedAt, r.Version));

    // ---------- reads ----------

    public async Task<SupportPage> ListAsync(SupportCaller caller, SupportListQuery query, CancellationToken cancellationToken = default)
    {
        var rows = db.SupportRequests.AsNoTracking().AsQueryable();
        if (!(query.All && caller.CanViewAll))
        {
            rows = rows.Where(r => r.RequesterUserId == caller.UserId);
        }

        if (query.Status is { } status)
        {
            rows = rows.Where(r => r.Status == status);
        }

        var total = await rows.CountAsync(cancellationToken);
        var page = await Heads(rows.OrderByDescending(r => r.UpdatedAt).ThenByDescending(r => r.Id).Skip((query.Page - 1) * query.PageSize).Take(query.PageSize), caller.UserId)
            .ToListAsync(cancellationToken);
        return new SupportPage(page.Select(h => h.ToSummary()).ToList(), total, query.Page, query.PageSize);
    }

    public Task<SupportRequestDetail?> GetAsync(SupportCaller caller, Guid supportRequestId, CancellationToken cancellationToken = default)
    {
        return ReadDetailAsync(caller.UserId, supportRequestId, cancellationToken, caller.CanViewAll);
    }

    private async Task<SupportRequestDetail?> ReadDetailAsync(Guid userId, Guid id, CancellationToken ct, bool canViewAll = true)
    {
        var head = await db.SupportRequests.AsNoTracking().Where(r => r.Id == id).Select(r => new
        {
            Head = new Head(r.Id, r.Number, r.Category, r.Priority, r.Title, r.Status, r.RequesterDisplayName, r.RequesterUserId == userId, r.CreatedAt, r.UpdatedAt, r.Version),
            r.ClientChannel,
            r.AppVersion,
            r.Route,
            r.LastTraceId,
        }).FirstOrDefaultAsync(ct);
        if (head is null || !(head.Head.IsOwn || canViewAll))
        {
            return null;
        }

        var messages = await db.SupportMessages.AsNoTracking().Where(m => m.RequestId == id).OrderBy(m => m.Id)
            .Select(m => new SupportMessageItem(m.Id, m.AuthorRealm, m.AuthorDisplayName, m.AuthorUserId == userId, m.Body, m.CreatedAt)).ToListAsync(ct);
        var events = await db.SupportEvents.AsNoTracking().Where(e => e.RequestId == id && e.EventType != SupportVocabulary.EventViewed).OrderBy(e => e.Id)
            .Select(e => new SupportEventItem(e.Id, e.EventType, e.FromStatus, e.ToStatus, e.ActorRealm, e.ActorDisplayName, e.TraceId, e.OccurredAt)).ToListAsync(ct);
        return new SupportRequestDetail(head.Head.ToSummary(), head.ClientChannel, head.AppVersion, head.Route, head.LastTraceId, messages, events);
    }

    public async Task<SupportActionPage> ListActionsAsync(int pageSize, long? beforeId, CancellationToken cancellationToken = default)
    {
        var events = db.SupportEvents.AsNoTracking().Where(e => e.EventType != SupportVocabulary.EventViewed); // vendor view logging is not shown to the company
        if (beforeId is { } before)
        {
            events = events.Where(e => e.Id < before);
        }

        var rows = await (from e in events
                          join r in db.SupportRequests.AsNoTracking() on e.RequestId equals r.Id
                          orderby e.Id descending
                          select new SupportActionItem(
                              new SupportEventItem(e.Id, e.EventType, e.FromStatus, e.ToStatus, e.ActorRealm, e.ActorDisplayName, e.TraceId, e.OccurredAt),
                              r.Id, r.Number, r.Title)).Take(pageSize + 1).ToListAsync(cancellationToken);
        return new SupportActionPage(rows.Take(pageSize).ToList(), rows.Count > pageSize);
    }

    // ---------- writes ----------

    public Task<SupportWriteResult> CreateAsync(SupportCaller caller, NewSupportRequest request, CancellationToken cancellationToken = default) =>
        RunAsync(async ct =>
        {
            if (!await LockUserAsync(caller.UserId, ct))
            {
                return Refuse(SupportWriteResult.Fail(SupportFailure.Busy));
            }

            var now = time.GetUtcNow();
            var since = now - Window;
            var recent = await db.SupportRequests.AsNoTracking().Where(r => r.RequesterUserId == caller.UserId && r.CreatedAt > since)
                .OrderBy(r => r.CreatedAt).Select(r => r.CreatedAt).ToListAsync(ct);
            if (recent.Count >= SupportRules.RequestsPerHour)
            {
                return Refuse(RateLimited(recent[recent.Count - SupportRules.RequestsPerHour], now));
            }

            var row = new SupportRequestRow
            {
                Id = Guid.NewGuid(),
                RequesterUserId = caller.UserId,
                RequesterDisplayName = caller.DisplayName,
                RequesterRoles = string.Join(',', caller.Roles),
                Category = request.Category,
                Priority = request.Priority,
                Title = request.Title,
                Status = SupportVocabulary.Open,
                Version = 1,
                CreatedAt = now,
                UpdatedAt = now,
                ClientChannel = request.ClientChannel,
                AppVersion = request.AppVersion,
                Route = request.Route,
                LastTraceId = request.LastTraceId,
            };
            db.SupportRequests.Add(row);
            db.SupportMessages.Add(NewMessage(row.Id, caller, request.Body, now));
            db.SupportEvents.Add(NewEvent(row.Id, SupportVocabulary.EventCreated, null, SupportVocabulary.Open, caller, now));
            await db.SaveChangesAsync(ct);
            return await CommitAsync(caller.UserId, row.Id, ct);
        }, cancellationToken);

    public Task<SupportWriteResult> AddMessageAsync(SupportCaller caller, Guid supportRequestId, string body, string? lastTraceId, CancellationToken cancellationToken = default) =>
        RunAsync(async ct =>
        {
            if (!await LockUserAsync(caller.UserId, ct))
            {
                return Refuse(SupportWriteResult.Fail(SupportFailure.Busy));
            }

            var row = await LockRowAsync(supportRequestId, ct);
            if (row is null || (row.RequesterUserId != caller.UserId && !caller.CanViewAll))
            {
                return Refuse(SupportWriteResult.Fail(SupportFailure.NotFound));
            }

            if (row.RequesterUserId != caller.UserId)
            {
                return Refuse(SupportWriteResult.Fail(SupportFailure.Forbidden));
            }

            if (!SupportStateMachine.TryCustomerReply(row.Status, out var next))
            {
                return Refuse(SupportWriteResult.Fail(SupportFailure.InvalidState));
            }

            var now = time.GetUtcNow();
            var since = now - Window;
            var recent = await db.SupportMessages.AsNoTracking().Where(m => m.AuthorUserId == caller.UserId && m.CreatedAt > since)
                .OrderBy(m => m.CreatedAt).Select(m => m.CreatedAt).ToListAsync(ct);
            if (recent.Count >= SupportRules.MessagesPerHour)
            {
                return Refuse(RateLimited(recent[recent.Count - SupportRules.MessagesPerHour], now));
            }

            db.SupportMessages.Add(NewMessage(row.Id, caller, body, now));
            if (next != row.Status)
            {
                db.SupportEvents.Add(NewEvent(row.Id, SupportVocabulary.EventStatusChanged, row.Status, next, caller, now));
            }

            // Every message changes the ETag: an admin who read the request before this reply must not transition it blindly.
            if (await UpdateAsync(row, next, now, lastTraceId ?? row.LastTraceId, ct) == 0)
            {
                return Refuse(SupportWriteResult.Fail(SupportFailure.Stale));
            }

            await db.SaveChangesAsync(ct);
            return await CommitAsync(caller.UserId, row.Id, ct);
        }, cancellationToken);

    public Task<SupportWriteResult> CloseAsync(SupportCaller caller, Guid supportRequestId, EntityTag? ifMatch, CancellationToken cancellationToken = default) =>
        RunAsync(async ct =>
        {
            var row = await LockRowAsync(supportRequestId, ct);
            if (row is null || (row.RequesterUserId != caller.UserId && !caller.CanViewAll))
            {
                return Refuse(SupportWriteResult.Fail(SupportFailure.NotFound));
            }

            if (ifMatch is not { } tag)
            {
                return Refuse(SupportWriteResult.Fail(SupportFailure.PreconditionRequired));
            }

            if (!tag.Matches(Tag(row.Version)))
            {
                return Refuse(SupportWriteResult.Fail(SupportFailure.Stale));
            }

            if (!SupportStateMachine.CanClose(row.Status))
            {
                return Refuse(SupportWriteResult.Fail(SupportFailure.InvalidState));
            }

            var now = time.GetUtcNow();
            db.SupportEvents.Add(NewEvent(row.Id, SupportVocabulary.EventClosed, row.Status, SupportVocabulary.Closed, caller, now));
            if (await UpdateAsync(row, SupportVocabulary.Closed, now, row.LastTraceId, ct) == 0)
            {
                return Refuse(SupportWriteResult.Fail(SupportFailure.Stale));
            }

            await db.SaveChangesAsync(ct);
            return await CommitAsync(caller.UserId, row.Id, ct);
        }, cancellationToken);

    // ---------- internals ----------

    private async Task<SupportWriteResult> RunAsync(Func<CancellationToken, Task<TransactionOutcome<SupportWriteResult>>> work, CancellationToken ct)
    {
        try
        {
            return await runner.ExecuteAsync(work, ct);
        }
        catch (ServiceBusyException)
        {
            return SupportWriteResult.Fail(SupportFailure.Busy); // lock time-out or deadlock victim on every retry; nothing was written
        }
    }

    private static TransactionOutcome<SupportWriteResult> Refuse(SupportWriteResult failure) => TransactionOutcome<SupportWriteResult>.RollbackWith(failure);

    private async Task<TransactionOutcome<SupportWriteResult>> CommitAsync(Guid userId, Guid id, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var detail = await ReadDetailAsync(userId, id, ct) ?? throw new InvalidOperationException("The support request vanished inside its own transaction.");
        return TransactionOutcome<SupportWriteResult>.CommitWith(SupportWriteResult.Ok(detail));
    }

    /// <summary>When the oldest counted row that blocks the caller leaves the rolling hour; at least one second.</summary>
    private static SupportWriteResult RateLimited(DateTimeOffset blockingCreatedAt, DateTimeOffset now) =>
        SupportWriteResult.Fail(SupportFailure.RateLimited, (int)Math.Max(1, Math.Ceiling((blockingCreatedAt + Window - now).TotalSeconds)));

    /// <summary>The request row read WITH (UPDLOCK): the transaction owns it until commit, so replies and closes of one request serialise.</summary>
    private Task<SupportRequestRow?> LockRowAsync(Guid id, CancellationToken ct) =>
        db.SupportRequests.FromSql($"SELECT * FROM [support].[SupportRequests] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {id}").AsNoTracking().FirstOrDefaultAsync(ct);

    /// <summary>Only Status, Version, UpdatedAt and LastTraceId (grants v14), matched on the Version that was read.</summary>
    private Task<int> UpdateAsync(SupportRequestRow row, string status, DateTimeOffset now, string? lastTraceId, CancellationToken ct)
    {
        var version = row.Version;
        return db.SupportRequests.Where(r => r.Id == row.Id && r.Version == version).ExecuteUpdateAsync(
            u => u.SetProperty(r => r.Status, status).SetProperty(r => r.Version, version + 1).SetProperty(r => r.UpdatedAt, now).SetProperty(r => r.LastTraceId, lastTraceId), ct);
    }

    /// <summary><c>sp_getapplock</c> per user, owned by the current transaction: the hourly limits are counted under it. False when not granted in time.</summary>
    private async Task<bool> LockUserAsync(Guid userId, CancellationToken ct)
    {
        var connection = (SqlConnection)db.Database.GetDbConnection();
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = (SqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
        cmd.CommandType = CommandType.StoredProcedure;
        cmd.CommandText = "sp_getapplock";
        cmd.Parameters.Add(new SqlParameter("@Resource", SqlDbType.NVarChar, 255) { Value = "support:" + userId.ToString("N") });
        cmd.Parameters.Add(new SqlParameter("@LockMode", SqlDbType.VarChar, 32) { Value = "Exclusive" });
        cmd.Parameters.Add(new SqlParameter("@LockOwner", SqlDbType.VarChar, 32) { Value = "Transaction" });
        cmd.Parameters.Add(new SqlParameter("@LockTimeout", SqlDbType.Int) { Value = LockTimeoutMilliseconds });
        var status = new SqlParameter("@result", SqlDbType.Int) { Direction = ParameterDirection.ReturnValue };
        cmd.Parameters.Add(status);
        await cmd.ExecuteNonQueryAsync(ct);
        return (int)status.Value >= 0;
    }

    private static SupportMessageRow NewMessage(Guid requestId, SupportCaller caller, string body, DateTimeOffset now) => new()
    {
        RequestId = requestId,
        AuthorRealm = SupportVocabulary.RealmCompany,
        AuthorUserId = caller.UserId,
        AuthorDisplayName = caller.DisplayName,
        Body = body,
        CreatedAt = now,
    };

    private static SupportEventRow NewEvent(Guid requestId, string type, string? from, string? to, SupportCaller caller, DateTimeOffset now) => new()
    {
        RequestId = requestId,
        EventType = type,
        FromStatus = from,
        ToStatus = to,
        ActorRealm = SupportVocabulary.RealmCompany,
        ActorUserId = caller.UserId,
        ActorDisplayName = caller.DisplayName,
        TraceId = Trace(),
        OccurredAt = now,
    };

    /// <summary>Same value as ProblemDetails.traceId (the Activity id), cut to the column length.</summary>
    private static string? Trace() => Activity.Current?.Id is { } id ? (id.Length > SupportRules.TraceIdMaxLength ? id[..SupportRules.TraceIdMaxLength] : id) : null;
}
