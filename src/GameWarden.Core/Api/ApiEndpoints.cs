using GameWarden.Core.Access;
using GameWarden.Core.Activity;
using GameWarden.Core.Adapters;
using GameWarden.Core.Agents;
using GameWarden.Core.Checks;
using GameWarden.Core.Hosting;
using GameWarden.Core.Integrations;
using GameWarden.Core.Isolation;
using GameWarden.Core.Jobs;
using GameWarden.Core.Metrics;
using GameWarden.Core.Mods;
using GameWarden.Core.Network;
using GameWarden.Core.Observability;
using GameWarden.Core.Notifications;
using GameWarden.Core.Secrets;
using GameWarden.Core.Supervision;
using GameWarden.Core.Updates;
using Microsoft.Extensions.Options;

namespace GameWarden.Core.Api;

/// <summary>
/// The part of docs/05-api.md implemented so far. Every endpoint has an operation name and its response types, so the
/// OpenAPI document describes it fully; the panel's client is generated from that document (docs/11 §9).
/// </summary>
public static class ApiEndpoints
{
    public static void MapGameWardenApi(this WebApplication app)
    {
        app.MapGet("/healthz", () => TypedResults.Ok(new HealthStatus("ok")))
            .WithName("getHealth").WithTags("System");

        // Every endpoint needs the panel's session or the CLI's token unless it allows anonymous use (sign-in, setup).
        var api = app.MapGroup("/api/v1")
            .RequireAuthorization()
            .AddEndpointFilter<CsrfFilter>()
            .ProducesProblem(StatusCodes.Status401Unauthorized);
        AccessEndpoints.MapAccess(api);
        AgentEndpoints.Map(api);
        MapSystem(api);
        MapAdapters(api);
        MapInstances(api);
        MapJobs(api);
    }

