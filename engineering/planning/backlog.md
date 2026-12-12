# be sdk — Backlog

*Last updated: 2026-12-12*

Every unbuilt item, grouped; top of each group = next. Shipped capabilities live in
[`package-registry.md`](../architecture/package-registry.md) and git; deep-dives in [`research/`](../research/research.md).
The SDK versions as NuGet `10.y.z-beta`, so a feature reads `shipped` once the published family (`10.0.60-beta`) carries it.

## Features

| Feature | State | Spec |
|---|---|---|
| One-call API defaults (`AddApiDefaults`) | shipped | — |
| Test hosts, container fixtures, fakes and harnesses | shipped | [Testing.spec.md](../codebase/wod-sdk-beta-be/src/Testing/Testing.spec.md) |
| Errors, results and exception mapping | shipped | — |
| Validation with advisories and translated messages | shipped | — |
| Format rules: name slug, GitHub repository, image, hosts, IPv4, SSH keys, https address | implemented | [formats.md](../codebase/wod-sdk-beta-be/src/Foundation/Validation/Formats/formats.md) |
| Serialization presets and stored JSON profiles | shipped | — |
| YAML reader with line-numbered refusals | implemented | [yaml.md](../codebase/wod-sdk-beta-be/src/Foundation/Serialization/Yaml/yaml.md) |
| Time, identifier, naming and configuration primitives | shipped | — |
| Envelope encryption | shipped | [Security.spec.md](../codebase/wod-sdk-beta-be/src/Foundation/Security/Security.spec.md) |
| Re-read master key brokers (file, environment), canary proof, key and value fingerprint hashers | implemented | [Security.spec.md](../codebase/wod-sdk-beta-be/src/Foundation/Security/Security.spec.md) |
| Hash-chained audit trail | shipped | [HashChain.spec.md](../codebase/wod-sdk-beta-be/src/Foundation/Audit/HashChain.spec.md) |
| Logging, tracing, metrics and health checks | shipped | — |
| Proxy-aware hosting and request limits | shipped | — |
| OpenAPI and ProblemDetails responses | shipped | — |
| Secure headers, CORS and SPA antiforgery | shipped | — |
| Rate limits, usage quotas and captcha | shipped | — |
| Idempotency keys, conditional requests and paging | shipped | — |
| Request context: language and device | shipped | [RequestContext.spec.md](../codebase/wod-sdk-beta-be/src/Web/RequestContext/RequestContext.spec.md) |
| Mediator with CQRS markers and behaviors | shipped | [Mediator.spec.md](../codebase/wod-sdk-beta-be/src/Mediator/Mediator.spec.md) |
| Transactional mediator requests | shipped | [data-units.spec.md](../codebase/wod-sdk-beta-be/src/Mediator/DataUnits/data-units.spec.md) |
| Feature flags and gates | shipped | — |
| JWT, cookie and OIDC authentication | moved to Identity | [wod-sdk-beta.identity](https://github.com/wod-sdk-beta/wod-sdk-beta.identity) |
| OAuth sign-in with claim normalization | moved to Identity | [wod-sdk-beta.identity](https://github.com/wod-sdk-beta/wod-sdk-beta.identity) |
| Authorization policies and allowlists | moved to Identity | [wod-sdk-beta.identity](https://github.com/wod-sdk-beta/wod-sdk-beta.identity) |
| User accounts: passwords, email, lockout, roles, 2FA, phone, passkeys | moved to Identity | [wod-sdk-beta.identity](https://github.com/wod-sdk-beta/wod-sdk-beta.identity) |
| Account HTTP API and passwordless email sign-in | moved to Identity | [wod-sdk-beta.identity](https://github.com/wod-sdk-beta/wod-sdk-beta.identity) |
| OTP delivery over Telegram, SMS, WhatsApp and email | moved to Identity | [wod-sdk-beta.identity](https://github.com/wod-sdk-beta/wod-sdk-beta.identity) |
| API keys | moved to Identity | [wod-sdk-beta.identity](https://github.com/wod-sdk-beta/wod-sdk-beta.identity) |
| Guest sessions | moved to Identity | [wod-sdk-beta.identity](https://github.com/wod-sdk-beta/wod-sdk-beta.identity) |
| EF Core and Dapper persistence | shipped | — |
| SQL migrator and `wod-migrate` CLI | shipped | — |
| Migrate verb engine: kinds, compatible boot, bounded locks, events, dependencies, extensions, seed files | implemented | [bespoke.md](../codebase/wod-sdk-beta-be/src/Data/Migrations/Bespoke/bespoke.md) § Verb engine; migrations spec lane A, engine half |
| `app migrate <verb>` tree, host helper, `sets --json`; `wod-migrate` on the same tree; EF and DbUp sets | implemented | [commands.md](../codebase/wod-sdk-beta-be/src/Data/Migrations/Commands/commands.md); migrations spec lane A, tree half |
| Migrations-tier lint, harness idempotency mode, image E2E verb harness | implemented | [Testing.Data Migrations.md](../codebase/wod-sdk-beta-be/src/Testing.Data/Migrations/Migrations.md); migrations spec lane B |
| Data sessions and nested units | shipped | [sessions.spec.md](../codebase/wod-sdk-beta-be/src/Data/Sessions/sessions.spec.md) |
| Entity specs, concurrency tokens and transaction locks | shipped | — |
| Caching with commit-aware invalidation | shipped | — |
| Coalescing memo whose forced refresh joins a read in flight | implemented | [memo.md](../codebase/wod-sdk-beta-be/src/Caching/Memo/memo.md) |
| Resilient, destination-safe outbound HTTP | shipped | [safety.spec.md](../codebase/wod-sdk-beta-be/src/Http/Safety/safety.spec.md) |
| Event bus with outbox, inbox, sagas and dead-letter admin | shipped | [Messaging.spec.md](../codebase/wod-sdk-beta-be/src/Messaging/Messaging.spec.md) |
| Webhooks: outbound, inbound and durable subscriptions | shipped | [Webhooks.spec.md](../codebase/wod-sdk-beta-be/src/Messaging/Webhooks/Webhooks.spec.md) |
| Background jobs and batch pipelines | shipped | — |
| Email templates, SMS, WhatsApp and push | shipped | — |
| Blob storage with signed URLs | shipped | — |
| Image and PDF tools | shipped | — |
| Word, Markdown, CSV and XLSX documents | shipped | — |
| Captions and YouTube link parsing | shipped | — |
| QR and barcode rendering | shipped | [Rendering.spec.md](../codebase/wod-sdk-beta-be/src/Codes/Rendering/Rendering.spec.md) |
| Scanner payload encoders | shipped | [Payloads.spec.md](../codebase/wod-sdk-beta-be/src/Codes/Payloads/Payloads.spec.md) |
| Geo primitives and IP location | shipped | — |
| Realtime over SignalR, SSE and WebSockets | shipped | — |
| Request localization and formatters | shipped | — |
| GitHub and container-registry clients | shipped | — |
| Commit-keyed GitHub repository reader and a multi-repository GitHub fake | implemented | [github.md](../codebase/wod-sdk-beta-be/src/Integrations/GitHub/github.md) |
| Per-row multi-tenancy | shipped | — |
| AI chat and embeddings over Ollama | shipped | — |
| Stateless HTTP MCP hosting with endpoint and tool authorization, origin and size guard, agent-readable tool errors | implemented | [Mcp.spec.md](../codebase/wod-sdk-beta-be/src/Ai/Mcp/Mcp.spec.md) |
| Periodic scoped jobs, configured intervals and wakeable schedules | implemented | [core.md](../codebase/wod-sdk-beta-be/src/Jobs/Core/core.md) |
| Bounded child processes | implemented | [processes.md](../codebase/wod-sdk-beta-be/src/Integrations/Processes/processes.md) |
| Atomic file writes and race-safe upserts | implemented | [uniqueness.md](../codebase/wod-sdk-beta-be/src/Data/EntityFrameworkCore/Uniqueness/uniqueness.md) |
| Payments | planned | — |
| Search | planned | — |
| Workflow | planned | — |

---

## Specced next

ChatGPT builds these in the pull order of wod-ws `system/sessions/events-integration/tasks/tasks.md`; each row's spec is its id in the named file there. Delete a row when it ships, with any older row it covers.

| Item | Type | Notes |
|---|---|---|
| A08 Core be sdk drops its LLM folders | engineering | spec in `tasks-platform.md` · owner: ev-ai lane |

## Vectors

SDK vectors without a group of their own below; each row is the vector's next completion pass.

| Item | Type | Notes |
|---|---|---|
| AI providers, SSE streaming and pgvector | feature | TranscriptForge pulls it forward; the coupled `Microsoft.Extensions.AI` 10.8.3 / OllamaSharp 5.5.0 adapter update is implemented |
| MCP capability completion | feature | Dedicated pass after Wheelhouse adopts the essential stateless HTTP host; inventory client adapters, resources, prompts, transports and lifecycle coverage before extending the slice |
| Payments, Stripe first | feature | ForeverPin billing and TranscriptForge wait on it — [D04](../research/foreverpin-adoption/foreverpin-adoption.md) |
| Tenancy strategies: Finbuckle | feature | Per-row isolation ships; per-database and per-schema are ruled out (migrations M55) |
| Feature-flag providers: LaunchDarkly, ConfigCat, Unleash, GrowthBook | feature | Flags, gates and the OpenFeature seam ship |
| FusionCache adapter | feature | Hybrid, memory and Redis caches ship with commit-aware invalidation |
| Code output: barcode and per-eye styling, logos, PDF and print | feature | ForeverPin deferral [D09](../research/foreverpin-adoption/foreverpin-adoption.md) |
| Geo: NetTopologySuite, geocoding, H3 and paid IP databases | feature | Free DB-IP Lite ships; paid databases wait on licensing — [E3](../research/foreverpin-extractions/foreverpin-extractions.md) |
| Realtime scale-out: SignalR Redis backplane and Azure SignalR | feature | SignalR, SSE and WebSockets ship |
| Search, PostgreSQL full-text first | feature | [targets](../architecture/analysis/philosophy/targets.md) §3.15 |
| Workflow, Stateless first | feature | [targets](../architecture/analysis/philosophy/targets.md) §3.10 |
| Google Cloud Storage adapter | feature | Local, S3 and Azure storage ship |
| Usage-quota counters in SQL | feature | In-memory and Redis counters ship; a SQL store serves hosts without Redis |
| Periodic jobs: last-success health | feature | Interval jobs, per-pass option reload, the `RunWhen` gate, failure backoff and the single-runner lease ship (B2c) — [W1](../research/wheelhouse-extractions/wheelhouse-extractions.md#w1--periodic-scoped-jobs) |
| Child processes: output streaming, Windows job objects | feature | Bounded runs ship — [W2](../research/wheelhouse-extractions/wheelhouse-extractions.md#w2--bounded-child-processes); TranscriptForge download progress pulls streaming |
| Atomic files and upserts: folder fsync, stale-partial sweep, native `ON CONFLICT` upserts | feature | [W4](../research/wheelhouse-extractions/wheelhouse-extractions.md#w4--atomic-file-writes-and-race-safe-upserts) |

---

## Data

| Item | Type | Notes |
|---|---|---|
| Full-row reads and guarded writes in data sessions | feature | `FullRow<T>`, `LoadForUpdate`, write guards A/B, EF converter reflection — phase 3 of the [architecture](../research/data-pipeline/data-session-architecture.md); [test plan](../research/data-pipeline/data-session-test-plan.md) |
| Soft-delete, tenant and xmin fragments for hand-written Dapper SQL | feature | `SqlRead.Filters<T>()` and `Columns<T>()` over an EF-projected read profile; generated reads already filter |
| Manual flush and EF savepoint hooks in data sessions | feature | Nested rollback detaches only touched entities (B2c) |
| Cache eviction from data-session commit hooks | feature | Verify HybridCache cross-node tag invalidation first — [research 02](../research/data-pipeline/research/02-transactional-cache-coherence.md) |
| Paging for Dapper reads and whitelisted `?sort=` binding | feature | EF offset and keyset paging ship; Dapper reads and query-string sorting do not |
| NHibernate mapper for entity specs | feature | EF Core and Dapper mappers ship — [entity specs](../research/data-pipeline/entity-specs.md) |
| Partial updates and a second `DbContext` per session | feature | Deferred by the owner's fixed constraints |
| Mine Marten for the session and hook design | engineering | [Verdict](../research/data-pipeline/data-pipeline-verdict.md): Marten and Wolverine cover most of it, on a document store |
| Benchmark attach, savepoints and HybridCache reads | engineering | The attach win is unmeasured; no BenchmarkDotNet yet |

---

## Migrations

Migrations spec (`wod-ws/ideas/migrations-analysis-2026-10/migrations-spec.md` § 3.1); lanes A (engine and tree) and B are implemented.

| Item | Type | Notes |
|---|---|---|
| Background migrations: journal, `Jobs/` worker, `@requires` check, `bg` verbs | feature | Lane C; until it ships, a file with `-- @requires` always refuses |
| Schema fingerprint per set, recorded by writing verbs and compared by `check` | feature | Lane D (M58) |
| Drop the legacy advisory key (`TakeLegacyAdvisoryLock`) | engineering | Once no applicant below the reserved key class remains |
| uuid v7 function for rows SQL inserts | feature | Open: a package set or each set (spec § 6 item 12) |
| Lint column names: `is_` / `has_` / `can_` booleans, no `modified` / `changed` / `altered` / `mutated`, `varchar(n)` on non-body strings | feature | postgres.md § Naming (2026-12-03); SCFD drifted to `turned_on`, `ai_allowed` and unbounded `text` |

---

## Messaging

| Item | Type | Notes |
|---|---|---|
| AWS SQS and SNS transport | feature | Redrive DLQ, FIFO groups, visibility-timeout settlement — [maturity](../research/messaging/events-maturity-backlog.md) §3.1 |
| RabbitMQ unroutable-publish detection | feature | Opt-in `mandatory` returns, or an alternate exchange; weigh the exchange first |
| Persistent saga repositories: EF Core and Redis | feature | Only the in-memory repository ships — [maturity](../research/messaging/events-maturity-backlog.md) §3.7 |
| Pause Kafka partitions natively | fix | Parking the consume thread risks a `max.poll.interval.ms` eviction |
| Upgrade RabbitMQ.Client past 7.0.0 | fix | 7.0.0 skews publish sequence numbers on concurrent failure |
| Test and document saga destination bindings | engineering | Pin the anti-steal alias rule, document `SendsTo`, fix stale send-transport header comments |
| Run the Kafka dead-letter test on Linux CI | engineering | Skipped for a macOS librdkafka crash; the header-forgery check needs a raw consumer |
| Test the Service Bus adapter on its emulator | engineering | Its adapter-owned header round trip is unproven |
| Per-consumer inbox scoping | feature | Composite consumer and message key for shared inbox databases — [maturity](../research/messaging/events-maturity-backlog.md) §3.6 |
| Opt-in serializer seam for webhooks | feature | Webhooks stay off the seam today: presets would change every signed byte |
| Webhook management API | feature | Subscription CRUD, secret rotation, delivery history; the owner decides who owns a subscription — [webhooks](../research/messaging/webhooks.md) |
| More transports: Event Hubs, Pub/Sub, MQTT, Pulsar, SQL-table queue | feature | CAP, MassTransit and Wolverine only as adapters under the port — [maturity](../research/messaging/events-maturity-backlog.md) §3.1 |
| Protobuf and Avro serializers, versioning and a schema registry | feature | MessagePack and CloudEvents ship — [maturity](../research/messaging/events-maturity-backlog.md) §3.2 |
| Payload compression and envelope encryption | feature | Rides `EventEnvelopeModel.RawBody` — [maturity](../research/messaging/events-maturity-backlog.md) §3.2 |
| Aggregator, scatter-gather, splitter and resequencer | feature | Request client and claim-check ship — [maturity](../research/messaging/events-maturity-backlog.md) §3.8 |
| Durable routing slips | feature | The routing-slip runner dies with its process — [architecture](../research/messaging/messaging-architecture-investigation.md) |
| Batch consumers and parallel fan-out | feature | [maturity](../research/messaging/events-maturity-backlog.md) §3.9 |
| Per-transport health checks and consumer-lag metrics | feature | [maturity](../research/messaging/events-maturity-backlog.md) §3.10–3.11 |
| Adapter options validation, failover and TLS/SASL settings | feature | [maturity](../research/messaging/events-maturity-backlog.md) §3.13 |
| Kafka exactly-once, publish-side dedupe and lock renewal | feature | [maturity](../research/messaging/events-maturity-backlog.md) §3.5 |
| AsyncAPI documents | feature | [architecture](../research/messaging/messaging-architecture-investigation.md) §6 |
| Elastic pipeline steps | feature | Idea only; a configured per-step mode first — [idea](../research/messaging/elastic-pipeline-steps.md) |

---

## Identity

| Item | Type | Notes |
|---|---|---|
| Identity provider slices I13–I22 | feature | Organizations first; model decided 2026-10-21 — [identity slices](../research/identity/identity-slices.md) |
| Account emails on the Markdown email templates | feature | `UserAccountMailService` still sends plain config texts without the branded layout |
| Verify six best-effort OAuth claim profiles | engineering | X, Yandex, VK, Amazon, Slack, Notion against each library's `ClaimActions` — [identity](../research/identity/identity-architecture.md) |
| Register the OAuth baseline vectors in `targets.md` | engineering | Claim normalizer, cookie mode, allowlist and default-deny |

---

## Errors

| Item | Type | Notes |
|---|---|---|
| Error-code analyzer | feature | [errors](../research/errors/errors-architecture-investigation.md) |
| `HelpLink` and remediation guidance on `AppError` | feature | `HelpLink` maps to the ProblemDetails `type` |
| Settle the ProblemDetails `type` URI scheme | engineering | URNs today |
| Rename `FieldError` to `ValidationFailure` | engineering | Breaking; consumers re-pin |

---

## Media

| Item | Type | Notes |
|---|---|---|
| Word template conditionals and paragraph loops | feature | `{{#if}}` and `{{#each}}` blocks — [documents](../research/media/documents.md) |
| PDF to images companion over PDFium | feature | Parked on native size, about 10 MB per platform — [images and PDF](../research/media/images-and-pdf.md) |
| PDF Bates numbering, redaction, flattening and OCR | feature | Inline in pdf-editor today; flattening exists nowhere |
| SkiaSharp 4.x with NoDependencies native assets | engineering | Core pins SkiaSharp `3.119.2` through `Svg.Skia` (`src/Codes/`) and ships `SkiaSharp.NativeAssets.Linux` `3.119.2`, so every consumer's Linux image carries that `libSkiaSharp` and needs `libfontconfig1`. Identity's profile pictures had to pin the same version (`6b24984`, 2026-11-02): core's older native library shadowed SkiaSharp 4.x on Linux. Move core and Identity together to 4.x with `SkiaSharp.NativeAssets.Linux.NoDependencies`, once `Svg.Skia` supports 4.x |

---

## Quality

| Item | Type | Notes |
|---|---|---|
| Component registry: registration ledger and slot-drain checks | engineering | Record skipped `TryAdd` and `Replace` calls; fail on undrained slots — [verdict](../research/component-registry/component-registry-idea.md) |
| Roslyn analyzer: Foundation imports no domain package | engineering | Pending decision 9.14 in [targets](../architecture/analysis/philosophy/targets.md) |
| Aspire playground end-to-end smoke | engineering | Nothing runs the wrappers end to end |
| Finish strict enum input in minimal APIs, `[Flags]` query values and enum dictionary keys, then move the `AddJsonStringEnums()` hosts onto the SDK preset | fix | Minimal APIs and `[Flags]` query values still accept numbers; short-form query and form keys (`?d[key]=value`) of a `Dictionary<TEnum,_>` bind unchecked, comma and undefined numbers included. `AddControllersWithSdkJson` rejects comma and numeric enum values since `b189cb0`. Hosts to move: Wheelhouse, Secrets Vault, TransportBrain |
| Remove the legacy settings-file fallback in `AddSettingsFiles` | engineering | A deployed host without `appsettings.Target.json` still reads `appsettings.Local.json`, which bundles before pipelines v0.7.0 mount; drop it once every product publishes on v0.7.0 or later |

---

## Product-reported gaps

| Item | Type | Notes |
|---|---|---|
| Vault consumer module: startup resolution, bounded timeout, precedence, fail-closed | feature | SecretsVault; then release and ForeverPin re-pins. Wheelhouse tracks it too |
| `WebApiTestHost` resolves configuration read at registration lazily | fix | ListingShelf; overrides miss it today, so tests can reach the dev database |
| `WebApiTestHost` binds JWT bearer validation to its `FakeTimeProvider` | fix | SecretsVault token-lifetime tests |
| `RelationalTestDb` builds a schema owned by SQL migrations | feature | ListingShelf |
| SPA hosting: immutable cache on hashed assets, revalidation on the shell | fix | ListingShelf |
| Stored JSON presets keep dictionary keys verbatim | fix | ListingShelf; keys are camelCased today |
| CSV file result with spreadsheet-safe cells | feature | ListingShelf |
| Enum-mapping seam in `AddPostgresPersistence` | feature | TranscriptForge and Haven both map enums by hand |
| Carry a product's XML docs into its OpenAPI document | feature | TranscriptForge |
| Adopt the generic MCP host in TranscriptForge | engineering | SDK host and coupled AI 10.x / OllamaSharp update implemented; the separate consumer adoption remains |
| Transcript fetch in `Media.Transcripts` | feature | Sift is the second consumer after TranscriptForge; check against the shipped caption parser |
| HTML listing extraction shared by ListingShelf and Haven | feature | ListingShelf collects; Haven never crawls |
| Publish granular entity abstractions | engineering | SecretsVault; slims the Domain dependency closure |
| Drop vulnerable transitive packages | fix | Sift and PbnStudio on `10.0.21-beta`: Snappier 1.0.0, SSH.NET 2023.0.0, Datadog.Trace 3.7.0; check the current family first |
| Keep providers out of small apps' restore graph | engineering | Sift: the mono-lib pulls AWS, Hangfire and every OAuth provider; re-check after the companion split |
| GitHub client reads a repository's default branch | feature | Wheelhouse catalog import assumes `main` because `IGitHubClient` can't read it |
| Minimal-API binding refuses a missing required member with 400 | fix | Identity: a JSON body without a `required` member, such as `identifier`, answers 500 today |
| `MailKitEmailBroker` builds the message inside its `try` | fix | Identity: an unparsable address throws `ParseException` before the `try`, so a caller that already wrote answers 500; Identity now validates first |
| Migration history `version` column wider than `varchar(20)`, so a stamp keeps `+commit` | fix | Ocharo Desk (sweep D-32, 2026-11-09): stamps drop `+commit` today; the change alters every product's history table through each dialect's upgrade path |
| Worker host beside `ServiceHost` that answers `config check` | feature | Ocharo Desk's jobs worker (sweep D-14, 2026-11-09): it gets no `configCheck` deploy item today |
| SPA fallback answers 405, not 404, for a known path with the wrong method | fix | Ocharo Assets on `10.0.107-beta` (2026-11-09) |

---

## Adoption

| Item | Type | Notes |
|---|---|---|
| Re-pin the direct consumers to the latest beta | engineering | TransportBrain, Tnis, TnisMintrans, Wheelhouse, SecretsVault, ListingShelf, Sift, Arcade, MuseumsGallery, TranscriptForge (plus its caption-parser namespace), product template; ForeverPin re-verifies on published `10.0.60-beta`; the ten first-batch ventures (ConfigChecker, CustomerPromises, DocumentationChecker, EpubReview, FileWatch, PodcastReadiness, ProcedureReview, RetainerBalance, TrainingSeats, VendorRenewals) pin a local `10.0.60-beta.local` build |
| Dogfood the identity slices in Haven.Auth | product | Identity build step 10 — [identity](../research/identity/identity-architecture.md) |
| Adopt `Media.Pdf` and `Media.Word` in pdf-editor | product | The extraction source proves parity first — [images and PDF](../research/media/images-and-pdf.md) |
| Adopt `app migrate` in Identity, dropping `HostConfiguration.MigrateAsync` | product | Two lines in `Program.cs`; then each product in M48's order — [commands](../codebase/wod-sdk-beta-be/src/Data/Migrations/Commands/commands.md) |
