#!/usr/bin/env node
// Generates (or checks with --check) src/ClickToHandler.Collector/THIRD-PARTY-NOTICES.txt
// from the third-party npm packages actually bundled into the viewer and the NuGet packages
// shipped alongside the ClickToHandler .NET tool.
import { execFileSync } from 'node:child_process'
import { existsSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { homedir, tmpdir } from 'node:os'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath, pathToFileURL } from 'node:url'
import { inflateRawSync } from 'node:zlib'

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..')
const viewerDir = join(root, 'src', 'viewer')
const noticesPath = join(root, 'src', 'ClickToHandler.Collector', 'THIRD-PARTY-NOTICES.txt')
const checkMode = process.argv.includes('--check')

function readRepoVersion() {
  const props = readFileSync(join(root, 'Directory.Build.props'), 'utf8')
  const match = props.match(/<Version>([^<]+)<\/Version>/)
  if (!match) throw new Error('Directory.Build.props has no <Version> element.')
  return match[1].trim()
}

function extractNodeModuleDir(id) {
  const clean = id.split('?')[0].replace(/^\0/, '').replace(/\\/g, '/')
  const marker = '/node_modules/'
  const idx = clean.lastIndexOf(marker)
  if (idx === -1) return null
  const rest = clean.slice(idx + marker.length)
  const parts = rest.split('/')
  if (!parts[0]) return null
  const name = parts[0].startsWith('@') ? `${parts[0]}/${parts[1]}` : parts[0]
  const dir = clean.slice(0, idx + marker.length) + name
  return existsSync(join(dir, 'package.json')) ? dir : null
}

function collectCssImportPackages() {
  const dirs = new Set()
  const cssDir = join(viewerDir, 'src')
  const stack = [cssDir]
  while (stack.length > 0) {
    const dir = stack.pop()
    for (const entry of readdirSync(dir, { withFileTypes: true })) {
      const full = join(dir, entry.name)
      if (entry.isDirectory()) stack.push(full)
      else if (entry.name.endsWith('.css')) {
        const text = readFileSync(full, 'utf8')
        for (const match of text.matchAll(/@import\s+['"]([^'"]+)['"]/g)) {
          const spec = match[1]
          if (spec.startsWith('.') || spec.startsWith('/')) continue
          const parts = spec.split('/')
          const pkgName = spec.startsWith('@') ? `${parts[0]}/${parts[1]}` : parts[0]
          const pkgDir = join(viewerDir, 'node_modules', pkgName)
          if (existsSync(join(pkgDir, 'package.json'))) dirs.add(pkgDir)
        }
      }
    }
  }
  return dirs
}

async function collectBundledNpmPackages() {
  const viteMod = await import(pathToFileURL(join(viewerDir, 'node_modules/vite/dist/node/index.js')).href)
  const reactMod = await import(pathToFileURL(join(viewerDir, 'node_modules/@vitejs/plugin-react/dist/index.js')).href)
  const tailwindMod = await import(pathToFileURL(join(viewerDir, 'node_modules/@tailwindcss/vite/dist/index.mjs')).href)

  const seenDirs = collectCssImportPackages()
  const outDir = mkdtempSync(join(tmpdir(), 'cth-notices-viewer-'))

  const tracker = {
    name: 'cth-notice-tracker',
    generateBundle(_opts, bundle) {
      for (const item of Object.values(bundle)) {
        if (item.type === 'chunk') {
          for (const id of item.moduleIds) {
            const dir = extractNodeModuleDir(id)
            if (dir) seenDirs.add(dir)
          }
        } else if (item.type === 'asset' && Array.isArray(item.originalFileNames)) {
          for (const id of item.originalFileNames) {
            const dir = extractNodeModuleDir(id)
            if (dir) seenDirs.add(dir)
          }
        }
      }
      for (const id of this.getModuleIds()) {
        const info = this.getModuleInfo(id)
        if (info && !info.isExternal) {
          const dir = extractNodeModuleDir(id)
          if (dir) seenDirs.add(dir)
        }
      }
    },
  }

  try {
    await viteMod.build({
      root: viewerDir,
      base: './',
      configFile: false,
      logLevel: 'silent',
      plugins: [reactMod.default(), tailwindMod.default(), tracker],
      resolve: { alias: { '@': join(viewerDir, 'src') } },
      build: { outDir, emptyOutDir: true, chunkSizeWarningLimit: 6000 },
    })
  } finally {
    rmSync(outDir, { recursive: true, force: true })
  }

  const byKey = new Map()
  for (const dir of seenDirs) {
    const pkg = JSON.parse(readFileSync(join(dir, 'package.json'), 'utf8'))
    const key = `${pkg.name}@${pkg.version}`
    if (byKey.has(key)) continue
    const license = typeof pkg.license === 'string' ? pkg.license : pkg.license?.type || 'UNKNOWN'
    const url =
      (typeof pkg.homepage === 'string' && pkg.homepage) ||
      (typeof pkg.repository === 'string' ? pkg.repository : pkg.repository?.url) ||
      `https://www.npmjs.com/package/${pkg.name}`
    const author = typeof pkg.author === 'string' ? pkg.author : pkg.author?.name || pkg.name
    const licenseText = readNpmLicenseText(dir, pkg.name, license, author)
    byKey.set(key, { name: pkg.name, version: pkg.version, license, url, licenseText })
  }

  return [...byKey.values()].sort((a, b) => a.name.localeCompare(b.name) || a.version.localeCompare(b.version))
}

