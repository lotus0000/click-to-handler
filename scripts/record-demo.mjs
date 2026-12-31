#!/usr/bin/env node
// Records docs/images/demo.gif and docs/images/social-preview.png from the real viewer and sample shop.
import { execFileSync, spawn } from 'node:child_process'
import fs from 'node:fs'
import http from 'node:http'
import os from 'node:os'
import path from 'node:path'
import { fileURLToPath, pathToFileURL } from 'node:url'
import { buildViewer } from './build-viewer.mjs'

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..')
const ports = {
  collector: Number(process.env.COLLECTOR_PORT || 44318), api: Number(process.env.API_PORT || 45180),
  web: Number(process.env.WEB_PORT || 45181), db: Number(process.env.DB_PORT || 55453),
}
const env = { ...process.env }
if (!env.DOTNET_ROOT && fs.existsSync(path.join(os.homedir(), '.dotnet', 'dotnet'))) {
  env.DOTNET_ROOT = path.join(os.homedir(), '.dotnet')
  env.PATH = `${env.DOTNET_ROOT}${path.delimiter}${env.PATH || ''}`
}
const dotnet = env.DOTNET_ROOT && fs.existsSync(path.join(env.DOTNET_ROOT, 'dotnet')) ? path.join(env.DOTNET_ROOT, 'dotnet') : 'dotnet'
const dbName = `click-to-handler-record-db-${ports.db}`
const shopRoot = process.platform === 'win32' ? path.join(os.tmpdir(), 'shop') : '/tmp/shop'
const shopApiDir = path.join(shopRoot, 'MinimalApiSample')
let shopIsOurs = false
const children = []
const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'cth-record-'))
const sleep = ms => new Promise(r => setTimeout(r, ms))
const run = (cmd, args, cwd = root, extraEnv = env) => execFileSync(cmd, args, { cwd, env: extraEnv, stdio: 'pipe' })
function start(cmd, args, opts = {}) {
  const c = spawn(cmd, args, { cwd: opts.cwd || root, env: opts.env || env, stdio: 'ignore', detached: process.platform !== 'win32' })
  children.push(c); return c
}
async function waitHttp(url, ms = 90_000) {
  for (const end = Date.now() + ms; Date.now() < end; await sleep(300)) {
    try { if ((await fetch(url, { signal: AbortSignal.timeout(1500) })).ok) return } catch {}
  }
  throw new Error(`Timed out waiting for ${url}`)
}
async function cleanup() {
  for (const c of children) { try { process.kill(process.platform === 'win32' ? c.pid : -c.pid, 'SIGTERM') } catch {} }
  try { run('docker', ['rm', '-f', dbName]) } catch {}
  fs.rmSync(tmpDir, { recursive: true, force: true })
  if (shopIsOurs) fs.rmSync(shopRoot, { recursive: true, force: true })
}
function stageNeutralSample() {
  const feed = path.join(tmpDir, 'nuget'), pkgs = path.join(tmpDir, 'pkgs')
  const ver = fs.readFileSync(path.join(root, 'Directory.Build.props'), 'utf8').match(/<Version>([^<]+)<\/Version>/)[1].trim()
  for (const p of ['ClickToHandler.Otlp', 'ClickToHandler.AspNetCore'])
    run(dotnet, ['pack', path.join(root, 'src', p), '-c', 'Release', '-o', feed, '--nologo', '-v', 'q'])
  if (fs.existsSync(shopRoot)) throw new Error(`${shopRoot} exists already. The recording needs this folder for a copy of the sample; move yours away first.`)
  shopIsOurs = true
  fs.cpSync(path.join(root, 'samples', 'MinimalApiSample'), shopApiDir, { recursive: true, filter: p => !/[\\/](bin|obj)([\\/]|$)/.test(p) })
  fs.writeFileSync(path.join(shopRoot, 'nuget.config'), `<configuration><packageSources><add key="local" value="${feed}" /></packageSources></configuration>\n`)
  fs.writeFileSync(path.join(shopApiDir, 'MinimalApiSample.csproj'), `<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup><ItemGroup><PackageReference Include="Npgsql" Version="10.0.3" /><PackageReference Include="ClickToHandler.AspNetCore" Version="${ver}" Condition="'$(Configuration)' == 'Debug'" /></ItemGroup></Project>\n`)
  run(dotnet, ['build', shopApiDir, '-c', 'Debug', '--nologo', '-v', 'q'], shopRoot, { ...env, NUGET_PACKAGES: pkgs })
}

