#!/usr/bin/env node
// Checks README quick-start snippets against tests/new-app, version sync, and relative links across docs.
import { execFileSync } from 'node:child_process'
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..')
const read = rel => fs.readFileSync(path.join(root, rel), 'utf8').replace(/\r\n/g, '\n')
const version = execFileSync('bash', [path.join(root, 'scripts', 'check-version.sh'), '--print'], { encoding: 'utf8' }).trim()

const csproj = read('tests/new-app/api/NewApp.Api.csproj')
const pkgLine = csproj.match(/<PackageReference\s+Include="ClickToHandler\.AspNetCore"[^>]*\/>/)?.[0]?.replace('$(ClickToHandlerVersion)', version)
const progBlock = read('tests/new-app/api/Program.cs').match(/#if CLICK_TO_HANDLER[\s\S]*?#endif/)?.[0]
const vite = read('tests/new-app/web/vite.config.ts')
const viteImport = vite.match(/import\s*\{[^}]*clickToHandler[^}]*\}\s*from\s*'click-to-handler\/vite'/)?.[0]
const vitePlugins = vite.match(/plugins:\s*\[[^\]]*clickToHandler\(\)[^\]]*\],?/)?.[0]

const errors = []
if (!pkgLine || !progBlock || !viteImport || !vitePlugins) {
  errors.push('tests/new-app is missing an expected quick-start snippet')
}

for (const rel of ['README.md', 'README.zh-TW.md']) {
  const text = read(rel)
  for (const [label, snippet] of [['csproj line', pkgLine], ['Program.cs block', progBlock], ['Vite import', viteImport], ['Vite plugins line', vitePlugins]]) {
    if (snippet && !text.includes(snippet)) errors.push(`${rel}: missing ${label} from tests/new-app (${snippet.replace(/\n/g, ' / ')})`)
  }
}

const linkFiles = [
  'README.md', 'README.zh-TW.md',
  'docs/coding-agents.md', 'docs/integration.md',
  'docs/usage.en.md', 'docs/usage.zh-TW.md',
  'docs/ai-prompts.en.md', 'docs/ai-prompts.zh-TW.md',
]
for (const rel of [...linkFiles, 'src/ClickToHandler.AspNetCore/README.md']) {
  for (const m of read(rel).matchAll(/Include="ClickToHandler\.AspNetCore"\s+Version="([^"]+)"/g)) {
    if (m[1] !== version) errors.push(`${rel}: version ${m[1]} != ${version}`)
  }
}
for (const rel of linkFiles) {
  const stripped = read(rel).replace(/^```[\s\S]*?^```/gm, '')
  const dir = path.dirname(path.join(root, rel))
  for (const m of stripped.matchAll(/!?\[[^\]]*\]\(([^)\s]+)(?:\s+"[^"]*")?\)/g)) {
    const target = m[1]
    if (/^(https?:|mailto:|#)/i.test(target)) continue
    const clean = target.split(/[?#]/)[0]
    if (clean && !fs.existsSync(path.resolve(dir, clean))) errors.push(`${rel}: broken link "${target}"`)
  }
}

if (errors.length > 0) {
  for (const e of errors) console.error(`FAIL  ${e}`)
  process.exit(1)
}
console.log(`PASS  README snippets, version (${version}), and links in ${linkFiles.length} docs`)
