#!/usr/bin/env node
// Builds the viewer into src/ClickToHandler.Collector/wwwroot and verifies that no CDN references
// leaked in and that Monaco's worker and bundled fonts are present. Cross-platform (no bash needed).

import { spawn } from 'node:child_process'
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath, pathToFileURL } from 'node:url'

const isWindows = process.platform === 'win32'
const CDN_PATTERN = /fonts\.googleapis|fonts\.gstatic|cdn\.jsdelivr|unpkg\.com|cdnjs/

export function findExecutableOnPath(name, envPath = process.env.PATH || '') {
  const dirs = envPath.split(path.delimiter).filter(Boolean)
  const candidates = isWindows && !path.extname(name)
    ? (process.env.PATHEXT || '.COM;.EXE;.BAT;.CMD').split(';').filter(Boolean).map((ext) => `${name}${ext.toLowerCase()}`)
    : [name]
  for (const dir of dirs) {
    for (const candidate of candidates) {
      const full = path.join(dir, candidate)
      try {
        const stat = fs.statSync(full)
        if (!stat.isFile()) continue
        if (!isWindows) fs.accessSync(full, fs.constants.X_OK)
        return full
      } catch {
        // continue searching
      }
    }
  }
  return null
}

export function resolveNpmCommand() {
  if (!isWindows) {
    const found = findExecutableOnPath('npm')
    return found ? { command: found, prefixArgs: [] } : null
  }
  const candidates = []
  if (process.env.npm_execpath && /\.[cm]?js$/i.test(process.env.npm_execpath)) {
    candidates.push(process.env.npm_execpath)
  }
  candidates.push(path.join(path.dirname(process.execPath), 'node_modules', 'npm', 'bin', 'npm-cli.js'))
  const npmCmd = findExecutableOnPath('npm.cmd') || findExecutableOnPath('npm')
  if (npmCmd) {
    candidates.push(path.join(path.dirname(npmCmd), 'node_modules', 'npm', 'bin', 'npm-cli.js'))
  }
  for (const cliPath of candidates) {
    if (fs.existsSync(cliPath)) {
      return { command: process.execPath, prefixArgs: [cliPath] }
    }
  }
  if (npmCmd) {
    return { command: process.env.ComSpec || 'cmd.exe', prefixArgs: ['/d', '/s', '/c', npmCmd] }
  }
  return null
}

function walkFiles(dir) {
  const results = []
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name)
    if (entry.isDirectory()) {
      results.push(...walkFiles(full))
    } else if (entry.isFile()) {
      results.push(full)
    }
  }
  return results
}

function defaultRunCommand(command, args, options) {
  return new Promise((resolve, reject) => {
    const child = spawn(command, args, {
      cwd: options.cwd,
      env: options.env,
      stdio: options.stdio ?? 'inherit',
      shell: false,
    })
    child.once('error', reject)
    child.once('close', (code, signal) => {
      if (code === 0) resolve()
      else reject(new Error(`${command} ${args.join(' ')} exited with ${signal ? `signal ${signal}` : `code ${code}`}`))
    })
  })
}

export async function buildViewer({
  root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..'),
  env = process.env,
  runCommand = defaultRunCommand,
  stdio = 'inherit',
  quiet = false,
} = {}) {
  const npm = resolveNpmCommand()
  if (!npm) {
    throw new Error('npm is missing; install Node 22 or 24 LTS from https://nodejs.org/')
  }

  const viewerDir = path.join(root, 'src', 'viewer')
  await runCommand(npm.command, [...npm.prefixArgs, 'ci', '--silent'], { cwd: viewerDir, env, stdio })
  await runCommand(npm.command, [...npm.prefixArgs, 'run', 'build', '--silent'], { cwd: viewerDir, env, stdio })

  const outDir = path.join(root, 'src', 'ClickToHandler.Collector', 'wwwroot')
  const indexHtml = path.join(outDir, 'index.html')
  if (!fs.existsSync(indexHtml)) {
    throw new Error(`build-viewer: ${indexHtml} missing`)
  }

  const files = walkFiles(outDir)
  const cdnMatches = []
  for (const file of files) {
    // Only scan text/web assets for CDN URLs (skip binary fonts/images)
    if (/\.(woff2?|png|jpe?g|gif|ico|webp)$/i.test(file)) continue
    const content = fs.readFileSync(file, 'utf8')
    if (CDN_PATTERN.test(content)) {
      cdnMatches.push(path.relative(root, file))
    }
  }
  if (cdnMatches.length > 0) {
    throw new Error(`build-viewer: the build references a CDN: ${cdnMatches.join(', ')}`)
  }

  const assetsDir = path.join(outDir, 'assets')
  const assetNames = fs.existsSync(assetsDir) ? fs.readdirSync(assetsDir) : []
  if (!assetNames.some((name) => /worker.*\.js$/.test(name))) {
    throw new Error('build-viewer: Monaco editor worker missing from the build')
  }
  if (!assetNames.some((name) => name.endsWith('.woff2'))) {
    throw new Error('build-viewer: bundled fonts missing from the build')
  }

  if (!quiet) {
    console.log('viewer built into src/ClickToHandler.Collector/wwwroot')
  }
}

const isMain = process.argv[1] && pathToFileURL(fs.realpathSync(process.argv[1])).href === import.meta.url
if (isMain) {
  buildViewer().catch((err) => {
    console.error(err.message)
    process.exit(1)
  })
}
