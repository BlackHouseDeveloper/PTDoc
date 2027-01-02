# PTDoc Beta Deployment

## Overview

The beta deployment uses two Azure App Services behind Cloudflare-managed custom domains. The frontend is a .NET 8 Blazor Web App using Interactive Server rendering, so it must run on Azure App Service with web sockets enabled. It is not an Azure Static Web Apps deployment.

| Role | Azure resource | Public URL |
|------|----------------|------------|
| Frontend | `ptdoc-web-prod` | `https://ptdoc.bhdevsites.com` |
| API | `ptdoc-api-plan` | `https://api-ptdoc.bhdevsites.com` |

- `ptdoc-api-plan` is the historical API Web App resource name despite its plan-like suffix; do not replace it with an assumed name without confirming the Azure Web App resource.
- Resource group: `PTDoc-prod`
- Runtime: .NET 8
- DNS provider: Cloudflare
- Hosting provider: Azure App Service
- SSL: Azure App Service Managed Certificate
- TLS binding: SNI SSL

## Azure Settings

Enable these platform settings on both App Services:

- App Service plan: Basic tier or higher; the Beta workflow deploys directly and does not require deployment slots
- HTTPS Only: enabled
- Managed Certificate: bound to the Cloudflare custom domain
- TLS/SSL binding type: SNI SSL
- Always On: enabled
- App Service Health Check path: `/health/live`
- Remote Debugging: disabled
- Snapshot Debugger: disabled; remove any installed Snapshot Debugger site extension
- Raw Web server logs, detailed error pages, failed-request tracing and application Blob logs: off on both sites. Keep platform metrics, health checks and Application Insights enabled.

Enable this frontend-only setting:

- Web sockets: enabled on `ptdoc-web-prod`
- ARR affinity: enabled on `ptdoc-web-prod`

Use `/health/live` for the Azure App Service health-check path. Reserve `/health/ready` for deployment validation and pre-QA smoke checks because Web readiness also verifies that the configured API upstream responds.

Use `ASPNETCORE_ENVIRONMENT=Beta` on both App Services so `appsettings.Beta.json` is loaded.

## Required App Settings

Set these app settings on the frontend App Service:

```text
ASPNETCORE_ENVIRONMENT=Beta
ReverseProxy__Clusters__apiCluster__Destinations__api__Address=https://api-ptdoc.bhdevsites.com/
EntraExternalId__ClientSecret=<from secret store>
APPLICATIONINSIGHTS_CONNECTION_STRING=<from the ptdoc-api-plan Application Insights component>
ApplicationInsightsAgent_EXTENSION_VERSION=~2
XDT_MicrosoftApplicationInsights_Mode=recommended
XDT_MicrosoftApplicationInsights_PreemptSdk=1
APPINSIGHTS_JAVASCRIPT_ENABLED=false
```

`Deploy Beta` stamps `PTDOC_SOURCE_SHA` and `PTDOC_RELEASE_ID` on this app from
the dispatched repository revision. Do not maintain separate manual values for
these two settings.

Set these app settings on the API App Service:

```text
ASPNETCORE_ENVIRONMENT=Beta
Database__Provider=SqlServer
Database__AutoMigrate=false
ConnectionStrings__DefaultConnection=<Azure SQL connection string>
Jwt__SigningKey=<minimum 32 character secret>
IntakeInvite__SigningKey=<minimum 32 character secret>
DataProtection__KeyBlobUri=https://<storage-account>.blob.core.windows.net/<container>/ptdoc-api-keys.xml
DataProtection__KeyVaultKeyIdentifier=https://<vault>.vault.azure.net/keys/<key-name>
BetaAccess__AllowStartupSeed=true
BetaAccess__SeedPin=<4 digit beta access PIN from secret store>
BetaAccess__SeedLockTimeoutSeconds=15
IntakeInvite__PublicWebBaseUrl=https://ptdoc.bhdevsites.com
Communication__PublicBaseUrl=https://ptdoc.bhdevsites.com
Communication__RecipientHashSalt=<random high-entropy secret>
Communication__Azure__ConnectionString=<Azure Communication Services connection string>
Communication__Azure__EmailFromAddress=<verified ACS sender>
Communication__Azure__SmsFromPhoneNumber=<ACS SMS number>
AzureStorageConnectionString=<Azure Storage connection string>
Cors__AllowedOrigins__0=https://ptdoc.bhdevsites.com
FeatureFlags__EnableAiGeneration=false
Ai__MaxOutputTokens=400
Ai__RateLimits__PermitLimit=10
Ai__RateLimits__WindowMinutes=60
BackgroundJobs__SyncRetry__Interval=00:05:00
BackgroundJobs__SyncRetry__MinRetryDelay=00:05:00
BackgroundJobs__SessionCleanup__Interval=00:30:00
```

