#!/usr/bin/env bash
# Proves a target app's Release build contains no click-to-handler code or packages only it depends on,
# and keeps the app's own OpenTelemetry. Debug is checked too, so a broken fixture cannot pass silently.
set -euo pipefail
native_path() {
  if command -v cygpath > /dev/null 2>&1; then cygpath -m "$1"; else printf '%s\n' "$1"; fi
}
root="$(native_path "$(cd "$(dirname "$0")/.." && pwd)")"
work="$(native_path "$(mktemp -d)")"
trap 'rm -rf "$work" 2>/dev/null || true' EXIT

"$root/scripts/pack-local.sh" > /dev/null
export NUGET_PACKAGES="$work/packages"   # never reuse a stale cached 0.2.0
fixture="$root/tests/release-fixture/ReleaseFixtureApp.csproj"
for configuration in Debug Release; do
  dotnet publish "$fixture" -c "$configuration" -o "$work/$configuration" --nologo -v q > /dev/null
done

failed=0
check() {
  if eval "$2"; then echo "PASS  $1"; else echo "FAIL  $1"; failed=1; fi
}
check "Debug contains ClickToHandler.AspNetCore.dll"              '[ -f "$work/Debug/ClickToHandler.AspNetCore.dll" ]'
check "Release has no click-to-handler assemblies"                   '! ls "$work/Release" | grep -qi clicktohandler'
# Exact names, not "click-to-handler": the build path itself (…/click-to-handler/…) is embedded in every assembly's PDB entry.
check "Release deps.json never mentions click-to-handler packages"   '! grep -q "ClickToHandler\." "$work/Release/ReleaseFixtureApp.deps.json"'
check "Release app assembly has no click-to-handler reference"       '! grep -aq "ClickToHandler.AspNetCore" "$work/Release/ReleaseFixtureApp.dll"'
check "Release has no Google.Protobuf (only used by click-to-handler here)"  '[ ! -f "$work/Release/Google.Protobuf.dll" ]'
check "Release keeps the app's OpenTelemetry.dll"             '[ -f "$work/Release/OpenTelemetry.dll" ]'
check "Release keeps the app's OTLP exporter"                 '[ -f "$work/Release/OpenTelemetry.Exporter.OpenTelemetryProtocol.dll" ]'
# The samples: Debug and Release published into separate folders from the same tree.
for sample in MinimalApiSample ControllerSample; do
  for configuration in Debug Release; do
    dotnet publish "$root/samples/$sample" -c "$configuration" -o "$work/$sample-$configuration" --nologo -v q > /dev/null
  done
  check "$sample Debug contains ClickToHandler.AspNetCore.dll"          "[ -f \"\$work/$sample-Debug/ClickToHandler.AspNetCore.dll\" ]"
  check "$sample Release has no click-to-handler assemblies"               "! ls \"\$work/$sample-Release\" | grep -qi clicktohandler"
  check "$sample Release deps.json never mentions click-to-handler"         "! grep -q 'ClickToHandler\.' \"\$work/$sample-Release/$sample.deps.json\""
  check "$sample Release app assembly has no click-to-handler reference"    "! grep -aq 'ClickToHandler.AspNetCore' \"\$work/$sample-Release/$sample.dll\""
done
check "ControllerSample Release keeps its own OpenTelemetry.dll"   '[ -f "$work/ControllerSample-Release/OpenTelemetry.dll" ]'

# The sample web app's production build.
(cd "$root/src/web" && npm ci --silent && npm run build --silent) > /dev/null
(cd "$root/samples/MinimalApiSample.Web" && npm ci --silent && npx vite build --outDir "$work/web" --emptyOutDir --logLevel silent) > /dev/null
check "sample web build contains the app"                          'grep -rq "Create Order" "$work/web/assets"'
check "sample web build has no click-to-handler runtime or collector path" '! grep -rqE "traceparent|click-to-handler-web|interaction: |click-to-handler/v1" "$work/web/assets"'
exit $failed