function readNpmLicenseText(dir, pkgName, licenseExpr, author) {
  const entries = readdirSync(dir)
  const candidates = entries
    .filter(f => /^(licen[cs]e|copying|notice)(\..+)?$/i.test(f))
    .sort((a, b) => a.length - b.length || a.localeCompare(b))
  for (const file of candidates) {
    const text = readFileSync(join(dir, file), 'utf8').trim()
    if (text.length > 0) return text
  }
  if (licenseExpr === 'MIT' || licenseExpr === 'Apache-2.0' || licenseExpr === 'BSD-3-Clause') {
    return readSpdxLicenseBody(licenseExpr, `Copyright (c) ${author}`)
  }
  throw new Error(`No license file found for bundled npm package ${pkgName} (${licenseExpr}) in ${dir}`)
}

function readZipEntryUtf8(zipPath, entryName) {
  const buf = readFileSync(zipPath)
  // Locate End of Central Directory record (signature 0x06054b50).
  let eocd = -1
  for (let i = buf.length - 22; i >= Math.max(0, buf.length - 65557); i--) {
    if (buf.readUInt32LE(i) === 0x06054b50) {
      eocd = i
      break
    }
  }
  if (eocd < 0) throw new Error(`Invalid zip archive: ${zipPath}`)
  const totalEntries = buf.readUInt16LE(eocd + 10)
  let offset = buf.readUInt32LE(eocd + 16)
  for (let i = 0; i < totalEntries; i++) {
    if (buf.readUInt32LE(offset) !== 0x02014b50) break
    const method = buf.readUInt16LE(offset + 10)
    const compSize = buf.readUInt32LE(offset + 20)
    const nameLen = buf.readUInt16LE(offset + 28)
    const extraLen = buf.readUInt16LE(offset + 30)
    const commentLen = buf.readUInt16LE(offset + 32)
    const localHeaderOffset = buf.readUInt32LE(offset + 42)
    const name = buf.subarray(offset + 46, offset + 46 + nameLen).toString('utf8')
    if (name === entryName) {
      const localNameLen = buf.readUInt16LE(localHeaderOffset + 26)
      const localExtraLen = buf.readUInt16LE(localHeaderOffset + 28)
      const dataStart = localHeaderOffset + 30 + localNameLen + localExtraLen
      const slice = buf.subarray(dataStart, dataStart + compSize)
      const data = method === 0 ? slice : method === 8 ? inflateRawSync(slice) : (() => { throw new Error(`Unsupported zip method ${method}`) })()
      return data.toString('utf8')
    }
    offset += 46 + nameLen + extraLen + commentLen
  }
  throw new Error(`Entry "${entryName}" not found in ${zipPath}`)
}