const stageHtml = shopUrl => `<!doctype html><html><head><meta charset="utf-8"><style>
*{box-sizing:border-box;margin:0;padding:0}html,body{width:1080px;height:640px;overflow:hidden;background:#09090b;font-family:system-ui,sans-serif}
#viewer{position:fixed;inset:0;width:1080px;height:640px;border:0}
#win{position:fixed;left:8px;bottom:10px;width:214px;height:256px;border-radius:10px;overflow:hidden;background:#141418;border:1px solid rgba(255,255,255,.22);box-shadow:0 14px 36px rgba(0,0,0,.78);z-index:20}
#bar{height:22px;background:#1f1f25;border-bottom:1px solid rgba(255,255,255,.1);display:flex;align-items:center;gap:5px;padding:0 9px}
.d{width:7px;height:7px;border-radius:50%}.r{background:#ef4444}.y{background:#f59e0b}.g{background:#22c55e}
#bar span{margin-left:5px;font:500 10px/1 ui-monospace,monospace;color:#d4d4d8}
#shopWrap{width:214px;height:234px;overflow:hidden;background:#111114}#shop{width:382px;height:418px;border:0;transform:scale(.56);transform-origin:0 0}
#ptr{position:fixed;left:0;top:0;width:24px;height:24px;z-index:50;pointer-events:none;filter:drop-shadow(0 2px 3px rgba(0,0,0,.65));transform:translate(60px,580px)}
#rip{position:fixed;left:0;top:0;width:34px;height:34px;border-radius:50%;border:2.5px solid #38bdf8;background:rgba(56,189,248,.18);z-index:45;pointer-events:none;opacity:0;transform:translate(-99px,-99px) scale(.2)}
</style></head><body><iframe id="viewer" src="about:blank"></iframe>
<div id="win"><div id="bar"><i class="d r"></i><i class="d y"></i><i class="d g"></i><span>Sample Shop</span></div><div id="shopWrap"><iframe id="shop" src="${shopUrl}"></iframe></div></div>
<div id="rip"></div><svg id="ptr" viewBox="0 0 24 24"><path d="M4 2l14 10-6 1.2 3.2 6.8-2.4 1.1-3.2-6.8L4 19z" fill="#fff" stroke="#09090b" stroke-width="1.6" stroke-linejoin="round"/></svg></body></html>`

const socialHtml = (tree, where, source) => `<!doctype html><html><head><meta charset="utf-8"><style>
*{box-sizing:border-box;margin:0;padding:0}
body{width:1280px;height:640px;overflow:hidden;background:radial-gradient(circle at 82% 15%,#2b1318 0%,#09090b 62%);color:#fafafa;font-family:system-ui,-apple-system,sans-serif;display:flex;align-items:center;padding:42px 46px;gap:36px}
.left{width:485px;flex:none;display:flex;flex-direction:column;gap:20px}
.tag{font:600 17px/1 ui-monospace,monospace;color:#38bdf8;letter-spacing:.04em;text-transform:uppercase}
h1{font:800 58px/1.05 system-ui,-apple-system,sans-serif;letter-spacing:-.03em}
p{font:500 23px/1.38 system-ui,-apple-system,sans-serif;color:#d4d4d8}
.shot{flex:1;border-radius:14px;overflow:hidden;border:1px solid rgba(255,255,255,.18);box-shadow:0 24px 64px rgba(0,0,0,.75);background:#09090b;display:flex;flex-direction:column}
.shotbar{height:30px;background:#18181b;border-bottom:1px solid rgba(255,255,255,.1);display:flex;align-items:center;gap:7px;padding:0 14px;font:500 12px/1 ui-monospace,monospace;color:#a1a1aa}
.shotbar i{width:9px;height:9px;border-radius:50%;display:inline-block}
.shot img{width:100%;display:block}
.source{border-top:1px solid rgba(255,255,255,.14);padding:8px 12px 10px;display:flex;flex-direction:column;gap:8px}
</style></head><body><div class="left"><div class="tag">ASP.NET Core + React</div><h1>click-to-handler</h1>
<p>Click a button in your React app. See the request, the ASP.NET Core handler and the database calls it ran. Open the source in your editor, or ask your coding agent why it failed.</p></div>
<div class="shot"><div class="shotbar"><i style="background:#ef4444"></i><i style="background:#f59e0b"></i><i style="background:#22c55e"></i><span style="margin-left:8px">click-to-handler</span></div><img src="${tree}" /><div class="source"><img src="${where}" /><img src="${source}" /></div></div></body></html>`

