using GameWarden.Core.Api;
using GameWarden.Core.Jobs;
using Microsoft.AspNetCore.Authorization;

namespace GameWarden.Core.Access;

/// <summary>
/// Enforces the panel permission table (docs/06 §5, ADR-0036) after authentication and before authorization. The
/// Owner and the CLI pass; the Agent surface keeps its own policy. A user who cannot see an instance gets 404; a user
/// who can see it but lacks the action gets 403. List endpoints filter in their handler.
/// </summary>
public sealed class PanelPermissionMiddleware(RequestDelegate next, ILogger<PanelPermissionMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context, Accounts accounts, PanelAccessService access, JobService jobs)
    {
        if (context.GetEndpoint() is not RouteEndpoint endpoint
            || !context.Request.Path.StartsWithSegments("/api/v1"))
        {
            await next(context);
            return;
        }

        if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            await next(context);
            return;
        }

        var requirement = PanelEndpointPolicy.For(context.Request.Method, endpoint.RoutePattern.RawText ?? string.Empty);
        if (requirement is null)
        {
            logger.LogError("No panel permission is declared for {Method} {Route}.", context.Request.Method, endpoint.RoutePattern.RawText);
            await DenyAsync(context, StatusCodes.Status403Forbidden, "permission_not_declared", "This action is not available.");
            return;
        }

        if (requirement.Scope == PanelPermissionScope.None
            || context.User.Identity?.AuthenticationType is AccessServices.CliScheme or AccessServices.AgentScheme)
        {
            // The CLI is root; an Agent token on a panel route is refused by the existing authorization policy.
            await next(context);
            return;
        }

        if (context.User.Identity?.IsAuthenticated != true)
        {
            await next(context); // The authorization middleware answers 401.
            return;
        }

        var user = await AccessServices.CurrentUserAsync(context, accounts, context.RequestAborted);
        if (user is null)
        {
            await DenyAsync(context, StatusCodes.Status401Unauthorized, "unauthenticated", "Sign in first.");
            return;
        }

        if (user.IsOwner)
        {
            await next(context);
            return;
        }

        if (requirement.Scope == PanelPermissionScope.Global)
        {
            if (!await access.HasAsync(user, requirement.Permission!, null, context.RequestAborted))
            {
                await DenyAsync(context, StatusCodes.Status403Forbidden, "forbidden", "Not allowed.");
                return;
            }

            await next(context);
            return;
        }

        if (requirement.Scope == PanelPermissionScope.InstanceList)
        {
            await next(context); // The handler filters the list to the instances this user may see.
            return;
        }

        string? instanceId;
        if (context.Request.RouteValues.TryGetValue("jobId", out var jobValue) && jobValue is string jobId)
        {
            var job = await jobs.FindAsync(jobId, context.RequestAborted);
            if (job is null)
            {
                await next(context); // The endpoint's own 404 reveals nothing.
                return;
            }

            if (job.InstanceId is null)
            {
                if (!await access.HasAsync(user, PanelPermissions.SystemRead, null, context.RequestAborted))
                {
                    await DenyAsync(context, StatusCodes.Status403Forbidden, "forbidden", "Not allowed.");
                    return;
                }

                await next(context);
                return;
            }

            instanceId = job.InstanceId;
        }
        else
        {
            instanceId = ResolveInstanceId(context);
        }

        if (instanceId is null)
        {
            // An unknown instance: the endpoint's own 404 is the right answer, and it reveals nothing.
            await next(context);
            return;
        }

        if (!await access.CanViewAsync(user, instanceId, context.RequestAborted))
        {
            await DenyAsync(context, StatusCodes.Status404NotFound, "not_found", $"No instance '{instanceId}'.");
            return;
        }

        var permission = PermissionFor(context, requirement);
        if (!await access.HasAsync(user, permission, instanceId, context.RequestAborted))
        {
            await DenyAsync(context, StatusCodes.Status403Forbidden, "forbidden", "Not allowed.");
            return;
        }

        await next(context);
    }

    private static string PermissionFor(HttpContext context, PanelPermissionRequirement requirement) =>
        requirement.Permission == PanelPermissions.InstanceControl
        && context.Request.RouteValues.TryGetValue("action", out var action)
        && action is string name
            ? PanelEndpointPolicy.IntegrationAction(context.Request.Method, name)
            : requirement.Permission!;

    private static string? ResolveInstanceId(HttpContext context)
    {
        if (context.Request.RouteValues.TryGetValue("id", out var id) && id is string instanceId)
        {
            return instanceId;
        }

        return context.Request.Query["instanceId"].FirstOrDefault();
    }

    private static Task DenyAsync(HttpContext context, int status, string code, string title) =>
        context.Response.HasStarted
            ? Task.CompletedTask
            : ApiProblems.Create(status, code, title).ExecuteAsync(context);
}
