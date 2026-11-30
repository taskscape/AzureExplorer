using System.Globalization;
using System.Net;
using System.Text;
using System.Xml.Linq;

namespace AzureArchitecture.Visualiser.Components.Pages;

// Exports the chart as laid out on screen, so a downloaded diagram matches what the reader explored.
internal static class DiagramExport
{
    private static readonly Dictionary<string, string> Colors = new()
    {
        ["dependency"] = "#b7791f", ["flow"] = "#148f6b", ["reference"] = "#71839b", ["documented"] = "#7b52c7", ["access"] = "#2f6fbf",
        ["observed"] = "#0f7c8c", ["removed"] = "#b8403f"
    };

    public static string Mermaid(MapLayout layout)
    {
        var ids = NodeIds(layout);
        var text = new StringBuilder("flowchart TD\n");
        foreach (var card in layout.Cards)
            text.Append(CultureInfo.InvariantCulture,
                $"    {ids[card.Node.Key]}[\"{MermaidText(card.Node.Name)}<br/><small>{MermaidText(card.Node.Subtitle)}</small>\"]\n");
        foreach (var arrow in layout.Arrows)
        {
            var connector = arrow.Edge.Style switch { "flow" => "==>", "dependency" or "observed" => "-->", _ => "-.->" };
            text.Append(CultureInfo.InvariantCulture,
                $"    {ids[arrow.Edge.From]} {connector}|\"{MermaidText(string.Join(" / ", arrow.Labels))}\"| {ids[arrow.Edge.To]}\n");
        }
        return text.ToString();
    }

    public static string Svg(MapLayout layout, string title)
    {
        XNamespace svg = "http://www.w3.org/2000/svg";
        var root = new XElement(svg + "svg",
            new XAttribute("width", layout.Width), new XAttribute("height", layout.Height),
            new XAttribute("viewBox", $"0 0 {layout.Width} {layout.Height}"),
            new XAttribute("font-family", "Segoe UI, Arial, sans-serif"),
            new XElement(svg + "title", title),
            new XElement(svg + "defs", Colors.Select(color => new XElement(svg + "marker",
                new XAttribute("id", "arrow-" + color.Key), new XAttribute("orient", "auto"), new XAttribute("markerWidth", 7),
                new XAttribute("markerHeight", 7), new XAttribute("refX", 5), new XAttribute("refY", 3),
                new XElement(svg + "path", new XAttribute("d", "M0,0 L6,3 L0,6"), new XAttribute("fill", "none"),
                    new XAttribute("stroke", color.Value), new XAttribute("stroke-width", 1.4))))),
            new XElement(svg + "rect", new XAttribute("width", "100%"), new XAttribute("height", "100%"), new XAttribute("fill", "#f6f9fc")));

        foreach (var arrow in layout.Arrows)
        {
            var color = Colors[arrow.Edge.Style];
            var path = new XElement(svg + "path", new XAttribute("d", arrow.Path), new XAttribute("fill", "none"),
                new XAttribute("stroke", color), new XAttribute("stroke-width", 1.5),
                new XAttribute("marker-end", $"url(#arrow-{arrow.Edge.Style})"));
            if (arrow.Edge.Style is "documented" or "reference" or "access" or "removed")
                path.Add(new XAttribute("stroke-dasharray", "5 4"));
            root.Add(path);
        }

        foreach (var arrow in layout.Arrows)
        {
            var lines = arrow.Labels.SelectMany(label => Wrap(label, 28)).ToArray();
            var height = 8 + lines.Length * 14;
            var top = arrow.LabelBottom - height;
            root.Add(new XElement(svg + "rect", new XAttribute("x", arrow.Left), new XAttribute("y", top),
                new XAttribute("width", arrow.Width), new XAttribute("height", height), new XAttribute("rx", 5),
                new XAttribute("fill", "#ffffff"), new XAttribute("stroke", Colors[arrow.Edge.Style])));
            root.Add(Text(svg, arrow.Left + arrow.Width / 2, top + 15, lines, 11, Colors[arrow.Edge.Style], "middle", 600));
        }

        foreach (var card in layout.Cards)
        {
            root.Add(new XElement(svg + "rect", new XAttribute("x", card.Left), new XAttribute("y", card.Top),
                new XAttribute("width", MapLayout.CardWidth), new XAttribute("height", card.Height), new XAttribute("rx", 9),
                new XAttribute("fill", "#ffffff"), new XAttribute("stroke", card.Node.Mark switch
                {
                    NodeMark.Added => "#148f6b", NodeMark.Removed => "#b8403f", NodeMark.Changed => "#9a6512", _ => "#a9bccf"
                }),
                card.Node.Mark == NodeMark.Removed ? new XAttribute("stroke-dasharray", "5 4") : null));
            var name = Wrap(card.Node.Name, 30).ToArray();
            root.Add(Text(svg, card.Left + 14, card.Top + 22, name, 12, "#17283b", "start", 700));
            root.Add(Text(svg, card.Left + 14, card.Top + 24 + name.Length * 16, [card.Node.Subtitle], 10, "#52667f", "start", 400));
            root.Add(Text(svg, card.Left + 14, card.Top + card.Height - 12, [card.Node.Badge], 10, "#3d5068", "start", 400));
            if (card.Node.Footer.Length > 0)
                root.Add(Text(svg, card.Left + MapLayout.CardWidth - 14, card.Top + card.Height - 12, [card.Node.Footer], 10, "#24684f", "end", 600));
        }
        return new XDocument(new XDeclaration("1.0", "utf-8", null), root).ToString();
    }

