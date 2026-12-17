# Dashboard Deployment

Server: 192.168.40.244 (Debian, nginx)

## Architecture

```
client -> nginx (:80) -> eventlet (:5000) -> Flask+SocketIO
```

Flask-SocketIO auto-detects eventlet and uses its production WSGI server.

## First-time setup

```bash
sudo mkdir -p /etc/carnaval
sudo cp python_dashboard/.env.example /etc/carnaval/dashboard.env
sudo chown root:www-data /etc/carnaval/dashboard.env && sudo chmod 640 /etc/carnaval/dashboard.env
sudo nano /etc/carnaval/dashboard.env      # fill the four required secrets
```

The four secrets must match the other components:

| Variable | Must equal |
|---|---|
| `CARNAVAL_API_KEY` | `ApiKeys:dashboard` in the API `appsettings.json` |
| `API_EVENT_KEY` | `Dashboard:EventKey` in the API `appsettings.json` |
| `DEVICE_API_KEY` | `DASHBOARD_DEVICE_KEY` in `/etc/molinete.env` on every turnstile |
| `FLASK_SECRET_KEY` | nothing else; changing it logs everyone out |

## Tests

```bash
python3 -m venv .venv && .venv/bin/pip install -r python_dashboard/requirements-dev.txt
.venv/bin/python -m pytest python_dashboard/tests
```

## Deploy

SSH into the server and run:

```bash
cd /var/www/carnaval
bash python_dashboard/deploy/deploy.sh
```

This pulls from git, installs dependencies, updates the systemd service, and restarts.

## Manual Commands

```bash
# Status
sudo systemctl status dashboard

# Restart
sudo systemctl restart dashboard

# Logs (follow)
sudo journalctl -u dashboard -f

# Recent logs
sudo journalctl -u dashboard -n 50

# Test endpoint
curl http://localhost:5000/health
```

## Nginx

```bash
sudo nginx -t                    # test config
sudo systemctl reload nginx      # reload
```

Config: `/etc/nginx/sites-available/dashboard`

## Files

| File | Purpose |
|------|---------|
| `deploy.sh` | On-server deploy script |
| `dashboard.service` | systemd unit (eventlet) |
| `nginx.conf` | nginx reverse proxy config |
| `firewall-nftables.sh` | nftables firewall rules |

## Alternatives and options

- **Docker** instead of this systemd unit: `docs/DOCKER.md` (same env file, same nginx config).
- **Turnstile and server lists** without editing code: copy `site.example.json` to
  `/etc/carnaval/site.json`, edit, and set `DASHBOARD_SITE_FILE=/etc/carnaval/site.json`.
