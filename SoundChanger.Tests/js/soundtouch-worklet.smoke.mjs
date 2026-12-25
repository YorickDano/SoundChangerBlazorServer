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
  globalThis.SoundTouchProcessorClass = ctor;
};

const workletPath = path.resolve(
  import.meta.dirname,
  '../../SoundChangerBlazorServer/wwwroot/js/soundtouch-worklet.js'
);
await import(pathToFileURL(workletPath).href);

const Processor = globalThis.SoundTouchProcessorClass;
assert.ok(Processor, 'soundtouch-processor should be registered');

const descriptors = Processor.parameterDescriptors;
assert.equal(descriptors[0].name, 'pitch');
assert.equal(descriptors[0].automationRate, 'k-rate');

function runSineTest(pitch) {
  const proc = new Processor();
  const totalSeconds = 10;
  const totalQuanta = Math.ceil((totalSeconds * SAMPLE_RATE) / QUANTUM);
  const warmupQuanta = Math.ceil((0.2 * SAMPLE_RATE) / QUANTUM);

  const inL = new Float32Array(QUANTUM);
  const inR = new Float32Array(QUANTUM);
  const outL = new Float32Array(QUANTUM);
  const outR = new Float32Array(QUANTUM);
  const inputs = [[inL, inR]];
  const outputs = [[outL, outR]];
  const params = { pitch: new Float32Array([pitch]) };

  const amp = 0.5;
  const omega = (2 * Math.PI * 1000) / SAMPLE_RATE;
  let sampleIndex = 0;
  let inSumSq = 0;
  let outSumSq = 0;
  let measuredSamples = 0;

  for (let q = 0; q < totalQuanta; q += 1) {
    for (let i = 0; i < QUANTUM; i += 1) {
      const s = amp * Math.sin(omega * sampleIndex);
      inL[i] = s;
      inR[i] = s;
      sampleIndex += 1;
    }

    assert.equal(proc.process(inputs, outputs, params), true);

    for (let i = 0; i < QUANTUM; i += 1) {
      assert.ok(Number.isFinite(outL[i]), `Non-finite L output at pitch=${pitch}, q=${q}, i=${i}`);
      assert.ok(Number.isFinite(outR[i]), `Non-finite R output at pitch=${pitch}, q=${q}, i=${i}`);
    }

    if (q >= warmupQuanta) {
      for (let i = 0; i < QUANTUM; i += 1) {
        inSumSq += inL[i] * inL[i];
        outSumSq += outL[i] * outL[i];
        measuredSamples += 1;
      }
    }
  }

  const inRms = Math.sqrt(inSumSq / measuredSamples);
  const outRms = Math.sqrt(outSumSq / measuredSamples);
  const deltaDb = 20 * Math.log10(outRms / inRms);
  assert.ok(
    Math.abs(deltaDb) <= 1.0,
    `Pitch ${pitch}: output RMS delta ${deltaDb.toFixed(3)} dB exceeds +/-1.0 dB`
  );

  // Reset and verify no residual state leaks into silence across both the first
  // post-reset quantum and a full WSOLA buffer fill (proves transposer.reset() ran).
  proc.port.onmessage({ data: 'reset' });
  inL.fill(0);
  inR.fill(0);
  let prevL = 0;
  let prevR = 0;
  for (let q = 0; q < 80; q += 1) {
    proc.process(inputs, outputs, params);
    for (let i = 0; i < QUANTUM; i += 1) {
      assert.ok(Number.isFinite(outL[i]) && Number.isFinite(outR[i]), `Non-finite post-reset output at pitch=${pitch}`);
      assert.ok(
        Math.abs(outL[i] - prevL) <= 0.1,
        `Pitch ${pitch}: post-reset jump |dL|=${Math.abs(outL[i] - prevL)} at q=${q}, i=${i}`
      );
      assert.ok(
        Math.abs(outR[i] - prevR) <= 0.1,
        `Pitch ${pitch}: post-reset jump |dR|=${Math.abs(outR[i] - prevR)} at q=${q}, i=${i}`
      );
      assert.equal(outL[i], 0, `Pitch ${pitch}: residual L=${outL[i]} leaked after reset at q=${q}, i=${i}`);
      assert.equal(outR[i], 0, `Pitch ${pitch}: residual R=${outR[i]} leaked after reset at q=${q}, i=${i}`);
      prevL = outL[i];
      prevR = outR[i];
    }
  }
}

for (const pitch of [0.5, 1.5, 2.0]) {
  runSineTest(pitch);
}

// Verify process() performs no per-call allocations in steady state.
{
  const proc = new Processor();
  const inL = new Float32Array(QUANTUM);
  const inR = new Float32Array(QUANTUM);
  const outL = new Float32Array(QUANTUM);
  const outR = new Float32Array(QUANTUM);
  const inputs = [[inL, inR]];
  const outputs = [[outL, outR]];
  const params = { pitch: new Float32Array([1.5]) };

  for (let i = 0; i < QUANTUM; i += 1) {
    const s = 0.5 * Math.sin((2 * Math.PI * 1000 * i) / SAMPLE_RATE);
    inL[i] = s;
    inR[i] = s;
  }

  // Warm up FIFO buffers and JIT before measuring heap growth.
  for (let q = 0; q < 500; q += 1) {
    proc.process(inputs, outputs, params);
  }

  assert.equal(typeof globalThis.gc, 'function', 'Run with node --expose-gc');
  globalThis.gc();
  const heapBefore = process.memoryUsage().heapUsed;

  for (let q = 0; q < 10000; q += 1) {
    proc.process(inputs, outputs, params);
  }

  const heapAfter = process.memoryUsage().heapUsed;
  const growthBytes = heapAfter - heapBefore;
  assert.ok(
    growthBytes < 65536,
    `Expected < 64 KB heap growth over 10,000 process() calls, got ${growthBytes} bytes`
  );
}

console.log('soundtouch-worklet smoke test passed');
