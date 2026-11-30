using System.Globalization;
using System.Xml.Linq;
using AzureArchitecture.Topology;
using AzureArchitecture.Visualiser.Components.Pages;

namespace AzureArchitecture.Tests;

public sealed class LayoutTests
{
    [Theory]
    [InlineData(1, 1, 0)]
    [InlineData(2, 2, 1)]
    [InlineData(3, 7, 9)]
    [InlineData(4, 12, 4)]
    [InlineData(5, 30, 45)]
    [InlineData(6, 60, 25)]
    [InlineData(7, 60, 90, 8)]
    [InlineData(8, 45, 70, 5)]
    [InlineData(9, 120, 160, 0, true)]
    public void Places_cards_apart_and_routes_every_arrow_from_its_source_to_its_target_around_other_cards(int seed, int nodeCount,
        int edgeCount, int columns = 0, bool fit = false)
    {
        var (nodes, edges) = Graph(seed, nodeCount, edgeCount);

        var layout = fit ? MapLayout.Fit(nodes, edges) : columns > 0 ? new MapLayout(nodes, edges, columns) : new MapLayout(nodes, edges);

        Assert.Equal(nodeCount, layout.Cards.Length);
        Assert.Equal(edges.Length, layout.Arrows.Length);
        var cards = layout.Cards.ToDictionary(card => card.Node.Key);
        foreach (var card in layout.Cards)
        {
            Assert.InRange(card.Left, 0, layout.Width - MapLayout.CardWidth);
            Assert.InRange(card.Top, 0, layout.Height - card.Height);
            Assert.All(layout.Cards.Where(other => other != card), other => Assert.False(Overlaps(card, other)));
        }

        foreach (var arrow in layout.Arrows)
        {
            var points = Points(arrow.Path);
            var (source, target) = (cards[arrow.Edge.From], cards[arrow.Edge.To]);
            Assert.Equal(source.Top + source.Height, points[0].Y);
            Assert.InRange(points[0].X, source.Left + 1, source.Left + MapLayout.CardWidth - 1);
            var end = points[^1];
            Assert.InRange(end.X, target.Left + 1, target.Left + MapLayout.CardWidth - 1);
            Assert.True(end.Y == target.Top - 5 || end.Y == target.Top + target.Height + 5, $"Arrow {arrow.Path} must stop beside its target.");
            Assert.InRange(arrow.Left, 0, layout.Width - arrow.Width);
            for (var index = 1; index < points.Length; index++)
            {
                var (from, to) = (points[index - 1], points[index]);
                Assert.True(from.X == to.X || from.Y == to.Y, "Arrows are drawn with horizontal and vertical segments.");
                Assert.All(layout.Cards, card => Assert.False(Crosses(from, to, card), $"Arrow {arrow.Path} crosses {card.Node.Key}."));
            }
        }
    }

    [Fact]
    public void Ranks_dependents_above_their_dependencies_and_compacts_unlinked_cards()
    {
        var nodes = new[] { "api", "queue", "worker", "database", "alone-1", "alone-2", "alone-3", "alone-4" }.Select(Node).ToArray();
        MapEdge Link(string from, string to) => new(from, to, [new Connection(from, to, ConnectionKind.Dependency, "uses", EvidenceSource.Azure, "e")]);
        var layout = new MapLayout(nodes, [Link("api", "queue"), Link("worker", "queue"), Link("worker", "database")]);
        var top = layout.Cards.ToDictionary(card => card.Node.Key, card => card.Top);

        Assert.True(top["api"] < top["queue"]);
        Assert.Equal(top["api"], top["worker"]);
        Assert.Equal(top["queue"], top["database"]);
        Assert.True(top["alone-1"] > top["queue"]);
        Assert.Equal(3, layout.Columns);
        Assert.Equal(2, layout.Cards.Where(card => card.Node.Key.StartsWith("alone", StringComparison.Ordinal)).Select(card => card.Top).Distinct().Count());
    }

    [Fact]
    public void Shares_departure_lanes_between_arrows_whose_runs_do_not_overlap()
    {
        // Two independent pairs in separate columns: both arrows leave the first row and can share one lane.
        var nodes = new[] { "a", "b", "c", "d" }.Select(Node).ToArray();
        MapEdge Link(string from, string to) => new(from, to, [new Connection(from, to, ConnectionKind.Dependency, "uses", EvidenceSource.Azure, "e")]);
        var layout = new MapLayout(nodes, [Link("a", "c"), Link("b", "d")], 4);

        var lanes = layout.Arrows.Select(arrow => Points(arrow.Path)[1].Y).Distinct().ToArray();
        Assert.Single(lanes);
        Assert.All(layout.Arrows, arrow => Assert.Equal(lanes[0] - 6, arrow.LabelBottom));
        var labels = layout.Arrows.OrderBy(arrow => arrow.Left).ToArray();
        Assert.True(labels[0].Left + labels[0].Width < labels[1].Left, "Labels on a shared lane must not overlap.");
    }

