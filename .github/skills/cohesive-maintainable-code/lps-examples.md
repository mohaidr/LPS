# LPS code examples

Optional reference for [Simple, maintainable code](SKILL.md). Read only the
section relevant to the change.

Each example describes what the code does first. Pattern names help identify
an approach; they are not instructions to add that pattern everywhere.
Some examples are partial implementations, not complete textbook patterns.
Check the current code and its callers before extending it.

## Plans, requests, and validation

- **Changing a plan:** [Plan](../../../LPS.Domain/LPSPlan/Plan.cs) is marked as an
  aggregate root.
  [Plan.AddRound](../../../LPS.Domain/LPSPlan/Plan+SetupCommand.cs) checks a round
  before adding it. In DDD, an aggregate is a group changed as one unit; its root
  controls changes so the group's rules stay valid. Domain repositories should
  load and save that group through its root, not independently change its children.

  The [runtime entity registry](../../../LPS.Infrastructure/Entity/IRuntimeEntityRegistryService.cs)
  has a different job: it makes existing run objects available for execution,
  monitoring, API reads, and distributed lookups. It does not save or restore
  aggregates. The
  [round](../../../Apis/Controllers/RoundsController.cs) and
  [iteration](../../../Apis/Controllers/IterationsController.cs) read APIs retrieve
  registered objects and return data-only responses (DTOs). Looking up a child
  here does not by itself mean that domain changes bypass its root. The root
  marker alone does not enforce the boundary either. Do not redesign aggregate
  boundaries without an agreed need.

- **Holding a value:** [URL](../../../LPS.Domain/LPSRequest/LPSHttpRequest/URL.cs)
  and [RequestSequenceUrl](../../../LPS.Domain/LPSRequest/LPSHttpRequest/RequestSequenceUrl.cs)
  hold URL values and related rules, rather than an entity identity. LPS marks
  them as value objects, but they do not implement value-based equality.
  Two separate instances do not automatically compare equal just because their
  URLs match. The `IValueObject` marker does not add that behavior.

- **Describing and checking a change:** a
  [setup command](../../../LPS.Domain/LPSPlan/Plan+SetupCommand.cs) carries the
  requested change; [Plan.Validator](../../../LPS.Domain/LPSPlan/Plan+Validator.cs)
  checks it. This is the Command approach. A command alone does not prove that
  reads and writes have separate models (CQRS), or that state is rebuilt from
  saved events (event sourcing).

- **Sharing validation steps:**
  [CommandBaseValidator](../../../LPS.Domain/Domain.Common/Validation/CommandBaseValidator.cs)
  performs common checks. Concrete validators supply the command, entity, and
  field rules. This is template-style reuse of a shared workflow; do not assume
  every abstract base class is a Template Method implementation.

## Choosing how work runs

- **Choosing an iteration mode:** each mode implements
  [IIterationModeService](../../../LPS.Domain/LPSIteration/IterationMode/IIterationModeService.cs).
  The [iteration](../../../LPS.Domain/LPSIteration/LPSHttpIteration/HttpIteration+ExecuteCommand.cs)
  selects which one to run. This is the Strategy pattern: different ways to do
  the same job behind one interface.

- **Choosing a placeholder method:**
  [PlaceholderProcessor](../../../LPS.Infrastructure/PlaceHolderService/PlaceholderProcessor.cs)
  selects an [IPlaceholderMethod](../../../LPS.Infrastructure/PlaceHolderService/Methods/IPlaceholderMethod.cs)
  by name or alias. It uses a named lookup of implementations, not a chain of
  handlers. The same lookup handles support checks and execution.

- **Copying configured requests:**
  [HttpIteration.Clone](../../../LPS.Domain/LPSIteration/LPSHttpIteration/HttpIteration+SetupCommand.cs)
  calls [HttpRequest.Clone](../../../LPS.Domain/LPSRequest/LPSHttpRequest/HttpRequest+SetupCommand.cs)
  for its requests. This is prototype-style cloning. Copies keep IDs and
  intentionally share some references, including URL and payload. Do not assume
  a clone is a deep copy or has a new identity.

