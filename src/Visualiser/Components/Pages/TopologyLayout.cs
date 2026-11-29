using System.Globalization;
using AzureArchitecture.Topology;

namespace AzureArchitecture.Visualiser.Components.Pages;

internal sealed record MapNode(string Key, string Name, string Subtitle, string Icon,
    string Badge, string Meta, TopologyResource? Resource = null, string? Group = null)
{
    public bool CanOpen => Group is not null || Resource is not null;
}

internal sealed record MapEdge(string From, string To, Connection[] Links)
{
    public string Style => Links[0].Source == EvidenceSource.Documentation ? "documented" : Links[0].Kind switch
    {
        ConnectionKind.DataFlow => "flow",
        ConnectionKind.Dependency => "dependency",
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
    } : link.Channel).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
}

internal sealed record MapCard(MapNode Node, int Left, int Top, int Height);

internal sealed record MapArrow(MapEdge Edge, string Path, string[] Labels, int Left, int LabelBottom, int Width);

internal sealed class MapLayout
{
    public const int CardWidth = 248;
    private const int Columns = 2;
    private const int Gutter = 180;
    private const int Margin = 24;
    private const int IncomingSpace = 38;
    private const int LabelLineHeight = 14;

    public MapLayout(MapNode[] nodes, MapEdge[] edges)
    {
        var positions = nodes.Select((node, index) => (node.Key, index))
            .ToDictionary(pair => pair.Key, pair => pair.index, StringComparer.OrdinalIgnoreCase);
        var rowEdges = edges.Select((edge, index) => new RoutedEdge(
                edge, positions[edge.From], positions[edge.To], index))
            .ToLookup(route => route.From / Columns);
        var cards = new List<MapCard>(nodes.Length);
        var lanes = new List<Lane>(edges.Length);
        var top = IncomingSpace;

        for (var row = 0; row * Columns < nodes.Length; row++)
        {
            var rowNodes = nodes.Skip(row * Columns).Take(Columns).ToArray();
            var rowHeight = rowNodes.Max(CardHeight);
            for (var column = 0; column < rowNodes.Length; column++)
                cards.Add(new MapCard(rowNodes[column], X(column), top, rowHeight));

            var nextLane = top + rowHeight + 8;
            foreach (var route in rowEdges[row])
            {
                var labels = route.Edge.Labels;
                var width = route.From == route.To ? 176 : 196;
                var height = 10 + labels.Sum(label => TextLines(label, width - 14, 11) * LabelLineHeight);
                lanes.Add(new Lane(route, labels, nextLane + height + 6, width));
                nextLane += height + 16;
            }

            top = nextLane + IncomingSpace;
        }

        Cards = cards.ToArray();
        Arrows = lanes.Select(PositionArrow).ToArray();
        Width = Math.Max(1, Math.Min(nodes.Length, Columns)) * CardWidth
            + (nodes.Length > 1 ? Gutter : 0) + Margin * 2;
        Height = Math.Max(290, top - 12);
    }

    public MapCard[] Cards { get; }
    public MapArrow[] Arrows { get; }
    public int Width { get; }
    public int Height { get; }

    public static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static int X(int column) => Margin + column * (CardWidth + Gutter);

    private static int CardHeight(MapNode node) =>
        90 + 16 * (TextLines(node.Name, CardWidth - 76, 12) - 1)
            + 13 * (TextLines(node.Badge, CardWidth - (node.Meta.Length > 0 ? 100 : 24), 11) - 1);

    // Allow for wide characters and wrapping at words before laying out the arrow lanes.
    private static int TextLines(string value, int width, int size)
    {
        var columns = Math.Max(1, width / size);
        return Math.Max(1, (value.Length + columns - 1) / columns);
    }

    private MapArrow PositionArrow(Lane lane)
    {
        var route = lane.Route;
        var from = Cards[route.From];
        var to = Cards[route.To];
        var spread = route.Index % 5 * 5;
        var startsLeft = route.From % Columns == 0;
        var fromX = from.Left + (startsLeft ? 23 + spread : CardWidth - 23 - spread);
        var fromBottom = from.Top + from.Height;
        int horizontalEnd;
        string tail;

        if (route.From / Columns == route.To / Columns)
        {
            horizontalEnd = to.Left + (startsLeft ? CardWidth - 19 - spread : 19 + spread);
            tail = FormattableString.Invariant($"V {to.Top + to.Height + 5}");
        }
        else
        {
            horizontalEnd = X(0) + CardWidth + Gutter / 2 + (route.Index % 13 - 6) * 8;
            var targetX = to.Left + CardWidth / 2 + (route.Index % 7 - 3) * 8;
            var arrival = to.Top - 12 - route.Index % 5 * 4;
            tail = FormattableString.Invariant($"V {arrival} H {targetX} V {to.Top - 5}");
        }

        var path = FormattableString.Invariant($"M {fromX} {fromBottom} V {lane.Line} H {horizontalEnd} {tail}");
        var left = (fromX + horizontalEnd - lane.Width) / 2;
        return new MapArrow(route.Edge, path, lane.Labels, left, lane.Line - 6, lane.Width);
    }

    private sealed record RoutedEdge(MapEdge Edge, int From, int To, int Index);
    private sealed record Lane(RoutedEdge Route, string[] Labels, int Line, int Width);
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
