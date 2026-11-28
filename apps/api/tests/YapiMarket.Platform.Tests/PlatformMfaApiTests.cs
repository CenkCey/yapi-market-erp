using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Platform.Api;
using YapiMarket.Platform.Infrastructure;

namespace YapiMarket.Platform.Tests;

/// <summary>ADR-057 P3 MFA (internal design notes section 11): enrolment, gate, two-step login, lockout, replay, recovery codes, secret hygiene. Throwaway LocalDB, never YapiMarket_Dev.</summary>
[Trait("Category", "LocalDb")]
public sealed class PlatformMfaApiTests : IClassFixture<PlatformDbFixture>, IAsyncLifetime
{
    private const string Auth = PClient.Base;
    private const string Strong = PlatformDbFixture.Strong;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly PlatformDbFixture _fx;
    private readonly CaptureLogs _logs = new();
    private readonly List<string> _secretsSeen = [];
    private PlatformFactory _factory = null!;

    public PlatformMfaApiTests(PlatformDbFixture fx) => _fx = fx;

    public ValueTask InitializeAsync()
    {
        _factory = Factory();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private PlatformFactory Factory(params (string Key, string Value)[] extra)
    {
        var settings = new Dictionary<string, string?> { ["PlatformAuth:RequireMfa"] = "true" };
        foreach (var (k, v) in extra) settings[k] = v;
        return new PlatformFactory(_fx.Db.ConnectionString, _fx.Time, logs: _logs, settings: settings);
    }

    private sealed record Enrolled(string User, byte[] Secret, string ManualKey, IReadOnlyList<string> Recovery);

    private string NowCode(byte[] secret, int skewSteps = 0) => PlatformTotp.Compute(secret, PlatformTotp.TimeStep(_fx.Time.GetUtcNow()) + skewSteps);

    private static async Task ProblemAsync(HttpResponseMessage r, HttpStatusCode status, string code)
    {
        Assert.Equal(status, r.StatusCode);
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType?.MediaType);
        var json = await PClient.JsonAsync(r);
        Assert.Equal(code, json.GetProperty("code").GetString());
        Assert.Equal("urn:yapimarket:platform-problem:" + code.ToLowerInvariant().Replace('_', '-'), json.GetProperty("type").GetString());
    }

    private static Task<HttpResponseMessage> PostAsync(PClient c, string path, object body) => c.SendAsync(HttpMethod.Post, Auth + path, body);

    /// <summary>A fresh agent, signed in, enrolled through the API. Time is advanced past the enrolment step so the next code is not a replay.</summary>
    private async Task<Enrolled> EnrollAsync(PlatformFactory? factory = null)
    {
        var name = await _fx.NewAgentAsync();
        var c = (factory ?? _factory).NewClient();
        await c.SignInAsync(name, Strong);
        var start = await PostAsync(c, "/mfa/enrollment", new { currentPassword = Strong });
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var manualKey = (await PClient.JsonAsync(start)).GetProperty("manualKey").GetString()!;
        var secret = PlatformTotp.Base32Decode(manualKey)!;
        var confirm = await PostAsync(c, "/mfa/enrollment/confirm", new { code = NowCode(secret) });
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        var codes = (await PClient.JsonAsync(confirm)).GetProperty("recoveryCodes").EnumerateArray().Select(e => e.GetString()!).ToList();
        _secretsSeen.Add(manualKey);
        _secretsSeen.AddRange(codes);
        _secretsSeen.AddRange(codes.Select(x => x.Replace("-", "", StringComparison.Ordinal)));
        _fx.Time.Advance(TimeSpan.FromSeconds(31));
        return new Enrolled(name, secret, manualKey, codes);
    }

    /// <summary>csrf + login with the right password; asserts 202.</summary>
    private async Task<(PClient Client, HttpResponseMessage Response)> ChallengeAsync(string user, PlatformFactory? factory = null)
    {
        var c = (factory ?? _factory).NewClient();
        await c.CsrfAsync();
        var r = await c.LoginAsync(user, Strong);
        Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
        return (c, r);
    }

    private static string? MfaCookieHeader(HttpResponseMessage r) =>
        r.Headers.TryGetValues("Set-Cookie", out var all) ? all.FirstOrDefault(x => x.StartsWith(PlatformConstants.MfaCookieName + "=", StringComparison.Ordinal)) : null;

    // ---------- gate and enrolment ----------