    private static void MapSystem(RouteGroupBuilder api)
    {
        api.MapGet("/system", async (
            IOptions<GameWardenOptions> options,
            IsolationMode isolation,
            AdapterCatalog catalog,
            UpdateService updates,
            IMachine machine,
            IPrerequisiteChecker prerequisites,
            CancellationToken cancellationToken) =>
        {
            var o = options.Value;
            var network = await NetworkCheck.RunAsync(cancellationToken);
            return TypedResults.Ok(new SystemInfo(
                CoreInfo.Version,
                CoreInfo.StartedAt,
                UpdateService.InstallRoot,
                updates.LastResult(),
                updates.LastCheck,
                o.DataRoot,
                isolation.Enabled,
                isolation.Enabled ? o.RunAsUserName : null,
                o.ResolvedVpnRanges,
                machine.Snapshot(o.DataRoot),
                File.Exists(o.ResolvedSteamCmdPath),
                network,
                [.. Prerequisites.Known.Select(prerequisites.Check).Select(status => new PrerequisiteInfo(
                    status.Id,
                    status.Installed,
                    status.Hint,
                    [.. catalog.Adapters.Where(adapter => adapter.Prerequisites.Contains(status.Id)).Select(adapter => adapter.Id)]))],
                catalog.Problems.Count));
        }).WithName("getSystem").WithTags("System");

        api.MapGet("/system/update", async (UpdateService updates, CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await updates.CheckAsync(cancellationToken));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return ApiProblems.Create(StatusCodes.Status502BadGateway, "upstream_unavailable", $"GitHub did not answer: {ex.Message}");
            }
        }).WithName("checkForUpdate").WithTags("System").Produces<UpdateCheck>().ProducesProblem(StatusCodes.Status502BadGateway);

        // 10 §6: Core prepares and verifies the package, then the new version's Setup takes over and restarts the service.
        api.MapPost("/system/update", async (UpdateRequest request, UpdateService updates) =>
        {
            try
            {
                return Results.Accepted(value: await updates.StartAsync(request, CancellationToken.None));
            }
            catch (UpdateRefusedException ex)
            {
                return ApiProblems.Create(StatusFor(ex.Code), ex.Code, ex.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return ApiProblems.Create(StatusCodes.Status502BadGateway, "upstream_unavailable", $"Update failed: {ex.Message}");
            }
        }).WithName("startUpdate").WithTags("System")
            .Produces<UpdateStarted>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .RecordsActivity("Update requested.");

        // 10 §6: the panel polls this while POST /system/update downloads; Core restarts when the phase reaches restarting.
        api.MapGet("/system/update/status", (UpdateService updates) => TypedResults.Ok(updates.Progress))
            .WithName("getUpdateStatus").WithTags("System")
            .Produces<UpdateProgress>();

        api.MapPost("/system/restart-core", (CoreRestartService restart) =>
        {
            try
            {
                restart.Request();
                return Results.Accepted();
            }
            catch (CoreRestartException ex)
            {
                return ApiProblems.Create(StatusCodes.Status409Conflict, "restart_unavailable", ex.Message);
            }
        }).WithName("restartCore").WithTags("System")
            .Produces(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RecordsActivity("Core restart requested.");

        api.MapGet("/system/settings", (SystemSettings settings) => TypedResults.Ok(settings.Get()))
            .WithName("getSystemSettings").WithTags("System");

        api.MapPut("/system/settings", (SystemSettingsUpdate update, SystemSettings settings, HttpContext http) =>
        {
            try
            {
                return Results.Ok(settings.Update(update, http.Connection.LocalIpAddress));
            }
            catch (SystemSettingsRefusedException ex)
            {
                return ApiProblems.Create(ex.Status, ex.Code, ex.Message);
            }
        }).WithName("updateSystemSettings").WithTags("System")
            .Produces<SystemSettingsView>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RecordsActivity("Network settings changed.");

        api.MapGet("/system/logs", async (
                DateTimeOffset? from,
                DateTimeOffset? to,
                string? level,
                string? component,
                string? instanceId,
                string? jobId,
                string? requestId,
                string? q,
                long? before,
                int? limit,
                SystemLogQuery logs,
                CancellationToken cancellationToken) =>
            TypedResults.Ok(await logs.QueryAsync(
                from, to, level, component, instanceId, jobId, requestId, q, before, limit, cancellationToken)))
            .WithName("listSystemLogs").WithTags("System")
            .Produces<SystemLogPage>();

        api.MapGet("/system/logs/summary", async (int? minutes, SystemLogQuery logs, CancellationToken cancellationToken) =>
            TypedResults.Ok(await logs.SummaryAsync(minutes, cancellationToken)))
            .WithName("getSystemLogSummary").WithTags("System")
            .Produces<SystemLogSummary>();

        api.MapGet("/system/logs/components", async (SystemLogQuery logs, CancellationToken cancellationToken) =>
            TypedResults.Ok(await logs.ComponentsAsync(cancellationToken)))
            .WithName("listSystemLogComponents").WithTags("System")
            .Produces<IReadOnlyList<SystemLogComponent>>();

        api.MapGet("/system/notifications", (NotificationSettings settings, ISecretStore secrets) =>
        {
            var document = settings.Get();
            return TypedResults.Ok(View(document, secrets));
        }).WithName("getNotificationSettings").WithTags("System").Produces<NotificationSettingsView>();

        api.MapPut("/system/notifications", (NotificationSettingsUpdate update, NotificationSettings settings, ISecretStore secrets) =>
        {
            try
            {
                var inputs = update.Destinations ?? [];
                foreach (var input in inputs)
                {
                    if (!string.IsNullOrWhiteSpace(input.WebhookUrl) && !NotificationSettings.IsWebhookUrl(input.WebhookUrl))
                    {
                        return ApiProblems.Create(StatusCodes.Status400BadRequest, ProblemCodes.ValidationFailed,
                            $"Destination '{input.Id}' needs a Discord webhook URL (https://discord.com/api/webhooks/...).");
                    }
                }

                var destinations = inputs.Select(input => new NotificationDestination(
                    input.Id, input.Name, input.Channel, input.Id, input.Enabled, input.Mode, input.Language,
                    input.MinimumSeverity, input.Topics, input.Instances, input.MentionRoleId, input.PanelUrl,
                    input.IntervalSec, input.DigestSec)).ToList();
                var document = settings.Update(destinations);
                foreach (var input in inputs.Where(input => !string.IsNullOrWhiteSpace(input.WebhookUrl)))
                {
                    secrets.Set(SecretScopes.Notifications, input.Id, input.WebhookUrl!);
                }

                var kept = document.Destinations.Select(destination => destination.Secret).ToHashSet(StringComparer.Ordinal);
                foreach (var name in secrets.Names(SecretScopes.Notifications).Where(name => !kept.Contains(name)))
                {
                    secrets.Delete(SecretScopes.Notifications, name);
                }

                return Results.Ok(View(document, secrets));
            }
            catch (NotificationSettingsException ex)
            {
                return ApiProblems.Create(StatusCodes.Status400BadRequest, ProblemCodes.ValidationFailed, ex.Message);
            }
        }).WithName("updateNotificationSettings").WithTags("System")
            .Produces<NotificationSettingsView>().ProducesProblem(StatusCodes.Status400BadRequest)
            .RecordsActivity("Notification settings changed.");

        static NotificationSettingsView View(NotificationSettingsDocument document, ISecretStore secrets) => new(
            [.. document.Destinations.Select(destination => new NotificationDestinationView(
                destination.Id, destination.Name, destination.Channel, destination.Enabled, destination.Mode,
                destination.Language, destination.MinimumSeverity, destination.Topics ?? [], destination.Instances ?? ["*"],
                destination.MentionRoleId, destination.PanelUrl, destination.IntervalSec, destination.DigestSec,
                !string.IsNullOrWhiteSpace(secrets.Get(SecretScopes.Notifications, destination.Secret))))],
            NotificationSettings.Catalog,
            NotificationSettings.SupportedModes);

        api.MapPost("/system/notifications/destinations/{id}/test", async (string id, NotificationService notifications, CancellationToken cancellationToken) =>
        {
            var result = await notifications.TestAsync(id, cancellationToken);
            return result.Ok
                ? Results.Ok(new { ok = true, messageId = result.MessageId })
                : ApiProblems.Create(StatusCodes.Status502BadGateway, "discord_test_failed", result.Error ?? "Discord did not accept the test message.");
        }).WithName("testNotificationDestination").WithTags("System")
            .Produces(StatusCodes.Status200OK).ProducesProblem(StatusCodes.Status502BadGateway);

        api.MapGet("/system/notifications/status-preview", (NotificationService notifications) =>
            TypedResults.Ok(new NotificationStatusPreview(notifications.PreviewStatus())))
            .WithName("getNotificationStatusPreview").WithTags("System")
            .Produces<NotificationStatusPreview>();

        api.MapGet("/system/notifications/deliveries", async (int? limit, NotificationService notifications, CancellationToken cancellationToken) =>
            TypedResults.Ok(await notifications.DeliveriesAsync(limit, cancellationToken)))
            .WithName("listNotificationDeliveries").WithTags("System")
            .Produces<IReadOnlyList<NotificationDeliveryView>>();

        api.MapPost("/system/notifications/deliveries/{id:long}/retry", async (long id, NotificationService notifications, CancellationToken cancellationToken) =>
            await notifications.RetryAsync(id, cancellationToken)
                ? Results.Ok(new { id, retried = true })
                : ApiProblems.Create(StatusCodes.Status404NotFound, "not_found", $"No notification delivery '{id}'."))
            .WithName("retryNotificationDelivery").WithTags("System")
            .Produces(StatusCodes.Status200OK).ProducesProblem(StatusCodes.Status404NotFound);

        api.MapGet("/metrics", (MetricsSampler metrics) => TypedResults.Ok(metrics.Report()))
            .WithName("getMetrics").WithTags("System");

        // Setup calls this before removing the service (08 §3): games stop gracefully, rules and the run-as user go.
        // Only the uninstaller does that, with the CLI token on the machine itself; the panel cannot.
        api.MapPost("/system/uninstall-cleanup",async (Supervisor supervisor, IFirewall firewall, IsolationMode isolation, IServiceProvider services, ILogger<Supervisor> logger) =>
        {
            var stopped = await supervisor.StopAllAsync(Supervisor.ShutdownStopBudget);
            firewall.RemoveAll();
            string? accountProblem = null;
            if (isolation.Enabled)
            {
                try
                {
                    services.GetRequiredService<RunAsAccount>().Remove();
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
                {
                    logger.LogError(ex, "Removing the run-as user failed.");
                    accountProblem = ex.Message;
                }
            }

            return TypedResults.Ok(new UninstallCleanupResult(stopped, FirewallRulesRemoved: true, accountProblem));
        }).WithName("uninstallCleanup").WithTags("System").RequireAuthorization(AccessServices.CliPolicy).ExcludeFromDescription();
    }

    private static void MapAdapters(RouteGroupBuilder api)
    {
        api.MapGet("/adapters", (AdapterCatalog catalog) =>
            TypedResults.Ok(new AdapterList([.. catalog.Adapters.Select(AdapterSummary.From)], catalog.Problems)))
            .WithName("listAdapters").WithTags("Adapters");

        // The adapter's help.json (04 §5.3), fetched when the panel opens a help drawer, so GET /adapters stays light.
        api.MapGet("/adapters/{id}/help", (string id, AdapterCatalog catalog) =>
            catalog.Find(id) is { } adapter
                ? Results.Ok(adapter.Help ?? AdapterHelp.Empty)
                : ApiProblems.Create(StatusCodes.Status404NotFound, "not_found", $"No adapter '{id}'."))
            .WithName("getAdapterHelp").WithTags("Adapters")
            .Produces<AdapterHelp>().ProducesProblem(StatusCodes.Status404NotFound);

        api.MapPost("/adapters/reload", (AdapterCatalog catalog) =>
        {
            catalog.Reload();
            return TypedResults.Ok(new AdapterReloadResult(catalog.Adapters.Count, catalog.Problems));
        }).WithName("reloadAdapters").WithTags("Adapters");
    }

    private static void MapInstances(RouteGroupBuilder api)
    {
        var instances = api.MapGroup("/instances").WithTags("Instances");

        instances.MapGet("", async (
                Supervisor supervisor, HttpContext http, Accounts accounts, PanelAccessService access, CancellationToken cancellationToken) =>
        {
            var all = supervisor.List();
            if (http.User.Identity?.AuthenticationType == AccessServices.CliScheme)
            {
                return Results.Ok(all);
            }

            if (await AccessServices.CurrentUserAsync(http, accounts, cancellationToken) is not { } user)
            {
                return Results.Unauthorized();
            }

            var visible = await access.VisibleInstanceIdsAsync(user, all.Select(instance => instance.Id), cancellationToken);
            return Results.Ok(all.Where(instance => visible.Contains(instance.Id)).ToList());
        }).WithName("listInstances").Produces<List<InstanceSnapshot>>();

        instances.MapGet("/{id}", (string id, Supervisor supervisor) =>
            supervisor.Find(id) is { } actor ? Results.Ok(actor.Snapshot) : NotFound(id))
            .WithName("getInstance").Produces<InstanceSnapshot>().ProducesProblem(StatusCodes.Status404NotFound);

        instances.MapPost("", async (CreateInstanceRequest request, Supervisor supervisor, CancellationToken cancellationToken) =>
        {
            var result = await supervisor.CreateAsync(request, cancellationToken);
            return result.Instance is { } instance
                ? Results.Created($"/api/v1/instances/{instance.Id}", instance)
                : ApiProblems.Create(result.StatusCode, result.Code ?? ProblemCodes.ValidationFailed, result.Error!);
        }).WithName("createInstance")
            .Produces<InstanceSnapshot>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);

        instances.MapDelete("/{id}", async (string id, string? mode, string? confirm, Supervisor supervisor, CancellationToken cancellationToken) =>
        {
            if (mode != "purge")
            {
                return ApiProblems.Create(StatusCodes.Status400BadRequest, ProblemCodes.ValidationFailed, "Only mode=purge is available in this version (archive comes with backups).");
            }

            if (confirm != id)
            {
                return ApiProblems.Create(StatusCodes.Status400BadRequest, ProblemCodes.ValidationFailed, $"mode=purge deletes every file of the instance, saves included; confirm with confirm={id}.");
            }

            var result = await supervisor.PurgeAsync(id, cancellationToken);
            return result.Error is null
                ? Results.Ok(new InstanceDeleted(id, result.Leftovers))
                : result.StatusCode == StatusCodes.Status404NotFound ? NotFound(id) : ApiProblems.Create(result.StatusCode, result.Code!, result.Error);
        }).WithName("deleteInstance")
            .Produces<InstanceDeleted>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        instances.MapPost("/{id}/start", async (string id, bool? force, HttpContext http, Supervisor supervisor, Accounts accounts, CancellationToken cancellationToken) =>
        {
            if (force == true && !await AccessServices.IsOwnerAsync(http, accounts, cancellationToken))
            {
                return Forbidden();
            }

            return await Command(supervisor, id, actor => actor.StartAsync(force == true));
        }).WithName("startInstance").WithCommandResponses()
            .RecordsActivity("Start requested.");
        instances.MapPost("/{id}/stop", async (string id, bool? force, HttpContext http, Supervisor supervisor, Accounts accounts, CancellationToken cancellationToken) =>
        {
            if (force == true && !await AccessServices.IsOwnerAsync(http, accounts, cancellationToken))
            {
                return Forbidden();
            }

            return await Command(supervisor, id, actor => actor.StopAsync(force == true));
        }).WithName("stopInstance").WithCommandResponses()
            .RecordsActivity("Stop requested.");
        instances.MapPost("/{id}/restart", async (string id, bool? force, HttpContext http, Supervisor supervisor, Accounts accounts, CancellationToken cancellationToken) =>
        {
            if (force == true && !await AccessServices.IsOwnerAsync(http, accounts, cancellationToken))
            {
                return Forbidden();
            }

            return await Command(supervisor, id, actor => actor.RestartAsync(force == true));
        }).WithName("restartInstance").WithCommandResponses()
            .RecordsActivity("Restart requested.");
        // The command text stays out of the feed: it may carry a password (e.g. an admin login).
        instances.MapPost("/{id}/console", async (
                string id, ConsoleCommand body, HttpContext http, Accounts accounts, PanelAccessService access,
                Supervisor supervisor, AdapterCatalog catalog, CancellationToken cancellationToken) =>
        {
            if (await AccessServices.IsOwnerAsync(http, accounts, cancellationToken))
            {
                return await Command(supervisor, id, actor => actor.SendConsoleAsync(body.Command));
            }

            if (await AccessServices.CurrentUserAsync(http, accounts, cancellationToken) is not { } user)
            {
                return Results.Unauthorized();
            }

            if (!await access.HasAsync(user, PanelPermissions.InstanceConsoleWriteAny, id, cancellationToken)
                && !AllowsConsoleCommand(catalog.Find(supervisor.Find(id)?.Snapshot.AdapterId ?? string.Empty)?.Console, body.Command))
            {
                return Forbidden();
            }

            return await Command(supervisor, id, actor => actor.SendConsoleAsync(body.Command));
        }).WithName("sendConsoleCommand").WithCommandResponses()
            .RecordsActivity("Console command sent.");

        instances.MapGet("/{id}/console", async (string id, int? tail, Supervisor supervisor) =>
            supervisor.Find(id) is { } actor
                ? Results.Ok(new ConsoleTail(await actor.TailAsync(Math.Clamp(tail ?? 200, 1, 1000))))
                : NotFound(id))
            .WithName("getConsoleTail").Produces<ConsoleTail>().ProducesProblem(StatusCodes.Status404NotFound);

        instances.MapPost("/{id}/install", (string id, bool? force, JobService jobs, CancellationToken cancellationToken) =>
            StartJob(jobs.StartInstallAsync(id, update: false, force == true, cancellationToken))).WithName("installInstance").WithJobResponses()
            .RecordsActivity("Install started.");
        instances.MapPost("/{id}/update", (string id, JobService jobs, CancellationToken cancellationToken) =>
            StartJob(jobs.StartInstallAsync(id, update: true, force: false, cancellationToken))).WithName("updateInstanceGame").WithJobResponses()
            .RecordsActivity("Game update started.");

        instances.MapGet("/{id}/settings", async (string id, Supervisor supervisor) =>
            supervisor.Find(id) is { } actor ? Results.Ok(await actor.GetSettingsAsync()) : NotFound(id))
            .WithName("getInstanceSettings").Produces<SettingsView>().ProducesProblem(StatusCodes.Status404NotFound);

        instances.MapPut("/{id}/settings", async (string id, SettingsUpdate body, Supervisor supervisor, ISecretStore secrets, AdapterCatalog adapters) =>
        {
            if (supervisor.Find(id) is not { } actor)
            {
                return NotFound(id);
            }

            var settings = body.Settings ?? new Dictionary<string, string?>();
            var secretChanges = body.Secrets ?? new Dictionary<string, string?>();
            var adapter = adapters.Find(actor.Snapshot.AdapterId);
            var schema = adapter?.Schema;
            if ((SettingsValidation.Problem(settings)
                ?? SettingsSchemaValidation.ValueProblem(schema, settings)
                ?? SettingsSchemaValidation.ValueProblem(schema, secretChanges, secrets: true)) is { } problem)
            {
                return ApiProblems.Create(StatusCodes.Status400BadRequest, ProblemCodes.ValidationFailed, problem);
            }

            // A secret written into a game config file may not carry a quote or a line break (ADR-0022 decision 2).
            if (adapter is not null
                && FileRenderer.Problem(adapter, secretChanges.Where(pair => !string.IsNullOrEmpty(pair.Value)).ToDictionary(pair => pair.Key, pair => pair.Value!)) is { } fileProblem)
            {
                return ApiProblems.Create(StatusCodes.Status400BadRequest, ProblemCodes.ValidationFailed, fileProblem);
            }

            if (secretChanges.Keys.FirstOrDefault(name => !SecretScopes.IsValidName(name)) is { } badName)
            {
                return ApiProblems.Create(StatusCodes.Status400BadRequest, ProblemCodes.ValidationFailed, $"Secret name '{badName}' must be 1-64 letters, digits, '.', '_' or '-'.");
            }

            foreach (var (name, value) in secretChanges)
            {
                if (string.IsNullOrEmpty(value))
                {
                    secrets.Delete(SecretScopes.Instance(id), name);
                }
                else
                {
                    secrets.Set(SecretScopes.Instance(id), name, value);
                }
            }

            return Results.Ok(settings.Count > 0 ? await actor.UpdateSettingsAsync(settings) : await actor.GetSettingsAsync());
        }).WithName("updateInstanceSettings")
            .Produces<SettingsView>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .RecordsActivity("Settings changed.");

        // Mods (docs/13 §4.11): a change builds a new set in a mods.sync job, which leaves the server alone; the set
        // takes effect at the next start. 409 for an adapter without mods, mods_busy while a mods job runs.
        instances.MapGet("/{id}/mods", async (string id, ModsService mods, CancellationToken cancellationToken) =>
            ModsAnswer(await mods.GetAsync(id, cancellationToken)))
            .WithName("getInstanceMods")
            .Produces<ModsView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        instances.MapPut("/{id}/mods", (string id, ModsUpdate body, ModsService mods, CancellationToken cancellationToken) =>
            StartJob(mods.StartSyncAsync(id, body.Entries, body.PreviewId, cancellationToken))).WithName("updateInstanceMods").WithJobResponses()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .RecordsActivity("Mods change started.");

        // r2modman codes (13 §4.4, §4.6): a preview reads a code and changes nothing; PUT /mods with its previewId applies it.
        instances.MapPost("/{id}/mods/code-preview", async (string id, ModCodePreviewRequest body, ModsService mods, CancellationToken cancellationToken) =>
            ModsAnswer(await mods.PreviewCodeAsync(id, body.Code, cancellationToken)))
            .WithName("previewInstanceModsCode")
            .Produces<ModCodePreview>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway);

        instances.MapPost("/{id}/mods/share-code", async (string id, ModsService mods, CancellationToken cancellationToken) =>
            ModsAnswer(await mods.ShareCodeAsync(id, cancellationToken)))
            .WithName("createInstanceModsShareCode")
            .Produces<ModShareCode>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .RecordsActivity("Mods share code made.");

        instances.MapPost("/{id}/mods/check-updates", async (string id, ModsService mods, CancellationToken cancellationToken) =>
            ModsAnswer(await mods.CheckUpdatesAsync(id, cancellationToken)))
            .WithName("checkInstanceModsUpdates")
            .Produces<ModUpdateCheck>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway);

        // Search (13 §4.4 item 3): the community's package list, cached by Core for a day; adding by exact name needs none.
        instances.MapGet("/{id}/mods/search", async (string id, string? q, int? limit, ModsService mods, CancellationToken cancellationToken) =>
            ModsAnswer(await mods.SearchAsync(id, q, limit, cancellationToken)))
            .WithName("searchInstanceMods")
            .Produces<ModSearchResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway);

        instances.MapGet("/{id}/mods/log", async (string id, int? tail, ModsService mods, CancellationToken cancellationToken) =>
            ModsAnswer(await mods.LogAsync(id, tail, cancellationToken)))
            .WithName("getInstanceModsLog")
            .Produces<ModLogTail>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        instances.MapGet("/{id}/mods/configs", async (string id, ModsService mods, CancellationToken cancellationToken) =>
            ModsAnswer(await mods.ConfigsAsync(id, cancellationToken)))
            .WithName("listInstanceModsConfigs")
            .Produces<ModConfigList>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        instances.MapGet("/{id}/mods/configs/content", async (string id, string? path, ModsService mods, CancellationToken cancellationToken) =>
            ModsAnswer(await mods.ConfigContentAsync(id, path, cancellationToken)))
            .WithName("getInstanceModsConfigContent")
            .Produces<ModConfigContent>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        // Editing (ADR-0021): the active set's file is written at once; 409 config_changed when it changed on disk since
        // it was loaded. Each save is a revision; the newest 50 per file are kept.
        instances.MapPut("/{id}/mods/configs/content", async (string id, string? path, ModConfigUpdate body, ModsService mods, ActivityLog activity, HttpContext http, CancellationToken cancellationToken) =>
            ConfigSaved(await mods.SaveConfigAsync(id, path, body.Content, body.BaseSha256, cancellationToken), activity, http, id, "edited"))
            .WithName("updateInstanceModsConfigContent")
            .Produces<ModConfigSaved>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        instances.MapGet("/{id}/mods/configs/revisions", async (string id, string? path, ModsService mods, CancellationToken cancellationToken) =>
            ModsAnswer(await mods.ConfigRevisionsAsync(id, path, cancellationToken)))
            .WithName("listInstanceModsConfigRevisions")
            .Produces<ModConfigRevisionList>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        instances.MapGet("/{id}/mods/configs/revisions/{revisionId:long}", async (string id, long revisionId, ModsService mods, CancellationToken cancellationToken) =>
            ModsAnswer(await mods.ConfigRevisionAsync(id, revisionId, cancellationToken)))
            .WithName("getInstanceModsConfigRevision")
            .Produces<ModConfigRevisionContent>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        instances.MapPost("/{id}/mods/configs/revisions/{revisionId:long}/restore", async (string id, long revisionId, ModConfigRestore body, ModsService mods, ActivityLog activity, HttpContext http, CancellationToken cancellationToken) =>
            ConfigSaved(await mods.RestoreConfigAsync(id, revisionId, body.BaseSha256, cancellationToken), activity, http, id, $"restored to revision {revisionId}"))
            .WithName("restoreInstanceModsConfigRevision")
            .Produces<ModConfigSaved>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        instances.MapPut("/{id}/mods/enabled", async (string id, ModsEnabledUpdate body, ModsService mods, CancellationToken cancellationToken) =>
            ModsAnswer(await mods.SetEnabledAsync(id, body.Enabled, cancellationToken)))
            .WithName("setInstanceModsEnabled")
            .Produces<ModsView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RecordsActivity("Mods on or off changed.");

        instances.MapPost("/{id}/mods/rollback", async (string id, ModsService mods, CancellationToken cancellationToken) =>
            ModsAnswer(await mods.RollbackAsync(id, cancellationToken)))
            .WithName("rollbackInstanceMods")
            .Produces<ModsView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .RecordsActivity("Mods set back to the previous set.");

        // Game APIs (docs/16): one path for every game, with a provider per game family in Core. A game that is not
        // running answers online=false; a running game that refuses or times out is a 502/504.
        instances.MapGet("/{id}/integration", async (string id, GameIntegrationService integrations, CancellationToken cancellationToken) =>
            IntegrationAnswer(await integrations.GetAsync(id, cancellationToken)))
            .WithName("getInstanceIntegration")
            .Produces<GameIntegrationView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        instances.MapPost("/{id}/integration/actions/{action}", async (
            string id,
            string action,
            GameIntegrationActionRequest body,
            GameIntegrationService integrations,
            CancellationToken cancellationToken) =>
            IntegrationAnswer(await integrations.ActAsync(id, action, body, cancellationToken)))
            .WithName("runInstanceIntegrationAction")
            .Produces<GameIntegrationActionResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout)
            .RecordsActivity("Game API action sent.");
    }

    private static IResult IntegrationAnswer<T>(GameIntegrationResult<T> result)
        where T : class =>
        result.Value is { } value
            ? Results.Ok(value)
            : ApiProblems.Create(result.StatusCode, result.Code ?? ProblemCodes.InvalidState, result.Error!);

    private static IResult ModsAnswer(ModsResult result) =>
        result.Mods is { } mods ? Results.Ok(mods) : ApiProblems.Create(result.StatusCode, result.Code ?? ProblemCodes.InvalidState, result.Error!);

    /// <summary>A config saved or restored is an activity line naming the file and the user (docs/11 §13).</summary>
    private static IResult ConfigSaved(ModsResult<ModConfigSaved> result, ActivityLog activity, HttpContext http, string id, string action)
    {
        if (result.Value is { } saved)
        {
            activity.Add("command", "info", $"Config {saved.Path} {action}.", id, user: http.User.Identity?.Name);
        }

        return ModsAnswer(result);
    }

    private static IResult ModsAnswer<T>(ModsResult<T> result)
        where T : class =>
        result.Value is { } value ? Results.Ok(value) : ApiProblems.Create(result.StatusCode, result.Code ?? ProblemCodes.InvalidState, result.Error!);

    private static void MapJobs(RouteGroupBuilder api)
    {
        var jobs = api.MapGroup("/jobs").WithTags("Jobs");

        jobs.MapGet("", async (
                string? instanceId, JobService service, HttpContext http, Accounts accounts, PanelAccessService access, CancellationToken cancellationToken) =>
        {
            var all = await service.ListAsync(instanceId, cancellationToken);
            if (http.User.Identity?.AuthenticationType == AccessServices.CliScheme)
            {
                return Results.Ok(all.Select(JobInfo.From).ToList());
            }

            if (await AccessServices.CurrentUserAsync(http, accounts, cancellationToken) is not { } user)
            {
                return Results.Unauthorized();
            }

            if (instanceId is not null)
            {
                if (!await access.CanViewAsync(user, instanceId, cancellationToken))
                {
                    return NotFound(instanceId);
                }

                if (!await access.HasAsync(user, PanelPermissions.InstanceDetailsRead, instanceId, cancellationToken))
                {
                    return Forbidden();
                }
            }

            var visible = await access.VisibleInstanceIdsAsync(
                user,
                all.Where(job => job.InstanceId is not null).Select(job => job.InstanceId!),
                PanelPermissions.InstanceDetailsRead,
                cancellationToken);
            return Results.Ok(all.Where(job => job.InstanceId is { } id && visible.Contains(id)).Select(JobInfo.From).ToList());
        }).WithName("listJobs").Produces<List<JobInfo>>();

        jobs.MapGet("/{jobId}", async (string jobId, JobService service, CancellationToken cancellationToken) =>
            await service.FindAsync(jobId, cancellationToken) is { } job
                ? Results.Ok(JobInfo.From(job))
                : JobNotFound(jobId))
            .WithName("getJob").Produces<JobInfo>().ProducesProblem(StatusCodes.Status404NotFound);

        jobs.MapGet("/{jobId}/log", async (string jobId, int? tail, JobService service, IOptions<GameWardenOptions> options, CancellationToken cancellationToken) =>
            await service.FindAsync(jobId, cancellationToken) is null
                ? JobNotFound(jobId)
                : Results.Ok(new JobLogTail(JobLog.Tail(options.Value.JobLogsPath, jobId, Math.Clamp(tail ?? 200, 1, 5000)))))
            .WithName("getJobLog").Produces<JobLogTail>().ProducesProblem(StatusCodes.Status404NotFound);

        api.MapGet("/activity", async (
                string? instanceId,
                long? before,
                int? limit,
                ActivityLog activity,
                HttpContext http,
                Accounts accounts,
                PanelAccessService access,
                CancellationToken cancellationToken) =>
        {
            var rows = await activity.ListAsync(instanceId, before, limit ?? 50, cancellationToken);
            if (http.User.Identity?.AuthenticationType == AccessServices.CliScheme)
            {
                return Results.Ok(rows.Select(ActivityItem.From).ToList());
            }

            if (await AccessServices.CurrentUserAsync(http, accounts, cancellationToken) is not { } user)
            {
                return Results.Unauthorized();
            }

            if (instanceId is not null)
            {
                if (!await access.CanViewAsync(user, instanceId, cancellationToken))
                {
                    return NotFound(instanceId);
                }

                return Results.Ok(rows.Select(ActivityItem.From).ToList());
            }

            var visible = await access.VisibleInstanceIdsAsync(
                user, rows.Where(row => row.InstanceId is not null).Select(row => row.InstanceId!), cancellationToken);
            return Results.Ok(rows
                .Where(row => row.InstanceId is { } id && visible.Contains(id))
                .Select(ActivityItem.From)
                .ToList());
        }).WithName("listActivity").WithTags("Activity").Produces<List<ActivityItem>>();
    }

    /// <summary>A successful command becomes an activity line with the user who sent it (docs/11 §13).</summary>
    private static RouteHandlerBuilder RecordsActivity(this RouteHandlerBuilder builder, string message) =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            var result = await next(context);
            if (result is IStatusCodeHttpResult { StatusCode: < 400 })
            {
                var http = context.HttpContext;
                http.RequestServices.GetRequiredService<ActivityLog>()
                    .Add("command", "info", message, http.GetRouteValue("id") as string, user: http.User.Identity?.Name);
            }

            return result;
        });

    private static async Task<IResult> Command(Supervisor supervisor, string id, Func<InstanceActor, Task<CommandResult>> command)
    {
        if (supervisor.Find(id) is not { } actor)
        {
            return NotFound(id);
        }

        var result = await command(actor);
        return result.Outcome switch
        {
            CommandOutcome.Accepted => Results.Accepted($"/api/v1/instances/{id}", new InstanceCommandResponse(result.Message, result.Instance)),
            CommandOutcome.NothingToDo => Results.Ok(new InstanceCommandResponse(result.Message, result.Instance)),
            _ => ApiProblems.Create(StatusFor(result.Code), result.Code ?? ProblemCodes.InvalidState, result.Message),
        };
    }

    /// <summary>Long operations answer 202 with the job and its Location (05 §1).</summary>
    private static async Task<IResult> StartJob(Task<JobStartResult> starting)
    {
        var result = await starting;
        return result.Job is { } job
            ? Results.Accepted($"/api/v1/jobs/{job.Id}", new JobStarted(job.Id, JobInfo.From(job)))
            : ApiProblems.Create(result.StatusCode, result.Code ?? ProblemCodes.InvalidState, result.Error!);
    }

    private static RouteHandlerBuilder WithCommandResponses(this RouteHandlerBuilder builder) => builder
        .Produces<InstanceCommandResponse>()
        .Produces<InstanceCommandResponse>(StatusCodes.Status202Accepted)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status412PreconditionFailed);

    private static RouteHandlerBuilder WithJobResponses(this RouteHandlerBuilder builder) => builder
        .Produces<JobStarted>(StatusCodes.Status202Accepted)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status412PreconditionFailed);

    private static int StatusFor(string? code) => code switch
    {
        ProblemCodes.ValidationFailed => StatusCodes.Status400BadRequest,
        ProblemCodes.PrerequisiteMissing or ProblemCodes.ResourcesInsufficient => StatusCodes.Status412PreconditionFailed,
        _ => StatusCodes.Status409Conflict,
    };

    private static IResult NotFound(string id) => ApiProblems.Create(StatusCodes.Status404NotFound, "not_found", $"No instance '{id}'.");

    private static IResult Forbidden() => ApiProblems.Create(StatusCodes.Status403Forbidden, "forbidden", "Not allowed.");

    /// <summary>
    /// An Operator may send only the adapter's allowlisted stdin commands; an Owner or <c>console.writeAny</c> bypasses
    /// this. Matching is case-insensitive; an entry ending in <c>*</c> matches a prefix.
    /// </summary>
    private static bool AllowsConsoleCommand(AdapterConsole? console, string command)
    {
        if (console is not { Stdin: true } || console.OperatorAllowlist is not { Count: > 0 } allowlist)
        {
            return false;
        }

        var text = command.Trim();
        return allowlist.Any(entry =>
        {
            var allowed = entry.Trim();
            return allowed.EndsWith('*')
                ? text.StartsWith(allowed[..^1].TrimEnd(), StringComparison.OrdinalIgnoreCase)
                : text.Equals(allowed, StringComparison.OrdinalIgnoreCase);
        });
    }

    private static IResult JobNotFound(string jobId) => ApiProblems.Create(StatusCodes.Status404NotFound, "not_found", $"No job '{jobId}'.");
}

public sealed record ConsoleCommand(string Command);

/// <summary>Body of <c>PUT /instances/{id}/settings</c>: a null value removes a setting; an empty or null secret removes it.</summary>
public sealed record SettingsUpdate(IReadOnlyDictionary<string, string?>? Settings, IReadOnlyDictionary<string, string?>? Secrets);

internal static class ApiProblems
{
    /// <summary>RFC 7807 ProblemDetails with the stable <c>code</c> of docs/05-api.md §5.</summary>
    public static IResult Create(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
}