    public static string DrawIo(MapLayout layout, string title)
    {
        var ids = NodeIds(layout);
        var cells = new List<XElement>
        {
            new("mxCell", new XAttribute("id", "0")),
            new("mxCell", new XAttribute("id", "1"), new XAttribute("parent", "0"))
        };
        cells.AddRange(layout.Cards.Select(card => new XElement("mxCell",
            new XAttribute("id", ids[card.Node.Key]),
            new XAttribute("value", $"<b>{WebUtility.HtmlEncode(card.Node.Name)}</b><br>{WebUtility.HtmlEncode(card.Node.Subtitle)}" +
                $"<br><font color=\"#52667f\">{WebUtility.HtmlEncode(card.Node.Badge)}</font>"),
            new XAttribute("style", "rounded=1;whiteSpace=wrap;html=1;align=left;spacingLeft=10;fillColor=#ffffff;strokeColor=#7f97b2;"),
            new XAttribute("vertex", "1"), new XAttribute("parent", "1"),
            Geometry(card.Left, card.Top, MapLayout.CardWidth, card.Height))));
        cells.AddRange(layout.Arrows.Select((arrow, index) => new XElement("mxCell",
            new XAttribute("id", $"e{index}"),
            new XAttribute("value", WebUtility.HtmlEncode(string.Join(" / ", arrow.Labels))),
            new XAttribute("style", "edgeStyle=orthogonalEdgeStyle;rounded=1;html=1;endArrow=block;endFill=0;labelBackgroundColor=#ffffff;" +
                $"strokeColor={Colors[arrow.Edge.Style]};fontColor={Colors[arrow.Edge.Style]};" +
                (arrow.Edge.Style is "documented" or "reference" or "access" or "removed" ? "dashed=1;" : "")),
            new XAttribute("edge", "1"), new XAttribute("parent", "1"),
            new XAttribute("source", ids[arrow.Edge.From]), new XAttribute("target", ids[arrow.Edge.To]),
            new XElement("mxGeometry", new XAttribute("relative", "1"), new XAttribute("as", "geometry")))));

        var model = new XElement("mxGraphModel", new XAttribute("grid", "1"), new XAttribute("gridSize", "10"),
            new XAttribute("pageWidth", layout.Width), new XAttribute("pageHeight", layout.Height), new XElement("root", cells));
        return new XDocument(new XElement("mxfile", new XAttribute("host", "AzureTopology"),
            new XElement("diagram", new XAttribute("id", "topology"), new XAttribute("name", title), model))).ToString();
    }

    // Spreadsheet applications treat a leading =, +, - or @ as a formula, so such cells are prefixed.
    public static string Csv(IEnumerable<string[]> rows)
    {
        var text = new StringBuilder();
        foreach (var row in rows)
            text.AppendJoin(',', row.Select(cell =>
            {
                var value = cell.Length > 0 && cell[0] is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + cell : cell;
                return value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
            })).Append("\r\n");
        return text.ToString();
    }

    private static Dictionary<string, string> NodeIds(MapLayout layout) => layout.Cards
        .Select((card, index) => (card.Node.Key, Id: $"n{index}")).ToDictionary(pair => pair.Key, pair => pair.Id, StringComparer.OrdinalIgnoreCase);

    private static XElement Geometry(int x, int y, int width, int height) => new("mxGeometry",
        new XAttribute("x", x), new XAttribute("y", y), new XAttribute("width", width), new XAttribute("height", height),
        new XAttribute("as", "geometry"));

    private static XElement Text(XNamespace svg, int x, int y, IEnumerable<string> lines, int size, string color, string anchor, int weight)
    {
        var text = new XElement(svg + "text", new XAttribute("x", x), new XAttribute("y", y), new XAttribute("font-size", size),
            new XAttribute("fill", color), new XAttribute("text-anchor", anchor), new XAttribute("font-weight", weight));
        var first = true;
        foreach (var line in lines)
        {
            text.Add(new XElement(svg + "tspan", new XAttribute("x", x), new XAttribute("dy", first ? 0 : size + 3), line));
            first = false;
        }
        return text;
    }

    private static IEnumerable<string> Wrap(string value, int width)
    {
        var line = new StringBuilder();
        foreach (var word in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            for (var start = 0; start < word.Length; start += width)
            {
                var piece = word.Substring(start, Math.Min(width, word.Length - start));
                if (line.Length > 0 && line.Length + 1 + piece.Length > width)
                {
                    yield return line.ToString();
                    line.Clear();
                }
                line.Append(line.Length > 0 ? " " : "").Append(piece);
            }
        }
        if (line.Length > 0)
            yield return line.ToString();
    }

    private static string MermaidText(string value) => value.Replace("&", "#amp;").Replace("\"", "#quot;")
        .Replace("<", "#lt;").Replace(">", "#gt;").Replace("|", "#124;").Replace("\n", " ");
}
