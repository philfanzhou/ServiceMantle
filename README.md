# ServiceMantle

ServiceMantle is a shared .NET 10 library for reusable service-management foundations used by ASP.NET Core services.

Current status: **early development**. What each package currently delivers is documented in the sections below and in [docs/contracts](docs/contracts), together with the explicit non-guarantee subsections that bound it; those sections are the status, not a separate delivery matrix. Everything outside the core package is optional and inert until a host registers it explicitly, so a capability being documented does not mean it is enabled. Public APIs, defaults, and the package layout can still change, and nothing here is a production-readiness, completeness, or security-review claim. Container-backed provider tests are opt-in and run only where Docker and their environment variables are available; see [Local build commands](#local-build-commands).

`ServiceId` is a stable deployment-level identifier shared by all instances of one service. `InstanceId` identifies one running instance for runtime diagnostics and must not be used as a substitute for `ServiceId`.

The audited SignaCore migration/deletion gate is documented in [docs/signacore-legacy-migration/README.md](docs/signacore-legacy-migration/README.md); its machine-readable inventory pins the reviewed SignaCore commit, behavior evidence, replacement mapping, retained product boundaries, blockers, and staged #106 deletion tasks.

## Phase 1 scope

- bootstrap
- installation
- configuration
- administration abstraction
- auditing
- observability
- discovery

## API key authentication

The optional `ServiceMantle.ApiKey` package registers a named ASP.NET Core service authentication scheme,
explicit scope policies, a static or host-owned caller registry, and a destination-bound HTTP client.
It does not register public management routes or grant access to user resources. See the
[contract and migration notes](docs/contracts/api-key.md).

## Structured logging identity context

`ServiceMantle.Web` registers a singleton `ServiceLogContext` with the host identity. Its standard `ILogger` scope always emits `ServiceName`, `ServiceVersion`, and `InstanceId` as structured fields. `ServiceName` is the normalized `ServiceId`; `ServiceVersion` can be supplied explicitly and otherwise falls back to the entry assembly informational version, assembly version, then `unknown`.

For the common per-start identity, `InstanceId.CreateRandom(ServiceId.Parse("catalog"))` generates the normalized service id, a hyphen, and 32 lowercase hexadecimal random characters - always valid, distinct on every call, and free of machine or process information. Deployments needing a stable identity across restarts supply their own `InstanceId`.

```csharp
builder.AddServiceMantle(
    ServiceId.Parse("catalog"),
    InstanceId.Parse("catalog-01"),
    serviceVersion: "1.2.3");

var context = app.Services.GetRequiredService<ServiceLogContext>();
using (context.BeginScope(logger, new Dictionary<string, object?>
{
    ["Operation"] = "bootstrap",
}))
{
    logger.LogInformation("Starting operation");
}
```

Extension fields are limited to 32, require non-null values and identifier-style names, and cannot duplicate or override the four protected identity fields `ServiceName`, `ServiceVersion`, `InstanceId`, and `CorrelationId` (matching is case-insensitive). Disposing the returned handle ends the scope; standard `ILogger` async scope semantics keep concurrent execution contexts isolated. This context does not sanitize extension values or configure a logging sink, so callers remain responsible for passing only values safe for their providers.

## Consumer reference skeleton

[`samples/ServiceMantle.ReferenceService`](samples/ServiceMantle.ReferenceService/README.md) is a
minimal consumer-owned host with its own DbContext, migration, setting definitions and contributor
implementations. By default it exposes only a skeleton root response and takes no database side
effect at startup: it neither creates nor migrates a file, runs no setup contributor, provisions no
administrator, and maps no management, health, or telemetry endpoint. Its external management
identity provider is a placeholder that always fails closed, and the Setup, health, and management
capabilities are not wired into the running sample.

One startup path is opt-in. When every SQLite startup deployment input is stated explicitly, the
sample validates the declared single-instance deployment, prepares a missing file target only when
that is explicitly permitted, and runs its own migration executor before the host finishes starting;
the gate stays off otherwise. See
[the sample README](samples/ServiceMantle.ReferenceService/README.md#explicit-sqlite-startup-deployment)
for the exact inputs, ordering, failures, and limits, and the same README for ownership boundaries,
smoke tests, and the separate integration tasks. This is not a production template.

## Core OpenTelemetry instrumentation

Install the optional `ServiceMantle.Diagnostics` package and opt in after the host identity is
registered:

```csharp
builder.Services
    .AddServiceMantle(
        ServiceId.Parse("catalog"),
        InstanceId.Parse("catalog-01"),
        serviceVersion: "1.2.3")
    .AddOpenTelemetryInstrumentation();
```

The registration creates one tracing provider for ASP.NET Core and `HttpClient` instrumentation and
one metrics provider for .NET runtime instrumentation. It adds no exporter, network destination,
background export worker, sampling policy, or batching policy. Omitting the call leaves both
providers unregistered. A deployment can keep an otherwise shared composition path disabled, or
select individual instrumentations explicitly:

```csharp
serviceMantle.AddOpenTelemetryInstrumentation(options =>
{
    options.Enabled = false;
    options.EnableAspNetCoreTracing = true;
    options.EnableHttpClientTracing = true;
    options.EnableRuntimeMetrics = true;
});
```

ServiceMantle replaces the OpenTelemetry resource with exactly `service.name`, `service.version`, and
`service.instance.id`, using the same values as `ServiceLogContext.ServiceName`, `ServiceVersion`, and
`InstanceId`. These options cannot add resource attributes. Equivalent repeated registrations are
idempotent; an enabled registration that selects no instrumentation or repeated registrations with
different effective settings fail when the host starts, before ServiceMantle instrumentation is
activated. This validation also covers framework DI/Options that resolves a provider before hosted
startup callbacks run. Providers and their instrumentation are disposed with the host, and disposal
failures remain observable to the caller.

Instrumentation-generated span and metric attributes are controlled by the upstream OpenTelemetry
packages, not by the ServiceMantle resource whitelist. This package does not guarantee their
sensitivity or cardinality, export success, sampling behavior, or any mapping between W3C trace
identity and the ServiceMantle Correlation ID.

## Fixed service and installation metrics

Opt in with `serviceMantle.AddServiceMantleMetrics()`. This creates a metrics provider and one
host-owned `ServiceMetrics` publisher; it is independent of
`AddOpenTelemetryInstrumentation()` and adds no exporter, database polling or background work.
Repeating the call is idempotent. Omitting it leaves these instruments unregistered.

The meter is `ServiceMantle`, contract version `1.0.0`. Both observable gauges use unit `1`:

| Instrument | Point tags | Values |
| --- | --- | --- |
| `servicemantle.service.info` | None | Always 1 |
| `servicemantle.installation.phase` | `phase` only | Four 0/1 points: `unknown`, `bootstrap_configuration`, `pending_setup`, `completed` |

Each phase collection is one-hot, initially `unknown`. Identity is carried only by the existing
immutable resource fields `service.name`, `service.version`, and `service.instance.id`. The consumer
publishes a phase after observing its authoritative state, and clears it when that state is unknown:

```csharp
var metrics = serviceProvider.GetRequiredService<ServiceMetrics>();
metrics.SetPhase(ServiceStartupPhase.PendingSetup);
// After the consumer confirms committed setup completion:
metrics.SetPhase(ServiceStartupPhase.Completed);
// If the consumer can no longer determine the current phase:
metrics.SetUnknown();
```

There is no request/user/credential/custom-tag or arbitrary phase-string API. Invalid enum values
throw a safe exception without replacing the previous observation. Concurrent updates and collection
preserve a complete one-hot phase set. The SDK view explicitly allows only the declared point tags
and limits information/phase cardinality to 1/4 respectively; the publisher emits exactly five
series per host resource. Different hosts in one process export only their own Meter objects;
external same-name meters are dropped. Host disposal closes only that host's publisher.

Identity fields must be non-secret deployment metadata. These bounds do not cover fleet size,
historical identities, upstream runtime/HTTP metrics, consumer-added resources/views/meters or
backend retention. This is the last explicitly published observation, not a fresh database read or
proof of persistent installation status. The consumer controls its correctness and freshness.

## Fixed telemetry authentication

Register `new FixedRemoteTelemetryAuthenticationResolver("collector-auth", "Authorization", value)`
explicitly as `IRemoteTelemetryAuthenticationResolver`. Exact ordinal lookup returns an immutable
header; all misses return false/null. Names are 1–128 ASCII letters/digits or `._-`, header names
are 1–128 HTTP tokens, and values are nonempty without CR/LF. No trimming or configuration lookup
occurs. Diagnostics and ToString reveal no captured name or value; successful header.Value is
an explicit secret channel. Rotation, memory erasure and caller serialization are caller-owned.

## Optional OTLP exporter

`ServiceMantle.Diagnostics` ships the official
`OpenTelemetry.Exporter.OpenTelemetryProtocol` 1.18.0 exporter; no extra package reference is
needed. Traces and metrics are disabled independently by default, and referencing the package
without calling `AddOpenTelemetryOtlpExporter` registers nothing OTLP-owned. An all-disabled
registration creates no telemetry provider, exporter, authentication lookup, network connection, or
background export activity.

```csharp
serviceMantle.AddOpenTelemetryOtlpExporter(options =>
{
    options.Traces.Enabled = true;
    options.Traces.Protocol = OtlpProtocol.Grpc;
    options.Traces.Endpoint = new Uri("https://collector.example.com:4317/");
    options.Traces.AuthenticationHeaderName = "primary-otlp";
    options.Traces.ExportTimeout = TimeSpan.FromSeconds(10);
    options.Traces.BatchDelay = TimeSpan.FromSeconds(5);
    options.Traces.MaxQueueSize = 2_048;
    options.Traces.MaxExportBatchSize = 512;

    options.Metrics.Enabled = true;
    options.Metrics.Protocol = OtlpProtocol.HttpProtobuf;
    options.Metrics.Endpoint = new Uri("https://collector.example.com:4318/v1/metrics");
    options.Metrics.AuthenticationHeaderName = "primary-otlp";
});
```

When authentication is configured, register an `IRemoteTelemetryAuthenticationResolver` (core
`ServiceMantle.Diagnostics`; no provider-named using is required to implement it). Its
`TryResolve` receives the non-secret lookup name stored in options and returns a
`RemoteTelemetryAuthenticationHeader` carrying the HTTP header name and value. The header value
is resolved only for an enabled exporter and passed through the official
`OtlpExporterOptions.Headers` entry. ServiceMantle exceptions and option diagnostics do not include
the header value or URI user-info/query components.

Endpoints must be absolute HTTP(S) URIs with a host and without user information, query strings, or
fragments; transport security is the deployment's choice. Signal-specific endpoints are passed to
the official exporter as-is; standard OTLP/HTTP collectors commonly use `/v1/traces` and
`/v1/metrics`. Export timeout is bounded to 1–30 seconds, batch or
collection delay to 100 ms–30 seconds, trace queue size to 100–50,000, and trace batch size to
1–1,000 without exceeding the queue.

ServiceMantle does not add a retry loop. Retry behavior, export failures, batching workers, and host
shutdown belong to the pinned upstream exporter and OpenTelemetry SDK. The bounded queue does not
guarantee delivery, exactly-once export, or loss-free operation during network failures. This package
does not export logs, configure mTLS certificate lifecycles, run a collector, or own the consuming
application's complete telemetry pipeline.

### Setting-driven OTLP endpoint

`AddOpenTelemetryOtlpExporterFromSettings` drives the same exporters from an activated setting
snapshot's `opentelemetry.otlp_endpoint` value (a fixed library key, non-sensitive). The optional
configuration still selects which signals are enabled and every remaining option; the
classification owns every enabled signal's endpoint:

```csharp
// snapshot: an activated ServiceSettingSnapshot, read by the consumer's own loader.
var otlpState = serviceMantle.AddOpenTelemetryOtlpExporterFromSettings(
    snapshot,
    options => options.Traces.Protocol = OtlpProtocol.Grpc);
```

A usable endpoint registers the exporters through the existing explicit entry and its validation
rules. An empty value registers no exporter, provider, resolver, or background activity at all —
even when the optional configuration enabled signals. An unusable value (not an absolute HTTP(S)
URI without user info, query, or fragment) does the same, and the returned `OtlpSettingState` carries
a value-free category (`enabled`, `disabled`, `endpoint_invalid`) for the consumer's post-startup
warning. The strict update validation (`otlp.invalid_endpoint`) is the management rule; the
startup classification deliberately tolerates values an older release already stored. Not
guaranteed: remote reachability or export success (the upstream exporter's semantics apply), and
changes take effect only after a restart.

## Authorized Prometheus endpoint

`ServiceMantle.Diagnostics` also exposes metrics from meters already selected by the consuming
host. The capability is disabled by default, registers nothing until
`AddOpenTelemetryPrometheusEndpoint` is called, and requires an existing authorization policy when
enabled:

```csharp
builder.Services.AddAuthorization(options =>
    options.AddPolicy("metrics.read", policy =>
        policy.RequireAuthenticatedUser().RequireClaim("scope", "metrics")));

builder.Services
    .AddServiceMantle(
        ServiceId.Parse("catalog"),
        InstanceId.Parse("catalog-01"))
    .AddOpenTelemetryPrometheusEndpoint(options =>
    {
        options.Enabled = true;
        options.AuthorizationPolicyName = "metrics.read";
        options.EndpointPath = "/metrics";
    });

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapServiceMantlePrometheusEndpoint();
```

The endpoint accepts only authorized `GET` and `HEAD` requests on one exact absolute,
single-segment path. It returns the content type produced by the official
`OpenTelemetry.Exporter.Prometheus.AspNetCore` 1.18.0-beta.1 exporter. Scrape responses are limited
to 4 MiB and four concurrent requests; excess work returns an empty `503` response. Request
cancellation and host shutdown are propagated to the response pipeline, and a stopping host rejects
new scrapes. Invalid paths, missing policies, duplicate mappings, route collisions, and conflicting
registrations fail when the host starts.

ServiceMantle disables exporter-generated scope and target-info labels and does not add label mapping
options. It does not add route, service identity, tenant, user, trace/span identity, exception text,
or request values as labels. This boundary does not sanitize or constrain meters, instruments, or
labels registered by the consuming service. The package does not create an authentication scheme or
authorization policy, configure a push gateway, provide storage, alerts, or dashboards, or guarantee
binary compatibility with later prerelease exporter versions.

## Migrating from the separate OTLP and Prometheus packages

`ServiceMantle.OpenTelemetry.Otlp` and `ServiceMantle.OpenTelemetry.Prometheus` are no longer
published. Their implementation ships inside the diagnostics package, published as
`ServiceMantle.Diagnostics` since the package-identifier rename (`ServiceMantle.OpenTelemetry`
before that rename):

- Replace both package references with a single `ServiceMantle.Diagnostics` reference. Already
  published versions of the retired package ids are untouched; they simply receive no new versions.
- Public type names, registration entry points, defaults, error codes, and configuration
  validation are unchanged, so no source edit is required for the exporter surface itself beyond
  the `using` directives: the exporter types now live in the `ServiceMantle.Diagnostics.Export.Otlp`
  and `ServiceMantle.Diagnostics.Export.Prometheus` namespaces. The two provider-neutral contracts
  `IRemoteTelemetryAuthenticationResolver` and `RemoteTelemetryAuthenticationHeader` moved to the
  core `ServiceMantle.Diagnostics` namespace; see `NAMING_MIGRATION.md` for the full rename mapping.
- Recompile. The types moved to a different assembly, so binaries compiled against the retired
  assemblies do not bind to the merged one.
- Installing `ServiceMantle.Diagnostics` now brings the OTLP and Prometheus exporter drivers in
  transitively. Dependency isolation between the two exporters and the base instrumentation is
  intentionally no longer offered. What is still guaranteed is that neither exporter activates
  until its own registration call is made, and that `ServiceMantle` and `ServiceMantle.Web`
  remain free of every exporter dependency.

## Migrating to the capability-named package identifiers

The adapter package identifiers, assembly names, and project directories are aligned with the
capability namespaces they own. Five packages were renamed; the core package `ServiceMantle`, the
six `ServiceMantle.Database.*` provider packages, and every type name, namespace, public API, and
runtime behavior are unchanged:

| Retired package id | Renamed package id | Owes |
| --- | --- | --- |
| `ServiceMantle.AspNetCore` | `ServiceMantle.Web` | `Web.*` |
| `ServiceMantle.Consul` | `ServiceMantle.Discovery` | `Discovery.Registration`, `Discovery.Configuration` |
| `ServiceMantle.Serilog` | `ServiceMantle.Logging` | `Logging.Pipeline`, `Logging.Remote` |
| `ServiceMantle.OpenTelemetry` | `ServiceMantle.Diagnostics` | `Diagnostics.Instrumentation`, `Diagnostics.Export.Otlp`, `Diagnostics.Export.Prometheus` |
| `ServiceMantle.Persistence.EntityFrameworkCore` | `ServiceMantle.Persistence.Relational` | `Persistence.Relational.*` |

- Replace the `PackageReference` entries only: the `using` directives keep compiling because the
  namespaces and type names are untouched. Which technology an adapter implements stays visible
  in the type names (`ConsulClientConfiguration`, `SerilogOptions`, `OpenTelemetryOptions`,
  `EfCoreServiceSetupCodeStore`) and in each package's description and dependency metadata.
- Recompile. The assemblies were renamed, so binaries compiled against the retired package ids do
  not bind to the renamed ones.
- Already published versions of the retired package ids are untouched and remain installable;
  they simply receive no new versions.
- The capability namespaces listed against the core package (`ServiceMantle.Discovery`,
  `ServiceMantle.Logging`, `ServiceMantle.Diagnostics`) continue to ship in the core assembly, as
  they always have; the renamed packages own only their sub-namespaces. See
  `NAMING_MIGRATION.md` for the full rename mapping.

## Explicit forwarded-header trust

Forwarded headers are disabled unless both registration and middleware insertion are explicit. The
configuration requires at least one trusted proxy address or CIDR and a non-null `ForwardLimit` from
1 through 10:

```csharp
builder.Services
    .AddServiceMantle(ServiceId.Parse("catalog"), InstanceId.Parse("catalog-01"))
    .AddForwardedHeaders(options =>
    {
        options.KnownProxies = ["10.0.0.10"];
        options.KnownIPNetworks = ["2001:db8:1234::/64"];
        options.AllowedHosts = ["admin.example.com", "*.internal.example.com"];
        options.ForwardLimit = 2;
    });

var app = builder.Build();
app.UseServiceMantleForwardedHeaders();
```

ServiceMantle creates a private immutable startup snapshot and a dedicated framework
`ForwardedHeadersOptions` instance. It always enables `X-Forwarded-For` and `X-Forwarded-Proto`,
requires header-count symmetry, and enables `X-Forwarded-Host` only when `AllowedHosts` is non-empty.
The framework's implicit loopback trust is removed. Top-level allow-all hosts, ports, invalid or
duplicate normalized values, enumeration failures, and conflicting repeated registrations fail at
application composition or startup without echoing the submitted lists.

Right-to-left chain processing, the first-unknown-hop stop, IPv4-mapped IPv6 handling, host wildcard
and IDN matching, original headers, and truncation use the .NET 10 Forwarded Headers Middleware
semantics. This capability does not configure a proxy, firewall, Host Filtering Middleware, HSTS, or
HTTPS redirection, and it cannot prevent consumers or environment variables from separately enabling
the framework middleware.

## Management paths and startup phase gate

Opt in on the ServiceMantle builder, then put the gate after routing and before endpoint execution:

```csharp
serviceMantle.AddServiceMantlePhaseGate(options =>
{
    options.ManagementPathPrefix = "/management";
    options.SnapshotTimeout = TimeSpan.FromSeconds(1);
});
// Register the consumer's read-only IServiceHealthSnapshotSource when state is available.
var app = builder.Build();
app.UseRouting();
app.UseServiceMantlePhaseGate();
var management = app.MapServiceMantleManagementGroup();
management.MapGet("/status", GetSafeStatus)
    .WithServiceMantleManagementSurface(ManagementSurface.Status);
management.MapPost("/bootstrap", ConfigureBootstrap)
    .WithServiceMantleManagementSurface(ManagementSurface.Bootstrap);
management.MapPost("/setup", CompleteSetup)
    .WithServiceMantleManagementSurface(ManagementSurface.Setup);
management.MapGet("/settings", ReadSettings)
    .WithServiceMantleManagementSurface(ManagementSurface.Management)
    .RequireServiceMantleManagementAdmin();
```

The handlers are consumer-owned examples, not endpoints supplied by this capability. Authentication,
authorization, rate limiting and response-header policies remain separately required where applicable;
the phase gate does not choose their relative middleware order. Status must be read-only GET/HEAD
and return a safe projection. The gate never bypasses endpoint authorization.

Prefixes are trimmed, lowercased and stripped of one trailing slash. They must be non-root absolute
paths of at most 128 ASCII characters with only letters, digits, `_` and `-` within nonempty segments.
Encoding, dot segments, repeated separators, backslashes, query/fragment syntax and overlap with
`/health` are rejected. Equivalent repeated registrations are idempotent. Invalid/conflicting options,
missing/duplicate middleware use, mismatched surface metadata, unclassified literal management routes,
dynamic first management children and duplicate management route text with overlapping methods fail
at startup. Standard ASP.NET Core owns other route-constraint/custom-matcher ambiguity checks.

| Observed state | Additional surfaces allowed |
| --- | --- |
| BootstrapConfiguration, migration NotStarted or Succeeded | Bootstrap |
| PendingSetup, migration Succeeded, database Reachable | Setup |
| Completed, migration Succeeded, database Reachable | Management and unmarked business endpoints |
| Migration Running/Failed, all other combinations, absent/failed/timed-out source | None |

The library's mapped live/readiness endpoints and read-only Status are available in every state.
Live/Status do not resolve the state source; readiness retains its existing probe behavior. Only
library health metadata enables this exception: arbitrary endpoints with health-looking paths do
not bypass the gate. Bootstrap remains available with an unreachable database so initial
configuration can be supplied. Unmarked routes within the management prefix are denied. Unmatched
requests return 404; phase rejection returns 503 with only `service.phase.unavailable` and no-store.

Each other request obtains one immutable `ServiceHealthSnapshot` from the existing consumer-owned
`IServiceHealthSnapshotSource`. Concurrent phase changes do not rewrite that request's decision or
revoke requests already admitted using an earlier snapshot. Source errors, internal cancellation and
asynchronous timeouts fail closed; request cancellation propagates separately. Timeout is configurable
from 50 ms to 30 seconds and bounds waiting after the source yields, not synchronous blocking or work
that ignores cancellation. This capability does not validate source freshness, run setup/migration,
or govern middleware that short-circuits before the gate. Runtime route reconfiguration is outside
startup validation; per-request path/metadata checks still reject mismatches conservatively.

### Shared management entries

`AddServiceMantleManagementEntries` adds an opt-in convention for the finite set of management
entries that share one baseline — installation status, Bootstrap create and update, Setup status and
completion, and session login, logout, and read. `MapServiceMantleManagementEntry` maps one entry at
its fixed path and methods under the root configured by `AddServiceMantleManagementApiV1`, with the
method-aware phase admission, the fixed anonymous or policy authentication rule, the named rate-limit
policy, the security response headers, and, for unsafe methods, the fixed
`X-ServiceMantle-Request: 1` guard already applied.

```csharp
app.MapServiceMantleManagementEntry(
    ManagementEntryKind.InstallationStatus,
    ReadInstallationStatus);
```

Entries are mapped beside the protected `MapServiceMantleManagementApiV1` group, never inside it, so
an anonymous entry cannot be used to weaken that group. The convention maps no handler of its own; a
duplicate kind, a wrong path or method, a downgraded convention, or a missing capability fails before
the host starts. See [docs/contracts/management-entries.md](docs/contracts/management-entries.md).

### Anonymous installation status

`AddServiceMantleInstallationStatus` and `MapServiceMantleInstallationStatus` serve the one entry
ServiceMantle implements itself:

```csharp
builder.Services
    .AddServiceMantle(ServiceId.Parse("catalog"), InstanceId.Parse("catalog-01"))
    .AddServiceMantleManagementApiV1()
    .AddServiceMantleInstallationStatus();

var app = builder.Build();
app.UseServiceMantlePipeline();
app.MapServiceMantleInstallationStatus();
```

`GET` and `HEAD {versionedRoot}/status` are anonymous in every phase, so the phase gate admits them
without reading a snapshot. The handler parses nothing. It reads the consumer health source once,
the local Bootstrap status once, and one process-local restart latch, and answers `200` with exactly
`phase`, `migrationStatus`, `databaseStatus`, `bootstrapConfigured` and `restartRequired` in fixed
lower snake case. An absent or failing source, a damaged Bootstrap file, a combination the two
sources contradict, an internal failure and an internal timeout all answer
`503 {"errorCode":"management.status.unavailable"}`; caller cancellation propagates its original
token. `HEAD` answers the same status and headers with no body. No ServiceId, InstanceId, provider,
server version, connection string, MasterKey, file path, or source error code is projected. The
restart latch is process-local, starts false, is set only by a successful local Bootstrap write in
this process, and resets on restart. See
[docs/contracts/management-installation-status.md](docs/contracts/management-installation-status.md).

### Anonymous Setup status and completion

`MapServiceMantleSetup` serves `GET`/`HEAD`/`POST {versionedRoot}/setup` and requires an explicit
consumer transaction executor:

```csharp
app.MapServiceMantleSetup(async (httpContext, setupCode, cancellationToken) =>
{
    await using var scope = httpContext.RequestServices
        .GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
    var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
    // validate read-only, orchestrate, stage the consumption, save once, commit
});
```

The read entry projects exactly `{"status":"pending"}` or `{"status":"completed"}` from the existing
installation authority; `HEAD` answers the same status and headers with no body. The completion
entry answers the fixed management `409` for an already completed installation without parsing the
supplied code, so a replay is a stable boundary. Otherwise it accepts only `application/json` with
an optional UTF-8 charset, no query string, no content encoding, at most 4 KiB of raw body, JSON
depth at most 4, and exactly one case-sensitive top-level `code` string holding the existing
32-character Base64URL Setup Code, never trimmed.

The executor owns the shared unit of work: a fresh scope and clean `DbContext`, a read-only
`ValidateAsync`, `ServiceSetupOrchestrator`, `StageConsumeAsync`, one `SaveChangesAsync`, then
commit. It may report `Committed` only after that commit, and the endpoint answers `204` only then -
core orchestrator success and `SetupCodeConsumptionResult.IsStaged` still mean staged, not
committed. A rejected code answers `401 {"errorCode":"management.setup.credential_invalid"}` with no
sub-reason; a store, orchestrator, save, commit, cleanup or internal timeout failure answers
`503 {"errorCode":"management.setup.unavailable"}`; caller cancellation propagates its original
token. See [docs/contracts/management-setup.md](docs/contracts/management-setup.md).

A second overload, `MapServiceMantleSetup(SetupInputExecutor?)`, accepts one consumer-defined
installation input object next to the code when the first installation must submit values (for
example an initial administrator credential) inside the same one-shot transaction:

```csharp
app.MapServiceMantleSetup(async (httpContext, setupCode, input, cancellationToken) =>
{
    await using var scope = httpContext.RequestServices
        .GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
    var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
    // validate the code read-only first, then read input.RootElement, orchestrate,
    // stage the consumption, save once, commit
    _ = input.RootElement; // the request's "input" object; valid only during this call
});
```

The body of this overload must be `{"code":"<32-char Base64URL>","input":{...}}` - both properties
case-sensitive and in any order - with `application/json`, no query string, no content encoding, at
most 16 KiB of raw body, and JSON depth at most 8. ServiceMantle never interprets, logs, echoes, or
stores the input content: the `SetupInput` is marked as a sensitive log value, is released right
after the executor returns or throws, and reading it afterwards throws `ObjectDisposedException`.
The executor must validate the code read-only before the input's semantic content may influence the
answer, so callers without the code cannot probe the input validation rules through the 400/401
split. Note that a literal `app.MapServiceMantleSetup(null)` no longer compiles once both overloads
exist; pass the lambda or a typed `null` instead.

### Management session login, read, and logout

`MapServiceMantleManagementSession` serves `POST {versionedRoot}/session/login`,
`GET`/`HEAD {versionedRoot}/session`, and `POST {versionedRoot}/session/logout`, and requires an
explicit consumer login adapter:

```csharp
app.MapServiceMantleManagementSession(async (httpContext, cancellationToken) =>
{
    var credentials = await ReadCredentialsAsync(httpContext, cancellationToken);
    httpContext.RequestServices.GetRequiredService<MyScopedCredentialAccessor>().Set(credentials);
    return await ManagementIdentityProviderInvoker.InvokeAsync(
        httpContext.RequestServices.GetRequiredService<IManagementIdentityProvider>(),
        cancellationToken);
});
```

ServiceMantle defines no universal credential schema: it admits at most 64 KiB of raw body, counted
while the body is read so a chunked request with no declared length meets the same limit, rejects a
query string and a content encoding, and hands the adapter the admitted copy - readable in full
through `Request.Body` or `Request.BodyReader` - under a login budget that covers the body read and
the adapter call together, defaults to 10 seconds, and accepts 100 milliseconds through 30 seconds.
An oversized body and a host's own `413` are the fixed `400 management.request.invalid` and run no
adapter. The adapter puts credentials only into its own trusted scoped accessor and calls the
existing provider SPI, which still receives no credential object. Only an authenticated result
followed by a completed fixed-scheme sign-in answers `204` with one cookie; an unauthenticated
result keeps the existing session `401`; a failed, null or invalid result, an adapter exception, a
body read failure, an internal cancellation, an internal timeout and a failed sign-in all answer
`503 {"errorCode":"management.session.unavailable"}`, and a consumer-supplied provider error code is
never forwarded. A sign-in that already appended a complete or chunked ticket before it failed is
rolled back to the `Set-Cookie` snapshot taken before it started, so the failed response carries no
part of that ticket and keeps the unrelated cookies it already had, in their original order. A
response that already started is left exactly as it was sent, and a restore that cannot be applied
aborts the connection instead of completing a response that still carries part of the ticket.

The current-session read and the logout require any legitimate ServiceMantle management identity,
not Admin. The read answers exactly `authenticated`, the UTC `expiresAtUtc`, and the defined
permission names in their fixed order, and omits the operator identifier, display name, source,
claims and ticket material; `HEAD` answers the same status and headers with no body. Logout answers
`204` once this client's cookie deletion is on the response — it is local and stateless and revokes
no copied ticket. See [docs/contracts/management-session.md](docs/contracts/management-session.md).

## Isolated setup and management rate limiting

Rate limiting is opt-in and registers two named sliding-window policies without a global limiter:

```csharp
builder.Services
    .AddServiceMantle(ServiceId.Parse("catalog"), InstanceId.Parse("catalog-01"))
    .AddRateLimiting(options =>
    {
        options.Setup.PermitLimit = 5;
        options.Management.PermitLimit = 120;
    });

var app = builder.Build();
app.UseServiceMantleForwardedHeaders(); // when the trusted-proxy capability is configured
app.UseRouting();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

app.MapPost("/setup/complete", CompleteSetup)
    .RequireRateLimiting(RateLimitingDefaults.SetupPolicyName);
app.MapGet("/management/status", GetManagementStatus)
    .RequireRateLimiting(RateLimitingDefaults.ManagementPolicyName);
```

`servicemantle.setup` allows 5 requests per minute by default. It partitions by the normalized
`RemoteIpAddress` produced by the configured trusted-proxy boundary, and uses one `unknown-client`
partition when no address is available. It never reads a request Header as an IP fallback.

`servicemantle.management` allows 120 requests per minute by default. A principal with a valid
ServiceMantle management identity is partitioned by a fixed-length SHA-256 projection of its
normalized operator source and ID. An unauthenticated or invalid principal falls back to a separate
trusted-client partition, so management and setup buckets never overlap.

Both policies use six segments by default and always set `QueueLimit` to zero. Permit limits may be
configured from 1 through 60 for setup and 1 through 10,000 for management. Windows may be configured
from 10 seconds through 10 minutes; segment counts may be 1 through 60 and cannot exceed the whole
seconds in the window. Invalid or conflicting repeated registrations fail when the Host starts, while
equivalent repeats are idempotent.

A rejection returns safe `application/problem+json` with status 429 and error code
`rate_limit.exceeded`. `Retry-After` is emitted as rounded-up delta seconds only when the limiter lease
provides that metadata. Rejection bodies, Headers, ServiceMantle diagnostics, and framework metric
tags do not contain the client address, operator identity, partition key, or credentials.

The counters and partition cache belong to the current Host process and are disposed with it. This is
not distributed rate limiting, edge/WAF protection, or a DDoS guarantee; aggregate throughput across
instances is the sum of their independent limits. Endpoints must opt in by policy name, and the
management policy must run after Authentication and before Authorization or endpoint execution.

### Consumer-owned named policies

`options.ConsumerPolicies` registers additional named policies that reuse the trusted-client
partition, the bounded sliding-window validation, and the same safe rejection response as the
library-owned policies. The partition rule is identical to `servicemantle.setup`: the normalized
`RemoteIpAddress`, IPv4-mapped IPv6 restored to IPv4, one `unknown-client` partition when no address
is available, and no request-header IP fallback. The policy name namespaces the partition key, so
different policies never share buckets - including with the library-owned ones:

```csharp
.AddRateLimiting(options =>
{
    options.ConsumerPolicies["admin-login"] = new RateLimitPolicyOptions
    {
        PermitLimit = 10,
        Window = TimeSpan.FromMinutes(1),
        SegmentsPerWindow = 6,
    };
})

app.MapPost("/auth/login", Login)
    .RequireRateLimiting("admin-login");
```

| Bound | Value |
| --- | --- |
| Policy name | 1-128 characters over ASCII letters, digits, `.`, `-`, `_`; must not use the reserved `servicemantle.` prefix |
| PermitLimit | 1 through 10,000; a new `RateLimitPolicyOptions` starts at zero on purpose, so the limit is always explicit |
| Window | 10 seconds through 10 minutes |
| SegmentsPerWindow | 1 through 60 and not more than the whole seconds in the window |
| QueueLimit | fixed at 0 |

A reserved or malformed name fails the `AddRateLimiting` call itself; out-of-range values and
conflicting repeated registrations fail when the Host starts, while equivalent repeats are
idempotent. Endpoints opt in by name; no global limiter is introduced. The same non-guarantees apply
as to the library policies: not distributed limiting, aggregate throughput across instances is the
sum of their limits, and partition correctness depends on the consumer's trusted-proxy
configuration.

## Mandatory security response headers

Setup and management API endpoints can opt into an immutable six-header baseline. Registration,
middleware insertion, and endpoint metadata are all explicit:

```csharp
builder.Services
    .AddServiceMantle(ServiceId.Parse("catalog"), InstanceId.Parse("catalog-01"))
    .AddSecurityResponseHeaders();

var app = builder.Build();
app.UseServiceMantleSecurityResponseHeaders(); // after routing has selected an endpoint

app.MapPost("/setup/complete", CompleteSetup)
    .RequireServiceMantleSecurityResponseHeaders();
```

While response headers remain unsent, marked endpoints receive exact single values for
`Cache-Control: no-store`, `Pragma: no-cache`, `X-Content-Type-Options: nosniff`,
`X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`, and
`Content-Security-Policy: default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action
'none'`. The middleware registers one `OnStarting` callback before invoking downstream code, so
later downstream callbacks run first and ServiceMantle finally collapses each mandatory header.

There are no ServiceMantle options for changing or removing this baseline. Unmarked endpoints and
responses whose headers were already sent are unchanged. The capability does not add HSTS, HTTPS
redirection, CORS, cross-origin isolation headers, TLS configuration, or a policy for HTML UI.

## Outbound Correlation ID

Explicitly attach `services.AddHttpClient("trusted").AddServiceMantleCorrelationIdPropagation()`
to a trusted client. It reads the current middleware-resolved private slot on every send, preserves
caller outbound headers, and generates no background ID. Only accepted slot values are added;
pooled handlers retain no context or value. Registration is idempotent and needs no host identity.
Caller cancellation at completion releases an owned response and throws with the original token.
Control destination trust and automatic redirects; Correlation IDs do not carry secrets or authority.

## Request Correlation ID

`UseServiceMantleCorrelationId()` resolves exactly one Correlation ID per request and publishes that
single value to the request context, the response header, and the downstream `ILogger` scope.

```csharp
var app = builder.Build();
app.UseServiceMantleCorrelationId();

app.MapGet("/orders", (HttpContext context) =>
    Results.Ok(context.GetServiceMantleCorrelationId()));
```

The request and response header name is `ServiceHeaderNames.CorrelationId` (`x-correlation-id`)
and the structured field name is `ServiceLogFieldNames.CorrelationId` (`CorrelationId`). The middleware
requires `AddServiceMantle` and throws `InvalidOperationException` at pipeline composition time
otherwise.

A caller value is reused verbatim only when the request carries exactly one header value of 1-64
characters whose first character is an ASCII letter or digit and whose remaining characters are ASCII
letters, digits, `.`, `_`, or `-`. Missing, empty, whitespace, overlong, illegal, comma-joined, and
repeated headers are discarded as a whole and replaced by a newly generated value matching
`^[0-9a-f]{32}$`. Accepted values are never trimmed, normalized, truncated, escaped, or partially
selected, and the original request header is never rewritten.

The header is read once on entry. The resolved value is stored under a private, non-collidable
`HttpContext.Items` key that `GetServiceMantleCorrelationId()` and
`TryGetServiceMantleCorrelationId()` read back, so the accessor, the log scope, and the response
header always agree. A single `Response.OnStarting` callback assigns the response header, collapsing
any downstream values to one. When the response has already started on entry, no callback is
registered and nothing is thrown, but the request context and log scope are still established. The
scope wraps the whole downstream call and is released on success, failure, and cancellation alike; the
middleware logs nothing itself and never swallows a downstream exception or cancellation.

### Explicit non-guarantees

- A Correlation ID is **not** unique, unguessable, or unforgeable, and must never be used for
  authorization, idempotency, replay protection, or audit subject identity. Its generated shape only
  exists to keep log correlation stable.
- It is not propagated to `HttpClient`, message queues, or any other outbound call.
- It is not mapped to W3C `traceparent`, `Activity.TraceId`, or OpenTelemetry.
- No logging sink, Serilog, or console configuration is included.
- Responses produced outside the middleware - Kestrel/transport errors, connection aborts, or a
  response already sent before the middleware ran - are not guaranteed to carry the header.
- Logs written by an outer exception handler are not guaranteed to inherit this scope; only the
  downstream execution and the middleware's own lifetime are covered.
- The original request header is not rewritten, and consumers, downstream middleware, the host, and
  logging providers can still read and record it. The rejected raw value is kept out of the request
  slot, the log scope, the response header, and any diagnostic object this middleware creates - and
  nothing beyond that.
- No other headers or log fields are cleaned; structured value cleaning stays with the existing
  sanitizer.

## Composed HTTP pipeline

`UseServiceMantlePipeline()` fixes the relative order of the existing HTTP capabilities:
configured Forwarded Headers → Correlation ID → Problem Details → Routing → Security Response
Headers → Phase Gate → Authentication (when registered) → Rate Limiting → Authorization (when
registered) → consumer middleware and endpoints.

```csharp
builder.Services.AddServiceMantle(serviceId, instanceId)
    .AddSecurityResponseHeaders()
    .AddSensitiveHeaders()
    .AddRateLimiting()
    .AddServiceMantlePhaseGate();
// AddForwardedHeaders requires an explicit trusted-proxy configuration when needed.
// Register the consuming service's authentication separately, if used.
var app = builder.Build();
app.UseServiceMantlePipeline();
app.MapGet("/management/status", () => Results.Ok())
    .WithServiceMantleManagementSurface(ManagementSurface.Status)
    .RequireServiceMantleSecurityResponseHeaders();
```

Call the composition once, before consumer handlers. Missing required registrations, repeated
composition, or mixing it with individual ServiceMantle middleware on the same builder throws a
fixed configuration exception. Forwarding remains disabled without its explicit trust registration;
the minimal pipeline starts without authentication. The composition does not register a logging
host, health endpoints, telemetry, authentication schemes, or database persistence. Endpoint security
headers, named rate-limit policies, and authorization metadata remain explicit.

Security headers run after routing and before the gate, authentication, and rate limiting, so marked
endpoints receive the existing baseline on 2xx, validation failures, 401/403, 429, exceptions, and
phase rejections while headers remain unsent. Correlation ID wraps exception logging. Forwarding and
authentication run before rate-limit partition selection. The gate retains its existing route table
and precedes authentication; inactive phases can therefore return the established 503 before an
authentication challenge. Exceptions and 429 use Problem Details; phase rejections and management
cookie 401/403 retain their existing safe JSON formats. Arbitrary consumer 4xx responses are not
converted into Problem Details.

Sensitive Header diagnostics still require explicit use of
`RequestHeaderDiagnosticProjector`; the same immutable registry applies before and
after the gate. No request Header is automatically logged or rewritten. The integration tests lock
the response matrix and demonstrate observable failures for critical inverted orders. The helper
does not inspect arbitrary consumer/framework middleware, prevent an earlier handler from short
circuiting, or extend guarantees to unmarked endpoints, already-started responses, transport errors,
or logs that bypass the projector. Do not independently add routing, authentication, rate limiting,
or authorization around the composed pipeline.

## Safe Problem Details and exception mapping

`UseServiceMantleProblemDetails()` maps downstream exceptions to deterministic RFC 7807 JSON while
the response has not started. Register exact exception types on the `ServiceMantleBuilder`; the
status, title, and stable error code are fixed at registration, and the `type` URI is derived as
`urn:servicemantle:error:{errorCode}`.

```csharp
builder.Services
    .AddServiceMantle(
        ServiceId.Parse("catalog"),
        InstanceId.Parse("catalog-01"))
    .AddExceptionMapping<CatalogRequestException>(
        StatusCodes.Status422UnprocessableEntity,
        "catalog.request_invalid",
        "The catalog request is invalid.",
        new Dictionary<string, Func<CatalogRequestException, object?>>
        {
            ["attempt"] = exception => exception.Attempt,
        });

var app = builder.Build();
app.UseServiceMantleCorrelationId();
app.UseServiceMantleProblemDetails();
```

Every mapped body has `type`, `title`, `status`, `correlationId`, and `errorCode`. The response uses
`application/problem+json`, and its Correlation ID also appears in the `x-correlation-id` response
header and the middleware's safe error log. Place the Correlation ID middleware outside the Problem
Details middleware, as shown, to carry that value through the complete downstream logging scope. If
the Correlation ID middleware is absent, Problem Details generates a safe ID for its response and log.

An exception without an exact mapping - including a subclass of a registered type - always produces
the same environment-independent 500 body with error code `http.internal_server_error`, type
`urn:servicemantle:error:http.internal_server_error`, and title `An unexpected error occurred.`. The
exception message, stack, inner exceptions, and `Data` are never inspected or written by the fallback.
Caller-requested cancellation is propagated while the response has not started; an independently
thrown `OperationCanceledException` is handled like any other unmapped exception.

Custom extension names are the mapping's explicit whitelist. `type`, `title`, `status`, `detail`,
`instance`, `correlationId`, and `errorCode` are protected case-insensitively, so a mapping cannot
replace the fixed status or type or remove the fallback fields. Mapping configuration is validated
when the Host starts. Repeating the same exception mapping is idempotent; conflicting mappings for one
exception type fail startup. If an extension factory or its value cannot be serialized, the complete
response falls back to the generic 500 before any bytes are written.

### Conditional exception mappings

When one exact exception type needs different safe outcomes depending on an exception property -
for example the same request exception producing 413 or 400 - register ordered candidates with
`AddConditionalExceptionMapping<TException>` instead of the fixed mapping:

```csharp
builder.Services
    .AddServiceMantle(
        ServiceId.Parse("catalog"),
        InstanceId.Parse("catalog-01"))
    .AddConditionalExceptionMapping<ConsumerRequestException>(
    [
        new ExceptionMappingCandidate<ConsumerRequestException>(
            StatusCodes.Status413PayloadTooLarge,
            "http.payload_too_large",
            "The request payload is too large.",
            condition: exception => exception.StatusCode == StatusCodes.Status413PayloadTooLarge),
        new ExceptionMappingCandidate<ConsumerRequestException>(
            StatusCodes.Status503ServiceUnavailable,
            "storage.busy",
            "The backing store is busy.",
            condition: exception => exception.IsStorageBusy,
            retryAfterSeconds: 1),
        new ExceptionMappingCandidate<ConsumerRequestException>(
            StatusCodes.Status400BadRequest,
            "http.request_invalid",
            "The request could not be processed."),
    ]);
```

For each caught exception the candidates are evaluated in the declared order and the first
candidate whose condition holds produces the response, so overlapping conditions resolve
deterministically to the earlier candidate. A candidate without a condition is the unconditional
default and should be declared last; when no condition holds and no default exists, the generic 500
fallback is used. Everything else follows the fixed mapping contract: exact-type matching, per-
candidate extension whitelists, protected fields, the Correlation ID, and the response-not-started
boundary.

A candidate may additionally declare `retryAfterSeconds`, a fixed whole number of delta-seconds
between 1 and 86400 written as an invariant decimal `Retry-After` response header while the
response has not started. This is the only response header a mapping can declare; no header name
or value is projected from the exception. When a condition or an extension factory throws, or a
value cannot be serialized, the complete response falls back to the generic 500 and the failing
candidate's header, extensions, and status are not applied.

Configuration is validated when the Host starts: a conditional mapping cannot be combined with
`AddExceptionMapping<TException>` for the same exception type, an empty candidate list and more
than one unconditional candidate are rejected, and repeating an identical registration is
idempotent while any other second registration for the same type fails startup. Conditions run
once per request on the caught exception; their inputs and results are never written to the
response, and conditions themselves must not log or persist the exception.

### Explicit non-guarantees

- The guarantee covers exceptions that pass through this middleware while response headers have not
  been sent. Kestrel/transport errors, connection aborts, process failures, consuming-service
  endpoints outside this pipeline, and separate exception handlers are outside the boundary.
- There is no development-details switch. Development and Production use the same fallback body;
  diagnostics belong in logs linked by the Correlation ID.
- No stable or localized `detail` text is provided. Consumers may depend on `type` and `errorCode`,
  not free text.
- ServiceMantle validates custom extension names but does not sanitize values returned by a consuming
  service's extension factory. The consuming service is responsible for their content and serializer
  behavior.
- Conditional mapping conditions, error codes, titles, and `Retry-After` values are declared by the
  consuming service. ServiceMantle validates their shape, not whether the values or conditions are
  free of secrets, and a declared `Retry-After` value does not make the service actually recoverable
  within that time.
- When the response has already started, the middleware swallows the downstream exception and leaves
  the already-sent status, headers, and body unchanged.
- The middleware does not implement endpoints, authentication, authorization results, rate limiting,
  or logging sinks. Existing 401, 403, 429, and stage-gate results are unchanged.

## Live and readiness endpoints

The opt-in health capability exposes fixed `GET /health/live`, `GET /health/ready`, and
`GET /health` routes. Live never resolves application state and returns 200 whenever the endpoint can
execute. Ready succeeds only for the finite `Completed + Succeeded + Reachable` combination.

```csharp
builder.Services.AddSingleton<IServiceHealthSnapshotSource, MyHealthSnapshotSource>();
builder.Services
    .AddServiceMantle(ServiceId.Parse("catalog"), InstanceId.Parse("catalog-01"))
    .AddServiceMantleHealthEndpoints(options =>
    {
        options.ProbeTimeout = TimeSpan.FromSeconds(3);
        options.ContributorTimeout = TimeSpan.FromSeconds(2);
    })
    .AddServiceReadinessContributor<QueueReadinessContributor>()
    .AddServiceReadinessContributor<DependencyReadinessContributor>();

var app = builder.Build();
app.MapServiceMantleHealthEndpoints();
```

The consumer-owned `IServiceHealthSnapshotSource` returns one immutable `ServiceHealthSnapshot` per
request. ServiceMantle does not infer health from the migration executor and does not run migration,
create a database, write installation state, cache snapshots, or poll in the background. The default
probe timeout is five seconds; valid values are 100 milliseconds through 30 seconds. Internal timeout
and source failure map to `health.probe_timeout` and `health.probe_failed`; caller request cancellation
propagates.

When the base snapshot is ready, registered `IServiceReadinessContributor` implementations receive
that exact immutable snapshot and run sequentially by unique ascending `Order`. Repeating
`AddServiceReadinessContributor<TContributor>()` for the same implementation type is idempotent;
null contributors, unreadable or duplicate orders, and conflicting health registrations fail safely
when the host starts. No contributors is equivalent to approval. Rejections and implementation
failures do not short-circuit later contributors, and the lowest-order failure deterministically wins.
All contributors in one request share one total budget, which defaults to five seconds and accepts
100 milliseconds through 30 seconds. A null result or implementation exception maps to
`health.contributor_failed`; exhausting the total budget maps to `health.contributor_timeout`.
Caller request cancellation remains distinct and propagates its original token. The budget is the
remainder: each contributor is bounded by the total budget minus what the earlier contributors
already spent. `ServiceReadinessContributorCombiner` also accepts a `TimeProvider` so tests can pin
that arithmetic on a virtual clock; `AddServiceMantleHealthEndpoints` always measures the budget on
`TimeProvider.System`.

The endpoints do not implement that algorithm themselves. `AddServiceMantleHealthEndpoints`
registers a scoped `IServiceReadinessDecisionSource` (core `ServiceMantle.Health`, no ASP.NET Core
dependency) and `/health/ready` and `/health` project exactly one `ServiceReadinessDecision` from it;
`/health/live` never resolves it. A decision carries the exact `ServiceHealthSnapshot` the evaluation
used, the final Ready value after the base matrix and the contributors, and a bounded safe error code
only when it is not Ready. `ServiceReadinessDecision.Ready` requires a base-ready snapshot, so a
replacement source cannot promote a snapshot the base matrix rejects. When no snapshot could be
obtained at all, the decision carries no snapshot and the response projects null state fields.

Optional packages that must not repeat the readiness algorithm read the same registration instead of
calling `/health/ready`. Because a snapshot source may itself be scoped, the decision source is
scoped: resolve it from the current request scope, or from a scope created through
`IServiceScopeFactory` in a background component. Registering your own `IServiceReadinessDecisionSource`
before `AddServiceMantleHealthEndpoints` keeps that registration. Each call reads the base snapshot at
most once and returns one complete immutable decision; two calls sample two moments, and the shared
guarantee is the source and the algorithm, not the returned object. A missing, unresolvable, failing,
or null-returning decision source fails closed with `health.probe_failed`. The decision source itself
performs no background polling, caching, retry, registration, or setup work.

Ready responses use `application/json` and contain only `status`, `phase`, `migrationStatus`,
`databaseStatus`, and `errorCode`. Probe failures use null state fields and a stable error code. The
source is responsible for read-only, cancellation-aware sampling and for keeping its optional error
code free of connection, exception, SQL, migration-name, or other sensitive values. The result is a
single-process sample, not a freshness, transport-availability, or cross-instance consistency
guarantee.

Contributors are also consumer-owned and must be read-only: ServiceMantle does not prevent a third
party implementation from performing writes or encoding semantically sensitive material in an
otherwise valid error code, and it cannot force a non-cooperative implementation to stop after the
budget token is cancelled. Contributors do not add background polling, caching, persistence, parallel
execution, cross-instance aggregation, or product metrics. They are never invoked for a base
not-ready snapshot, and the live endpoint neither resolves nor invokes them during a request.

### EF Core database health snapshot source

The optional `ServiceMantle.Persistence.Relational` package ships a generic
`IServiceHealthSnapshotSource` implementation that combines the startup database gate's
process-local `StartupDatabaseReceipt` with a read-only probe of the current scope's
`DbContext`. Register it with the health endpoints instead of writing a consumer-owned copy:

```csharp
services.AddServiceMantle(serviceId, instanceId)
    .AddDatabaseMigration<MyServiceMigrationExecutor>()
    .AddStartupDatabaseGate(gateOptions);

services.AddServiceMantleEfCoreHealthSnapshotSource<CatalogDbContext>(
    serviceId,
    new PostgreSqlDatabaseProbeFailureClassifier(),   // from ServiceMantle.Database.PostgreSql
    EfCoreHealthSnapshotProbeMode.MappedSchema);      // or ConnectionOnly
```

The source resolves the receipt registered by `AddStartupDatabaseGate` and the scoped context.
While the receipt has not succeeded, it performs zero database access and reports
`(PendingSetup, receipt state, Unreachable, {prefix}.startup_incomplete)` — or
`{prefix}.startup_failed` for a failed gate. Once the receipt succeeded, it opens the context's
connection and, in `MappedSchema` mode, runs one zero-row `SELECT` over exactly the tables and
columns the compiled EF model maps (identifier quoting comes from the provider itself). Failure
classification goes through the replaceable `IServiceDatabaseProbeFailureClassifier` seam
(`ServiceMantle.Health`, core package): connection-class failures report
`(Completed, Succeeded, Unreachable, {prefix}.database_unreachable)`, unreadable mapped schema
reports `(Completed, Failed, Reachable, {prefix}.schema_unavailable)`, and unclassifiable
exceptions propagate so the endpoints answer with `health.probe_failed`. Caller cancellation and
the probe budget propagate on the received token and are never reported as `Unreachable`. The
`ServiceMantle.Database.PostgreSql` package ships the PostgreSQL classifier (SQLSTATE classes
08/53/57, `3D000`, `55P03` → connection; class 42 → schema; everything else, including class 28,
propagates).

The error-code prefix is the normalized `ServiceId` by default or an explicit safe prefix; every
projected code stays within the snapshot contract's 128-character bound. See
[docs/contracts/ef-core-health-snapshot-source.md](docs/contracts/ef-core-health-snapshot-source.md)
for the full mapping table, guarantees, and non-guarantees.

## Management identity and authorization

`ServiceMantle` defines a product-agnostic management identity contract, and
`ServiceMantle.Web` binds it to ASP.NET Core authorization. The contract fixes the claim types,
the first-version permission set, the `ServiceMantle.ManagementAdmin` policy, a three-state identity
provider, and a lossless projection onto the existing `ManagementAuditOperator` model.

| Meaning | Value |
| --- | --- |
| Operator ID claim | `servicemantle.operator_id` |
| Operator source claim | `servicemantle.operator_source` |
| Operator display name claim | `servicemantle.operator_display_name` |
| Permission claim | `servicemantle.permission` |
| `ManagementPermission.Read` | `management.read` |
| `ManagementPermission.Write` | `management.write` |
| `ManagementPermission.Admin` | `management.admin` |
| Helper authentication type | `ServiceMantle.Management` |
| Admin policy name | `ServiceMantle.ManagementAdmin` |
| Session policy name | `ServiceMantle.ManagementSession` |

`ServiceMantle.ManagementSession` is registered by `AddServiceMantleManagementEntries` for the shared
management entries any signed-in operator may reach. It pins the fixed management cookie scheme and
requires the principal's claims to resolve to exactly one legitimate operator, but requires no
permission, so it is stricter than `RequireAuthenticatedUser` and weaker than the Admin policy.

```csharp
builder.Services.AddServiceMantleManagementAuthorization();

app.MapGet("/management/settings", () => Results.Ok())
    .RequireAuthorization(ManagementAuthorizationDefaults.AdminPolicyName);
```

A consuming service supplies credentials by implementing one method and calling it through the safe
invoker:

```csharp
public sealed class MyIdentityProvider(IMyCredentialAccessor accessor) : IManagementIdentityProvider
{
    public async ValueTask<ManagementIdentityResult> GetIdentityAsync(CancellationToken token) =>
        await accessor.TryAuthenticateAsync(token) is { } operatorId
            ? ManagementIdentityResult.Authenticated(ManagementIdentity.Create(
                WellKnownManagementAuditOperatorSources.InteractiveAdmin,
                operatorId,
                [ManagementPermission.Admin]))
            : ManagementIdentityResult.Unauthenticated();
}

var result = await ManagementIdentityProviderInvoker.InvokeAsync(provider, cancellationToken);
```

Claim parsing is fail-closed and matches both claim type names and claim values as an exact ordinal
wire contract; unknown claim types are ignored. The principal must carry exactly one authenticated
identity, and every ServiceMantle operator or permission claim must live on that identity, so a
synthetic operator can never be assembled from several identities. Exactly one operator ID, exactly
one operator source, zero or one display name, and at least one permission are required; duplicates,
unknown permissions, and values that are not already in their cleaned wire form are rejected. The
operator source is validated by parsing it with `ManagementAuditOperatorSource.TryParse` and then
comparing the raw claim value to the parsed value ordinally, which accepts only an already normalized
wire value without changing that parser's general normalization contract for other callers.

A principal that carries a ServiceMantle operator or permission claim on an identity that is not
authenticated is rejected rather than ignored, so asserting an operator without an authenticated
identity behind it stays distinguishable from simply not being signed in. An unauthenticated identity
that carries no ServiceMantle claim still takes no part in parsing.

`ManagementIdentity.Permissions` and `ManagementPermissions.All` are exposed as `IReadOnlyList<T>` but
backed by a `ReadOnlyCollection<T>`, so neither the permissions of a validated identity nor the fixed
permission set can be changed by casting the declared interface back to an array.

Rejections produced by ServiceMantle itself carry a classification from the closed
`WellKnownManagementIdentityErrorCodes` set, never free text:
`ManagementClaimsParseResult.Invalid` and `ManagementCurrentOperatorResult.ClaimsInvalid` reject any
other value, so no claim value or credential fragment can reach a public `ErrorCode` or `ToString()`.
Use `WellKnownManagementIdentityErrorCodes.IsDefined` to test membership.

`ManagementIdentityResult` is a closed three-state result: `Authenticated`, `Unauthenticated`, and
`Failed(errorCode)`. `Failed` is the one result whose code originates in the consuming service's own
provider, so it enforces the safe 1-64 character ASCII shape rather than the closed set; the provider
is responsible for supplying a classification and never exception text, credentials, or an upstream
response. `ManagementIdentityProviderInvoker` propagates `OperationCanceledException` only
when the caller token has itself requested cancellation; a provider that cancels on its own or throws
anything else yields the stable `management_identity.provider_failed` code, which is the only code
ServiceMantle itself ever puts into a `Failed` result. The current-operator resolver keeps
`Unauthenticated` and `ClaimsInvalid` distinguishable for authorization and auditing.

### Explicit non-guarantees

- No cookie defaults, session results, Data Protection key storage, or login endpoint.
- No local administrator, OIDC login, or break-glass provider, and no default authentication scheme or
  concrete `IManagementIdentityProvider` registration.
- No guarantee of identity-source authenticity: credential validation, signatures, revocation, and
  upstream session lifetime belong to the consuming service's provider or authentication handler.
- No dynamic permission registration, role inheritance, or fine-grained resource authorization.
- No 401/403/503 HTTP body definition; secure session and Problem Details mapping belong downstream.
- No provider timeout, retry, circuit breaking, or exception diagnostics; public results retain only a
  safe classification.
- ServiceMantle cannot constrain what a consuming provider, a custom authentication handler, or a
  logging provider writes on its own. The sensitive-output guarantee covers only the invoker, parser,
  results, exceptions, and authorization components added here.
- A rejection does not hide the fact that an operator lacks the admin permission, but it never carries
  raw claim values, tokens, cookies, credentials, or provider-internal errors.

## Instance-local Bootstrap

The Bootstrap file is an instance-local Secret. It contains the information needed to open and decrypt the business database: the format version, service identifier, database provider, optional server version, connection string, and MasterKey. ServiceMantle does not encrypt this file because the key for doing so is outside this library's responsibility.

By default, the file is stored at:

```text
<AppContext.BaseDirectory>/config/<normalized-service-id>.bootstrap.json
```

The store distinguishes a missing file from a damaged or invalid file. `TryLoad()` returns `null` only when the file is absent; invalid JSON, unknown fields, missing required values, unsupported versions, and service-id mismatches raise `BootstrapException`. `Create()` is for first creation and never overwrites an existing file. `Replace()` atomically replaces an existing file.

The store requires the same `BootstrapDatabaseProviderRegistry` the host validates candidates with,
so construct the provider registry first and hand it to the store. There is no constructor that
skips the registry: a write path that accepted a provider alias but could not resolve it — or that
resolved it through a snapshot other than the one the host actually dispatches with — would put an
unresolvable id on disk.

```csharp
var serviceId = ServiceId.Parse("signacore");
var providerRegistry = new BootstrapDatabaseProviderRegistry([new PostgreSqlBootstrapDatabaseProvider()]);
var store = new BootstrapFileStore(serviceId, providerRegistry);

var bootstrap = new BootstrapConfiguration(
    serviceId,
    new BootstrapDatabaseConfiguration(
        "PostgreSQL",
        "15",
        connectionString),
    masterKey);

store.Create(bootstrap);
var loaded = store.Load();
```

Hosts using `AddServiceMantle` get this wiring automatically: the store is resolved from the
container with the final registry snapshot, so providers added on the returned builder are included.

Bootstrap files belong to individual service instances. Synchronizing or distributing them across multiple instances is not a current ServiceMantle responsibility. When backing up a business database, also back up the matching Bootstrap file for the instance that owns it.

### One-time Bootstrap creation credential

The anonymous first Bootstrap creation is authorized by a separate instance-local, short-lived,
one-time credential. It is never a Setup Code, a management cookie, a database credential, or the
Bootstrap MasterKey.

```csharp
var credentialStore = new BootstrapCredentialFileStore(serviceId);
var provisioned = await credentialStore.ProvisionAsync(BootstrapCredentialLifetime.Default);
if (provisioned.IsProvisioned)
{
    // The only place the plaintext is ever available.
    Console.WriteLine(provisioned.Credential!.Reveal());
}
```

The credential is 32 bytes of cryptographic randomness rendered as 43 unpadded Base64URL characters,
matched case sensitively and never trimmed. It defaults to a 15-minute lifetime, with a configurable
range of 1 to 60 minutes. Only the format version, the versioned SHA-256 digest, and the issuance and
expiry timestamps are persisted, at
`<AppContext.BaseDirectory>/config/<normalized-service-id>.bootstrap-credential.json` unless an
explicit path is given; on Unix the directory is `0700` and the record is `0600`.

Provisioning is an explicit local operations action — no management endpoint issues or rotates a
credential — and it is refused when a record already exists or the Bootstrap file is already present.
Consumption compares the candidate in fixed time and then claims the record with a cross-process
atomic rename, so at most one caller in any process succeeds and an invalid candidate never consumes
a valid credential. Expired, malformed, mismatched, already consumed, and never provisioned all
return the same `bootstrap_credential.invalid`; corruption, oversize, access denial, and I/O failure
return `bootstrap_credential.unavailable`.

Consumption is one-way and happens before the Bootstrap file is written, so a later failure leaves
the credential consumed and requires an explicit new provision; `GetStatusAsync` makes that window
diagnosable without exposing the plaintext or the digest. When no Bootstrap file exists yet, the
store-owned `ReissueAsync` replaces a readable record - consumed, expired, or simply not yet used -
with a fresh credential, so a Bootstrap-mode host can print a new plaintext on every start without
touching the record files by hand; the previous plaintext is invalid immediately, and a corrupt
record is never repaired or replaced:

```csharp
var reissued = await credentialStore.ReissueAsync(BootstrapCredentialLifetime.Default);
if (reissued.IsProvisioned)
{
    // The only place the new plaintext is ever available.
    Console.WriteLine(reissued.Credential!.Reveal());
}
```

See [docs/contracts/bootstrap-creation-credential.md](docs/contracts/bootstrap-creation-credential.md).

## Bootstrap management use cases

`BootstrapConfigurationManager` is the use-case layer intended for a future management API. Its status projection reports service and instance identity, provider metadata, and whether secret values are configured, but never returns the connection string or MasterKey. Create and update requests are assembled into a complete candidate configuration and must pass an `IBootstrapCandidateValidator` before the local Bootstrap file is written. Updates preserve omitted replacement values and use the existing atomic file replacement semantics.

Bootstrap changes affect only the current instance's local Bootstrap file and return `RestartRequired=true`; the process must be restarted before a change is activated. The optional HTTP entries that drive these use cases - anonymous first creation authorized by the one-time local credential above, and the administrator update authorized by the management cookie session described in [Management session login, read, and logout](#management-session-login-read-and-logout), or, when the host opts in with `AddServiceMantleBootstrapManagement(options => options.UpdateBearerAuthenticationScheme = "<registered scheme>")`, by that management Bearer scheme for requests carrying an `Authorization` header (never combined with or falling back to the cookie; no other entry changes; HTTPS is recommended but not enforced) - are specified in [docs/contracts/management-bootstrap.md](docs/contracts/management-bootstrap.md). Whether a candidate is checked against a live database is the registered provider's behavior, not this layer's: the PostgreSQL provider opens the target and compares the identities the server itself reports. Bootstrap hot reload and multi-instance synchronization remain outside this contract, so a change stays instance-local and takes effect only after a restart.

## Installation persistence foundation

`ServiceMantle` core stays provider-agnostic and does not reference EF Core.

`ServiceMantle.Persistence.Relational` is an optional package that defines:

- `ServiceInstallationEntity` mapping for `service_installations`.
- `IServiceDbContext` contract that business DbContexts implement.
- `ModelBuilder` extension `AddServiceMantleInstallation()` for model registration.
- `EfCoreServiceInstallationStore<TDbContext>` implementing `IServiceInstallationStore`.
- `EfCoreServiceSetupCodeStore<TDbContext>` implementing `IServiceSetupCodeStore`.
- `AddServiceMantleDataProtectionKeys()` and `EfCoreDataProtectionKeyRepository<TDbContext>` for
  encrypted, service-isolated ASP.NET Core Data Protection key rings.
- `EfCoreServiceSettingStore<TDbContext>` implementing `IServiceSettingStore` with one dedicated
  DbContext and explicit transaction per update.

Installation-state reads propagate caller cancellation as `OperationCanceledException`. Connection,
command, and provider failures are normalized to `ServiceInstallationStoreException` with
`installation.storage_error`; its public message and `ToString()` contain only the stable
classification and safe text. `InnerException` may retain provider diagnostics and must only be
inspected at a controlled diagnostic boundary, never written directly to untrusted output.

This layer standardizes installation state, shared configuration, and encrypted Data Protection key
persistence; it does not generate migrations, execute `Database.MigrateAsync`, or assume ownership
of Bootstrap secrets. `service_installations`, `service_settings`, and
`service_data_protection_keys` rows are owned by the consuming service database.

`AddServiceMantleSettings()` maps one `service_settings` aggregate row per `service_id`. The row stores
the complete raw value set, one monotonic service-level concurrency version, the UTC update time,
caller-supplied operator identifier, and restart marker. `EfCoreServiceSettingStore<TDbContext>` uses
an `IDbContextFactory<TDbContext>` so its explicit transaction and single `SaveChangesAsync` call
cannot commit a consumer shared work unit. A batch with a stale expected version fails as
`service_settings.version_conflict` without merging, retrying, or partially writing values. Product
types, defaults, required values, sensitivity, and composite constraints remain the responsibility
of `ServiceSettingDefinitionRegistry`; this persistence layer stores the caller-supplied raw form.
Read failures expose only a stable `ServiceSettingStoreException` classification and safe message;
the exception never retains provider diagnostics, connection strings, credentials, or setting values.

## Transactional setting batches

`ServiceSettingUpdateService` validates the complete candidate, encrypts changed sensitive values,
and writes one key-only audit per changed key through `IServiceSettingUpdateTransaction`.
`ServiceSettingUpdateCommand` contains one to 64 changes and an expected service version; null removes
an explicit value so catalog defaults apply. Unknown input keys are not echoed in errors. Registered
keys, validation codes and operator identifiers must be non-secret product metadata. Raw commands,
root keys, decrypted candidates and EF sensitive-data logging must stay out of logs and responses.

For EF Core, map both `AddServiceMantleSettings()` and `AddServiceMantleManagementAudit(dialect)` in the
consumer's context. Register its existing scoped context, `ServiceId`, the definition registry and,
for sensitive settings, `IServiceSettingRootKeySource`, then add:

```csharp
services.AddScoped<IServiceSettingUpdateTransaction,
    EfCoreServiceSettingUpdateTransaction<ApplicationDbContext>>();
services.AddScoped<ServiceSettingUpdateService>();

await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
var result = await updateService.UpdateAsync(
    new ServiceSettingUpdateCommand(expectedVersion,
        new Dictionary<string, string?> { ["smtp.password"] = newPassword },
        validatedOperator), cancellationToken);
if (!result.Succeeded)
{
    await transaction.RollbackAsync(CancellationToken.None);
    return result;
}
await transaction.CommitAsync(cancellationToken);
return result;
```

The adapter requires an existing transaction with savepoint support and a context without pending
changes or tracked setting aggregates. It explicitly saves only the batch and its audits, including
when automatic change detection is disabled, but never commits the caller's outer transaction.
`Applied` means saved within that transaction. Caller rollback removes the batch and audits together.
Save failures or cancellation restore the savepoint and detach only entries owned by this operation;
if the connection or rollback fails, discard the whole outer transaction. A failed outer commit has
its normal provider-specific uncertainty; the result does not prove a commit occurred. SQL Server
MARS transactions without savepoint support are rejected.

`VersionConflict` covers stale versions and detected concurrent inserts/updates; retry only after
rolling back, opening a fresh transaction and reloading. No automatic merge or retry is performed.
Caller cancellation throws a safe `OperationCanceledException`; other failures return closed status
values without underlying exceptions or setting values. Validators and root-key sources remain
trusted product code with no execution-time or memory bound. This entry point does not authorize
operators or activate runtime snapshots. The existing raw `IServiceSettingStore` keeps its separate
persistence contract. Do not use one update service/context concurrently.

## Typed setting snapshots

`AddServiceMantleSettingSnapshots()` registers the provider-independent snapshot loader, immutable
definition registry, store adapter, process-local current-snapshot accessor, and safe read-only query
service. Register product definitions and an `IServiceSettingStore`; catalogs containing sensitive
definitions must also
register an `IServiceSettingRootKeySource` backed by the instance's Bootstrap root key.

```csharp
services.AddSingleton<IServiceSettingDefinitionProvider, ProductSettingDefinitions>();
services.AddSingleton<IServiceSettingStore, ProductSettingStore>();
services.AddSingleton<IServiceSettingRootKeySource, BootstrapRootKeySource>();
services.AddServiceMantleSettingSnapshots();

var result = await serviceProvider
    .GetRequiredService<ServiceSettingSnapshotLoader>()
    .RefreshAsync(cancellationToken);

if (result.Succeeded &&
    serviceProvider.GetRequiredService<IServiceSettingCurrentSnapshotAccessor>()
        .TryGetCurrent(out var snapshot))
{
    var enabled = snapshot!.Values["product.enabled"].GetBoolean();
}

var queries = serviceProvider.GetRequiredService<ServiceSettingQueryService>();
var definitions = queries.GetDefinitions();
var current = await queries.GetCurrentAsync(cancellationToken);
if (current.Succeeded)
{
    var enabled = current.Values.Single(value => value.Key == "product.enabled");
    Console.WriteLine($"Version {current.Version}: {enabled.Value} ({enabled.Source})");
}
```

Every refresh reads one complete service-level version, verifies registered keys and persisted
types, decrypts sensitive values only from `sm:v1:` envelopes using the stable setting key as the
protection purpose, performs deterministic type conversion, and runs the existing single-value and
composite validation rules. Refreshes on one loader are serialized. A successful newer version is
published by one atomic reference replacement; readers therefore observe either the previous
complete snapshot or the new complete snapshot. A failed or cancelled refresh preserves the exact
previous reference. Older versions fail with `configuration.snapshot_stale`; equal normalized
content is idempotent, while different content at the same version fails with
`configuration.snapshot_conflict`.

The read-only query service is independent of HTTP and authorization. Definition projections expose
only `Key`, `ValueType`, `IsRequired`, `IsSensitive`, `HasDefault`, and `RequiresRestart`; they do not
expose default material or constraint implementations. Each current-value query performs exactly one
complete refresh and projects only that refresh's successful snapshot version. Non-sensitive strings,
numbers, Booleans, and JSON use stable invariant text, while sensitive values always have a null
projected value and expose only whether persisted material is present. Failed refreshes return the
existing closed snapshot error classifications with no partial or previous values. The query service
does not update settings, authorize callers, add caching or background refresh, or bypass the complete
snapshot validation path.

This atomicity is process-local. The source must provide a complete read and is responsible for any
storage snapshot isolation. The loader does not write settings, assign versions, rotate keys, poll
for changes, coordinate publication across processes, or accept unknown future envelope formats.

Management consumers should implement a minimal integration model, for example:

```csharp
public sealed class MyDbContext : DbContext, IServiceDbContext
{
    public DbSet<ServiceInstallationEntity> ServiceInstallations { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.AddServiceMantleInstallation();
    }
}
```

`service_data_protection_keys` uses `(service_id, key_id)` as its identity, where `key_id` is the
standard Data Protection repository name (`key-*` or `revocation-*`). Key and revocation XML are both
stored only as authenticated `sm:v1:` envelopes in `encrypted_xml`. The repository derives a distinct
encryption context for each service and repository element through `SensitiveValueProtector`; a wrong
Bootstrap root key, damaged ciphertext, or ciphertext copied to another service fails closed. Each
call creates its own DbContext, and each insert owns an explicit transaction, so it cannot commit a
consumer's shared work unit. Register the consuming context as an
`IDbContextFactory<TDbContext>`, add the mapping, and connect Data Protection through the package
extension:

```csharp
services.AddDbContextFactory<MyDbContext>(options => /* provider configuration */);
services.AddDataProtection()
    .PersistKeysToServiceMantleEfCore<MyDbContext>(
        ServiceId.Parse("orders-api"),
        serviceProvider => serviceProvider
            .GetRequiredService<MyBootstrapState>()
            .DataProtectionRootKey);

// MyDbContext.OnModelCreating:
modelBuilder.AddServiceMantleDataProtectionKeys();
```

ServiceMantle does not generate migrations or manage, distribute, or rotate the external root key.
Those remain consumer and deployment responsibilities. ASP.NET Core Data Protection continues to own
its key lifecycle, including individual and mass revocation records.

`service_installations`, `service_settings`, `service_data_protection_keys`, and
`service_audit_logs` (see below) are defined. Planned future tables (not in this release):

- administrator identity/state tables

Shared migration ownership is intentionally moved to the consuming service. In deployments against existing business databases, services must create migration entries and keep installation table ownership in their own startup/deployment process.

`IServiceInstallationStore.CreatePendingAsync` is a standalone write: when the row is absent it calls
`SaveChangesAsync` once, never creates or commits a transaction, and refuses to run when the DbContext
already carries any `Added`, `Modified`, or `Deleted` entry. That refusal raises
`ServiceInstallationStoreException` with `installation.dirty_context`; unrelated `Unchanged` entries
are allowed. The precondition explicitly detects changes, including when automatic change detection
is disabled. Use a short-lived dedicated DbContext. If the call joins an external transaction,
success does not guarantee that the caller will commit it.

Concurrent insertion remains idempotent only when EF Core identifies the failed entry as the
`service_installations` insert and a follow-up read finds the competing row. Other update failures use
the safe `installation.storage_error` exception channel even if a row happens to exist; classification
does not depend on provider-specific error numbers.

## Private root key file source

`RootKeyFileSource` in `ServiceMantle.Configuration` captures a fully qualified local file path
without I/O. Explicit `Resolve()` reuses a canonical 32-byte Base64 key (44 ASCII characters,
optionally one final LF/CRLF), or writes a private same-directory CreateNew temporary file,
flushes and closes it, atomically hard-links it into place, and rereads the shared winner.
Bind `source.Resolve` to the existing synchronous rootKeyResolver callback; registration and
injected-value precedence remain caller-owned.

Use a trusted dedicated parent directory. An existing Unix parent must be owner-only and
accessible; only its missing direct leaf may be created with 0700. Existing files must be
0400/0600; newly created temporary files are 0600 before writing any secret. Invalid format,
permissions, symlinks/reparse points, non-regular objects and unknown metadata fail closed with
fixed diagnostics, without replacing targets or adjusting existing permissions. Supported native
metadata layouts are Linux/macOS/Windows x64 and arm64; Windows ACLs belong to the caller.

The atomic link commits the complete key; all successful concurrent creators read that winner.
Only each call's own temporary name is eligible for best-effort deletion. External replacement,
malicious hard links, network/special filesystem durability, directory fsync, forced termination
cleanup, Windows ACL equivalence, rotation and string erasure are outside this contract. Back up
the key alongside encrypted data; never log Resolve's explicit secret return. A lost key cannot
be regenerated to decrypt an existing key ring.

`RootKeySource` composes a captured injected string with an explicit fallback path. Construction
does no I/O or path validation. Every `Resolve()` returns a non-whitespace injected value unchanged,
including leading/trailing whitespace, without touching the file source. Otherwise it lazily
publishes one `RootKeyFileSource` reference and calls its `Resolve()` every time, without caching
file keys or failures. File safety and failure diagnostics follow the file contract above.

```csharp
var source = new RootKeySource(capturedInjectedRoot, explicitPrivateRootPath);
builder.PersistKeysToServiceMantleEfCore<MyDbContext>(serviceId, _ => source.Resolve());
```

Registration, building the provider and obtaining key management options do not resolve the root.
An empty key-ring read may invoke no resolver; storing a key or reading a nonempty ring invokes it.
The selector does not validate injected entropy, provenance or UTF-16; the existing protector's
validation still applies. It has no public secret/path properties and returns fixed metadata from
`ToString()`. There is no automatic configuration, environment lookup, DI registration or rotation.
Keep the same root when reverting to the original delegate, and retain any generated file.

## One-time Setup Code

A pending installation carries a one-time Setup Code as attached state on the same
`service_installations` row. `service_installations.Status` stays the only durable authority for
whether an installation is complete; no second Pending/Completed source is introduced.

The row gains a non-negative 32-bit `SetupCodeGeneration` counter plus nullable
`SetupCodeDigest`, `SetupCodeIssuedAtUtc`, and `SetupCodeExpiresAtUtc` columns. Generation 0 with all
three nullable fields empty means never issued; a positive generation with complete, well-ordered
material means issued. Every other combination is `setup_code.storage_corrupt` and fails closed. The
generation counter is what makes a fresh pending row distinguishable from a row whose material was
deleted after being issued - without it, both would present as one set of nulls - so it is retained
after completion as a non-sensitive issuance history marker.

A code is 24 bytes (192 bit) of cryptographically secure randomness rendered as unpadded Base64URL:
exactly 32 case-sensitive `[A-Za-z0-9_-]` characters. Only the digest is stored, in the fixed
`sha256-v1:` plus 64 lowercase hexadecimal format, computed over the exact UTF-8 bytes of the code and
compared in constant time. An unknown digest version or a malformed stored digest is storage
corruption, never an ordinary invalid code. The default lifetime is 30 minutes and the configurable
range is the closed interval from 5 minutes to 24 hours.

| Current state | Operation | Result |
| --- | --- | --- |
| Pending, never issued | Create | generation 1, plaintext returned by this result only |
| Pending, already issued | Create | `setup_code.already_exists` |
| Pending, issued, generation < `int.MaxValue` | Rotate | generation + 1, material replaced atomically |
| Pending, issued, generation == `int.MaxValue` | Rotate | `setup_code.generation_exhausted` |
| Pending, never issued | Rotate | `setup_code.not_created` |
| Pending, corrupt material | any | `setup_code.storage_corrupt` |
| Pending, valid code | Validate | valid, read-only |
| Pending, malformed or mismatched candidate | Validate | `setup_code.invalid` |
| Pending, expired material | Validate / StageConsume | `setup_code.expired` |
| Pending, valid code | StageConsume | material cleared, Completed staged, not saved |
| Completed | any | `installation.completed` |

Except for programming errors and caller cancellation, every operation decides in this fixed order:
DbContext ownership precondition (`installation.dirty_context`), `installation.not_found`,
`installation.state_invariant_violation`, `installation.completed`, `setup_code.storage_corrupt`,
`setup_code.generation_exhausted`, candidate format (`setup_code.invalid`), expiry
(`setup_code.expired`), and finally the digest comparison (`setup_code.invalid`). Deciding expiry
before the digest comparison keeps expired material a stable `expired` answer even when the candidate
does not match, and a completed installation is never mis-reported as an invalid code because the
caller submitted a malformed one.

Every rejection carries a classification from the closed `WellKnownSetupCodeErrorCodes` set, never
free text: `SetupCodeIssueResult.Rejected`, `SetupCodeValidationResult.Rejected`, and
`SetupCodeConsumptionResult.Rejected` reject any other value. A Setup Code is 32 unpadded Base64URL
characters, so a character-shape rule alone would accept a candidate verbatim and publish it through
`ErrorCode` and `ToString()`. Use `WellKnownSetupCodeErrorCodes.IsDefined` to test membership. A
corrupt base installation row is projected onto the declared
`installation.state_invariant_violation` classification, so an unreadable row never breaks the closed
result contract either.

Reads are part of that contract. A connection, command, or provider failure while loading the
installation row raises `ServiceInstallationStoreException` with the stable
`installation.storage_error` code and a message that carries no provider detail; it is never
downgraded to a candidate rejection. Caller cancellation still propagates as
`OperationCanceledException`.

```csharp
var setupCodeStore = new EfCoreServiceSetupCodeStore<MyDbContext>(dbContext);

var issued = await setupCodeStore.CreateAsync(serviceId, cancellationToken);
if (issued.IsIssued)
{
    // The only moment the plaintext exists outside the operator's hands.
    ShowOnce(issued.SetupCode!.Reveal());
}
```

Create and Rotate are standalone writes: they call `SaveChangesAsync` once, never create, commit, or
take over a database transaction, and refuse to run at all when the DbContext already carries any
`Added`, `Modified`, or `Deleted` entry (`installation.dirty_context`). Unrelated `Unchanged` entries
are fine. The precondition detects changes explicitly before reading entry states, so it still holds
when the caller has set `ChangeTracker.AutoDetectChangesEnabled` to false; that setting is read, never
changed. A short-lived dedicated DbContext is the recommended shape. The plaintext is only built into
a result after that save has succeeded; when the caller wraps the call in a larger external
transaction, success only means the save joined that transaction, and after an external rollback the
plaintext simply no longer validates.

`StageConsumeAsync` stages the material clearing, the Completed status, the completion timestamp, and
the version increment without saving, so the caller commits it together with its own work:

```csharp
await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

var consumption = await setupCodeStore.StageConsumeAsync(serviceId, candidate, cancellationToken);
if (!consumption.IsStaged)
{
    return consumption.ErrorCode;
}

await contributors.StageAsync(dbContext, cancellationToken);
await dbContext.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

It tolerates unrelated dirty entries so it can join a larger unit of work, but the target installation
entry must be untracked or `Unchanged` beforehand; an already `Added`, `Modified`, or `Deleted` target
returns `installation.dirty_context` rather than validating against uncommitted caller values.

A database rollback restores only the database. It does **not** restore the Completed status and
current values already staged in the EF Core change tracker. After a rollback the caller must dispose
that DbContext, or explicitly reload, restore, or detach the installation entry, before reusing it -
never retry on, or read installation authority from, an unrestored tracker.

`IServiceInstallationStore.MarkCompletedAsync` is retained so that no unrelated public API is removed,
but its behaviour is fixed: a pending row stably raises `ServiceInstallationStoreException` with
`installation.setup_code_required`, and an already completed row stays an idempotent read. Every path
that completes a pending installation now goes through `StageConsumeAsync`.

### Explicit non-guarantees

- No contributor ordering or execution, HTTP endpoint, or rate limiting. Real PostgreSQL contention
  coverage in this release is limited to concurrent creation of the pending installation row; Setup
  Code issue, rotation, and consumption have no real multi-instance PostgreSQL contention proof.
- No decision about whether a brand-new database or an upgraded existing database may create the
  initial pending row; that belongs to the consuming migration or adoption work.
- No anonymous rotate or repair channel. Corrupt pending material fails closed and is only resolvable
  by an explicit operational repair or migration.
- No guarantee that a caller who received a plaintext once will not copy or log it. The guarantee is
  that ServiceMantle's own persistence, exceptions, log value projections, and diagnostics never echo
  it.
- The SHA-256 scheme relies on the 192-bit high-entropy random code. It is not for user passwords and
  claims no confidentiality once both the database and process memory are compromised.
- No guarantee that a caller's external transaction is ultimately committed; ServiceMantle never takes
  that transaction over.
- No guarantee that an external rollback restores the in-memory tracking state of the same DbContext.

## Management audit persistence

`ServiceMantle.Audit` (in the core `ServiceMantle` package) defines a product-agnostic management audit domain: `ManagementAuditEvent` (write contract input), `ManagementAuditRecord` (read model), `ManagementAuditQuery`/`ManagementAuditQueryResult` (query contract), and bounded value types `ManagementAuditAction`, `ManagementAuditTargetType`, `ManagementAuditTarget`, `ManagementAuditOperator`, `ManagementAuditOperatorSource`, and the `ManagementAuditOutcome` security result enum (`Unknown`/`Success`/`Failure`/`Denied`). `WellKnownManagementAuditActions`, `WellKnownManagementAuditTargetTypes`, and `WellKnownManagementAuditOperatorSources` provide reusable conventions for installation, administrator login, and configuration-change events; consuming services define additional actions and target types with the same `Parse` pattern (for example `signacore.account_created`). ServiceMantle does not define SignaCore-specific identity, application, credential, signing-key, or OAuth semantics.

`ManagementAuditEvent.Create(...)` enforces the sensitive-content policy before an event can be constructed: metadata keys must normalize to ASCII under NFKC so mixed-script confusables cannot hide a sensitive name; keys that name a secret (`password`, `passwd`, `passphrase`, `accountkey`, `privatekey`, `token`, `connectionstring`, `apikey`, `setupcode`, `authorization`, and similar) are rejected outright. When a description, display name, or metadata value contains a recognized secret assignment or database/credential-bearing URI, the entire free-text field is replaced with `[REDACTED]` so punctuation or opaque quoting cannot expose a suffix; bearer tokens, JWT-like strings, PEM private key blocks, and recognized connection strings are also redacted. Client IPs and correlation IDs use strict format allowlists; opaque operator and target identifiers that contain a supported secret-shaped format are rejected because modifying them would destroy identity semantics.

This sanitization is a defense-in-depth contract for the formats listed above, not a general-purpose data-loss-prevention engine: an opaque bare value has no intrinsic signal that distinguishes a secret from ordinary audit text. Callers **must not** place connection strings, external root keys, database administrator credentials, setup codes, passwords, tokens, or other sensitive configuration values in any audit field. Consumption-specific metadata should use an explicit non-secret allowlist before calling ServiceMantle. The persistence write guarantee applies to records staged through `EfCoreManagementAuditWriter<TDbContext>`: the writer reapplies the supported-format policy before the caller saves the shared unit of work. The mapped audit entity is internal and no writable audit `DbSet` is exposed by the package. Direct SQL, imports, and administrative database writes are outside that write guarantee; the query boundary still revalidates such legacy rows so recognized sensitive content is not returned unchanged.

`ServiceMantle.Persistence.Relational` adds:

- Internal entity mapping for `service_audit_logs`; consumers do not expose a writable audit `DbSet`.
- `ModelBuilder` extension `AddServiceMantleManagementAudit(...)` for model registration. Pass the
  consuming database's `ManagementAuditDatabaseDialect` so every persisted text column is bounded by the provider's encoded-byte function and the generated constraints use valid SQL. For supported dialects, each finite query page (including its lookahead row) uses the same SQL read to replace over-limit text with a bounded placeholder and report the violation, so oversized persisted values are not returned to or materialized by EF before the whole page fails with `audit.entity_invalid`. This does not bound database execution plans or provider-internal buffering. Domain validation continues to enforce the exact character and format limits.
- `EfCoreManagementAuditWriter<TDbContext>` implementing `IManagementAuditWriter`. It only stages the internal entity on the caller's configured `DbContext` — it never calls `SaveChangesAsync` and never commits a transaction. The write participates in whatever unit of work or explicit transaction the caller already owns, and future Setup/configuration flows can call it before their own `SaveChangesAsync` to persist an audit record atomically with their own changes.
- `EfCoreManagementAuditQueryService<TDbContext>` implementing `IManagementAuditQueryService`, providing bounded keyset-paginated queries filtered by action, target, operator, and time range. The first result returns an opaque `ContinuationCursor`; pass it unchanged to the immediately following `ManagementAuditQuery` rather than using an unbounded offset. The cursor is bound to the normalized filters, sort order, page size, and next page number, so it cannot be silently reused with a different query.

`TotalCount` is the count observed while each query executes and may change when rows are inserted or deleted concurrently. Continuations have ordinary keyset semantics: they avoid offset drift and repeated rows already passed in the ordering, but they do not represent a database snapshot. A concurrently inserted backfilled record whose ordering key lies after the cursor can therefore appear on a later page.

```csharp
public sealed class MyDbContext : DbContext, IServiceDbContext
{
    public DbSet<ServiceInstallationEntity> ServiceInstallations { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.AddServiceMantleInstallation();
        modelBuilder.AddServiceMantleManagementAudit(ManagementAuditDatabaseDialect.PostgreSql);
    }
}

var writer = new EfCoreManagementAuditWriter<MyDbContext>(dbContext);
var auditEvent = ManagementAuditEvent.Create(
    ManagementAuditOperator.Create(WellKnownManagementAuditOperatorSources.InteractiveAdmin, operatorId: "admin-1"),
    WellKnownManagementAuditActions.ConfigurationChanged,
    ManagementAuditTarget.Create(WellKnownManagementAuditTargetTypes.Configuration, "smtp"),
    outcome: ManagementAuditOutcome.Success);

await writer.RecordAsync(auditEvent);
// ... stage other business changes on the same dbContext ...
await dbContext.SaveChangesAsync(); // caller owns save/commit
```

Authentication, admin cookies, log storage/shipping, an HTTP API surface, Setup, and shared configuration are out of scope for this layer; `service_audit_logs` rows are owned by the consuming service database, the same as `service_installations`.

## Provider SPI and validation dispatch

The core library now provides a provider SPI so validation can be extended without changing the core package.

- `IBootstrapDatabaseProvider` implementations are expected in optional provider packages and receive only `BootstrapDatabaseConfiguration`.
- `BootstrapDatabaseProviderRegistry` resolves providers by canonical `Provider` id and aliases using case-insensitive matching.
- `BootstrapDatabaseCandidateValidator` performs generic checks (`database.provider_not_registered`, server-version constraints) and then dispatches to the matched provider, always passing the provider its own canonical id.
- Provider IDs in bootstrap files are validated for safe syntax and canonicalized through the shared resolver; driver-specific behavior is handled by the candidate validator at management time.
- Driver packages are distributed separately, so the ServiceMantle core package stays free of database driver dependencies.

### Canonical provider ids

`BootstrapDatabaseProviderDescriptor.Aliases` is public, so a provider id that reaches the bootstrap
file may be an alias rather than the descriptor's canonical `Id`. One immutable snapshot,
`DatabaseProviderIdResolver`, is the single place that alias rule lives:
`BootstrapDatabaseProviderRegistry` builds it and exposes it as `ProviderIdResolver`.
`BootstrapFileStore` takes the registry itself and canonicalizes through that registry's snapshot;
`DatabaseTargetPreparationProviderRegistry` and `DatabaseMigrationLockProviderRegistry` take that
same snapshot. None of them copies descriptor alias enumeration. Without it, an alias could be persisted, read back verbatim, and then miss the
migration lock registry — producing `migration.lock_not_supported` with no write-time warning.

Guaranteed:

- A registered canonical id or alias, in any casing, resolves to the descriptor's exact `Id`.
  Matching is `OrdinalIgnoreCase`; the output casing is always the descriptor's.
- `BootstrapFileStore.Create`/`Replace` canonicalize before serializing, so a registered alias never
  reaches disk. `Load`/`TryLoad` canonicalize after deserializing, so an alias already on disk is
  canonical to every caller.
- The candidate provider, the target preparation lookup, and the migration lock lookup all see the
  same canonical id, and the keyed registries canonicalize both their registration keys and their
  lookup keys.
- Registration conflicts (a duplicate canonical id, an alias colliding with another alias or with any
  canonical id, in either registration order) are rejected when the snapshot is built.
- A snapshot is fixed at construction; one store and its related keyed registries share one snapshot.

Not guaranteed:

- Bytes on disk are only guaranteed for files written through the store. Hand-edited files, files
  produced by a deployment system, and direct writes are unaffected — though a resolver-aware store
  still canonicalizes registered aliases when reading them.
- Reading never rewrites the file. An existing alias is canonicalized in memory only and becomes
  canonical on disk at the next `Replace()`.
- A string that is syntactically valid but absent from the snapshot cannot be classified as an alias
  or a canonical id, so it is preserved as the caller declared it. The resolver never guesses at
  aliases nobody declared. This keeps the existing third-party and deployment flow where the file is
  written before the provider is registered.
- Resolving an alias never implies a capability. A registered bootstrap provider does not mean a
  target preparation provider or a migration lock provider exists; those still fail closed with
  `database_target_preparation.capability_not_supported` and `migration.lock_not_supported`.
- Alias priority, last-registration-wins, and case-ambiguity rules are not introduced.

Current and planned provider packages are:

- `ServiceMantle.Database.PostgreSql` validates PostgreSQL settings by opening the target database and
  comparing the `current_database()` and `session_user` identities the server actually selected,
  observes server-database targets and explicitly creates a missing one, and provides session-level
  advisory lock capability for multi-instance migration coordination.
- `ServiceMantle.Persistence.Relational` provides shared install-state persistence and consumption patterns.
- `ServiceMantle.Database.Sqlite` validates existing local SQLite files as Bootstrap candidates,
  observes and explicitly prepares file targets, and declares single-instance-only deployment
  support. It supplies no migration lock: a `SingleInstance` migration runs through the
  orchestrator's process-local serialization described in
  [Explicit database deployment mode](#explicit-database-deployment-mode), which coordinates nothing
  across processes or hosts.
- `ServiceMantle.Database.MySql` validates MySQL settings and supported Community product identity,
  observes server-database targets, explicitly creates a missing target without changing an existing
  database, and provides a dedicated-session `GET_LOCK` migration lease.
- `ServiceMantle.Database.MariaDb` validates MariaDB 10.11+ settings and server identity, observes
  server-database targets, explicitly creates a missing target without changing an existing database,
  and provides a dedicated-session `GET_LOCK` migration lease.
- `ServiceMantle.Database.Oracle` validates Oracle 19c+ single-instance PDB password-user
  settings, observes a local user and its same-named schema, and can explicitly create a missing
  user with only `CREATE SESSION` while preserving every pre-existing user. It also provides an
  exclusive `SYS.DBMS_LOCK` migration lease on a dedicated target-user session.
- `ServiceMantle.Database.SqlServer` validates SQL Server 2019+ settings, observes server-database
  targets, explicitly creates a missing target without changing an existing database, and provides
  a session-owned `sp_getapplock` migration lease.

The PostgreSQL provider validates configuration and target connectivity. It also provides session-level advisory lock capability for safe multi-instance migration coordination.

MySQL and MariaDB keep independent provider IDs even if they can share lower-level behavior.

MySQL product validation accepts only official Oracle MySQL Community binary distributions that
present the exact supported tuple: the public driver handshake version, `VERSION()`, and `@@version`
are ordinally equal ASCII three-part versions (major 8 or 9, each part 1–3 digits without leading
zeros), and `@@version_comment` is exactly `MySQL Community Server - GPL`. Signals are neither trimmed
nor case-folded. Empty, conflicting, oversized, malformed, or unrecognized signals fail closed.
Enterprise, HeatWave, Aurora, Percona, MariaDB, TiDB, NDB, and custom source/marked proxy products are
outside this set. A custom build or proxy that copies the allowed tuple exactly is indistinguishable;
these read-only signals are not cryptographic evidence of distribution provenance.

Bootstrap and observation query the product before checking the connected database identity. Only
an initial missing-database or database-access-denied connection error allows one server-level
fallback, with the same credentials and options and only `Database` cleared. Product evidence is
required before preserving the missing-target or permission classification. Authentication and
transport failures do not trigger fallback. Preparation verifies the same administrative session
before any existence check or creation, including adoption of an existing target. Product mismatch
or denied product queries return `database.provider_validation_failed` in bootstrap and
`database_target_preparation.invalid_target` in observation/preparation, without raw signals or
connection diagnostics. Product-query transport failures retain the existing transport categories;
caller cancellation and the preparation deadline take precedence.

The automated product matrix currently uses synthetic signals and scripted sessions, including
Community 8.0/8.4/9.x tuples and rejected product markers. Real Community 8.0/8.4 versus MariaDB
10.11/11.4 cross-product testing is tracked in [#62](https://github.com/philfanzhou/ServiceMantle/issues/62);
these synthetic tests do not certify commercial or cloud services or every matching release.
Product identity does not by itself prove that target and administrative connections reach the
same server instance. Preparation separately enforces the
[server-database identity contract](docs/contracts/server-database-identity.md) before accepting or
creating the target.

Oracle uses a `ServerSchema` target: the canonical local PDB user and its same-named schema are one
identity. Preparation requires an unpooled administrator connection to the same `Data Source` and
direct `CREATE USER`, `DROP USER`, and `CREATE SESSION WITH ADMIN OPTION` privileges. It does not
grant quota or schema-object DDL privileges, repair an existing account, or support RAC, cloud,
root/common users, wallets, tokens, external authentication, proxy authentication, or non-CDB
deployments. SQL Server and SQLite follow their own target semantics.

Every session opened *as the target identity* - bootstrap validation, observation, the preparation
re-checks, and migration lock acquisition - additionally proves, on that same session, that the
connected user is a local non-Oracle-maintained application user: exactly one `USER_USERS` row whose
`USERNAME` matches the normalized target name with `COMMON = 'NO'` and `ORACLE_MAINTAINED = 'N'`.
Any other classification (`YES`, `Y`, null, or an unknown value) fails closed through the existing
outcome mappings, before any target DDL or lock allocation. The name alone is not evidence: a
non-default or empty `COMMON_USER_PREFIX` lets a common user exist without the `C##` prefix, and
maintained identities such as `SYSTEM` are excluded by the classification row, not by name syntax.
Administrative sessions deliberately skip this check - the administrator may legitimately be a
maintained user such as `SYSTEM`. Callers are responsible for using a plain PDB local user as the
service target and never `SYSTEM` or another Oracle-maintained user.

Oracle connection-string syntax errors and rejected attributes (including authentication attributes
not recognized by the pinned ODP.NET version) fail before connecting. Bootstrap returns
`database.connection_string_invalid`; observation and preparation return
`database_target_preparation.invalid_target`, including invalid administrative connection strings.
Parser exceptions and their potentially sensitive messages are not included in these results.

Oracle migration locking is a separately registered capability. The target user needs a direct
`EXECUTE ON SYS.DBMS_LOCK` grant; target preparation deliberately does not grant it. The provider
uses an unpooled, non-enlisted target-user session and never commits the consumer's work unit.

## Explicit database deployment mode

`DatabaseDeploymentMode` is a consumer-supplied choice: `Unspecified`, `SingleInstance`, or
`MultiInstance`. It is not inferred from a connection string, an absent lock provider, or the number
of observed processes, and it is not persisted in Bootstrap connection information. Deployment
capabilities are independent of bootstrap, preparation, and lock registrations.

A provider implements `IDatabaseDeploymentCapabilityProvider`, publishes an immutable
`DatabaseDeploymentCapability` (`SingleInstanceOnly` or `SingleAndMultiInstance`), and supplies a
read-only canonical target identity. `DatabaseDeploymentCapabilityRegistry` captures declarations
using the same provider-id resolver snapshot as the other registries. Equivalent target identities
must be ordinally equal despite credential changes or connection-string spelling; different targets
must remain distinct. The core does not parse paths, hash complete connection strings as target
identities, or provide filesystem identity rules.

`DatabaseDeploymentValidator.Validate(providerId, mode)` reads only the captured declarations. It
performs no I/O and never calls the provider. Missing capability, `Unspecified`, undefined modes, and
`SingleInstanceOnly` with `MultiInstance` fail closed. The result exposes
`PreparationErrorCode = database_target_preparation.capability_not_supported` and
`MigrationErrorCode = migration.lock_not_supported` on rejection. Consumers must call this same
validator before preparation, Setup, or other startup side effects.

```csharp
var deployments = new DatabaseDeploymentCapabilityRegistry(
    deploymentCapabilityProviders, bootstrapProviders.ProviderIdResolver);
var deployment = new DatabaseDeploymentValidator(deployments)
    .Validate(bootstrap.Provider, deploymentMode);
if (!deployment.IsSupported)
{
    logger.LogError("Deployment is not supported: {ErrorCode}", deployment.PreparationErrorCode);
    return; // No preparation or other side effects before this check.
}

var orchestrator = new DatabaseMigrationOrchestrator(executor, lockProviders, deployments);
var migration = await orchestrator.OrchestrateMigrationAsync(
    serviceId, bootstrap, deploymentMode, TimeSpan.FromSeconds(30), cancellationToken);
```

The original migration overload always requires a real distributed lease. The new overload also
requires a real lease for `MultiInstance`; neither missing locks nor deployment declarations provide
an implicit fallback. `SingleInstance` instead resolves the provider's target and serializes calls
for the same canonical provider/target across orchestrator and registry instances in this process,
including calls with different service IDs or passwords. It does not construct an
`IDatabaseMigrationLock`. The next caller re-inspects after acquiring its turn; an already compatible
target skips execution, otherwise only Empty/PendingMigration execute once and require a compatible
final inspection. Failure and cancellation release the process-local turn.

For `SingleInstance`, the acquisition timeout cancels identity resolution and bounds the queue wait;
identity providers must cooperate with cancellation. Once acquired, execution observes only caller
cancellation. Internal cancellation becomes the corresponding safe stage failure; caller cancellation
preserves the original token without a raw inner exception. The existing real-lock path retains its
current contract; [#281](https://github.com/philfanzhou/ServiceMantle/issues/281) and
[#282](https://github.com/philfanzhou/ServiceMantle/issues/282) track its separate cancellation and
unknown-state follow-ups.

This is process-local serialization, not a cross-process lock or proof of deployment topology.
Two processes both configured as `SingleInstance` are not detected or coordinated. Providers own
canonicalization; external file replacement, aliases, other processes, committed side-effect rollback,
and forced termination are outside this contract. Provider packages do not implicitly gain a
declaration; SQLite supplies one only when its capability provider is explicitly added to the
independently constructed deployment registry.

## Database target preparation

Database target preparation is a separate, optional capability from bootstrap validation. A provider that implements `IBootstrapDatabaseProvider` does not automatically support preparing (creating) a missing target; a provider opts in only by also registering an `IDatabaseTargetPreparationProvider` implementation. Callers resolve this capability through `DatabaseTargetPreparationProviderRegistry` and must fail closed with `database_target_preparation.capability_not_supported` when no preparation provider is registered for a database provider id, rather than treating an unsupported provider as already prepared.

ASP.NET Core hosts register the optional capability explicitly on the builder returned by
`AddServiceMantle`; the container-provided registry shares the Bootstrap store's provider-id resolver
snapshot. Registering only the Bootstrap provider does not add target preparation support.

```csharp
services
    .AddServiceMantle(serviceId, instanceId)
    .AddBootstrapDatabaseProvider<PostgreSqlBootstrapDatabaseProvider>()
    .AddDatabaseTargetPreparationProvider<PostgreSqlDatabaseTargetPreparationProvider>();

var preparationProviders = serviceProvider
    .GetRequiredService<DatabaseTargetPreparationProviderRegistry>();
```

The capability models three target kinds via the existing `BootstrapDatabaseTargetKind` enum (`ServerDatabase`, `File`, `ServerSchema`), and exposes three independent observation signals:

- **Server reachable** (`DatabaseTargetObservation.IsServerReachable`) — the database server responded to the connection attempt.
- **Target exists** (`DatabaseTargetObservation.TargetExists`) — `true` when existence was proved, `false` when absence was proved, and `null` when the connection failed before existence could be established.
- **Target connectable** (`DatabaseTargetObservation.IsTargetConnectable`) — a connection to the target itself succeeded.

```csharp
var preparationProviders = new DatabaseTargetPreparationProviderRegistry(
    [new PostgreSqlDatabaseTargetPreparationProvider()],
    providerRegistry.ProviderIdResolver);

if (!preparationProviders.TryGetProvider(bootstrapDatabaseConfiguration.Provider, out var provider))
{
    // Fail closed: this provider does not support target preparation.
    return;
}

var observation = await provider!.ObserveAsync(bootstrapDatabaseConfiguration, cancellationToken);
if (observation.IsTargetConnectable)
{
    return; // Already ready; nothing to prepare.
}

if (observation.TargetExists is not false)
{
    // Authentication failed, existence is unknown, or an existing target is not connectable.
    // Preserve the observation failure instead of turning it into a false AlreadyExists success.
    logger.LogError("Target is not connectable: {ErrorCode}", observation.ErrorCode);
    return;
}

// AdministrativeConnectionString is used only for the duration of this call. It is never
// persisted, logged, included in diagnostics, or returned in any result.
var request = new DatabaseTargetPreparationRequest(bootstrapDatabaseConfiguration, administrativeConnectionString);
var result = await provider.PrepareAsync(request, timeout: TimeSpan.FromSeconds(30), cancellationToken);

if (!result.Succeeded)
{
    logger.LogError("Target preparation failed: {ErrorCode}", result.ErrorCode);
    return;
}

var preparedObservation = await provider.ObserveAsync(bootstrapDatabaseConfiguration, cancellationToken);
if (!preparedObservation.IsTargetConnectable)
{
    logger.LogError("Prepared target is not connectable: {ErrorCode}", preparedObservation.ErrorCode);
}
```

File-target providers receive the same target without a second administrative connection:

```csharp
var fileRequest = DatabaseTargetPreparationRequest.ForFile(bootstrapDatabaseConfiguration);
var fileResult = await fileProvider.PrepareAsync(
    fileRequest,
    timeout: TimeSpan.FromSeconds(30),
    cancellationToken);
```

`ForFile` retains the supplied `Target` and sets `AdministrativeConnectionString` to `null`; it
does not infer the target kind from the provider ID. Server-database and server-schema providers
reject this request shape with `database_target_preparation.invalid_target` before parsing either
connection string or opening a connection. Request `ToString()` and default JSON serialization do
not project either connection string.

`DatabaseTargetPreparationResult.Outcome` reports `Created` or `AlreadyExists`. Implementations must never overwrite, drop, recreate, or otherwise destructively modify a target that already exists.

### Default SQLite WAL header refusal

Default observation reads at most 100 header bytes before opening SQLite. Clean WAL (2/* or */2)
and unknown read/write format versions fail closed as the existing `TargetConflict`, including
Prepare-existing and a competing publish winner; Bootstrap reports `database.connection_failed`.
No journal/WAL/SHM is created. Empty databases and rollback 1/1 retain their behavior. Explicit
checkpoint recovery keeps its dedicated immutable observation path; with the explicit opt-in below,
the same single switch also admits a sidecar-free clean WAL target through one validated checkpoint
attempt. External replacement remains outside the guarantee.

### SQLite Bootstrap validation

`ServiceMantle.Database.Sqlite.SqliteBootstrapDatabaseProvider` declares canonical `SQLite`, a `File`
target, no aliases, and a forbidden `ServerVersion`. Register it explicitly:

```csharp
services
    .AddServiceMantle(serviceId, instanceId)
    .AddBootstrapDatabaseProvider<SqliteBootstrapDatabaseProvider>();
```

Validation reuses the File parsing and read-only observation boundary described below. Only
`TargetConnectable` passes. A missing file returns `database.target_not_found`; invalid File input
or a missing parent returns `database.connection_string_invalid`; access denial returns
`database.permission_denied`; unreadable/invalid databases and sidecar/recovery conflicts return
`database.connection_failed`. Unsupported filesystem capabilities and internal observation failures
return `database.provider_validation_failed`. A different provider id returns
`database.provider_mismatch`, and a supplied server version returns `database.server_version_not_allowed`.
Results contain fixed codes without paths, connection strings, passwords, or underlying exception
text. Caller cancellation propagates with the original token.

Validation does not create, overwrite, repair, migrate, or delete files. Missing targets must be
prepared through an explicit preparation call first. Bootstrap validation, target preparation, and
deployment capabilities are independently registered; registering either of the latter does not
enable Bootstrap validation. Validation adds no deployment gate, cross-process exclusion, or
protection against external file replacement, and inherits the File restrictions below.

### SQLite file target preparation

`ServiceMantle.Database.Sqlite.SqliteDatabaseTargetPreparationProvider` implements both the optional
file-target preparation SPI and the independent deployment capability SPI. ASP.NET Core registration
uses the existing opt-in preparation extension; deployment capabilities remain an explicit consumer
composition and are not inferred from preparation registration:

```csharp
services
    .AddServiceMantle(serviceId, instanceId)
    .AddDatabaseTargetPreparationProvider<SqliteDatabaseTargetPreparationProvider>();

var sqlite = new SqliteDatabaseTargetPreparationProvider();
var deployments = new DatabaseDeploymentCapabilityRegistry(
    [sqlite],
    providerIdResolver);
```

The provider accepts only fully qualified local ordinary-file paths on the current platform. It
rejects relative paths, dot segments, repeated or trailing separators, `|DataDirectory|`, SQLite URI
filenames, memory databases, UNC/device paths, Windows alternate data streams, symbolic links or
reparse points in any existing component, hard-linked target files, read-only mode, shared cache,
non-default VFS selection, and non-empty passwords. Existing component names use the spelling
returned by the filesystem; a missing leaf keeps the caller's spelling. If regular-file type or link
count cannot be established reliably, the provider fails with
`database_target_preparation.capability_not_supported`.

#### Optional WAL crash recovery and clean-WAL intake

The no-argument provider retains its read-only, fail-closed behavior. To opt into one checkpoint
attempt, construct `new SqliteDatabaseTargetPreparationProvider(new SqliteTargetRecoveryOptions(
enabled: true, recoveryTimeout: TimeSpan.FromSeconds(30)))` and register that same instance as
`IDatabaseTargetPreparationProvider` and, for single-instance gate orchestration,
`IDatabaseDeploymentCapabilityProvider`. Recovery is provider-specific; the core gate options
remain unchanged. Bootstrap validation keeps its default read-only observer and does not carry the
opt-in.

The opt-in covers two shapes of an existing local WAL target. With safe WAL/SHM sidecars it is the
crash-recovery path. Without any sidecar, a header-validated clean WAL database (read/write
versions `2/2`) is admitted: `enabled` is the caller's informed declaration that the target is not
concurrently held by another process and that the single checkpoint attempt may write to it.

Recovery requires a stable ordinary existing target — safe ordinary WAL/SHM sidecars when present,
or a clean WAL header without sidecars — plus a single
hard link per file and read/write access. Journals, directories, symbolic/reparse links, hard links,
case aliases, missing targets and uncertain metadata never qualify. The provider reconstructs an
owned `ReadWrite` (never create), private-cache, non-pooled connection, runs only
`PRAGMA wal_checkpoint(TRUNCATE)` once, reads its busy result and releases all resources. It never
explicitly deletes, renames or replaces target/sidecar files, and issues no application writes.
SQLite's own replay/checkpoint/close may change files; during the admission window the directory
may transiently contain `-wal`/`-shm` entries, which is not hidden from concurrent observers. Busy
checkpoints fail closed; recovery is not a repair tool for corrupt databases or concurrent writers.

After successful checkpoint and release, the provider revalidates the target and requires all
sidecars to be absent, then performs one immutable read-only schema observation so WAL mode does
not recreate sidecars. The URI is constructed internally from the validated path; caller URI/VFS
settings remain rejected. This short observation relies on stable local files, since SQLite
immutable reads disable locking/change detection. External replacement, subsequent writes by
other processes, network filesystems and process termination remain outside the guarantee.

Caller cancellation retains its token and sanitized diagnostics, including cancellation during
resource release. An internal budget expiry returns `database_target_preparation.timeout`; SQLite
busy waits have whole-second granularity. A committed checkpoint is not rolled back by later
failure or cancellation. Disable recovery by returning to the default provider registration.

Known behavior evolution for existing consumers of `enabled: true`: a sidecar-free clean WAL target
that previous versions refused as `database_target_preparation.target_conflict` is now admitted by
the pipeline above. Consumers that do not opt in keep byte-for-byte default refusal.

#### Resolving a relative data source against an explicit base directory

Before handing a connection string to EF Core or to ServiceMantle, consumers that keep a relative
`Data Source` in configuration can anchor it with
`ServiceMantle.Database.Sqlite.SqliteDataSource.ResolveConnectionString(connectionString, baseDirectory)`
- usually with the host's content root - so the same relative name resolves to the same file
regardless of the process working directory:

```csharp
var anchored = SqliteDataSource.ResolveConnectionString(
    configuration.GetConnectionString("Main")!,
    builder.Environment.ContentRootPath);
```

The rules are fixed: `:memory:` databases and `file:` URIs are returned unchanged; an
already-absolute data source is returned unchanged; a relative data source is combined with the
supplied absolute base directory and normalized; every other connection-string parameter is
preserved; an empty data source, a `|DataDirectory|` substitution, an unparsable connection string,
or a non-absolute base directory fails with an `ArgumentException` that never echoes the connection
string. The resolution never touches the file system and never creates a directory. A data source
resolved here and the equivalent pre-anchored data source normalize to the same canonical target
identity. Not guaranteed: symbolic links and mount aliases are not resolved, so two different
paths may still denote the same file; choosing the correct base directory is the caller's
responsibility.

Observation performs no writability probe and reconstructs a minimal read-only, private-cache,
non-pooled connection before reading `sqlite_schema`. It never inherits connection initialization
options. A missing parent, inaccessible parent, missing file, unreadable file, and readable SQLite
database remain distinct structured observations. Existing `-journal`, `-wal`, or `-shm` state fails
closed as `database_target_preparation.target_conflict`; ServiceMantle does not attempt recovery.

Preparation requires `DatabaseTargetPreparationRequest.ForFile`. A connectable existing file returns
`AlreadyExists` without opening a write connection. A missing file is initialized under a unique name
in the same directory, closed, and atomically published with the platform's no-replace rename/move
primitive. A concurrent winner is preserved and re-observed. Cancellation or timeout before publication
cleans only the current call's temporary names; publication is the commit point, so later cancellation
may leave a complete target that a retry reports as `AlreadyExists`.

The deployment declaration is `SingleInstanceOnly`. Its canonical target identity is a SHA-256
digest of the validated canonical path, so it is independent of connection-string spelling and does
not return the path. This provides process-local serialization only: no migration lock, cross-process
exclusion, external replacement protection, network-filesystem guarantee, ACL repair, recovery, or
forced-termination cleanup is provided.

### Server identity before creation

PostgreSQL, MySQL, MariaDB, and SQL Server now require a live same-server proof before
accepting or creating a database. A temporary random session-lock challenge on the
administrative connection must be visible through the target endpoint and credentials.
Creation then uses that same administrative session. Host names and connection strings need
not match, so legitimate aliases are supported.

The target login must be able to access the provider's maintenance namespace: the selected
administrative database for PostgreSQL (default `postgres`), no selected database for
MySQL/MariaDB, or `master` for SQL Server. A missing target does not prevent proof. Inability
to authenticate or read the proof fails without creation; a negative proof returns
`database_target_preparation.invalid_target`. This tightens earlier preparation behavior:
invalid target credentials can no longer be bypassed using the administrator's credentials.

Use authenticated stable single-server routes independent of database/user selection.
Unknown proxy routing, session migration, transparent failover, and read-only routing are
outside the supported boundary. See the [server identity contract](docs/contracts/server-database-identity.md)
for evidence, privileges, cleanup, error mappings, and precise non-guarantees.

### PostgreSQL startup gate option preset

`PostgreSqlStartupDatabaseGateOptions.Create(database, allowTargetCreation)` is a pure factory:
MultiInstance, preparation enabled, explicit creation permission, thirty-second lock/preparation
budgets and the existing derived maintenance connection. It preserves the supplied target and
does not read configuration, register services or perform I/O. Invalid provider/connection syntax
throws fixed coded `ArgumentException` without parser inner diagnostics. Register capability,
preparation, locks and an executor separately; the preset does not prove reachability or privileges.

### PostgreSQL target preparation

`ServiceMantle.Database.PostgreSql.PostgreSqlDatabaseTargetPreparationProvider` observes a PostgreSQL target with a single connection attempt. A structured "database does not exist" response (SQLSTATE `3D000`) proves the server is reachable and the target is missing. Authentication errors can occur before PostgreSQL checks the database name, so those observations report a reachable server with `TargetExists == null`; target-level `CONNECT` denial (`42501`) reports a known existing but unreachable target. `PrepareAsync` uses the caller-supplied administrative connection string with pooling forcibly disabled and outside any ambient transaction to check `pg_database` and, only when the target is absent, issue `CREATE DATABASE ... OWNER ...`; the owner is the target connection string's PostgreSQL username and must already exist as a role.

Before creating anything, preparation verifies that the requested database and owner names are actually reachable through Npgsql after creation: Npgsql writes startup-packet identifiers as UTF-8 and PostgreSQL silently truncates them at its 63-byte identifier limit while storing them converted into `server_encoding`, so names are accepted only when their UTF-8 form fits 63 bytes and is byte-identical to their stored form — meaning servers whose `server_encoding` differs from UTF-8 accept pure-ASCII names only. This rejects, before any side effect, names that would otherwise create a database the application can never connect to (for example non-ASCII names on LATIN1 servers). An existing database with the same name is reported as `AlreadyExists` only when it is owned by the target username; a differently-owned database — pre-existing or created concurrently in a race observed as either the `duplicate_database` error (`42P04`) or a unique-key violation on the `pg_database` name index (`23505`) — fails closed with `database_target_preparation.target_conflict` instead of pretending the target is ready.

### MySQL target preparation

`ServiceMantle.Database.MySql` keeps the canonical `MySQL` provider identity independent from
`MariaDB`. Hosts opt in explicitly:

```csharp
services
    .AddServiceMantle(serviceId, instanceId)
    .AddBootstrapDatabaseProvider<MySqlBootstrapDatabaseProvider>()
    .AddDatabaseTargetPreparationProvider<MySqlDatabaseTargetPreparationProvider>()
    .AddMigrationLockProvider<MySqlMigrationLockProvider>();
```

The provider accepts numeric MySQL 8+ server versions and database identifiers that fit MySQL's
64-character limit without control characters, NUL, surrogate code units, or a trailing ASCII
space. `ObserveAsync` only attempts a target connection and never invokes creation. `PrepareAsync`
uses the caller's administrative connection only for that call, clears its database, disables
pooling and ambient transaction enlistment, and creates a missing database with `utf8mb4` and
`utf8mb4_0900_ai_ci`. An exact existing database is returned as `AlreadyExists` without altering
its character set, collation, grants, or contents. When `lower_case_table_names` is `1` or `2`, a
differently-cased name identifies the same logical database and is also returned as `AlreadyExists`;
when it is `0`, database-name matching remains case-sensitive.
MySQL returns `DatabaseAccessDenied` for both existing and missing database names when the account
cannot see either target, so that observation reports `PermissionDenied` with
`TargetExists == null` instead of guessing that the target exists.

The package does not run EF Core migrations, claim MariaDB compatibility, create database users,
grant database permissions, or equate behavior across managed MySQL services. Those remain
independently registered capabilities and deployment concerns.

### MariaDB target preparation

`ServiceMantle.Database.MariaDb` keeps the canonical `MariaDB` provider identity, registration,
version policy, diagnostics, and implementation path independent from `MySQL`. Hosts opt in
explicitly:

```csharp
services
    .AddServiceMantle(serviceId, instanceId)
    .AddBootstrapDatabaseProvider<MariaDbBootstrapDatabaseProvider>()
    .AddDatabaseTargetPreparationProvider<MariaDbDatabaseTargetPreparationProvider>()
    .AddMigrationLockProvider<MariaDbMigrationLockProvider>();
```

The provider accepts numeric MariaDB 10.11+ server versions and verifies the server's MariaDB
product identity on Bootstrap validation, observation, and preparation. Missing-target and
target-permission observations use a second server-level read probe only to establish product
identity; neither observation path creates or changes an object. Preparation checks product
identity before any creation statement, so a MySQL server configured as `MariaDB` fails closed.

Database identifiers must fit MariaDB's 64-character limit without control characters, NUL,
surrogate code units, or a trailing ASCII space. A missing database is created with `utf8mb4` and
`utf8mb4_uca1400_ai_ci`. An exact existing database is returned as `AlreadyExists` without altering
its character set, collation, grants, or contents. When `lower_case_table_names` is `1` or `2`, a
differently-cased name identifies the same logical database and is also returned as `AlreadyExists`;
when it is `0`, database-name matching remains case-sensitive.
MariaDB returns `DatabaseAccessDenied` for both existing and missing database names when the account
cannot see either target, so that observation reports `PermissionDenied` with
`TargetExists == null` instead of guessing that the target exists.

These capabilities do not run EF Core migrations, claim MySQL compatibility, create database users,
grant database permissions, or equate behavior across managed MariaDB services. They do not attempt
to defeat a proxy that deliberately forges the server product version. Those remain consuming-service
and deployment concerns.

### SQL Server target preparation

`ServiceMantle.Database.SqlServer` keeps the canonical `SqlServer` provider identity independent
from every other database provider. Hosts opt in explicitly:

```csharp
services
    .AddServiceMantle(serviceId, instanceId)
    .AddBootstrapDatabaseProvider<SqlServerBootstrapDatabaseProvider>()
    .AddDatabaseTargetPreparationProvider<SqlServerDatabaseTargetPreparationProvider>()
    .AddMigrationLockProvider<SqlServerMigrationLockProvider>();
```

The provider accepts numeric SQL Server 2019 (major version 15) and later version declarations. It
also verifies the connected server major version before accepting a target or creating a database.
Database names must contain 1 through 123 characters and cannot contain NUL, control characters,
surrogate code units, or a trailing ASCII space. Auto-attach (`AttachDBFilename`) connection strings
are rejected before opening a connection because attaching a file would violate read-only
observation. The 123-character limit accounts for the logical log-file name SQL Server generates
when `CREATE DATABASE` does not specify a file list. Names are bracket-delimited and embedded `]`
characters are doubled.

`ObserveAsync` first attempts a connection to the requested database. SQL Server errors 4060 and
916 do not by themselves prove whether a database is missing or hidden by metadata permissions, so
the provider can use the same target credentials for one read-only query against `master`. It
reports `TargetMissing` only when the account has complete database visibility and no matching
database is visible. Otherwise, a hidden database keeps `TargetExists == null`; a visible online
database without access reports `TargetExists == true`. Observation never invokes creation.

`PrepareAsync` uses the caller-supplied administrative connection only for that call, forces its
catalog to `master`, disables pooling, ambient transaction enlistment, and connection retries, and
bounds connection and command timeouts. It queries `sys.databases` and creates only a proven-missing
database with `Latin1_General_100_CI_AS_SC_UTF8`. An exact existing database is returned as
`AlreadyExists` without changing its collation, files, permissions, metadata, or contents. A
non-exact but collation-equivalent collision under the server collation returns
`database_target_preparation.target_conflict`; a concurrent create is rechecked under the same
rules.

These capabilities do not run EF Core migrations, create logins or users, grant permissions,
configure server or storage settings, or claim equivalent behavior on Azure SQL and other managed
services. The same-server proof above applies before target metadata is accepted or a database
is created; it does not expand the supported routing or managed-service boundary.

### Error codes

Safe error codes for database target preparation failures are restricted to this allowlist; result and observation factories reject arbitrary text:
- `database_target_preparation.capability_not_supported` - No preparation provider registered for the database provider.
- `database_target_preparation.provider_mismatch` - The target does not identify this provider's database provider.
- `database_target_preparation.invalid_target` - The target or administrative connection information is not usable.
- `database_target_preparation.server_unreachable` - The database server could not be reached.
- `database_target_preparation.authentication_failed` - The server rejected the supplied credentials before target existence could be established.
- `database_target_preparation.permission_denied` - The target connection or administrative operation lacked permission.
- `database_target_preparation.target_conflict` - Creation collided with an existing, differently-owned object of the same name.
- `database_target_preparation.connection_failed` - A connection could not be established or was lost while preparing the target.
- `database_target_preparation.timeout` - The preparation operation exceeded its allotted timeout.
- `database_target_preparation.preparation_failed` - Preparation failed for a provider-specific reason not covered by another code.
- `database_target_preparation.creation_not_allowed` - The target is missing and creating it was not explicitly permitted; the gate refuses to create it silently.
- `database_target_preparation.not_connectable_after_preparation` - The target was prepared successfully but the follow-up observation still could not connect to it; migration never starts on an unconfirmed target.

Caller-requested cancellation is always propagated as a sanitized `OperationCanceledException` without the underlying database exception, distinct from a timeout failure result. PostgreSQL preparation rejects infinite, non-positive, and timer-unsupported timeouts before starting work; an already-cancelled caller token takes precedence over timeout validation.

## Database migration orchestration

ServiceMantle provides provider-agnostic migration orchestration that ensures safe multi-instance execution of consuming service migrations under an optional provider-specific lock.

The orchestration flow:
1. Acquire a provider-specific migration lock (e.g., PostgreSQL advisory lock).
2. Inspect the current database state while monitoring the acquired lease.
3. Skip migration if the database is already at the current compatible version (allowing waiting instances to pass without re-executing).
4. Fail closed if the database version is newer than the application supports.
5. Execute the consuming service's complete migration workflow exactly once only for `Empty` or
   `PendingMigration`; `InspectionFailed` and undefined observation states fail closed with
   `migration.inspection_failed`.
6. Re-inspect the database state under the same monitored lease to ensure migration succeeded.
7. Always release the lock, even on failure or cancellation.

The consuming service implements `IDatabaseMigrationExecutor` to define its migration logic:

```csharp
public interface IDatabaseMigrationExecutor
{
    // Inspect database state: Empty, CurrentVersionCompatible, PendingMigration, VersionTooNew, or InspectionFailed
    ValueTask<MigrationObservationState> InspectAsync(CancellationToken cancellationToken = default);

    // Execute the complete migration workflow
    ValueTask ExecuteAsync(CancellationToken cancellationToken = default);
}
```

The orchestrator passes a token linked to caller cancellation and the acquired lease's
`IDatabaseMigrationLock.LeaseLost` signal into every inspection and execution. Executors must observe
that token promptly. Caller cancellation retains `OperationCanceledException` semantics even when it
races with lease loss; lease loss instead returns `migration.lock_failed` and prevents any later stage
from starting. This cannot roll back database or external side effects committed before the signal.

The `DatabaseMigrationOrchestrator` is instantiated with the executor and a lock provider registry:

```csharp
var executor = new MyServiceMigrationExecutor(dbContext);
var lockProviders = new DatabaseMigrationLockProviderRegistry(
    [new OracleMigrationLockProvider()],
    providerRegistry.ProviderIdResolver);
var orchestrator = new DatabaseMigrationOrchestrator(executor, lockProviders);

var result = await orchestrator.OrchestrateMigrationAsync(
    serviceId,
    bootstrapDatabaseConfiguration,
    lockAcquireTimeout: TimeSpan.FromSeconds(30));

if (!result.Succeeded)
{
    // Safe error code and message without exposing secrets
    logger.LogError("Migration failed: {ErrorCode}: {Message}", result.ErrorCode, result.ErrorMessage);
}
```

### PostgreSQL advisory lock

`ServiceMantle.Database.PostgreSql.Migration.PostgreSqlMigrationLockProvider` provides session-level advisory locks using `pg_try_advisory_lock` with bounded polling. The lock key is derived from the service identifier using SHA-256, ensuring stability across processes, machines, and restarts.

Lock acquisition respects both the caller-provided timeout and cancellation token. The lock is held
for the lifetime of the returned lease object, and is released either explicitly (`DisposeAsync`) or
implicitly when the connection closes. The acquired lease probes its dedicated connection every 250
milliseconds with a one-second command timeout and exposes detected session loss through
`LeaseLost`. The running-process detection bound is five seconds, including scheduling margin.
Process suspension, severe thread-pool starvation, or an environment that prevents command timeout
delivery is outside that bound; detection is not zero-latency.

### Oracle Autonomous Database support boundary

Autonomous Serverless and Autonomous Dedicated are unsupported for Bootstrap acceptance, successful
target observation, target preparation and migration locking. Existing users, ADMIN privileges,
walletless TLS or a callable DBMS_LOCK package do not enable these capabilities. The provider retains
the self-managed single-instance PDB requirement and rejects proven cloud topology before preparation
DDL or lock allocation. Proven unsupported topology maps to target `invalid_target` and
`migration.lock_not_supported`; authentication and transport failures before topology is known retain
their existing classifications and do not prove target absence.

See the [Autonomous decision](docs/decisions/0006-oracle-autonomous-database.md) for the Serverless/
Dedicated distinctions, exact Bootstrap/observation/preparation/lock error matrix, the existing parser
limitation tracked separately by [#274](https://github.com/philfanzhou/ServiceMantle/issues/274), and the
real-cloud evidence required before support can be reconsidered. No real Autonomous support evidence
is claimed, no wallet/cloud credential management is added, and Oracle Free CI is not Autonomous CI.

### Oracle deployment capability

`services.AddServiceMantleOracleDeploymentCapability()` explicitly and idempotently registers
only the `SingleAndMultiInstance` deployment declaration. The built-in Oracle capability
**does not provide a single-instance canonical schema identity**: it returns empty without
parsing a connection string or performing I/O, and core orchestration deterministically returns
`migration.lock_not_supported` without entering the executor. Use `MultiInstance` with a real
Oracle lock provider. To support single-instance with your own canonical schema contract,
register your custom `IDatabaseDeploymentCapabilityProvider` instead of the built-in one; do
not register two declarations for Oracle. Bootstrap, target preparation and locks stay independent.

### Oracle DBMS_LOCK

`ServiceMantle.Database.Oracle.Migration.OracleMigrationLockProvider` derives a stable name as
`ServiceMantle.Migration.` followed by the lowercase SHA-256 digest of the normalized `ServiceId`.
It obtains the same-name handle with `DBMS_LOCK.ALLOCATE_UNIQUE_AUTONOMOUS`, requests `X_MODE` with
the remaining bounded acquisition timeout and `release_on_commit => FALSE`, then explicitly releases
the handle before closing the dedicated session. Missing direct package access fails with
`migration.lock_not_supported`. Unsupported declared versions or password identities, proven
unsupported runtime topologies, and denied topology probes use the same code; these are rejected
before lock allocation or request. Malformed configuration (provider/version/connection syntax or
missing data source), session identity mismatches, authentication/transport failures, and unknown
SQL failures remain `migration.lock_failed`. Null arguments and invalid acquisition timeouts retain
argument exceptions. Caller cancellation takes precedence over classified operational failures.
Errors contain no connection, identity, or underlying exception details.

The lease probes its session every 250 milliseconds with a one-second command timeout and signals
detected loss within the same conservative five-second running-process bound as the PostgreSQL
provider. That signal prevents orchestration from reporting success after Oracle has released a lock
because its session ended. It cannot undo consumer side effects performed before loss was detected,
and it is not a fencing token.

Oracle RAC and migration-lease transfer across session failover or transparent replay are
unsupported. A recovered connection does not establish ownership of the original lock. Use a
single-instance PDB with a dedicated session that cannot be transparently replaced; a failed
migration must restart as a new orchestration call. See the
[RAC and failover decision](docs/decisions/0005-oracle-rac-and-failover.md) for the support boundary
and the evidence required before it can be expanded.

### MySQL named lock

`ServiceMantle.Database.MySql.Migration.MySqlMigrationLockProvider` uses MySQL `GET_LOCK` on an
unpooled, non-enlisted target-database session. Its exact 64-byte ASCII name is `sm:migration:`
followed by the first 51 lowercase hexadecimal characters of the normalized `ServiceId` SHA-256
digest. Connection, Community product and database-identity validation, and the parameterized
`GET_LOCK` call share one positive bounded acquisition timeout. Timeout maps to
`migration.lock_timeout`; SQL, unsupported product, target identity, null-result, and internal
cancellation failures map to the safe `migration.lock_failed` classification when the caller token
remains active.

The lease rechecks product, database, and connection identity on the same session every 250
milliseconds with a one-second command timeout and permanently signals `LeaseLost` within the
conservative five-second running-process bound. Disposal attempts `RELEASE_LOCK` once, then closes
the dedicated session as the authoritative fallback. The lock is server-process/session scoped,
not a fencing token, and does not transfer across transparent reconnects or servers. The real test
matrix covers official MySQL Community 8.0/8.4 and rejects MariaDB 10.11/11.4; it does not establish
support for other MySQL-compatible products or managed services.

### MariaDB named lock

`ServiceMantle.Database.MariaDb.Migration.MariaDbMigrationLockProvider` uses MariaDB `GET_LOCK` on
an unpooled, non-enlisted target-database session. Its exact 64-byte ASCII name is `sm:migration:`
followed by the first 51 lowercase hexadecimal characters of the normalized `ServiceId` SHA-256
digest. Connection, MariaDB product and database-identity validation, and the parameterized
`GET_LOCK` call share one positive bounded acquisition timeout; timeout returns
`migration.lock_timeout`, while SQL, product, identity, and null-result failures return the safe
`migration.lock_failed` classification.

The lease probes the same connection identity every 250 milliseconds with a one-second command
timeout and signals permanent `LeaseLost` within the conservative five-second running-process bound.
Disposal attempts `RELEASE_LOCK` once and then closes the dedicated session as the authoritative
fallback. The lock is session-scoped rather than transaction-scoped, recursive acquisition is not a
supported usage, and the lease is not a fencing token; it cannot undo side effects committed before
loss is detected.


### SQL Server deployment capability

Register SQL Server deployment support explicitly with
`services.AddServiceMantleSqlServerDeploymentCapability()`. Single-instance identity accepts
an explicit database and a single TCP endpoint, normalizes host/default port 1433, and opens
one owned unpooled, non-enlisted connection to read `SELECT DB_NAME()`. The server's canonical
name is encoded ordinally with provider/domain, host and port, independently of credentials.
Named instances, non-TCP protocols, LocalDB, attached files, failover partners and ambiguous
endpoints return an unsupported identity without I/O. Driver failures expose a fixed exception
without inner diagnostics; caller cancellation retains its token after resource release.
Multi-instance still needs a separately registered real lock and does not probe identity.
DNS/proxy/server aliases are not resolved by this provider.

### SQL Server application lock

`ServiceMantle.Database.SqlServer.Migration.SqlServerMigrationLockProvider` derives the resource as
`ServiceMantle.Migration.` followed by the full 64-character lowercase SHA-256 digest of the
normalized `ServiceId`. It opens the configured target database with pooling, ambient enlistment,
and connection retries disabled, verifies SQL Server 2019+ and `DB_NAME()`, and calls
`sys.sp_getapplock` with `Exclusive`, `Session`, and the `public` database principal. Connection,
identity validation, and lock acquisition share one positive timeout no greater than
`int.MaxValue` milliseconds.

Return codes 0 and 1 acquire the lease; -1 is `migration.lock_timeout`, while cancellation,
deadlock, parameter, SQL, identity, and other failures retain the documented safe cancellation or
`migration.lock_failed` behavior. A direct application-lock permission denial is
`migration.lock_not_supported`. The lease verifies `APPLOCK_MODE` and its session identity every
250 milliseconds with a one-second command timeout, signalling permanent `LeaseLost` within the
conservative five-second running-process bound. Disposal attempts `sp_releaseapplock` once and then
closes the dedicated session as the authoritative fallback. The lock is scoped to one database,
uses session rather than transaction ownership, is not a fencing token, and cannot undo already
committed migration side effects.

No lock provider for SQLite is implemented in this release.
Multi-instance migrations without registered lock support fail closed with
`migration.lock_not_supported`.

### Error codes

Safe error codes for migration failures:
- `migration.lock_not_supported` - No lock provider registered for the database.
- `migration.lock_timeout` - Lock acquisition exceeded the timeout.
- `migration.lock_failed` - Lock acquisition failed or an acquired lease was lost before completion.
- `migration.inspection_failed` - Database state could not be determined.
- `migration.version_too_new` - Database schema is newer than the application.
- `migration.execution_failed` - The consuming service's migration executor failed.
- `migration.final_state_invalid` - Database state after migration is not compatible.

### Core schema evidence model and comparer

The core package (`ServiceMantle.Migration`, per [ADR 0008](docs/decisions/0008-schema-evidence-components.md))
ships the provider-neutral evidence models takeover executors are built on: `SchemaSnapshot` (the
actual structure one reader observed), the isomorphic `ExpectedSchema`, the pure-function
`SchemaEvidenceComparer.Compare(snapshot, expected)` returning every structured
`SchemaDifference`, and `SchemaEvidenceReadResult`, which keeps the two read facts — target
database missing versus read failed — separate so consumers classify them on their own.

```csharp
SchemaEvidenceReadResult read = await reader.ReadAsync(connection, cancellationToken);
if (read.State != SchemaEvidenceReadState.Succeeded)
{
    // The consumer decides: a missing target may mean an empty database, a failed read means
    // inspection failed. The identifier-only message carries no SQL or connection values.
    return Classify(read.State, read.Message);
}

var differences = SchemaEvidenceComparer.Compare(read.Snapshot, expectedSchema);
// All differences across the declared dimensions; a missing column carries its expected
// nullability and stored-default flag as backfill evidence. The comparer decides nothing.
```

Comparison dimensions: table existence (schema-qualified, ordinal), column existence and each
column's type string (exact match — no dialect normalization), nullability, and identity kind;
primary key columns; foreign key shape (columns, referenced table/columns) and delete rule; and
non-constraint index columns and uniqueness. `SchemaColumn.HasStoredDefault` is evidence only and
never produces a difference by itself; nothing outside the dimensions (check constraints, default
values, triggers, views, permissions) is compared. Differences are deterministic in order and
contain identifiers and structural facts only. Both follow-up slices — the PostgreSQL reader in
the provider package and the EF model expected-derivation with baseline stamping in the
persistence package — are delivered; this slice adds no dependencies to the core package. See
[docs/contracts/schema-evidence-models.md](docs/contracts/schema-evidence-models.md).

### Explicit EF relational object evidence

`EfCoreExpectedSchemaDerivation.Derive(model, new EfCoreExpectedSchemaDerivationOptions(true, resolver))`
reports relational PK/FK/index names and plain key counts. The optional resolver receives an
`ITableIndex` and returns store column names for INCLUDE; null means no INCLUDE. Invalid results
or resolver exceptions fail without echo or inner exceptions. Legacy derivation does not invoke
this resolver. The caller owns its purity and maps provider properties to store columns.

### EF model expected derivation and baseline stamping

The EF Core persistence package (`ServiceMantle.Persistence.Relational.Migration`) closes the two
remaining library halves of the takeover evidence flow, per
[ADR 0008](docs/decisions/0008-schema-evidence-components.md):

- `EfCoreExpectedSchemaDerivation.Derive(model)` turns a finalized relational `IModel` into the
  isomorphic `ExpectedSchema`: every table-mapped table with its columns (store type, nullability,
  identity kind, stored-default evidence bit), primary key, foreign keys (referenced schema/table/
  columns plus the relational delete rule), and non-constraint indexes. Derivation is deterministic;
  view mappings are not derived. Identity derivation maps the SQL-standard strategies only —
  generated always / by default as identity map to the matching `SchemaIdentityKind`, while serial
  columns, sequences, and provider-specific generation such as SQL Server `IDENTITY` deliberately
  derive `None`. Schema identifiers are exactly what the model reports, so a model without a
  configured default schema derives null — align expected identifiers with the reader's output (for
  PostgreSQL, configure the `public` schema) before comparing.
- `EfCoreMigrationBaselineWriter` stamps one baseline migration id into the EF migrations history
  table on a caller-owned connection: the history table is created when missing through the
  provider's own `IHistoryRepository` create-if-not-exists script, and the row is written with one
  parameterized idempotent `INSERT … SELECT … WHERE NOT EXISTS` statement, all inside a single
  transaction the writer owns. Repeated stamps neither duplicate nor overwrite the row (the call
  returns whether it inserted); a failure or cancellation rolls the whole transaction back, leaving
  no half-created table or row.

```csharp
var expected = EfCoreExpectedSchemaDerivation.Derive(context.Model);
var differences = SchemaEvidenceComparer.Compare(read.Snapshot, expected);

// After its own evidence checks pass — the writer validates nothing about the id.
var writer = new EfCoreMigrationBaselineWriter(context);
var inserted = await writer.WriteBaselineAsync(
    dedicatedConnection, "20260101000000_InitialCreate", "10.0.11", cancellationToken);
```

Which id is written, and when, is always the caller's decision; the writer never verifies that the
stamped id matches the database's actual structure and never commits anything outside its own
transaction. Verified on SQL Server (integration tests) and SQLite; the statement form targets
providers whose dialect accepts a parameterized `SELECT` without `FROM` (PostgreSQL, SQL Server,
SQLite — MySQL/Oracle-family dialects are not covered).

### Explicit PostgreSQL object evidence

`ReadAsync(connection, new PostgreSqlSchemaEvidenceReadOptions(true, [("app", "items")]), token)`
selects exact schema/table pairs and reports real PK/FK/index names, expression key counts and
INCLUDE columns. Null scope selects all candidate tables; empty scope returns no tables while
migration history still reads. The legacy entry retains its evidence dimensions. Expressions
are not interpreted; caller connections and transactions remain caller-owned. Every completion,
including resource release and failure, observes the caller token without exposing driver text.

### PostgreSQL schema evidence reader

The PostgreSQL provider package (`ServiceMantle.Database.PostgreSql.Migration`, per
[ADR 0008](docs/decisions/0008-schema-evidence-components.md)) reads the database's evidence
read-only on the caller's connection and returns it as one `SchemaEvidenceReadResult`:

```csharp
var reader = new PostgreSqlSchemaEvidenceReader();
SchemaEvidenceReadResult result = await reader.ReadAsync(connection, cancellationToken);
// Succeeded: applied EF migration ids (read order) plus the complete SchemaSnapshot —
// tables with their pg_namespace schema, columns (format_type string, nullability,
// attidentity -> identity kind, pg_attrdef existence -> stored-default evidence bit),
// ordered primary keys, foreign keys (columns, referenced schema/table/columns, delete
// rule), and non-constraint indexes (columns, uniqueness; names are not in the model).
// TargetDatabaseMissing: decided solely by SQLSTATE 3D000 — authentication, network,
// timeout, and permission failures are never reported as "missing"; they are the separate
// ReadFailed fact. Caller cancellation propagates as OperationCanceledException.
```

The read never starts its own transaction and never writes; it opens the caller's connection
when closed (so the 3D000 fact is observable) and never closes it. The migrations history table
is reported through the applied ids, never as a snapshot table; a database without it reads as
"no migrations applied". Indexes with expression columns stay outside the model, and the whole
read is one observation, not a transactional point-in-time image — sequencing against concurrent
DDL is the caller's responsibility (usually the orchestrator lease). Expected-side identifier
alignment is the caller's responsibility per the contract: for example an EF model without a
configured default schema derives null while the reader reports `public`. The end-to-end
takeover flow — reader, derivation, comparer, and baseline stamp — is shown in
[MIGRATION_ORCHESTRATION.md](MIGRATION_ORCHESTRATION.md#证据构件用法遗留库接管).

## Startup database gate

`AddStartupDatabaseGate` composes deployment validation, optional target preparation, migration
orchestration, and a process-local startup receipt into one explicit registration. The gate runs
during host startup, before the web host starts accepting requests, and fails the host startup when
any stage fails.

```csharp
services.AddServiceMantle(serviceId, instanceId)
    .AddDatabaseMigration<MyServiceMigrationExecutor>()
    .AddStartupDatabaseGate(new StartupDatabaseGateOptions(
        database: bootstrapDatabaseConfiguration,        // read from your own configuration
        deploymentMode: DatabaseDeploymentMode.MultiInstance,
        lockWaitBudget: TimeSpan.FromSeconds(30),
        enableTargetPreparation: true,
        allowTargetCreation: false,
        maintenanceConnectionString: PostgreSqlMaintenanceConnection.DeriveConnectionString(
            bootstrapDatabaseConfiguration.ConnectionString)));
```

The fixed sequence: deployment validation (captured declarations only, before any I/O), then — only
when `enableTargetPreparation` is true — observe the target, prepare it only when a missing target
and explicit creation permission coincide, and re-observe to confirm the target is connectable
before migration starts; then `DatabaseMigrationOrchestrator.OrchestrateMigrationAsync`; then the
receipt. Any failure fails the host startup, and the receipt records `Failed` with a safe error code
first. Caller cancellation ends the gate with `OperationCanceledException` without recording success.

- Target preparation is an explicit switch: disabled means no `IDatabaseTargetPreparationProvider`
  is called at all. An existing target is only observed, never repaired or replaced; unreachable
  servers, authentication, permission, and identity failures are refused and never interpreted as a
  missing target.
- `allowTargetCreation` defaults to `false`: a missing target is refused with
  `database_target_preparation.creation_not_allowed` unless creation was explicitly permitted.
  A server target additionally requires `maintenanceConnectionString` (for PostgreSQL, derive it
  with `PostgreSqlMaintenanceConnection.DeriveConnectionString`, which only replaces the database
  name with `postgres`); file targets need no maintenance connection.
- `StartupDatabaseReceipt` is the process-local, one-way receipt (`NotStarted` → `Running` →
  `Succeeded` or `Failed`, terminal states never change) for health reporting to read.
- The same `StartupDatabaseGate` implementation backs the hosted entry and any direct,
  caller-driven invocation (`gate.RunAsync(options, receipt, serviceId, token)`), for consumers
  that run the sequence before the host is built or inside their own outer initialization lock.
  Both entries share identical ordering, failure, and error-code semantics.
- No `IConfiguration` is read: the caller reads its own configuration and supplies the values.

For caller-driven execution, register `services.AddServiceMantleStartupDatabaseGateServices()`
from the core package, or call the same method on `ServiceMantleBuilder`. This registers the gate,
receipt and shared registries without options, service identity, configuration or a hosted entry.
It performs no I/O and does not resolve an executor. Supply your providers and executor, build the
container, obtain the gate and receipt, then call `gate.RunAsync(options, receipt, serviceId, token)`
when your configuration is ready. The direct and hosted registration methods can be called in
either order; their services remain singletons and the first hosted options registration is retained.
The gate never directly disposes an executor: externally constructed singleton instances stay
caller-owned, while DI-owned scoped executors are released with the gate's scope as before.

Not guaranteed: nothing spans the preparation and the migration transactionally — a created target
or a committed migration is not undone by a later failure or cancellation; multi-instance target
creation keeps the preparation provider's existing concurrency semantics; consumers bypassing the
gate are not covered. The gate does not run EF Core migrations itself — the consuming service's
`IDatabaseMigrationExecutor` stays responsible for execution and takeover decisions.

### Standalone target preparation

`await gate.PrepareAsync(options, token)` runs the same deployment validation and optional target
preparation stage as `RunAsync`, without creating a migration scope, resolving an executor, or
reading/updating any receipt. `StartupDatabasePreparationResult` contains only `Succeeded`, a safe
`ErrorCode` and `Skipped`. Disabled preparation still validates deployment and returns skipped
success with zero provider calls; this does not prove the target exists or is connectable.

After successful enabled preparation, callers can explicitly skip it in the later complete run:

```csharp
var preparation = await gate.PrepareAsync(options, token);
if (!preparation.Succeeded)
    throw new InvalidOperationException(preparation.ErrorCode);
var migrationOptions = new StartupDatabaseGateOptions(
    options.Database, options.DeploymentMode, options.LockWaitBudget);
var result = await gate.RunAsync(migrationOptions, receipt, serviceId, token);
```

There is no cached preparation state, automatic skip decision, receipt transition, or one-time
limit on the standalone step. Creation permission, server maintenance connection requirements,
provider timeouts, failure codes and caller cancellation are shared with the complete run. A
provider's normal, exceptional or cleanup completion is followed by the caller cancellation
checkpoint. Internal cancellation remains a finite failure. Only the complete run writes the
receipt. Changes made by callers or other actors between steps are outside the guarantee, and
committed target creation is not rolled back after later failure or cancellation.

## Non-goals (first version)

- No product-specific user / OAuth / JWT domain models.
- No management frontend.
- No business migration or service-specific logic.

## Structured logging security

The core package provides a sink-neutral, fail-closed structured value sanitizer. Its guaranteed
field/Header/type boundaries and deliberately limited free-text detection contract are documented in
[`LOGGING_SECURITY.md`](LOGGING_SECURITY.md).

`ServiceMantle.Web` can opt into one startup-time sensitive request Header snapshot and the
ServiceMantle-owned diagnostic projection that consumes it:

```csharp
var serviceMantle = builder.AddServiceMantle(
    ServiceId.Parse("catalog"),
    InstanceId.Parse("catalog-01"));

serviceMantle.AddSensitiveHeaders(options =>
{
    options.DeniedHeaderNames = ["X-Deployment-Secret"];
});

var projector = app.Services.GetRequiredService<RequestHeaderDiagnosticProjector>();
IReadOnlyDictionary<string, object?> safeHeaders = projector.Project(httpContext.Request.Headers);
```

The immutable snapshot always contains the built-in authentication, cookie, and API-key names from
`StructuredLogSanitizerDefaults.BuiltInDeniedHeaderNames`. Consumer additions use HTTP token syntax,
merge case-insensitively, and cannot remove a built-in. Invalid names, collection enumeration
failures, and a separately registered `StructuredLogSanitizer` fail when the Host starts using only
stable error metadata. The DI-provided sanitizer and request projector consume the same snapshot;
denied single-value and multi-value Headers both become `[REDACTED]`.
`AddSensitiveHeaders` and `AddServiceMantleSerilog` can be called in either order and share that
snapshot. A sanitizer registered separately by the consumer remains a startup conflict.

The registry has no runtime update or removal API. Product-specific names must be added explicitly.
It does not mutate the original request Headers and does not govern third-party logging providers,
message templates, Activity tags, tracing exporters, or any path that bypasses the projector.

The optional `ServiceMantle.Logging` package installs a Serilog Console pipeline whose structured
properties always pass through that sanitizer:

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceMantleSerilog(options =>
{
    options.MinimumLevel = LogLevel.Information;
    options.IncludeScopes = true;
    options.FlushTimeout = TimeSpan.FromSeconds(2);
});
```

Optional per-category minimum level overrides mirror the ASP.NET Core `LogLevel` per-category
shape and share the same Microsoft.Extensions.Logging vocabulary:

```csharp
builder.AddServiceMantleSerilog(options =>
{
    options.MinimumLevel = LogLevel.Information;
    options.MinimumLevelOverrides = new Dictionary<string, LogLevel>
    {
        ["Microsoft.AspNetCore"] = LogLevel.Warning,
        ["Microsoft.EntityFrameworkCore.Database.Command"] = LogLevel.Warning,
    };
});
```

A key matches a category when it equals the category or is a prefix of it ending on a dot
boundary, and the longest matching key wins (`Microsoft` matches
`Microsoft.AspNetCore.Hosting`; `Microsoft.AspNetCor` matches nothing under
`Microsoft.AspNetCore`). Keys are trimmed, case-sensitive, non-empty, and at most 256 characters
long; values must be defined log levels other than `LogLevel.None`. Keys that differ only in
surrounding whitespace are the same key: repeating it with the same level is accepted
idempotently, while repeating it with different levels fails deterministically when the Host
starts, regardless of dictionary ordering. Leaving `MinimumLevelOverrides` unset - or setting
an empty map - keeps the previous filtering behavior exactly, so existing consumers need no
code change. Console and the optional remote sinks observe the same filtered result; the
overrides change filtering only, never sanitization, message content, or delivery semantics,
and third-party logging providers outside this pipeline are not governed by them.

The default output template is deterministic and includes structured properties. Equivalent
normalized registrations are idempotent. Invalid option values, conflicting registrations, or an
existing Serilog configuration fail when the Host starts, using only stable field names and error
codes. Public options cannot disable or bypass structured-property sanitization. Sanitizer failures
emit `[SANITIZATION_FAILED]`, and controlled shutdown or an observable unhandled exception starts a
bounded, exactly-once flush.

Registration removes existing `Microsoft.Extensions.Logging` providers so that another Console
provider cannot receive unsanitized properties. Add any intentional non-Console providers after this
extension. This package does not sanitize caller-interpolated free text in message templates and
cannot flush after forced termination such as `SIGKILL`, a host crash, or stack overflow.

`ServiceMantle.Logging` also ships an opt-in Grafana Loki sink behind the same mandatory sanitizer;
no extra package reference is needed. It is disabled by default, and referencing the package without
calling `AddServiceMantleGrafanaLoki` leaves the console sink factory in place and registers nothing
Loki-owned. Authentication is resolved at startup from a non-secret name and is never part of the
options snapshot. The resolver contract lives in the core package's `ServiceMantle.Logging`
namespace, so implementing it requires no provider-named using:

```csharp
builder.AddServiceMantleSerilog();
builder.Services.AddSingleton<ServiceMantle.Logging.IRemoteLogAuthorizationResolver, LokiAuthorizationResolver>();
builder.AddServiceMantleGrafanaLoki(options =>
{
    options.Enabled = true;
    options.Endpoint = new Uri("https://logs.example.com/grafana");
    options.AuthorizationHeaderResolverName = "primary-loki";
    options.BatchSize = 100;
    options.QueueLimit = 1_000;
    options.FlushPeriod = TimeSpan.FromSeconds(2);
    options.ShutdownDrainTimeout = TimeSpan.FromSeconds(5);
});
```

Enabled endpoints must use absolute HTTP(S) URIs with a host and without user information, query
strings, or fragments. Transport security is the deployment's choice; an internal HTTP Loki
endpoint works with no extra switch:

```csharp
builder.AddServiceMantleGrafanaLoki(options =>
{
    options.Enabled = true;
    options.Endpoint = new Uri("http://ruoyu-loki:3100");
});
```

Leaving `AuthorizationHeaderResolverName` unset configures the no-authentication mode: no resolver
registration is required, no authorization value is resolved, and requests carry no `Authorization`
header. Any explicitly set value - including whitespace - keeps the strict name validation. Batch
size is limited to 1-1,000, queue capacity to 100-50,000 events, and flush and shutdown drain
periods to 1-30 seconds. Invalid configuration, a missing resolver, or an unavailable authorization
value fails when the Host starts without including submitted values in the exception.

The caller owns network trust and access control: ServiceMantle does not verify that an HTTP
endpoint is reachable only over a trusted network.

An explicit `Labels` map attaches fixed stream labels to every emitted Loki stream, for consumers
migrating existing Grafana queries and alerts that select on labels such as `service`:

```csharp
builder.AddServiceMantleGrafanaLoki(options =>
{
    options.Enabled = true;
    options.Endpoint = new Uri("https://logs.example.com/grafana");
    options.Labels = new Dictionary<string, string> { ["service"] = "Ruoyu.Admin" };
});
```

Leaving `Labels` unset adds no consumer labels: the stream labels keep their existing shape, the
sink-owned `level` label only. Label values come exclusively from this configuration; log event
properties are never promoted to labels. Keys must match `^[A-Za-z_][A-Za-z0-9_]*$`, be 1-128
characters long, and avoid the sink-reserved key `level`; values must be 1-1024 characters long
without control characters; at most 8 labels are accepted. Invalid label configuration fails when
the host starts without echoing any submitted key or value. Label cardinality and secrecy are the
caller's responsibility: ServiceMantle does not verify that values contain no secrets, and Loki
indexes every distinct label value set as a separate stream, so high-cardinality values multiply
streams and degrade querying.

The fixed upstream driver owns the bounded in-memory queue and retry schedule. Capacity drops,
permanent delivery failures, drain timeouts, and caller-cancelled drains are exposed only through
content-free counters and stable error codes on `RemoteLogDeliveryDiagnostics` (core
`ServiceMantle.Logging`). The package
does not add disk buffering, unbounded retries, dynamic reload, query APIs, or exactly-once delivery.

#### Setting-driven Loki enablement

`AddServiceMantleGrafanaLokiFromSettings` drives the same sink from an activated setting snapshot's
`loki.uri` / `loki.authorization` pair instead of explicit options. The keys are fixed by the
library; `loki.authorization` is a sensitive setting (stored protected, never with a plaintext
default). The registration contributes the definitions and the strict management-update
combination validation to the global setting catalog:

| Key | Type | Sensitive | Meaning |
| --- | --- | --- | --- |
| `loki.uri` | String | no | The Loki base endpoint; an absolute HTTP(S) URI with no user info, query, or fragment. |
| `loki.authorization` | String | yes | A non-blank Authorization header value, 1–4096 characters without control characters; absent for explicit no authentication. |
| `loki.allow_no_authentication` | Boolean | no | Explicitly selects no authentication; defaults to `false`, and requires deleting `loki.authorization` in the same candidate. |

```csharp
// snapshot: an activated ServiceSettingSnapshot, read by the consumer's own loader.
var lokiState = builder.AddServiceMantleGrafanaLokiFromSettings(
    snapshot,
    options => options.BatchSize = 200);
```

All three settings require restart. The classification owns enablement, the endpoint, and the
authorization resolver name. The callback controls batching, labels, and timeouts. Authenticated
settings register one in-memory `FixedRemoteLogAuthorizationResolver` answering
`servicemantle-loki-settings`; explicit
no authentication registers and resolves no resolver and sends no Authorization header.
An empty endpoint/Authorization pair stays disabled even when the no-authentication flag is set.
Unusable
settings return the existing value-free categories (`endpoint_invalid`, `endpoint_missing`,
`authorization_missing`, `authorization_invalid`); the last category also includes a stored
credential conflicting with no authentication. Errors never echo endpoints or credentials.
Strict management validation rejects unusable complete candidates; a separate definitions-only
startup registry can still load legacy strings for tolerant classification. Boolean parsing and
persisted-type validation always precede classification.

For an internal HTTP endpoint without authentication, submit this one management update batch
using the normal `ServiceSettingUpdateService` and the caller-owned transaction:

```csharp
var changes = new Dictionary<string, string?>
{
    [GrafanaLokiSettingDefinitions.Endpoint] = "http://loki.internal:3100/prefix",
    [GrafanaLokiSettingDefinitions.AllowNoAuthentication] = "true",
    [GrafanaLokiSettingDefinitions.Authorization] = null // delete, never silently ignore
};
// UpdateAsync validates and stages the batch; the caller commits, then restarts.
```

Authentication is independent of transport: HTTPS/HTTP can each use authentication or explicit no
authentication. Missing Authorization never implicitly selects no authentication; to restore
authentication, delete or set the no-authentication flag to `false` and supply valid Authorization
in the same batch. To disable shipping, delete the endpoint and Authorization together; the
no-authentication flag may remain stored.

`loki.allow_insecure_http` was retired when transport stopped being gated: delete any stored row
before upgrading (the loader rejects unknown keys), and use `http://` endpoints directly. HTTP
explicitly accepts plaintext transmission of logs and any Authorization header; the caller owns
network trust and access control. ServiceMantle does not guarantee confidentiality, network
integrity, reachability, durable delivery, or reliable message storage. Saving settings does not
change the current snapshot or running sink; changes take effect after restart.

### Migrating from the separate Grafana Loki package

`ServiceMantle.Serilog.GrafanaLoki` is no longer published. Its implementation ships inside the
logging package, published as `ServiceMantle.Logging` since the package-identifier rename
(`ServiceMantle.Serilog` before that rename):

- Replace the package reference with `ServiceMantle.Logging`. Already published versions of the
  retired package id are untouched; they simply receive no new versions.
- Public type names, `AddServiceMantleGrafanaLoki`, defaults, error codes, and configuration
  validation are unchanged. The adapter's self-owned namespaces are the capability namespaces
  `ServiceMantle.Logging.Pipeline` (console pipeline) and `ServiceMantle.Logging.Remote` (Grafana
  Loki sink), so source files update their `using` directives accordingly; the two provider-neutral
  contracts `IRemoteLogAuthorizationResolver` and `RemoteLogDeliveryDiagnostics` live in the core
  `ServiceMantle.Logging` namespace. See `NAMING_MIGRATION.md` for the full rename mapping.
- Recompile. The types moved to a different assembly, so binaries compiled against the retired
  assembly do not bind to the merged one.
- Installing `ServiceMantle.Logging` now brings `Serilog.Sinks.Grafana.Loki` in transitively.
  Dependency isolation between the console pipeline and the remote driver is intentionally no longer
  offered. What is still guaranteed is that the sink stays disabled until
  `AddServiceMantleGrafanaLoki` enables it, and that the provider-agnostic `ServiceMantle` core
  reaches neither Serilog nor the Loki driver.

## Optional Consul client boundary

`ServiceMantle.Discovery` contains the optional configuration catalog, immutable registration model,
replaceable `IConsulClientFactory` / `IConsulClient`, and single-call HTTP adapter. It references only
the core package plus `Microsoft.Extensions.Hosting.Abstractions`, and uses the platform HTTP stack;
the core acquires no Consul SDK or ASP.NET Core reference.

Register `AddServiceMantleConsul()` before constructing the setting registry. Supply the existing
`ServiceId`, `InstanceId`, setting store and root-key source, then use
`AddServiceMantleSettingSnapshots()` and successfully activate a complete snapshot before creating
a client. There is no `IConfiguration` or Bootstrap fallback. A missing snapshot or a snapshot for
another service fails with a value-free `ConsulConfigurationException`.

| Setting | Enabled configuration contract |
| --- | --- |
| `discovery.enabled` | Boolean, default `false` |
| `discovery.endpoint` | Root HTTP(S) agent URI; no credentials, query, fragment or subpath |
| `discovery.credential` | Optional sensitive string, no default; the provider-defined single credential - for this Consul adapter the ACL token, 1–4096 printable ASCII characters without whitespace |
| `discovery.service-name` | 1–63 ASCII letters/digits/hyphens, starting and ending with a letter/digit |
| `discovery.address` | Advertised DNS name or IP address, at most 253 characters |
| `discovery.port` | Integer from 1 through 65535 |
| `discovery.health-path` | Root-relative path, at most 512 ASCII letters/digits, `/`, `-`, `_`; default `/health/ready`; no leading `//` |
| `discovery.health-scheme` | `http` or `https`, default `http` |

All definitions require restart. The shared loader requires encrypted `sm:v1:` persisted tokens,
using the stable setting key as protection purpose. The catalog validates enabled combinations
before activation; client creation rechecks schema, token sensitivity and values at the consumer
boundary. Disabled snapshots ignore enabled-only values and return `null` without resolving the
client factory or constructing an HTTP client. Registration and provider resolution create no client,
network request, hosted service or background lifecycle task.

Transport is the deployment's choice: `http://` and `https://` agent endpoints are accepted with
no switch, including LAN agents such as `http://consul.internal:8500`. ServiceMantle does not infer
network trust from any DNS name or private address shape and does not verify network isolation;
configuring trusted networks and access control, and using HTTPS whenever the path crosses an
untrusted network, are caller responsibilities. `discovery.allow-insecure-http` was retired when
the transport gate was removed: delete any stored row before upgrading (the loader rejects unknown
keys), and set the `http://` endpoint directly.

```csharp
// After successful snapshot activation. Creating a client does not register the service.
using var session = services.GetRequiredService<ConsulClientProvider>().CreateClient();
if (session is not null)
{
    // The consumer must enforce installation and readiness requirements before this call.
    ConsulClientResult result = await session.RegisterAsync(cancellationToken);
    // DeregisterAsync is also explicit. Dispose releases resources without network calls.
}
```

Each session captures one version and combines `service_id:instance_id` into its registration ID;
malformed UTF-16 instance IDs are rejected before encoding can collapse distinct IDs. Later snapshots
do not mutate existing sessions. The advertised address/port also define the health
URL origin.

`discovery.address` and `discovery.port` are service-level settings, so every instance of a service
advertises the same endpoint. A deployment that wants each instance to advertise its own externally
reachable endpoint supplies it explicitly per process through the two-argument overload:

```csharp
services.AddServiceMantleConsul(
    configureLifecycle: null,
    configureAdvertisement: options =>
    {
        options.Address = "10.0.0.7";
        options.Port = 5001;
    });
```

The address (an IP literal, or a 1-253 character DNS name over ASCII letters, digits, dots, and
hyphens) and the port (1-65535) must be supplied together or not at all, are validated at
registration time with exactly the service-level rules, and are captured into every session for the
process lifetime - there is no auto-detection and no hot reload. While configured, the registration's
`Address`, `Port`, and health URL use the instance-level values; the ID, service name, agent
endpoint, and token never change, and an unconfigured advertisement keeps the service-level
behaviour byte for byte. The service-level combination validation is unchanged: an enabled snapshot
still requires valid service-level address and port values, which then serve as the fallback for
instances without their own advertisement. The instance-level address and port never appear in
diagnostics, exception messages, or `ToString` output. Multi-instance callers are responsible for
supplying values that match each instance's real external listener; reachability across NAT,
multiple NICs, or container port mappings is an operations concern.

### Choosing a dedicated snapshot source

`AddServiceMantleConsul<TSnapshotAccessor>()` reads the captured `discovery.*` snapshot from one
dedicated, consumer-owned accessor type instead of the process-global snapshot source:

```csharp
// The consumer registers its own singleton accessor and activates a complete discovery
// snapshot for the same ServiceId before the host starts.
services.AddSingleton<DiscoverySnapshotAccessor>();
services.AddServiceMantleConsul<DiscoverySnapshotAccessor>();
```

This entry registers the client boundary and lifecycle only: it contributes no Consul definitions
or validators to the global setting catalog and replaces no global accessor, store, loader, query,
or update descriptors, so a consumer that derives its discovery snapshot from an authoritative
product snapshot keeps that authority untouched. The library creates no storage for the accessor,
reads no `IConfiguration`, migrates no keys, and performs no validation of its own - schema, token
sensitivity, service identity, and the enabled value are rechecked at the same consumer boundary.
The typed accessor is resolved and read only inside `CreateClient`'s existing safe capture boundary:
registration, service-provider construction, and host builds never resolve it and never create a
client. A registration that is missing, throws while being resolved, or yields no usable snapshot
fails with the closed `SnapshotUnavailable` category (no inner exception); an invalid snapshot
keeps `InvalidConfiguration`, and raw accessor exceptions never escape.

All entries converge on one lifecycle owner. Repeating the typed entry with the same accessor type
and agreeing timing and advertisement values is idempotent; mixing it with a non-generic entry,
naming a different accessor type, or disagreeing on timing or advertisement is a conflicting
configuration rejected with `InvalidConfiguration` when the lifecycle is first resolved, before any
background work starts - never first-wins or last-wins. Consumers own the accessor's thread
safety, the completeness of the same-service snapshot it publishes, correct sensitivity marking,
and activation before `Host.Start`; their projection must derive from a trusted authority and must
not write plaintext secrets back. There is no hot reload: an updated source is captured only after
a restart.

The default adapter sends one PUT using the
[Consul agent service API](https://developer.hashicorp.com/consul/api-docs/agent/service), with an HTTP
health check (10-second interval, 2-second check timeout, initial `critical` status). Requests time out
after 10 seconds, do not follow redirects, use normal TLS verification and send the optional ACL
credential only in `X-Consul-Token`. No response body is read. The session maps HTTP rejection,
transport failure and internal cancellation to finite results; caller cancellation throws a fresh
value-free exception with the caller token. Cancellation does not roll back an already accepted
remote operation. `Dispose` must run after in-flight calls complete.

Register a replacement `IConsulClientFactory` before `AddServiceMantleConsul`, or replace its service
descriptor afterwards. Factories explicitly access the credential through
`ConsulClientConfiguration.GetToken()`; public configuration/session JSON and `ToString`, registration
models, setting query projections, session errors, and default request URL/body omit the token.
Raw `IConsulClient` implementations are transport extension points: use `ConsulClientSession` for
sanitized calls. Trusted replacements must not log credentials or start their own lifecycle work.
These guarantees do not cover deliberate credential access, external HTTP diagnostic listeners,
custom serialization that invokes methods, debuggers or process memory. Do not place secrets in
non-sensitive service names, addresses or identities. Enterprise namespaces/partitions, mTLS,
certificate overrides, automatic reload and Consul KV are outside this boundary.

### Migrating from `consul.*` setting keys

The Consul adapter now registers the eight persisted setting keys below under the neutral
`discovery.*` prefix. Constant member names, types, and the namespace are unchanged
(`ConsulSettingDefinitions.Enabled` and friends); only the key values moved. The diagnostic codes,
including `consul.invalid_configuration`, the `X-Consul-Token` header, and the HTTP wire model are
unchanged. This is an external contract change delivered in a new package version; historical
packages are not overwritten.

| Retired key | New key |
| --- | --- |
| `consul.enabled` | `discovery.enabled` |
| `consul.endpoint` | `discovery.endpoint` |
| `consul.token` | `discovery.credential` |
| `consul.service-name` | `discovery.service-name` |
| `consul.address` | `discovery.address` |
| `consul.port` | `discovery.port` |
| `consul.health-path` | `discovery.health-path` |
| `consul.health-scheme` | `discovery.health-scheme` |

`discovery.credential` carries the provider-defined single credential string. This Consul adapter
still uses it as the ACL token and keeps the 1–4096 printable-ASCII validation; multi-field
authentication of other providers is out of scope. Because the persisted envelope is bound to the
setting key as its protection purpose, a stored `consul.token` envelope must be decrypted under the
retired purpose and re-encrypted under `discovery.credential`; the ciphertext row cannot just be
renamed.

The new version rejects complete snapshots that contain any retired key with
`configuration.snapshot_unknown_key`; the first load then does not activate, and disabled-looking
mixes never succeed silently. There are no aliases, no read compatibility, and no automatic
migration. Upgrade with all instances stopped:

1. Back up the complete setting rows and their version using your own tooling, then stop every
   instance that reads or writes that setting store. Never run old and new versions against the
   same store at the same time.
2. Inside your own unit of work, check for old/new key conflicts and map the rows one by one; keep
   every other product key. Abort without overwriting data when a target key already exists, when a
   row version or type is unknown, or when decryption fails.
3. Re-protect the credential: decrypt with purpose `consul.token`, re-encrypt with purpose
   `discovery.credential`, using the existing `SensitiveValueProtector`, the same service id, and
   the correct external root key. Never emit the plaintext, root key, or ciphertext into logs.
4. Commit the complete mapping once under one consistent new setting version, following your own
   audit and transaction constraints. The library never saves or commits your `DbContext`.
5. Before starting the new version, confirm that no retired key remains anywhere in the store; a
   successful full snapshot refresh must precede the first client creation.

The new management API is not a migration path for old rows: an unknown retired key makes the full
load or update fail, so posting settings through the new version cannot clear old keys "while
running". Rollback requires stopping every instance first and restoring both the backed-up setting
rows plus version and the previous binaries; rolling back binaries alone cannot read envelopes
encrypted under the new purpose. Unknown commit outcomes are your responsibility to reconcile; the
library provides no automatic compensation.

The following in-memory conversion example is the tested source of truth
(`tests/ServiceMantle.Discovery.Tests/ConsulDiscoverySettingMigrationTests.cs`); database reads and the
final commit stay with the consumer. It returns rows only on success - failures and caller
cancellation never produce a partial committable result. Rows are resolved with the store's key
normalization (trimmed, lowercased invariantly), so case or whitespace variants of a retired key
still map to their neutral key, still re-protect the credential, and still conflict with an existing
neutral target key. Rows carrying `discovery.allow-insecure-http` - the transport switch retired
when the scheme gate was removed - are dropped instead of mapped. Rows that resolve to one of the
eight catalog keys are type-checked against the
registry: an undefined or mismatched value type aborts with `migration.type_mismatch`. Cancellation
is observed even for an empty row set.

```csharp
internal static class ConsulDiscoverySettingMigration
{
    internal const string LegacyCredentialKey = "consul.token";

    /// <summary>
    /// Keys the catalog no longer defines: discovery.allow-insecure-http retired when the
    /// transport scheme stopped being gated. A snapshot that still carries one fails the loader's
    /// unknown-key check, so conversion drops the row instead of mapping it.
    /// </summary>
    internal static readonly IReadOnlySet<string> RetiredKeys =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "discovery.allow-insecure-http" };

    internal static readonly IReadOnlyDictionary<string, string> LegacyKeyMap =
        new Dictionary<string, string>
        {
            ["consul.enabled"] = ConsulSettingDefinitions.Enabled,
            ["consul.endpoint"] = ConsulSettingDefinitions.Endpoint,
            ["consul.token"] = ConsulSettingDefinitions.Token,
            ["consul.service-name"] = ConsulSettingDefinitions.ServiceName,
            ["consul.address"] = ConsulSettingDefinitions.Address,
            ["consul.port"] = ConsulSettingDefinitions.Port,
            ["consul.health-path"] = ConsulSettingDefinitions.HealthPath,
            ["consul.health-scheme"] = ConsulSettingDefinitions.HealthScheme
        };

    internal static bool TryConvert(
        ServiceId serviceId,
        string rootKey,
        ServiceSettingDefinitionRegistry registry,
        long targetVersion,
        IReadOnlyList<PersistedServiceSettingValue> persistedRows,
        out IReadOnlyList<PersistedServiceSettingValue>? migratedRows,
        out string? errorCode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serviceId);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(persistedRows);
        if (targetVersion < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(targetVersion));
        }

        migratedRows = null;
        errorCode = null;

        // The rows must come from one complete store version read inside the consumer's own unit of
        // work. The consumer commits the full mapping once under one consistent new version.
        long? version = null;
        var migrated = new List<PersistedServiceSettingValue>(persistedRows.Count);
        var targetKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // An empty row set is a valid default-disabled store, so cancellation is observed even when
        // no row is ever visited.
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var row in persistedRows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (row.Version < 0 || (version is not null && row.Version != version))
            {
                errorCode = "migration.mixed_version";
                return false;
            }

            version = row.Version;

            // Retired keys are dropped, not mapped: the new catalog must accept every surviving row.
            var normalizedKey = NormalizeKey(row.Key);
            if (RetiredKeys.Contains(normalizedKey))
            {
                continue;
            }

            // The store and the loader resolve keys by trimming and lowercasing them; retired-key
            // variants must map, re-protect, and collide with their neutral target key the same way.
            var targetKey = LegacyKeyMap.TryGetValue(normalizedKey, out var mapped) ? mapped : row.Key;
            if (!targetKeys.Add(NormalizeKey(targetKey)))
            {
                errorCode = "migration.target_key_conflict";
                return false;
            }

            if (registry.TryGetDefinition(targetKey, out var definition))
            {
                // Mirror the loader's materialization rules: a row whose declared type is undefined
                // or differs from the catalog aborts here instead of reaching the consumer as a
                // committed row the new version cannot load.
                if (!Enum.IsDefined(row.ValueType) || row.ValueType != definition!.ValueType)
                {
                    errorCode = normalizedKey == LegacyCredentialKey
                        ? "migration.credential_type_invalid"
                        : "migration.type_mismatch";
                    return false;
                }
            }

            if (normalizedKey != LegacyCredentialKey)
            {
                migrated.Add(new PersistedServiceSettingValue(targetKey, targetVersion, row.ValueType, row.Value));
                continue;
            }

            if (row.ValueType != ServiceSettingValueType.String)
            {
                errorCode = "migration.credential_type_invalid";
                return false;
            }

            try
            {
                // The envelope is bound to the setting key as its protection purpose, so it must be
                // decrypted under the retired purpose and re-encrypted under the neutral key. The
                // plaintext stays local to this loop; only safe failure codes are ever returned.
                var plaintext = new SensitiveValueProtector(serviceId, LegacyCredentialKey)
                    .Unprotect(row.Value, rootKey, cancellationToken);
                var envelope = new SensitiveValueProtector(serviceId, targetKey)
                    .Protect(plaintext, rootKey, cancellationToken);
                migrated.Add(new PersistedServiceSettingValue(targetKey, targetVersion, row.ValueType, envelope));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (SensitiveValueProtectionException)
            {
                errorCode = "migration.credential_decryption_failed";
                return false;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        migratedRows = migrated.AsReadOnly();
        return true;
    }

    private static string NormalizeKey(string key) => key.Trim().ToLowerInvariant();
}
```

The example performs the in-memory conversion and input checks only. It does not prove anything
about the atomicity, durability, or failure recovery of your database commit, and it covers only
the upgrade ordering described above. You remain responsible for the shutdown, backup, root key,
transaction, version, audit trail, and rollback.

### Readiness-driven registration lifecycle

`AddServiceMantleConsul()` also registers one hosted controller that drives registration from the
shared `IServiceReadinessDecisionSource`. `ServiceMantle.Discovery` never references ASP.NET Core,
requests `/health/ready`, accepts a separate Boolean, or repeats the readiness algorithm: the
consuming service registers one decision source for the health endpoints and for this lifecycle.

Registration itself still creates no client, timer, sampler, background loop, or network request.
`StartAsync` calls `ConsulClientProvider.CreateClient()` exactly once. A disabled configuration ends
in a terminal `Disabled` state with no client and no background work at all; a snapshot or factory
failure fails host startup with the existing value-free exception and is never retried; a session
created before caller cancellation is observed is disposed rather than leaked. The session,
registration ID, and captured snapshot version are then fixed for the life of the process, so every
`discovery.*` change requires a consumer-owned restart.

One owner loop holds all mutable state and the session, so at most one register or deregister is
active for this instance. A separate non-overlapping sampler resolves the scoped decision source in
a fresh scope per sample and publishes the latest desire; a source failure, a null or invalid
decision, an internal cancellation, and an internal timeout are all fail-closed not-Ready. Ready
registers once and a repeated Ready adds nothing; losing readiness deregisters the same ID. A desire
flip during an operation cancels that attempt and waits for it to settle before starting the
opposite one, so a late completion can never overlap or overwrite a newer intent.

Only a completed register `Success` makes the remote presence `Present`, and only a completed
deregister `Success` makes it `Absent`. `Rejected`, `Unavailable`, an undefined result, an exception,
an internal cancellation, and a timeout are all `Unknown` - in particular a register timeout never
means "not registered". Transport failures retry on a jitter-free, overflow-safe
`min(maximum, initial * 2^failures)` delay that resets on success or on a change of desire.

```csharp
services.AddServiceMantleConsul(options =>
{
    options.ReadinessPollInterval = TimeSpan.FromSeconds(1);   // 100 ms - 30 s
    options.ReadinessCallBudget = TimeSpan.FromSeconds(10);    // 100 ms - 60 s
    options.OperationBudget = TimeSpan.FromSeconds(10);          // 100 ms - 30 s
    options.InitialRetryDelay = TimeSpan.FromMilliseconds(250);// 50 ms - 5 s
    options.MaximumRetryDelay = TimeSpan.FromSeconds(5);       // initial - 30 s
    options.ShutdownBudget = TimeSpan.FromSeconds(15);         // 1 s - 60 s
});
```

The options type is the core package's provider-neutral
`ServiceMantle.Discovery.ServiceRegistrationLifecycleOptions`; the POCO itself only carries data.
Every value is validated when the capability is registered - before any descriptor that could reach
a timer is written - so an out-of-range value fails the registration call itself, before any
sampler, timer, or remote call can exist. Repeated registrations that disagree on the timing fail
when the lifecycle is first resolved, before any of its background work starts; building a service
provider or host alone does not necessarily resolve the lifecycle.
Stop cancels the sampler and every delay first, forbids any new register, and deregisters within the
cooperative shutdown budget. That budget starts when stop begins, before the owner is woken, so
whatever an in-flight operation spends settling is deducted from what the cleanup deregistration has
left, and a cleanup retry delay is cut short by the remaining budget rather than by a fresh one. It
does not shorten the operation that is already in flight: that call keeps `OperationBudget` as
its own cancellation deadline, and one that already ran for part of that budget settles within
whatever is left of it. For cooperative dependencies the bound on a stop is therefore
`max(OperationBudget, ShutdownBudget)`, not `ShutdownBudget` alone - the legal combination
`OperationBudget = 30 s` with `ShutdownBudget = 1 s` can take about 30 seconds - and it is a
cooperative model rather than exact scheduling time or a wall-clock bound over arbitrary cleanup
code. An in-flight register is cancelled, because stop may never start one; an in-flight deregister
is awaited instead, because it is already doing what stop wants and cancelling it would discard a
`Success` and force the same call to be repeated. If the budget expires or the
`StopAsync` caller cancels, the lifecycle stops creating operations and completes **without**
claiming remote absence. The session is disposed once, after any cooperative in-flight operation
settles; a disposal failure is a safe classification and is neither retried nor treated as a
deregistration. Disposing the lifecycle applies the same boundary even when it replaces stop rather
than following it - a host disposed after a failed start never calls `StopAsync` - so it forbids a
new register, waits for both loops and any cooperative in-flight operation to settle, and only then
releases the session. Disposal alone never deregisters.

Because attempts continue while the corresponding desire stands, the number of attempts over an
arbitrarily long process lifetime is deliberately uncapped. What is bounded is one call, one delay,
concurrency, and cooperative shutdown. ServiceMantle promises no eventual successful registration, no
maximum recovery time, no propagation to every catalog or DNS reader, no proof that traffic drained
after a deregistration, and no hard wall-clock bound for a synchronous factory or `Dispose`, or for a
replacement client that ignores its token. The full state, completion, and stop matrices are in
[docs/contracts/consul-registration-lifecycle.md](docs/contracts/consul-registration-lifecycle.md).

Tests activate real typed snapshots, script HTTP requests, exercise a loopback HTTP redirect, and
drive the whole lifecycle on a fake clock with scripted decisions, a scripted session, and operation
barriers; they do not certify a real Consul cluster.

## Frontend note

Frontend work is intentionally out of scope and will be implemented in a separate `ServiceMantle.Console` project.

## Repository layout

- `src/ServiceMantle/ServiceMantle.csproj`
- `src/ServiceMantle.Web/ServiceMantle.Web.csproj`
- `src/ServiceMantle.Discovery/ServiceMantle.Discovery.csproj`
- `src/ServiceMantle.Database.Sqlite/ServiceMantle.Database.Sqlite.csproj`
- `src/ServiceMantle.Database.SqlServer/ServiceMantle.Database.SqlServer.csproj`
- `src/ServiceMantle.Logging/ServiceMantle.Logging.csproj`
- `tests/ServiceMantle.Web.Tests/ServiceMantle.Web.Tests.csproj`
- `tests/ServiceMantle.Discovery.Tests/ServiceMantle.Discovery.Tests.csproj`
- `tests/ServiceMantle.Database.Sqlite.Tests/ServiceMantle.Database.Sqlite.Tests.csproj`
- `tests/ServiceMantle.Database.SqlServer.Tests/ServiceMantle.Database.SqlServer.Tests.csproj`
- `tests/ServiceMantle.Logging.Tests/ServiceMantle.Logging.Tests.csproj`
- `tests/ServiceMantle.Logging.Remote.Tests/ServiceMantle.Logging.Remote.Tests.csproj`
- `tests/ServiceMantle.Tests/ServiceMantle.Tests.csproj`
- `src/ServiceMantle/ServiceId.cs`
- `src/ServiceMantle/InstanceId.cs`
- `src/ServiceMantle/Installation/`
- `src/ServiceMantle.Persistence.Relational/ServiceMantle.Persistence.Relational.csproj`
- `tests/ServiceMantle.Tests/ServiceIdTests.cs`
- `tests/ServiceMantle.Tests/InstanceIdTests.cs`
- `tests/ServiceMantle.Tests/Installation/`
- `tests/ServiceMantle.Persistence.Relational.Tests/ServiceMantle.Persistence.Relational.Tests.csproj`
- `ServiceMantle.slnx`
- `global.json`
- `Directory.Build.props`
- `Directory.Packages.props`

## Local build commands

Standard build and test:

```bash
dotnet restore ServiceMantle.slnx
dotnet build ServiceMantle.slnx -c Release
dotnet test --solution ServiceMantle.slnx -c Release
dotnet pack src/ServiceMantle/ServiceMantle.csproj -c Release --no-build
dotnet pack src/ServiceMantle.Web/ServiceMantle.Web.csproj -c Release --no-build
dotnet pack src/ServiceMantle.Logging/ServiceMantle.Logging.csproj -c Release --no-build
dotnet pack src/ServiceMantle.Database.PostgreSql/ServiceMantle.Database.PostgreSql.csproj -c Release --no-build
dotnet pack src/ServiceMantle.Database.Sqlite/ServiceMantle.Database.Sqlite.csproj -c Release --no-build
dotnet pack src/ServiceMantle.Database.SqlServer/ServiceMantle.Database.SqlServer.csproj -c Release --no-build
dotnet pack src/ServiceMantle.Persistence.Relational/ServiceMantle.Persistence.Relational.csproj -c Release --no-build
```

With PostgreSQL Testcontainers (requires Docker):

```bash
RUN_SERVICEMANTLE_POSTGRES_TESTS=true dotnet test --solution ServiceMantle.slnx -c Release
```

To run only PostgreSQL container tests:

```bash
RUN_SERVICEMANTLE_POSTGRES_TESTS=true dotnet test --project tests/ServiceMantle.Database.PostgreSql.Tests -c Release
```

To override PostgreSQL image:

```bash
SERVICEMANTLE_POSTGRES_IMAGE=postgres:16 RUN_SERVICEMANTLE_POSTGRES_TESTS=true dotnet test --solution ServiceMantle.slnx -c Release
```

With SQL Server Testcontainers (requires Docker on a supported Linux/AMD64 host):

```bash
RUN_SERVICEMANTLE_SQLSERVER_TESTS=true dotnet test --project tests/ServiceMantle.Database.SqlServer.Tests -c Release
RUN_SERVICEMANTLE_SQLSERVER_TESTS=true dotnet test --project tests/ServiceMantle.Persistence.Relational.Tests -c Release
```

To override the SQL Server image:

```bash
SERVICEMANTLE_SQLSERVER_IMAGE=mcr.microsoft.com/mssql/server:2022-CU14-ubuntu-22.04 RUN_SERVICEMANTLE_SQLSERVER_TESTS=true dotnet test --project tests/ServiceMantle.Database.SqlServer.Tests -c Release
```

Register MySql deployment support with `services.AddServiceMantleMySqlDeploymentCapability()`.
The registration is idempotent and independent of bootstrap, preparation and migration locks.
Single-instance identity accepts a single TCP server with an explicit database, then opens one
owned unpooled, non-enlisted connection and reads `@@lower_case_table_names`, `DATABASE()` and
`LOWER(DATABASE())`. Case rule 0 preserves the server's name; rules 1/2 use its lower-case name.
Invalid or unsupported inputs return an empty identity without I/O. Connection, authentication,
query and release failures expose a fixed exception without driver inner diagnostics; caller
cancellation preserves its token. Credential-free identities include a distinct MySql domain.
Multi-instance still needs a separately registered real lock and does not probe identity.

Register MariaDb deployment support with `services.AddServiceMantleMariaDbDeploymentCapability()`.
The registration is idempotent and independent of bootstrap, preparation and migration locks.
Single-instance identity accepts a single TCP server with an explicit database, then opens one
owned unpooled, non-enlisted connection and reads `@@lower_case_table_names`, `DATABASE()` and
`LOWER(DATABASE())`. Case rule 0 preserves the server's name; rules 1/2 use its lower-case name.
Invalid or unsupported inputs return an empty identity without I/O. Connection, authentication,
query and release failures expose a fixed exception without driver inner diagnostics; caller
cancellation preserves its token. Credential-free identities include a distinct MariaDb domain.
Multi-instance still needs a separately registered real lock and does not probe identity.

Register PostgreSQL deployment support explicitly with
`services.AddServiceMantlePostgreSqlDeploymentCapability()`. This registration is idempotent
and does not register bootstrap, target preparation, or migration locking. Its single-instance
identity is a credential-free digest of a single normalized TCP host, port, and explicit database
name. Multi-host, socket, missing host/database, and invalid inputs return an unsupported identity.
Database names retain ordinal case; DNS/server aliases are the caller's responsibility.
Multi-instance orchestration still requires a separately registered real lock provider.

Schema evidence also supports optional catalog object names, total index key counts (including
unparsed expression keys), and separate included columns. Existing constructors and the default
`SchemaEvidenceComparer.Compare` preserve their original dimensions. Pass
`new SchemaEvidenceComparisonOptions(compareObjectNames: true, compareIndexKeyDetails: true)`
to compare the additional evidence explicitly; expression text, order and predicates remain
outside the contract. Provider readers and EF derivation retain their current evidence output.
