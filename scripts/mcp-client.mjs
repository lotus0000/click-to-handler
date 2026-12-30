// A minimal MCP client over stdin and stdout, for the checks only. It fails on any line on stdout that is not a protocol
// message.
import { spawn } from 'node:child_process'
import { createInterface } from 'node:readline'

/** Starts the server and does the handshake. */
export async function connectMcp(command, args, options = {}) {
  const child = spawn(command, args, { stdio: ['pipe', 'pipe', 'inherit'], windowsHide: true, ...options })
  const waiting = new Map()
  const failAll = error => {
    for (const { reject } of waiting.values()) reject(error)
    waiting.clear()
  }
  let broken = null
  let nextId = 1
  const exited = new Promise(resolve => child.on('exit', code => resolve(code)))
  void exited.then(code => failAll(new Error(`The MCP server ended with code ${code}.`)))
  child.on('error', failAll)
  createInterface({ input: child.stdout }).on('line', line => {
    let message
    try {
      message = JSON.parse(line)
      if (message.jsonrpc !== '2.0') throw new Error('no protocol message')
    } catch {
      broken = new Error(`Not a protocol message on stdout: ${line}`)
      failAll(broken)
      return
    }
    const answer = waiting.get(message.id)
    if (!answer) return
    waiting.delete(message.id)
    if (message.error) answer.reject(new Error(JSON.stringify(message.error)))
    else answer.resolve(message.result)
  })

  const send = message => child.stdin.write(`${JSON.stringify({ jsonrpc: '2.0', ...message })}\n`)
  const request = (method, params = {}) =>
    new Promise((resolve, reject) => {
      if (broken) return reject(broken)
      const id = nextId++
      const timer = setTimeout(() => reject(new Error(`No answer to ${method} within 90 s.`)), 90_000)
      timer.unref()
      waiting.set(id, {
        resolve: value => { clearTimeout(timer); resolve(value) },
        reject: error => { clearTimeout(timer); reject(error) },
      })
      send({ id, method, params })
    })

  const server = await request('initialize', {
    protocolVersion: '2025-06-18',
    capabilities: {},
    clientInfo: { name: 'click-to-handler-check', version: '1' },
  })
  send({ method: 'notifications/initialized' })
  return {
    server,
    request,
    /** The text a tool answers with. */
    async call(name, args = {}) {
      const result = await request('tools/call', { name, arguments: args })
      return { text: result.content.map(c => c.text).join('\n'), isError: result.isError === true }
    },
    /** Closes stdin; returns the exit code and how long the process took to end. */
    async close() {
      const start = Date.now()
      child.stdin.end()
      const code = await exited
      if (broken) throw broken
      return { code, ms: Date.now() - start }
    },
    kill: () => child.kill('SIGKILL'),
  }
}
