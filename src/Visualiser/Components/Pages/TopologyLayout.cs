using System.Globalization;
using AzureArchitecture.Topology;

namespace AzureArchitecture.Visualiser.Components.Pages;

internal sealed record MapNode(string Key, string Name, string Subtitle, string Icon,
    string Badge, string Meta, AzureResource? Resource = null, string? Group = null)
{
    public bool CanOpen => Group is not null || Resource is not null;
}

internal sealed record MapEdge(string From, string To, Connection[] Links)
{
    public string Style => Links.Any(link => link.Source == EvidenceSource.Azure)
        ? Links.Any(link => link.Kind == ConnectionKind.DataFlow) ? "flow" : "azure"
        : "documented";
}

internal sealed record MapLayout(MapNode[] Nodes, MapEdge[] Edges)
{
    public const int CardWidth = 212;
    public const int CardHeight = 86;
    private const int Columns = 3;
    private const int HorizontalStep = 254;
    private const int VerticalStep = 139;
    public int Width => 746;
    public int Height => Math.Max(418, 78 + (Nodes.Length + Columns - 1) / Columns * VerticalStep);
    public int X(int index) => 12 + index % Columns * HorizontalStep;
    public int Y(int index) => 26 + index / Columns * VerticalStep;

    public string Path(int from, int to, int offset)
    {
        var stagger = offset % 4 * 5;
        var x1 = X(from);
        var y1 = Y(from);
        var x2 = X(to);
        var y2 = Y(to);

        if (from == to)
        {
            var right = x1 + CardWidth;
            return FormattableString.Invariant($"M {right} {y1 + 36} C {right + 38} {y1 + 36}, {right + 38} {y1 + 70}, {right + 4} {y1 + 70}");
        }

        if (from / Columns == to / Columns && Math.Abs(from - to) == 1)
        {
            var rightward = to > from;
            var start = rightward ? x1 + CardWidth : x1;
            var end = rightward ? x2 - 3 : x2 + CardWidth + 3;
            return FormattableString.Invariant($"M {start} {y1 + 33 + stagger} L {end} {y2 + 33 + stagger}");
        }

        var sourceX = x1 + 105 + stagger;
        var targetX = x2 + 96 - stagger;
        var startY = y1 + CardHeight;
        var laneY = startY + 13 + stagger;
        if (from / Columns == to / Columns)
            return FormattableString.Invariant($"M {sourceX} {startY} V {laneY} H {targetX} V {startY + 3}");

        var columnLane = x2 - 15 + stagger;
        var endY = y2 - 15 - stagger;
        return FormattableString.Invariant($"M {sourceX} {startY} V {laneY} H {columnLane} V {endY} H {targetX} V {y2 - 3}");
    }

    public string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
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
