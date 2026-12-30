#!/usr/bin/env bash
# End-to-end tests with real processes: Postgres in Docker (the sample's database only), the collector, both samples,
# the sample web app and Chromium. Extra arguments go to Playwright (e.g. --grep "Create Order").
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
export DOTNET_ROOT="${DOTNET_ROOT:-$(dirname "$(readlink -f "$(command -v dotnet)")")}"

db=click-to-handler-e2e-db
docker rm -f "$db" > /dev/null 2>&1 || true
docker run -d --rm --name "$db" -p 127.0.0.1:55434:5432 \
  -e POSTGRES_USER=click_to_handler -e POSTGRES_PASSWORD=click-to-handler-e2e -e POSTGRES_DB=click_to_handler_e2e postgres:18 > /dev/null
trap 'docker stop "$db" > /dev/null 2>&1 || true' EXIT
ready=0
for _ in $(seq 1 120); do
  if docker exec "$db" psql -U click_to_handler -d click_to_handler_e2e -c 'select 1' > /dev/null 2>&1; then
    ready=1
    break
  fi
  sleep 0.5
done
if [ "$ready" != 1 ]; then
  echo "e2e: Postgres did not become ready on port 55434" >&2
  exit 1
fi

"$root/scripts/build-viewer.sh" > /dev/null
(cd "$root/src/web" && npm ci --silent && npm run build --silent)
(cd "$root/samples/MinimalApiSample.Web" && npm ci --silent)
cd "$root/tests/e2e"
npm ci --silent
npx playwright install chromium-headless-shell > /dev/null
rm -rf .recorder
npx playwright test "$@"
