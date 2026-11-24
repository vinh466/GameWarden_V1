using GameWarden.Core.Access;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace GameWarden.Core.Tests;

/// <summary>
/// Every API route must be in <see cref="PanelEndpointPolicy"/> (ADR-0036). A new endpoint fails this test until its
/// permission and scope are chosen; that is the guard against an endpoint that forgets authorization.
/// </summary>
[Trait("Category", "Api")]
[Collection(CoreApiFactory.Collection)]
public sealed class PanelPermissionCoverageTests
{
    [Fact]
    public void Every_api_endpoint_declares_a_panel_permission()
    {
        using var factory = new CoreApiFactory();
        _ = factory.Services; // starts Core and populates the endpoint table

        var missing = new List<string>();
        foreach (var endpoint in factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var route = endpoint.RoutePattern.RawText;
            if (route is null || (!route.StartsWith("/api/v1", StringComparison.Ordinal) && route != "/healthz"))
            {
                continue;
            }

            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [];
            foreach (var method in methods.Count == 0 ? ["GET"] : methods)
            {
                if (PanelEndpointPolicy.For(method, route) is null)
                {
                    missing.Add($"{method} {route}");
                }
            }
        }

        Assert.True(missing.Count == 0, "Unmapped endpoints:" + Environment.NewLine + string.Join(Environment.NewLine, missing));
    }
}
