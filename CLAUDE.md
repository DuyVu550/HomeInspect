# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Toolchain and commands

This is a .NET 8 solution. Run commands from the repository root.

```sh
# Restore and compile all projects
dotnet build HomeInspect.sln

# Run the complete xUnit test suite
dotnet test HomeInspect.sln

# Run only the test project
dotnet test HomeInspect.Tests/HomeInspect.Tests.csproj

# Run one test method
dotnet test HomeInspect.Tests/HomeInspect.Tests.csproj --filter "FullyQualifiedName=HomeInspect.Tests.InspectionAnalysisTests.Failed_inspection_can_be_queued_again"

# Run all tests in one class
dotnet test HomeInspect.Tests/HomeInspect.Tests.csproj --filter "FullyQualifiedName~HomeInspect.Tests.GeminiAnalyzerTests"

# Start either process outside Docker
dotnet run --project HomeInspect.API/HomeInspect.API.csproj
dotnet run --project HomeInspect.AnalysisWorker/HomeInspect.AnalysisWorker.csproj

# Watch the API during development
dotnet watch run --project HomeInspect.API/HomeInspect.API.csproj

# Validate and start the complete local stack
docker compose config
docker compose up --build
```

There is no repository-specific lint or formatter configuration. Treat a clean solution build and test run as the established validation steps rather than assuming a separate lint command.

For the full local stack, copy `.env.example` to `.env`, set development secrets, and open Swagger at `http://localhost:8080/swagger`. The Compose stack supplies MySQL, Redis, MinIO, Kafka, the API, and the analysis worker. Configuration uses standard ASP.NET Core environment variable nesting (`Section__Key`). API startup requires `ConnectionStrings:MySql` and `Jwt:Secret`; image analysis requires `Gemini:ApiKey`.

## Architecture

The solution is split into layered projects:

- **HomeInspect.Domain** contains persistence entities and enums. IDs are GUIDs and timestamps are UTC.
- **HomeInspect.Contracts** contains HTTP and Kafka request/event/response DTOs.
- **HomeInspect.Application** defines infrastructure ports (`IAppDbContext`, object storage, analyzer, cache, token service) and finding-grouping logic.
- **HomeInspect.Infrastructure** implements those ports with EF Core/Pomelo MySQL, Redis, MinIO-compatible storage, Gemini, JWT, Kafka, and hosted outbox/cleanup processing.
- **HomeInspect.API** is the controller-based HTTP host. Routes are under `/api/v1`; Swagger and `/health` are exposed by `Program.cs`.
- **HomeInspect.AnalysisWorker** consumes analysis requests from Kafka and runs the image-analysis pipeline.
- **HomeInspect.Tests** uses xUnit, FluentAssertions, and in-memory SQLite.

Dependencies point inward: API and worker compose Application and Infrastructure; Domain and Contracts remain the shared model/transport layers.

## Main data flows

### Inspection analysis

1. The API creates properties, rooms, and draft inspections, validates image uploads, and stores image metadata/object keys.
2. Requesting analysis changes the inspection to `Queued` and inserts an `inspection.analysis.requested` outbox record in the same database transaction.
3. the API-hosted `OutboxPublisher` publishes the record to Kafka.
4. The worker loads image streams from object storage, invokes the analyzer, replaces findings, updates inspection state, and writes job status to Redis.
5. Status endpoints read Redis first and fall back to the database.

The intended state path is `Draft -> Queued -> Processing -> Completed|Failed`; a failed inspection may be queued again. Uploads are only allowed in `Draft`, while analysis requires at least one image and accepts only `Draft` or `Failed`.

A critical non-obvious behavior is the Kafka failure fallback in `HomeInspect.Infrastructure/Messaging.cs`: `OutboxPublisher` can execute analysis locally when publication fails. Analysis state transitions and finding mapping therefore exist both in `HomeInspect.AnalysisWorker/Worker.cs` and in the infrastructure fallback. Inspect and update both paths when changing analysis behavior.

### Deletion and external cleanup

Property/room deletion is transactional and is rejected while related inspections are queued or processing. Database rows are removed via configured cascades, but object-storage and Redis cleanup is represented by `DeletionCleanup` records and retried by `DeletionCleanupProcessor`. Keep database mutation atomic and external cleanup retryable rather than performing irreversible external work inside the transaction.

## Persistence and runtime constraints

- Startup uses `DatabaseSchema.InitializeAsync`, which calls EF Core `EnsureCreatedAsync`; this repository does not currently use migrations. It also runs idempotent SQL for schema additions needed by existing MVP databases. Do not assume migration-based schema management when changing persistence.
- The inspection queue transition and outbox insert must remain in one transaction.
- Owner scoping is enforced directly in controller database predicates. Preserve that scoping when adding reads or mutations.
- Image validation includes count/size limits, allowed JPEG/PNG/WebP MIME types, file-signature checks, and per-inspection SHA-256 deduplication. Do not reduce validation to the client-supplied content type.
- Cancellation tokens are propagated through controllers, EF Core, storage, cache, and analyzer calls; preserve that flow.
- Generated output (`bin/`, `obj/`, logs, uploads, and analysis-tool output such as `graphify-out/`) is not application source.

## Graphify Knowledge Graph

This project uses `graphify` for persistent codebase mapping and graph-based analysis.

- **Location**: Knowledge graph outputs are stored in `graphify-out/` (including `graph.json`, `graph.html`, and `GRAPH_REPORT.md`).
- **Querying**: When analyzing architecture, dependencies, or cross-component relationships, query the existing graph first:
  ```sh
  python -m graphify.cli query "<question>"
  ```
- **Updating**: If significant code/structural changes are made, update the graph using `graphify` CLI or Python runbook.

## Ponytail Coding Principles (Minimalism & Simplicity)

Follow the **Ponytail** approach for all development work in this repository:

- **Simplest Working Solution**: Prioritize the shortest, most direct, and readable implementation. Avoid over-engineering and speculative flexibility.
- **YAGNI (You Aren't Gonna Need It)**: Do not write code or abstractions for hypothetical future requirements. Implement strictly what is needed now.
- **Platform & Stdlib First**: Reach for .NET 8 native language features and BCL (Base Class Library) capabilities before introducing third-party packages or custom abstractions.
- **No Unnecessary Abstractions**: Prefer direct implementations over wrapping interfaces or generic abstractions unless genuine polymorphism or test mocking requires it.
