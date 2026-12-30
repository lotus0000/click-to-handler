#!/usr/bin/env bash
# Installs the click-to-handler tool from the local feed into a temp folder, starts it, and checks it answers on loopback only.
set -euo pipefail
native_path() {
  if command -v cygpath > /dev/null 2>&1; then cygpath -m "$1"; else printf '%s\n' "$1"; fi
}
root="$(native_path "$(cd "$(dirname "$0")/.." && pwd)")"
work="$(native_path "$(mktemp -d)")"
cleanup() {
  kill "${pid:-}" "${pid2:-}" 2>/dev/null || true
  wait "${pid:-}" "${pid2:-}" 2>/dev/null || true
  rm -rf "$work" 2>/dev/null || true
}
trap cleanup EXIT

if [ "${CLICK_TO_HANDLER_SKIP_PACK:-0}" != "1" ]; then
  "$root/scripts/pack-local.sh" > /dev/null
fi
version="$("$root/scripts/check-version.sh" --print)"
export NUGET_PACKAGES="$work/packages"
# dotnet tools find the runtime through DOTNET_ROOT when .NET is a per-user install (e.g. ~/.dotnet).
if [ -z "${DOTNET_ROOT:-}" ]; then
  dotnet_dir="$(dirname "$(readlink -f "$(command -v dotnet)")")"
  export DOTNET_ROOT="$(native_path "$dotnet_dir")"
fi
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

free_port() {
  node -e 'import("node:net").then((n) => { const s = n.createServer(); s.listen(0, "127.0.0.1", () => { console.log(String(s.address().port)); s.close(); }); })'
}

port=$(free_port)
"$work/tool/click-to-handler" --urls "http://127.0.0.1:$port" --source-root "$root" > "$work/run.log" 2>&1 &
pid=$!
for _ in $(seq 1 50); do curl -sf "http://127.0.0.1:$port/api/info" > "$work/info.json" && break; sleep 0.2; done

failed=0
check() { if eval "$2"; then echo "PASS  $1"; else echo "FAIL  $1"; failed=1; fi; }
check "tool answers api/info"                  'grep -q "\"version\":\"$version\"" "$work/info.json"'
check "startup prints viewer and source in two plain lines" \
  '[ "$(wc -l < "$work/run.log" | tr -d " ")" = 2 ] && grep -q "^Viewer: http://127.0.0.1:$port/$" "$work/run.log" && grep -q "^Source: " "$work/run.log" && ! grep -qi "Microsoft\.Hosting\|Now listening" "$work/run.log"'
set +e; "$work/tool/click-to-handler" --urls "http://127.0.0.1:$port" > "$work/taken.log" 2>&1; taken=$?; set -e
check "port in use exits 2 with one sentence naming --urls and no stack trace" \
  '[ "$taken" = 2 ] && [ "$(wc -l < "$work/taken.log" | tr -d " ")" = 1 ] && grep -q "already in use" "$work/taken.log" && grep -q -- "--urls" "$work/taken.log" && ! grep -q "Exception\|   at " "$work/taken.log"'
set +e; "$work/tool/click-to-handler" --help > "$work/help.log" 2>&1; help_rc=$?; set -e
check "--help exits 0 and documents options"   '[ "$help_rc" = 0 ] && grep -q -- "--urls" "$work/help.log" && grep -q -- "--source-root" "$work/help.log"'
set +e; "$work/tool/click-to-handler" --version > "$work/version.log" 2>&1; ver_rc=$?; set -e
check "--version exits 0 and prints version"   '[ "$ver_rc" = 0 ] && grep -q "$version" "$work/version.log"'
set +e; "$work/tool/click-to-handler" --port 5000 > "$work/unknown.log" 2>&1; unk_rc=$?; set -e
check "unknown option exits 2 with guidance"   '[ "$unk_rc" = 2 ] && grep -q "unknown option '\''--port'\''" "$work/unknown.log" && grep -q -- "--help" "$work/unknown.log"'
set +e; "$work/tool/click-to-handler" --urls "http://0.0.0.0:$port" > "$work/refuse.log" 2>&1; refused=$?; set -e
check "tool refuses a non-loopback address with exit code 2"  '[ "$refused" = 2 ] && grep -q "^click-to-handler: .*loopback" "$work/refuse.log"'
check "the refusal is a message, not a crash"                 '! grep -q "Unhandled exception" "$work/refuse.log"'
curl -sf "http://127.0.0.1:$port/" > "$work/index.html" || true
asset=$(grep -o 'assets/[^"]*\.js' "$work/index.html" | head -1 || true)
check "tool serves the built viewer"            'grep -q "<div id=\"root\">" "$work/index.html"'
check "viewer assets load relative to the page" '[ -n "$asset" ] && curl -sf "http://127.0.0.1:$port/$asset" > /dev/null'
check "the package contains server.json with the tool's version" \
  'grep -q "\"version\": \"$version\"" "$work/tool/.store/clicktohandler/$version/clicktohandler/$version/.mcp/server.json"'
check "an agent can talk to the installed tool over MCP" \
  'node "$root/scripts/verify-mcp.mjs" "$work/tool/click-to-handler" "$version" "$(free_port)"'

port2=$(free_port)
"$work/tool/click-to-handler" --urls "http://127.0.0.1:$port2" --public-url "http://127.0.0.1:$port2/absproxy/$port2/" > "$work/run2.log" 2>&1 &
pid2=$!
for _ in $(seq 1 50); do curl -sf "http://127.0.0.1:$port2/absproxy/$port2/api/info" > /dev/null && break; sleep 0.2; done
check "viewer works under a path base" \
  'curl -sf "http://127.0.0.1:$port2/absproxy/$port2/" | grep -q "<div id=\"root\">" && curl -sf "http://127.0.0.1:$port2/absproxy/$port2/$asset" > /dev/null'
exit $failed
