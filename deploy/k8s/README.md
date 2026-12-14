# Kubernetes install (season 2027)

The API and the dashboard run on a two-node k3s cluster at the venue. SQL Server stays where it is.

```
                    venue LAN 192.168.40.0/24
 turnstiles .201-.222 ──► API VIP .110:80 ──┐           (MetalLB, L2)
 operators (browser)  ──► dashboard VIP .111:80 ─┐
                                                 │
   ┌──────────── linjack .244 ─────────────┐  ┌──┴─────── pc101 .101 ────────────┐
   │ k3s server (control plane)            │  │ k3s agent  (Debian, reinstalled) │
   │ api pod                               │  │ api pod                          │
   │ dashboard pod (api + nginx sidecar)*  │  │ (dashboard moves here if needed)*│
   └───────────────────────────────────────┘  └──────────────────────────────────┘
                       │  SQL (1433)                        │
                       └──────────► pc100 .100  Windows, SQL Server "Carnaval" (unchanged)
                       └──────────► Ticketek integration API (internet, HTTPS)
```

\* The dashboard keeps its passkey database on a `local-path` volume, which lives on one node. If
that node dies the dashboard cannot start elsewhere until it comes back (or the PVC is deleted, which
loses registered passkeys; password login keeps working). Turnstiles do not need the dashboard to
validate tickets.

## What "balanced" means here

- Two API replicas, one per node (`topologySpreadConstraints`), a `PodDisruptionBudget` of 1.
- Turnstiles call one virtual IP. MetalLB (L2) announces it from a node that has a **ready**
  replica; with `externalTrafficPolicy: Local` that node serves it and the turnstile's real address
  reaches the API (devices are identified by it).
- A replica is ready only while SQL Server answers (`/api/Health/ready`). A failed replica or node
  is taken out within seconds and the VIP moves to the other node.
- Ticket burn is atomic in SQL Server, so both replicas can validate at the same time. The Ticketek
  sync runs in every replica but only one does a round at a time (`sp_getapplock`).
- `X-Request-Id` retries are deduplicated in the memory of a replica; `sessionAffinity: ClientIP`
  keeps each turnstile on one replica.

Load is small (20 turnstiles); the second node is there for failover, not throughput.

## Decisions to confirm before installing

| | Question | Assumed |
|---|---|---|
| 1 | Is pc101 the box that only ran Quentro, and can it be wiped? **Back up anything on it first** (Quentro data, IIS site, `appsettings.json`). | yes |
| 2 | Are `192.168.40.110` and `.111` free (outside DHCP, no device)? | yes, edit `metallb-pool.yaml`, `api.yaml`, `dashboard.yaml` otherwise |
| 3 | (2026-12-08: pc100 answers on TCP 1433 from linjack, so the instance listens on a fixed port; TCP 1434/22/8080 closed. pc101 answered nothing — off or filtered.) Does pc100's SQL Server accept TCP from the nodes? A named instance (`SQL2012`) needs a **fixed TCP port** (SQL Server Configuration Manager → TCP/IP → IPAll) and a firewall rule for it. | port 1433 |
| 4 | linjack, **verified 2026-12-08** (read-only survey): Debian 13 (kernel 6.12), 16 threads, 15.5 GiB RAM (~8 GiB available), swap 14.9 GB, TZ Buenos Aires + NTP synced, LAN on bridge `br0` .244. Listening: only 80/443 (Caddy in Docker); 6443/10250 free; no k3s/kubectl. **`/var` lives in `/` with 8.5 GB free**: disks **verified 2026-12-08**: the only VG (`linjack`, 689 GB on md0 SSD RAID1 + md1 RAID1) has **VFree 0**; no free disk or partition. `/srv/dbs` is a 30 GB LV on md0 (SSD RAID1), ~2 GB used per homelab docs; `/mnt/backups` is sdc4, 238 GB, no RAID, receives restic backups. Don't put k3s on `/` (kubelet evicts pods near 90% full, `/` is shared with Docker). **Plan:** k3s data on `/srv/dbs` (RAID1, no repartitioning): `mkdir -p /srv/dbs/rancher /var/lib/rancher && echo '/srv/dbs/rancher /var/lib/rancher none bind 0 0' >> /etc/fstab && mount /var/lib/rancher` before installing k3s. Watch `/srv/dbs` usage (homelab databases share it). Docker stays (Caddy); it shares iptables with k3s — check pod traffic between nodes after the agent joins. | partly verified |
| 5 | **Can a Linux client log in to pc100's SQL Server 2012?** **Fixed 2026-12-09**: TLS handshake from linjack now succeeds (SP4-GDR 11.0.7493.4 + an RSA 2048/SHA-256 certificate for the instance, CN=SERVER1, SAN 192.168.40.100; done by the infrastructure owner). Before: **2026-12-08 NO** — `SSL routines::unsupported protocol` (the server offers only TLS 1.0/1.1). pc100 (checked 2026-12-08 on the machine): physical server (`@@VERSION` says "Hypervisor": probably the Hyper-V role), Windows Server 2012 R2 (TLS 1.2 on by default), SQL Server 2012 **SP2** Enterprise 11.0.5058, instance `MSSQL$SQL2012`, databases Carnaval (574 MB, SIMPLE) and Demo. Fix on pc100 before going on: full backup copied off pc100, then **SP4** (KB4018073, 11.0.7001) + the last SP4 GDR security update, restart, repeat the test. If the next error is `ee key too small` or `ca md too weak`, the instance's self-generated certificate is too weak for OpenSSL 3: install a 2048-bit SHA-256 certificate for the instance (SQL Server Configuration Manager → Protocols → Certificate). Check and fix with `deploy/windows/pc100-tls12.ps1` (run on pc100; `-Apply` enables TLS 1.2 in Schannel; SP4 is installed by hand). Do not lower OpenSSL's minimum protocol in the API image to work around it. Even with `Encrypt=false` the login handshake uses TLS; .NET on Linux (OpenSSL 3) refuses TLS 1.0/1.1. SQL Server 2012 needs SP4 + the TLS 1.2 update. Test **before wiping anything**: from linjack, `docker run --rm -it --entrypoint /opt/mssql-tools18/bin/sqlcmd mcr.microsoft.com/mssql/server:2022-latest -C -S 192.168.40.100,1433 -U <login> -Q "SELECT @@VERSION"`, then `docker rmi mcr.microsoft.com/mssql/server:2022-latest` (~1.6 GB on `/`). There is no `mssql-tools18` image; the old `mssql-tools` image ships OpenSSL 1.x and would accept TLS 1.0, hiding the problem. | fixed; login with the API's SQL account still to confirm |