async function main() {
  await buildViewer({ root, env, quiet: true })
  run('npm', ['run', 'build', '--silent'], path.join(root, 'src', 'web'))
  stageNeutralSample()
  run(dotnet, ['build', path.join(root, 'src', 'ClickToHandler.Collector'), '-c', 'Debug', '--nologo', '-v', 'q'])

  try { run('docker', ['rm', '-f', dbName]) } catch {}
  run('docker', ['run', '-d', '--rm', '--name', dbName, '-p', `127.0.0.1:${ports.db}:5432`,
    '-e', 'POSTGRES_USER=click_to_handler', '-e', 'POSTGRES_PASSWORD=click-to-handler-demo', '-e', 'POSTGRES_DB=click_to_handler_demo', 'postgres:18'])
  for (let i = 0; i < 120; i++) {
    // Over TCP: the server that only prepares the first start answers on the socket alone and stops again.
    try { run('docker', ['exec', '-e', 'PGPASSWORD=click-to-handler-demo', dbName, 'psql', '-h', '127.0.0.1', '-U', 'click_to_handler', '-d', 'click_to_handler_demo', '-c', 'select 1']); break } catch {}
    await sleep(400)
  }
  start(dotnet, ['run', '--no-build', '--project', shopApiDir, '--no-launch-profile'], {
    cwd: shopRoot, env: { ...env, NUGET_PACKAGES: path.join(tmpDir, 'pkgs'), ASPNETCORE_URLS: `http://127.0.0.1:${ports.api}`, ASPNETCORE_ENVIRONMENT: 'Development',
      ConnectionStrings__Shop: `Host=127.0.0.1;Port=${ports.db};Database=click_to_handler_demo;Username=click_to_handler;Password=click-to-handler-demo`,
      ClickToHandler__Endpoint: `http://127.0.0.1:${ports.collector}/v1/traces` },
  })
  const viteBin = path.join(root, 'samples', 'MinimalApiSample.Web', 'node_modules', 'vite', 'bin', 'vite.js')
  start(process.execPath, [viteBin, '--port', String(ports.web), '--strictPort', '--host', '127.0.0.1'], {
    cwd: path.join(root, 'samples', 'MinimalApiSample.Web'),
    env: { ...env, SAMPLE_API: `http://127.0.0.1:${ports.api}`, CLICK_TO_HANDLER_COLLECTOR: `http://127.0.0.1:${ports.collector}` },
  })
  await Promise.all([waitHttp(`http://127.0.0.1:${ports.api}/api/products`), waitHttp(`http://127.0.0.1:${ports.web}/`)])

  const { chromium } = await import(pathToFileURL(path.join(root, 'tests', 'e2e', 'node_modules', 'playwright-core', 'index.mjs')).href)
  const browser = await chromium.launch({ headless: true })
  const server = http.createServer((_, res) => { res.writeHead(200, { 'content-type': 'text/html; charset=utf-8' }); res.end(stageHtml(`http://127.0.0.1:${ports.web}/`)) })
  await new Promise(r => server.listen(0, '127.0.0.1', r))
  const context = await browser.newContext({ viewport: { width: 1080, height: 640 }, deviceScaleFactor: 2, colorScheme: 'dark' })
  const page = await context.newPage()

  try {
    await page.goto(`http://127.0.0.1:${server.address().port}/`)
    const shop = page.frameLocator('#shop')
    await shop.getByRole('cell', { name: 'KB-01' }).waitFor({ state: 'visible', timeout: 20_000 })
    await shop.locator('main').evaluate(el => { el.style.margin = '0.7rem auto'; el.style.padding = '0 0.85rem' })
    await sleep(600)

    start(dotnet, ['run', '--no-build', '--project', path.join(root, 'src', 'ClickToHandler.Collector'), '--',
      '--urls', `http://127.0.0.1:${ports.collector}`, '--source-root', shopRoot, '--editor', 'vscode', '--editor-command', process.execPath])
    await waitHttp(`http://127.0.0.1:${ports.collector}/api/info`)
    await page.locator('#viewer').evaluate((el, url) => { el.src = url }, `http://127.0.0.1:${ports.collector}/`)
    const viewer = page.frameLocator('#viewer')
    await viewer.getByRole('status', { name: 'Live connection' }).filter({ hasText: 'Live' }).waitFor({ timeout: 20_000 })

    const drag = async (name, dx) => {
      const b = await viewer.getByRole('separator', { name }).boundingBox()
      await page.mouse.move(b.x + b.width / 2, b.y + b.height / 2)
      await page.mouse.down(); await page.mouse.move(b.x + dx, b.y + b.height / 2, { steps: 6 }); await page.mouse.up()
    }
    await drag('Resize activity list', 34); await drag('Resize inspector', -18); await sleep(200)

    let frameIdx = 0, pos = { x: 60, y: 580 }
    const snap = async () => page.screenshot({ path: path.join(tmpDir, `f${String(frameIdx++).padStart(4, '0')}.png`) })
    const hold = async n => { for (let i = 0; i < n; i++) { await snap(); await sleep(65) } }
    const setPtr = (x, y) => page.evaluate(([px, py]) => { document.getElementById('ptr').style.transform = `translate(${px}px,${py}px)` }, [x, y])
    const moveTo = async (tx, ty, steps = 10) => {
      const { x: sx, y: sy } = pos
      for (let i = 1; i <= steps; i++) {
        const t = i / steps, e = t < 0.5 ? 2 * t * t : 1 - ((-2 * t + 2) ** 2) / 2
        pos = { x: sx + (tx - sx) * e, y: sy + (ty - sy) * e }; await setPtr(pos.x, pos.y); await snap()
      }
    }
    const clickRipple = async fn => {
      await fn()
      for (const [s, o] of [[0.35, 0.95], [0.8, 0.72], [1.2, 0.35], [1.55, 0]]) {
        await page.evaluate(([rx, ry, sc, op]) => {
          const r = document.getElementById('rip'); r.style.opacity = String(op); r.style.transform = `translate(${rx - 17}px,${ry - 17}px) scale(${sc})`
        }, [pos.x, pos.y, s, o]); await snap()
      }
    }

    await setPtr(pos.x, pos.y); await hold(7)
    const createBtn = shop.getByRole('button', { name: 'Create Order', exact: true }), cb = await createBtn.boundingBox()
    await moveTo(cb.x + cb.width * 0.55, cb.y + cb.height * 0.55, 10); await hold(2)
    await clickRipple(async () => {
      await createBtn.click()
      await viewer.getByRole('main', { name: 'Trace' }).getByText('Create order', { exact: true }).first().waitFor({ timeout: 15_000 })
      await viewer.getByRole('tree', { name: 'Execution tree' }).getByRole('treeitem').filter({ hasText: 'INSERT orders' }).waitFor({ timeout: 15_000 })
      await viewer.getByRole('complementary', { name: 'Inspector' }).locator('.monaco-editor').filter({ hasText: 'CreateOrder' }).waitFor({ timeout: 15_000 })
    })
    await hold(34)
    const oosBtn = shop.getByRole('button', { name: 'Create Order (out of stock)' }), oosb = await oosBtn.boundingBox()
    await moveTo(oosb.x + oosb.width * 0.52, oosb.y + oosb.height * 0.55, 9); await hold(2)
    await clickRipple(async () => {
      await oosBtn.click()
      await viewer.getByRole('main', { name: 'Trace' }).getByText('Create order (out of stock)', { exact: true }).first().waitFor({ timeout: 15_000 })
      await viewer.getByRole('complementary', { name: 'Inspector' }).getByRole('region', { name: 'Exception' }).filter({ hasText: 'Out of stock' }).waitFor({ timeout: 15_000 })
      await viewer.getByRole('complementary', { name: 'Inspector' }).locator('.cth-thrown').waitFor({ timeout: 15_000 })
    })
    await hold(36)
    const openBtn = viewer.getByRole('complementary', { name: 'Inspector' }).getByRole('button', { name: 'Open in VS Code' }), ob = await openBtn.boundingBox()
    await moveTo(ob.x + ob.width * 0.52, ob.y + ob.height * 0.55, 12)
    await page.mouse.move(ob.x + ob.width * 0.52, ob.y + ob.height * 0.55); await hold(14)

    fs.mkdirSync(path.join(root, 'docs', 'images'), { recursive: true })
    const gifOut = path.join(root, 'docs', 'images', 'demo.gif'), pal = path.join(tmpDir, 'palette.png')
    run('ffmpeg', ['-y', '-framerate', '12', '-i', path.join(tmpDir, 'f%04d.png'), '-vf', 'scale=1080:-1:flags=lanczos,palettegen=max_colors=256:stats_mode=full', pal])
    run('ffmpeg', ['-y', '-framerate', '12', '-i', path.join(tmpDir, 'f%04d.png'), '-i', pal, '-lavfi', 'scale=1080:-1:flags=lanczos[x];[x][1:v]paletteuse=dither=sierra2_4a:diff_mode=rectangle', '-loop', '0', gifOut])
    // The steps, and below them the line that threw.
    const wide = await browser.newContext({ viewport: { width: 1500, height: 900 }, deviceScaleFactor: 2, colorScheme: 'dark' }), wp = await wide.newPage()
    await wp.goto(`http://127.0.0.1:${ports.collector}/`)
    const trace = wp.getByRole('main', { name: 'Trace' }), inspector = wp.getByRole('complementary', { name: 'Inspector' })
    await trace.getByText('Create order (out of stock)', { exact: true }).first().waitFor({ timeout: 15_000 })
    await inspector.locator('.cth-thrown').waitFor({ timeout: 15_000 })
    const separatorTo = async x => {
      const s = await wp.getByRole('separator', { name: 'Resize inspector' }).boundingBox()
      await wp.mouse.move(s.x + s.width / 2, 450); await wp.mouse.down(); await wp.mouse.move(x, 450, { steps: 6 }); await wp.mouse.up()
      await wp.mouse.move(5, 5); await sleep(300)
    }
    const cut = async (x, y, height) => `data:image/png;base64,${(await wp.screenshot({ clip: { x, y, width: 638, height } })).toString('base64')}`
    const top = await trace.boundingBox()
    await separatorTo(top.x + 640)
    const last = await wp.getByRole('treeitem').last().boundingBox(), tree = await cut(top.x, top.y, last.y + last.height - top.y + 4)
    await separatorTo(780)
    const line = await inspector.locator('.cth-thrown').boundingBox(), editor = await inspector.locator('.monaco-editor').boundingBox()
    const label = await inspector.getByText('Thrown here').boundingBox()
    const where = await cut(label.x, label.y - 20, 38), source = await cut(editor.x, line.y - 5 * line.height, 7 * line.height)
    await wide.close()
    const card = await browser.newPage({ viewport: { width: 1280, height: 640 }, deviceScaleFactor: 1 })
    await card.setContent(socialHtml(tree, where, source))
    await card.screenshot({ path: path.join(root, 'docs', 'images', 'social-preview.png') })
    console.log(`demo.gif: ${(fs.statSync(gifOut).size / 1024).toFixed(0)} KB, ${frameIdx} frames (${(frameIdx / 12).toFixed(1)} s)`)
    console.log(`social-preview.png: ${(fs.statSync(path.join(root, 'docs', 'images', 'social-preview.png')).size / 1024).toFixed(0)} KB`)
  } finally { await browser.close(); server.close() }
}
main().catch(err => { console.error(err); process.exitCode = 1 }).finally(cleanup)
