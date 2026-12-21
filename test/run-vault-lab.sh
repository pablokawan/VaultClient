#!/bin/sh
set -eu
root=$(openssl rand -hex 32)
name=vaultclient-lab-$(openssl rand -hex 5)
here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
image=${VAULT_LAB_IMAGE:-hashicorp/vault:2.2.2}
# The instance is ephemeral, loopback-only, and uses exclusively generated fixtures.
docker run -d --rm --name "$name" -p 127.0.0.1::8200 \
  -e VAULT_DEV_LISTEN_ADDRESS=0.0.0.0:8200 -e "VAULT_DEV_ROOT_TOKEN_ID=$root" "$image" server -dev >/dev/null
trap 'docker rm -f "$name" >/dev/null 2>&1 || true' EXIT
address=http://$(docker port "$name" 8200/tcp)
for i in $(seq 1 30); do
  if curl -fsS "$address/v1/sys/health" >/dev/null 2>&1; then
    if [ "$#" -eq 0 ]; then
      VAULT_FIXTURE_ROOT="$root" "${DOTNET:-dotnet}" run --project "$here/VaultClient.Tests" -c Release -- "$address"
    else
      VAULT_FIXTURE_ROOT="$root" "$@" "$address"
    fi
    exit
  fi
  sleep 1
done
echo "Disposable Vault did not become ready." >&2
exit 1