## 1. Prepare pc101 (Debian 13)

1. Install Debian 13 "trixie", minimal + SSH server. Static IP `192.168.40.101/24`, gateway and DNS of the LAN.
2. `timedatectl set-timezone America/Argentina/Buenos_Aires` and enable NTP (`systemd-timesyncd`). Same on linjack.
   The API compares event times with local time; node clocks must agree.
3. Disable swap (`swapoff -a`, remove it from `/etc/fstab`).
4. Firewall between the nodes (both directions unless noted): 6443/tcp to linjack (Kubernetes API),
   10250/tcp (kubelet), 8472/udp (flannel VXLAN), 7946/tcp+udp (MetalLB memberlist). From the
   turnstiles and operators: the VIPs `.110:80` and `.111:80`. From the nodes: pc100 `1433/tcp` (Windows
   firewall on pc100 must allow both node IPs) and HTTPS to the internet (Ticketek; get.k3s.io and GitHub at install).
   A host firewall with a drop policy (linjack has nftables) also needs: **input** from the pod network
   `10.42.0.0/16` (pods reach the API server through `10.43.0.1` → `:6443`; without it MetalLB, CoreDNS and
   metrics-server crash-loop) and, if there is a **forward** chain with drop policy, accept
   `ct state established,related`, `ip saddr 10.42.0.0/16` and `ip daddr 10.42.0.0/16` (VIP traffic is DNATed
   to local pods; pods reach SQL and Ticketek; pod-to-pod across nodes). Each nftables table decides on its own.
5. SSH from the deploy workstation to both nodes as root or a user with passwordless sudo
   (`deploy.sh` streams the images with `ssh <node> sudo k3s ctr images import -`).

## 2. k3s

On **linjack** (control plane). Traefik and the built-in ServiceLB are disabled: MetalLB provides the VIPs and nginx runs inside the dashboard pod.

```bash
curl -sfL https://get.k3s.io | INSTALL_K3S_CHANNEL=stable sh -s - server \
  --node-ip 192.168.40.244 --flannel-iface br0 --disable traefik --disable servicelb \
  --write-kubeconfig-mode 0600 --secrets-encryption
sudo cat /var/lib/rancher/k3s/server/node-token     # needed for the agent
```

If linjack still runs the old systemd dashboard and nginx, stop them **after** the cluster is serving
(`sudo systemctl disable --now dashboard nginx`), so ports and devices are not split between two dashboards.

`--flannel-iface` pins pod traffic to the LAN: both nodes also have Docker bridges and Tailscale.

On **pc101** (agent; its hostname and ssh name are now `negro`; LAN address on bridge `br0` over `eno2`, static, because negro also hosts a KVM VM and the SQL standby). Install it after the RAM upgrade and the bridge:

```bash
curl -sfL https://get.k3s.io | INSTALL_K3S_CHANNEL=stable \
  K3S_URL=https://192.168.40.244:6443 K3S_TOKEN=<node-token> sh -s - agent --node-ip 192.168.40.101 --flannel-iface br0
```

Check: `sudo k3s kubectl get nodes -o wide` shows both `Ready`.

## 3. MetalLB

Pin the current release from https://github.com/metallb/metallb/releases (written against v0.15.x):

