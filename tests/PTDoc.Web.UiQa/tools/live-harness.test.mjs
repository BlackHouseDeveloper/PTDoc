import assert from 'node:assert/strict';
import { mkdtemp, readFile, stat, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { createLiveSessionProvider } from './live-sessions.mjs';
import { startFaultProxy } from './fault-proxy.mjs';
import {
  allocateUniqueLoopbackPorts,
  createDisposableDatabase,
  liveRunOptions,
  removeDisposableDirectory,
  sanitizeLog,
  startProcess,
  stopProcess,
  writeEvidenceIndex
} from './live-harness.mjs';

const localOrigin = 'http://127.0.0.1:5145';
const localFixtures = {
  PTDOC_UI_QA_ADMIN_USERNAME: 'example-admin',
  PTDOC_UI_QA_PT_USERNAME: 'example-pt',
  PTDOC_UI_QA_PIN: 'fixture-only'
};

test('local sessions use distinct Web and API sign-ins for PT and both Admin editors', async () => {
  let requests = 0;
  const getSession = createLiveSessionProvider(localOrigin, localFixtures, async (url, options) => {
    requests++;
    assert.equal(url.origin, localOrigin);
    assert.equal(options.redirect, 'manual');
    if (url.pathname === '/auth/login') {
      return new Response(null, { status: 302, headers: {
        location: '/', 'set-cookie': `session=test-${requests}=; HttpOnly; Path=/`
      } });
    }
    assert.equal(url.pathname, '/api/v1/auth/pin-login');
    const role = JSON.parse(options.body).username === 'example-pt' ? 'PT' : 'Admin';
    return Response.json({ status: 'Success', role, token: `test-${requests}` });
  });
  const sessions = { pt: await getSession('pt'), admin: await getSession('admin'), secondAdmin: await getSession('secondAdmin') };
  assert.equal(requests, 6);
  assert.equal(sessions.pt.cookies[0].value, 'test-1=');
  assert.equal(sessions.pt.cookies[0].httpOnly, true);
  assert.notDeepEqual(sessions.admin.cookies, sessions.secondAdmin.cookies);
  assert.notEqual(sessions.admin.token, sessions.secondAdmin.token);
  assert.ok(!JSON.stringify(sessions).includes(localFixtures.PTDOC_UI_QA_PIN));
});

test('replacement workers share fresh sessions and renew stale editors independently', async t => {
  let time = 0;
  let requests = 0;
  const getSession = createLiveSessionProvider(localOrigin, localFixtures, async url => {
    requests++;
    return url.pathname === '/auth/login'
      ? new Response(null, { status: 302, headers: { location: '/', 'set-cookie': `session=test-${requests}` } })
      : Response.json({ status: 'Success', role: 'Admin', token: `test-${requests}` });
  }, () => time);
  const proxy = await startFaultProxy({ upstream: localOrigin, getSession });
  t.after(() => proxy.close());
  const request = (editor, nonce = proxy.nonce) => fetch(`${proxy.controlUrl}/session?editor=${editor}`, {
    method: 'POST', headers: { 'x-ptdoc-live-control': nonce }
  });
  assert.equal((await request('admin', 'wrong')).status, 403);
  assert.equal((await request('invalid')).status, 400);
  assert.equal(requests, 0);
  const first = await request('admin');
  assert.equal(first.headers.get('cache-control'), 'no-store');
  const initial = await first.json();
  assert.equal(initial.origin, localOrigin);
  time = 8 * 60_000;
  const second = await (await request('secondAdmin')).json();
  assert.deepEqual(await (await request('admin')).json(), initial);
  time = 16 * 60_000;
  const refreshed = await (await request('admin')).json();
  assert.notDeepEqual(refreshed.cookies, initial.cookies);
  assert.notEqual(refreshed.token, initial.token);
  assert.deepEqual(await (await request('secondAdmin')).json(), second);
  assert.deepEqual(await (await request('admin')).json(), refreshed);
  assert.equal(requests, 6);
});

test('session setup rejects nonlocal hosts, throttling, incomplete sign-ins and role mismatches', async () => {
  assert.throws(() => createLiveSessionProvider('https://example.test', localFixtures, () => assert.fail()), /loopback/);
  const rejected = async () => new Response(null, { status: 302, headers: { location: '/login?auth_rate_limited=1' } });
  await assert.rejects(createLiveSessionProvider(localOrigin, localFixtures, rejected)('pt'), /rate limited/);
  for (const body of [{ status: 'RequiresPinChange' }, { status: 'Success', role: 'Admin', token: 'wrong-role' }]) {
    await assert.rejects(createLiveSessionProvider(localOrigin, localFixtures, async url =>
      url.pathname === '/auth/login'
        ? new Response(null, { status: 302, headers: { location: '/', 'set-cookie': 'session=test' } })
        : Response.json(body))('pt'), /expected role/);
  }
});

test('local hosts use the existing Debug build unless Release is requested', () => {
  const options = liveRunOptions(['--headed']);
  assert.equal(options.buildConfiguration, 'Debug');
  assert.deepEqual(options.hostArgs, ['run', '--no-build', '--configuration', 'Debug']);
  assert.equal(options.sessionBoundary, false);
  assert.deepEqual(options.playwrightArgs, ['--headed']);
});

test('the Release switch selects prebuilt hosts and preserves Playwright arguments', () => {
  const options = liveRunOptions(['--release', '--session-boundary', '--grep', 'rapid answers', '--headed']);
  assert.equal(options.buildConfiguration, 'Release');
  assert.deepEqual(options.hostArgs, ['run', '--no-build', '--configuration', 'Release']);
  assert.equal(options.sessionBoundary, true);
  assert.deepEqual(options.playwrightArgs, ['--grep', 'rapid answers', '--headed']);
});

test('the evidence index reports a failed run even if no checklist entries were recorded', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'ptdoc-live-index-test-'));
  t.after(() => removeDisposableDirectory(root));
  await writeEvidenceIndex(root, 'failed-chart-run', 1);
  const index = await readFile(path.join(root, 'EVIDENCE_INDEX.md'), 'utf8');
  assert.match(index, /Playwright failed \(exit 1\)/);
  assert.match(index, /playwright\.log/);
  assert.match(index, /No checklist entries/);
});