`Deploy Beta` also stamps the same `PTDOC_SOURCE_SHA` and `PTDOC_RELEASE_ID` on
the API app. Its post-deployment gate signs in with the seeded Admin account and
requires `/diagnostics/runtime` to report the exact dispatched SHA and release
ID before the Web deployment may proceed.

AI generation is disabled by default in Beta to control Azure OpenAI spend. If AI generation is deliberately enabled for beta, keep the rate-limit settings above and also set the existing Azure OpenAI settings:

```text
FeatureFlags__EnableAiGeneration=true
AzureOpenAIEndpoint=<Azure OpenAI endpoint>
AzureOpenAIKey=<Azure OpenAI key>
AzureOpenAIDeployment=<deployment name>
AzureOpenAIApiVersion=<API version>
```

`AzureOpenAIEndpoint` must be the base HTTPS Azure resource URL only. Do not set
the full `/openai/deployments/.../chat/completions?...` request URL; AI-enabled
non-development startup rejects endpoints containing a path, query string,
fragment, or embedded credentials.

Do not commit real connection strings, signing keys, publish profiles, ACS credentials, Azure OpenAI keys, or Entra client secrets.

Enable the API App Service system-assigned managed identity before deployment. Grant it `Storage
Blob Data Contributor` on the Data Protection container and Key Vault key access for get, wrap,
and unwrap operations. Use a blob URI without SAS credentials and a versionless Key Vault key
identifier. `Deploy Beta` validates that both settings are present before replacing the running
API; preserve the key-ring blob and historical Key Vault key versions across deployments and
rotation.

The workflow deploys directly to the live Beta apps, so configure these settings on the primary App Service resources. No staging-slot settings are required.

## Seeded Beta Access

When the API runs with `ASPNETCORE_ENVIRONMENT=Beta`, startup seeds a small, idempotent access fixture for manual beta validation. These accounts are not seeded in Production.

The environment owner confirmed that `ptdoc-db-prod` on `ptdoc-sql-prod` is reserved for Beta. The API selects it through `ConnectionStrings__DefaultConnection`. The environment name does not select a database, and the deployment workflow leaves this setting in place. The separate `ptdoc-db-beta` database is not the active target. Do not repoint the API based on the suffix. Recheck the intended target before a restart because Beta startup seeding can update test records.

Because Beta uses `Database__AutoMigrate=false`, apply database migrations out-of-band before starting or redeploying the API. If the database is unreachable or migrations are pending, the API logs a warning and skips Beta access seeding for that startup.
Startup seeding is enabled only through `BetaAccess__AllowStartupSeed=true`, and is approved only while the Beta API App Service remains a controlled single-instance deployment. The seeder waits up to `BetaAccess__SeedLockTimeoutSeconds` for the SQL Server application lock. A `-1`, `-2`, or `-3` lock result is reported as `SkippedLockContention`; it is not a database failure. The single sanitized startup outcome is one of `Completed`, `AlreadyCurrent`, `SkippedLockContention`, `SkippedConfiguration`, `SkippedDatabase`, or `Failed` and includes duration plus the numeric lock result when available.
The shared Beta seed PIN is not committed; configure it through the API App Service setting `BetaAccess__SeedPin` and rotate it from Azure when needed. The current Beta PIN is managed in Azure settings.

