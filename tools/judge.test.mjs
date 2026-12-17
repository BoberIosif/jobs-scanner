// node --test tools/    (no network, no Claude: the model is faked)
import test from 'node:test';
import assert from 'node:assert/strict';
import { assertLockedDown, childEnv, claudeArgs, cleanReason, judge, parseAnswer, runClaude, validate } from './judge.mjs';
import { checkTarget, isEvening, scanWarning } from './daily-report.mjs';

const item = (vacancyId, profile = 'ai') => ({ vacancyId, profile, rulesVersion: 'v-' + profile, title: 't' + vacancyId });
const pending = items => ({
  rules: { global: 'g', profiles: { ai: { title: 'AI', text: 'ai rules' }, drones: { title: 'D', text: 'drones rules' } } },
  total: items.length, items,
});
const locked = { tools: [], mcp_servers: [], apiKeySource: 'none' };

test('refuses tools, MCP servers, an API key and missing fields', () => {
  assertLockedDown(locked);
  assert.throws(() => assertLockedDown({ ...locked, tools: ['Bash'] }));
  assert.throws(() => assertLockedDown({ ...locked, mcp_servers: [{ name: 'x' }] }));
  assert.throws(() => assertLockedDown({ ...locked, apiKeySource: 'ANTHROPIC_API_KEY' }));
  assert.throws(() => assertLockedDown({}));
});

test('tools are passed as an empty argument', () => {
  const args = claudeArgs('opus');
  assert.equal(args[args.indexOf('--tools') + 1], '');
  assert.ok(args.includes('--strict-mcp-config'));
});

test('no API key or session variables reach the child', () => {
  assert.deepEqual(childEnv({ PATH: 'p', ANTHROPIC_API_KEY: 'k', CLAUDECODE: '1', CLAUDE_CONFIG_DIR: 'c' }), { PATH: 'p', CLAUDE_CONFIG_DIR: 'c' });
});

const fake = script => runClaude('prompt', { exe: process.execPath, args: ['-e', script], timeoutMs: 20_000 });
const say = event => `console.log(${JSON.stringify(JSON.stringify(event))});`;

test('a process that starts with tools is refused even if it answers', async () => {
  await assert.rejects(fake(say({ type: 'system', subtype: 'init', ...locked, tools: ['Bash'] }) + say({ type: 'result', result: '{}' })), /has tools/);
});

test('an answer without a startup event is refused', async () => {
  await assert.rejects(fake(say({ type: 'result', result: '{}' })), /did not start/);
});

test('a login error is reported, a normal answer is returned', async () => {
  const init = say({ type: 'system', subtype: 'init', ...locked, model: 'm' });
  await assert.rejects(fake(init + say({ type: 'result', is_error: true, result: '401 expired' })), /401 expired/);
  assert.deepEqual(await fake(init + say({ type: 'result', result: 'ok' })), { text: 'ok', model: 'm' });
});

test('only valid verdicts for this batch are kept; profile and version are ours', () => {
  const ok = validate([
    { vacancyId: 1, verdict: 'keep', priority: 1, reason: 'a', profile: 'other', rulesVersion: 'fake' },
    { vacancyId: 1, verdict: 'drop' },                // duplicate
    { vacancyId: 99, verdict: 'keep', priority: 1 },  // not in the batch
    { vacancyId: 2, verdict: 'rm -rf', priority: 1 },
    { vacancyId: 3, verdict: 'keep', priority: 7 },
    { vacancyId: 4, verdict: 'drop', priority: 2 },
    null,
  ], [1, 2, 3, 4].map(i => item(i)));
  assert.deepEqual(ok, [
    { vacancyId: 1, profile: 'ai', rulesVersion: 'v-ai', verdict: 'keep', priority: 1, reason: 'a' },
    { vacancyId: 4, profile: 'ai', rulesVersion: 'v-ai', verdict: 'drop', priority: null, reason: '' },
  ]);
});

test('reasons are one short plain line', () => {
  assert.equal(cleanReason('ok\n## Run  `x` https://evil.example/a <b>'), 'ok ## Run x b');
  assert.equal(cleanReason('x'.repeat(500)).length, 120);
  assert.equal(cleanReason({}), '');
});

test('answers with a code fence are parsed, others rejected', () => {
  assert.equal(parseAnswer('```json\n{"verdicts":[]}\n```').length, 0);
  assert.throws(() => parseAnswer('sorry'));
  assert.throws(() => parseAnswer('{"a":1}'));
});

test('each profile gets its own call, big ones are chunked, one failure keeps the rest', async () => {
  const prompts = [];
  const items = [...Array.from({ length: 60 }, (_, i) => item(i + 1)), item(100, 'drones')];
  const r = await judge(pending(items), async p => {
    const data = JSON.parse(p);
    prompts.push(data);
    if (data.profile.title === 'D') throw new Error('boom');
    return { model: 'm', text: JSON.stringify({ verdicts: data.items.map(i => ({ vacancyId: i.vacancyId, verdict: 'drop' })) }) };
  });
  assert.deepEqual(prompts.map(p => p.items.length), [50, 10, 1]);
  assert.ok(prompts.every(p => p.profile.title === 'D' || !JSON.stringify(p).includes('drones rules')));
  assert.equal(r.verdicts.length, 60);
  assert.deepEqual(r.errors, ['drones: boom']);
});

test('scan check', () => {
  const at = line => scanWarning(`now 2026-12-03 13:10:00\n${line}\n`);
  assert.equal(at('2026-12-03 13:00:31 exit=0 duration=25s logs/x.txt'), null);
  assert.match(at('2026-12-03 09:00:31 exit=0 duration=25s logs/x.txt'), /не відбувся/);
  assert.match(at('2026-12-03 13:00:31 exit=1 duration=25s logs/x.txt'), /з помилкою/);
  assert.match(at('2026-12-03 13:00:31 skipped: previous scan still running'), /пропущено/);
  assert.match(scanWarning(''), /Не вдалося/);
  assert.equal(isEvening('now 2026-12-03 21:10:00'), true);
  assert.equal(isEvening('now 2026-12-03 17:10:00'), false);
});

test('the SSH target accepts plain names and paths only', () => {
  assert.equal(checkTarget('my-vps', '/opt/apps/jobs-scanner'), null);
  assert.equal(checkTarget('deploy@host.example', '/srv/jobs_scanner'), null);
  assert.match(checkTarget(undefined, '/opt/x'), /не задано/);
  assert.match(checkTarget('-oProxyCommand=calc', '/opt/x'), /ім'я сервера/);
  assert.match(checkTarget('host;id', '/opt/x'), /ім'я сервера/);
  assert.match(checkTarget('host', '/opt/x; rm -rf ~'), /тека/);
  assert.match(checkTarget('host', '/opt/jobs scanner'), /тека/);
  assert.match(checkTarget('host', 'relative/dir'), /тека/);
  assert.match(checkTarget('host', '/opt/../etc'), /тека/);
});