test('loopback port allocation returns unique candidates', async () => {
  const ports = await allocateUniqueLoopbackPorts(3);
  assert.equal(new Set(ports).size, 3);
  assert.ok(ports.every(port => Number.isInteger(port) && port > 0));
});

test('missing source leaves a valid destination path for SQLite to create', async () => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'ptdoc-live-empty-db-test-'));
  const destination = await createDisposableDatabase(path.join(root, 'missing.db'), path.join(root, 'run'));
  await assert.rejects(() => stat(destination), error => error.code === 'ENOENT');
  await removeDisposableDirectory(root);
});

test('disposable database copy is isolated and cleanup removes the run directory', async () => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'ptdoc-live-harness-test-'));
  const source = path.join(root, 'source.db');
  const disposableDirectory = path.join(root, 'run');
  await writeFile(source, 'source-database');

  const copy = await createDisposableDatabase(source, disposableDirectory);
  await writeFile(copy, 'mutated-copy');

  assert.equal(await readFile(source, 'utf8'), 'source-database');
  assert.equal(await readFile(copy, 'utf8'), 'mutated-copy');
  await removeDisposableDirectory(disposableDirectory);
  await assert.rejects(() => stat(copy), error => error.code === 'ENOENT');
  await removeDisposableDirectory(root);
});

test('an unopenable database with a WAL is never copied inconsistently', async () => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'ptdoc-live-wal-test-'));
  const source = path.join(root, 'source.db');
  await writeFile(source, 'not-a-sqlite-database');
  await writeFile(`${source}-wal`, 'active-wal');
  await assert.rejects(
    () => createDisposableDatabase(source, path.join(root, 'run')),
    /consistent live SQLite backup could not be created while a WAL is present/);
  await removeDisposableDirectory(root);
});

test('process teardown stops a child and writes only sanitized logs', async () => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'ptdoc-live-process-test-'));
  const logPath = path.join(root, 'child.log');
  const child = startProcess(process.execPath, [
    '-e',
    "console.log('Bearer secret-token user@example.test (555) 123-4567'); setInterval(() => {}, 1000)"
  ], { cwd: root, env: process.env, logPath });

  await new Promise(resolve => setTimeout(resolve, 100));
  await stopProcess(child);
  await child.writeSanitizedLog();
  const log = await readFile(logPath, 'utf8');

  assert.match(log, /Bearer \[REDACTED\]/);
  assert.match(log, /\[REDACTED_EMAIL\]/);
  assert.match(log, /\[REDACTED_PHONE\]/);
  assert.doesNotMatch(log, /secret-token|user@example|555/);
  await removeDisposableDirectory(root);
});

test('log sanitizer redacts query and JSON secret fields', () => {
  const sanitized = sanitizeLog('GET /path?token=abc&code=123 {"destination":"person@example.test","otp":"5678"}');
  assert.doesNotMatch(sanitized, /abc|123|person@example|5678/);
  assert.match(sanitized, /\[REDACTED\]/);
});
