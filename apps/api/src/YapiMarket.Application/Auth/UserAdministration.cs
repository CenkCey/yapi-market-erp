using System.Buffers;
using System.Globalization;
using System.Text;

namespace YapiMarket.Application.Auth;

/// <summary>One user as the user-management API shows it (contract 0.5.21 <c>UserDetail</c>). Never carries a hash or the security stamp.</summary>
public sealed record UserDetail(
    Guid UserId,
    string UserName,
    string DisplayName,
    IReadOnlyList<string> Roles,
    bool IsActive,
    bool MustChangePassword,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DeactivatedAt,
    EntityTag ETag);

public enum UserSortField
{
    UserName,
    DisplayName,
    CreatedAt,
}

public sealed record UserSort(UserSortField Field, bool Descending)
{
    public static readonly UserSort Default = new(UserSortField.UserName, false);
}

public sealed record UserListQuery(int Page, int PageSize, UserSort Sort, bool? IsActive, string? Role, string? Q);

public sealed record UserPageResult(IReadOnlyList<UserDetail> Items, int TotalCount, int Page, int PageSize);

/// <summary>Why a user write was refused. The Api maps each to its contract status and code.</summary>
public enum UserFailure
{
    NotFound,
    PreconditionRequired,
    Stale,
    InvalidState,
    SelfLockout,
    LastManager,
    Duplicate,
    PasswordRejected,
    Invalid,
    Busy,
}

/// <summary>Outcome of a user write: the resulting user, or a failure (with the policy <see cref="Reasons"/> for <see cref="UserFailure.PasswordRejected"/>, member <see cref="Errors"/> for <see cref="UserFailure.Invalid"/>).</summary>
public sealed record UserWriteResult(
    UserDetail? User,
    UserFailure? Failure,
    IReadOnlyList<string>? Reasons = null,
    IReadOnlyDictionary<string, string[]>? Errors = null)
{
    public bool Succeeded => Failure is null;

    public static UserWriteResult Ok(UserDetail? user) => new(user, null);

    public static UserWriteResult Fail(UserFailure failure) => new(null, failure);
}

public enum ChangeOwnPasswordOutcome
{
    Changed,

    /// <summary>The current password is wrong (counted toward lockout), the account is locked, or the credentials changed meanwhile.</summary>
    CurrentPasswordWrong,

    PasswordRejected,

    /// <summary>The credentials changed between the password check and the write (a reset, deactivation or another change): 409 STALE_VERSION.</summary>
    Stale,
    Busy,
}

public sealed record ChangeOwnPasswordResult(ChangeOwnPasswordOutcome Outcome, IReadOnlyList<string>? Reasons = null);

/// <summary>
/// Port: user, role and credential administration (ADR-055 S2). Every write is ONE transaction that also appends exactly one audit row
/// (<c>IAuditLog</c>); the safety rules (self-lockout, last Manager) run under the application lock shared with the
/// <c>--create-manager</c> command. Passwords are only ever hashed by the implementation and never logged or audited.
/// <paramref name="actorUserId"/> is the authenticated caller.
/// </summary>
public interface IUserAdministration
{
    Task<UserPageResult> ListAsync(UserListQuery query, CancellationToken cancellationToken = default);

    Task<UserDetail?> GetAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<UserWriteResult> CreateAsync(string userName, string displayName, IReadOnlyList<string> roles, string initialPassword, Guid actorUserId, CancellationToken cancellationToken = default);

    Task<UserWriteResult> UpdateDisplayNameAsync(Guid userId, EntityTag? ifMatch, string displayName, Guid actorUserId, CancellationToken cancellationToken = default);

    Task<UserWriteResult> ReplaceRolesAsync(Guid userId, EntityTag? ifMatch, IReadOnlyList<string> roles, Guid actorUserId, CancellationToken cancellationToken = default);

    Task<UserWriteResult> DeactivateAsync(Guid userId, EntityTag? ifMatch, Guid actorUserId, CancellationToken cancellationToken = default);

    Task<UserWriteResult> ReactivateAsync(Guid userId, EntityTag? ifMatch, Guid actorUserId, CancellationToken cancellationToken = default);

    Task<UserWriteResult> ResetPasswordAsync(Guid userId, string newPassword, Guid actorUserId, CancellationToken cancellationToken = default);

    Task<UserWriteResult> RevokeSessionsAsync(Guid userId, Guid actorUserId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The caller changes their own password (decision 4 = A): verifies <paramref name="currentPassword"/> through the lockout-counting
    /// credential check, sets the new password, clears <c>MustChangePassword</c>, rotates the stamp, revokes every OTHER session of the
    /// user and keeps <paramref name="currentSessionId"/> (its stored stamp is moved to the new one).
    /// </summary>
    Task<ChangeOwnPasswordResult> ChangeOwnPasswordAsync(Guid userId, Guid currentSessionId, string userName, string currentPassword, string newPassword, CancellationToken cancellationToken = default);
}

/// <summary>Input rules shared by the user API and the first-Manager provisioner.</summary>
public static class UserInputRules
{
    public const int DisplayNameMaxLength = 100;

    /// <summary>
    /// A trimmed display name is valid when it is 1..100 UTF-16 characters and has no control, Unicode format (category Cf, for
    /// example U+202E, U+200E, U+200B), line or paragraph separator characters and no invalid UTF-16 (P3R-F9).
    /// </summary>
    public static bool IsValidDisplayName(string? trimmed)
    {
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > DisplayNameMaxLength)
        {
            return false;
        }

        // Rune-wise so that supplementary-plane format characters (e.g. U+E0001 language tag) are seen as well.
        var index = 0;
        while (index < trimmed.Length)
        {
            if (Rune.DecodeFromUtf16(trimmed.AsSpan(index), out var rune, out var consumed) != OperationStatus.Done)
            {
                return false;
            }

            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                return false;
            }

            index += consumed;
        }

        return true;
    }
}
