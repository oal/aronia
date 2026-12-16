// The load behind the memory numbers in docs/plans/sqlite.md, against a seeded sample host: optionally makes and publishes
// articles (four writers), then reads listings, a resolve and the tree 6000 times over 16 connections.
//   node load.mjs http://localhost:5271 [articles to make first]
import http from 'node:http';
const [base, make = '0'] = process.argv.slice(2);
const headers = { authorization: 'Bearer aru_dev_local_example_token', 'content-type': 'application/json' };
const report = (what, count, started, times, rest) => {
  times.sort((a, b) => a - b);
  console.log(`${what}: ${(count / (performance.now() - started) * 1000).toFixed(0)}/s p50 ${times[times.length >> 1]?.toFixed(1)} p95 ${times[Math.floor(times.length * .95)]?.toFixed(1)} ms ${rest}`);
};
async function work(what, count, parallel, one) {
  const times = [], statuses = {}; let n = 0; const started = performance.now();
  await Promise.all(Array.from({ length: parallel }, async () => {
    while (n < count) { const i = n++, at = performance.now(), status = await one(i); times.push(performance.now() - at); statuses[status] = (statuses[status] ?? 0) + 1; }
  }));
  report(what, count, started, times, JSON.stringify(statuses));
}
const post = async (path, body) => { const r = await fetch(`${base}/api/authoring/v1${path}`, { method: 'POST', headers, body: JSON.stringify(body) }); return { status: r.status, json: await r.json() }; };
if (+make > 0) await work('create and publish', +make, 4, async i => {
  const r = await post('/entries', { type: 'article', site: 'main', fields: { slug: `bulk-${i}`, heading: `Bulk article ${i}`, summary: 'A summary of some length, as a listing shows it. '.repeat(3), publishedOn: '2027-03-05' } });
  return r.status >= 300 ? r.status : (await post(`/entries/${r.json.entry.id}/publish`, {})).status;
});
const agent = new http.Agent({ keepAlive: true, maxSockets: 16 });
const paths = i => [`/entries?site=main&type=article&limit=${1 + i % 50}`, '/sites/main/resolve?path=/', `/sites/main/tree?limit=${1 + i % 40}`, `/entries?site=main&type=author&limit=${1 + i % 20}`][i % 4];
await work('reads', 6000, 16, i => new Promise(done => http.get(`${base}/api/query/v1${paths(i)}`, { agent }, r => { r.resume(); r.on('end', () => done(r.statusCode)); }).on('error', e => done(e.code))));
agent.destroy();
