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

if [ "${CLICK_TO_HANDLER_SKIP_PACK:-0}" != "1" ]; then
  "$root/scripts/pack-local.sh" > /dev/null
fi
version="$("$root/scripts/check-version.sh" --print)"
export NUGET_PACKAGES="$work/packages"   # never reuse a stale cached package

copy_fixture() {
  local dest="$1"
  mkdir -p "$dest"
  cp "$root/tests/release-fixture/ReleaseFixtureApp.csproj" "$root/tests/release-fixture/Program.cs" "$dest/"
  cat > "$dest/nuget.config" <<EOF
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
}

copy_fixture "$work/src-direct"
for configuration in Debug Release; do
  dotnet publish "$work/src-direct/ReleaseFixtureApp.csproj" -c "$configuration" -p:ClickToHandlerVersion="$version" -o "$work/$configuration" --nologo -v q > "$work/direct-$configuration.log" 2>&1
done

# Dockerfile pattern (fixed): dotnet restore -p:Configuration=Release && dotnet publish -c Release --no-restore
copy_fixture "$work/src-docker-fixed"
dotnet restore "$work/src-docker-fixed/ReleaseFixtureApp.csproj" -p:Configuration=Release -p:ClickToHandlerVersion="$version" --nologo -v q > /dev/null
dotnet publish "$work/src-docker-fixed/ReleaseFixtureApp.csproj" -c Release --no-restore -p:ClickToHandlerVersion="$version" -o "$work/docker-fixed" --nologo -v q > "$work/docker-fixed.log" 2>&1

# Dockerfile pattern (plain): dotnet restore && dotnet publish -c Release --no-restore
copy_fixture "$work/src-docker-plain"
dotnet restore "$work/src-docker-plain/ReleaseFixtureApp.csproj" -p:ClickToHandlerVersion="$version" --nologo -v q > /dev/null
dotnet publish "$work/src-docker-plain/ReleaseFixtureApp.csproj" -c Release --no-restore -p:ClickToHandlerVersion="$version" -o "$work/docker-plain" --nologo -v q > "$work/docker-plain.log" 2>&1

# Explicit opt-in outside Debug: ClickToHandlerEnabled=true compiles click-to-handler in without CTH001.
copy_fixture "$work/src-optin"
dotnet restore "$work/src-optin/ReleaseFixtureApp.csproj" -p:ClickToHandlerVersion="$version" --nologo -v q > /dev/null
dotnet publish "$work/src-optin/ReleaseFixtureApp.csproj" -c Release --no-restore -p:ClickToHandlerVersion="$version" -p:ClickToHandlerEnabled=true -o "$work/optin" --nologo -v q > "$work/optin.log" 2>&1

failed=0
check() {
  if eval "$2"; then echo "PASS  $1"; else echo "FAIL  $1"; failed=1; fi
}
check "Debug contains ClickToHandler.AspNetCore.dll"              '[ -f "$work/Debug/ClickToHandler.AspNetCore.dll" ]'
check "all clicktohandler* NuGet packages came from local feed"   'node -e '\''
const fs = require("node:fs");
const path = require("node:path");
const [pkgsDir, feedDir] = process.argv.slice(1);
const norm = p => path.resolve(p).replace(/\\/g, "/").replace(/\/+$/, "").toLowerCase();
const expected = norm(feedDir);
const matches = fs.readdirSync(pkgsDir).filter(d => d.toLowerCase().startsWith("clicktohandler"));
if (matches.length === 0) { console.error("no clicktohandler* packages restored"); process.exit(1); }
let checked = 0;
for (const pkg of matches) {
  for (const ver of fs.readdirSync(path.join(pkgsDir, pkg))) {
    const metaFile = path.join(pkgsDir, pkg, ver, ".nupkg.metadata");
    if (!fs.existsSync(metaFile)) continue;
    const meta = JSON.parse(fs.readFileSync(metaFile, "utf8"));
    if (norm(meta.source || "") !== expected) {
      console.error(`${pkg}/${ver} came from ${meta.source}, expected ${feedDir}`);
      process.exit(1);
    }
    checked++;
  }
}
if (checked === 0) { console.error("no .nupkg.metadata files found for clicktohandler*"); process.exit(1); }
'\'' "$NUGET_PACKAGES" "$root/artifacts/nuget"'
check "Debug app assembly references ClickToHandler.AspNetCore"   'grep -aq "ClickToHandler.AspNetCore" "$work/Debug/ReleaseFixtureApp.dll"'
check "Debug emits no CTH001 warning"                             '! grep -q "CTH001" "$work/direct-Debug.log"'
check "Release has no click-to-handler assemblies"                '! ls "$work/Release" | grep -qi clicktohandler'
# Exact names, not "click-to-handler": the build path itself (…/click-to-handler/…) is embedded in every assembly's PDB entry.
check "Release deps.json never mentions click-to-handler packages" '! grep -q "ClickToHandler\." "$work/Release/ReleaseFixtureApp.deps.json"'
check "Release app assembly has no click-to-handler reference"    '! grep -aq "ClickToHandler.AspNetCore" "$work/Release/ReleaseFixtureApp.dll"'
check "Release has no Google.Protobuf (only used by click-to-handler here)" '[ ! -f "$work/Release/Google.Protobuf.dll" ]'
check "Release keeps the app's OpenTelemetry.dll"                 '[ -f "$work/Release/OpenTelemetry.dll" ]'
check "Release keeps the app's OTLP exporter"                     '[ -f "$work/Release/OpenTelemetry.Exporter.OpenTelemetryProtocol.dll" ]'

check "Docker fixed restore: Release has no click-to-handler files" '! ls "$work/docker-fixed" | grep -qi clicktohandler'
check "Docker fixed restore: Release deps.json never mentions click-to-handler" '! grep -q "ClickToHandler\." "$work/docker-fixed/ReleaseFixtureApp.deps.json"'
check "Docker fixed restore: Release app assembly has no click-to-handler reference" '! grep -aq "ClickToHandler.AspNetCore" "$work/docker-fixed/ReleaseFixtureApp.dll"'
check "Docker fixed restore: emits no CTH001 warning"             '! grep -q "CTH001" "$work/docker-fixed.log"'

check "Docker plain restore: Release app assembly has no click-to-handler reference" '! grep -aq "ClickToHandler.AspNetCore" "$work/docker-plain/ReleaseFixtureApp.dll"'
check "Docker plain restore: build prints CTH001 warning"         'grep -q "CTH001" "$work/docker-plain.log"'

check "ClickToHandlerEnabled=true: compiles click-to-handler into Release" 'grep -aq "ClickToHandler.AspNetCore" "$work/optin/ReleaseFixtureApp.dll"'
check "ClickToHandlerEnabled=true: emits no CTH001 warning"       '! grep -q "CTH001" "$work/optin.log"'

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
