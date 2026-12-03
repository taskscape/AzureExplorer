# Azure Topology

Azure Topology is a local .NET 10 solution with a C# collector and a Blazor Server visualiser. The collector reads one or more Azure subscriptions, or every subscription below a management group, with your Azure CLI sign-in. It uses the CLI's default subscription unless you name others. The visualiser reads the collector's file, keeps a history of earlier captures and adds optional architecture documentation.

Beyond the map, the visualiser answers these questions:

- **What breaks if this changes?** Trace what depends on a resource, what it relies on, or its nearest neighbours.
- **Which apps actually call what?** With Application Insights calls turned on, the map shows the databases, queues, storage and APIs each app called, with how often and how many calls failed.
- **What is reachable from the internet?** The security review lists exposed resources, settings that weaken security, and Defender for Cloud and Azure Advisor security recommendations.
- **What would a zone outage take down?** Resilience ranks resources by how many others depend on them and flags those in a single zone or without zone redundancy.
- **What are we paying for that nothing uses?** Cleanup lists unattached disks, App Service plans without apps and other unused resources with their cost, empty resource groups and Advisor cost recommendations.
- **Does the documentation match Azure?** Documentation drift lists documented links that Azure doesn't show, Azure links nobody documented, and resources no document mentions.
- **What changed, when, and who changed it?** Compare captures, with additions, setting changes and removals marked on the charts, the security changes between them, and with change history turned on, who made each change.
- **What does it cost?** With cost collection turned on, cards, groups and the inventory show actual cost.
- **How do I share it?** **Download report** saves the review as a single HTML file that opens in any browser. For a team, the visualiser can be hosted behind Microsoft Entra ID sign-in.

The solution has four projects:

- `src/Core` holds the snapshot model, file handling, capture history and comparison, and the Azure collector. The other projects reference it.
- `src/Collector` is the command-line collector.
- `src/Visualiser` is the Blazor Server application.
- `tests/AzureArchitecture.Tests` is the xUnit and Playwright suite.

## Run locally

Install the .NET 10 SDK and Azure CLI. Sign in with an identity that can read the subscriptions. Check the target before collecting.

~~~powershell
az account list --query "[].{subscription:name, default:isDefault}" --output table
dotnet build AzureArchitecture.sln
~~~

From the repository root, run the collector in one terminal. Omit `--watch 60` for a single capture. The next capture starts 60 seconds after the preceding attempt finishes.

~~~powershell
dotnet run --project src/Collector -- --output data/snapshot.json --watch 60
~~~