```bash
METALLB=v0.15.2
kubectl apply -f https://raw.githubusercontent.com/metallb/metallb/$METALLB/config/manifests/metallb-native.yaml
kubectl -n metallb-system wait --for=condition=ready pod -l app=metallb --timeout=120s
kubectl apply -f deploy/k8s/metallb-pool.yaml
```

## 4. Configuration (outside the repository)

On the machine you deploy from:

- `/etc/carnaval/api.appsettings.json` from `api/appsettings.json.sample`. For the cluster:
  - `ConnectionStrings:Carnaval`: `Server=192.168.40.100,1433;Database=Carnaval;User Id=...;Password=...;Encrypt=true;TrustServerCertificate=true` (the whole session is encrypted; to also verify the server, trust the instance's exported certificate instead)
    (SQL login; the instance name is not used once the port is fixed).
  - `Dashboard:Url`: `http://dashboard-internal.carnaval.svc`
  - `TicketApi`: `Enabled` true, `Sync` true, `BaseUrl`, `ApiKey` (from Ticketek).
  - `QuentroApi:Enabled`: false.
  - `Persist`: **true** (false is a dry run: nothing is burned).
- `/etc/carnaval/dashboard.env` from `python_dashboard/.env.example` (the pod overrides `CARNAVAL_API_URL`,
  bind address, data dir and site file). Device and server list: `deploy/k8s/site.json`.

SQL logins: the API's login needs only `db_datareader` + `db_datawriter` on Carnaval (`sp_getapplock` is
public). Run the migration with an admin login.

Database, once per season (idempotent): `scripts/Migrations/2027-01-ticketek-validation.sql` on pc100, then make sure
every night in `Eventos` has `ShowName` equal to Ticketek's show name.

## 5. Deploy

Get the cluster's kubeconfig into its own file (never merge it into `~/.kube/config`, which may
belong to another cluster), with the server address changed from 127.0.0.1 to linjack:

```bash
ssh root@linjack cat /etc/rancher/k3s/k3s.yaml | sed 's#https://127.0.0.1:6443#https://192.168.40.244:6443#' > ~/.kube/carnaval.yaml
chmod 600 ~/.kube/carnaval.yaml
KUBECONFIG=~/.kube/carnaval.yaml NODES="linjack negro" deploy/k8s/deploy.sh
```

`deploy.sh` refuses to run unless kubectl points at `https://192.168.40.244:6443`. From outside the venue
(over the tailnet) install the server with `--tls-san <linjack's tailnet address>`, put that address in the
kubeconfig and run with `API_SERVER="https://192.168.40.244:6443 https://<tailnet address>:6443"`. Nodes are
reached as root without sudo (or through sudo for another user).
Until pc101 joins, use `NODES=linjack`: both API replicas run on linjack (no node failover yet); when the agent
joins, `kubectl -n carnaval rollout restart deployment/api` spreads them. The API pods stay not-ready
(503) until SQL Server accepts the login (question 5) and the 2027 migration is applied.

It builds both images tagged with the commit, streams them into each node's containerd over ssh
(nothing is pushed to a registry), creates/updates the two secrets, applies the manifests and waits.

## 6. Turnstiles

In each `/etc/molinete.env`:

```
API_URL=http://192.168.40.110
DASHBOARD_URL=http://192.168.40.111
```

then `sudo systemctl restart molinete`. The LAN check follows `API_URL`.

## 7. Before each night

The nodes also run other homelab services. On event nights stop the heavy ones on both nodes (game
servers, photo indexing/ML, any CPU-bound batch job): idle-priority CPU still competes for memory,
memory bandwidth and caches, and `kubectl top nodes` is meaningless while they run (use `kubectl top pods`).

```bash
kubectl -n carnaval get pods -o wide                 # 2 api (one per node) + 1 dashboard, all Ready
curl -s http://192.168.40.110/api/Health/ready       # {"status":"ready"}
curl -s -H "X-API-Key: <dashboard key>" http://192.168.40.110/api/Health | jq .result.ticketek
                                                     # showName = tonight, lastSuccessUtc recent, lastError null
```

**Failover drill (once, before opening night):** with a turnstile scanning test codes, power off the
node holding the API VIP (`kubectl -n metallb-system logs -l component=speaker | grep announcing`
tells which). Scans must resume on the other node within ~10–30 s.
Measured on a 2-node k3s test cluster (k3d, MetalLB v0.15.2, 2026-12-08), scanning every 0.5 s:
clean shutdown of the node holding the VIP (even the control plane) → no failed scan, longest pause
1.4 s; hard kill → 7 scans failed ("FALLA DE SISTEMA", gate closed) for ~8 s, then all OK on the
other node; the killed node's replica was recreated when it came back. The dashboard stayed down
while its node was off (local volume), as expected. Power it back on and check both
replicas are Ready again. Repeat with the other node. The control plane runs only on linjack:
with linjack down the pc101 replica keeps serving, but nothing can be rescheduled until linjack returns.

## Fallback

The previous Windows install of the API (IIS on pc100) can stay installed but stopped. If the cluster
fails on a night, start it and point the turnstiles' `API_URL` back to `http://192.168.40.100`.
