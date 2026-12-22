#!/usr/bin/env bash
# Writes outbox/.env from .env.example, one random value per name. Leaves an existing .env alone.
set -euo pipefail
cd "$(dirname "$0")"
if [[ -e .env ]]; then
  echo ".env already exists; leaving it alone"
  exit 0
fi
umask 077
while IFS= read -r line; do
  [[ $line =~ ^([A-Z0-9_]+)=$ ]] || continue
  echo "${BASH_REMATCH[1]}=$(openssl rand -hex 16)"
done < .env.example > .env
echo "wrote $(pwd)/.env"
