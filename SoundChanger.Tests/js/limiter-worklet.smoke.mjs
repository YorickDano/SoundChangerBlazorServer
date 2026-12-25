import assert from 'node:assert/strict';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const SAMPLE_RATE = 48000;
const QUANTUM = 128;

globalThis.sampleRate = SAMPLE_RATE;
globalThis.AudioWorkletProcessor = class {
  constructor() {
    this.port = { onmessage: null };
  }
};
globalThis.registerProcessor = (_name, ctor) => {
  globalThis.LimiterProcessorClass = ctor;
};

const workletPath = path.resolve(
  import.meta.dirname,
  '../../SoundChangerBlazorServer/wwwroot/js/limiter-worklet.js'
);
await import(pathToFileURL(workletPath).href);

const Processor = globalThis.LimiterProcessorClass;
assert.ok(Processor, 'limiter-processor should be registered');

const lookaheadFrames = Math.round(0.005 * SAMPLE_RATE);

function processSignal(inputL, inputR = inputL) {
  const proc = new Processor();
  const totalFrames = inputL.length;
  const paddedFrames = totalFrames + lookaheadFrames;
  const outL = new Float32Array(paddedFrames);
  const outR = new Float32Array(paddedFrames);
  const chunkInL = new Float32Array(QUANTUM);
  const chunkInR = new Float32Array(QUANTUM);
  const chunkOutL = new Float32Array(QUANTUM);
  const chunkOutR = new Float32Array(QUANTUM);
  const inputs = [[chunkInL, chunkInR]];
  const outputs = [[chunkOutL, chunkOutR]];

  for (let offset = 0; offset < paddedFrames; offset += QUANTUM) {
    chunkInL.fill(0);
    chunkInR.fill(0);
    const copyLen = Math.min(QUANTUM, Math.max(0, totalFrames - offset));
    for (let i = 0; i < copyLen; i += 1) {
      chunkInL[i] = inputL[offset + i];
      chunkInR[i] = inputR[offset + i];
    }
    proc.process(inputs, outputs);
    const outCopy = Math.min(QUANTUM, paddedFrames - offset);
    for (let i = 0; i < outCopy; i += 1) {
      outL[offset + i] = chunkOutL[i];
      outR[offset + i] = chunkOutR[i];
    }
  }

  // Compensate for the exact L - 1 frame lookahead latency.
  return {
    outL: outL.subarray(lookaheadFrames - 1, lookaheadFrames - 1 + totalFrames),
    outR: outR.subarray(lookaheadFrames - 1, lookaheadFrames - 1 + totalFrames)
  };
}

// 1. Below -1 dBFS is bit-exact.
{
  const n = 4096;
  const peakScale = Math.pow(10, -1.1 / 20);
  const inL = new Float32Array(n);
  const inR = new Float32Array(n);
  for (let i = 0; i < n; i += 1) {
    inL[i] = peakScale * Math.sin((2 * Math.PI * 1000 * i) / SAMPLE_RATE);
    inR[i] = -peakScale * Math.cos((2 * Math.PI * 700 * i) / SAMPLE_RATE);
  }
  const { outL, outR } = processSignal(inL, inR);
  for (let i = 0; i < n; i += 1) {
    assert.equal(outL[i], inL[i], `Below-threshold L mismatch at ${i}`);
    assert.equal(outR[i], inR[i], `Below-threshold R mismatch at ${i}`);
  }
}

// 2. Static curve matches spec within +/-0.1 dB at -0.5 and 0 dBFS.
for (const inputDbfs of [-0.5, 0.0]) {
  const n = SAMPLE_RATE / 2;
  const amp = Math.pow(10, inputDbfs / 20);
  const inL = new Float32Array(n);
  for (let i = 0; i < n; i += 1) {
    inL[i] = amp * Math.sin((2 * Math.PI * 1000 * i) / SAMPLE_RATE);
  }
  const { outL } = processSignal(inL);
  let peak = 0;
  for (let i = SAMPLE_RATE / 20; i < n - SAMPLE_RATE / 20; i += 1) {
    const a = Math.abs(outL[i]);
    if (a > peak) peak = a;
  }
  const outDbfs = 20 * Math.log10(peak);
  const slope = 1 - 1 / 12;
  const expectedGr = (slope * Math.pow(inputDbfs - -1.0, 2)) / 12.0;
  const expectedDbfs = inputDbfs - expectedGr;
  assert.ok(
    Math.abs(outDbfs - expectedDbfs) <= 0.1,
    `Input ${inputDbfs} dBFS: expected ${expectedDbfs.toFixed(3)} dBFS, got ${outDbfs.toFixed(3)} dBFS`
  );
}

// 3. Step -40 -> +20 dBFS never exceeds unity, and +12 dBFS has no flat-top clipping.
{
  const n = SAMPLE_RATE / 2;
  const stepAt = SAMPLE_RATE / 10;
  const quiet = Math.pow(10, -40 / 20);
  const hot = Math.pow(10, 20 / 20);
  const inL = new Float32Array(n);
  for (let i = 0; i < n; i += 1) {
    inL[i] = (i < stepAt ? quiet : hot) * Math.sin((2 * Math.PI * 1000 * i) / SAMPLE_RATE);
  }
  const { outL } = processSignal(inL);
  for (let i = 0; i < n; i += 1) {
    assert.ok(Math.abs(outL[i]) <= 1.0, `Ceiling exceeded at ${i}: ${outL[i]}`);
  }

  const amp12 = Math.pow(10, 12 / 20);
  const hot12 = new Float32Array(n);
  for (let i = 0; i < n; i += 1) {
    hot12[i] = amp12 * Math.sin((2 * Math.PI * 1000 * i) / SAMPLE_RATE);
  }
  const { outL: out12 } = processSignal(hot12);
  let run = 1;
  for (let i = 1; i < n; i += 1) {
    const cur = Math.abs(out12[i]);
    const prev = Math.abs(out12[i - 1]);
    if (cur >= 0.999 && Math.abs(cur - prev) < 1e-5) {
      run += 1;
      assert.ok(run < 3, `Detected flat-top run of ${run} samples at +12 dBFS (i=${i})`);
    } else {
      run = 1;
    }
  }
}

// 4. Zero per-quantum heap growth over 10,000 process() calls.
{
  const proc = new Processor();
  const inL = new Float32Array(QUANTUM);
  const inR = new Float32Array(QUANTUM);
  const outL = new Float32Array(QUANTUM);
  const outR = new Float32Array(QUANTUM);
  for (let i = 0; i < QUANTUM; i += 1) {
    const s = 3.0 * Math.sin((2 * Math.PI * 1000 * i) / SAMPLE_RATE);
    inL[i] = s;
    inR[i] = s;
  }
  const inputs = [[inL, inR]];
  const outputs = [[outL, outR]];
  const runQuanta = (count) => {
    for (let q = 0; q < count; q += 1) {
      proc.process(inputs, outputs);
    }
  };
  runQuanta(2000);
  assert.equal(typeof globalThis.gc, 'function', 'Run with node --expose-gc');
  globalThis.gc();
  const before = process.memoryUsage().heapUsed;
  runQuanta(10000);
  const growth = process.memoryUsage().heapUsed - before;
  assert.ok(growth < 65536, `Expected < 64 KB heap growth over 10,000 calls, got ${growth} bytes`);
}

console.log('limiter-worklet smoke test passed');
