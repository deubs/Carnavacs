# CLAUDE.md

Access control for the Carnaval del País venue: turnstiles scan tickets, a C# API decides and burns
them, a Flask dashboard shows the gates live and sends remote commands.

**This repository is public.** Never commit keys, passwords, connection strings, hostnames of
private services beyond the LAN map below, or customer data. Secrets live only in the
untracked config files listed under "Configuration".

## Components

```
turnstile (firmware/, Python on Orange Pi / Raspberry Pi)
   │  POST /Ticket/Validate?code=…   X-API-Key, X-Request-Id
   ▼
C# API (api/, ASP.NET, net10.0) ──── SQL Server "Carnaval" (legacy schema, Spanish names)
   │  validation order: 1. legacy tables (AccesosEntradasQR / AccesosUbicacionesQR) — always
   │                    2. TicketekTickets (synced from the Ticketek API by TicketekSyncService)
   │                    3. Quentro boxes — 2026 only, off unless QuentroApi:Enabled
   │  POST /api/ticket-event          X-Event-Key
   ▼
dashboard (python_dashboard/, Flask + Socket.IO under eventlet, behind nginx)
   ▲  Socket.IO /devices + /api/health, /api/commands/<device>   X-Device-Key / auth.key
   └── turnstile
```

Since 2027 both run on k3s (`deploy/k8s/`): nodes linjack `.244` (control plane) and pc101 `.101`
(Debian), two API replicas behind MetalLB VIP `.110`, dashboard (+ nginx sidecar) behind VIP `.111`.
SQL Server stays on pc100 `.100` (Windows). Turnstiles `.201`–`.222` (default list in
`api_server.py`, cluster list in `deploy/k8s/site.json`). Older installs (systemd/IIS, Docker) still documented.

## Build and test

```bash
# API (needs the .NET 10 SDK). Tests use in-memory fakes, no SQL Server needed.
dotnet build api/Carnavacs.Api.sln
dotnet test  api/Carnavacs.Api.sln

# The SQL Server tests (SqlServerTests) are skipped unless CARNAVAL_TEST_SQL points at a disposable
# server; they create and drop their own database. CI runs them against a service container.
docker run -d --name carnaval-mssql-test -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD='<throwaway>' \
  -p 127.0.0.1:14333:1433 mcr.microsoft.com/mssql/server:2022-latest
CARNAVAL_TEST_SQL="Server=127.0.0.1,14333;User Id=sa;Password=<throwaway>;TrustServerCertificate=true;Encrypt=false" \
  dotnet test api/Carnavacs.Api.sln
# Add CARNAVAL_TEST_SQL_COMPAT=160 to run them at SQL Server 2022's level (default 110 = production 2012).

# Dashboard and firmware (run the two suites separately)
python3 -m venv .venv && .venv/bin/pip install -r python_dashboard/requirements-dev.txt structlog
.venv/bin/python -m pytest python_dashboard/tests
.venv/bin/python -m pytest firmware/tests      # hardware modules are stubbed

# Optional containers for linjack (.244): dashboard, plus the API with --profile api
docker build -t carnaval-dashboard:local python_dashboard && docker build -t carnaval-api:local api
```

Kubernetes: `kubectl kustomize deploy/k8s` renders the manifests; `deploy/k8s/deploy.sh` builds, loads
the images into the nodes over ssh and applies (never pushes images).

CI (`.github/workflows/ci.yml`) runs all three suites (API with SQL Server), a NuGet vulnerability check, `pip-audit`, both Docker builds and gitleaks.
Docker is optional (`compose.yaml`, `docs/DOCKER.md`). Images are never pushed and never contain config.
Run the tests before saying a change works. Nothing here can reach the production SQL Server, a
turnstile, the Ticketek API or the venue cluster: say so when a change depends on them.

## Rules

- **SQL:** read `scripts/Schema/*.sql` before writing a query. Known traps: `Roles` has
  `[Nombre]`, not `Name`; `Usuarios` has `FirstName`/`LastName`, no `Name`; `Usuarios_Roles`
  is `UserFk`/`RoleFk`. Ticket status ids are in `TicketStatuses` (`Domain/Entities/TicketStatus.cs`):
  2 = enabled, 5 = used (the "people entered" count), 6 = retry.
