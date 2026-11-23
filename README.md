# Carnavacs

Access control system for a ticketed event: turnstile firmware, a ticket validation API and a
live monitoring dashboard.

| Folder | What | Docs |
|---|---|---|
| `api/` | C# ASP.NET API (.NET 10, Dapper, SQL Server) | `api/deploy/README.md` |
| `python_dashboard/` | Flask + Socket.IO monitoring dashboard | `python_dashboard/deploy/README.md`, or Docker on linjack: `docs/DOCKER.md` |
| `firmware/` | Turnstile program for Orange Pi / Raspberry Pi | `firmware/Readme.txt` |
| `tests/` | API tests | |
| `scripts/` | SQL schema and season scripts | |

Architecture, build, test and configuration: see [`CLAUDE.md`](CLAUDE.md).

Configuration files with keys are never committed; each component has a template
(`appsettings.json.sample`, `.env.example`, `device.env.example`).
