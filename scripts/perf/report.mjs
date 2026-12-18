// Tables of the results of scripts/perf/perf.sh: one run, two compared, and docs/perf/trend.md over the saved ones.
import { mkdirSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join, relative, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

const root = process.env.PERF_ROOT ?? process.cwd(), history = join(root, 'docs/perf/history'), trendFile = join(root, 'docs/perf/trend.md');
const number = n => n === null || n === undefined ? '–' : n >= 100 ? Math.round(n).toLocaleString('en').replaceAll(',', ' ') : n >= 10 ? n.toFixed(1) : n.toFixed(2);
const lines = (head, rows) => [head, head.map(() => '---'), ...rows].map(r => `| ${r.join(' | ')} |`).join('\n') + '\n';
const settings = r => [r.dotnet, r.postgres].filter(Boolean).join(' ');
export const row = r => `${r.time.slice(0, 10)}, commit ${r.commit}${r.label ? `, ${r.label}` : ''}. ${r.machine}. Site: ${r.size}${r.pages ? ` (${r.pages} more pages)` : ''}. ${r.rounds} round(s).${settings(r) ? ` With ${settings(r)}.` : ''}`;

export function table(r) {
  const postgres = r.limits.storage === 'postgres';
  const head = ['Action', 'p50 ms', 'p95 ms', 'Host CPU ms', 'Allocated MB', ...(postgres ? ['Statements', 'Postgres ms'] : []), 'Host at most, MB', ...(postgres ? ['Postgres at most, MB'] : [])];
  return r.failures.map(f => `**Failed**, ${f}\n\n`).join('') +
    lines(head, Object.entries(r.actions).map(([name, a]) => [name, number(a.p50), number(a.p95), number(a.cpuMs), number(a.allocatedMB), ...(postgres ? [number(a.statements), number(a.dbMs)] : []), number(a.peakMB), ...(postgres ? [number(a.postgresPeakMB)] : [])])) + '\n' +
    lines(['Doing nothing', 'Host MB', ...(postgres ? ['Postgres MB'] : []), 'Of it live objects, MB', 'CPU ms/s', 'Allocated KB/s', ...(postgres ? ['Statements/s'] : [])],
      Object.entries(r.memory).map(([name, i]) => [name, number(i.hostMB), ...(postgres ? [number(i.postgresMB)] : []), number(i.heapMB), number(i.cpuMsPerSecond), number(i.allocatedKBPerSecond), ...(postgres ? [number(i.statementsPerSecond)] : [])]));
}

/** Two results side by side. Allocations and statements hardly vary between runs, so a small change there is one; times do. */
function compare(a, b) {
  const change = (x, y, noise) => { if (x === null || y === null || x === undefined || y === undefined) return '–'; const d = x === 0 ? 0 : (y - x) / x; const text = `${number(x)} → ${number(y)} (${d > 0 ? '+' : ''}${Math.round(d * 100)} %)`; return Math.abs(d) > noise ? `**${text}**` : text; };
  let out = `A: ${a.profile}. ${row(a)}\nB: ${b.profile}. ${row(b)}\n`;
  if (a.machine !== b.machine) out += '\nNot the same processor: compare allocations and statements only, not times.\n';
  if (a.profile !== b.profile || a.size !== b.size || a.pages !== b.pages) out += '\nNot the same profile or site.\n';
  const names = Object.keys(b.actions).filter(n => a.actions[n]);
  out += `\n${lines(['Action', 'p50 ms', 'Host CPU ms', 'Allocated MB', 'Statements', 'Host at most, MB'], names.map(n => { const x = a.actions[n], y = b.actions[n]; return [n, change(x.p50, y.p50, 0.3), change(x.cpuMs, y.cpuMs, 0.3), change(x.allocatedMB, y.allocatedMB, 0.05), change(x.statements, y.statements, 0.05), change(x.peakMB, y.peakMB, 0.1)]; }))}`;
  out += `\n${lines(['Doing nothing', 'Host MB', 'Of it live objects, MB', 'CPU ms/s'], Object.keys(b.memory).filter(n => a.memory[n]).map(n => [n, change(a.memory[n].hostMB, b.memory[n].hostMB, 0.1), change(a.memory[n].heapMB, b.memory[n].heapMB, 0.1), change(a.memory[n].cpuMsPerSecond, b.memory[n].cpuMsPerSecond, 0.5)]))}`;
  const gone = Object.keys(a.actions).filter(n => !b.actions[n]), fresh = Object.keys(b.actions).filter(n => !a.actions[n]);
  if (gone.length) out += `\nOnly in A: ${gone.join(', ')}.\n`;
  if (fresh.length) out += `\nOnly in B: ${fresh.join(', ')}.\n`;
  return out + '\nBold: more than one run often differs from the next (times and CPU 30 %, memory 10 %, allocations and statements 5 %).\n';
}

const slug = text => text.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '').slice(0, 40);
export function save(results) {
  mkdirSync(history, { recursive: true });
  // A real site's numbers stay out of the repository: its name and content are its own.
  const kept = results.filter(r => !r.size.startsWith('project '));
  if (kept.length < results.length) console.log('Results of a project are not saved in docs/perf/history.');
  const files = kept.map(r => { const file = join(history, `${r.time.slice(0, 16).replaceAll(':', '')}-${slug(r.label)}-${r.profile}-${slug(r.size)}.json`); writeFileSync(file, JSON.stringify(r, null, 1) + '\n'); return relative(root, file); });
  trend();
  return files;
}