- **Retrying a request:**
  [HttpRequest.ExecuteCommand](../../../LPS.Domain/LPSRequest/LPSHttpRequest/HttpRequest+ExecuteCommand.cs)
  applies retry conditions, limits, and fixed or exponential delays. Preserve
  the stop conditions, maximum delay rules, and cancellation behavior.

## Creating and updating variables

- **Creating a variable:**
  [VariableFactory](../../../LPS.Infrastructure/VariableServices/VariableFactory.cs)
  creates the appropriate typed holder through an interface. That is the
  Factory approach.

- **Updating one variable:**
  [StringVariableHolder.VMaintainer](../../../LPS.Infrastructure/VariableServices/VariableHolders/StringVariableHolder.cs)
  collects changes through calls such as `WithType` and `WithRawValue`.
  `UpdateAsync` applies them to the same holder and returns it. This is a
  fluent interface for updates, not a factory of independent variables.
  One maintainer stays tied to one holder; use a new maintainer for a new holder.
  Builders can also be single-use, so creating multiple products is not what
  defines the Builder pattern.

- **Grouping variables:**
  [MultipleVariableHolder](../../../LPS.Infrastructure/VariableServices/VariableHolders/MultipleVariableHolder.cs)
  contains other holders and delegates path lookups to them. That is the
  Composite pattern: a group and its children share a common interface.
  [MetricsVariableService](../../../LPS.Infrastructure/Monitoring/Metrics/MetricsVariableService.cs)
  uses this to build the nested metrics variable tree.

- **Reusing conversion rules:**
  [VariableBuilder](../../../LPS/UI.Core/BuildServices/VariableBuilder.cs) is a
  shared helper that calls the factory. Reuse it instead of copying conversion
  rules into previews or run startup. Its name alone does not make it an
  implementation of the Builder pattern.

- **Reusing environment selection:**
  [WorkspaceEnvironmentSelection](../../../LPS/UI.Core/Web/Services/WorkspaceEnvironmentSelection.cs)
  keeps the same selection rules for previews and run startup.

## Metrics and stored information

- **Notifying collectors:** the
  [coordinator](../../../LPS.Infrastructure/Monitoring/Cumulative/CumulativeMetricsCoordinator.cs)
  raises an event; subscribed
  [collectors](../../../LPS.Infrastructure/Monitoring/Cumulative/CumulativeIterationMetricsCollector.cs)
  build snapshots. This is Observer through events. Diagnostic `EventSource`
  classes do not imply that the application uses event sourcing.

- **Sending queued snapshots:** collectors write to a
  [bounded channel](../../../LPS.Infrastructure/Monitoring/Cumulative/CumulativeMetricsQueue.cs).
  The [dispatcher](../../../Apis/Services/MetricsDispatcher.cs) waits for items
  and sends them. This is producer/consumer work. Reading removes items from
  the channel; use the history store to retrieve past snapshots.

- **Providing one metrics entry point:**
  [MetricsService](../../../LPS.Infrastructure/Monitoring/MetricsServices/MetricsService.cs)
  gives callers one update API over different aggregators. This is a
  facade-style service. It also forwards worker updates to the master, which
  resolves its request IDs and updates combined metrics.

- **Keeping storage details behind an interface:**
  [InMemoryCommandRepository](../../../LPS.Infrastructure/Monitoring/Status/InMemoryCommandRepository.cs)
  stores commands; the
  [status monitor](../../../LPS.Infrastructure/Monitoring/Status/HttpIterationCommandStatusMonitor.cs)
  reads them through the repository interface.
  This is an in-memory repository, not a database transaction.

- **Finding runtime entities:**
  [RuntimeEntityRegistryService](../../../LPS.Infrastructure/Entity/RuntimeEntityRegistryService.cs)
  indexes existing domain objects by type and ID. It supports execution,
  monitoring, API reads, and distributed lookups, not aggregate persistence.

