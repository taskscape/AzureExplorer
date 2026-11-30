using System.Globalization;
using AzureArchitecture.Topology;

namespace AzureArchitecture.Visualiser.Components.Pages;

internal enum NodeMark { None, Added, Changed, Removed }

internal sealed record MapNode(string Key, string Name, string Subtitle, string Icon,
    string Badge, string Meta, TopologyResource? Resource = null, string? Group = null, NodeMark Mark = NodeMark.None,
    bool Exposed = false)
{
    public bool CanOpen => Mark != NodeMark.Removed && (Group is not null || Resource is not null);
    public bool Added => Mark == NodeMark.Added;

    // The status shown in the card footer in place of its detail while a comparison is selected.
    public string Footer => Mark switch
    {
        NodeMark.Added => "New",
        NodeMark.Changed => "Changed",
        NodeMark.Removed => "Removed",
        _ => Meta
    };
}

internal sealed record MapEdge(string From, string To, Connection[] Links, bool Removed = false)
{
    public string Style => Removed ? "removed" : Links[0].Source == EvidenceSource.Documentation ? "documented"
        : Links[0].Source == EvidenceSource.Telemetry ? "observed" : Links[0].Kind switch
    {
        ConnectionKind.DataFlow => "flow",
        ConnectionKind.Dependency => "dependency",
        ConnectionKind.Access => "access",
        _ => "reference"
    };

    public string[] Labels => Links.Select(link => link.Kind == ConnectionKind.Reference ? link.Evidence switch
    {
        "properties.scope[]" => "Alert scope reference",
        "properties.lenses[].parts[].metadata.inputs[].value" => "Dashboard tile input reference",
        "properties.lenses[].parts[].metadata.inputs[].value.chart.metrics[].resourceMetadata.id" =>
            "Dashboard metric source reference",
        "properties.lenses[].parts[].metadata.inputs[].value.chart.openBladeOnClick.destinationBlade.parameters.id" =>
            "Dashboard drill-down reference",
        _ => link.Channel
    } : link.Calls is { } calls ? $"{link.Channel} · {calls.Calls.ToString("N0", CultureInfo.CurrentCulture)}" : link.Channel)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
}

internal sealed record MapCard(MapNode Node, int Left, int Top, int Height);

internal sealed record MapArrow(MapEdge Edge, string Path, string[] Labels, int Left, int LabelBottom, int Width);

