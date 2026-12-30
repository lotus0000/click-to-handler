#!/usr/bin/env bash
# Packs the integration packages into ./artifacts/nuget (a local folder feed) and ./artifacts/npm. Nothing is published.
set -euo pipefail
cd "$(dirname "$0")/.."
rm -rf artifacts/nuget artifacts/npm
dotnet pack src/ClickToHandler.Otlp -c Release -o artifacts/nuget --nologo -v q
dotnet pack src/ClickToHandler.AspNetCore -c Release -o artifacts/nuget --nologo -v q
scripts/build-viewer.sh > /dev/null
rm -rf src/ClickToHandler.Collector/bin/Release src/ClickToHandler.Collector/obj/Release
node scripts/generate-third-party-notices.mjs > /dev/null
dotnet pack src/ClickToHandler.Collector -c Release -o artifacts/nuget --nologo -v q
node scripts/generate-third-party-notices.mjs --check > /dev/null
mkdir -p artifacts/npm
(cd src/web && npm ci --silent && rm -rf dist && npm run build --silent && npm pack --silent --pack-destination ../../artifacts/npm)
ls artifacts/npm
ls artifacts/nuget