## Network calls and shared resources

- **Translating HTTP requests:**
  [HttpClientService](../../../LPS.Infrastructure/LPSClients/HttpClient/HttpClientService.cs)
  implements the domain's client interface. It translates domain requests and
  responses to and from .NET HTTP messages. This is an Adapter approach;
  [domain callers](../../../LPS.Domain/LPSRequest/LPSHttpRequest/HttpRequest+ExecuteCommand.cs)
  use the domain interface.

- **Adding upload tracking:**
  [ProgressContent](../../../LPS.Infrastructure/LPSClients/MessageServices/ProgressContent.cs)
  wraps another `HttpContent` and adds progress and timing while remaining usable
  as `HttpContent`. This is a Decorator. It also rents byte buffers from
  `ArrayPool<byte>` and returns them in `finally`; that is buffer pooling.

- **Calling another process:**
  [GrpcMetricsQueryServiceClient](../../../LPS.Infrastructure/GRPCClients/GrpcMetricsQueryServiceClient.cs)
  wraps a generated gRPC client with convenient calls.
  [CustomGrpcClientFactory](../../../LPS.Infrastructure/GRPCClients/Factory/CustomGrpcClientFactory.cs)
  creates and reuses clients by type and host. These are remote client wrappers;
  keep their reuse and lifetime rules when extending them.

- **Reusing computed results:**
  [HtmlResourceDownloaderService](../../../LPS.Infrastructure/LPSClients/EmbeddedResourcesServices/HtmlResourceDownloaderService.cs)
  checks for cached URL lists before parsing HTML. This is cache-aside behavior.
  A string holder also reuses parsed JSON until its value changes, often called
  memoization.

  Preserve cache keys and scopes. Response and capture caches avoid repeated
  full-body buffering and parsing; `CaptureEveryResponse` bypasses reuse for
  fresh captures. Check
  [response processing](../../../LPS.Infrastructure/LPSClients/ResponseService/ResponseProcessingService.cs)
  and [capture handling](../../../LPS.Infrastructure/LPSClients/HttpClient/HttpClientService.cs)
  before changing either.

- **Connecting services:**
  [Startup](../../../LPS/Startup.cs) connects interfaces to implementations,
  such as `IVariableFactory` to `VariableFactory`. This is dependency injection.
  Prefer it for new services.

  Existing logging code also has a lazy Singleton:
  [ObjectFactory.Instance](../../../LPS.Infrastructure/ObjectFactory.cs) is created
  once and gives [FileLogger](../../../LPS.Infrastructure/Logger/FileLogger.cs)
  shared synchronized writers. This existing choice is not a reason to add
  global singletons elsewhere.

- **Representing an intentionally disabled operation:**
  [NoOpResponsePersistence](../../../LPS.Infrastructure/LPSClients/SampleResponseServices/NoOpResponsePersistence.cs)
  implements a do-nothing persistence object, commonly called a Null Object.
  [ResponsePersistenceFactory](../../../LPS.Infrastructure/LPSClients/SampleResponseServices/ResponsePersistenceFactory.cs)
  does not currently select it. Do not describe the active response pipeline as
  using it, or use a no-op to hide a failure.

Do not infer a pattern from a label alone. A `Handler` suffix does not prove a
Chain of Responsibility, and a status enum does not prove the State pattern.

## Quick decisions

| Situation | What to do |
| --- | --- |
| Preview and runner build the same typed variables | Use one shared helper that calls the existing factory |
| Method validation and execution both look up aliases | Use the same lookup for both |
| Two tabs edit the same request | Keep one shared request draft |
| A controller contains rules for resolving variables | Move those rules into a service or helper |
| Two loops look similar but do different jobs | Keep them separate unless they really share a job |
| A helper's name hides important behavior | Rename it to explain what it does |
