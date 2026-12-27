#!/usr/bin/env node
// Local stand-in for the Anthropic Messages API: records request bodies and answers "ok", so that a client can be tested
// without an account. Listens on loopback only and never stores headers.
// Usage: model-stub.js OUT_DIR PORT ['{"name":"Bash","input":{...}}']   (the tool call is requested once)
'use strict';
const fs = require('fs');
const http = require('http');

const [dir, port, toolCall] = process.argv.slice(2);
if (!dir || !/^\d+$/.test(port || '')) {
  console.error('usage: model-stub.js OUT_DIR PORT [TOOL_CALL_JSON]');
  process.exit(2);
}
const tool = toolCall ? JSON.parse(toolCall) : null;
fs.mkdirSync(dir, { recursive: true, mode: 0o700 });
let count = 0;

http.createServer((req, res) => {
  const chunks = [];
  req.on('data', (c) => chunks.push(c));
  req.on('end', () => {
    const raw = Buffer.concat(chunks).toString();
    const json = (o) => { res.writeHead(200, { 'content-type': 'application/json' }); res.end(JSON.stringify(o)); };
    if (!/^\/v1\/messages(\?|$)/.test(req.url)) return json({ input_tokens: 1 });

    const body = JSON.parse(raw || '{}');
    const id = count++;
    fs.writeFileSync(`${dir}/req${id}.json`, raw, { mode: 0o600 });

    const called = JSON.stringify(body.messages || []).includes('toolu_stub');
    const offered = (body.tools || []).some((t) => tool && t.name === tool.name);
    const block = tool && offered && !called
      ? { type: 'tool_use', id: 'toolu_stub', name: tool.name, input: tool.input || {} }
      : { type: 'text', text: 'ok' };
    const stop = block.type === 'tool_use' ? 'tool_use' : 'end_turn';
    const usage = { input_tokens: 1, output_tokens: 1 };
    const message = { id: `msg_${id}`, type: 'message', role: 'assistant', model: body.model, usage };
    if (!body.stream) return json({ ...message, content: [block], stop_reason: stop });

    res.writeHead(200, { 'content-type': 'text/event-stream' });
    const send = (type, data) => res.write(`event: ${type}\ndata: ${JSON.stringify({ type, ...data })}\n\n`);
    send('message_start', { message: { ...message, content: [], stop_reason: null } });
    if (block.type === 'tool_use') {
      send('content_block_start', { index: 0, content_block: { ...block, input: {} } });
      send('content_block_delta', { index: 0, delta: { type: 'input_json_delta', partial_json: JSON.stringify(block.input) } });
    } else {
      send('content_block_start', { index: 0, content_block: { type: 'text', text: '' } });
      send('content_block_delta', { index: 0, delta: { type: 'text_delta', text: block.text } });
    }
    send('content_block_stop', { index: 0 });
    send('message_delta', { delta: { stop_reason: stop }, usage: { output_tokens: 1 } });
    send('message_stop', {});
    res.end();
  });
}).listen(Number(port), '127.0.0.1', () => console.error(`model stub on 127.0.0.1:${port}, writing to ${dir}`));
