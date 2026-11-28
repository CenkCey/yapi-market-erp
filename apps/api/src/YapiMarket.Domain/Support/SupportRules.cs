using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace YapiMarket.Domain.Support;

/// <summary>Closed vocabularies of the support request (ADR-057). The values are stored as varchar with CHECK constraints (migration AddSupportSchema).</summary>
public static class SupportVocabulary
{
    public const string Open = "OPEN";
    public const string InProgress = "IN_PROGRESS";
    public const string WaitingOnCustomer = "WAITING_ON_CUSTOMER";
    public const string Resolved = "RESOLVED";
    public const string Closed = "CLOSED";

    public static readonly IReadOnlyList<string> Statuses = [Open, InProgress, WaitingOnCustomer, Resolved, Closed];
    public static readonly IReadOnlyList<string> Categories = ["ERROR", "QUESTION", "REQUEST", "OTHER"];
    public static readonly IReadOnlyList<string> Priorities = ["LOW", "NORMAL", "HIGH"];
    public static readonly IReadOnlyList<string> Channels = ["web", "mobile"];

    public const string RealmCompany = "COMPANY";
    public const string RealmPlatform = "PLATFORM";

    public const string EventCreated = "CREATED";
    public const string EventStatusChanged = "STATUS_CHANGED";
    public const string EventClosed = "CLOSED";

    /// <summary>Written by the platform host (P3); listed here so the company-side contract already knows them.</summary>
    public const string EventPriorityChanged = "PRIORITY_CHANGED";

    public const string EventViewed = "VIEWED";

    public static readonly IReadOnlyList<string> EventTypes = [EventCreated, EventStatusChanged, EventClosed, EventPriorityChanged, EventViewed];
}

/// <summary>
/// Customer-side part of the support lifecycle (ADR-057): a customer reply moves WAITING_ON_CUSTOMER to IN_PROGRESS and RESOLVED to OPEN and
/// leaves OPEN and IN_PROGRESS as they are; CLOSED is terminal and accepts nothing; the requester or a Manager closes from any other state.
/// Admin transitions (OPEN -> IN_PROGRESS ...) belong to the platform host (P3) and are not defined here.
/// </summary>
public static class SupportStateMachine
{
    /// <summary>False when the request is CLOSED (409 INVALID_STATE_TRANSITION). <paramref name="next"/> may equal <paramref name="current"/>.</summary>
    public static bool TryCustomerReply(string current, out string next)
    {
        next = current switch
        {
            SupportVocabulary.WaitingOnCustomer => SupportVocabulary.InProgress,
            SupportVocabulary.Resolved => SupportVocabulary.Open,
            SupportVocabulary.Open or SupportVocabulary.InProgress => current,
            _ => string.Empty,
        };
        return next.Length > 0;
    }

    public static bool CanClose(string current) =>
        current is SupportVocabulary.Open or SupportVocabulary.InProgress or SupportVocabulary.WaitingOnCustomer or SupportVocabulary.Resolved;

    /// <summary>
    /// Vendor-side transitions (ADR-057 P3 [Ö] items, accepted 2026-11-27): OPEN to IN_PROGRESS, WAITING_ON_CUSTOMER or RESOLVED; IN_PROGRESS to
    /// WAITING_ON_CUSTOMER or RESOLVED; WAITING_ON_CUSTOMER to IN_PROGRESS or RESOLVED; RESOLVED to IN_PROGRESS. The admin never sets OPEN or CLOSED; CLOSED is terminal.
    /// </summary>
    public static bool TryAdminTransition(string current, string target) =>
        (current, target) switch
        {
            (SupportVocabulary.Open, SupportVocabulary.InProgress or SupportVocabulary.WaitingOnCustomer or SupportVocabulary.Resolved) => true,
            (SupportVocabulary.InProgress, SupportVocabulary.WaitingOnCustomer or SupportVocabulary.Resolved) => true,
            (SupportVocabulary.WaitingOnCustomer, SupportVocabulary.InProgress or SupportVocabulary.Resolved) => true,
            (SupportVocabulary.Resolved, SupportVocabulary.InProgress) => true,
            _ => false,
        };
}

/// <summary>Input rules of the support request (ADR-057): the same limits as the database CHECK constraints, plus the text hygiene the database cannot express.</summary>
public static partial class SupportRules
{
    public const int TitleMaxLength = 120;
    public const int BodyMaxLength = 4000;
    public const int AppVersionMaxLength = 32;
    public const int RouteMaxLength = 200;
    public const int TraceIdMaxLength = 64;

    /// <summary>Per user and rolling hour (decision 11).</summary>
    public const int RequestsPerHour = 10;

    public const int MessagesPerHour = 60;

    [GeneratedRegex(@"^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex SemVer();

    [GeneratedRegex(@"^[A-Za-z0-9._:-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TraceId();

    /// <summary>Route TEMPLATE: starts with '/', URL path characters only (no '?', no '#', no space): a query string or fragment could carry data.</summary>
    [GeneratedRegex(@"^/[A-Za-z0-9._~:@!$&'()*+,;=%/-]{0,199}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Route();

    /// <summary>1..120 characters (already trimmed) without control, format, line or paragraph separator characters.</summary>
    public static bool IsValidTitle(string? trimmed) =>
        !string.IsNullOrEmpty(trimmed) && trimmed.Length <= TitleMaxLength && IsClean(trimmed, allowLineBreaks: false);

    /// <summary>1..4000 characters (already trimmed); line breaks and tabs are allowed, other control and all format characters are not.</summary>
    public static bool IsValidBody(string? trimmed) =>
        !string.IsNullOrEmpty(trimmed) && trimmed.Length <= BodyMaxLength && IsClean(trimmed, allowLineBreaks: true);

    public static bool IsValidAppVersion(string? value) => value is { Length: > 0 and <= AppVersionMaxLength } && SemVer().IsMatch(value);

    public static bool IsValidRoute(string? value) =>
        value is { Length: > 0 and <= RouteMaxLength } && Route().IsMatch(value) && !value.Contains('?') && !value.Contains('#');

    public static bool IsValidTraceId(string? value) => value is not null && TraceId().IsMatch(value);

    private static bool IsClean(string text, bool allowLineBreaks)
    {
        for (var i = 0; i < text.Length;)
        {
            if (!Rune.TryGetRuneAt(text, i, out var rune))
            {
                return false; // unpaired surrogate
            }

            i += rune.Utf16SequenceLength;
            if (allowLineBreaks && rune.Value is '\n' or '\r' or '\t')
            {
                continue;
            }

            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                return false;
            }
        }

        return true;
    }
}
