#!/usr/bin/env bash
# Build the two images, load them into every k3s node, refresh the secrets and roll out.
#
#   KUBECONFIG=~/.kube/carnaval.yaml NODES="linjack negro" deploy/k8s/deploy.sh
#
# Images are never pushed to a registry (they would be public like the repository): they are
# streamed over ssh into each node's containerd. Needs: docker (or podman) here, ssh as root (or with sudo) on
# the nodes, kubectl pointing at the cluster.
#
# Secrets come from files outside the repository (same files the systemd install uses):
#   /etc/carnaval/api.appsettings.json   -> Secret api-config      (key appsettings.json)
#   /etc/carnaval/dashboard.env          -> Secret dashboard-env   (env vars)
set -euo pipefail

cd "$(dirname "$0")/../.."
NODES=${NODES:?set NODES to the ssh names of the k3s nodes, e.g. NODES="linjack negro"}
API_CONFIG=${API_CONFIG:-/etc/carnaval/api.appsettings.json}
DASHBOARD_ENV=${DASHBOARD_ENV:-/etc/carnaval/dashboard.env}
NS=carnaval
ENGINE=${ENGINE:-docker}

if ! git diff --quiet HEAD -- api python_dashboard; then
    echo "Uncommitted changes in api/ or python_dashboard/: commit first, the image tag is the commit." >&2
    exit 1
fi
TAG=$(git rev-parse --short=12 HEAD)

# kubectl must point at the venue cluster: a default ~/.kube/config may belong to another cluster.
# API_SERVER lists the accepted addresses (space-separated), e.g. the LAN one and linjack's tailnet
# one when deploying from outside the venue (the k3s server needs --tls-san for the latter).
API_SERVER=${API_SERVER:-https://192.168.40.244:6443}
current=$(kubectl config view --minify -o jsonpath='{.clusters[0].cluster.server}' 2>/dev/null || true)
case " $API_SERVER " in
    *" $current "*) [ -n "$current" ] ;;
    *) false ;;
esac || {
    echo "kubectl points at '${current:-nothing}', not one of: $API_SERVER." >&2
    echo "Use the venue kubeconfig: KUBECONFIG=~/.kube/carnaval.yaml $0 (or set API_SERVER)." >&2
    exit 1
}

for f in "$API_CONFIG" "$DASHBOARD_ENV"; do
    [ -r "$f" ] || { echo "Missing $f (see api/appsettings.json.sample, python_dashboard/.env.example)" >&2; exit 1; }
done

echo "== build $TAG"
$ENGINE build -t "carnaval-api:$TAG" api
$ENGINE build -t "carnaval-dashboard:$TAG" python_dashboard

echo "== load images into nodes"
for node in $NODES; do
    echo "-- $node"
    # As root (the venue nodes) without sudo, which may not be installed; otherwise through sudo.
    $ENGINE save "carnaval-api:$TAG" "carnaval-dashboard:$TAG" \
        | ssh "$node" 'if [ "$(id -u)" = 0 ]; then k3s ctr images import -; else sudo k3s ctr images import -; fi'
done

echo "== namespace and secrets"
kubectl apply -f deploy/k8s/namespace.yaml
kubectl -n "$NS" create secret generic api-config --from-file=appsettings.json="$API_CONFIG" \
    --dry-run=client -o yaml | kubectl apply -f -
kubectl -n "$NS" create secret generic dashboard-env --from-env-file="$DASHBOARD_ENV" \
    --dry-run=client -o yaml | kubectl apply -f -
api_hash=$(sha256sum "$API_CONFIG" | cut -c1-16)
dash_hash=$(sha256sum "$DASHBOARD_ENV" | cut -c1-16)

echo "== apply"
# One apply with the final image tags and config hashes (a changed secret restarts its pods).
kubectl kustomize deploy/k8s \
    | sed -e "s#image: carnaval-api:local#image: carnaval-api:$TAG#" \
          -e "s#image: carnaval-dashboard:local#image: carnaval-dashboard:$TAG#" \
          -e "s#API_CONFIG_HASH#$api_hash#" \
          -e "s#DASHBOARD_CONFIG_HASH#$dash_hash#" \
    | kubectl apply -f -

echo "== wait"
kubectl -n "$NS" rollout status deployment/api --timeout=180s
kubectl -n "$NS" rollout status deployment/dashboard --timeout=180s
kubectl -n "$NS" get pods -o wide
kubectl -n "$NS" get svc api dashboard
