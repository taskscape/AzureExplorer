# Azure Topology

Azure Topology is a local .NET 10 solution with a C# collector and a Blazor Server visualiser. The collector uses the Azure CLI's current default subscription. The visualiser reads the collector's file and optional architecture documentation.

## Run locally

Install the .NET 10 SDK and Azure CLI. Sign in with an identity that can read the subscription. Check the target before collecting.

~~~powershell
az account show --query "{subscription:name, default:isDefault}" --output table
dotnet build AzureArchitecture.sln
~~~

From the repository root, run the collector in one terminal. Omit `--watch 60` for a single capture. The next capture starts 60 seconds after the preceding attempt finishes.

~~~powershell
dotnet run --project src/Collector -- --output data/snapshot.json --watch 60
~~~

Run the visualiser in another terminal. Open [Azure Topology](http://localhost:5164/).

~~~powershell
dotnet run --project src/Visualiser --no-launch-profile
~~~

The browser refreshes when the snapshot changes. The capture time is shown in the sidebar. If a later capture is unavailable or invalid, the visualiser keeps the last usable capture in memory and shows its status. The collector writes successful captures atomically and pins each collection pass to the subscription it resolved at the start.

You can also capture from the browser. **Refresh Azure** runs the same collection with Azure CLI under the visualiser's own process account and publishes the result to the configured snapshot path. It does not send anything to OpenAI.

## Run the tests and open the simulated topology

```powershell
./scripts/runtests.ps1
./scripts/showtests.ps1 -OpenBrowser
```

The test script builds the xUnit project, installs Playwright's headless Chromium when needed, and runs the collector, document analysis, snapshot and browser tests. Use `-SkipBrowserInstall` with an existing Playwright Chromium installation, or `-Filter 'FullyQualifiedName~CollectorTests'` to run one test class. The first restore or browser installation can require internet access.

The visualiser script runs the Northstar Distribution example at [http://127.0.0.1:5165](http://127.0.0.1:5165). Use `-Port` to choose another local port or press Ctrl+C to stop the server. The example uses an isolated temporary snapshot, documentation folder and analysis cache. Both scripts replay synthetic Azure CLI and model responses. Azure sign-in and an OpenAI key are unnecessary.

Start with **Overview** to see the Azure groups and on-premises sites. Open **Warsaw Fulfillment Systems** to trace Service Bus deliveries and inventory deltas in opposite directions. **Resource map** shows the documented order flow between App Service, Service Bus, Container Apps and SQL. Switch to **Azure only** to compare it with the ARM inventory, then restore **Azure + documentation** and select a node to inspect the quoted evidence. The example includes a simulated SQL elastic pool collection failure so the partial capture notice can be inspected.

The [Azure CLI fixtures](tests/AzureArchitecture.Tests/Fixtures/AzureCli) contain the account, group, inventory, resource detail, provider metadata and ARM collection responses. The [source documents](tests/AzureArchitecture.Tests/Fixtures/Documentation) cover on-premises integration, the order pipeline and recovery procedures. [Simulated analysis responses](tests/AzureArchitecture.Tests/Fixtures/document-analysis.json) supply document quotes and endpoints to the application's evidence validator.

## Explore the map

- Use the sun or moon button in the header to switch themes. The visualiser starts in dark mode and remembers your choice in the browser.
- Select a resource group to inspect its connections. Use its open button or the sidebar to see individual resources and cross-group peers.
- Open a resource to see its child resources and the links into and out of that composition. Open a child or an endpoint to continue exploring.
- Use **Resource map** to show every identified resource and its directed relationships on one chart.
- The overview shows populated Azure resource groups and groups identified in documentation. Names wrap in chart cards, and each arrow has a relationship label.
- **Subscription scope** shows resources owned directly by the subscription. The collector lists role assignments, policy assignments, budgets and diagnostic settings through Azure CLI. Capture notices identify any subscription collections that could not be read completely.
- Use **All resources** to search the full inventory, including child resources, Azure references and documented external systems.
- The arrow points from dependent to dependency for a dependency, from sender to receiver for a flow, and from the containing property to its target for a generic reference. The inspector gives the exact Azure property or a cited document excerpt. **Data flow only** filters out dependencies and generic references.

The collector reads the ARM inventory, provider resource details, embedded children and selected child collections. It includes explicit ARM IDs, known configurations such as Application Insights to Log Analytics, and external ARM references. Child coverage depends on the resource provider. The collector lists additional children for supported Azure Web, SQL, Storage, Service Bus, Event Hubs, Cosmos DB, Azure AI Services, Communication Services, Virtual Network, Front Door and Container Apps resource types. The map reflects configuration and documentation. Request traces, traffic volume, data-plane objects and application-level calls without supporting evidence require additional data sources.

## Analyse documentation

Put documents in `data/documentation` or set a different folder. The reader searches subdirectories and accepts plain text, Markdown, reStructuredText, AsciiDoc, JSON, YAML, XML, CSV, Bicep, Terraform, Mermaid, PlantUML and Word documents. Word extraction uses the text in the main body. Files over 256 KiB and files beyond the first 100 supported readable documents are skipped. Use resource names, ARM IDs or group names in the documentation to help match the right endpoints.

Make `OPENAI_API_KEY` available to the visualiser process through your environment or secret manager, then click **Analyse documents**. Analysis matches documents against the current snapshot, or runs with an empty Azure inventory when no snapshot is available. Analysis sends excerpts, the selected subscription ID and a shortlist of Azure resource details, including ARM IDs, to the OpenAI Responses API. Only place documentation approved for this processing in the configured folder.

Documents can identify named groups and systems in other subscriptions, on-premises networks, other clouds and SaaS platforms. Include the system name and its scope or group, and describe what depends on it or which way data moves. For example, “The Azure app `orders-api` sends shipment events to `Dispatch Gateway` in the on-premises `Warehouse Systems` group.” External systems with no stated group appear under **External systems**. A quoted ARM ID lets the visualiser reuse an existing Azure reference and identify its subscription group.

The inspector shows the source document and a verbatim quote for discovered groups, systems and links. If analysis fails, the Azure map stays usable and the visualiser reports the failure.

The visualiser saves each extraction result in an `analysis-cache` folder beside the snapshot, keyed by a hash of the complete request. Unchanged documents reuse saved results without another API call, including after a restart. A change to a document, the matching Azure inventory, the model or the extraction prompt sends a new request. Delete the folder to force a fresh analysis. The folder holds quotes from your documents, so protect it as you would the documentation.

Switch between **Azure only** and **Azure + documentation** to hide or show the documented groups, resources and links.

Enable `Architecture__AutoAnalyse=true` to submit changed documents automatically. The default is manual analysis. No credentials are included in the solution or the browser bundle.

## Configuration

Settings can be overridden with environment variables or standard ASP.NET Core command-line arguments. Use absolute paths if the two projects run from different locations.

| Environment variable | Default | Purpose |
| --- | --- | --- |
| `Architecture__SnapshotPath` | `data/snapshot.json` | Snapshot file watched by the visualiser |
| `Architecture__DocumentationPath` | `data/documentation` | Documentation folder |
| `Architecture__AnalysisCachePath` | `analysis-cache` beside the snapshot | Saved document analysis results |
| `Architecture__RefreshSeconds` | `3` | Local file polling interval in seconds |
| `Architecture__AutoAnalyse` | `false` | Analyse changed input without a button click |
| `OpenAI__Model` | `gpt-4.1-mini` | Responses API model with Structured Outputs support |
| `ASPNETCORE_URLS` | `http://localhost:5164` | Local visualiser binding |

The app uses local access by default. If you deploy it for other users, put it behind authentication and HTTPS before serving subscription topology.

Azure commands and API references: [Azure resource commands](https://learn.microsoft.com/en-us/cli/azure/resource?view=azure-cli-latest), [Azure AI deployments list](https://learn.microsoft.com/en-us/rest/api/aifoundry/accountmanagement/deployments/list?view=rest-aifoundry-accountmanagement-2025-06-01), [Activity Log alerts list](https://learn.microsoft.com/en-us/rest/api/monitor/activity-log-alerts/list-by-resource-group?view=rest-monitor-2020-10-01), [OpenAI Structured Outputs](https://developers.openai.com/api/docs/guides/structured-outputs).