// A layered layout. Linked cards are ranked so arrows run downwards from dependent to dependency, ordered to
// reduce crossings, and wrapped at three to eight columns depending on the size of the chart, or more for a chart of
// over a hundred cards. Unlinked cards
// follow in a compact grid. Every arrow leaves its source from the bottom on its own labelled lane in the gap
// below, uses the gutters between columns to pass other rows, and enters its target from the top, or from the
// bottom when the target is not lower down.
internal sealed class MapLayout
{
    public const int CardWidth = 248;
    private const int MinColumns = 3;
    private const int MaxColumns = 8;
    private const int MaxWideColumns = 40;
    private const int WideChart = 100;
    private static readonly int[] WideColumns = [10, 12, 14, 16, 20, 24, 28, 32, 36, 40];
    private const int Gutter = 150;
    private const int SideChannel = 70;
    private const int Margin = 24;
    private const int TopSpace = 30;
    private const int LabelWidth = 190;
    private const int LabelLineHeight = 14;
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    // Larger charts use more columns, up to eight, so they grow in both directions instead of only downwards.
    public MapLayout(MapNode[] nodes, MapEdge[] edges, int? columns = null)
    {
        var maxColumns = Math.Clamp(columns ?? (int)Math.Ceiling(Math.Sqrt(nodes.Length / 2.0)), MinColumns,
            columns is null ? MaxColumns : MaxWideColumns);
        var index = new Dictionary<string, int>(Ids);
        for (var position = 0; position < nodes.Length; position++)
            index.TryAdd(nodes[position].Key, position);
        var routes = edges.Select((edge, position) => new Route(edge, index[edge.From], index[edge.To], position)).ToArray();
        var (rows, columnOf, columnCount) = Arrange(nodes.Length, routes, maxColumns);

        var rowOf = new int[nodes.Length];
        for (var row = 0; row < rows.Count; row++)
            foreach (var node in rows[row])
                rowOf[node] = row;

        Columns = columnCount;
        Width = Margin * 2 + columnCount * CardWidth + (columnCount - 1) * Gutter + (columnCount == 1 && routes.Length > 0 ? SideChannel : 0);

        // Ports: arrows leave and enter cards at evenly spaced points, ordered by the far end to limit crossings.
        var ports = new Dictionary<(int Route, bool Source), int>();
        for (var node = 0; node < nodes.Length; node++)
        {
            var below = routes.Where(route => route.From == node).Select(route => (Route: route, Source: true,
                    Far: X(columnOf[route.To])))
                .Concat(routes.Where(route => route.To == node && rowOf[route.From] >= rowOf[node])
                    .Select(route => (Route: route, Source: false, Far: X(columnOf[route.From]))))
                .OrderBy(entry => entry.Far).ThenBy(entry => entry.Route.Index).ToArray();
            var above = routes.Where(route => route.To == node && rowOf[route.From] < rowOf[node])
                .Select(route => (Route: route, Source: false, Far: X(columnOf[route.From])))
                .OrderBy(entry => entry.Far).ThenBy(entry => entry.Route.Index).ToArray();
            foreach (var side in new[] { below, above })
            {
                for (var slot = 0; slot < side.Length; slot++)
                    ports[(side[slot].Route.Index, side[slot].Source)] = X(columnOf[node]) + 16 +
                        (int)((CardWidth - 32) * (slot + 0.5) / side.Length);
            }
        }

        // The horizontal run of each arrow along its departure lane, and the label centred on it.
        var runs = routes.ToDictionary(route => route.Index, route =>
        {
            var (fromRow, toRow) = (rowOf[route.From], rowOf[route.To]);
            var startX = ports[(route.Index, true)];
            var endX = ports[(route.Index, false)];
            var direct = toRow == fromRow + 1 || toRow == fromRow;
            var turn = direct ? endX : GutterX(columnOf[route.From], columnOf[route.To], route.Index);
            var left = Math.Clamp((startX + turn) / 2 - LabelWidth / 2, 4, Math.Max(4, Width - LabelWidth - 4));
            return new Run(startX, endX, turn, direct, left,
                Math.Min(Math.Min(startX, turn), left) - 10, Math.Max(Math.Max(startX, turn), left + LabelWidth) + 10);
        });

        // Lanes: arrows leaving a row share a labelled departure lane in the gap below it when neither their runs
        // nor their labels overlap. An arrow that must travel through a gutter also gets a thin arrival lane.
        var departures = new List<Route>[rows.Count];
        var arrivals = new List<Route>[rows.Count];
        for (var row = 0; row < rows.Count; row++)
            (departures[row], arrivals[row]) = ([], []);
        foreach (var route in routes)
        {
            var (from, to) = (rowOf[route.From], rowOf[route.To]);
            departures[from].Add(route);
            if (to > from + 1)
                arrivals[to - 1].Add(route);
            else if (to < from)
                arrivals[to].Add(route);
        }

        var cards = new MapCard?[nodes.Length];
        var departureLane = new Dictionary<int, int>();
        var arrivalLane = new Dictionary<int, int>();
        var top = TopSpace;
        for (var row = 0; row < rows.Count; row++)
        {
            var height = rows[row].Max(node => CardHeight(nodes[node]));
            foreach (var node in rows[row])
                cards[node] = new MapCard(nodes[node], X(columnOf[node]), top, height);

            var lanes = new List<Lane>();
            foreach (var route in departures[row].OrderBy(route => columnOf[route.From]).ThenBy(route => columnOf[route.To]))
            {
                var run = runs[route.Index];
                var lane = lanes.FirstOrDefault(lane => lane.Spans.All(span => span.To < run.From || run.To < span.From));
                if (lane is null)
                    lanes.Add(lane = new Lane());
                lane.Spans.Add((run.From, run.To));
                lane.Routes.Add(route.Index);
                lane.Height = Math.Max(lane.Height, LabelHeight(route.Edge.Labels));
            }

            var cursor = top + height + 12;
            foreach (var lane in lanes)
            {
                var y = cursor + lane.Height + 6;
                foreach (var route in lane.Routes)
                    departureLane[route] = y;
                cursor = y + 10;
            }
            foreach (var route in arrivals[row].OrderBy(route => columnOf[route.To]))
            {
                arrivalLane[route.Index] = cursor + 4;
                cursor = arrivalLane[route.Index] + 8;
            }
            top = cursor + 22;
        }

        Cards = cards.Select(card => card!).ToArray();
        Height = Math.Max(290, top + Margin - 22);

        Arrows = routes.Select(route =>
        {
            var (source, target) = (Cards[route.From], Cards[route.To]);
            var run = runs[route.Index];
            var lane = departureLane[route.Index];
            var end = rowOf[route.To] > rowOf[route.From] ? target.Top - 5 : target.Top + target.Height + 5;
            var path = run.Direct
                ? Invariant($"M {run.StartX} {source.Top + source.Height} V {lane} H {run.EndX} V {end}")
                : Invariant($"M {run.StartX} {source.Top + source.Height} V {lane} H {run.Turn} V {arrivalLane[route.Index]} H {run.EndX} V {end}");
            return new MapArrow(route.Edge, path, route.Edge.Labels, run.Left, lane - 6, LabelWidth);
        }).ToArray();
    }

