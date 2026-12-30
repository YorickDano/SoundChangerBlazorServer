/*
 * SoundChanger Lookahead Peak Limiter AudioWorklet
 * Port of SoundChanger.Core.Audio.LimiterSampleProvider:
 * - Threshold -1 dBFS, upward soft knee 6 dB, ratio 12:1, ceiling 0 dBFS
 * - 5 ms lookahead (sliding-minimum monotonic deque + moving average)
 * - 100 ms exponential release
 * - Bit-exact passthrough below -1 dBFS, zero per-quantum allocations
 */

'use strict';

const THRESHOLD_DB = -1.0;
const KNEE_DB = 6.0;
const RATIO = 12.0;
const CEILING = 1.0;
const LOOKAHEAD_SECONDS = 0.005;
const RELEASE_SECONDS = 0.100;

const SLOPE = 1.0 - 1.0 / RATIO;
const KNEE_END_DB = THRESHOLD_DB + KNEE_DB;
const THRESHOLD_LINEAR = Math.pow(10, THRESHOLD_DB / 20);
const LOG10_FACTOR = 20.0 / Math.LN10;
const SUM_RECALC_INTERVAL = 65536;

class LimiterWorkletProcessor extends AudioWorkletProcessor {
  constructor() {
    super();
    const sr = typeof sampleRate === 'number' && sampleRate > 0 ? sampleRate : 48000;
    this._lookaheadFrames = Math.max(1, Math.round(LOOKAHEAD_SECONDS * sr));
    this._releaseCoef = Math.exp(-2.2 / (RELEASE_SECONDS * sr));

    const L = this._lookaheadFrames;
    this._delayL = new Float32Array(L);
    this._delayR = new Float32Array(L);
    this._dequeIndices = new Float64Array(L);
    this._dequeValues = new Float64Array(L);
    this._avgRing = new Float64Array(L);

    this._reset();

    this.port.onmessage = (e) => {
      if (e.data === 'reset') {
        this._reset();
      }
    };
  }

  _reset() {
    this._delayL.fill(0);
    this._delayR.fill(0);
    this._avgRing.fill(1.0);
    this._avgPos = 0;
    this._avgSum = this._lookaheadFrames;
    this._nonUnityCount = 0;
    this._dequeHead = 0;
    this._dequeTail = 0;
    this._dequeCount = 0;
    this._writePos = 0;
    this._stepIndex = 0;
    this._recalcCountdown = 0;
    this._gain = 1.0;
  }

