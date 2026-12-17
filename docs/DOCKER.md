# Running on linjack with Docker (optional)

linjack is the Linux box at `192.168.40.244` that hosts the dashboard. Docker is an alternative
to the systemd install in `python_dashboard/deploy/README.md`; use one or the other, not both.
Nothing else changes: turnstiles, the Windows API servers and the host nginx work as before.

What runs where:

| Piece | systemd install | Docker install |
|---|---|---|
| nginx (`:80`, later `:443`) | host | host (unchanged) |
| dashboard | `dashboard.service`, `127.0.0.1:5000` | container `dashboard`, published on `127.0.0.1:5000` |
| passkey DB | `/var/lib/carnaval-dashboard` | volume `carnaval_dashboard-data` |
| C# API | Windows `.100` / `.101` | same; optionally a third instance on linjack (`--profile api`) |

Both images run as a non-root user, read-only, with no Linux capabilities. Secrets are read
from `/etc/carnaval/` at start and are never copied into an image. Images are built on the
box, not pushed to a registry (the repository is public).

## 1. Install Docker

```bash
sudo apt install docker.io docker-compose-v2   # Debian/Ubuntu packages; or Docker's own repo
sudo systemctl enable --now docker
```

## 2. Configuration

Same file as the systemd install (format and keys in `python_dashboard/.env.example`):

```bash
sudo install -d -m 750 /etc/carnaval
sudo install -m 600 python_dashboard/.env.example /etc/carnaval/dashboard.env
sudoedit /etc/carnaval/dashboard.env
```

Comments go on their own line. `DASHBOARD_BIND`, `DASHBOARD_DATA_DIR`, `TRUSTED_PROXIES`
and `TZ` are set by `compose.yaml` and override the file.

## 3. Switch from systemd to Docker

```bash
cd /var/www/carnaval            # the checkout
sudo systemctl disable --now dashboard
docker compose build
docker compose up -d
docker compose ps               # dashboard should become "healthy"
curl -s http://127.0.0.1/health
```

Keep existing passkeys by copying the database into the volume once, with the container stopped:

```bash
docker compose stop dashboard
docker run --rm --user root --entrypoint sh \
  -v carnaval_dashboard-data:/data -v /var/lib/carnaval-dashboard:/old:ro \
  carnaval-dashboard:local -c 'cp -a /old/. /data/ && chown -R dashboard: /data'
docker compose start dashboard
```

Logs: `docker compose logs -f dashboard`. Update: `git pull && docker compose up -d --build`.
Back to systemd: `docker compose down && sudo systemctl enable --now dashboard`.

nginx: use `python_dashboard/deploy/nginx.conf` as it is. It proxies to `127.0.0.1:5000` in
both installs, and the dashboard serves its own static files.

## 4. Optional: an API instance on linjack

Only if the Windows servers are not enough or not available. The image is Linux .NET 10.

```bash
sudo install -m 600 api/appsettings.json.sample /etc/carnaval/api.appsettings.json
sudoedit /etc/carnaval/api.appsettings.json
docker compose --profile api up -d --build
curl -s http://127.0.0.1:8080/api/health
```

Points that differ from the Windows install:

- **SQL login only.** Windows authentication (`Integrated Security`) does not work from the container.
- **Time zone.** Event start and end are compared with local time. `compose.yaml` sets
  `TZ=America/Argentina/Buenos_Aires`; keep it in line with the Windows servers.
- **Ticketek sync.** Leave `TicketApi:Sync` = `false` here if a Windows server already syncs,
  or tickets are merged twice.
- **Dashboard URL.** Set `Dashboard:Url` to `http://dashboard:5000`. The containers share a
  network, and nginx would refuse the API container's address on `/api/ticket-event`.
- **Logs.** The file log goes to the `carnaval_api-logs` volume, the console log to `docker compose logs api`.
- **Turnstiles.** To send a turnstile here, set `API_URL=http://192.168.40.244:8080` in its
  `/etc/molinete.env`. The port is published on every interface; set `API_PUBLISH` to narrow
  it, and open it in the firewall (`python_dashboard/deploy/firewall-nftables.sh`) for the
  device range only.
- **Idempotency** is per process: keep each turnstile on one API instance.

## What was checked

On a development machine, with throwaway config:

- both images build;
- both start non-root on a read-only filesystem;
- `/health` answers, and the dashboard container reports healthy;
- protected routes answer 401, and Scalar is not served in Production;
- the API returns health details with an API key;
- the dashboard refuses to start without its secrets.

Not checked: running on linjack itself, behind its nginx, or against the real SQL Server.
