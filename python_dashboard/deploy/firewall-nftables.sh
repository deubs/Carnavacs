#!/usr/bin/env bash
# Configure firewall using nftables for standalone systemd dashboard hosts.
# Do NOT use on k3s nodes (see deploy/k8s/README.md for k3s host firewall rules).
set -euo pipefail

echo "Configuring firewall with nftables..."

if ! command -v nft >/dev/null 2>&1; then
    echo "nftables not found. Installing..."
    sudo apt-get update && sudo apt-get install -y nftables
fi

# Atomic, idempotent table load: never locks out SSH mid-script and never clobbers other tables.
sudo tee /etc/nftables.d-carnaval-dashboard.conf >/dev/null <<'EOF'
table inet carnaval_dashboard
delete table inet carnaval_dashboard

table inet carnaval_dashboard {
    chain input {
        type filter hook input priority 0; policy drop;
        ct state established,related accept
        iif lo accept
        tcp dport 22 accept
        tcp dport { 80, 443 } accept
        # Port 5000 stays closed: the app listens on 127.0.0.1 and is reached through nginx only.
    }
    chain output {
        type filter hook output priority 0; policy accept;
    }
}
EOF

sudo nft -f /etc/nftables.d-carnaval-dashboard.conf
sudo systemctl enable nftables

echo "Firewall configured (table inet carnaval_dashboard)."
echo "To view rules: sudo nft list table inet carnaval_dashboard"