All usernames ending in `.beta` are shared Beta access fixtures. The enabled Beta startup seed restores their configured shared PIN, clears pending PIN-change requirements, and gives the legacy PIN an unlimited migration grace period. They do not need to choose individual PINs after the normal 14-day rollout window. Additional `.beta` accounts keep their existing roles, memberships and active/inactive state. Other accounts retain the normal clinic PIN policy; Production never invokes this seed. MFA enforcement remains unchanged.

Keep Beta on a single App Service instance with autoscale disabled unless a release explicitly documents a different operating model. If scale-out is enabled, disable startup seeding first or verify the SQL lock behavior immediately after deployment.

| Username | Email | Role |
|----------|-------|------|
| `january.beta` | `january.beta@physicallyfitpt.test` | Admin |
| `dani.beta` | `dani.beta@physicallyfitpt.test` | PT |
| `pta.beta` | `pta.beta@physicallyfitpt.test` | PTA |
| `patient.beta` | `patient.beta@physicallyfitpt.test` | Patient |

The seeded clinic is `Physically Fit Physical Therapy` with slug `pfpt-beta`. The Beta seeder is authoritative for these test accounts so access remains predictable after redeploys.

The same Beta startup seed also creates a small idempotent PFPT patient directory fixture under the seeded clinic. These records use non-real `.test` email addresses and deterministic MRNs `BETA-PT-001` through `BETA-PT-004` so Beta users can validate Patients search by name, MRN, and email, open patient profiles, and start the existing intake invite workflow without creating live patient data first.

Use [PTDoc Beta QA](../BETA_QA.md) for the tester checklist, known limitations, bug report format, and beta pass/fail gate.

Required Beta database order:

1. Apply EF Core migrations out-of-band to Azure SQL.
2. Confirm `https://api-ptdoc.bhdevsites.com/health/ready` is healthy.
3. Start or restart the API App Service with `ASPNETCORE_ENVIRONMENT=Beta`.
4. Confirm the API logs show the Beta seed completed, or show a deliberate skip because another lock holder was active.
5. Validate the seeded Admin, PT, PTA, and Patient users can sign in with the configured Beta PIN.
6. Restart the API again when needed and verify no duplicate seeded users, clinic, or patient fixtures are created.

## GitHub Actions Deployment

Use the manual `Deploy Beta` workflow. It builds and tests once, deploys the API directly to the live Beta app, validates API health and all four seeded roles, and only then deploys and validates Web. Web deployment does not begin if the API deployment or post-deployment checks fail.

Required GitHub secrets:

```text
AZURE_CLIENT_ID
AZURE_TENANT_ID
AZURE_SUBSCRIPTION_ID
PTDOC_BETA_SEED_PIN
```

The first three values identify the beta-environment Azure OIDC deployment identity. `AZURE_CLIENT_ID` must be the application (client) ID of the federated identity, `AZURE_TENANT_ID` must be that identity's directory tenant, and `AZURE_SUBSCRIPTION_ID` must be the subscription containing `PTDoc-prod`. The federated credential must trust this exact GitHub environment subject:

```text
repo:BlackHouseDeveloper/PTDoc:environment:beta
```

Grant the identity the built-in `Website Contributor` role at the `PTDoc-prod` resource-group scope. The workflow reads both apps' configuration and deploys directly to their primary resources. If the resource group later contains unrelated Web resources, replace the resource-group assignment with `Website Contributor` on both target apps. App Service plan read access is not required by this direct-deployment workflow. Do not grant subscription-wide Contributor access and do not restore publish-profile credentials.

An Azure administrator can validate the identity and assignment before dispatching the workflow. Use the real IDs without committing or pasting them into issue text:

```bash
az account show --subscription "<AZURE_SUBSCRIPTION_ID>" --query '{id:id,tenantId:tenantId,state:state}'
az ad sp show --id "<AZURE_CLIENT_ID>" --query '{appId:appId,objectId:id}'
az role assignment list \
  --subscription "<AZURE_SUBSCRIPTION_ID>" \
  --assignee-object-id "<SERVICE_PRINCIPAL_OBJECT_ID>" \
  --all \
  --include-inherited \
  --query "[?roleDefinitionName=='Website Contributor'].{role:roleDefinitionName,scope:scope}"
```

