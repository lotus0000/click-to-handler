#!/usr/bin/env bash
# Proves a brand-new app following the documentation works end-to-end from the locally packed NuGet + npm packages.
set -euo pipefail
native_path() {
  if command -v cygpath > /dev/null 2>&1; then cygpath -m "$1"; else printf '%s\n' "$1"; fi
}
root="$(native_path "$(cd "$(dirname "$0")/../.." && pwd)")"
if [ -z "${DOTNET_ROOT:-}" ]; then
  dotnet_dir="$(dirname "$(readlink -f "$(command -v dotnet)")")"
  export DOTNET_ROOT="$(native_path "$dotnet_dir")"
fi

work="$(native_path "$(mktemp -d)")"
pids=()
stop_processes() {
  for p in "${pids[@]:-}"; do
    if [ -n "$p" ]; then
      kill "$p" 2>/dev/null || true
    fi
  done
  for p in "${pids[@]:-}"; do
    if [ -n "$p" ]; then
      wait "$p" 2>/dev/null || true
    fi
  done
  pids=()
}
cleanup() {
  stop_processes
  rm -rf "$work" 2>/dev/null || true
}
trap cleanup EXIT

if [ "${CLICK_TO_HANDLER_SKIP_PACK:-0}" != "1" ]; then
  "$root/scripts/pack-local.sh" > /dev/null
fi
version="$("$root/scripts/check-version.sh" --print)"

# Ensure tests/e2e has Playwright and chrome-headless-shell installed so we reuse them.
if [ ! -d "$root/tests/e2e/node_modules/@playwright/test" ]; then
  (cd "$root/tests/e2e" && npm ci --silent)
fi
(cd "$root/tests/e2e" && npx playwright install chromium-headless-shell > /dev/null)

export NUGET_PACKAGES="$work/nuget-cache"
cat > "$work/tool-nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="click-to-handler-local" value="$root/artifacts/nuget" />
  </packageSources>
</configuration>
EOF
dotnet tool install ClickToHandler --version "$version" --tool-path "$work/tool" --configfile "$work/tool-nuget.config" > /dev/null

mkdir -p "$work/app"
cp -R "$root/tests/new-app/api" "$work/app/api"
cp -R "$root/tests/new-app/web" "$work/app/web"

# Substitute the concrete package version into the copied .csproj and point NuGet at the local feed.
node -e '
const fs = require("node:fs");
const [file, ver] = process.argv.slice(1);
fs.writeFileSync(file, fs.readFileSync(file, "utf8").replace("$(ClickToHandlerVersion)", ver));
' "$work/app/api/NewApp.Api.csproj" "$version"

cat > "$work/app/api/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="click-to-handler-local" value="$root/artifacts/nuget" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="click-to-handler-local">
      <package pattern="ClickToHandler*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
EOF

dotnet build "$work/app/api/NewApp.Api.csproj" -c Debug --nologo -v q > /dev/null
node -e '
const fs = require("node:fs");
const path = require("node:path");
const [pkgsDir, feedDir] = process.argv.slice(1);
const norm = p => path.resolve(p).replace(/\\/g, "/").replace(/\/+$/, "").toLowerCase();
const expected = norm(feedDir);
const matches = fs.readdirSync(pkgsDir).filter(d => d.toLowerCase().startsWith("clicktohandler"));
if (matches.length === 0) { console.error("FAIL  no clicktohandler* packages restored"); process.exit(1); }
let checked = 0;
for (const pkg of matches) {
  for (const ver of fs.readdirSync(path.join(pkgsDir, pkg))) {
    const metaFile = path.join(pkgsDir, pkg, ver, ".nupkg.metadata");
    if (!fs.existsSync(metaFile)) continue;
    const meta = JSON.parse(fs.readFileSync(metaFile, "utf8"));
    if (norm(meta.source || "") !== expected) {
      console.error(`FAIL  ${pkg}/${ver} came from ${meta.source}, expected ${feedDir}`);
      process.exit(1);
    }
    checked++;
  }
}
if (checked === 0) { console.error("FAIL  no .nupkg.metadata files found for clicktohandler*"); process.exit(1); }
console.log(`PASS  all ${checked} clicktohandler* NuGet packages came from local feed`);
' "$NUGET_PACKAGES" "$root/artifacts/nuget"
(
  cd "$work/app/web"
  npm ci --silent
  npm install --no-audit --no-fund --silent --save-dev "$root/artifacts/npm/click-to-handler-$version.tgz"
  rm -rf node_modules/.vite
)

