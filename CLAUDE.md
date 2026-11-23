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
   │  └── Quentro boxes (new-system tickets, HTTP, round-robin)
   │  POST /api/ticket-event          X-Event-Key
   ▼
dashboard (python_dashboard/, Flask + Socket.IO under eventlet, behind nginx)
   ▲  Socket.IO /devices + /api/health, /api/commands/<device>   X-Device-Key / auth.key
   └── turnstile
```

LAN (192.168.40.0/24): API `.100` / `.101`, dashboard `.244` (nginx :80 → 127.0.0.1:5000),
Quentro boxes `.102` / `.103`, turnstiles `.201`–`.222` (default list in `api_server.py`, overridable with `DASHBOARD_SITE_FILE`).

## Build and test

```bash
# API (needs the .NET 10 SDK). Tests use in-memory fakes, no SQL Server needed.
dotnet build api/Carnavacs.Api.sln
dotnet test  api/Carnavacs.Api.sln

# Dashboard and firmware (run the two suites separately)
python3 -m venv .venv && .venv/bin/pip install -r python_dashboard/requirements-dev.txt structlog
.venv/bin/python -m pytest python_dashboard/tests
.venv/bin/python -m pytest firmware/tests      # hardware modules are stubbed

# Optional containers for linjack (.244): dashboard, plus the API with --profile api
docker build -t carnaval-dashboard:local python_dashboard && docker build -t carnaval-api:local api
```

CI (`.github/workflows/ci.yml`) runs all three suites, a NuGet vulnerability check, `pip-audit`, both Docker builds and gitleaks.
Docker is optional (`compose.yaml`, `docs/DOCKER.md`). Images are never pushed and never contain config.
Run the tests before saying a change works. Nothing here can reach SQL Server, a turnstile or a
Quentro box: say so when a change depends on them.

## Rules

- **SQL:** read `scripts/Schema/*.sql` before writing a query. Known traps: `Roles` has
  `[Nombre]`, not `Name`; `Usuarios` has `FirstName`/`LastName`, no `Name`; `Usuarios_Roles`
  is `UserFk`/`RoleFk`. Ticket status ids are in `TicketStatuses` (`Domain/Entities/TicketStatus.cs`):
  2 = enabled, 5 = used (the "people entered" count), 6 = retry.
- **Ticket burn must stay atomic.** `TicketRepository.ValidateAsync` takes a per-ticket
  `sp_getapplock` and `BurnAsync` updates only `WHERE EstadoQrFk IN (1,2)`; `UseAsync` reports a lost
  race and the controller turns it into "USADA". Do not split the read and the write again.
- **Auth is deny-by-default in the API** (fallback policy). A new endpoint is protected unless it
  says `[AllowAnonymous]`; ticket endpoints are API-key only (`RequireApiKey`).
- **Dashboard routes** need `@login_required` (operators), `@device_key_required` (turnstiles) or
  `@event_key_required` (the API). Device handlers must go through `find_turnstile()`; never create
  state for an unknown device name.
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
| API server | `api/appsettings.json` | `api/appsettings.json.sample` (startup validation names anything missing) |
| Dashboard server | `/etc/carnaval/dashboard.env` | `python_dashboard/.env.example` |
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

## Status

Security review: `docs/REVIEW-2026-11-16.md`; remediation tracker: `docs/PLAN.md`. Both are
git-ignored (they describe weaknesses not yet deployed-fixed); update `docs/PLAN.md` when you fix
an item.