    // Lays out a larger chart with each column count from three to eight and keeps the one that fits a panel of
    // the given width-to-height ratio at the largest scale. Arrow lanes make height hard to predict, so measuring
    // beats a formula. Small charts keep the default. A chart of over a hundred cards also tries wider layouts, so
    // it grows sideways rather than into a strip that can't be fitted to the screen.
    public static MapLayout Fit(MapNode[] nodes, MapEdge[] edges, double aspect = 2)
    {
        if (nodes.Length <= 12)
            return new MapLayout(nodes, edges);
        var widest = nodes.Length > WideChart
            ? Math.Clamp((int)Math.Ceiling(Math.Sqrt(nodes.Length * aspect)), MaxColumns, MaxWideColumns) : MaxColumns;
        var candidates = Enumerable.Range(MinColumns, MaxColumns - MinColumns + 1).Concat(WideColumns.TakeWhile(columns => columns <= widest));
        MapLayout? best = null;
        var bestSize = double.MaxValue;
        foreach (var columns in candidates)
        {
            var candidate = new MapLayout(nodes, edges, columns);
            var size = Math.Max(candidate.Width / aspect, candidate.Height);
            if (size < bestSize * .97)
                (best, bestSize) = (candidate, size);
            if (candidate.Columns < columns)
                break;
        }
        return best!;
    }

    public MapCard[] Cards { get; }
    public MapArrow[] Arrows { get; }
    public int Width { get; }
    public int Height { get; }
    public int Columns { get; }

    public static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static string Invariant(FormattableString value) => FormattableString.Invariant(value);

    private static int X(int column) => Margin + column * (CardWidth + Gutter);

    // A vertical run between rows uses the gutter beside the source column, on the side facing the target.
    private int GutterX(int sourceColumn, int targetColumn, int index)
    {
        var spread = (index % 9 - 4) * 7;
        if (Columns == 1)
            return X(0) + CardWidth + SideChannel / 2 + spread / 2;
        var gutter = sourceColumn < targetColumn ? sourceColumn
            : sourceColumn > targetColumn ? sourceColumn - 1
            : sourceColumn < Columns - 1 ? sourceColumn : sourceColumn - 1;
        return X(gutter) + CardWidth + Gutter / 2 + spread;
    }

    private static (List<int[]> Rows, int[] ColumnOf, int Columns) Arrange(int count, Route[] routes, int maxColumns)
    {
        var successors = new List<int>[count];
        var predecessors = new List<int>[count];
        var forward = new List<int>[count];
        for (var node = 0; node < count; node++)
            (successors[node], predecessors[node], forward[node]) = ([], [], []);
        var linked = new bool[count];
        foreach (var route in routes.Where(route => route.From != route.To))
        {
            linked[route.From] = linked[route.To] = true;
            successors[route.From].Add(route.To);
            predecessors[route.To].Add(route.From);
        }

        // Break cycles with an iterative depth-first search. Edges back into the active path do not rank nodes.
        var state = new byte[count];
        for (var start = 0; start < count; start++)
        {
            if (!linked[start] || state[start] != 0)
                continue;
            var stack = new Stack<(int Node, int Next)>();
            stack.Push((start, 0));
            state[start] = 1;
            while (stack.Count > 0)
            {
                var (node, next) = stack.Pop();
                if (next == successors[node].Count)
                {
                    state[node] = 2;
                    continue;
                }
                stack.Push((node, next + 1));
                var child = successors[node][next];
                if (state[child] == 1)
                    continue;
                forward[node].Add(child);
                if (state[child] == 0)
                {
                    state[child] = 1;
                    stack.Push((child, 0));
                }
            }
        }

        // Longest-path ranking, then sources move down beside their nearest successor to shorten arrows.
        var indegree = new int[count];
        foreach (var children in forward)
            foreach (var child in children)
                indegree[child]++;
        var hasParent = indegree.Select(value => value > 0).ToArray();
        var rank = new int[count];
        var order = new List<int>();
        var queue = new Queue<int>(Enumerable.Range(0, count).Where(node => linked[node] && indegree[node] == 0));
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            order.Add(node);
            foreach (var child in forward[node])
            {
                rank[child] = Math.Max(rank[child], rank[node] + 1);
                if (--indegree[child] == 0)
                    queue.Enqueue(child);
            }
        }
        for (var position = order.Count - 1; position >= 0; position--)
        {
            var node = order[position];
            if (!hasParent[node] && forward[node].Count > 0)
                rank[node] = forward[node].Min(child => rank[child]) - 1;
        }