function trend() {
  const all = readdirSync(history).filter(f => f.endsWith('.json')).sort().map(f => JSON.parse(readFileSync(join(history, f), 'utf8')));
  const groups = Map.groupBy(all, r => `${r.profile}, ${r.pages ? `${r.pages} more pages` : 'the small site'}, ${r.machine}${settings(r) ? `, ${settings(r)}` : ''}`);
  const columns = [['First seed', 'seed, first', 'p50', 's'], ['Unchanged seed', 'seed, nothing changed', 'p50'], ['Allocated', 'seed, nothing changed', 'allocatedMB', 'MB'], ['Statements', 'seed, nothing changed', 'statements', ''],
    ['Autosave', 'editor: autosave', 'p50'], ['Publish', 'editor: publish', 'p50'], ['Publish 50', 'publish 50 pages', 'p50'], ['A page', 'site: a page', 'p50'], ['Start', 'start', 'p50']];
  const cell = (r, [, action, key, unit = 'ms']) => { const v = r.actions[action]?.[key]; return v === null || v === undefined ? '–' : unit === 's' ? `${(v / 1000).toFixed(1)} s` : `${number(v)} ${unit}`.trim(); };
  const body = [...groups].map(([name, runs]) => `\n## ${name}\n\n${lines(['Run', ...columns.map(c => c[0]), 'Empty', 'At most', 'After the work'], runs.map(r => [`${r.time.slice(0, 10)} \`${r.commit}\` ${r.label}${r.failures.length ? ` (${r.failures.length} of ${r.rounds} rounds failed)` : ''}`, ...columns.map(c => cell(r, c)),
    `${number(r.memory['started, empty']?.hostMB)} MB`, `${number(Math.max(...Object.values(r.actions).map(a => a.peakMB)))} MB`, `${number(r.memory['after the work']?.hostMB)} MB`]))}`);
  writeFileSync(trendFile, `# Everyday work over time\n\nWritten by \`scripts/perf/perf.sh trend\` from the runs in [history](history): don't edit it. What the columns mean is in [actions.md](actions.md).\nTimes are p50. "Empty", "At most" and "After the work" are the host's memory.\n${body.join('')}`);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const [, , what, a, b] = process.argv, read = f => JSON.parse(readFileSync(resolve(process.env.PERF_CALLER ?? '.', f), 'utf8'));
  if (what === 'trend') trend();
  else if (a && b) console.log(compare(read(a), read(b)));
  else { console.error('usage: scripts/perf/perf.sh compare <a.json> <b.json>'); process.exit(2); }
}
