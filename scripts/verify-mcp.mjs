#!/usr/bin/env node
// Speaks to an installed "click-to-handler mcp" like an MCP client: handshake, tool list, one call, and a clean end.
// Usage: node scripts/verify-mcp.mjs <command> <version> <port>
import { connectMcp } from './mcp-client.mjs'

const [command, version, port] = process.argv.slice(2)
const check = (what, ok) => {
  if (!ok) throw new Error(what)
}

const mcp = await connectMcp(command, ['mcp', '--urls', `http://127.0.0.1:${port}`])
try {
  check('server name and version', mcp.server.serverInfo.name === 'click-to-handler' && mcp.server.serverInfo.version === version)
  const tools = (await mcp.request('tools/list')).tools.map(t => t.name).sort()
  check(`tools: ${tools}`, tools.join() === 'get_trace,list_traces,wait_for_click')
  const { text, isError } = await mcp.call('get_trace')
  check(`get_trace: ${text}`, !isError && text.includes('Nothing has been recorded yet'))
  const page = await fetch(`http://127.0.0.1:${port}/`)
  check('the viewer inside serves its page', (await page.text()).includes('<div id="root">'))
  const { code, ms } = await mcp.close()
  check(`end with code ${code} after ${ms} ms`, code === 0 && ms < 2000)
  check('the port is free again', await fetch(`http://127.0.0.1:${port}/`).then(() => false, () => true))
} catch (error) {
  mcp.kill()
  console.error(`verify-mcp: ${error.message}`)
  process.exit(1)
}
