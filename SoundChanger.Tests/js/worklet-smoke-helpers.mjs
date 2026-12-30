import assert from 'node:assert/strict';

const MAX_HEAP_GROWTH_BYTES = 65536;
const MAX_ROUNDS = 5;
const QUANTA_PER_ROUND = 10000;

export function assertBoundedHeapGrowth(runQuanta, callLabel = 'calls') {
  assert.equal(typeof globalThis.gc, 'function', 'Run with node --expose-gc');
  let growth = Infinity;
  for (let round = 0; round < MAX_ROUNDS && growth >= MAX_HEAP_GROWTH_BYTES; round += 1) {
    globalThis.gc();
    const before = process.memoryUsage().heapUsed;
    runQuanta(QUANTA_PER_ROUND);
    growth = Math.min(growth, process.memoryUsage().heapUsed - before);
  }
  assert.ok(
    growth < MAX_HEAP_GROWTH_BYTES,
    `Expected < 64 KB heap growth over 10,000 ${callLabel} in one of 5 rounds, got ${growth} bytes`
  );
}
