#!/usr/bin/env bash
# Prints the CHANGELOG.md section for the given version (with or without leading "v") and fails if missing or empty.
set -euo pipefail
if [ $# -ne 1 ] || [ -z "$1" ]; then
  echo "Usage: $0 <version>" >&2
  exit 2
fi
root="$(cd "$(dirname "$0")/.." && pwd)"
node - "$root/CHANGELOG.md" "$1" <<'NODE'
const fs = require('node:fs')
const [changelogPath, rawVersion] = process.argv.slice(2)
const version = rawVersion.startsWith('v') ? rawVersion.slice(1) : rawVersion
if (!fs.existsSync(changelogPath)) {
  console.error(`FAIL  ${changelogPath} does not exist`)
  process.exit(1)
}
const lines = fs.readFileSync(changelogPath, 'utf8').replace(/\r\n/g, '\n').split('\n')
const start = lines.findIndex(line => line.trim() === `## ${version}`)
if (start < 0) {
  console.error(`FAIL  CHANGELOG.md has no section "## ${version}"`)
  process.exit(1)
}
const endOffset = lines.slice(start + 1).findIndex(line => /^##\s+/.test(line))
const body = (endOffset < 0 ? lines.slice(start + 1) : lines.slice(start + 1, start + 1 + endOffset)).join('\n').trim()
if (!body) {
  console.error(`FAIL  CHANGELOG.md section "## ${version}" is empty`)
  process.exit(1)
}
process.stdout.write(`${body}\n`)
NODE