    [Fact]
    public async Task An_unenrolled_user_signs_in_but_only_reaches_the_enrolment_operations_until_MFA_is_confirmed()
    {
        var name = await _fx.NewAgentAsync();
        var c = _factory.NewClient();
        await c.SignInAsync(name, Strong);
        var other = _factory.NewClient();
        await other.SignInAsync(name, Strong);

        var me = await PClient.JsonAsync(await c.MeAsync());
        Assert.False(me.GetProperty("mfaEnabled").GetBoolean());
        await ProblemAsync(await c.SendAsync(HttpMethod.Get, "/api/platform/v1/support-requests"), HttpStatusCode.Forbidden, "MFA_ENROLLMENT_REQUIRED");
        await ProblemAsync(await c.SendAsync(HttpMethod.Get, "/api/platform/v1/nothing-here"), HttpStatusCode.Forbidden, "MFA_ENROLLMENT_REQUIRED"); // unmatched routes are gated too
        await ProblemAsync(await PostAsync(c, "/mfa/enrollment/confirm", new { code = "123456" }), HttpStatusCode.Conflict, "MFA_ENROLLMENT_NOT_STARTED");

        await ProblemAsync(await PostAsync(c, "/mfa/enrollment", new { currentPassword = "Wrong-password-1!" }), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        var start = await PostAsync(c, "/mfa/enrollment", new { currentPassword = Strong });
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        Assert.Contains("no-store", start.Headers.CacheControl?.ToString());
        var json = await PClient.JsonAsync(start);
        Assert.Equal(["algorithm", "digits", "manualKey", "otpauthUri", "period"], json.EnumerateObject().Select(p => p.Name).Order().ToArray());
        var manualKey = json.GetProperty("manualKey").GetString()!;
        var uri = json.GetProperty("otpauthUri").GetString()!;
        var user = await _fx.UserAsync(name);
        Assert.Matches("^[A-Z2-7]{32}$", manualKey); // 20 bytes, no padding
        Assert.StartsWith("otpauth://totp/YapiMarket%20Destek:" + Uri.EscapeDataString(user.DisplayName) + "?secret=" + manualKey, uri);
        Assert.Contains("&issuer=YapiMarket%20Destek&algorithm=SHA1&digits=6&period=30", uri);
        Assert.Equal(("SHA1", 6, 30), (json.GetProperty("algorithm").GetString(), json.GetProperty("digits").GetInt32(), json.GetProperty("period").GetInt32()));
        var secret = PlatformTotp.Base32Decode(manualKey)!;
        Assert.NotNull(user.PendingTotpSecretProtected);
        Assert.True(user.PendingTotpSecretProtected.AsSpan().IndexOf(secret) < 0); // protected by the ring, not stored as is
        Assert.Null(user.TotpSecretProtected);
        Assert.Null(user.MfaEnabledAt);

        await ProblemAsync(await PostAsync(c, "/mfa/enrollment/confirm", new { code = NowCode(secret, 10) }), HttpStatusCode.BadRequest, "INVALID_MFA_CODE");
        await ProblemAsync(await PostAsync(c, "/mfa/enrollment/confirm", new { code = "12" }), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        var confirm = await PostAsync(c, "/mfa/enrollment/confirm", new { code = NowCode(secret) });
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        var codes = (await PClient.JsonAsync(confirm)).GetProperty("recoveryCodes").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Equal(10, codes.Count);
        Assert.Equal(10, codes.Distinct().Count());
        Assert.All(codes, x => Assert.Matches("^[A-Z2-7]{4}(-[A-Z2-7]{4}){3}$", x));

        Assert.True((await PClient.JsonAsync(await c.MeAsync())).GetProperty("mfaEnabled").GetBoolean()); // the current session continues
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(HttpMethod.Get, "/api/platform/v1/support-requests")).StatusCode); // gate released
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.MeAsync()).StatusCode); // the other session was revoked
        await ProblemAsync(await PostAsync(c, "/mfa/enrollment", new { currentPassword = Strong }), HttpStatusCode.Conflict, "MFA_ALREADY_ENABLED");

        user = await _fx.UserAsync(name);
        Assert.NotNull(user.TotpSecretProtected);
        Assert.Null(user.PendingTotpSecretProtected);
        Assert.Null(user.PendingTotpExpiresAt);
        Assert.NotNull(user.MfaEnabledAt);
        Assert.NotNull(user.LastTotpTimeStep);
        Assert.NotNull(user.RecoveryBatchId);
        await using var db = _fx.NewContext();
        var rows = await db.RecoveryCodes.AsNoTracking().Where(r => r.PlatformUserId == user.Id).ToListAsync(Ct);
        Assert.Equal(10, rows.Count);
        Assert.All(rows, r => Assert.Equal(user.RecoveryBatchId, r.BatchId));
        Assert.Equal(codes.Select(x => Convert.ToHexString(PlatformTotp.HashRecoveryCode(x.Replace("-", "", StringComparison.Ordinal)))).Order(), rows.Select(r => Convert.ToHexString(r.CodeHash)).Order());
    }

    [Fact]
    public async Task The_password_change_comes_before_enrolment_and_a_pending_secret_expires_after_ten_minutes()
    {
        var must = await _fx.NewAgentAsync(mustChange: true);
        var c = _factory.NewClient();
        await c.SignInAsync(must, Strong);
        await ProblemAsync(await PostAsync(c, "/mfa/enrollment", new { currentPassword = Strong }), HttpStatusCode.Forbidden, "PASSWORD_CHANGE_REQUIRED");
        await ProblemAsync(await PostAsync(c, "/mfa/enrollment/confirm", new { code = "123456" }), HttpStatusCode.Forbidden, "PASSWORD_CHANGE_REQUIRED");

        var name = await _fx.NewAgentAsync();
        var d = _factory.NewClient();
        await d.SignInAsync(name, Strong);
        var secret = PlatformTotp.Base32Decode((await PClient.JsonAsync(await PostAsync(d, "/mfa/enrollment", new { currentPassword = Strong }))).GetProperty("manualKey").GetString()!)!;
        _fx.Time.Advance(TimeSpan.FromMinutes(11));
        await ProblemAsync(await PostAsync(d, "/mfa/enrollment/confirm", new { code = NowCode(secret) }), HttpStatusCode.Conflict, "MFA_ENROLLMENT_NOT_STARTED");
        Assert.Null((await _fx.UserAsync(name)).MfaEnabledAt);
    }

    [Fact]
    public async Task Two_parallel_confirms_enrol_once()
    {
        var name = await _fx.NewAgentAsync();
        var c = _factory.NewClient();
        await c.SignInAsync(name, Strong);
        var secret = PlatformTotp.Base32Decode((await PClient.JsonAsync(await PostAsync(c, "/mfa/enrollment", new { currentPassword = Strong }))).GetProperty("manualKey").GetString()!)!;
        var code = NowCode(secret);
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => PostAsync(c, "/mfa/enrollment/confirm", new { code })));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], results.Select(r => r.StatusCode).Order().ToArray());
        await using var db = _fx.NewContext();
        var id = (await _fx.UserAsync(name)).Id;
        Assert.Equal(10, await db.RecoveryCodes.CountAsync(r => r.PlatformUserId == id, Ct));
    }

    // ---------- login and verify ----------

    [Fact]
    public async Task A_correct_password_for_an_enrolled_user_is_202_without_a_session_and_the_counter_is_reset_only_by_the_MFA_success()
    {
        var e = await EnrollAsync();
        var c = _factory.NewClient();
        await c.CsrfAsync();
        await c.LoginAsync(e.User, "Wrong-password-1!");
        await c.LoginAsync(e.User, "Wrong-password-2!");
        var r = await c.LoginAsync(e.User, Strong);
        Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
        var body = await PClient.JsonAsync(r);
        Assert.Equal(["expiresInSeconds", "mfaRequired"], body.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.True(body.GetProperty("mfaRequired").GetBoolean());
        Assert.Equal(300, body.GetProperty("expiresInSeconds").GetInt32());
        var cookie = MfaCookieHeader(r)!;
        Assert.All(new[] { "httponly", "secure", "samesite=strict", "path=/", "max-age=300" }, f => Assert.Contains(f, cookie, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(r.Headers.GetValues("Set-Cookie"), x => x.StartsWith("__Host-ym_platform=", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.MeAsync()).StatusCode);
        Assert.Equal(2, (await _fx.UserAsync(e.User)).AccessFailedCount); // the 2 typos stay counted, the correct password is released, nothing is reset

        await ProblemAsync(await PostAsync(c, "/mfa/verify", new { code = NowCode(e.Secret, 7) }), HttpStatusCode.Unauthorized, "INVALID_MFA_CODE");
        Assert.Equal(3, (await _fx.UserAsync(e.User)).AccessFailedCount);

        var ok = await PostAsync(c, "/mfa/verify", new { code = NowCode(e.Secret) });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var user = await PClient.JsonAsync(ok);
        Assert.Equal(["displayName", "mfaEnabled", "mustChangePassword", "role", "userName"], user.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.True(user.GetProperty("mfaEnabled").GetBoolean());
        Assert.Contains(ok.Headers.GetValues("Set-Cookie"), x => x.StartsWith("__Host-ym_platform=", StringComparison.Ordinal));
        Assert.Contains("max-age=0", MfaCookieHeader(ok)!, StringComparison.OrdinalIgnoreCase); // challenge cookie deleted
        Assert.Equal(HttpStatusCode.OK, (await c.MeAsync()).StatusCode);
        Assert.Equal(0, (await _fx.UserAsync(e.User)).AccessFailedCount);
        Assert.Equal(HttpStatusCode.NoContent, (await c.SendAsync(HttpMethod.Post, Auth + "/logout")).StatusCode); // the new token pair works
    }

    [Fact]
    public async Task A_time_step_cannot_be_replayed_and_the_skew_window_is_plus_minus_one_step()
    {
        var e = await EnrollAsync();
        var code = NowCode(e.Secret);
        var (c1, _) = await ChallengeAsync(e.User);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(c1, "/mfa/verify", new { code })).StatusCode);
        var (c2, _) = await ChallengeAsync(e.User);
        await ProblemAsync(await PostAsync(c2, "/mfa/verify", new { code }), HttpStatusCode.Unauthorized, "INVALID_MFA_CODE"); // same step again
        await ProblemAsync(await PostAsync(c2, "/mfa/verify", new { code = NowCode(e.Secret, -1) }), HttpStatusCode.Unauthorized, "INVALID_MFA_CODE"); // an older step after a newer one was used

        _fx.Time.Advance(TimeSpan.FromSeconds(3 * 30 + 1));
        var (c3, _) = await ChallengeAsync(e.User);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(c3, "/mfa/verify", new { code = NowCode(e.Secret, -1) })).StatusCode); // skew -1

        _fx.Time.Advance(TimeSpan.FromSeconds(5 * 30));
        var (c4, _) = await ChallengeAsync(e.User);
        await ProblemAsync(await PostAsync(c4, "/mfa/verify", new { code = NowCode(e.Secret, 2) }), HttpStatusCode.Unauthorized, "INVALID_MFA_CODE");
        await ProblemAsync(await PostAsync(c4, "/mfa/verify", new { code = NowCode(e.Secret, -2) }), HttpStatusCode.Unauthorized, "INVALID_MFA_CODE");
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(c4, "/mfa/verify", new { code = NowCode(e.Secret, 1) })).StatusCode); // skew +1
    }

    [Fact]
    public async Task Two_parallel_verifies_of_the_same_code_on_two_challenges_let_exactly_one_in()
    {
        var e = await EnrollAsync();
        var (c1, _) = await ChallengeAsync(e.User);
        var (c2, _) = await ChallengeAsync(e.User);
        var code = NowCode(e.Secret);
        var results = await Task.WhenAll(PostAsync(c1, "/mfa/verify", new { code }), PostAsync(c2, "/mfa/verify", new { code }));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Unauthorized], results.Select(r => r.StatusCode).Order().ToArray());
        await ProblemAsync(results.Single(r => r.StatusCode == HttpStatusCode.Unauthorized), HttpStatusCode.Unauthorized, "INVALID_MFA_CODE");
    }

    [Fact]
    public async Task Correct_password_with_wrong_codes_locks_the_account_and_a_locked_account_answers_the_same_INVALID_MFA_CODE()
    {
        var e = await EnrollAsync();
        for (var i = 0; i < 4; i++)
        {
            var (c, _) = await ChallengeAsync(e.User);
            await ProblemAsync(await PostAsync(c, "/mfa/verify", new { code = NowCode(e.Secret, 9) }), HttpStatusCode.Unauthorized, "INVALID_MFA_CODE");
        }

        // four wrong codes are counted (a correct password adds nothing); the fifth wrong code starts the lock
        var (locked, _) = await ChallengeAsync(e.User);
        var wrong = await PostAsync(locked, "/mfa/verify", new { code = NowCode(e.Secret, 9) });
        var right = await PostAsync(locked, "/mfa/verify", new { code = NowCode(e.Secret) }); // even the correct code is refused while locked
        await ProblemAsync(wrong, HttpStatusCode.Unauthorized, "INVALID_MFA_CODE");
        await ProblemAsync(right, HttpStatusCode.Unauthorized, "INVALID_MFA_CODE");
        Assert.Equal(HttpStatusCode.Unauthorized, (await locked.MeAsync()).StatusCode);
        Assert.NotNull((await _fx.UserAsync(e.User)).LockoutEnd);
        var again = _factory.NewClient();
        await again.CsrfAsync();
        await ProblemAsync(await again.LoginAsync(e.User, Strong), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");

        _fx.Time.Advance(TimeSpan.FromMinutes(16));
        var (c2, _) = await ChallengeAsync(e.User);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(c2, "/mfa/verify", new { code = NowCode(e.Secret) })).StatusCode);
        Assert.Equal(0, (await _fx.UserAsync(e.User)).AccessFailedCount);
    }

    [Fact]
    public async Task Five_wrong_codes_spend_the_challenge_even_for_the_correct_code()
    {
        await using var factory = Factory(("PlatformAuth:MaxFailedAttempts", "50"));
        var e = await EnrollAsync(factory);
        var (c, _) = await ChallengeAsync(e.User, factory);
        for (var i = 0; i < 5; i++)
        {
            await ProblemAsync(await PostAsync(c, "/mfa/verify", new { code = NowCode(e.Secret, 9) }), HttpStatusCode.Unauthorized, "INVALID_MFA_CODE");
        }

        await ProblemAsync(await PostAsync(c, "/mfa/verify", new { code = NowCode(e.Secret) }), HttpStatusCode.Unauthorized, "MFA_CHALLENGE_INVALID");
        var (c2, _) = await ChallengeAsync(e.User, factory);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(c2, "/mfa/verify", new { code = NowCode(e.Secret) })).StatusCode);
    }

    [Fact]
    public async Task A_challenge_expires_is_single_use_dies_with_the_security_stamp_and_a_missing_or_tampered_cookie_is_refused()
    {
        var e = await EnrollAsync();

        var (expiring, _) = await ChallengeAsync(e.User);
        _fx.Time.Advance(TimeSpan.FromSeconds(301));
        var late = await PostAsync(expiring, "/mfa/verify", new { code = NowCode(e.Secret) });
        await ProblemAsync(late, HttpStatusCode.Unauthorized, "MFA_CHALLENGE_INVALID");
        Assert.Contains("max-age=0", MfaCookieHeader(late)!, StringComparison.OrdinalIgnoreCase);

        var (first, login) = await ChallengeAsync(e.User);
        var raw = MfaCookieHeader(login)!.Split(';', 2)[0]; // __Host-ym_pmfa=<value>
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(first, "/mfa/verify", new { code = NowCode(e.Secret) })).StatusCode);
        var replayer = _factory.NewClient();
        await replayer.CsrfAsync();
        await ProblemAsync(await replayer.SendAsync(HttpMethod.Post, Auth + "/mfa/verify", new { code = NowCode(e.Secret, 1) }, tweak: r => r.Headers.TryAddWithoutValidation("Cookie", raw)), HttpStatusCode.Unauthorized, "MFA_CHALLENGE_INVALID");

        _fx.Time.Advance(TimeSpan.FromSeconds(31));
        var (stamped, _) = await ChallengeAsync(e.User);
        await _fx.SqlAsync($"UPDATE platform.PlatformUsers SET SecurityStamp = 'changed' WHERE UserName = '{e.User}'");
        await ProblemAsync(await PostAsync(stamped, "/mfa/verify", new { code = NowCode(e.Secret) }), HttpStatusCode.Unauthorized, "MFA_CHALLENGE_INVALID");

        var none = _factory.NewClient();
        await none.CsrfAsync();
        await ProblemAsync(await PostAsync(none, "/mfa/verify", new { code = "123456" }), HttpStatusCode.Unauthorized, "MFA_CHALLENGE_INVALID");
        await ProblemAsync(await none.SendAsync(HttpMethod.Post, Auth + "/mfa/verify", new { code = "123456" }, tweak: r => r.Headers.TryAddWithoutValidation("Cookie", PlatformConstants.MfaCookieName + "=garbage")), HttpStatusCode.Unauthorized, "MFA_CHALLENGE_INVALID");
        var e2 = await EnrollAsync();
        var (real, login2) = await ChallengeAsync(e2.User);
        var value = MfaCookieHeader(login2)!.Split(';', 2)[0];
        var flipped = value[..^1] + (value[^1] == 'A' ? 'B' : 'A');
        var tamperer = _factory.NewClient();
        await tamperer.CsrfAsync();
        await ProblemAsync(await tamperer.SendAsync(HttpMethod.Post, Auth + "/mfa/verify", new { code = NowCode(e2.Secret) }, tweak: r => r.Headers.TryAddWithoutValidation("Cookie", flipped)), HttpStatusCode.Unauthorized, "MFA_CHALLENGE_INVALID");
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(real, "/mfa/verify", new { code = NowCode(e2.Secret) })).StatusCode); // the untouched challenge still works
    }

    // ---------- recovery codes ----------

    [Fact]
    public async Task A_recovery_code_works_once_through_the_same_challenge_and_an_old_batch_is_rejected()
    {
        var e = await EnrollAsync();
        var (c, _) = await ChallengeAsync(e.User);
        var written = e.Recovery[0].ToLowerInvariant(); // case and dashes do not matter
        var ok = await PostAsync(c, "/mfa/verify", new { recoveryCode = written });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.MeAsync()).StatusCode);
        var (c2, _) = await ChallengeAsync(e.User);
        await ProblemAsync(await PostAsync(c2, "/mfa/verify", new { recoveryCode = e.Recovery[0] }), HttpStatusCode.Unauthorized, "INVALID_MFA_CODE");
        await ProblemAsync(await PostAsync(c2, "/mfa/verify", new { recoveryCode = "AAAA-AAAA-AAAA-AAAA" }), HttpStatusCode.Unauthorized, "INVALID_MFA_CODE");

        // the trigger: a used code can never be reset or changed, not even by direct SQL
        var id = (await _fx.UserAsync(e.User)).Id;
        await Assert.ThrowsAnyAsync<Exception>(() => _fx.SqlAsync($"UPDATE platform.PlatformRecoveryCodes SET UsedAt = NULL WHERE PlatformUserId = '{id}' AND UsedAt IS NOT NULL"));
        await Assert.ThrowsAnyAsync<Exception>(() => _fx.SqlAsync($"UPDATE platform.PlatformRecoveryCodes SET UsedAt = SYSDATETIMEOFFSET() WHERE PlatformUserId = '{id}' AND UsedAt IS NOT NULL"));

        // a new batch (as a later regeneration would write) replaces the old one without any DELETE
        await _fx.SqlAsync($"UPDATE platform.PlatformUsers SET RecoveryBatchId = NEWID() WHERE Id = '{id}'");
        await ProblemAsync(await PostAsync(c2, "/mfa/verify", new { recoveryCode = e.Recovery[1] }), HttpStatusCode.Unauthorized, "INVALID_MFA_CODE");
    }

    [Fact]
    public async Task Two_parallel_verifies_of_the_same_recovery_code_let_exactly_one_in()
    {
        var e = await EnrollAsync();
        var (c1, _) = await ChallengeAsync(e.User);
        var (c2, _) = await ChallengeAsync(e.User);
        var results = await Task.WhenAll(PostAsync(c1, "/mfa/verify", new { recoveryCode = e.Recovery[3] }), PostAsync(c2, "/mfa/verify", new { recoveryCode = e.Recovery[3] }));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Unauthorized], results.Select(r => r.StatusCode).Order().ToArray());
    }

    // ---------- request rules ----------

    [Fact]
    public async Task Verify_is_csrf_protected_and_checks_media_type_and_body_before_the_challenge()
    {
        var c = _factory.NewClient();
        await c.CsrfAsync();
        await ProblemAsync(await c.SendAsync(HttpMethod.Post, Auth + "/mfa/verify", new { code = "123456" }, xsrf: false), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        await ProblemAsync(await c.SendAsync(HttpMethod.Post, Auth + "/mfa/verify", new { code = "123456" }, header: "X-XSRF-TOKEN"), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        await ProblemAsync(await c.SendAsync(HttpMethod.Post, Auth + "/mfa/verify", tweak: r => r.Content = new StringContent("{}", Encoding.UTF8, "text/plain")), HttpStatusCode.UnsupportedMediaType, "UNSUPPORTED_MEDIA_TYPE");
        foreach (var raw in new[]
                 {
                     "{}", """{"code":"123456","recoveryCode":"AAAA-AAAA-AAAA-AAAA"}""", """{"code":"12345"}""", """{"code":"abcdef"}""", """{"code":123456}""",
                     """{"recoveryCode":"short"}""", """{"code":"123456","extra":1}""", """{"code":null}""", "[]", "not json",
                 })
        {
            await ProblemAsync(await c.SendAsync(HttpMethod.Post, Auth + "/mfa/verify", raw: raw), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        }

        await ProblemAsync(await c.SendAsync(HttpMethod.Get, Auth + "/mfa/verify"), HttpStatusCode.Unauthorized, "UNAUTHENTICATED"); // wrong method: 401 first like every other route (405 only after authentication)
    }

    [Fact]
    public async Task The_MFA_operations_use_the_auth_rate_limit_policy()
    {
        await using var factory = Factory(("PlatformRateLimiting:PermitLimit", "3"));
        var c = factory.NewClient();
        await c.CsrfAsync();
        for (var i = 0; i < 3; i++)
        {
            await ProblemAsync(await PostAsync(c, "/mfa/verify", new { code = "123456" }), HttpStatusCode.Unauthorized, "MFA_CHALLENGE_INVALID");
        }

        var limited = await PostAsync(c, "/mfa/verify", new { code = "123456" });
        await ProblemAsync(limited, HttpStatusCode.TooManyRequests, "RATE_LIMITED");
        Assert.True(limited.Headers.Contains("Retry-After"));
    }

    // ---------- fix round: lockout accounting, gates, caps ----------

    [Fact]
    public async Task Typos_then_the_correct_password_and_code_do_not_lock_but_alternating_correct_password_and_wrong_codes_do()
    {
        var e = await EnrollAsync();
        var typo = _factory.NewClient();
        await typo.CsrfAsync();
        for (var i = 0; i < 4; i++) await ProblemAsync(await typo.LoginAsync(e.User, "Wrong-password-" + i), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        var (c, _) = await ChallengeAsync(e.User);
        Assert.Equal(4, (await _fx.UserAsync(e.User)).AccessFailedCount); // the correct password was released, not counted
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(c, "/mfa/verify", new { code = NowCode(e.Secret) })).StatusCode);
        var after = await _fx.UserAsync(e.User);
        Assert.Equal(0, after.AccessFailedCount);
        Assert.Null(after.LockoutEnd);

        var f = await EnrollAsync();
        for (var i = 0; i < 4; i++)
        {
            var (a, _) = await ChallengeAsync(f.User);
            await ProblemAsync(await PostAsync(a, "/mfa/verify", new { code = NowCode(f.Secret, 9) }), HttpStatusCode.Unauthorized, "INVALID_MFA_CODE");
        }

        Assert.Equal(4, (await _fx.UserAsync(f.User)).AccessFailedCount);
        var (last, _) = await ChallengeAsync(f.User);
        await ProblemAsync(await PostAsync(last, "/mfa/verify", new { code = NowCode(f.Secret, 9) }), HttpStatusCode.Unauthorized, "INVALID_MFA_CODE");
        Assert.NotNull((await _fx.UserAsync(f.User)).LockoutEnd);
    }

    [Fact]
    public async Task A_successful_own_password_change_of_an_enrolled_user_resets_the_counter()
    {
        var e = await EnrollAsync();
        var (c, _) = await ChallengeAsync(e.User);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(c, "/mfa/verify", new { code = NowCode(e.Secret) })).StatusCode);
        var typo = _factory.NewClient();
        await typo.CsrfAsync();
        for (var i = 0; i < 2; i++) await typo.LoginAsync(e.User, "Wrong-password-" + i);
        Assert.Equal(2, (await _fx.UserAsync(e.User)).AccessFailedCount);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(c, "/password", new { currentPassword = Strong, newPassword = "Another-Strong-Pw-1!" })).StatusCode);
        Assert.Equal(0, (await _fx.UserAsync(e.User)).AccessFailedCount);
    }

    [Fact]
    public async Task The_enrolment_code_is_a_used_step_at_the_first_login_and_a_wrong_recovery_code_counts()
    {
        var name = await _fx.NewAgentAsync();
        var c = _factory.NewClient();
        await c.SignInAsync(name, Strong);
        var secret = PlatformTotp.Base32Decode((await PClient.JsonAsync(await PostAsync(c, "/mfa/enrollment", new { currentPassword = Strong }))).GetProperty("manualKey").GetString()!)!;
        var codes = (await PClient.JsonAsync(await PostAsync(c, "/mfa/enrollment/confirm", new { code = NowCode(secret) }))).GetProperty("recoveryCodes").EnumerateArray().Select(x => x.GetString()!).ToList();
        var (login, _) = await ChallengeAsync(name); // no time skip: the enrolment step is already used
        await ProblemAsync(await PostAsync(login, "/mfa/verify", new { code = NowCode(secret) }), HttpStatusCode.Unauthorized, "INVALID_MFA_CODE");
        Assert.Equal(1, (await _fx.UserAsync(name)).AccessFailedCount);

        await ProblemAsync(await PostAsync(login, "/mfa/verify", new { recoveryCode = "AAAA-AAAA-AAAA-AAAA" }), HttpStatusCode.Unauthorized, "INVALID_MFA_CODE");
        Assert.Equal(2, (await _fx.UserAsync(name)).AccessFailedCount);
        await using var db = _fx.NewContext();
        var id = (await _fx.UserAsync(name)).Id;
        Assert.Equal(2, (await db.MfaChallenges.AsNoTracking().Where(x => x.PlatformUserId == id).OrderByDescending(x => x.CreatedAt).FirstAsync(Ct)).FailedAttempts);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(login, "/mfa/verify", new { recoveryCode = codes[0] })).StatusCode);
    }

    [Fact]
    public async Task Enrolment_operations_are_csrf_protected_and_a_second_start_replaces_the_pending_secret()
    {
        var name = await _fx.NewAgentAsync();
        var c = _factory.NewClient();
        await c.SignInAsync(name, Strong);
        await ProblemAsync(await c.SendAsync(HttpMethod.Post, Auth + "/mfa/enrollment", new { currentPassword = Strong }, xsrf: false), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        await ProblemAsync(await c.SendAsync(HttpMethod.Post, Auth + "/mfa/enrollment/confirm", new { code = "123456" }, xsrf: false), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        Assert.Null((await _fx.UserAsync(name)).PendingTotpSecretProtected);

        var first = PlatformTotp.Base32Decode((await PClient.JsonAsync(await PostAsync(c, "/mfa/enrollment", new { currentPassword = Strong }))).GetProperty("manualKey").GetString()!)!;
        var second = PlatformTotp.Base32Decode((await PClient.JsonAsync(await PostAsync(c, "/mfa/enrollment", new { currentPassword = Strong }))).GetProperty("manualKey").GetString()!)!;
        Assert.NotEqual(first, second);
        await ProblemAsync(await PostAsync(c, "/mfa/enrollment/confirm", new { code = NowCode(first) }), HttpStatusCode.BadRequest, "INVALID_MFA_CODE");
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(c, "/mfa/enrollment/confirm", new { code = NowCode(second) })).StatusCode);
    }

    [Fact]
    public async Task Five_wrong_enrolment_codes_discard_the_pending_secret()
    {
        var name = await _fx.NewAgentAsync();
        var c = _factory.NewClient();
        await c.SignInAsync(name, Strong);
        var secret = PlatformTotp.Base32Decode((await PClient.JsonAsync(await PostAsync(c, "/mfa/enrollment", new { currentPassword = Strong }))).GetProperty("manualKey").GetString()!)!;
        for (var i = 0; i < 5; i++) await ProblemAsync(await PostAsync(c, "/mfa/enrollment/confirm", new { code = NowCode(secret, 9) }), HttpStatusCode.BadRequest, "INVALID_MFA_CODE");
        Assert.Null((await _fx.UserAsync(name)).PendingTotpSecretProtected);
        await ProblemAsync(await PostAsync(c, "/mfa/enrollment/confirm", new { code = NowCode(secret) }), HttpStatusCode.Conflict, "MFA_ENROLLMENT_NOT_STARTED");
    }

    [Fact]
    public async Task Gate_order_is_password_change_then_MFA_enrolment_for_every_other_route()
    {
        var name = await _fx.NewAgentAsync(mustChange: true);
        var c = _factory.NewClient();
        await c.SignInAsync(name, Strong);
        await ProblemAsync(await c.SendAsync(HttpMethod.Get, "/api/platform/v1/support-requests"), HttpStatusCode.Forbidden, "PASSWORD_CHANGE_REQUIRED");
        await ProblemAsync(await c.SendAsync(HttpMethod.Get, "/api/platform/v1/nothing-here"), HttpStatusCode.Forbidden, "PASSWORD_CHANGE_REQUIRED");
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(c, "/password", new { currentPassword = Strong, newPassword = "Another-Strong-Pw-1!" })).StatusCode);
        await ProblemAsync(await c.SendAsync(HttpMethod.Get, "/api/platform/v1/support-requests"), HttpStatusCode.Forbidden, "MFA_ENROLLMENT_REQUIRED");
        await ProblemAsync(await c.SendAsync(HttpMethod.Get, "/api/platform/v1/nothing-here"), HttpStatusCode.Forbidden, "MFA_ENROLLMENT_REQUIRED");
    }

    [Fact]
    public async Task Signing_in_as_an_enrolled_user_works_while_the_cookie_of_an_unenrolled_session_is_present()
    {
        var b = await EnrollAsync();
        var a = await _fx.NewAgentAsync();
        var c = _factory.NewClient();
        await c.SignInAsync(a, Strong); // session of user A without MFA: gated
        Assert.Equal(HttpStatusCode.Accepted, (await c.LoginAsync(b.User, Strong)).StatusCode);
        var verify = await PostAsync(c, "/mfa/verify", new { code = NowCode(b.Secret) });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        Assert.Equal(b.User, (await PClient.JsonAsync(await c.MeAsync())).GetProperty("userName").GetString());
    }

    // ---------- secret hygiene ----------

    [Fact]
    public async Task The_secret_and_the_codes_never_appear_in_later_responses_problem_bodies_or_logs()
    {
        var e = await EnrollAsync();
        var bodies = new List<string>();
        var (c, login) = await ChallengeAsync(e.User);
        bodies.Add(await login.Content.ReadAsStringAsync(Ct));
        var wrongCode = NowCode(e.Secret, 9);
        var wrong = await PostAsync(c, "/mfa/verify", new { code = wrongCode });
        var wrongText = await wrong.Content.ReadAsStringAsync(Ct);
        bodies.Add(wrongText);
        Assert.DoesNotContain(wrongCode, wrongText);
        var recoverySignIn = await PostAsync(c, "/mfa/verify", new { recoveryCode = e.Recovery[5] });
        Assert.Equal(HttpStatusCode.OK, recoverySignIn.StatusCode); // a real one: signs in
        bodies.Add(await recoverySignIn.Content.ReadAsStringAsync(Ct));
        bodies.Add(await (await c.MeAsync()).Content.ReadAsStringAsync(Ct));
        bodies.Add(await (await PostAsync(c, "/mfa/enrollment", new { currentPassword = Strong })).Content.ReadAsStringAsync(Ct)); // already enabled: 409, no secret
        var user = await _fx.UserAsync(e.User);
        bodies.Add(JsonSerializer.Serialize(new { user.UserName, user.DisplayName }));

        foreach (var secret in e.Recovery.Concat(e.Recovery.Select(x => x.Replace("-", "", StringComparison.Ordinal))).Append(e.ManualKey))
        {
            Assert.All(bodies, b => Assert.DoesNotContain(secret, b, StringComparison.Ordinal));
            Assert.DoesNotContain(secret, _logs.All, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(Convert.ToBase64String(e.Secret), _logs.All, StringComparison.Ordinal);
        Assert.DoesNotContain("otpauth://", _logs.All, StringComparison.Ordinal);
        Assert.DoesNotContain(Strong, _logs.All, StringComparison.Ordinal);
        foreach (var seen in _secretsSeen) Assert.DoesNotContain(seen, _logs.All, StringComparison.Ordinal);
    }
}
