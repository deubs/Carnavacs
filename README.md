# Carnavacs

Access control system for a ticketed event: turnstile firmware, a ticket validation API and a
live monitoring dashboard.

| Folder | What | Docs |
|---|---|---|
| `api/` | C# ASP.NET API (.NET 10, Dapper, SQL Server) | `api/deploy/README.md` |
| `python_dashboard/` | Flask + Socket.IO monitoring dashboard | `python_dashboard/deploy/README.md`, or Docker on linjack: `docs/DOCKER.md` |
| `firmware/` | Turnstile program for Orange Pi / Raspberry Pi | `firmware/Readme.txt` |
| `tests/` | API tests | |
| `scripts/` | SQL schema, season scripts, migrations (`scripts/Migrations/`) | |
| `deploy/k8s/` | Kubernetes (k3s) install for the venue: two API replicas + dashboard | `deploy/k8s/README.md` |

Tickets are validated against Carnaval's own tables first (parking passes, invitations, special
events) and then against Ticketek sales, synced from the Ticketek integration API.

Architecture, build, test and configuration: see [`CLAUDE.md`](CLAUDE.md).

Configuration files with keys are never committed; each component has a template
(`appsettings.json.sample`, `.env.example`, `device.env.example`).
