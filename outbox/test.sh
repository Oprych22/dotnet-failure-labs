#!/usr/bin/env bash
# Runs the lab's tests against a throwaway Postgres and ElasticMQ. Extra arguments go to `dotnet test`
# (outbox/test.sh --filter Bank). No lab stack needs to be up. page.md is mounted beside src/ for the page test.
set -euo pipefail
cd "$(dirname "$0")"
here=$PWD
net=lab-outbox-test
cleanup() {
  docker rm -f pg sqs >/dev/null 2>&1 || true
  docker network rm "$net" >/dev/null 2>&1 || true
}
trap cleanup EXIT
cleanup
docker network create "$net" >/dev/null
docker volume inspect lab-outbox-nuget >/dev/null 2>&1 || {
  docker volume create lab-outbox-nuget >/dev/null
  docker run --rm -v lab-outbox-nuget:/nuget alpine chown "$(id -u):$(id -g)" /nuget
}

docker run -d --name pg --network "$net" --tmpfs /var/lib/postgresql/data \
  -e POSTGRES_PASSWORD=test postgres:17 >/dev/null
docker run -d --name sqs --network "$net" -v "$here/elasticmq/elasticmq.conf:/opt/elasticmq.conf:ro" \
  softwaremill/elasticmq-native:1.7.1 >/dev/null

for _ in $(seq 60); do
  docker exec pg pg_isready -U postgres -h 127.0.0.1 >/dev/null 2>&1 && break
  sleep 1
done
for _ in $(seq 60); do
  docker run --rm --network "$net" curlimages/curl -s -o /dev/null "http://sqs:9324/?Action=ListQueues" && break
  sleep 1
done

docker run --rm --network "$net" --user "$(id -u):$(id -g)" -e HOME=/tmp -e NUGET_PACKAGES=/nuget \
  -e "TEST_PG=Host=pg;Username=postgres;Password=test" -e TEST_SQS=http://sqs:9324 \
  -v lab-outbox-nuget:/nuget -v "$here/src:/src" -v "$here/page.md:/page.md:ro" -w /src mcr.microsoft.com/dotnet/sdk:10.0 \
  dotnet test Lab.sln "$@"
