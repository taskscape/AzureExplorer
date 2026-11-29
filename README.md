# Azure Topology

Azure Topology is a local .NET 10 solution with a C# collector and a Blazor Server visualiser. The collector uses the Azure CLI's current default subscription. The visualiser reads the collector's file and optional architecture documentation.

## Run locally

Install the .NET 10 SDK and Azure CLI. Sign in with an identity that can read the subscription. Check the target before collecting.

~~~powershell
az account show --query "{subscription:name, default:isDefault}" --output table
dotnet build AzureArchitecture.sln
~~~

From the repository root, run the downloader in one terminal. Omit `--watch 60` for a single capture. The next capture starts 60 seconds after the preceding attempt finishes.

~~~powershell
dotnet run --project src/Downloader -- --output data/snapshot.json --watch 60
~~~

Run the visualiser in another terminal. Open [Azure Topology](http://localhost:5164/).

~~~powershell
dotnet run --project src/Visualiser --no-launch-profile
~~~

The browser refreshes when the snapshot changes. The capture time is shown in the sidebar. If a later capture is unavailable or invalid, the visualiser keeps the last usable capture in memory and shows its status. The downloader writes successful captures atomically and pins each collection pass to the subscription it resolved at the start.

## Explore the map

- Select a resource group to inspect its connections. Use its open button or the sidebar to see individual resources and cross-group peers.
- Open a resource to see its child resources and the links into and out of that composition. Open a child or an endpoint to continue exploring.
- Use **Resource map** to show every identified resource and its directed relationships on one chart.
- Use **All resources** to search the full inventory, including child resources and referenced resources that Azure did not return directly.
- The arrow points from dependent to dependency for a dependency, from sender to receiver for a flow, and from the containing property to its target for a generic reference. The inspector gives the exact Azure property or a cited document excerpt. **Data flow only** filters out dependencies and generic references.

The collector reads the ARM inventory, provider resource details, embedded children and selected child collections. It includes explicit ARM IDs, known configurations such as Application Insights to Log Analytics, and external ARM references. Child coverage depends on the resource provider. The collector lists additional children for supported Azure Web, SQL, Storage, Service Bus, Event Hubs, Cosmos DB, Azure AI Services, Communication Services, Virtual Network, Front Door and Container Apps resource types. The map reflects configuration and documentation. Request traces, traffic volume, data-plane objects and application-level calls without supporting evidence require additional data sources.

## Analyse documentation

Put documents in `data/documentation` or set a different folder. The reader searches subdirectories and accepts plain text, Markdown, reStructuredText, AsciiDoc, JSON, YAML, XML, CSV, Bicep, Terraform, Mermaid, PlantUML and Word documents. Word extraction uses the text in the main body. Files over 256 KiB and files beyond the first 100 supported readable documents are skipped. Use resource names, ARM IDs or group names in the documentation to help match the right endpoints.

Make `OPENAI_API_KEY` available to the visualiser process through your environment or secret manager, then click **Analyse documents**. This sends excerpts and a shortlist of resource names, types, groups and parent names to the OpenAI Responses API. Only place documentation approved for this processing in the configured folder. The analyser accepts links whose endpoints match the snapshot and whose evidence is a verbatim excerpt. It labels each link with its source document and caches results in memory. Changing the relevant resource inventory or documentation invalidates stale links. If analysis fails, the Azure map stays usable and the visualiser reports the failure.

Enable `Architecture__AutoAnalyse=true` to submit changed documents automatically. The default is manual analysis. No credentials are included in the solution or the browser bundle.

## Configuration

Settings can be overridden with environment variables or standard ASP.NET Core command-line arguments. Use absolute paths if the two projects run from different locations.

| Environment variable | Default | Purpose |
| --- | --- | --- |
| `Architecture__SnapshotPath` | `data/snapshot.json` | Snapshot file watched by the visualiser |
| `Architecture__DocumentationPath` | `data/documentation` | Documentation folder |
| `Architecture__RefreshSeconds` | `3` | Local file polling interval in seconds |
| `Architecture__AutoAnalyse` | `false` | Analyse changed input without a button click |
| `OpenAI__Model` | `gpt-4.1-mini` | Responses API model with Structured Outputs support |
| `ASPNETCORE_URLS` | `http://localhost:5164` | Local visualiser binding |

The app uses local access by default. If you deploy it for other users, put it behind authentication and HTTPS before serving subscription topology.

Azure commands and API references: [Azure resource commands](https://learn.microsoft.com/en-us/cli/azure/resource?view=azure-cli-latest), [Azure AI deployments list](https://learn.microsoft.com/en-us/rest/api/aifoundry/accountmanagement/deployments/list?view=rest-aifoundry-accountmanagement-2025-06-01), [Activity Log alerts list](https://learn.microsoft.com/en-us/rest/api/monitor/activity-log-alerts/list-by-resource-group?view=rest-monitor-2020-10-01), [OpenAI Structured Outputs](https://developers.openai.com/api/docs/guides/structured-outputs).
