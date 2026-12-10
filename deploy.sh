#!/usr/bin/env bash
# Builds the API on this laptop, copies it to the server, restarts it, and checks it answers.
# Usage: ./deploy.sh [ssh-host]   (default: imp-server, from your ~/.ssh/config)
# Database changes are made by hand before running this. See "Deploying to the server" in README.md.
set -euo pipefail
HOST="${1:-imp-server}"
cd "$(dirname "$0")"

# Deploy only a clean main that matches GitHub
[[ "$(git branch --show-current)" == "main" ]] || { echo "Switch to main first." >&2; exit 1; }
[[ -z "$(git status --porcelain)" ]] || { echo "Commit or stash your changes first." >&2; exit 1; }
git fetch -q
[[ "$(git rev-parse HEAD)" == "$(git rev-parse origin/main)" ]] || { echo "Pull main first." >&2; exit 1; }

OUT="$(mktemp -d)"
trap 'rm -rf "$OUT"' EXIT

dotnet test
# Self-contained: the .NET runtime is bundled in, since the server has no .NET installed.
dotnet publish Imp.Api -c Release -r linux-x64 --self-contained -o "$OUT"

# --delete removes files the new build no longer has. The exclude keeps the server's logs folder.
rsync -rltv --delete --exclude 'logs/' --rsync-path="sudo rsync" "$OUT"/ "$HOST":/opt/imp/api/

ssh "$HOST" 'bash -s' <<'EOF'
set -e
sudo systemctl restart imp-api
for i in $(seq 1 20); do
  if curl -fs http://127.0.0.1:5000/api/health/database; then echo; exit 0; fi
  sleep 1
done
echo "The API did not answer. Check: sudo journalctl -u imp-api -n 50 --no-pager" >&2
exit 1
EOF

echo "Deployed $(git rev-parse --short HEAD) to $HOST."