read -r collector_port api_port web_port < <(node -e '
const net = require("node:net");
const alloc = () => new Promise(res => {
  const s = net.createServer();
  s.listen(0, "127.0.0.1", () => { const p = s.address().port; s.close(() => res(String(p))); });
});
Promise.all([alloc(), alloc(), alloc()]).then(ps => console.log(ps.join(" ")));
')

(cd "$work/app" && exec "$work/tool/click-to-handler" --urls "http://127.0.0.1:$collector_port") > "$work/collector.log" 2>&1 &
pids+=($!)

ASPNETCORE_URLS="http://127.0.0.1:$api_port" \
ASPNETCORE_ENVIRONMENT=Development \
ClickToHandler__Endpoint="http://127.0.0.1:$collector_port/v1/traces" \
  dotnet run --no-build --project "$work/app/api/NewApp.Api.csproj" > "$work/api.log" 2>&1 &
pids+=($!)

(
  cd "$work/app/web"
  # Not through npx: on Linux it runs Vite below a shell, and stopping npx would leave Vite behind.
  API_URL="http://127.0.0.1:$api_port" \
  CLICK_TO_HANDLER_COLLECTOR="http://127.0.0.1:$collector_port" \
    exec node node_modules/vite/bin/vite.js --port "$web_port" --strictPort --host 127.0.0.1
) > "$work/web.log" 2>&1 &
pids+=($!)

wait_http() {
  local name="$1" url="$2" log="$3"
  for _ in $(seq 1 100); do
    if curl -sf "$url" > /dev/null 2>&1; then return 0; fi
    sleep 0.2
  done
  echo "FAIL  $name did not become ready at $url" >&2
  cat "$log" >&2 || true
  exit 1
}

wait_http "collector" "http://127.0.0.1:$collector_port/api/info" "$work/collector.log"
wait_http "web dev server" "http://127.0.0.1:$web_port/" "$work/web.log"
# API has only POST /api/greet; wait until TCP port accepts connections.
for _ in $(seq 1 100); do
  if curl -s -o /dev/null "http://127.0.0.1:$api_port/"; then break; fi
  sleep 0.2
done

if ! node "$root/tests/new-app/verify.mjs" "http://127.0.0.1:$web_port/" "http://127.0.0.1:$collector_port"; then
  echo "--- collector.log ---" >&2; cat "$work/collector.log" >&2 || true
  echo "--- api.log ---" >&2; cat "$work/api.log" >&2 || true
  echo "--- web.log ---" >&2; cat "$work/web.log" >&2 || true
  exit 1
fi

if grep -qE "optimized:.*click-to-handler/runtime" "$work/web.log"; then
  echo "FAIL  Vite lazily optimized click-to-handler/runtime on first page load:" >&2
  cat "$work/web.log" >&2
  exit 1
fi
echo "PASS  Vite pre-bundled click-to-handler/runtime with no first-load reload"

stop_processes
case "$(uname -s)" in
  MINGW*|MSYS*|CYGWIN*) ;;   # Git Bash cannot see the command lines of Windows programs.
  *)
    # Report only. Never stop processes that were found by searching: a wrong pattern matches everything on the machine.
    tag="$(basename "$work")"
    for _ in $(seq 1 25); do
      leftovers="$(pgrep -f -- "${tag:?}" | paste -sd, - || true)"
      [ -z "$leftovers" ] && break
      sleep 0.2
    done
    if [ -n "$leftovers" ]; then
      echo "FAIL  still running after the test:" >&2
      ps -o pid=,args= -p "$leftovers" >&2 || true
      exit 1
    fi
    echo "PASS  nothing keeps running after the test"
    ;;
esac