- **Schema changes** go in an idempotent script in `scripts/Migrations/` (run by hand on pc100) and
  in `tests/Carnavacs.Api.Tests/Sql/fixture-schema.sql` when they touch a fixture table. `/api/Health/ready`
  answers 503 until the 2027 migration is applied.
- **Ticket burn must stay atomic.** Legacy: `TicketRepository.ValidateAsync` takes a per-ticket
  `sp_getapplock` and `BurnAsync` updates only `WHERE EstadoQrFk IN (1,2)` in the table the row came
  from; `UseAsync` reports a lost race and the controller turns it into "USADA". Ticketek: one
  conditional `UPDATE TicketekTickets … WHERE UsedAt IS NULL`. Do not split the read and the write.
- **Several API replicas run at once.** Nothing that must be shared may live only in memory: the
  burn, the retry check (request id stored in `QREntradasLecturas.RequestId` / `TicketekTickets.UsedRequestId`)
  and the Ticketek sync lock (`sp_getapplock`, session) are in SQL Server. The memory cache is only a shortcut.
- **Legacy validation is never removed or bypassed**: parking passes, invitations and special
  nights (e.g. the queen's election) exist only there.
- **Auth is deny-by-default in the API** (fallback policy). A new endpoint is protected unless it
  says `[AllowAnonymous]`; ticket endpoints are API-key only (`RequireApiKey`).
- **Dashboard routes** need `@login_required` (operators), `@device_key_required` (turnstiles) or
  `@event_key_required` (the API). Device handlers must go through `find_turnstile()`; never create
  state for an unknown device name.
- **LCD text:** 16 printable ASCII characters per line. API messages (M1/M2) must stay ASCII;
  the firmware also passes everything through `lcd_text.to_lcd()`.
- **Front-end:** every server, device or ticket value placed in an HTML template string goes through
  `esc()`. Scripts are self-hosted in `static/vendor/` (the venue may have no internet).
- **Firmware:** the deployed program is `firmware/molinete_system_v1.py` (started by
  `run_molinete.sh`). `v2` (dual scanner) and `v2b` are not deployed; apply security fixes to all
  three. Any API failure must leave the gate closed. Keep one `X-Request-Id` per scan across retries.
  No code paths triggered by special QR values.
- Login is legacy ASP.NET Membership: base64(HMAC-SHA1(`Membership:ValidationKey`, UTF-16LE password)).
  Only accounts that are approved, not locked/deleted and hold a role in `Auth:AllowedRoles` may log in.

## Configuration (never committed)

| Where | File | Template |
|---|---|---|
| API (cluster) | `/etc/carnaval/api.appsettings.json` → Secret `api-config` | `api/appsettings.json.sample` (startup validation names anything missing) |
| Dashboard (cluster) | `/etc/carnaval/dashboard.env` → Secret `dashboard-env` | `python_dashboard/.env.example` |
| API server (old IIS install) | `api/appsettings.json` | same sample |
| Dashboard server (systemd or Docker on linjack) | `/etc/carnaval/dashboard.env` | `python_dashboard/.env.example` |
| Each turnstile | `/etc/molinete.env` | `firmware/device.env.example` |

Env files are read by systemd: one `KEY=value` per line, comments on their own line (systemd keeps
a trailing `# …` as part of the value). Turnstile and server lists: built into `api_server.py`, or
`DASHBOARD_SITE_FILE` (format: `python_dashboard/deploy/site.example.json`).

Shared values: `ApiKeys:dashboard` = `CARNAVAL_API_KEY`; `Dashboard:EventKey` = `API_EVENT_KEY`;
`DEVICE_API_KEY` = every device's `DASHBOARD_DEVICE_KEY`; each device's `API_KEY` is an entry in `ApiKeys`.

## Do not touch without asking

- Production config files above, SSH keys under `firmware/server/`, `quentro/`, `dashboard/`
  (unrelated checkouts, ignored).
- Git history rewrites and force pushes (three remotes: `origin`, `bole`, `boleout`).
- `scripts/SetupEvent.sql`, `api/Scripts/CargarTemporada.sql`: they modify season data.
- Anything on the venue machines (linjack, pc100, pc101), the cluster, or `~/.kube/config` (it points
  at an unrelated cluster).

## Status

Security review: `docs/REVIEW-2026-11-16.md`; remediation tracker: `docs/PLAN.md`. Both are
git-ignored (they describe weaknesses not yet deployed-fixed); update `docs/PLAN.md` when you fix
an item.