| Collector option | Default | Purpose |
| --- | --- | --- |
| `--subscription <id or name>` | CLI default | Subscription to capture. Repeat the option to capture several into one snapshot. |
| `--management-group <id>` | none | Capture every enabled subscription below this management group. With `--subscription`, only the named ones among them. |
| `--tag-keys <keys>` | See below | Comma-separated tag keys to capture, `*` for every tag, or `none` |
| `--history <count>` | `100` | Earlier captures to keep for comparison. `0` disables the history. |
| `--cost-days <0–365>` | `0` | Collect actual cost per resource for this many complete days. `0` skips cost collection. |
| `--change-days <0–14>` | `0` | Keep this many days of Azure change history, naming who changed each resource. `0` skips it. |
| `--telemetry-days <0–30>` | `0` | Read this many days of the calls Application Insights recorded between resources. `0` skips them. |
| `--parallelism <1–16>` | `6` | Concurrent Azure requests |
| `--transport <http\|cli>` | `http` | `http` calls Azure Resource Manager directly with a token from Azure CLI. `cli` starts Azure CLI for every request. |
| `--watch <seconds>` | single capture | Repeat the capture after this pause, at least 15 seconds |
| `--timeout <1–240>` | `30` | Minutes a capture may take, retries included, before it stops without saving |
| `--log-level <level>` | `warning` | `trace`, `debug`, `information`, `warning`, `error` or `none`. See [Logs and exit codes](#logs-and-exit-codes). |
| `--log-format <text\|json>` | `text` | `json` writes one JSON object per log line, for CI and log collectors |

Run the visualiser in another terminal. Open [Azure Topology](http://localhost:5164/).

~~~powershell
dotnet run --project src/Visualiser --no-launch-profile
~~~

The browser refreshes when the snapshot changes. The capture time is shown in the sidebar. If a later capture is unavailable or invalid, the visualiser keeps the last usable capture in memory and shows its status. The collector writes successful captures atomically and pins each collection pass to the subscriptions it resolved at the start. Snapshots written by earlier versions of the collector are upgraded when read.

You can also capture from the browser. **Refresh Azure** runs the same collection with the Azure CLI sign-in of the visualiser's own process account and publishes the result to the configured snapshot path. It does not send anything to OpenAI.

## How the collector reads Azure

The collector reads the inventory and the resource groups with paged [Azure Resource Graph](https://learn.microsoft.com/en-us/azure/governance/resource-graph/overview) queries. A large inventory takes a few requests instead of one request per resource. Resources returned without provider properties are read individually. If Resource Graph cannot be read, the collector lists the groups and every resource per subscription, reads each resource, and adds a capture notice. Resource Graph can lag a few minutes behind recent changes.

By default the collector sends its requests to Azure Resource Manager over HTTPS. Azure CLI runs only to list your accounts, read the configured cloud's endpoints and get an access token for each tenant, and the token is reused until shortly before it expires. Throttled, timed-out and briefly unavailable requests (HTTP 408, 429, 500, 502, 503, 504 and dropped connections) are retried up to four times, with exponential backoff and jitter, never sooner than Azure asks in `Retry-After`, or for Resource Graph in `x-ms-user-quota-resets-after`. Throttling pauses every request to the same service until the wait is over, so parallel reads don't each run into the limit. If Azure asks for a wait longer than two minutes, the request fails instead of stalling the capture, and is tried once more at the end of the capture, as described in [Parts a capture couldn't read](#parts-a-capture-couldnt-read). While Resource Graph is throttled or failing, the collector doesn't fall back to reading every resource on its own, which would add load during an outage: the capture fails, keeps the last good snapshot, and can be tried again later. Requests are only sent to the cloud's Resource Manager host, so a continuation link can't send the token anywhere else. The one exception is Application Insights calls, which are read from the cloud's Log Analytics host, as Azure CLI reports it, with a separate token that is only ever sent there. `--transport cli` restores the earlier behaviour of one Azure CLI process per request. If Azure CLI's sign-in has expired or was revoked, the capture stops, keeps the last good snapshot and prints the `az login` command that renews it, rather than saving a capture with a tenant's resources missing. A Log Analytics workspace that refuses its token only adds a notice. So does one that returns only part of its result, for example because the query reached a result limit: the calls it did return are drawn, and the notice says they may be incomplete.

Snapshots and saved analysis results are written to a temporary file and then moved over the old one, so a reader never sees half a file. On Windows, a virus scanner, the search indexer or a backup tool can hold the old file open for a moment, which makes replacing it fail with access denied or a sharing violation. The move is tried four more times over about a second and a half before the save is reported as failed.

Each capture notice about something that couldn't be read says what Azure answered, such as `Azure Resource Manager answered HTTP 403 (AuthorizationFailed).` or `Azure Resource Graph throttled the request (RateLimiting) after 4 attempts.` Only Azure's status and error code are kept, never its error message, which can name the signed-in account.

### Logs and exit codes

The collector writes its log to standard error, so standard output keeps only the one-line result of each capture. At the default `warning` level it logs retries and failures. `information` adds the start and end of each capture, with how many requests, retries and throttled requests it took, and the cause of every notice. `debug` adds every request with its status and duration. Each capture sends one ID as `x-ms-correlation-request-id` on all of its Resource Manager requests and writes it on its log lines, so Azure support can find the capture's requests. Log lines carry Azure's request ID (`x-ms-request-id`) and error code, but never tokens, request or response bodies, Azure's error messages, Azure CLI output or IP addresses.

| Exit code | Meaning |
| --- | --- |
| `0` | The snapshot was saved |
| `1` | The capture or the save failed |
| `2` | Invalid arguments |
| `3` | Azure CLI needs a new sign-in. The message gives the `az login` command. |
| `4` | Azure was throttling, unreachable or too slow. Try again later. |

The visualiser logs the same events through ASP.NET Core logging, configured with `Logging__LogLevel__AzureArchitecture=Information` for example. It also logs snapshots and documentation it couldn't read, once per distinct failure, and failed analyses. An unexpected error while refreshing is logged and retried on the next refresh, instead of stopping the app.

With `--management-group`, Resource Graph lists the enabled subscriptions below the group and the inventory is read at management group scope. The identity needs Reader on the management group.

Two more Resource Graph queries read unhealthy [Microsoft Defender for Cloud](https://learn.microsoft.com/azure/defender-for-cloud/) assessments and [Azure Advisor](https://learn.microsoft.com/azure/advisor/advisor-overview) recommendations for the captured resources: their title, severity or impact, category, suggested action and, for cost recommendations, Advisor's estimated savings. If either can't be read, the capture continues and adds a notice.

It then reads subscription-scope role assignments, policy assignments, budgets and diagnostic settings, and selected child collections for Azure Web, SQL, Storage, Service Bus, Event Hubs, Cosmos DB, Azure AI Services, Communication Services, Virtual Network, Front Door and Container Apps resources. Child coverage depends on the resource provider. Capture notices identify any collections that could not be read completely.

Relationships come from explicit ARM IDs in resource properties, known configurations such as Application Insights to Log Analytics, and role assignments:

- **Managed identity access.** When a role assignment grants a managed identity a role on a resource, the map links the resource holding that identity to the resource it can access, labelled with the role name. User-assigned identities link through the identity resource. Assignments at a resource group or subscription scope have no single target and don't produce a link.
- **Tags.** Only these tag keys are captured by default: `environment`, `env`, `application`, `app`, `workload`, `project`, `service`, `component`, `tier`, `team`, `costcenter` and `cost-center`. Tags can contain personal or commercial details, so widen the list deliberately with `--tag-keys` or `Architecture__TagKeys`.
- **Several subscriptions.** Resource groups are kept apart by subscription, so equally named groups in different subscriptions don't merge. References into subscriptions that weren't captured appear under **External subscription**.
- **Settings.** A short list of network, security and resilience settings is kept for each resource: public network access, the firewall's default action, HTTPS only, minimum TLS version, anonymous blob access, key-based access, container app ingress, registry admin user, approved private endpoints, availability zones and zone redundancy. Application settings, connection strings, secrets and IP addresses are never read into the snapshot.
- **Costs.** With `--cost-days`, the collector asks [Cost Management](https://learn.microsoft.com/en-us/rest/api/cost-management/query/usage) for actual cost per resource over that many complete days. The identity needs **Cost Management Reader**. If cost data is refused, the capture continues and adds a notice.
- **Change history.** With `--change-days`, the collector reads that many days of [Resource Graph change history](https://learn.microsoft.com/azure/governance/resource-graph/changes/get-resource-changes), which Azure keeps for 14 days. Each change keeps its time, type, the identity and client that made it, and the names of the changed properties. Property values are never kept. The identity can be a person's sign-in name, so change history is off by default. The newest 5,000 changes are read.

- **Application Insights calls.** With `--telemetry-days`, the collector queries each Log Analytics workspace that a captured Application Insights resource sends to, and sums the dependency calls recorded in that many days by caller, dependency type and target. The caller is matched by its cloud role name, which App Service, Functions and Container Apps set to the resource name. The target is matched by the Azure host name it was called on, such as `<server>.database.windows.net` or `<namespace>.servicebus.windows.net`, and down to a database, queue, topic or event hub when the call names one. Only links between captured resources are kept, with their call and failure counts. An app that isn't a captured Azure resource, such as one hosted elsewhere or in another subscription, is drawn as the Application Insights resource it reports to, and the inspector says how many such apps made the calls. Its role name isn't kept, because outside Azure it can default to a machine name. Calls to anything else are counted but never named, because their targets can be any host or IP address. Hover over **Observed calls** in the chart legend to see how many there were. SQL statements, URLs and other call data are never read. The identity needs Reader or **Log Analytics Reader** on the workspaces. A workspace that refuses the query adds a notice.

The map reflects configuration, documentation and, when collected, observed calls. Calls from apps without Application Insights need documentation to appear.

## Run the tests and open the simulated topology

```powershell
./scripts/runtests.ps1
./scripts/showtests.ps1 -OpenBrowser
```

The test script builds the xUnit project, installs Playwright's headless Chromium when needed, and runs the collector, transport, security, cost, resilience, cleanup, change history, observed call, impact, document analysis, snapshot, layout, chart limit, export, report, sign-in and browser tests. Use `-SkipBrowserInstall` with an existing Playwright Chromium installation, or `-Filter 'FullyQualifiedName~CollectorTests'` to run one test class. The first restore or browser installation can require internet access.

The visualiser script runs the Northstar Distribution example at [http://127.0.0.1:5165](http://127.0.0.1:5165). Use `-Port` to choose another local port or press Ctrl+C to stop the server. The example uses an isolated temporary snapshot, documentation folder, history and analysis cache, with 30 days of simulated cost, 7 days of change history and Application Insights calls, and an earlier capture from the day before. Both scripts replay synthetic Azure CLI, Resource Manager, Resource Graph, Cost Management, Log Analytics and model responses. Azure sign-in and an OpenAI key are unnecessary.

The same suite runs on every push and pull request in [GitHub Actions](.github/workflows/ci.yml).

Start with **Overview** to see the Azure groups and on-premises sites. Open **Warsaw Fulfillment Systems** to trace Service Bus deliveries and inventory deltas in opposite directions. **Resource map** shows the documented order flow between App Service, Service Bus, Container Apps and SQL, and the managed identity access of the commerce identity and the fulfillment worker. Switch to **Azure only** to compare it with the ARM inventory, then restore **Azure + documentation** and select a node to inspect the quoted evidence. Choose **Group by → Tag: application** to see the order and fulfillment workloads. The example includes a simulated SQL elastic pool collection failure so the partial capture notice can be inspected.

Select **sb-northstar-orders** on the resource map and choose **Impact** to see everything that depends on the namespace, sends it orders or receives its messages. The teal arrows are calls Application Insights observed: the fulfillment worker writing to its database, the order API sending to the intake queue, and a nightly export that runs outside Azure reading the database, drawn from the Application Insights resource it reports to. Open **Security** to find the Event Hubs namespace that still allows TLS 1.0 and Defender's recommendation for the SQL server, and **Documentation drift** to see the documented order flow confirmed by observed calls, and the standby route that nothing in Azure confirms. **Resilience** flags the App Service plan that the order API depends on, which has zone redundancy turned off. **Cleanup** finds an App Service plan without apps and an unattached disk, with what they cost. **Changes** compares with the day before: an App Service plan resized in the portal, the SQL server closed to public traffic and a private endpoint added by a pipeline, and a Redis cache deleted, each with who made the change. Open **rg-northstar-commerce** to see the deleted cache and its removed link on the chart.

The [Azure CLI fixtures](tests/AzureArchitecture.Tests/Fixtures/AzureCli) contain the accounts, groups, inventory, resource details, provider metadata, role assignments and definitions, and ARM collection responses for two subscriptions. The test replay serves the inventory as paged Resource Graph results. The [source documents](tests/AzureArchitecture.Tests/Fixtures/Documentation) cover on-premises integration, the order pipeline and recovery procedures. [Simulated analysis responses](tests/AzureArchitecture.Tests/Fixtures/document-analysis.json) supply document quotes and endpoints to the application's evidence validator.

## Explore the map

- Use the sun or moon button in the header to switch themes. The visualiser starts in dark mode and remembers your choice in the browser.
- Select a resource group to inspect its connections. Use its open button or the sidebar to see individual resources and cross-group peers.
- Open a resource to see its child resources and the links into and out of that composition. Open a child or an endpoint to continue exploring.
- Use **Resource map** to show every identified resource and its directed relationships on one chart. Child resources such as subnets, topics and databases are folded into their parent, and their relationships are drawn from the parent card. Tick **Child resources** to show each one, or search to find one. Role and policy assignments, budgets and diagnostic settings, and their links, are left off the resource map until you tick **Governance**. Group and resource charts always show them.
- The overview shows populated Azure resource groups and groups identified in documentation. With several subscriptions, the sidebar lists the groups under each subscription.
- **Group by** regroups the overview by a captured tag instead of by resource group. A resource without the tag takes the value of its nearest tagged parent, then of its resource group.
- **Subscription scope** shows resources owned directly by the subscription.
- Use **All resources** to search the full inventory, including child resources, Azure references, documented external systems and tag values. Select a column heading to sort, and filter by type, location, subscription or source. **Dependents** counts the resources affected if a top-level resource fails. See [Resilience](#resilience).
- Tick **Public only** to show only resources reachable from the internet. Cards marked **Public** are reachable. A folded parent is marked when one of its child resources is.
- With costs collected, the summary shows the total for the period. Resource cards show the cost of the resource and its children, group cards the cost of their resources, and the inventory the cost of each resource on its own.
- **Changes** compares the current capture with an earlier one. See [Compare captures](#compare-captures).

Charts are laid out in layers. Arrows run downwards from a dependent to its dependency where the links allow, and unlinked cards follow in a compact grid. Larger charts use up to eight columns, and charts of over 100 cards up to 40, whichever fits a wide window best. Use **Fit to screen** in the chart footer to see the whole chart, hold Ctrl (or Cmd) and scroll to zoom around the pointer, and drag the background to pan. Each arrow has a relationship label. The arrow points from dependent to dependency for a dependency, from sender to receiver for a flow, from the identity holder to the accessed resource for managed identity access, from the caller to what it called for observed calls, and from the containing property to its target for a generic ARM reference. Observed calls are labelled with their dependency type and call count.

**Data flow only** hides everything except data flows and observed calls. Generic ARM references, such as dashboard tiles and alert scopes, are hidden until you tick **ARM references**. The inspector gives the exact Azure property, the role assignment, the Application Insights resource and call counts, or a cited document excerpt, the resource's captured tags, and an **Open in Azure portal** link in the directory that owns the subscription.

The address bar records the view, the open group or resource, the selection, the search and the filters. Bookmark or share a link to return to the same view, and use the browser's Back and Forward buttons to retrace your steps.

A chart draws at most 250 cards, so a large estate stays quick to draw and can be fitted to the screen. Beyond that it keeps the most connected cards, or during a trace the nearest ones, and always the selected resource. A note above the chart says how many were left off. Search, tick **Public only**, open a resource group or trace from a resource to narrow the chart, or choose **Show all** to draw every card. Change the limit with `Architecture__MapCardLimit`, where `0` removes it.

**Export** downloads the current chart as an SVG image, a Mermaid flowchart or a draw.io diagram, laid out as on screen. In **All resources**, **Export CSV** downloads the filtered and sorted inventory, with each resource's exposure, zone resilience, dependents and cost. CSV cells that start with a formula character are prefixed with an apostrophe so spreadsheets don't evaluate them.

**Download report** saves a single HTML file for people who don't run the visualiser: the overview chart, a summary, the security review with Defender and Advisor recommendations, resilience, cleanup, the selected comparison with its security changes and who made them, Azure change history, documentation drift when documents were analysed, and the capture notices. It follows the documentation switch, tag grouping and comparison on screen. The file needs no network access, runs no script and prints cleanly. Times are in UTC. It names resources, resource IDs and subscriptions, and with change history the people who changed them, so share it only with people allowed to see them.

## Trace impact

Select a resource and choose a trace in the inspector:

- **Impact** shows everything that depends on it, sends it data or receives its data, directly or through others. It answers "what is affected if this fails or changes?"
- **Dependencies** shows everything it relies on: what it depends on, sends data to or receives data from.
- **Neighbourhood** shows everything connected to it in either direction, one step away by default. Use it to explore a large estate one resource at a time.

A dependency arrow points at what is relied on, but a data flow points at its receiver. Impact therefore follows dependencies backwards to their dependents and data flows in both directions: when a database fails, the receivers of its data lose their input and the apps writing to it can't deliver. Some flows are followed forwards only, because their sender carries on when the receiver fails: monitoring, diagnostics and alerts, deliveries from a message broker such as Service Bus, Event Hubs or Event Grid, which holds messages until the receiver is back, and data read from a store such as Storage, SQL, Cosmos DB or Key Vault. A receiver that only lost its input is still running, so the trace continues from it only to what it sends on, not to its dependents or its other senders. Dependencies follows the same rules in reverse. Observed calls are dependencies of the caller on what it called. The trace runs on the resource map, which contains every resource. Selecting a group on the overview traces at group level. **Depth** limits how many steps the trace follows, and the inspector lists every reached node with its distance. The trace follows the shown relationships, so **Data flow only**, **ARM references** and the documentation switch change what it can reach.

## Security review

**Security** classifies each resource's network exposure from the captured settings:

- **Public:** public network access is enabled for all networks, external ingress is on, a public IP address is attached (directly or through a network interface), or the resource is an internet entry point such as a Front Door endpoint.
- **Restricted:** public network access is limited by firewall rules or a network security perimeter.
- **Private:** public network access is disabled, or ingress is internal only.
- **Not determined:** no setting was captured. Nothing is assumed.

The findings list settings that weaken security, such as plain HTTP, TLS below 1.2, anonymous blob access, a registry admin user, key-based access and managed identities holding Owner, Contributor, User Access Administrator or Role Based Access Control Administrator on a resource. IP rules, service endpoints and application-level controls aren't evaluated.

Below the findings, the view lists unhealthy Defender for Cloud assessments and Advisor security recommendations, most severe first. Defender covers checks the findings don't, such as network security group rules and vulnerability assessment. The inspector shows every Defender and Advisor recommendation for the selected resource.

## Resilience

**Resilience** answers what a zone outage would take down. Each resource's zone resilience comes from explicit evidence only:

- **Zone-redundant:** zone redundancy is turned on, the resource is spread across several zones, or a storage account uses a ZRS or GZRS SKU.
- **Single zone:** the resource is pinned to one availability zone.
- **Not zone-redundant:** zone redundancy is turned off, or a storage account uses an LRS or GRS SKU.
- **Not determined:** nothing was captured. Nothing is assumed, and services that are zone-redundant by default in some regions are reported this way.
- **Not applicable:** zones don't apply. Child resources run where their parent runs, unless they have a zone setting of their own. Virtual networks, network security groups, route tables, DNS zones and managed identities span every zone of their region, Front Door, CDN and Traffic Manager are global, and governance resources aren't placed anywhere.

**Dependents** counts the resources affected if a resource fails: everything that depends on it, sends it data or receives its data, directly or through others, as [Impact](#trace-impact) traces it on the resource map with the default filters. The view lists resources in a single zone or without zone redundancy that others depend on, the most depended-on resources overall, and Advisor reliability recommendations. **Trace impact** opens the trace on the resource map.

## Cleanup

**Cleanup** lists resources that nothing in the captured configuration uses, most expensive first:

| Resource | Unused when nothing links it to |
| --- | --- |
| Managed disk | a virtual machine, and it isn't managed by another resource |
| App Service plan | an app |
| Container Apps environment | a container app or job |
| Public IP address | a network interface, load balancer, gateway or other service |
| Network interface | a virtual machine, private endpoint or other service |
| Network security group | a subnet or network interface |
| Route table | a subnet |

Monitoring, governance and identity access don't count as use, so an alert on an empty App Service plan doesn't keep it off the list. The view also lists resource groups that contain no captured resource, and Advisor cost recommendations with their estimated savings. A capture with incomplete collections can make a used resource look unused, so check the notices and each resource before deleting it.

## Documentation drift

After documents are analysed, **Documentation drift** compares the documented architecture with the Azure configuration. Relationships are compared between whole resources in either direction, so a documented link to a Service Bus namespace is confirmed by an Azure link to one of its topics. The view lists:

- documented links between Azure resources that neither the configuration nor observed calls show. Configuration can't show application-level calls, and an app without Application Insights, or one called rarely, leaves no observed calls, so treat these as questions to check. With Application Insights calls collected, a documented call is confirmed by the observed one.
- Azure data paths, observed calls and identity access that no document describes, with undocumented dependencies under a fold.
- resources whose name appears in no document, and the share of resources that are mentioned.
- ARM IDs quoted in the documentation for a captured subscription that the inventory doesn't contain.

## Compare captures

The collector and the visualiser keep each capture whose topology differs from the previous one in a `history` folder beside the snapshot. Captures that change only the capture time, notices or observed calls aren't kept again, nor are captures that missed parts of Azure because of throttling or an outage (see [Parts a capture couldn't read](#parts-a-capture-couldnt-read)), and comparisons leave observed calls out, because they come and go with traffic rather than configuration. The newest 100 are kept by default. Change the limit with the collector's `--history` option and the visualiser's `Architecture__HistoryLimit` setting.

Open **Changes** to compare the current capture with the most recent earlier capture whose topology differs, or choose another capture from **Compare with** or the timeline. The comparison lists resources added, removed or changed (location, SKU, kind, tags or captured settings, such as public network access), and Azure relationships added or removed. The **Capture timeline** lists the newest 30 archived captures with what changed in each.

While a comparison is selected, charts mark resources added since that capture as **New** and changed resources as **Changed**. Removed resources appear as dashed cards marked **Removed**, with their removed links, on the resource map, group charts and resource charts.

**Security changes** lists resources that became or stopped being reachable from the internet, findings that appeared or were resolved and, when both captures include them, Defender and Advisor security recommendations that appeared or were resolved.

### Parts a capture couldn't read

A capture records each part of Azure it couldn't read: one resource's details, a collection such as the role assignments of a subscription or the queues of a Service Bus namespace, the role names, or one source of recommendations. A comparison leaves those parts out instead of reporting what's missing as removed, or what reappears as added. **Changes** and the downloaded report then say how many resources and links weren't compared and why, for example `Not compared: 1 resource, 3 links, because part of a capture couldn't be read.` Everything outside those parts is compared as usual. Security changes also leave out the resources next to an unread part, because a resource's exposure can depend on its subnet, security group or Private Link.

Reads that failed because of throttling, a timeout or an outage are tried once more, 10 seconds after the rest of the capture, and most succeed then. When Azure asked for a longer wait, the second try waits until Azure takes requests again. This happens with Storage, which allows 100 management list requests per subscription and region every 5 minutes: a subscription with a few dozen storage accounts uses that up listing their containers, queues, file shares and tables, and the capture then takes about five minutes longer. The second try waits at most 6 minutes, and only while at least 2 minutes of the capture's time limit (`--timeout`) remain. A read that would have to wait longer is not sent again and stays unread. A capture that still misses parts for those reasons is published but not archived, so it is never offered as a baseline. A part that stays unreadable, such as a collection the identity has no access to, is archived with the capture and left out of every comparison that involves it.

With change history collected, each added, removed and changed resource shows who changed it and with which client, such as the Azure portal or Azure CLI, and the inspector shows the same for a marked card. **Azure change history** lists the newest 50 changes made by people and applications. Changes made by the Azure platform itself are left out. Change history covers at most 14 days, so a comparison with an older capture is attributed only in part.

## Analyse documentation

Put documents in `data/documentation` or set a different folder. The reader searches subdirectories and accepts plain text, Markdown, reStructuredText, AsciiDoc, JSON, YAML, XML, CSV, Bicep, Terraform, Mermaid, PlantUML and Word documents. Word extraction uses the text in the main body. Files over 256 KiB and files beyond the first 100 supported readable documents are skipped. Use resource names, ARM IDs or group names in the documentation to help match the right endpoints.

Configure a model endpoint, then click **Analyse documents**. Analysis matches documents against the current snapshot, or runs with an empty Azure inventory when no snapshot is available. Analysis sends excerpts, the captured subscription IDs and a shortlist of Azure resource details, including ARM IDs, to the configured Responses API. Only place documentation approved for this processing in the configured folder.

| Endpoint | Settings | Credentials |
| --- | --- | --- |
| OpenAI (default) | none | `OPENAI_API_KEY` |
| Azure OpenAI or Foundry, with a key | `OpenAI__Endpoint=https://<resource>.openai.azure.com/openai/v1` and `OpenAI__Model=<deployment name>` | `AZURE_OPENAI_API_KEY`, sent in the `api-key` header |
| Azure OpenAI or Foundry, with Microsoft Entra ID | as above, plus `OpenAI__Authentication=AzureCli` | The visualiser's Azure CLI sign-in. The identity needs the **Cognitive Services OpenAI User** role on the resource. |

With an Azure endpoint, documents stay within your Azure OpenAI resource. Each key is read only for its own provider, so an OpenAI key is never sent to Azure and the reverse. The endpoint must be an `https` address without a query string. With Microsoft Entra ID, the visualiser requests a token through `az account get-access-token` and reuses it until shortly before it expires.

Documents can identify named groups and systems in other subscriptions, on-premises networks, other clouds and SaaS platforms. Include the system name and its scope or group, and describe what depends on it or which way data moves. For example, “The Azure app `orders-api` sends shipment events to `Dispatch Gateway` in the on-premises `Warehouse Systems` group.” External systems with no stated group appear under **External systems**. A quoted ARM ID lets the visualiser reuse an existing Azure reference and identify its subscription group. Documented groups in a captured subscription are treated as part of the Azure inventory.

The inspector shows the source document and a verbatim quote for discovered groups, systems and links. If analysis fails, the Azure map stays usable and the visualiser reports the failure.

Rate limiting (HTTP 429), timeouts (408 and no answer within 80 seconds), dropped connections and server errors (500, 502, 503 and 504) are retried up to four times, with exponential backoff and jitter, never sooner than the endpoint asks in `Retry-After` or `retry-after-ms`. A request whose endpoint asks for a wait longer than a minute fails instead. With Microsoft Entra ID, a refused token is renewed through Azure CLI once. What retrying can't fix is reported at once, with what to do about it: an exhausted quota (`insufficient_quota`), a refused key, an unknown model or deployment, an excerpt too long for the model, or the content filter. Only the endpoint's error code is shown, never its error message. The server log has each retry and failure, with the request ID (`x-request-id` or `apim-request-id`) that OpenAI or Azure support asks for. A document that fails doesn't stop the others: their results appear on the map, and the notice names the document that failed.

Documents are analysed three at a time. Set `OpenAI__Parallelism` between 1 and 8 to change this. The visualiser saves each extraction result in an `analysis-cache` folder beside the snapshot, keyed by a hash of the endpoint and the complete request. Unchanged documents reuse saved results without another API call, including after a restart. A change to a document, the matching Azure inventory, the endpoint, the model or the extraction prompt sends a new request. Delete the folder to force a fresh analysis. The folder holds quotes from your documents, so protect it as you would the documentation.

Switch between **Azure only** and **Azure + documentation** to hide or show the documented groups, resources and links.

Enable `Architecture__AutoAnalyse=true` to submit changed documents automatically. The default is manual analysis. No credentials are included in the solution or the browser bundle.

## Configuration

Settings can be overridden with environment variables or standard ASP.NET Core command-line arguments. Use absolute paths if the two projects run from different locations.

| Environment variable | Default | Purpose |
| --- | --- | --- |
| `Architecture__SnapshotPath` | `data/snapshot.json` | Snapshot file watched by the visualiser |
| `Architecture__DocumentationPath` | `data/documentation` | Documentation folder |
| `Architecture__AnalysisCachePath` | `analysis-cache` beside the snapshot | Saved document analysis results |
| `Architecture__HistoryLimit` | `100` | Earlier captures kept in `history` beside the snapshot. `0` disables the history. |
| `Architecture__Subscriptions` | CLI default | Comma-separated subscription IDs or names for **Refresh Azure** |
| `Architecture__ManagementGroup` | none | Management group whose subscriptions **Refresh Azure** captures |
| `Architecture__TagKeys` | See [How the collector reads Azure](#how-the-collector-reads-azure) | Tag keys captured by **Refresh Azure**, `*` or `none` |
| `Architecture__CostDays` | `0` | Days of actual cost collected by **Refresh Azure**. `0` skips cost collection. |
| `Architecture__ChangeDays` | `0` | Days of Azure change history kept by **Refresh Azure**, up to 14. `0` skips it. |
| `Architecture__TelemetryDays` | `0` | Days of Application Insights calls read by **Refresh Azure**, up to 30. `0` skips them. |
| `Architecture__Transport` | `http` | `cli` makes **Refresh Azure** start Azure CLI for every request |
| `Architecture__CaptureTimeoutMinutes` | `30` | Minutes a **Refresh Azure** capture may take, from 1 to 240 |
| `Architecture__StaleAfterMinutes` | `0` | Report `Degraded` on `/healthz` when the shown snapshot is older than this. `0` turns it off. See [Health checks](#health-checks). |
| `Architecture__RefreshSeconds` | `3` | Interval in seconds for checking the snapshot and documentation files for changes. Open pages update as soon as a change is read. |
| `Architecture__AutoAnalyse` | `false` | Analyse changed input without a button click |
| `OpenAI__Endpoint` | `https://api.openai.com/v1` | Responses API base address |
| `OpenAI__Authentication` | `ApiKey` | `AzureCli` to sign in to Azure OpenAI with Microsoft Entra ID |
| `OpenAI__Model` | `gpt-4.1-mini` | Model, or Azure deployment name, with Structured Outputs support |
| `OpenAI__Parallelism` | `3` | Documents analysed at the same time, from 1 to 8 |
| `Architecture__MapCardLimit` | `250` | Cards a chart draws before it keeps only the most connected ones. `0` removes the limit. |
| `ASPNETCORE_URLS` | `http://localhost:5164` | Local visualiser binding |
| `Authentication__Mode` | `None` | `EntraId` requires Microsoft Entra ID sign-in. See [Host it for a team](#host-it-for-a-team). |

The app uses local access by default and only answers requests for `localhost`. To serve it to other people, turn on sign-in as described below.

## Host it for a team

With `Authentication__Mode=EntraId`, every page, file and live connection requires a Microsoft Entra ID sign-in through [Microsoft Identity Web](https://learn.microsoft.com/entra/identity-platform/microsoft-identity-web). The header shows who is signed in, with a **Sign out** button.

1. Register a web application in Microsoft Entra ID. Add the redirect URI `https://<host>/signin-oidc` and the front-channel logout URL `https://<host>/signout-oidc`, and create a client secret or certificate.
2. Optionally, define app roles for viewers and operators, such as `Topology.Reader` and `Topology.Operator`, and assign them to users or groups.
3. Configure the visualiser:

| Setting | Purpose |
| --- | --- |
| `Authentication__Mode=EntraId` | Require sign-in |
| `AzureAd__Instance` | `https://login.microsoftonline.com/` for the global cloud |
| `AzureAd__TenantId` | The directory the app is registered in |
| `AzureAd__ClientId` | The application (client) ID |
| `AzureAd__ClientSecret` | The client secret. Keep it in a secret store or environment variable, never in a file in the repository. A certificate can be configured with `AzureAd__ClientCertificates` instead. |
| `Authentication__ViewerRole` | Optional. Users need this app role, or the operator role, to open the visualiser. Without it, any user of the directory who can sign in to the app can. Signed-in users without the role get a refusal that names the role. |
| `Authentication__OperatorRole` | Optional. Only users with this app role can use **Refresh Azure** and **Analyse documents**, which act with the server's Azure identity and send documents to the configured model. Without it, every signed-in user can. |
| `AllowedHosts` | The host name the app is served on, such as `topology.contoso.com` |
| `Hosting__ForwardedHeaders=true` | Behind a proxy that ends TLS, such as App Service or Container Apps, so sign-in redirects stay on `https`. Only turn it on behind such a proxy, because it trusts the forwarded headers. |

### Health checks

`/healthz` tells a load balancer, App Service health check or uptime monitor whether the visualiser is working. It answers without a sign-in, even with `Authentication__Mode=EntraId`, so it says no more than a status, a fixed reason and when the shown snapshot was captured, for example `{"status":"Degraded","reason":"The last Refresh Azure failed.","snapshotCapturedAt":"2026-11-30T21:40:12+00:00"}`.

| Status | HTTP | Means |
| --- | --- | --- |
| `Healthy` | 200 | A readable snapshot is shown and the last **Refresh Azure**, if any, succeeded |
| `Degraded` | 200 | The app works, but no snapshot has been published, the latest one can't be read, it is older than `Architecture__StaleAfterMinutes`, or the last **Refresh Azure** failed. A restart won't fix these. |
| `Unhealthy` | 503 | Refreshing the visualiser's state keeps failing with an unexpected error. A restart may help, and the server log has the error. |

`Architecture__StaleAfterMinutes` is off (`0`) by default. Set it to a few times the collector's `--watch` interval to be told when captures stop arriving.

Serve the app over HTTPS: Microsoft Entra ID accepts `http` redirect URIs only for `localhost`. **Refresh Azure** on a hosted instance uses the Azure CLI sign-in of the host, for example a managed identity signed in with `az login --identity`. Alternatively, run the collector on a schedule and point `Architecture__SnapshotPath` at its output, which needs no Azure access from the visualiser. Everyone who can sign in sees the whole captured topology, so assign the roles to the people allowed to see every captured subscription.

Azure commands and API references: [Azure Resource Graph REST API](https://learn.microsoft.com/en-us/rest/api/azureresourcegraph/resourcegraph/resources/resources), [Azure resource commands](https://learn.microsoft.com/en-us/cli/azure/resource?view=azure-cli-latest), [Role assignments list](https://learn.microsoft.com/en-us/rest/api/authorization/role-assignments/list-for-subscription), [Azure AI deployments list](https://learn.microsoft.com/en-us/rest/api/aifoundry/accountmanagement/deployments/list?view=rest-aifoundry-accountmanagement-2025-06-01), [Activity Log alerts list](https://learn.microsoft.com/en-us/rest/api/monitor/activity-log-alerts/list-by-resource-group?view=rest-monitor-2020-10-01), [Azure OpenAI Responses API](https://learn.microsoft.com/en-us/azure/foundry/openai/how-to/responses), [OpenAI Structured Outputs](https://developers.openai.com/api/docs/guides/structured-outputs).