  process(inputs, outputs) {
    const input = inputs[0];
    const output = outputs[0];
    if (!input || !input.length || !output || !output.length) {
      return true;
    }

    const inL = input[0];
    const inR = input.length > 1 ? input[1] : inL;
    const outL = output[0];
    const outR = output.length > 1 ? output[1] : null;
    const frameCount = inL.length;

    const L = this._lookaheadFrames;
    const delayL = this._delayL;
    const delayR = this._delayR;
    const dequeIndices = this._dequeIndices;
    const dequeValues = this._dequeValues;
    const avgRing = this._avgRing;
    const releaseCoef = this._releaseCoef;
    const oneMinusRelease = 1.0 - releaseCoef;

    let dequeHead = this._dequeHead;
    let dequeTail = this._dequeTail;
    let dequeCount = this._dequeCount;
    let avgPos = this._avgPos;
    let avgSum = this._avgSum;
    let nonUnityCount = this._nonUnityCount;
    let writePos = this._writePos;
    let stepIndex = this._stepIndex;
    let recalcCountdown = this._recalcCountdown;
    let gain = this._gain;

    for (let i = 0; i < frameCount; i += 1) {
      const sampleL = inL[i];
      const sampleR = inR[i];
      const absL = sampleL < 0 ? -sampleL : sampleL;
      const absR = sampleR < 0 ? -sampleR : sampleR;
      const peak = absL > absR ? absL : absR;

      // Fast path below threshold: no log/pow.
      let req = 1.0;
      if (peak > THRESHOLD_LINEAR && peak === peak && peak < Infinity) {
        const levelDb = Math.log(peak) * LOG10_FACTOR;
        let grDb;
        if (levelDb < KNEE_END_DB) {
          const delta = levelDb - THRESHOLD_DB;
          grDb = (SLOPE * delta * delta) / (2.0 * KNEE_DB);
        } else {
          grDb = SLOPE * (levelDb - THRESHOLD_DB - KNEE_DB * 0.5);
        }
        const curveGain = Math.pow(10, -grDb / 20.0);
        const ceilingGain = CEILING / peak;
        req = curveGain < ceilingGain ? curveGain : ceilingGain;
        if (req > 1.0) {
          req = 1.0;
        }
      }

      const index = stepIndex;
      stepIndex += 1;

      // Evict expired front of monotonic deque.
      const expired = index - L;
      while (dequeCount > 0 && dequeIndices[dequeHead] <= expired) {
        dequeHead += 1;
        if (dequeHead === L) {
          dequeHead = 0;
        }
        dequeCount -= 1;
      }

      // Pop worse values from back to maintain ascending order.
      while (dequeCount > 0) {
        let last = dequeTail - 1;
        if (last < 0) {
          last += L;
        }
        if (dequeValues[last] >= req) {
          dequeTail = last;
          dequeCount -= 1;
        } else {
          break;
        }
      }

      dequeIndices[dequeTail] = index;
      dequeValues[dequeTail] = req;
      dequeTail += 1;
      if (dequeTail === L) {
        dequeTail = 0;
      }
      dequeCount += 1;

      const hold = dequeValues[dequeHead];

      const outgoing = avgRing[avgPos];
      if (outgoing < 1.0) {
        nonUnityCount -= 1;
      }
      if (hold < 1.0) {
        nonUnityCount += 1;
      }
      avgRing[avgPos] = hold;
      avgPos += 1;
      if (avgPos === L) {
        avgPos = 0;
      }

      let targetGain;
      if (nonUnityCount === 0) {
        avgSum = L;
        targetGain = 1.0;
      } else {
        avgSum += hold - outgoing;
        if (recalcCountdown <= 0) {
          let sum = 0.0;
          for (let k = 0; k < L; k += 1) {
            sum += avgRing[k];
          }
          avgSum = sum;
          recalcCountdown = SUM_RECALC_INTERVAL;
        } else {
          recalcCountdown -= 1;
        }
        targetGain = avgSum / L;
        if (targetGain > 1.0) {
          targetGain = 1.0;
        }
      }

      if (targetGain < gain) {
        gain = targetGain;
      } else if (gain < 1.0 || targetGain < 1.0) {
        gain = releaseCoef * gain + oneMinusRelease * targetGain;
        if (targetGain === 1.0 && 1.0 - gain < 1e-9) {
          gain = 1.0;
        }
      }

      delayL[writePos] = sampleL;
      delayR[writePos] = sampleR;
      let readPos = writePos + 1;
      if (readPos === L) {
        readPos = 0;
      }

      const dL = delayL[readPos];
      const dR = delayR[readPos];

      let oL = gain === 1.0 ? dL : dL * gain;
      let oR = gain === 1.0 ? dR : dR * gain;

      if (oL !== oL) oL = 0;
      else if (oL > CEILING) oL = CEILING;
      else if (oL < -CEILING) oL = -CEILING;

      outL[i] = oL;

      if (outR !== null) {
        if (oR !== oR) oR = 0;
        else if (oR > CEILING) oR = CEILING;
        else if (oR < -CEILING) oR = -CEILING;
        outR[i] = oR;
      }

      writePos = readPos;
    }

    this._dequeHead = dequeHead;
    this._dequeTail = dequeTail;
    this._dequeCount = dequeCount;
    this._avgPos = avgPos;
    this._avgSum = avgSum;
    this._nonUnityCount = nonUnityCount;
    this._writePos = writePos;
    this._stepIndex = stepIndex;
    this._recalcCountdown = recalcCountdown;
    this._gain = gain;

    return true;
  }
}

registerProcessor('limiter-processor', LimiterWorkletProcessor);
