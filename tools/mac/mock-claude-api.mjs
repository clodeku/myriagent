// 假的 Claude API（只聽 127.0.0.1）：讓真的 claude CLI 不必登入、不用額度就能走完整條對話，用來在 Mac 上驗 app。
//   node mock-claude-api.mjs <埠> <設定資料夾>
// 會在 <設定資料夾> 寫 settings.json（apiKeyHelper＋ANTHROPIC_BASE_URL），app 以 CLAUDE_CONFIG_DIR 指到它。
// 使用者訊息的第一個 @@ 決定代理做什麼（其他一律逐字回一段中文）：
//   @@bash <指令>        開一個 Bash 工具（結束後回報輸出）
//   @@background <指令>  同上，run_in_background
//   @@write <檔名>       寫檔（相對於工作資料夾）
//   @@ask                AskUserQuestion
//   @@say <文字>         照樣回這段文字（可以放 Markdown、圖片路徑）
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';

const [port, configDir] = [Number(process.argv[2]), process.argv[3]];
fs.mkdirSync(configDir, { recursive: true });
fs.writeFileSync(path.join(configDir, 'settings.json'), JSON.stringify({
  apiKeyHelper: 'echo mock-key',
  env: { ANTHROPIC_BASE_URL: `http://127.0.0.1:${port}`, CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC: '1' },
}, null, 1));

const sleep = ms => new Promise(r => setTimeout(r, ms));
const textOf = c => typeof c === 'string' ? c : (c ?? []).map(b => b.type === 'text' ? b.text : '').join('\n');

/** 這一次請求要回的內容區塊 */
function plan(body) {
  const messages = body.messages ?? [];
  const last = messages.at(-1);
  const results = Array.isArray(last?.content) ? last.content.filter(b => b.type === 'tool_result') : [];
  if (results.length)
    return [{ type: 'text', text: `工具做完了，結果是：\n\n\`\`\`\n${results.map(r => textOf(r.content)).join('\n').slice(0, 1500)}\n\`\`\`` }];
  const said = [...messages].reverse().filter(m => m.role === 'user').map(m => textOf(m.content)).find(t => t.includes('@@')) ?? '';
  const [, verb, rest = ''] = /@@(\w+)[ \t]*([\s\S]*)/.exec(said) ?? [];
  const has = name => (body.tools ?? []).some(t => t.name === name);
  const tool = (name, input) => [{ type: 'text', text: '我來處理。' }, { type: 'tool_use', name, input }];
  if (verb === 'say') return [{ type: 'text', text: rest }];
  if ((verb === 'bash' || verb === 'background') && has('Bash'))
    return tool('Bash', { command: rest.trim(), description: '測試指令', ...(verb === 'background' ? { run_in_background: true } : {}) });
  if (verb === 'write' && has('Write')) {
    const cwd = /(?:Primary working directory|Working directory): (.+)/.exec(JSON.stringify(body.system ?? '') + textOf(messages[0]?.content))?.[1]?.split('\\n')[0] ?? '/tmp';
    return tool('Write', { file_path: path.posix.join(cwd.trim(), rest.trim()), content: '第一行\n第二行\n' });
  }
  if (verb === 'ask' && has('AskUserQuestion'))
    return tool('AskUserQuestion', { questions: [{ question: '要用哪一種做法？', header: '做法', multiSelect: false,
      options: [{ label: '甲案', description: '快' }, { label: '乙案', description: '穩' }] }] });
  return [{ type: 'text', text: '這是假的 API 回的一段話，**逐字**送出，用來看串流的畫面。\n\n- 第一點\n- 第二點\n\n```js\nconsole.log("嗨");\n```\n' }];
}

http.createServer(async (req, res) => {
  let raw = '';
  for await (const chunk of req) raw += chunk;
  console.log(new Date().toISOString().slice(11, 23), req.method, req.url, raw.length);
  if (!req.url.startsWith('/v1/messages')) { res.writeHead(404, { 'content-type': 'application/json' }); res.end('{"type":"error","error":{"type":"not_found_error","message":"mock"}}'); return; }
  const body = JSON.parse(raw || '{}');
  if (req.url.includes('count_tokens')) { res.writeHead(200, { 'content-type': 'application/json' }); res.end('{"input_tokens":1234}'); return; }
  const blocks = plan(body);
  const id = 'msg_' + Date.now().toString(36) + Math.random().toString(36).slice(2, 8);
  const usage = { input_tokens: 1200, output_tokens: 1, cache_creation_input_tokens: 0, cache_read_input_tokens: 800 };
  const stop = blocks.some(b => b.type === 'tool_use') ? 'tool_use' : 'end_turn';
  const toolId = i => `toolu_${id.slice(4)}${i}`;
  if (!body.stream) {
    res.writeHead(200, { 'content-type': 'application/json' });
    res.end(JSON.stringify({ id, type: 'message', role: 'assistant', model: body.model, stop_reason: stop, stop_sequence: null, usage: { ...usage, output_tokens: 40 },
      content: blocks.map((b, i) => b.type === 'tool_use' ? { ...b, id: toolId(i) } : b) }));
    return;
  }
  res.writeHead(200, { 'content-type': 'text/event-stream', 'cache-control': 'no-cache' });
  const send = (type, data) => res.write(`event: ${type}\ndata: ${JSON.stringify({ type, ...data })}\n\n`);
  send('message_start', { message: { id, type: 'message', role: 'assistant', model: body.model, content: [], stop_reason: null, stop_sequence: null, usage } });
  let index = 0;
  for (const b of blocks) {
    if (b.type === 'text') {
      send('content_block_start', { index, content_block: { type: 'text', text: '' } });
      for (const part of b.text.match(/[\s\S]{1,6}/g) ?? []) { send('content_block_delta', { index, delta: { type: 'text_delta', text: part } }); await sleep(25); }
    } else {
      send('content_block_start', { index, content_block: { type: 'tool_use', id: toolId(index), name: b.name, input: {} } });
      send('content_block_delta', { index, delta: { type: 'input_json_delta', partial_json: JSON.stringify(b.input) } });
    }
    send('content_block_stop', { index });
    index++;
  }
  send('message_delta', { delta: { stop_reason: stop, stop_sequence: null }, usage: { output_tokens: 60 } });
  send('message_stop', {});
  res.end();
}).listen(port, '127.0.0.1', () => console.log('mock on', port));