    [Fact]
    public void Fits_a_large_chart_with_more_columns_than_the_default_without_making_it_taller()
    {
        var (nodes, edges) = Graph(11, 80, 110);

        var fitted = MapLayout.Fit(nodes, edges);
        var standard = new MapLayout(nodes, edges);

        Assert.InRange(fitted.Columns, 3, 8);
        Assert.True(Math.Max(fitted.Width / 2.0, fitted.Height) <= Math.Max(standard.Width / 2.0, standard.Height));
        Assert.Equal(nodes.Length, fitted.Cards.Length);
    }

    [Fact]
    public void Exports_the_laid_out_chart_as_valid_svg_drawio_mermaid_and_csv()
    {
        var (nodes, edges) = Graph(7, 9, 12);
        nodes[0] = nodes[0] with { Name = "orders <api> & \"routing\"" };
        var layout = new MapLayout(nodes, edges);

        var svg = XDocument.Parse(DiagramExport.Svg(layout, "Northstar"));
        XNamespace ns = "http://www.w3.org/2000/svg";
        Assert.Equal(ns + "svg", svg.Root!.Name);
        Assert.Equal(edges.Length, svg.Descendants(ns + "path").Count(path => path.Attribute("marker-end") is not null));
        Assert.Contains(svg.Descendants(ns + "tspan"), span => span.Value == "orders <api> & \"routing\"");

        var drawio = XDocument.Parse(DiagramExport.DrawIo(layout, "Northstar"));
        var cells = drawio.Descendants("mxCell").ToArray();
        Assert.Equal(nodes.Length, cells.Count(cell => (string?)cell.Attribute("vertex") == "1"));
        Assert.All(cells.Where(cell => (string?)cell.Attribute("edge") == "1"), edge =>
            Assert.Contains(cells, cell => (string?)cell.Attribute("id") == (string?)edge.Attribute("target")));

        var mermaid = DiagramExport.Mermaid(layout).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("flowchart TD", mermaid[0]);
        Assert.Equal(1 + nodes.Length + edges.Length, mermaid.Length);
        Assert.Contains(mermaid, line => line.Contains("orders #lt;api#gt; #amp; #quot;routing#quot;", StringComparison.Ordinal));

        Assert.Equal("Name,Note\r\n\"a,b\",'=SUM(A1)\r\n\"say \"\"hi\"\"\",'-1\r\n",
            DiagramExport.Csv([["Name", "Note"], ["a,b", "=SUM(A1)"], ["say \"hi\"", "-1"]]));
    }

    private static (MapNode[] Nodes, MapEdge[] Edges) Graph(int seed, int nodeCount, int edgeCount)
    {
        var random = new Random(seed);
        var nodes = Enumerable.Range(0, nodeCount)
            .Select(index => Node($"n{index}") with { Name = $"Resource {index} " + new string('x', random.Next(0, 50)) }).ToArray();
        var kinds = Enum.GetValues<ConnectionKind>();
        var edges = Enumerable.Range(0, edgeCount).Select(index =>
            {
                var (from, to) = ($"n{random.Next(nodeCount)}", $"n{random.Next(nodeCount)}");
                return new MapEdge(from, to, [new Connection(from, to, kinds[index % kinds.Length], $"label {index} " +
                    new string('y', random.Next(0, 60)), EvidenceSource.Azure, "evidence")]);
            })
            .DistinctBy(edge => (edge.From, edge.To)).ToArray();
        return (nodes, edges);
    }

    private static MapNode Node(string key) => new(key, key, "Microsoft.Test/things", "resource", "rg-test", "");

    private static bool Overlaps(MapCard first, MapCard second) =>
        first.Left < second.Left + MapLayout.CardWidth && second.Left < first.Left + MapLayout.CardWidth &&
        first.Top < second.Top + second.Height && second.Top < first.Top + first.Height;

    // True when a segment enters the interior of a card. Touching an edge where an arrow starts is allowed.
    private static bool Crosses((int X, int Y) from, (int X, int Y) to, MapCard card)
    {
        var (left, right) = (Math.Min(from.X, to.X), Math.Max(from.X, to.X));
        var (top, bottom) = (Math.Min(from.Y, to.Y), Math.Max(from.Y, to.Y));
        return left < card.Left + MapLayout.CardWidth && right > card.Left && top < card.Top + card.Height && bottom > card.Top;
    }

    private static (int X, int Y)[] Points(string path)
    {
        var tokens = path.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("M", tokens[0]);
        var points = new List<(int X, int Y)> { (Parse(tokens[1]), Parse(tokens[2])) };
        for (var index = 3; index < tokens.Length; index += 2)
        {
            var value = Parse(tokens[index + 1]);
            points.Add(tokens[index] switch
            {
                "H" => (value, points[^1].Y),
                "V" => (points[^1].X, value),
                var command => throw new InvalidDataException($"Unexpected path command {command}.")
            });
        }
        return points.ToArray();
    }

    private static int Parse(string value) => int.Parse(value, CultureInfo.InvariantCulture);
}
