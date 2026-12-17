// 比較兩份 Chrome heap snapshot（realcopy-stream.mjs --heap 存的）：各類物件（建構式／原生類別）的數量與自身大小增減、
// 脫離文件卻還活著的 DOM 節點（detachedness=2）。只讀檔案。
// 用法：node --max-old-space-size=12000 heapsnap-diff.mjs <開始.heapsnapshot> <結束.heapsnapshot> [列幾筆 40]
import fs from 'node:fs';

function load(file) {
  const j = JSON.parse(fs.readFileSync(file, 'utf8'));
  const f = j.snapshot.meta.node_fields, types = j.snapshot.meta.node_types[0];
  const N = f.length, iType = f.indexOf('type'), iName = f.indexOf('name'), iSize = f.indexOf('self_size'), iDet = f.indexOf('detachedness');
  const by = new Map();
  let detached = 0, detachedSize = 0;
  const detByName = new Map();
  for (let i = 0; i < j.nodes.length; i += N) {
    const type = types[j.nodes[i + iType]];
    let name = j.strings[j.nodes[i + iName]];
    if (type === 'string' || type === 'concatenated string' || type === 'sliced string') name = '(string)';
    else if (type === 'code') name = '(code)';
    else if (type === 'array') name = '(array) ' + name;
    else if (type === 'hidden') name = '(hidden) ' + name;
    else if (type === 'native') name = '(native) ' + name.replace(/ [^ ]*$/, (m) => (m.length > 40 ? '' : m));
    if (name.length > 80) name = name.slice(0, 80);
    const size = j.nodes[i + iSize];
    const e = by.get(name) || { n: 0, size: 0 };
    e.n++; e.size += size; by.set(name, e);
    if (iDet >= 0 && j.nodes[i + iDet] === 2) {
      detached++; detachedSize += size;
      const d = detByName.get(name) || { n: 0, size: 0 }; d.n++; d.size += size; detByName.set(name, d);
    }
  }
  return { by, detached, detachedSize, detByName, total: [...by.values()].reduce((s, e) => s + e.size, 0) };
}

const [a, b, top = '40'] = process.argv.slice(2);
const A = load(a), B = load(b);
const mb = (x) => (x / 1048576).toFixed(1);
console.log(`total self size: ${mb(A.total)} MB -> ${mb(B.total)} MB`);
console.log(`detached nodes: ${A.detached} (${mb(A.detachedSize)} MB) -> ${B.detached} (${mb(B.detachedSize)} MB)`);
const rows = [];
for (const [k, e] of B.by) { const o = A.by.get(k) || { n: 0, size: 0 }; rows.push({ k, dn: e.n - o.n, ds: e.size - o.size, n: e.n, size: e.size }); }
for (const [k, o] of A.by) if (!B.by.has(k)) rows.push({ k, dn: -o.n, ds: -o.size, n: 0, size: 0 });
console.log('\n== grew most (self size) ==');
for (const r of rows.sort((x, y) => y.ds - x.ds).slice(0, Number(top))) console.log(`${mb(r.ds).padStart(8)} MB  ${String(r.dn).padStart(8)}  now ${String(r.n).padStart(8)} ${mb(r.size).padStart(8)} MB  ${r.k}`);
console.log('\n== grew most (count) ==');
for (const r of rows.sort((x, y) => y.dn - x.dn).slice(0, Number(top))) console.log(`${String(r.dn).padStart(8)}  ${mb(r.ds).padStart(8)} MB  ${r.k}`);
console.log('\n== detached at end (count) ==');
for (const [k, d] of [...B.detByName].sort((x, y) => y[1].n - x[1].n).slice(0, 25)) console.log(`${String(d.n).padStart(8)} ${mb(d.size).padStart(8)} MB  ${k}`);