Set `SERVICE_PRINCIPAL_OBJECT_ID` to the `objectId` returned by the preceding `az ad sp show` command; it is not the application (client) ID stored in `AZURE_CLIENT_ID`.

If the assignment is absent, an Azure administrator can add the resource-group-scoped role with the service principal's object ID:

```bash
az role assignment create \
  --assignee-object-id "<SERVICE_PRINCIPAL_OBJECT_ID>" \
  --assignee-principal-type ServicePrincipal \
  --role "Website Contributor" \
  --scope "/subscriptions/<AZURE_SUBSCRIPTION_ID>/resourceGroups/PTDoc-prod"
```

After confirming the Azure values, store the client, tenant, and subscription IDs as secrets on the GitHub `beta` environment, wait for Azure RBAC propagation, and rerun `Deploy Beta`. `No subscriptions found` from `azure/login` means the configured identity cannot see the configured subscription: recheck the three IDs and the role assignment. Do not set `allow-no-subscriptions: true`; every subsequent configuration-validation and deployment command requires subscription-backed Azure Resource Manager access.

`PTDOC_BETA_SEED_PIN` is masked by GitHub and is used only by the API role check and the authenticated Web release check. The Web step uses a temporary Admin cookie jar, deletes it on exit and does not follow redirects from the diagnostics endpoint. Both job summaries must show the same dispatched SHA and release ID for Beta. Keep only those summaries and the run reference as release evidence. A challenge, redirect, failed role check, missing summary or mismatch leaves verification open.

Deployment order and recovery contract:

1. Apply database migrations out-of-band.
2. Validate the live API App Service settings, then deploy the API artifact directly.
3. Verify API `/health/live`, `/health/ready`, all four seeded-role logins, and authenticated `/diagnostics/runtime` source/release parity. Do not deploy Web after an API failure or metadata mismatch.
4. Validate the live Web App Service settings, then deploy the Web artifact directly.
5. Verify Web `/health/live`, `/health/ready`, static assets, SignalR WebSocket negotiation and authenticated Web `/diagnostics/runtime`. Match the Beta environment, SHA and release ID in both job summaries before testing.

Direct deployment keeps the existing Basic plans and avoids the cost of upgrading solely for slots, but it can briefly restart the live Beta apps and has no automatic swap rollback. If post-deployment validation fails, correct the configuration or deploy a known-good repository ref again; keep database migrations backward-compatible with the version selected for recovery.

After changing Azure diagnostics settings, restart one service at a time and verify `Production Breakpoint Instrumentation Method` initialization errors are absent across two restarts. Keep normal Application Insights request and dependency telemetry enabled.

The workflow publishes:

```bash
dotnet publish src/PTDoc.Web/PTDoc.Web.csproj -c Release -o ./publish/web
dotnet publish src/PTDoc.Api/PTDoc.Api.csproj -c Release -o ./publish/api
```

## Diagnostic privacy

Keep the Application Insights agent and its connection setting. Leave `APPINSIGHTS_SNAPSHOTFEATURE_VERSION`, `SnapshotDebugger_EXTENSION_VERSION`, `InstrumentationEngine_EXTENSION_VERSION` and `XDT_MicrosoftApplicationInsights_BaseExtensions` unset. Verify the collector's `IsEnabled` flag is false if it sends a configuration heartbeat. A heartbeat alone does not show a snapshot was taken.

The linked Log Analytics workspace uses the `ptdoc-beta-telemetry-privacy` workspace transformation rule. It matches the Application Insights component's application ID against `ResourceGUID`. If the component or workspace changes, check that match and the workspace association again. Preserve other resources' transformations when updating the rule.

- The rule removes dependency details (including SQL text), most raw request URLs, selected sensitive properties and exception messages and details. It masks GUIDs and launch tokens in operation names. Use the operation ID, normalized names, dependency type, status and duration for troubleshooting.
- Transformation happens after Azure receives telemetry and only affects new records. Keep source logging restrictive. Previously collected records follow existing retention settings.
- After configuration changes have propagated, run the following in the linked workspace. Select a time range entirely after rollout. Confirm there are SQL calls, no populated SQL detail fields, and operation IDs and durations remain available. Check request counts and trace linkage too. Do not export raw telemetry to troubleshoot this check.

