using AzureArchitecture.Topology;

namespace AzureArchitecture.Visualiser.Components.Explorer;

// How a failure travels along a link.
internal enum TraceLink
{
    // The dependent fails with what it relies on.
    Dependency,
    // The receiver loses its input, and the sender can't deliver: an app writing to a database fails with it.
    Flow,
    // The receiver loses its input, but the sender carries on: monitoring and alerts, messages a broker holds until
    // its receiver is back, and data a store keeps whether or not anyone reads it.
    Notification
}

// The direction rules shared by the chart trace and the dependents count. A dependency arrow points at what is
// relied on, but a data flow points at its receiver.
//
// Impact follows dependencies backwards to their dependents, flows forwards to the receivers that lose their input,
// and flows backwards to the senders that can no longer deliver. A receiver that only lost its input is still
// running, so the trace continues from it only to what it sends on, not to its dependents or its other senders.
//
// Dependencies is the reverse: what a resource depends on, the senders it receives from and the receivers it
// delivers to. It doesn't continue from a sender to that sender's other receivers, or from a receiver to its other
// senders, because the resource relies on neither.
internal sealed class TraceGraph
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    // Services that hold what they're sent while a receiver is away, and stores their readers pull data from.
    private static readonly string[] Holders =
    [
        "Microsoft.ServiceBus/", "Microsoft.EventHub/", "Microsoft.EventGrid/", "Microsoft.Devices/IotHubs", "Microsoft.Storage/",
        "Microsoft.Sql/", "Microsoft.DocumentDB/", "Microsoft.Cache/", "Microsoft.DBforPostgreSQL/", "Microsoft.DBforMySQL/",
        "Microsoft.KeyVault/", "Microsoft.Search/", "Microsoft.AppConfiguration/"
    ];

    // How the trace arrived at a node: at the root or along a dependency, against a flow to a sender, or with a flow
    // to a receiver.
    private enum Arrival { Direct, Upstream, Downstream }

    private readonly ILookup<string, (string Node, TraceLink Link)> forward;
    private readonly ILookup<string, (string Node, TraceLink Link)> backward;

    public TraceGraph(IEnumerable<(string From, string To, TraceLink Link)> edges)
    {
        var list = edges.ToArray();
        forward = list.ToLookup(edge => edge.From, edge => (edge.To, edge.Link), Ids);
        backward = list.ToLookup(edge => edge.To, edge => (edge.From, edge.Link), Ids);
    }

    // How a failure travels along one relationship. Monitoring, governance, brokers and data stores deliver without
    // waiting for the receiver, so a failed receiver doesn't affect them.
    public static TraceLink Classify(Connection link, Func<string, TopologyResource?> find)
    {
        if (link.Kind != ConnectionKind.DataFlow)
            return TraceLink.Dependency;
        var from = find(link.From);
        var to = find(link.To);
        bool Watches(TopologyResource? resource) => resource is not null &&
            (ResourceTypes.IsMonitoring(resource.Type) || ResourceTypes.IsGovernance(resource.Type));
        return Watches(from) || Watches(to) || from is not null && Holds(from.Type) ? TraceLink.Notification : TraceLink.Flow;
    }

    // The strongest rule among the links one chart arrow draws.
    public static TraceLink Classify(IEnumerable<Connection> links, Func<string, TopologyResource?> find)
    {
        var kinds = links.Select(link => Classify(link, find)).ToArray();
        return kinds.Contains(TraceLink.Dependency) ? TraceLink.Dependency
            : kinds.Contains(TraceLink.Flow) ? TraceLink.Flow : TraceLink.Notification;
    }

    public static bool Holds(string type) =>
        Holders.Any(prefix => type.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
        type.Contains("broker", StringComparison.OrdinalIgnoreCase);

    // The distance in steps from the root to every node the trace reaches, including the root itself.
    public Dictionary<string, int> Distances(string root, TraceMode mode, int? depth = null)
    {
        var distance = new Dictionary<string, int>(Ids) { [root] = 0 };
        var seen = new HashSet<(string, Arrival)>(new ArrivalComparer()) { (root, Arrival.Direct) };
        var queue = new Queue<(string Node, Arrival Arrival, int Steps)>([(root, Arrival.Direct, 0)]);
        var limit = depth ?? int.MaxValue;
        while (queue.Count > 0)
        {
            var (key, arrival, steps) = queue.Dequeue();
            if (steps >= limit)
                continue;
            foreach (var (neighbour, next) in Steps(key, arrival, mode))
            {
                if (!seen.Add((neighbour, next)))
                    continue;
                distance[neighbour] = Math.Min(distance.GetValueOrDefault(neighbour, int.MaxValue), steps + 1);
                queue.Enqueue((neighbour, next, steps + 1));
            }
        }
        return distance;
    }

    private IEnumerable<(string Node, Arrival Arrival)> Steps(string key, Arrival arrival, TraceMode mode)
    {
        IEnumerable<(string, Arrival)> Along(IEnumerable<(string Node, TraceLink Link)> edges, Func<TraceLink, bool> follow, Arrival next) =>
            edges.Where(edge => follow(edge.Link)).Select(edge => (edge.Node, next));

        switch (mode)
        {
            case TraceMode.Impact:
                // A receiver that only lost its input is still running: what it sends on stops, nothing else.
                var starved = Along(forward[key], link => link != TraceLink.Dependency, Arrival.Downstream);
                return arrival == Arrival.Downstream ? starved
                    : starved.Concat(Along(backward[key], link => link == TraceLink.Dependency, Arrival.Direct))
                        .Concat(Along(backward[key], link => link == TraceLink.Flow, Arrival.Upstream));
            case TraceMode.Dependencies:
                var relied = Along(forward[key], link => link == TraceLink.Dependency, Arrival.Direct);
                if (arrival != Arrival.Upstream)
                    relied = relied.Concat(Along(forward[key], link => link == TraceLink.Flow, Arrival.Downstream));
                if (arrival != Arrival.Downstream)
                    relied = relied.Concat(Along(backward[key], link => link != TraceLink.Dependency, Arrival.Upstream));
                return relied;
            default:
                return backward[key].Concat(forward[key]).Select(edge => (edge.Node, Arrival.Direct));
        }
    }

    private sealed class ArrivalComparer : IEqualityComparer<(string Node, Arrival Arrival)>
    {
        public bool Equals((string Node, Arrival Arrival) left, (string Node, Arrival Arrival) right) =>
            left.Arrival == right.Arrival && Ids.Equals(left.Node, right.Node);

        public int GetHashCode((string Node, Arrival Arrival) value) => HashCode.Combine(Ids.GetHashCode(value.Node), value.Arrival);
    }
}