        var layers = Enumerable.Range(0, count).Where(node => linked[node]).GroupBy(node => rank[node])
            .OrderBy(layer => layer.Key).Select(layer => layer.ToList()).ToList();
        var place = new double[count];
        void Renumber(List<int> layer)
        {
            for (var position = 0; position < layer.Count; position++)
                place[layer[position]] = position;
        }
        layers.ForEach(Renumber);

        // Barycentric sweeps order each layer by the average place of its neighbours in the adjacent direction.
        for (var sweep = 0; sweep < 6; sweep++)
        {
            for (var layer = 1; layer < layers.Count; layer++)
                Reorder(layers[layer], node => rank[node], below: false);
            for (var layer = layers.Count - 2; layer >= 0; layer--)
                Reorder(layers[layer], node => rank[node], below: true);
        }

        void Reorder(List<int> layer, Func<int, int> rankOf, bool below)
        {
            var current = rankOf(layer[0]);
            var keys = layer.ToDictionary(node => node, node =>
            {
                var neighbours = successors[node].Concat(predecessors[node])
                    .Where(other => linked[other] && (below ? rankOf(other) > current : rankOf(other) < current)).ToArray();
                return neighbours.Length == 0 ? place[node] : neighbours.Average(other => place[other]);
            });
            var sorted = layer.OrderBy(node => keys[node]).ThenBy(node => place[node]).ToList();
            layer.Clear();
            layer.AddRange(sorted);
            Renumber(layer);
        }

        var isolated = Enumerable.Range(0, count).Where(node => !linked[node]).ToArray();
        var columns = Math.Clamp(Math.Max(layers.Count == 0 ? 0 : layers.Max(layer => layer.Count), isolated.Length), 1, maxColumns);
        var rows = layers.SelectMany(layer => layer.Chunk(columns)).ToList();
        var columnOf = new int[count];
        var placed = new bool[count];
        foreach (var row in rows)
        {
            var desired = row.Select((node, slot) =>
            {
                var neighbours = successors[node].Concat(predecessors[node]).Where(other => placed[other]).ToArray();
                return neighbours.Length == 0 ? (columns - row.Length) / 2 + slot
                    : (int)Math.Round(neighbours.Average(other => columnOf[other]), MidpointRounding.AwayFromZero);
            }).ToArray();
            for (var slot = 0; slot < row.Length; slot++)
                desired[slot] = Math.Clamp(desired[slot], slot, columns - row.Length + slot);
            for (var slot = 1; slot < row.Length; slot++)
                desired[slot] = Math.Max(desired[slot], desired[slot - 1] + 1);
            for (var slot = row.Length - 2; slot >= 0; slot--)
                desired[slot] = Math.Min(desired[slot], desired[slot + 1] - 1);
            for (var slot = 0; slot < row.Length; slot++)
                (columnOf[row[slot]], placed[row[slot]]) = (desired[slot], true);
        }

        foreach (var row in isolated.Chunk(columns))
        {
            rows.Add(row);
            for (var slot = 0; slot < row.Length; slot++)
                columnOf[row[slot]] = slot;
        }
        return (rows, columnOf, columns);
    }

    private static int CardHeight(MapNode node) =>
        90 + 16 * (TextLines(node.Name, CardWidth - 76, 12) - 1)
            + 13 * (TextLines(node.Badge, CardWidth - (node.Meta.Length > 0 ? 100 : 24), 11) - 1);

    private static int LabelHeight(string[] labels) => 10 + labels.Sum(label => TextLines(label, LabelWidth - 14, 11) * LabelLineHeight);

    // Allow for wide characters and wrapping at words before laying out the arrow lanes.
    private static int TextLines(string value, int width, int size)
    {
        var columns = Math.Max(1, width / size);
        return Math.Max(1, (value.Length + columns - 1) / columns);
    }

    private sealed record Route(MapEdge Edge, int From, int To, int Index);

    private sealed record Run(int StartX, int EndX, int Turn, bool Direct, int Left, int From, int To);

    private sealed class Lane
    {
        public List<(int From, int To)> Spans { get; } = [];
        public List<int> Routes { get; } = [];
        public int Height { get; set; }
    }
}

internal static class ResourceIcon
{
    public static string For(string type)
    {
        type = type.ToLowerInvariant();
        if (type.Contains("vault") || type.Contains("identity")) return "shield";
        if (type.Contains("insights") || type.Contains("monitor") || type.Contains("alert")) return "pulse";
        if (type.Contains("network") || type.Contains("cdn")) return "network";
        if (type.Contains("storage") || type.Contains("database") || type.Contains("documentdb") || type.Contains("sql")) return "database";
        if (type.Contains("communication") || type.Contains("servicebus") || type.Contains("eventhub")) return "message";
        if (type.Contains("cognitive") || type.Contains("machinelearning")) return "spark";
        if (type.Contains("search")) return "search";
        return "resource";
    }
}
