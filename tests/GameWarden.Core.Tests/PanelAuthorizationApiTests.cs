using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GameWarden.Core.Access;
using GameWarden.Core.Data;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GameWarden.Core.Tests;

/// <summary>
/// Phase 0b: an Operator sees only their server and cannot change settings or system state; a Player sees both
/// servers but can only look. The role checks are real HTTP calls, not just the service (ADR-0036).
/// </summary>
[Trait("Category", "Api")]
[Collection(CoreApiFactory.Collection)]
public sealed class PanelAuthorizationApiTests
{
    private const string Password = "correct horse battery";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_operator_sees_only_their_server_and_cannot_change_settings_or_system_state()
    {
        using var factory = new CoreApiFactory();
        var (owner, ownerCsrf) = await CreateOwnerAsync(factory);
        await CreateInstanceAsync(owner, ownerCsrf, "shared-1");
        await CreateInstanceAsync(owner, ownerCsrf, "other-1");
        var (friend, csrf) = await CreateFriendAsync(factory, "friend", PanelRoles.Operator, PanelScopes.Instance, "shared-1");

        var list = await friend.GetFromJsonAsync<JsonElement>("/api/v1/instances", Ct);
        var ids = list.EnumerateArray().Select(item => item.GetProperty("id").GetString()).ToArray();
        var sharedRead = await friend.GetAsync("/api/v1/instances/shared-1", Ct);
        var otherRead = await friend.GetAsync("/api/v1/instances/other-1", Ct);
        var sharedConsole = await friend.GetAsync("/api/v1/instances/shared-1/console", Ct);
        var settingsRead = await friend.GetAsync("/api/v1/instances/shared-1/settings", Ct);
        var settingsWrite = await friend.SendAsync(WithCsrf(HttpMethod.Put, "/api/v1/instances/shared-1/settings", csrf, new { settings = new { } }), Ct);
        var forceStart = await friend.SendAsync(WithCsrf(HttpMethod.Post, "/api/v1/instances/shared-1/start?force=true", csrf), Ct);
        var install = await friend.SendAsync(WithCsrf(HttpMethod.Post, "/api/v1/instances/shared-1/install", csrf), Ct);
        var create = await friend.SendAsync(WithCsrf(HttpMethod.Post, "/api/v1/instances", csrf, new { id = "new-1", adapterId = "fakegame" }), Ct);
        var delete = await friend.SendAsync(WithCsrf(HttpMethod.Delete, "/api/v1/instances/shared-1?mode=purge&confirm=shared-1", csrf), Ct);
        var system = await friend.GetAsync("/api/v1/system", Ct);
        var activity = await friend.GetAsync("/api/v1/activity", Ct);
        var jobs = await friend.GetAsync("/api/v1/jobs", Ct);

        Assert.Equal(["shared-1"], ids);
        Assert.Equal(HttpStatusCode.OK, sharedRead.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, otherRead.StatusCode);
        Assert.Equal(HttpStatusCode.OK, sharedConsole.StatusCode);
        Assert.Equal(HttpStatusCode.OK, settingsRead.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, settingsWrite.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, forceStart.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, install.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, system.StatusCode);
        Assert.Equal(HttpStatusCode.OK, activity.StatusCode);
        Assert.Equal(HttpStatusCode.OK, jobs.StatusCode);
    }

    [Fact]
    public async Task A_player_sees_the_servers_but_cannot_control_or_read_operator_pages()
    {
        using var factory = new CoreApiFactory();
        var (owner, ownerCsrf) = await CreateOwnerAsync(factory);
        await CreateInstanceAsync(owner, ownerCsrf, "shared-1");
        await CreateInstanceAsync(owner, ownerCsrf, "other-1");
        var (player, csrf) = await CreateFriendAsync(factory, "player", PanelRoles.Player, PanelScopes.Global, "");

        var list = await player.GetFromJsonAsync<JsonElement>("/api/v1/instances", Ct);
        var ids = list.EnumerateArray().Select(item => item.GetProperty("id").GetString()).Order().ToArray();
        var restart = await player.SendAsync(WithCsrf(HttpMethod.Post, "/api/v1/instances/shared-1/restart", csrf), Ct);
        var console = await player.GetAsync("/api/v1/instances/shared-1/console", Ct);
        var settings = await player.GetAsync("/api/v1/instances/shared-1/settings", Ct);
        var adapters = await player.GetAsync("/api/v1/adapters", Ct);
        var system = await player.GetAsync("/api/v1/system", Ct);
        var activity = await player.GetAsync("/api/v1/activity", Ct);

        Assert.Equal(["other-1", "shared-1"], ids);
        Assert.Equal(HttpStatusCode.Forbidden, restart.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, console.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, settings.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, adapters.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, system.StatusCode);
        Assert.Equal(HttpStatusCode.OK, activity.StatusCode);
    }

    private static async Task CreateInstanceAsync(HttpClient owner, string csrf, string id)
    {
        var response = await owner.SendAsync(WithCsrf(HttpMethod.Post, "/api/v1/instances", csrf, new { id, adapterId = "fakegame" }), Ct);
        response.EnsureSuccessStatusCode();
    }

    private static async Task<string> SetupTokenAsync(CoreApiFactory factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.CliToken());
        var url = (await client.GetFromJsonAsync<JsonElement>("/api/v1/setup/url", Ct)).GetProperty("url").GetString()!;
        return QueryHelpers.ParseQuery(new Uri(url).Query)["token"].ToString();
    }

    private static async Task<(HttpClient Browser, string Csrf)> CreateOwnerAsync(CoreApiFactory factory)
    {
        var browser = factory.CreateClient();
        var response = await browser.PostAsJsonAsync(
            "/api/v1/setup/owner",
            new { setupToken = await SetupTokenAsync(factory), userName = "owner", password = Password },
            Ct);
        response.EnsureSuccessStatusCode();
        var session = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return (browser, session.GetProperty("csrfToken").GetString()!);
    }

    private static async Task<(HttpClient Browser, string Csrf)> CreateFriendAsync(
        CoreApiFactory factory, string userName, string role, string scopeType, string scopeId)
    {
        var accounts = factory.Services.GetRequiredService<Accounts>();
        var user = await accounts.CreateUserAsync(userName, Password, isOwner: false, cancellationToken: Ct)
            ?? throw new InvalidOperationException($"Could not create {userName}.");
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<GameWardenDb>>().CreateDbContextAsync(Ct))
        {
            db.RoleBindings.Add(new RoleBindingRecord
            {
                UserId = user.Id,
                Role = role,
                ScopeType = scopeType,
                ScopeId = scopeId,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync(Ct);
        }

        var browser = factory.CreateClient();
        var login = await browser.PostAsJsonAsync("/api/v1/auth/login", new { userName, password = Password }, Ct);
        login.EnsureSuccessStatusCode();
        var session = await login.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return (browser, session.GetProperty("csrfToken").GetString()!);
    }

    private static HttpRequestMessage WithCsrf(HttpMethod method, string path, string csrf, object? body = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Add("X-GW-CSRF", csrf);
        return request;
    }
}
