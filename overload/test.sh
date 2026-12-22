#!/usr/bin/env bash
# Runs the lab's tests against a throwaway Toxiproxy. Extra arguments go to `dotnet test`
# (overload/test.sh --filter Facts). No lab stack needs to be up. page.md is mounted beside src/ for the page test.
# The SDK container is named `runner` so Toxiproxy (`toxi`) can reach apps hosted in the test process as runner:<port>.
set -euo pipefail
cd "$(dirname "$0")"
here=$PWD
net=lab-overload-test
cleanup() {
  docker rm -f toxi runner >/dev/null 2>&1 || true
  docker network rm "$net" >/dev/null 2>&1 || true
}
trap cleanup EXIT
cleanup
docker network create "$net" >/dev/null
docker volume inspect lab-overload-nuget >/dev/null 2>&1 || {
  docker volume create lab-overload-nuget >/dev/null
  docker run --rm -v lab-overload-nuget:/nuget alpine chown "$(id -u):$(id -g)" /nuget
}

docker run -d --name toxi --network "$net" -v "$here/toxiproxy:/config:ro" ghcr.io/shopify/toxiproxy:2.12.0 \
  -host=0.0.0.0 -config /config/toxiproxy.json >/dev/null
for _ in $(seq 30); do
  docker run --rm --network "$net" curlimages/curl -s -o /dev/null http://toxi:8474/version && break
  sleep 1
done

docker run --rm --name runner --network "$net" --user "$(id -u):$(id -g)" -e HOME=/tmp -e NUGET_PACKAGES=/nuget \
  -e TEST_TOXIPROXY=http://toxi:8474 \
  -v lab-overload-nuget:/nuget -v "$here/src:/src" -v "$here/page.md:/page.md:ro" -w /src mcr.microsoft.com/dotnet/sdk:10.0 \
  dotnet test Lab.sln "$@"
