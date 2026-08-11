# HomeInspect MVP

.NET 8 backend for property/room inspections with JWT authentication, multi-image MinIO storage, Kafka outbox-driven Gemini analysis, Redis job status, grouped recommendations, and inspection timelines.

## Projects

- `HomeInspect.API` HTTP API and Swagger
- `HomeInspect.Domain` entities
- `HomeInspect.Contracts` request/event/response contracts
- `HomeInspect.Application` ports and grouping logic
- `HomeInspect.Infrastructure` EF Core MySQL, JWT, MinIO, Redis, Gemini, Kafka outbox
- `HomeInspect.AnalysisWorker` Kafka consumer and image analysis pipeline
- `HomeInspect.Tests` unit tests

## Run

1. Copy `.env.example` to `.env` and replace every development secret.
2. Run `docker compose up --build`.
3. Open `http://localhost:8080/swagger`.

All endpoints use the `/api/v1` prefix. Typical flow: register/login at `/api/v1/auth`, create a property and room under `/api/v1/properties`, create an inspection, upload up to 25 validated JPEG/PNG/WebP images using multipart field `files`, then request analysis. Poll `/api/v1/inspections/{id}/status`; Redis is used first with database status fallback. Recommendation and room timeline endpoints are also under `/api/v1/inspections`.

## Configuration

Configuration uses standard ASP.NET Core environment keys (`__` for nesting). Required production values include `ConnectionStrings__MySql`, `ConnectionStrings__Redis`, `Jwt__Secret`, Kafka, MinIO, and `Gemini__ApiKey`. Never commit `.env`.

## Database schema

The MVP calls EF Core `EnsureCreated` on startup so a fresh Compose database is immediately usable. Before production, replace this with reviewed EF migrations applied as a deployment step.

## Validation

Run `dotnet build HomeInspect.sln` and `dotnet test HomeInspect.sln`. Validate deployment with `docker compose config`.
