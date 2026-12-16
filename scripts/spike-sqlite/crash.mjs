// The SQLite spike's crash check (docs/plans/sqlite.md): kills a seeded sample host with SIGKILL while eight writers edit and
// publish, starts it again over the same file, and checks that every publish the host confirmed is there, that no page is
// half published, and that the file is sound. A killed process, not a lost machine: that depends on fsync (synchronous=FULL).
//   node crash.mjs <folder of the built Example.Cms> <database file, seeded> [rounds]
import { spawn } from 'node:child_process';
import { DatabaseSync } from 'node:sqlite';
const [app, file, rounds = '10'] = process.argv.slice(2);
const base = 'http://localhost:5272', token = 'aru_dev_local_example_token';
const sleep = ms => new Promise(r => setTimeout(r, ms));
const call = async (method, path, body) => {
  const r = await fetch(base + path, { method, headers: { ...(path.startsWith('/api/authoring') ? { authorization: `Bearer ${token}` } : {}), 'content-type': 'application/json' }, body: body && JSON.stringify(body) });
  const json = await r.json();
  if (r.status >= 300) throw new Error(`${method} ${path}: ${r.status} ${JSON.stringify(json).slice(0, 300)}`);
  return json;
};
async function start() {
  const host = spawn('dotnet', ['Example.Cms.dll', '--urls', base], { cwd: app, stdio: 'ignore',
    env: { ...process.env, ASPNETCORE_ENVIRONMENT: 'Development', Blobs__Root: file + '-blobs', ConnectionStrings__aronia: 'Data Source=' + file } });
  for (let i = 0; i < 100; i++) { try { if ((await fetch(base + '/api/query/v1/sites')).ok) return host; } catch { } await sleep(200); }
  host.kill('SIGKILL'); throw new Error('the host did not start');
}
const confirmed = new Map();
let pages = [], n = 0, problems = 0, publishes = 0;
const problem = text => { problems++; console.log('PROBLEM ' + text); };
let host = await start();
process.on('exit', () => host.kill('SIGKILL'));
for (let i = 0; i < 8; i++) {
  const r = await call('POST', '/api/authoring/v1/entries', { type: 'article', site: 'main', fields: { slug: `crash-${Date.now()}-${i}`, heading: '0', summary: '0', publishedOn: '2027-03-05' } });
  await call('POST', `/api/authoring/v1/entries/${r.entry.id}/publish`, {});
  pages.push(r.entry.id); confirmed.set(r.entry.id, 0);
}
for (let round = 1; round <= +rounds; round++) {
  let stop = false, unexpected = null;
  const writers = pages.map(async id => {
    while (!stop) {
      const value = ++n;
      try {
        await call('PATCH', `/api/authoring/v1/entries/${id}`, { set: { heading: String(value), summary: String(value) } });
        await call('POST', `/api/authoring/v1/entries/${id}/publish`, {});
        confirmed.set(id, value); publishes++;
      } catch (e) { if (!stop) unexpected ??= e; if (e.cause) return; }
    }
  });
  await sleep(700 + Math.random() * 1500);
  stop = true; host.kill('SIGKILL');
  await Promise.all(writers);
  if (unexpected) problem(`round ${round}: ${unexpected.message}`);
  host = await start();
  const db = new DatabaseSync(file, { readOnly: true });
  const sound = db.prepare('PRAGMA integrity_check').all().map(r => Object.values(r)[0]).join();
  if (sound !== 'ok') problem(`round ${round}: integrity_check ${sound}`);
  if (db.prepare('PRAGMA foreign_key_check').all().length) problem(`round ${round}: foreign_key_check`);
  if (db.prepare('SELECT count(*) n FROM deferred_checks').get().n) problem(`round ${round}: unchecked rows left`);
  db.close();
  for (const id of pages) {
    const e = await call('GET', `/api/query/v1/entries/${id}`), f = (e.entry ?? e).fields;
    if (f.heading !== f.summary) problem(`round ${round}: ${id} is half published (${f.heading}, ${f.summary})`);
    if (+f.heading < confirmed.get(id)) problem(`round ${round}: ${id} lost a confirmed publish (${f.heading} < ${confirmed.get(id)})`);
  }
}
host.kill('SIGTERM');
console.log(`${rounds} kills, ${publishes} confirmed publishes, ${problems} problems`);
process.exit(problems ? 1 : 0);
