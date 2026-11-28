using System.Net;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.IntegrationTests.Support;
using static YapiMarket.IntegrationTests.UserTestKit;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// ADR-055 S2: two Managers changing each other in parallel never leave zero active Managers (the application lock shared with the
/// <c>--create-manager</c> command serialises the count and the change under RCSI). Own fixture = own throwaway database.
/// </summary>
[Trait("Category", "LocalDb")]
public class UserManagementConcurrencyTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private readonly UserTestKit _k = new(fx);

    private async Task<(Actor A, Actor B)> TwoManagersAsync()
    {
        var a = await _k.BearerAsync(AuthRoles.Manager);
        var b = await _k.BearerAsync(AuthRoles.Manager);
        await _k.IsolateManagersAsync(a.User.Id, b.User.Id);
        Assert.Equal(2, await _k.ActiveManagerCountAsync());
        return (a, b);
    }

    [Fact]
    public async Task Two_managers_deactivating_each_other_in_parallel_never_leave_zero_active_managers()
    {
        for (var round = 0; round < 10; round++)
        {
            var (a, b) = await TwoManagersAsync();
            var tagA = await ETagAsync(a, a.User.Id);
            var tagB = await ETagAsync(b, b.User.Id);

            var results = await Task.WhenAll(
                SendAsync(a, HttpMethod.Post, $"{Users}/{b.User.Id:D}/deactivate", ifMatch: tagB),
                SendAsync(b, HttpMethod.Post, $"{Users}/{a.User.Id:D}/deactivate", ifMatch: tagA));

            Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK)); // exactly one wins
            var loser = results.Single(r => r.StatusCode != HttpStatusCode.OK);
            if (loser.StatusCode == HttpStatusCode.Conflict)
            {
                await ProblemAssert.ProblemAsync(loser, HttpStatusCode.Conflict, "LAST_MANAGER");
            }
            else
            {
                Assert.Equal(HttpStatusCode.Unauthorized, loser.StatusCode); // its session was revoked before the call was authenticated
            }

            Assert.Equal(1, await _k.ActiveManagerCountAsync());
        }
    }

    [Fact]
    public async Task Two_managers_removing_each_others_Manager_role_in_parallel_never_leave_zero_active_managers()
    {
        for (var round = 0; round < 10; round++)
        {
            var (a, b) = await TwoManagersAsync();
            var tagA = await ETagAsync(a, a.User.Id);
            var tagB = await ETagAsync(b, b.User.Id);

            var results = await Task.WhenAll(
                SendAsync(a, HttpMethod.Put, $"{Users}/{b.User.Id:D}/roles", new { roles = new[] { "Shelf" } }, tagB),
                SendAsync(b, HttpMethod.Put, $"{Users}/{a.User.Id:D}/roles", new { roles = new[] { "Shelf" } }, tagA));

            Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));
            var loser = results.Single(r => r.StatusCode != HttpStatusCode.OK);
            if (loser.StatusCode == HttpStatusCode.Conflict)
            {
                await ProblemAssert.ProblemAsync(loser, HttpStatusCode.Conflict, "LAST_MANAGER");
            }
            else
            {
                Assert.Equal(HttpStatusCode.Forbidden, loser.StatusCode); // it lost the Manager role before it was authorised
            }

            Assert.Equal(1, await _k.ActiveManagerCountAsync());
        }
    }

    [Fact]
    public async Task A_deactivation_and_a_role_removal_crossing_in_parallel_never_leave_zero_active_managers()
    {
        for (var round = 0; round < 10; round++)
        {
            var (a, b) = await TwoManagersAsync();
            var tagA = await ETagAsync(a, a.User.Id);
            var tagB = await ETagAsync(b, b.User.Id);

            var results = await Task.WhenAll(
                SendAsync(a, HttpMethod.Post, $"{Users}/{b.User.Id:D}/deactivate", ifMatch: tagB),
                SendAsync(b, HttpMethod.Put, $"{Users}/{a.User.Id:D}/roles", new { roles = new[] { "Sales" } }, tagA));

            Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));
            Assert.Equal(1, await _k.ActiveManagerCountAsync());
        }
    }

    [Fact]
    public async Task The_first_manager_provisioner_and_the_user_API_share_one_lock_and_never_leave_zero_active_managers()
    {
        for (var round = 0; round < 5; round++)
        {
            var (a, b) = await TwoManagersAsync();
            var tagA = await ETagAsync(a, a.User.Id);

            Task<ManagerProvisioningResult> Provision() => Task.Run(async () =>
            {
                await using var scope = fx.Factory.Services.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<ManagerAccountProvisioner>().CreateFirstManagerAsync(
                    NewName("cli"), "Cli Manager", "Cli-Manager-Pw-2026-x", DateTimeOffset.UtcNow, Ct);
            });

            var provisioned = Provision();
            var deactivated = SendAsync(b, HttpMethod.Post, $"{Users}/{a.User.Id:D}/deactivate", ifMatch: tagA);
            await Task.WhenAll(provisioned, deactivated);

            Assert.Equal(HttpStatusCode.OK, (await deactivated).StatusCode); // b is still active, a was not the last one
            Assert.IsType<ManagerProvisioningResult.ActiveManagerExists>(await provisioned); // b (or a) is always active: nothing is created
            Assert.Equal(1, await _k.ActiveManagerCountAsync());
        }
    }
}
