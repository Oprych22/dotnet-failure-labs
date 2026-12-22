using Yarp.ReverseProxy.Configuration;

namespace Lab.Gateway;

/// Where each path goes. Every route needs a signed-in caller ("default" policy); the most specific path wins.
public static class Routes
{
    public static readonly RouteConfig[] All =
    [
        Route("approve", "/payments/{id}/approve", "approvals"),
        Route("whoami", "/whoami", "approvals"),
        Route("payments", "/payments/{**rest}", "payments"),
    ];

    public static readonly ClusterConfig[] Clusters =
    [
        Cluster("payments", "http://payments:8080"),
        Cluster("approvals", "http://approvals:8080"),
    ];

    private static RouteConfig Route(string id, string path, string cluster) => new()
    {
        RouteId = id,
        ClusterId = cluster,
        AuthorizationPolicy = "default",
        Match = new RouteMatch { Path = path },
    };

    private static ClusterConfig Cluster(string id, string address) => new()
    {
        ClusterId = id,
        Destinations = new Dictionary<string, DestinationConfig> { ["d1"] = new() { Address = address } },
    };
}
