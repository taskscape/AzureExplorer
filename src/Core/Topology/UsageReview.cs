namespace AzureArchitecture.Topology;

public static class ResourceTypes
{
    // Access control, policy, budgets, diagnostic settings and network watchers. They govern resources rather
    // than forming part of the architecture.
    private static readonly string[] Governance =
    [
        "Microsoft.Authorization/", "Microsoft.Insights/diagnosticSettings", "Microsoft.Consumption/", "Microsoft.Network/networkWatchers",
        "Microsoft.Security/", "Microsoft.PolicyInsights/", "Microsoft.Management/"
    ];

    // Alerts, dashboards and other monitoring that watches a resource without using it.
    private static readonly string[] Monitoring =
        ["Microsoft.Insights/", "Microsoft.AlertsManagement/", "Microsoft.Portal/dashboards", "Microsoft.Dashboard/"];

    public static bool IsGovernance(string type) => Governance.Any(prefix => type.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    public static bool IsMonitoring(string type) => Monitoring.Any(prefix => type.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
}

public sealed record UnusedResource(string ResourceId, string Title, string Detail);

// Finds resources that nothing in the captured configuration uses: a disk no virtual machine holds, an App Service
// plan without apps, a network interface without a machine. Use comes only from Azure relationships, so a
// capture with incomplete collections can make a used resource look unused.
public static class UsageReview
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    private static readonly string[] NetworkPlumbing =
    [
        "Microsoft.Network/virtualNetworks", "Microsoft.Network/networkSecurityGroups", "Microsoft.Network/applicationSecurityGroups",
        "Microsoft.Network/publicIPAddresses", "Microsoft.Network/publicIPPrefixes", "Microsoft.Network/loadBalancers",
        "Microsoft.Network/applicationGateways", "Microsoft.Network/routeTables", "Microsoft.Network/natGateways",
        "Microsoft.Network/ddosProtectionPlans", "Microsoft.Network/networkInterfaces"
    ];

    // For each resource type: what it is called when unused, why, and which resources count as using it.
    private static readonly (string Type, string Title, string Detail, Func<string, bool> UsedBy)[] Rules =
    [
        ("Microsoft.Compute/disks", "Unattached managed disk", "No virtual machine uses this disk, but its storage is billed.",
            type => Is(type, "Microsoft.Compute/virtualMachine")),
        ("Microsoft.Web/serverfarms", "App Service plan without apps", "No app runs on this plan, but the plan is billed while it exists.",
            type => Is(type, "Microsoft.Web/sites")),
        ("Microsoft.App/managedEnvironments", "Container Apps environment without apps", "No container app or job runs in this environment.",
            type => Is(type, "Microsoft.App/containerApps") || Is(type, "Microsoft.App/jobs")),
        ("Microsoft.Network/publicIPAddresses", "Unassociated public IP address",
            "No network interface, load balancer, gateway or other service uses this address, but a Standard address is billed.",
            type => !Is(type, "Microsoft.Network/publicIPPrefixes") && !Is(type, "Microsoft.Network/ddosProtectionPlans")),
        ("Microsoft.Network/networkInterfaces", "Detached network interface", "No virtual machine, private endpoint or other service uses this interface.",
            type => !NetworkPlumbing.Any(prefix => Is(type, prefix))),
        ("Microsoft.Network/networkSecurityGroups", "Unassociated network security group", "It filters no subnet or network interface.",
            type => Is(type, "Microsoft.Network/virtualNetworks/subnets") || Is(type, "Microsoft.Network/networkInterfaces")),
        ("Microsoft.Network/routeTables", "Unassociated route table", "No subnet uses its routes.",
            type => Is(type, "Microsoft.Network/virtualNetworks/subnets"))
    ];

    public static UnusedResource[] Analyse(IReadOnlyCollection<TopologyResource> resources, IReadOnlyCollection<Connection> connections)
    {
        var byId = resources.DistinctBy(resource => resource.Id, Ids).ToDictionary(resource => resource.Id, Ids);
        string RootOf(string id)
        {
            var cursor = byId.GetValueOrDefault(id);
            if (cursor is null)
                return id;
            while (cursor.ParentId is { } parent && byId.TryGetValue(parent, out var next))
                cursor = next;
            return cursor.Id;
        }

        // Every resource that a link connects to a candidate or one of its child resources, except governance,
        // monitoring and identity access, which describe a resource without using it. Observed calls count as use.
        var users = new Dictionary<string, List<string>>(Ids);
        var managed = new HashSet<string>(Ids);
        foreach (var link in connections.Where(link => link.Source != EvidenceSource.Documentation && link.Kind != ConnectionKind.Access))
        {
            if (link.Evidence.Equals("managedBy", StringComparison.OrdinalIgnoreCase))
                managed.Add(RootOf(link.From));
            foreach (var (near, far) in new[] { (link.From, link.To), (link.To, link.From) })
            {
                var root = RootOf(near);
                if (Ids.Equals(root, RootOf(far)) || byId.GetValueOrDefault(far) is not { } other ||
                    ResourceTypes.IsGovernance(other.Type) || ResourceTypes.IsMonitoring(other.Type))
                    continue;
                (users.TryGetValue(root, out var list) ? list : users[root] = []).Add(other.Type);
            }
        }

        var unused = new List<UnusedResource>();
        foreach (var resource in byId.Values.Where(resource => !resource.External && !managed.Contains(resource.Id)))
        {
            foreach (var rule in Rules.Where(rule => Ids.Equals(rule.Type, resource.Type)))
            {
                if (!users.GetValueOrDefault(resource.Id, []).Any(rule.UsedBy))
                    unused.Add(new UnusedResource(resource.Id, rule.Title, rule.Detail));
            }
        }
        return unused.OrderBy(entry => entry.Title, StringComparer.Ordinal).ThenBy(entry => byId[entry.ResourceId].Name, Ids).ToArray();
    }

    // Resource groups that contain no captured resource.
    public static ResourceGroup[] EmptyGroups(AzureSnapshot snapshot)
    {
        var occupied = snapshot.Resources.Where(resource => !resource.External && resource.Group.Length > 0)
            .Select(resource => ArmScope.ResourceGroupKey(resource.SubscriptionId, resource.Group)).ToHashSet(Ids);
        return snapshot.Groups.Where(group => !occupied.Contains(group.Key)).OrderBy(group => group.Name, Ids).ToArray();
    }

    private static bool Is(string type, string prefix) => type.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
}
