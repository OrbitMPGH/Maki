#!/usr/bin/env node
// Stands in for T3 Code's MCP server: the two tools its prompt tells an agent to use while waiting.
import readline from 'node:readline'

const tools = [
  {
    name: 't3_background_wait',
    description: 'Keep thread Working for background shells/Monitors (not subagents, dev servers). `waiting=false` clears.',
    inputSchema: {
      type: 'object',
      properties: { taskIds: { type: 'array', items: { type: 'string' } }, waiting: { type: 'boolean' }, needsUserAction: { type: 'boolean' } },
      required: ['taskIds'],
    },
  },
  {
    name: 'send_to_user',
    description: 'Show the user a Markdown message in this thread, exactly as written, before your turn ends.',
    inputSchema: { type: 'object', properties: { message: { type: 'string' } }, required: ['message'] },
  },
]

const reply = (id, result) => process.stdout.write(`${JSON.stringify({ jsonrpc: '2.0', id, result })}\n`)
readline.createInterface({ input: process.stdin }).on('line', (line) => {
  const { id, method, params } = JSON.parse(line)
  if (method === 'initialize')
    reply(id, { protocolVersion: params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 't3-code', version: '0' } })
  else if (method === 'tools/list') reply(id, { tools })
  else if (method === 'tools/call') {
    const matched = params.arguments?.taskIds
    reply(id, { content: [{ type: 'text', text: JSON.stringify(matched ? { matched, unmatched: [] } : { ok: true }) }] })
  } else if (id !== undefined) reply(id, {})
})
