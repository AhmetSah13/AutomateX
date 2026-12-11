# AutomateX

[![CI](https://github.com/AhmetSah13/AutomateX/actions/workflows/ci.yml/badge.svg)](https://github.com/AhmetSah13/AutomateX/actions/workflows/ci.yml)

A distributed workflow automation platform. A workflow has one trigger (manual, webhook or schedule) and an ordered
list of steps (HTTP request, email or report), each with an optional condition. The **Workflow Service** owns
definitions and triggers; the **Execution Service** runs them and keeps the history.

## Technology

| Area | Used |
| --- | --- |
| Runtime | .NET 10, ASP.NET Core, C# |
| Data | SQL Server 2025, EF Core (writes, migrations), Dapper (lists, statistics) |
| Application | CQRS with MediatR, FluentValidation, JWT authentication with roles |
| Messaging | Azure Service Bus (transactional outbox), gRPC between services |
| Scheduling and resilience | Quartz.NET, Microsoft.Extensions.Http.Resilience (Polly) |
| Files and mail | Azure Blob Storage, MailKit |
| Testing and delivery | xUnit v3, Testcontainers, Docker Compose, GitHub Actions, Azure Pipelines |

## Architecture

```mermaid
flowchart LR
    client([API client]) -->|REST + JWT| ws
    hook([Webhook caller]) -->|X-Webhook-Secret| ws
    client -->|REST + JWT| es
    subgraph Workflow Service
        ws[API and Quartz schedules] --> wdb[(Workflows DB<br/>and outbox)]
    end
    wdb -->|outbox publisher| bus[[Azure Service Bus]]
    bus --> es
    subgraph Execution Service
        es[Consumer, runner and API] --> edb[(Executions DB)]
    end
    es -->|gRPC: frozen definition| ws
    es --> http[HTTP endpoints]
    es --> smtp[SMTP]
    es --> blob[(Blob Storage)]
```

Each service has its own database and a login that can access only that database. They share a protobuf contract, not
business types; `AutomateX.Common` contains host configuration only.

### Execution lifecycle

1. A trigger stores an execution request, with a frozen copy of the definition, in one transaction. That row is also
   the outbox entry.
2. The publisher sends it to Service Bus, and again later if it is not confirmed.
3. The Execution Service fetches the frozen definition over gRPC, saves the execution and confirms it. The execution id
   is the primary key, so duplicate messages have no effect.
4. The runner executes the steps in order, saving every status change.

```mermaid
stateDiagram-v2
    [*] --> Pending
    Pending --> Running
    Running --> Succeeded: every step succeeded or was skipped
    Running --> Failed: a step failed, the rest are skipped
```

## Run locally

Requires Docker and the .NET 10 SDK. The flags accept the [SQL Server](https://go.microsoft.com/fwlink/?linkid=857698)
and [Service Bus emulator](https://github.com/Azure/azure-service-bus-emulator-installer/blob/main/EMULATOR_EULA.txt)
licences.

```bash
dotnet run scripts/init-env.cs -- --accept-eula --accept-servicebus-eula
docker compose up -d --build --wait
```

The first command generates random secrets in `.env` and `.local/`, both ignored by Git. Migrations are applied at
startup.

| Component | Address (loopback only) |
| --- | --- |
| Workflow Service | http://localhost:5101/swagger |
| Execution Service | http://localhost:5102/swagger |
| Mailpit (captured email) | http://localhost:8025 |
| SQL Server / Service Bus / Azurite / HTTP mock | ports 14333 / 5672 / 10000 / 8090 |

**Azure:** messaging and storage use the official Service Bus and Blob Storage SDKs, but only against the local
emulators. AutomateX has not been deployed to or tested on Azure, and the repository contains no cloud infrastructure.

## Use the API

Get a token with the `admin` password from `.local/dev-credentials.txt`. `admin` manages workflows; `operator` can
read and run them.

```bash
TOKEN=$(curl -s localhost:5101/api/dev/token -H 'Content-Type: application/json' \
  -d '{"username":"admin","password":"<password>"}' | jq -r .accessToken)

# Create: call the mock service, then send an email if it answered 200
ID=$(curl -s localhost:5101/api/workflows -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' -d '{
  "name": "Order notification",
  "trigger": { "type": "Manual" },
  "steps": [
    { "name": "Call", "actionType": "HttpRequest",
      "configuration": { "url": "http://mock-http:8080/orders", "method": "GET" } },
    { "name": "Notify", "actionType": "EmailNotification",
      "configuration": { "to": "ops@example.com", "subject": "Order received", "body": "Done" },
      "condition": { "field": "steps.1.statusCode", "operator": "EqualTo", "value": "200" } }
  ]}' | jq -r .id)

# Enable, run, and read the result
curl -s -X POST localhost:5101/api/workflows/$ID/enable -H "Authorization: Bearer $TOKEN"
RUN=$(curl -s -X POST localhost:5101/api/workflows/$ID/execution-requests -H "Authorization: Bearer $TOKEN" | jq -r .id)
curl -s localhost:5102/api/executions/$RUN -H "Authorization: Bearer $TOKEN"
```

For a webhook workflow, create its secret with `POST /api/workflows/{id}/webhook-secret` (shown once), then:

```bash
curl -X POST localhost:5101/api/webhooks/<path> -H 'X-Webhook-Secret: <secret>' \
  -H 'Idempotency-Key: order-42' -H 'Content-Type: application/json' -d '{"total": 150}'
```

| Trigger | Fields |
| --- | --- |
| `Manual` | none |
| `Webhook` | `webhookPath` |
| `Scheduled` | `cronExpression` (Quartz format), `timeZone` (such as `Europe/Istanbul`) |

| Action | Configuration |
| --- | --- |
| `HttpRequest` | `url`, `method` (GET/POST), `body` (JSON), `header.<name>`, `idempotent` (`true` lets a POST be retried) |
| `EmailNotification` | `to`, `subject`, `body` |
| `ReportGeneration` | `reportName`, `format` (`json`/`csv`) |

Conditions compare `trigger.<path>` or `steps.<n>.<path>` using `EqualTo`, `NotEqualTo`, `GreaterThan`, `LessThan` or
`Exists`.

## Test

```bash
dotnet test --solution AutomateX.slnx   # unit and integration tests; needs Docker
dotnet run scripts/e2e.cs               # end-to-end, against the running Compose stack
```

[GitHub Actions](.github/workflows/ci.yml) builds the solution, runs all tests and builds both images.
[Azure Pipelines](azure-pipelines.yml) is configured to do the same but **has not been executed**.

| Verification (December 2026) | Result |
| --- | --- |
| Unit and HTTP pipeline tests | 96 of 96 passed |
| Integration tests on a real SQL Server (Testcontainers) | 11 of 11 passed |
| End-to-end checks on the local Compose stack; not part of CI | 23 of 23 passed |

## Security

- Endpoints require a JWT unless explicitly opted out; only Admin can change workflows.
- Webhook secrets are random 256-bit values, stored as hashes. Unknown paths and wrong secrets look identical.
- **SSRF protection:** HTTP steps reach only public HTTPS hosts listed in `HttpAction:AllowedHosts` (empty by default).
  Addresses are checked while connecting, and redirects are not followed.
- The gRPC API listens on a separate port, 8081, that Compose does not publish. It accepts only short-lived service
  tokens, which public endpoints reject.
- Reports are in a private container and can be downloaded only through the authenticated API.
- **Development only:** `POST /api/dev/token` (returns 404 elsewhere), Swagger, and `HttpAction:DevelopmentPrivateHosts`.
  Compose runs in Development mode, so do not expose it. A production deployment needs its own identity provider.
- **Anonymous:** `/health/live`, `/health/ready`, webhooks (which need their secret), and the endpoint above.

## Known limitations

- **Single worker.** The Execution Service must run as one instance: interrupted runs are recovered without leases.
- **Missed schedules are skipped.** Occurrences that fall while the Workflow Service is down are not replayed.
- **Action configuration is stored in plain text,** including HTTP headers. Do not put credentials in it.
- **External side effects are not exactly-once.** After a crash, GET, idempotent POST and report steps may repeat (at
  most three runs). An email or other POST fails with "outcome unknown" instead.
- **The HTTP circuit breaker is unverified.** It is configured, but no test covers it opening or recovering.
- Both services share one symmetric JWT signing key.
- MediatR is pinned to 12.5.0, the last Apache-2.0 release.

## License

[MIT](LICENSE)