function readDepsJson(version) {
  const nupkg = join(root, 'artifacts', 'nuget', `ClickToHandler.${version}.nupkg`)
  if (existsSync(nupkg)) {
    const raw = readZipEntryUtf8(nupkg, 'tools/net10.0/any/ClickToHandler.Collector.deps.json')
    return JSON.parse(raw)
  }
  const depsPath = join(root, 'src', 'ClickToHandler.Collector', 'bin', 'Release', 'net10.0', 'ClickToHandler.Collector.deps.json')
  if (!existsSync(depsPath)) {
    execFileSync('dotnet', ['build', 'src/ClickToHandler.Collector', '-c', 'Release', '--nologo', '-v', 'q'], { cwd: root })
  }
  return JSON.parse(readFileSync(depsPath, 'utf8'))
}

function nugetCacheDir() {
  return process.env.NUGET_PACKAGES || join(homedir(), '.nuget', 'packages')
}

function xmlTag(xml, tag) {
  const match = xml.match(new RegExp(`<${tag}(?:\\s[^>]*)?>([\\s\\S]*?)</${tag}>`))
  return match ? match[1].trim() : ''
}

function readSpdxLicenseBody(expr, copyright) {
  if (expr === 'MIT') {
    const lines = readFileSync(join(root, 'LICENSE'), 'utf8').split('\n')
    const bodyStart = lines.findIndex(l => l.startsWith('Permission is hereby granted'))
    return [copyright, '', ...lines.slice(bodyStart)].join('\n').trim()
  }
  if (expr === 'Apache-2.0') {
    return readFileSync(join(viewerDir, 'node_modules', 'class-variance-authority', 'LICENSE'), 'utf8').trim()
  }
  if (expr === 'BSD-3-Clause') {
    const lines = readFileSync(join(viewerDir, 'node_modules', 'source-map-js', 'LICENSE'), 'utf8').split('\n')
    const bodyStart = lines.findIndex(l => l.startsWith('Redistribution and use'))
    return [copyright, '', ...lines.slice(bodyStart)].join('\n').trim()
  }
  throw new Error(`Unsupported SPDX expression for NuGet license lookup: ${expr}`)
}

function collectBundledNuGetPackages(version) {
  const deps = readDepsJson(version)
  const target = Object.values(deps.targets)[0] ?? {}
  const cache = nugetCacheDir()
  const items = []

  for (const [key, info] of Object.entries(target)) {
    const [id, pkgVersion] = key.split('/')
    if (id.startsWith('ClickToHandler')) continue
    const hasPayload = (info.runtime && Object.keys(info.runtime).length > 0) || (info.resources && Object.keys(info.resources).length > 0)
    if (!hasPayload) continue

    const pkgDir = join(cache, id.toLowerCase(), pkgVersion)
    const nuspecPath = join(pkgDir, `${id.toLowerCase()}.nuspec`)
    if (!existsSync(nuspecPath)) {
      throw new Error(`NuGet package cache missing ${nuspecPath}. Run dotnet restore first.`)
    }
    const nuspec = readFileSync(nuspecPath, 'utf8')
    const licenseMatch = nuspec.match(/<license\s+type="(expression|file)">([^<]+)<\/license>/)
    if (!licenseMatch) throw new Error(`No <license> element in ${nuspecPath}`)
    const [, licenseType, licenseValue] = licenseMatch
    const copyright = xmlTag(nuspec, 'copyright') || `Copyright (c) ${xmlTag(nuspec, 'authors') || id}`
    const url = xmlTag(nuspec, 'projectUrl') || `https://www.nuget.org/packages/${id}/${pkgVersion}`

    let licenseText
    let licenseLabel
    if (licenseType === 'file') {
      licenseText = readFileSync(join(pkgDir, licenseValue), 'utf8').trim()
      licenseLabel = licenseValue
    } else {
      licenseLabel = licenseValue
      licenseText = readSpdxLicenseBody(licenseValue, copyright)
    }

    items.push({ name: id, version: pkgVersion, license: licenseLabel, url, licenseText })
  }

  return items.sort((a, b) => a.name.localeCompare(b.name) || a.version.localeCompare(b.version))
}

function collectProtoNotice() {
  const apacheText = readSpdxLicenseBody('Apache-2.0', 'Copyright The OpenTelemetry Authors')
  return [
    {
      name: 'opentelemetry-proto',
      version: '1.5.0',
      license: 'Apache-2.0',
      url: 'https://github.com/open-telemetry/opentelemetry-proto',
      licenseText: apacheText,
    },
  ]
}

