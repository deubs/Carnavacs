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

if [ -n "$(git status --porcelain -- api python_dashboard deploy/k8s)" ]; then
    echo "Uncommitted or untracked changes in api/, python_dashboard/, or deploy/k8s/: commit first, the image tag is the commit." >&2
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

# Pre-flight: validate JSON syntax of API config and verify cluster reachability + node list.
python3 -m json.tool "$API_CONFIG" >/dev/null || { echo "Invalid JSON in $API_CONFIG" >&2; exit 1; }
cluster_nodes=$(kubectl get nodes -o jsonpath='{range .items[*]}{.metadata.name}{"\n"}{end}')
for cn in $cluster_nodes; do
    case " $NODES " in
        *" $cn "*) ;;
        *)
            echo "Cluster node '$cn' is not in NODES='$NODES'. Include every node or pods will hit ImagePullBackOff." >&2
            exit 1
            ;;
    esac
done

echo "== build $TAG"
$ENGINE build --platform linux/amd64 -t "carnaval-api:$TAG" api
$ENGINE build --platform linux/amd64 -t "carnaval-dashboard:$TAG" python_dashboard

echo "== load images into nodes (and prune old carnaval-* tags)"
tmp_tar=$(mktemp)
trap 'rm -f "$tmp_tar"' EXIT
$ENGINE save "carnaval-api:$TAG" "carnaval-dashboard:$TAG" | gzip -1 > "$tmp_tar"
for node in $NODES; do
    echo "-- $node"
    # As root (the venue nodes) without sudo, which may not be installed; otherwise through sudo.
    gzip -dc "$tmp_tar" | ssh "$node" '
        CTR="k3s ctr"
        [ "$(id -u)" = 0 ] || CTR="sudo k3s ctr"
        $CTR images import -
        for img in $($CTR images ls -q | grep -E "^docker\.io/library/carnaval-(api|dashboard):" | grep -v ":'"$TAG"'$" || true); do
            $CTR images rm "$img" >/dev/null 2>&1 || true
        done
    '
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
rendered=$(kubectl kustomize deploy/k8s \
    | sed -e "s#image: carnaval-api:local#image: carnaval-api:$TAG#" \
          -e "s#image: carnaval-dashboard:local#image: carnaval-dashboard:$TAG#" \
          -e "s#API_CONFIG_HASH#$api_hash#" \
          -e "s#DASHBOARD_CONFIG_HASH#$dash_hash#")
if printf '%s\n' "$rendered" | grep -qE 'carnaval-(api|dashboard):local|API_CONFIG_HASH|DASHBOARD_CONFIG_HASH'; then
    echo "Manifest substitution failed: placeholder remained in rendered YAML." >&2
    exit 1
fi
printf '%s\n' "$rendered" | kubectl apply -f -

echo "== wait"
kubectl -n "$NS" rollout status deployment/api --timeout=180s
kubectl -n "$NS" rollout status deployment/dashboard --timeout=180s
kubectl -n "$NS" get pods -o wide
kubectl -n "$NS" get svc api dashboard
