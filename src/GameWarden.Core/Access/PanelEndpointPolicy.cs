using System.Text.RegularExpressions;

namespace GameWarden.Core.Access;

public enum PanelPermissionScope
{
    /// <summary>No panel permission: sign-in, setup, the Agent surface and the Owner-only management API.</summary>
    None,
    /// <summary>A system-wide permission (system, users, adapters, server creation).</summary>
    Global,
    /// <summary>A permission on one instance, identified by the route or the job.</summary>
    Instance,
    /// <summary>A list endpoint: the handler filters the rows to the instances the user may see.</summary>
    InstanceList,
}

/// <summary>What a panel endpoint requires (ADR-0036): a permission name and how to resolve the target.</summary>
public sealed record PanelPermissionRequirement(string? Permission, PanelPermissionScope Scope)
{
    public static readonly PanelPermissionRequirement Skip = new(null, PanelPermissionScope.None);

    public static PanelPermissionRequirement Global(string permission) => new(permission, PanelPermissionScope.Global);

    public static PanelPermissionRequirement OnInstance(string permission) => new(permission, PanelPermissionScope.Instance);

    public static PanelPermissionRequirement List(string permission) => new(permission, PanelPermissionScope.InstanceList);
}

/// <summary>
/// The endpoint table (docs/06 §5, ADR-0036). One place says which permission a route needs and whether it targets a
/// single instance; the middleware enforces it and a coverage test fails when a new route is not in this table.
/// </summary>
public static class PanelEndpointPolicy
{
    public static PanelPermissionRequirement? For(string method, string route)
    {
        // Minimal API route patterns keep the group's trailing slash (e.g. "/api/v1/instances/") and route
        // constraints (e.g. "{revisionId:long}"); the table uses the plain shape.
        route = route.Length > 1 ? route.TrimEnd('/') : route;
        route = Regex.Replace(route, @"\{([^}:]+):[^}]+\}", "{$1}");

        if (!route.StartsWith("/api/v1/", StringComparison.Ordinal) && route != "/healthz")
        {
            return null;
        }

        // Sign-in, setup, the CLI-only recovery call, health and the two Agent surfaces.
        if (route is "/healthz" or "/api/v1/owner/password"
            || route.StartsWith("/api/v1/auth/", StringComparison.Ordinal)
            || route.StartsWith("/api/v1/setup/", StringComparison.Ordinal)
            || route.StartsWith("/api/v1/agents", StringComparison.Ordinal)
            || route.StartsWith("/api/v1/agent/", StringComparison.Ordinal))
        {
            return PanelPermissionRequirement.Skip;
        }

        if (route == "/api/v1/system" || route.StartsWith("/api/v1/system/", StringComparison.Ordinal) || route == "/api/v1/metrics")
        {
            return PanelPermissionRequirement.Global(IsRead(method) ? PanelPermissions.SystemRead : PanelPermissions.SystemManage);
        }

        if (route == "/api/v1/adapters" || route.StartsWith("/api/v1/adapters/", StringComparison.Ordinal))
        {
            return PanelPermissionRequirement.Global(IsRead(method) ? PanelPermissions.AdaptersRead : PanelPermissions.AdaptersManage);
        }

        if (route == "/api/v1/instances")
        {
            return method == "GET"
                ? PanelPermissionRequirement.List(PanelPermissions.InstanceView)
                : PanelPermissionRequirement.Global(PanelPermissions.InstancesCreate);
        }

        if (route == "/api/v1/instances/{id}")
        {
            return PanelPermissionRequirement.OnInstance(method == "DELETE" ? PanelPermissions.InstanceDelete : PanelPermissions.InstanceView);
        }

        if (route.StartsWith("/api/v1/instances/{id}/", StringComparison.Ordinal))
        {
            return InstanceRoute(method, route["/api/v1/instances/{id}/".Length..]);
        }

        if (route == "/api/v1/jobs")
        {
            return PanelPermissionRequirement.List(PanelPermissions.InstanceDetailsRead);
        }

        if (route.StartsWith("/api/v1/jobs/{jobId}", StringComparison.Ordinal))
        {
            return PanelPermissionRequirement.OnInstance(PanelPermissions.InstanceDetailsRead);
        }

        if (route == "/api/v1/activity")
        {
            return PanelPermissionRequirement.List(PanelPermissions.InstanceView);
        }

        // The invite and user APIs arrive with Phase 1; the route is here so the coverage test passes from day one.
        if (route.StartsWith("/api/v1/users", StringComparison.Ordinal) || route.StartsWith("/api/v1/invites", StringComparison.Ordinal))
        {
            return PanelPermissionRequirement.Global(PanelPermissions.UsersManage);
        }

        return null;
    }