```kusto
AppDependencies
| where _ResourceId endswith "/resourceGroups/PTDoc-prod/providers/microsoft.insights/components/ptdoc-api-plan"
| where DependencyType startswith "SQL"
| summarize Calls=count(), WithDetails=countif(isnotempty(Data)),
            WithTrace=countif(isnotempty(OperationId)), WithTiming=countif(isnotnull(DurationMs))
        by bin(TimeGenerated, 5m)
| order by TimeGenerated desc
```

## Verify Web to SQL tracing

The Beta Web and API services send server telemetry to the `ptdoc-api-plan` Application Insights component. On the Windows Web App Service, keep the existing connection string and the [ASP.NET Core agent settings](https://learn.microsoft.com/en-us/azure/app-service/monitor-app-service?tabs=windows) listed above. The JavaScript setting keeps browser instrumentation off. Changing Web app settings can interrupt active Blazor sessions.

Send one anonymous, read-only request through Web. The clinic list passes through the reverse proxy and runs a SQL read. This check discards the response body.

```bash
trace_id=$(openssl rand -hex 16)
parent_id=$(openssl rand -hex 8)
curl --silent --show-error --max-time 30 --output /dev/null \
  --write-out "HTTP %{http_code}  trace $trace_id\n" \
  --header "traceparent: 00-$trace_id-$parent_id-01" \
  --header "Cache-Control: no-cache" \
  https://ptdoc.bhdevsites.com/api/v1/auth/clinics
```

Expect HTTP 200. In the linked Log Analytics workspace, select a time range covering the request and replace `<trace-id>` with the printed value. Allow time for ingestion. This query checks each parent ID within the same operation.

```kusto
let traceId = "<trace-id>";
let spans = materialize(
    union AppRequests, AppDependencies
    | where _ResourceId endswith "/resourceGroups/PTDoc-prod/providers/microsoft.insights/components/ptdoc-api-plan"
    | where OperationId == traceId
    | extend Service = case(AppRoleName startswith "ptdoc-web-prod", "Web",
                            AppRoleName startswith "ptdoc-api-plan", "API", "Other")
    | project Service, Type, Id, ParentId, DependencyType, Success, ResultCode, DurationMs, Target,
              HasDetails = isnotempty(Data), HasQuery = Url contains "?"
);
spans
| where Service == "Web" and Type == "AppRequests" and Success and ResultCode == "200"
| project WebId = Id, WebMs = DurationMs, WebQuery = HasQuery
| join kind=inner (spans | where Service == "Web" and DependencyType == "HTTP" and Success
    | project WebId = ParentId, HttpId = Id, HttpDetails = HasDetails) on WebId
| join kind=inner (spans | where Service == "API" and Type == "AppRequests" and Success and ResultCode == "200"
    | project HttpId = ParentId, ApiId = Id, ApiMs = DurationMs, ApiQuery = HasQuery) on HttpId
| join kind=inner (spans | where Service == "API" and DependencyType startswith "SQL"
    | project ApiId = ParentId, Success, HasDetails, Target) on ApiId
| summarize SqlCalls = count(), SqlSucceeded = countif(Success),
            BetaDb = countif(Target contains "ptdoc-sql-prod" and Target contains "ptdoc-db-prod"),
            WithDetails = countif(HasDetails or HttpDetails or WebQuery or ApiQuery)
    by WebMs, ApiMs
```

Expect at least one SQL call. Both `SqlSucceeded` and `BetaDb` should equal `SqlCalls`. Check that `WithDetails` is zero. It flags populated dependency data or a query string in either request URL.

If no row appears after ingestion, filter `AppRequests` and `AppDependencies` by that operation ID and compare the Web request, Web HTTP dependency, API request and API SQL dependency in order. Check the missing service's agent settings and destination before changing collection or privacy controls.

## Beta alerts and troubleshooting dashboard

In Azure Portal, open the shared dashboard **PTDoc Beta | Troubleshooting** in `PTDoc-prod`. Its resource name is `ptdoc-beta-troubleshooting`. The charts use App Service, hosting plan and Azure SQL metrics plus the linked Log Analytics workspace. The log tiles filter to the PTDoc Application Insights component. They show aggregates and diagnostic trace IDs without request URLs, SQL statements or exception messages.

In **Monitor → Alerts → Alert rules**, filter by the `PTDoc-prod` rule resource group and `ptdoc-beta-` resource names. All ten rules use the existing `azureapp-auto` mobile push action group. Check its recipients before testing or changing the group because Azure Service Health also uses it.

| Rule suffix | Trigger | First check |
| --- | --- | --- |
| `web-http-5xx`, `api-http-5xx` | At least one platform HTTP 5xx in five minutes | Compare platform errors and application failures. A platform failure can occur before a trace starts. |
| `web-unhealthy`, `api-unhealthy` | Average App Service health below 80% over five minutes | Check the affected site's `/health/live`, then Resource Health. |
| `api-slow` | API p95 above 2,000 ms with at least five recorded samples in five minutes | Compare API and SQL latency, then plan CPU and memory. |
| `sql-failures` | A failed SQL dependency or database connection warning in five minutes | Check recent failures and trace IDs. Retries can succeed and a warning can describe the same incident as a failed dependency. |
| `sql-connection-failed` | At least one Azure SQL system connection failure in five minutes | Check `ptdoc-db-prod` metrics and Resource Health. |
| `resource-health` | A Resource Health event on Web, API or the Beta database | Check the event status and timeline, including recovery updates. |
| `service-stopped` | A successful stop operation on either App Service | Check the Activity Log for planned maintenance. |
| `application-signals` | A worker, sync, authentication, Blazor or AI condition listed below | Find the alert's `Area` in the application monitoring section of the dashboard. |

Metric rules evaluate every minute. The three log rules evaluate every five minutes. The API chart shows the 500 ms goal from [CI](../CI.md#alerting-future). The higher Beta alert threshold reflects the observed workload. The percentile uses sampling weights and excludes health checks, Blazor connections and 4xx responses. The chart also shows low-volume intervals that cannot trigger the rule.

For an incident, set the dashboard to the UTC interval around the alert. Use the trace ID from the failures table in Application Insights, or [check the full request path](#verify-web-to-sql-tracing). Check for missing telemetry if a chart is empty. The existing liveness checks cover app instances. They do not test public DNS, TLS, Cloudflare or database readiness. No paid external URL probes are configured.

### Application monitoring

The application rule groups notifications by area. It checks the last ten minutes every five minutes. Counts represent observations. One incident may produce an HTTP error, a provider failure and an application event. Sampling can reduce counts. Never add the layers together to estimate affected users.

| Dashboard panel | What triggers a notification |
| --- | --- |
| Background workers | A failed or schema-blocked pass, an audit failure, a dead letter, three retries for one worker, or a late heartbeat. Check the delivery outcome before manually retrying anything. |
| Sync | A server or transport failure, client item error, dead letter, or three retry or status-unavailable observations of the same kind. Conflicts and recovered items are shown separately. HTTP 200 can still contain failed items. |
| Blazor | Ten disconnects, three transport errors, or a server error. A reconnect requires a previous disconnect on the same circuit. Closing a tab can also end a circuit. |
| Authentication | Ten observations of one rejection type (login or refresh HTTP 401, session rejection, or token rejection), a lockout, or an authentication service or external sign-in failure. An MFA challenge or pending approval alone does not trigger a failure alert. |
| AI | Generation or provider failures, missing configuration, invalid responses, timeouts or provider throttling. A disabled feature is not a provider failure. |

The HTTP panels also flag a 5xx or three 429 responses in one area. Use the existing Application Insights agent. Beta allows Information for the dedicated `PTDoc.Infrastructure.Observability.OperationMonitor` category. Keep messages in the form `PTDocOps <area> <signal> <count>`. Only enum values and positive integers are permitted. Preserve the Azure query allowlists when adding new codes. Do not send exception text, identifiers, prompts, generated text or credentials.

**Heartbeat timing.** Completed passes report at most once every five minutes per worker per process. A heartbeat confirms the pass ran, even when individual items failed. The rule checks the previous 48 hours for the most recent heartbeat or disabled signal. It flags gaps over 20 minutes for sync retry, appointment communication and the integration outbox, two hours for session cleanup and 36 hours for retention cleanup. Review these thresholds when changing the schedule. A disabled worker, a worker that has never reported or a gap beyond the lookback produces no stale alert. A cleared alert alone does not prove recovery.

**Deployment check.** Until API and Web containing the new instrumentation are deployed, the dashboard can only show existing HTTP, dependency and matching log signals. After `Deploy Beta`, verify both release stamps. Select 48 hours on the dashboard. Check each enabled worker after its next scheduled run and verify a disconnect and reconnect using a test browser session. Use the following aggregate check in the linked workspace. Limit the time picker to after deployment. Investigate missing events before relying on the alert. Do not trigger a lockout, interrupt a job or generate clinical content to test a rule.

```kusto
AppTraces
| where _ResourceId endswith "/resourceGroups/PTDoc-prod/providers/microsoft.insights/components/ptdoc-api-plan"
| where AppRoleName startswith "ptdoc-api-plan" or AppRoleName startswith "ptdoc-web-prod"
| where Message startswith_cs "PTDocOps "
| parse Message with "PTDocOps " Area:string " " Signal:string " " Units:long
| where Area in ("SyncRetry", "SessionCleanup", "IntegrationOutbox", "AppointmentCommunication",
                 "CommunicationRetention", "Sync", "Authentication", "Blazor", "AI")
| where Units > 0 and Signal matches regex @"^[A-Za-z]{1,32}$"
| summarize Reports=count(), LatestUTC=max(TimeGenerated) by Area
| order by Area asc
```

## Smoke Checklist

- Open `https://ptdoc.bhdevsites.com`.
- Confirm `https://ptdoc.bhdevsites.com/health/live` and `/health/ready` are healthy.
- Open `https://api-ptdoc.bhdevsites.com/health`.
- Confirm `https://api-ptdoc.bhdevsites.com/health/live` is healthy for frequent platform probes.
- Confirm `http://ptdoc.bhdevsites.com` redirects to HTTPS.
- Confirm `http://api-ptdoc.bhdevsites.com/health` redirects to HTTPS.
- Confirm frontend API calls use `https://api-ptdoc.bhdevsites.com`.
- Confirm the API App Service is still single-instance before relying on startup seeding.
- Confirm the authenticated Web and API `/diagnostics/runtime` results both report Beta, the repository SHA and the release ID shown by the `Deploy Beta` run.
- Confirm `Database__AutoMigrate=false`, `BetaAccess__AllowStartupSeed=true`, `BetaAccess__SeedLockTimeoutSeconds=15`, and `BetaAccess__SeedPin` are configured on the live Beta API App Service.
- Confirm AI generation remains disabled unless a beta pass explicitly needs it, and if enabled, confirm `Ai__RateLimits__PermitLimit=10` and `Ai__RateLimits__WindowMinutes=60`. The legacy key `Ai__RateLimits__RequestsPerHour` is still accepted for existing environments, but new settings should use `PermitLimit`.
- Confirm `https://api-ptdoc.bhdevsites.com/health/ready` is healthy before validating seeded access.
- Confirm seeded Beta users can sign in with the configured `BetaAccess__SeedPin`.
- Confirm a new signup receives the pending administrator approval message instead of a generic login failure.
- Confirm no beta network calls use `localhost`, `127.0.0.1`, `devtunnels.ms`, or temporary `azurewebsites.net` URLs.
- Confirm Blazor Interactive Server connections stay established after login and navigation.
- Confirm reconnect UI appears during an induced interruption and offers Retry or Reload when the circuit cannot resume.
- Confirm exactly one acceptable Beta seed outcome is logged for the production startup and no new Production Breakpoint instrumentation error appears after two controlled restarts.
