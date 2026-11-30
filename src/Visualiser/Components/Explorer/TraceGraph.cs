namespace AzureArchitecture.Visualiser.Components.Explorer;

// The direction rules shared by the chart trace and the dependents count. A dependency arrow points at what is
// relied on, but a data flow points at its receiver. Impact therefore follows dependencies backwards to their
// dependents and flows forwards to their receivers.
internal sealed class TraceGraph
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private readonly ILookup<string, (string Node, bool Flow)> forward;
    private readonly ILookup<string, (string Node, bool Flow)> backward;

    public TraceGraph(IEnumerable<(string From, string To, bool Flow)> edges)
    {
        var list = edges.ToArray();
        forward = list.ToLookup(edge => edge.From, edge => (edge.To, edge.Flow), Ids);
        backward = list.ToLookup(edge => edge.To, edge => (edge.From, edge.Flow), Ids);
    }

    // The distance in steps from the root to every node the trace reaches, including the root itself.
    public Dictionary<string, int> Distances(string root, TraceMode mode, int? depth = null)
    {
        var distance = new Dictionary<string, int>(Ids) { [root] = 0 };
        var queue = new Queue<string>([root]);
        var limit = depth ?? int.MaxValue;
        while (queue.Count > 0)
        {
            var key = queue.Dequeue();
            if (distance[key] >= limit)
                continue;
            var next = mode switch
            {
                TraceMode.Impact => backward[key].Where(edge => !edge.Flow).Concat(forward[key].Where(edge => edge.Flow)),
                TraceMode.Dependencies => forward[key].Where(edge => !edge.Flow).Concat(backward[key].Where(edge => edge.Flow)),
                _ => backward[key].Concat(forward[key])
            };
            foreach (var (neighbour, _) in next)
            {
                if (distance.TryAdd(neighbour, distance[key] + 1))
                    queue.Enqueue(neighbour);
            }
        }
        return distance;
    }
}