    private static PanelPermissionRequirement? InstanceRoute(string method, string suffix) => suffix switch
    {
        "connect-info" => PanelPermissionRequirement.OnInstance(PanelPermissions.InstanceConnectInfo),
        "start" or "stop" or "restart" => PanelPermissionRequirement.OnInstance(PanelPermissions.InstanceControl),
        "install" or "update" or "update-check" => PanelPermissionRequirement.OnInstance(PanelPermissions.InstanceUpdate),
        "settings" => PanelPermissionRequirement.OnInstance(IsRead(method) ? PanelPermissions.InstanceSettingsRead : PanelPermissions.InstanceSettingsWrite),
        "console" => PanelPermissionRequirement.OnInstance(IsRead(method) ? PanelPermissions.InstanceConsoleRead : PanelPermissions.InstanceConsoleWrite),
        "mods" => PanelPermissionRequirement.OnInstance(IsRead(method) ? PanelPermissions.InstanceDetailsRead : PanelPermissions.InstanceModsManage),
        "mods/log" or "mods/configs" or "mods/configs/revisions" or "mods/configs/revisions/{revisionId}" =>
            PanelPermissionRequirement.OnInstance(PanelPermissions.InstanceDetailsRead),
        "mods/configs/content" => PanelPermissionRequirement.OnInstance(IsRead(method) ? PanelPermissions.InstanceDetailsRead : PanelPermissions.InstanceModsManage),
        "mods/configs/revisions/{revisionId}/restore" or "mods/search" or "mods/code-preview" or "mods/share-code"
            or "mods/check-updates" or "mods/enabled" or "mods/rollback" =>
            PanelPermissionRequirement.OnInstance(PanelPermissions.InstanceModsManage),
        "integration" => PanelPermissionRequirement.OnInstance(PanelPermissions.InstancePlayersRead),
        "integration/actions/{action}" => PanelPermissionRequirement.OnInstance(IntegrationAction(method)),
        "backups" => PanelPermissionRequirement.OnInstance(IsRead(method) ? PanelPermissions.InstanceDetailsRead : PanelPermissions.InstanceBackupCreate),
        "backups/{backupId}/restore" or "backups/{backupId}/download" =>
            PanelPermissionRequirement.OnInstance(PanelPermissions.InstanceBackupRestore),
        "schedules" => PanelPermissionRequirement.OnInstance(IsRead(method) ? PanelPermissions.InstanceDetailsRead : PanelPermissions.InstanceScheduleManage),
        "access" => PanelPermissionRequirement.OnInstance(PanelPermissions.InstanceAccessManage),
        "delete" => PanelPermissionRequirement.OnInstance(PanelPermissions.InstanceDelete),
        _ => null,
    };

    /// <summary>The action in the route decides the permission; an unknown action fails closed.</summary>
    public static string IntegrationAction(string method, string? action = null) => method != "POST" ? PanelPermissions.InstancePlayersRead : action switch
    {
        "announce" => PanelPermissions.InstanceAnnounce,
        "save" => PanelPermissions.InstanceSave,
        "kick" => PanelPermissions.InstancePlayersKick,
        "ban" or "unban" => PanelPermissions.InstancePlayersBan,
        "admin" or "unadmin" => PanelPermissions.InstanceAdminsManage,
        _ => PanelPermissions.InstanceControl,
    };

    private static bool IsRead(string method) => method is "GET" or "HEAD";
}
