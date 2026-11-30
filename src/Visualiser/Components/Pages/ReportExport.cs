using System.Globalization;
using System.Net;
using System.Text;
using System.Xml.Linq;
using AzureArchitecture.Topology;
using AzureArchitecture.Visualiser.Components.Explorer;

namespace AzureArchitecture.Visualiser.Components.Pages;

// A single HTML file to share the review with people who don't run the visualiser: the overview chart, security,
// resilience, cleanup, the selected comparison and documentation drift. Every value is encoded and the file runs no
// script, and its content security policy forbids scripts even if one slipped through.
internal static class ReportExport
{
    private const int TopDependents = 20;
    private const int RecentChanges = 50;
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    private const string Style = """
        :root { color-scheme: light; --ink: #17283b; --muted: #52667f; --line: #d5dfea; --soft: #f4f7fb; --red: #b8403f; --amber: #9a6512; --green: #148f6b; }
        * { box-sizing: border-box; }
        body { margin: 0; font: 14px/1.5 "Segoe UI", system-ui, -apple-system, sans-serif; color: var(--ink); background: #fff; }
        main { max-width: 1180px; margin: 0 auto; padding: 32px 28px 48px; }
        h1 { margin: 2px 0 6px; font-size: 28px; }
        h2 { margin: 36px 0 10px; padding-bottom: 6px; border-bottom: 2px solid var(--line); font-size: 20px; }
        h3 { margin: 22px 0 8px; font-size: 15px; }
        p { margin: 6px 0; }
        .eyebrow { margin: 0; color: var(--green); font-size: 12px; font-weight: 700; letter-spacing: .06em; text-transform: uppercase; }
        .meta, .note { color: var(--muted); font-size: 13px; }
        nav { margin: 18px 0 0; display: flex; flex-wrap: wrap; gap: 6px 16px; font-size: 13px; }
        nav a { color: var(--green); }
        .metrics { display: grid; grid-template-columns: repeat(auto-fill, minmax(150px, 1fr)); gap: 10px; margin: 20px 0 0; }
        .metric { padding: 10px 12px; border: 1px solid var(--line); border-radius: 8px; background: var(--soft); }
        .metric strong { display: block; font-size: 20px; }
        .metric span { color: var(--muted); font-size: 12px; }
        .chips { display: flex; flex-wrap: wrap; gap: 6px; margin: 8px 0; }
        .chip, .badge { display: inline-block; padding: 0 8px; border: 1px solid currentColor; border-radius: 9px; font-size: 12px; font-weight: 650; white-space: nowrap; }
        .badge { font-size: 11px; }
        .red { color: var(--red); } .amber { color: var(--amber); } .green { color: var(--green); } .grey { color: var(--muted); }
        table { width: 100%; margin: 6px 0 4px; border-collapse: collapse; font-size: 13px; }
        th, td { padding: 6px 8px; border-bottom: 1px solid var(--line); text-align: left; vertical-align: top; }
        th { background: var(--soft); font-size: 12px; color: var(--muted); }
        .number { display: block; text-align: right; font-variant-numeric: tabular-nums; white-space: nowrap; }
        .detail { color: var(--muted); font-size: 12px; }
        .id { color: var(--muted); font-size: 11px; overflow-wrap: anywhere; }
        figure { margin: 8px 0; padding: 8px; border: 1px solid var(--line); border-radius: 8px; overflow: auto; }
        figure svg { max-width: 100%; height: auto; }
        footer { margin-top: 40px; padding-top: 12px; border-top: 1px solid var(--line); color: var(--muted); font-size: 12px; }
        @media print { main { max-width: none; padding: 0; } h2 { break-after: avoid; } tr, figure { break-inside: avoid; } nav { display: none; } }
        """;

