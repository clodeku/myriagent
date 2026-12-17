// realcopy-growth.mjs、realcopy-stream.mjs 共用：錄一段追蹤，列主執行緒各階段（最外層的事件）的時間、每次樣式重算動到幾個元素、
// （invalidation）樣式失效的原因與觸發的程式。
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

export async function phases(cdp, secs, invalidation) {
  // 主執行緒各階段的時間（最外層的事件）、每次樣式重算動到幾個元素、（--inv）樣式失效的原因與觸發的程式
  const events = [];
  const onData = (d) => events.push(...d.value);
  cdp.on('Tracing.dataCollected', onData);
  const done = new Promise((r) => cdp.once('Tracing.tracingComplete', r));
  const cats = ['devtools.timeline', 'disabled-by-default-devtools.timeline', 'blink', 'v8'];
  if (invalidation) cats.push('disabled-by-default-devtools.timeline.invalidationTracking', 'disabled-by-default-devtools.timeline.stack');
  await cdp.send('Tracing.start', { transferMode: 'ReportEvents', traceConfig: { includedCategories: cats, excludedCategories: ['*'] } });
  await sleep(secs * 1000);
  await cdp.send('Tracing.end');
  await done;
  cdp.off('Tracing.dataCollected', onData);
  const mains = new Set();
  for (const e of events) if (e.name === 'thread_name' && e.args && e.args.name === 'CrRendererMain') mains.add(e.pid + ':' + e.tid);
  const NAMES = new Set(['UpdateLayoutTree', 'Layout', 'PrePaint', 'Paint', 'Layerize', 'PaintArtifactCompositor::Update', 'Commit', 'FunctionCall', 'EvaluateScript', 'RunMicrotasks', 'TimerFire', 'FireAnimationFrame', 'EventDispatch', 'HitTest', 'MajorGC', 'MinorGC', 'V8.GCIncrementalMarking', 'BlinkGC.AtomicPhase', 'UpdateLayer', 'ScrollLayer', 'ResizeObserverController::BroadcastObservations', 'IntersectionObserverController::ComputeIntersections', 'ParseHTML', 'Document::updateStyleAndLayoutTree', 'LocalFrameView::RunPostLayoutIntersectionObserverSteps']);
  const total = new Map(), count = new Map();
  let recalcs = 0, elements = 0, maxEl = 0, runTask = 0;
  const forced = new Map(), reasons = new Map();
  const top = (st) => (st && st[0] ? `${st[0].functionName || '?'} ${String(st[0].url || '').split('/').pop()}:${st[0].lineNumber + 1}` : '-');
  const bump = (m, k, n = 1) => m.set(k, (m.get(k) || 0) + n);
  for (const e of events) {
    if (!mains.has(e.pid + ':' + e.tid)) continue;
    if (e.name === 'RunTask' && e.ph === 'X') runTask += e.dur / 1000;
    if (e.ph === 'X' && NAMES.has(e.name)) { bump(total, e.name, e.dur / 1000); bump(count, e.name); }
    if (e.name === 'UpdateLayoutTree' && (e.ph === 'X' || e.ph === 'B')) {
      recalcs++;
      const n = (e.args && e.args.elementCount) || 0;
      elements += n; maxEl = Math.max(maxEl, n);
      const st = e.args && e.args.beginData && e.args.beginData.stackTrace;
      if (st && st.length) bump(forced, top(st));
    }
    if (e.name === 'StyleRecalcInvalidationTracking' || e.name === 'StyleInvalidatorInvalidationTracking') {
      const d = (e.args && e.args.data) || {};
      const node = d.nodeName || '?';
      bump(reasons, `${e.name.replace('InvalidationTracking', '')} ${d.reason || d.invalidatedSelectorId || ''} ${d.extraData ? String(d.extraData).slice(0, 30) : ''} @ ${node.slice(0, 40)} <- ${top(d.stackTrace)}`);
    }
  }
  console.log(`main RunTask ${(runTask / secs).toFixed(0)} ms/s; style recalcs ${(recalcs / secs).toFixed(1)}/s, elements/recalc avg ${(elements / Math.max(1, recalcs)).toFixed(0)} max ${maxEl}`);
  for (const [k, t] of [...total].sort((a, b) => b[1] - a[1])) console.log(`${(t / secs).toFixed(1).padStart(8)} ms/s ${String(count.get(k)).padStart(6)}×  ${k}`);
  if (forced.size) { console.log('forced style recalcs (JS):'); for (const [k, n] of [...forced].sort((a, b) => b[1] - a[1]).slice(0, 10)) console.log(`  ${n}× ${k}`); }
  if (reasons.size) { console.log('invalidations:'); for (const [k, n] of [...reasons].sort((a, b) => b[1] - a[1]).slice(0, 25)) console.log(`  ${n}× ${k}`); }
}