function formatNotices(dotnetPkgs, protoPkgs, npmPkgs) {
  const sep = '='.repeat(80)
  const lines = [
    'THIRD-PARTY SOFTWARE NOTICES AND INFORMATION',
    '',
    'The ClickToHandler .NET tool package bundles the following third-party software',
    'components (runtime libraries next to the tool, generated OTLP proto types, and',
    'JavaScript/CSS/font assets compiled into the embedded viewer).',
    '',
    'Generated by scripts/generate-third-party-notices.mjs.',
    '',
    '--- Included Components ---',
    '',
  ]

  const sections = [
    ['.NET Runtime Libraries', dotnetPkgs],
    ['Embedded OTLP Protobuf Definitions', protoPkgs],
    ['Embedded Viewer Frontend Packages', npmPkgs],
  ]

  for (const [title, list] of sections) {
    lines.push(`${title}:`)
    for (const item of list) {
      lines.push(`- ${item.name}@${item.version} (${item.license})`)
    }
    lines.push('')
  }

  for (const [, list] of sections) {
    for (const item of list) {
      lines.push(sep)
      lines.push(`${item.name}@${item.version}`)
      lines.push(`License: ${item.license}`)
      lines.push(`Source:  ${item.url}`)
      lines.push(sep)
      lines.push('')
      lines.push(item.licenseText.replace(/\r\n/g, '\n').trim())
      lines.push('')
    }
  }

  return `${lines.join('\n').trimEnd()}\n`
}

async function main() {
  const version = readRepoVersion()
  const [npmPkgs, dotnetPkgs, protoPkgs] = [
    await collectBundledNpmPackages(),
    collectBundledNuGetPackages(version),
    collectProtoNotice(),
  ]
  const all = [...dotnetPkgs, ...protoPkgs, ...npmPkgs]

  if (!checkMode) {
    const content = formatNotices(dotnetPkgs, protoPkgs, npmPkgs)
    writeFileSync(noticesPath, content, 'utf8')
    console.log(
      `Wrote ${noticesPath} (${dotnetPkgs.length} NuGet, ${protoPkgs.length} proto, ${npmPkgs.length} viewer npm packages)`,
    )
    return
  }

  if (!existsSync(noticesPath)) {
    console.error(`FAIL  Missing ${noticesPath}. Run: node scripts/generate-third-party-notices.mjs`)
    process.exit(1)
  }

  const existing = readFileSync(noticesPath, 'utf8')
  const missing = []
  for (const item of all) {
    const heading = `${item.name}@${item.version}`
    if (!existing.includes(`\n${heading}\n`)) {
      missing.push(heading)
    }
  }
  if (missing.length > 0) {
    console.error(`FAIL  THIRD-PARTY-NOTICES.txt is missing ${missing.length} bundled package(s):`)
    for (const m of missing) console.error(`  - ${m}`)
    console.error('Regenerate with: node scripts/generate-third-party-notices.mjs')
    process.exit(1)
  }

  // Also check that the packed tool .nupkg contains THIRD-PARTY-NOTICES.txt when present.
  const nupkg = join(root, 'artifacts', 'nuget', `ClickToHandler.${version}.nupkg`)
  if (existsSync(nupkg)) {
    const packed = readZipEntryUtf8(nupkg, 'THIRD-PARTY-NOTICES.txt')
    if (packed !== existing) {
      console.error('FAIL  THIRD-PARTY-NOTICES.txt inside ClickToHandler nupkg does not match source file')
      process.exit(1)
    }
  }

  // Also check that src/web/LICENSE matches root LICENSE.
  const rootLicense = readFileSync(join(root, 'LICENSE'), 'utf8')
  const webLicensePath = join(root, 'src', 'web', 'LICENSE')
  if (!existsSync(webLicensePath) || readFileSync(webLicensePath, 'utf8') !== rootLicense) {
    console.error('FAIL  src/web/LICENSE is missing or differs from root LICENSE')
    process.exit(1)
  }

  console.log(
    `PASS  third-party notices cover all ${all.length} bundled packages (${dotnetPkgs.length} NuGet, ${protoPkgs.length} proto, ${npmPkgs.length} viewer npm)`,
  )
}

main().catch(err => {
  console.error(err)
  process.exit(1)
})