    public static string Html(TopologyIndex index, MapLayout overview, DateTimeOffset generated)
    {
        var snapshot = index.Snapshot ?? throw new InvalidOperationException("A report needs a captured snapshot.");
        var html = new StringBuilder();
        var sections = new List<(string Id, string Title)>();
        void Section(string id, string title)
        {
            sections.Add((id, title));
            html.Append(CultureInfo.InvariantCulture, $"<section id=\"{id}\"><h2>{E(title)}</h2>");
        }

        var inventory = snapshot.Resources.Where(resource => !resource.External).ToArray();
        var serious = index.Security.Findings.Count(finding => finding.Severity != FindingSeverity.Low);

        // Overview chart.
        if (overview.Cards.Length > 0)
        {
            Section("overview", "Overview");
            html.Append("<p class=\"note\">Resource groups and documented groups with the relationships between them.</p><figure>")
                .Append(XDocument.Parse(DiagramExport.Svg(overview, "Overview")).Root!.ToString(SaveOptions.DisableFormatting))
                .Append("</figure></section>");
        }

        // Security.
        Section("security", "Security");
        var review = index.Security;
        html.Append("<div class=\"chips\">")
            .Append(Chip($"{review.Count(Exposure.Public)} public", "red")).Append(Chip($"{review.Count(Exposure.Restricted)} restricted", "amber"))
            .Append(Chip($"{review.Count(Exposure.Private)} private", "green"))
            .Append(Chip($"{inventory.Length - review.Count(Exposure.Public) - review.Count(Exposure.Restricted) - review.Count(Exposure.Private)} not determined", "grey"))
            .Append("</div><p class=\"note\">Exposure comes from captured network settings, public IP addresses and internet entry points. IP rules, service endpoints and application-level controls are not evaluated.</p>");
        html.Append("<h3>Findings</h3>");
        Table(html, review.Findings.Length == 0 ? "No findings in the captured settings." : null, ["Severity", "Resource", "Finding"],
            review.Findings.Select(finding => new[] { Severity(finding.Severity), Resource(index, finding.ResourceId), Titled(finding.Title, finding.Detail) }));
        html.Append("<h3>Defender for Cloud and Azure Advisor</h3>");
        Recommendations(html, index, snapshot, "Security", "Defender for Cloud and Azure Advisor report no security recommendations.");
        var reachable = inventory.Where(resource => review.ExposureOf(resource.Id) is Exposure.Public or Exposure.Restricted)
            .OrderByDescending(resource => review.ExposureOf(resource.Id)).ThenBy(resource => resource.Name, Ids).ToArray();
        if (reachable.Length > 0)
        {
            html.Append("<h3>Reachable from public networks</h3>");
            Table(html, null, ["Resource", "Exposure", "Why", "Group"], reachable.Select(resource => new[]
            {
                Resource(index, resource.Id), Badge(Labels.Exposure(review.ExposureOf(resource.Id)), review.ExposureOf(resource.Id) == Exposure.Public ? "red" : "amber"),
                E(review.ExposureReason(resource.Id) ?? ""), E(index.GroupTitle(index.GroupKey(resource)))
            }));
        }
        html.Append("</section>");

        // Resilience.
        Section("resilience", "Resilience");
        var levels = inventory.GroupBy(resource => index.ResilienceOf(resource).Level).ToDictionary(group => group.Key, group => group.Count());
        html.Append("<div class=\"chips\">")
            .Append(Chip($"{levels.GetValueOrDefault(ZoneResilience.ZoneRedundant)} zone-redundant", "green"))
            .Append(Chip($"{levels.GetValueOrDefault(ZoneResilience.SingleZone)} in a single zone", "amber"))
            .Append(Chip($"{levels.GetValueOrDefault(ZoneResilience.NotZoneRedundant)} not zone-redundant", "red"))
            .Append(Chip($"{levels.GetValueOrDefault(ZoneResilience.Unknown)} not determined", "grey"))
            .Append(Chip($"{levels.GetValueOrDefault(ZoneResilience.NotApplicable)} not applicable", "grey"))
            .Append("</div><p class=\"note\">Dependents counts the resources affected if one fails: those that depend on it, send it data or receive its data, directly or through others.</p>");
        html.Append("<h3>Depended on without zone redundancy</h3>");
        Table(html, index.AtRisk.Length == 0 ? "No resource that others depend on was found in a single zone or without zone redundancy." : null,
            ["Resource", "Zone resilience", "Dependents", "Group"], index.AtRisk.Select(resource => new[]
            {
                Resource(index, resource.Id), Resilience(index, resource), Number(index.Dependents(resource.Id)), E(index.GroupTitle(index.GroupKey(resource)))
            }));
        var ranked = index.Resources.Where(resource => index.IsRoot(resource.Id) && !index.IsGovernance(resource) && index.Dependents(resource.Id) > 0)
            .OrderByDescending(resource => index.Dependents(resource.Id)).ThenBy(resource => resource.Name, Ids).Take(TopDependents).ToArray();
        html.Append("<h3>Most depended-on resources</h3>");
        Table(html, ranked.Length == 0 ? "No relationships between resources were found." : null, ["Resource", "Dependents", "Zone resilience", "Group"],
            ranked.Select(resource => new[]
            {
                Resource(index, resource.Id), Number(index.Dependents(resource.Id)), resource.External ? "" : Resilience(index, resource),
                E(index.GroupTitle(index.GroupKey(resource)))
            }));
        if (index.Recommendations.Any(item => item.Category == "HighAvailability"))
        {
            html.Append("<h3>Azure Advisor reliability recommendations</h3>");
            Recommendations(html, index, snapshot, "HighAvailability", "");
        }
        html.Append("</section>");

        // Cleanup.
        Section("cleanup", "Cleanup");
        var unused = index.Unused.OrderByDescending(entry => index.CostAmount(entry.ResourceId)).ThenBy(entry => entry.Title, StringComparer.Ordinal).ToArray();
        html.Append("<p class=\"note\">A resource counts as unused when no captured Azure relationship connects it to anything that would use it. A capture with incomplete collections can make a used resource look unused, so check each one before deleting it.</p>");
        html.Append("<h3>Resources nothing uses</h3>");
        Table(html, unused.Length == 0 ? "No unused resources were found." : null,
            index.Costs is null ? ["Resource", "Why", "Group"] : ["Resource", "Why", "Cost", "Group"],
            unused.Select(entry =>
            {
                var resource = index.Find(entry.ResourceId)!;
                var cells = new List<string> { Resource(index, resource.Id), Titled(entry.Title, entry.Detail) };
                if (index.Costs is not null)
                    cells.Add($"<span class=\"number\">{E(index.TotalCost(resource.Id) ?? "")}</span>");
                cells.Add(E(index.GroupTitle(index.GroupKey(resource))));
                return cells.ToArray();
            }));
        if (index.EmptyGroups is { Length: > 0 } empty)
        {
            html.Append("<h3>Empty resource groups</h3>");
            Table(html, null, ["Resource group", "Location", "Subscription"],
                empty.Select(group => new[] { E(group.Name), E(group.Location), E(index.SubscriptionName(group.SubscriptionId)) }));
        }
        html.Append("<h3>Azure Advisor cost recommendations</h3>");
        Recommendations(html, index, snapshot, "Cost", "Azure Advisor has no cost recommendations.");
        if (index.Recommendations.Where(item => item.Category is "OperationalExcellence" or "Performance" or "Other").ToArray() is { Length: > 0 } other)
        {
            html.Append("<h3>Other Azure Advisor recommendations</h3>");
            Table(html, null, ["Impact", "Resource", "Recommendation", "Category"], other.Select(item => new[]
            {
                Severity(item.Severity), Resource(index, item.ResourceId), Titled(item.Title, item.Action), E(Labels.Category(item.Category))
            }));
        }
        html.Append("</section>");

        // Changes since the compared capture.
        if (index.Diff is { } diff && index.Baseline is { } baseline)
        {
            Section("changes", "Changes");
            html.Append(CultureInfo.InvariantCulture, $"<p class=\"meta\">Since the capture of {E(Time(baseline.CapturedAt))}.</p><div class=\"chips\">")
                .Append(Chip($"{diff.Added.Length} added", "green")).Append(Chip($"{diff.Removed.Length} removed", "red"))
                .Append(Chip($"{diff.Changed.Length} changed", "amber")).Append(Chip($"{diff.AddedLinks.Length} new link(s)", "green"))
                .Append(Chip($"{diff.RemovedLinks.Length} removed link(s)", "red")).Append("</div>");
            if (diff.Uncompared is { IsEmpty: false } uncompared)
            {
                html.Append("<p class=\"meta\">").Append(E(Labels.NotCompared(uncompared, index.SecurityChanges?.NotCompared ?? 0))).Append("</p><ul>");
                foreach (var reason in uncompared.Reasons)
                    html.Append("<li>").Append(E(reason)).Append("</li>");
                html.Append("</ul>");
            }
            if (index.SecurityChanges is { IsEmpty: false } security)
            {
                html.Append("<h3>Security changes</h3>");
                Table(html, null, ["Change", "Resource", "Detail"],
                    security.Exposed.Select(change => new[] { Badge("Now public", "red"), Resource(index, change.Resource.Id), E(change.Before is { } before ? $"Was {Labels.Exposure(before).ToLowerInvariant()}" : "Added") })
                    .Concat(security.Closed.Select(change => new[] { Badge("No longer public", "green"), Resource(index, change.Resource.Id), E(change.After is { } after ? $"Now {Labels.Exposure(after).ToLowerInvariant()}" : "Removed") }))
                    .Concat(security.NewFindings.Select(finding => new[] { Badge($"New · {finding.Severity}", Color(finding.Severity)), Resource(index, finding.ResourceId), Titled(finding.Title, finding.Detail) }))
                    .Concat(security.NewRecommendations.Select(item => new[] { Badge($"New · {item.Severity}", Color(item.Severity)), Resource(index, item.ResourceId), Titled(item.Title, Labels.Source(item.Source)) }))
                    .Concat(security.ResolvedFindings.Select(finding => new[] { Badge("Resolved", "green"), Resource(index, finding.ResourceId), Titled(finding.Title, finding.Detail) }))
                    .Concat(security.ResolvedRecommendations.Select(item => new[] { Badge("Resolved", "green"), Resource(index, item.ResourceId), Titled(item.Title, Labels.Source(item.Source)) })));
            }
            var attributed = snapshot.ChangeLog is not null;
            string[] Headers(params string[] headers) => attributed ? [.. headers, "By"] : headers;
            string[] Row(string id, params string[] cells) => attributed ? [.. cells, E(Labels.Actors(index.ChangesSinceBaseline(id)))] : cells;
            if (diff.Added.Length > 0)
            {
                html.Append("<h3>Added resources</h3>");
                Table(html, null, Headers("Resource", "Type", "Group"), diff.Added.Select(resource =>
                    Row(resource.Id, Resource(index, resource.Id), E(resource.Type), E(GroupName(resource)))));
            }
            if (diff.Removed.Length > 0)
            {
                html.Append("<h3>Removed resources</h3>");
                Table(html, null, Headers("Resource", "Type", "Group"), diff.Removed.Select(resource =>
                    Row(resource.Id, E(resource.Name), E(resource.Type), E(GroupName(resource)))));
            }
            if (diff.Changed.Length > 0)
            {
                html.Append("<h3>Changed resources</h3>");
                Table(html, null, Headers("Resource", "Change"), diff.Changed.Select(change =>
                    Row(change.After.Id, Resource(index, change.After.Id), E(Labels.ChangeText(change)))));
            }
            foreach (var (heading, links) in new[] { ("New relationships", diff.AddedLinks), ("Removed relationships", diff.RemovedLinks) })
            {
                if (links.Length == 0)
                    continue;
                html.Append(CultureInfo.InvariantCulture, $"<h3>{E(heading)}</h3>");
                Table(html, null, ["Kind", "Relationship", "Between"], links.Select(link => new[]
                    { E(Labels.Kind(link)), E(link.Channel), E($"{index.Name(link.From)} → {index.Name(link.To)}") }));
            }
            html.Append("</section>");
        }

        if (snapshot.ChangeLog is { } log && log.Records.Where(record => !record.BySystem).Take(RecentChanges).ToArray() is { Length: > 0 } recent)
        {
            Section("history", "Azure change history");
            html.Append(CultureInfo.InvariantCulture, $"<p class=\"note\">The newest changes made by people and applications since {E(Time(log.From))}.</p>");
            Table(html, null, ["When", "Resource", "Change", "By", "Properties"], recent.Select(record => new[]
            {
                E(Time(record.ChangedAt)), index.Find(record.ResourceId) is not null ? Resource(index, record.ResourceId) : E(index.Name(record.ResourceId)),
                E(record.ChangeType), E(Labels.Actor(record)), $"<span class=\"detail\">{E(string.Join(", ", record.Properties))}</span>"
            }));
            html.Append("</section>");
        }

        // Documentation drift, when documents were analysed and are shown.
        if (index.ShowDocumentation && index.State.Analysed && index.State.Documents.Length > 0)
        {
            var drift = index.Drift;
            Section("drift", "Documentation drift");
            html.Append("<div class=\"chips\">").Append(Chip($"{drift.Confirmed.Length} confirmed by Azure", "green"))
                .Append(Chip($"{drift.Unconfirmed.Length} without Azure evidence", "red"))
                .Append(Chip($"{drift.UndocumentedFlows.Length} undocumented data path(s), calls and access", "amber"))
                .Append(Chip($"{drift.Coverage}% of resources mentioned", "grey")).Append("</div>")
                .Append(index.Snapshot?.Telemetry is null
                    ? "<p class=\"note\">Azure configuration cannot show application-level calls, so a documented link without Azure evidence is a question to check, not necessarily an error.</p>"
                    : "<p class=\"note\">Calls that Application Insights observed confirm application-level links too. A documented link without Azure evidence may be called rarely, by an app without Application Insights or under another name, so it is a question to check, not necessarily an error.</p>");
            if (drift.Unconfirmed.Length > 0)
            {
                html.Append("<h3>Documented without Azure evidence</h3>");
                Table(html, null, ["Relationship", "Between", "Document"], drift.Unconfirmed.Select(entry => new[]
                {
                    Titled(Labels.Kind(entry.Documented), entry.Documented.Channel),
                    E($"{index.Name(entry.Documented.From)} → {index.Name(entry.Documented.To)}"), E(entry.Documented.Document ?? "")
                }));
            }
            if (drift.UndocumentedFlows.Length > 0)
            {
                html.Append("<h3>Azure data paths, observed calls and access missing from the documentation</h3>");
                Table(html, null, ["Relationship", "Between"], drift.UndocumentedFlows.Select(link => new[]
                {
                    Titled(Labels.Kind(link), link.Calls is { } calls ? $"{link.Channel} · {Labels.Calls(calls)}" : link.Channel),
                    E($"{index.Name(link.From)} → {index.Name(link.To)}")
                }));
            }
            if (drift.Unmentioned.Length > 0)
            {
                html.Append("<h3>Resources not mentioned in the documentation</h3>");
                Table(html, null, ["Resource", "Type", "Group"], drift.Unmentioned.Select(resource => new[]
                    { Resource(index, resource.Id), E(resource.Type), E(index.GroupTitle(index.GroupKey(resource))) }));
            }
            html.Append("</section>");
        }

        if (snapshot.Notices.Length > 0)
        {
            Section("notices", "Capture notices");
            html.Append("<p class=\"note\">Parts of the capture that could not be read completely. Findings that depend on them may be incomplete.</p><ul>");
            foreach (var notice in snapshot.Notices)
                html.Append(CultureInfo.InvariantCulture, $"<li>{E(notice)}</li>");
            html.Append("</ul></section>");
        }

        // The page around the sections, with a summary and a table of contents.
        var page = new StringBuilder();
        page.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">")
            .Append("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; img-src data:\">")
            .Append(CultureInfo.InvariantCulture, $"<title>Azure topology report · {E(snapshot.Title)}</title><style>{Style}</style></head><body><main><header>")
            .Append("<p class=\"eyebrow\">Azure topology report</p>")
            .Append(CultureInfo.InvariantCulture, $"<h1>{E(snapshot.Title)}</h1>")
            .Append(CultureInfo.InvariantCulture, $"<p class=\"meta\">Captured {E(Time(snapshot.CapturedAt))} · generated {E(Time(generated))}</p>")
            .Append(CultureInfo.InvariantCulture, $"<p class=\"meta\">{E(snapshot.Subscriptions.Length == 1 ? "Subscription" : "Subscriptions")}: {E(string.Join(", ", snapshot.Subscriptions.Select(subscription => $"{subscription.Name} ({subscription.Id})")))}</p>");
        if (index.Baseline is { } compared)
            page.Append(CultureInfo.InvariantCulture, $"<p class=\"meta\">Changes are compared with the capture of {E(Time(compared.CapturedAt))}.</p>");
        if (!index.ShowDocumentation && index.State.Documents.Length > 0)
            page.Append("<p class=\"meta\">Documented groups, systems and relationships are left out.</p>");
        page.Append("<div class=\"metrics\">")
            .Append(Metric(inventory.Length, "Azure resources")).Append(Metric(index.GroupCount, index.GroupBy is null ? "Resource groups" : "Tag groups"))
            .Append(Metric(index.RelationshipCount, "Relationships")).Append(Metric(review.Count(Exposure.Public), "Reachable from the internet"))
            .Append(Metric(serious, "High and medium findings")).Append(Metric(index.AtRisk.Length, "Depended on without zone redundancy"))
            .Append(Metric(index.Unused.Length, "Unused resources"));
        if (index.TotalCostLabel is { } cost && index.Costs is { } period)
            page.Append(CultureInfo.InvariantCulture,
                $"<div class=\"metric\"><strong>{E(cost)}</strong><span>Cost, {period.To.DayNumber - period.From.DayNumber + 1} days to {E(period.To.ToString("d MMM yyyy", CultureInfo.InvariantCulture))}</span></div>");
        page.Append("</div><nav aria-label=\"Contents\">");
        foreach (var (id, title) in sections)
            page.Append(CultureInfo.InvariantCulture, $"<a href=\"#{id}\">{E(title)}</a>");
        page.Append("</nav></header>").Append(html)
            .Append("<footer>Generated by Azure Topology from the captured Azure configuration")
            .Append(index.ShowDocumentation && index.State.Analysed ? " and the analysed documentation" : "")
            .Append(". It names resources, resource IDs and subscriptions")
            .Append(snapshot.ChangeLog is not null ? ", and the people and applications that changed them" : "")
            .Append(", so share it only with people allowed to see them.</footer></main></body></html>");
        return page.ToString();
    }

    private static void Recommendations(StringBuilder html, TopologyIndex index, AzureSnapshot snapshot, string category, string none)
    {
        if (snapshot.Recommendations is null)
        {
            html.Append("<p class=\"note\">This capture doesn't include Defender for Cloud or Azure Advisor recommendations.</p>");
            return;
        }
        var items = index.Recommendations.Where(item => item.Category == category).ToArray();
        Table(html, items.Length == 0 ? none : null, ["Severity", "Resource", "Recommendation", "Source"], items.Select(item => new[]
        {
            Severity(item.Severity), Resource(index, item.ResourceId), Titled(item.Title, item.Action), E(Labels.Savings(item) ?? Labels.Source(item.Source))
        }));
    }

    // A table of cells that are already encoded, or a note when there are no rows.
    private static void Table(StringBuilder html, string? empty, string[] headers, IEnumerable<string[]> rows)
    {
        var list = rows.ToArray();
        if (list.Length == 0)
        {
            if (!string.IsNullOrEmpty(empty))
                html.Append(CultureInfo.InvariantCulture, $"<p class=\"note\">{E(empty)}</p>");
            return;
        }
        html.Append("<table><thead><tr>");
        foreach (var header in headers)
            html.Append(CultureInfo.InvariantCulture, $"<th>{E(header)}</th>");
        html.Append("</tr></thead><tbody>");
        foreach (var row in list)
        {
            html.Append("<tr>");
            foreach (var cell in row)
                html.Append("<td>").Append(cell).Append("</td>");
            html.Append("</tr>");
        }
        html.Append("</tbody></table>");
    }

    private static string Resource(TopologyIndex index, string id)
    {
        var name = ArmScope.TryParseScope(id, out var subscription, out var group) ? group ?? index.SubscriptionName(subscription) : index.Name(id);
        return $"<strong>{E(name)}</strong><div class=\"id\">{E(id)}</div>";
    }

    private static string Resilience(TopologyIndex index, TopologyResource resource)
    {
        var (level, reason) = index.ResilienceOf(resource);
        var color = level switch { ZoneResilience.ZoneRedundant => "green", ZoneResilience.SingleZone => "amber", ZoneResilience.NotZoneRedundant => "red", _ => "grey" };
        return Badge(Labels.Resilience(level), color) + $"<div class=\"detail\">{E(reason)}</div>";
    }

    private static string Titled(string title, string? detail) =>
        $"<strong>{E(title)}</strong>" + (string.IsNullOrEmpty(detail) ? "" : $"<div class=\"detail\">{E(detail)}</div>");

    private static string Severity(FindingSeverity severity) => Badge(severity.ToString(), Color(severity));

    private static string Color(FindingSeverity severity) => severity switch { FindingSeverity.High => "red", FindingSeverity.Medium => "amber", _ => "grey" };

    private static string Badge(string text, string color) => $"<span class=\"badge {color}\">{E(text)}</span>";

    private static string Chip(string text, string color) => $"<span class=\"chip {color}\">{E(text)}</span>";

    private static string Metric(int value, string label) =>
        $"<div class=\"metric\"><strong>{value.ToString("N0", CultureInfo.InvariantCulture)}</strong><span>{E(label)}</span></div>";

    private static string Number(int value) => $"<span class=\"number\">{value.ToString(CultureInfo.InvariantCulture)}</span>";

    private static string GroupName(TopologyResource resource) => resource.Group.Length > 0 ? resource.Group : "Subscription scope";

    // Shared reports use UTC, so readers in other time zones see the same time.
    private static string Time(DateTimeOffset value) => value.UtcDateTime.ToString("d MMM yyyy, HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private static string E(string value) => WebUtility.HtmlEncode(value);
}
