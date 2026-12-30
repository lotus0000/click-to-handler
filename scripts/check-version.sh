#!/usr/bin/env bash
# Checks that Directory.Build.props, src/web/package.json and the MCP server.json declare the exact same version.
# Usage:
#   scripts/check-version.sh              # checks sync and prints PASS
#   scripts/check-version.sh --print      # checks sync and prints just the version
#   scripts/check-version.sh --tag v0.2.0 # checks sync and verifies the tag matches
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"

print_only=0
expected_tag=""
while [ $# -gt 0 ]; do
  case "$1" in
    --print) print_only=1 ;;
    --tag) shift; expected_tag="${1:?--tag requires a value}" ;;
    *) echo "Usage: $0 [--print] [--tag <vX.Y.Z>]" >&2; exit 2 ;;
  esac
  shift
done

version="$(node - "$root" "$expected_tag" <<'NODE'
const fs = require('node:fs')
const path = require('node:path')

const [root, expectedTag] = process.argv.slice(2)
const propsPath = path.join(root, 'Directory.Build.props')
const pkgPath = path.join(root, 'src', 'web', 'package.json')

const props = fs.readFileSync(propsPath, 'utf8')
const match = props.match(/<Version>([^<]+)<\/Version>/)
if (!match) {
  console.error('FAIL  Directory.Build.props has no <Version> element')
  process.exit(1)
}
const dotnetVersion = match[1].trim()
const pkg = JSON.parse(fs.readFileSync(pkgPath, 'utf8'))
const npmVersion = typeof pkg.version === 'string' ? pkg.version.trim() : ''
if (!npmVersion) {
  console.error('FAIL  src/web/package.json has no version field')
  process.exit(1)
}
if (dotnetVersion !== npmVersion) {
  console.error(`FAIL  version mismatch: Directory.Build.props has "${dotnetVersion}" but src/web/package.json has "${npmVersion}"`)
  process.exit(1)
}
const serverJson = 'src/ClickToHandler.Collector/.mcp/server.json'
const server = JSON.parse(fs.readFileSync(path.join(root, serverJson), 'utf8'))
const mcpVersions = [['version', server.version], ...server.packages.map((p, i) => [`packages[${i}].version`, p.version])]
for (const [field, value] of mcpVersions) {
  if (value !== dotnetVersion) {
    console.error(`FAIL  version mismatch: Directory.Build.props has "${dotnetVersion}" but ${field} in ${serverJson} is "${value}"`)
    process.exit(1)
  }
}
if (expectedTag) {
  const tagVersion = expectedTag.startsWith('v') ? expectedTag.slice(1) : expectedTag
  if (tagVersion !== dotnetVersion) {
    console.error(`FAIL  tag "${expectedTag}" does not match package version "${dotnetVersion}"`)
    process.exit(1)
  }
}
process.stdout.write(dotnetVersion)
NODE
)"

"$root/scripts/release-notes.sh" "$version" > /dev/null

if [ "$print_only" = 1 ]; then
  printf '%s\n' "$version"
else
  echo "PASS  version sync ($version)"
fi
