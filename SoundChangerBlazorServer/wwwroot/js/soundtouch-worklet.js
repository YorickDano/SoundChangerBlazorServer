/*
 * SoundTouch Audio Worklet (derived from soundtouchjs-audio-worklet v0.2.1)
 * AudioWorklet using the SoundTouch audio processing library.
 *
 * Copyright (c) Olli Parviainen
 * Copyright (c) Ryan Berdeen
 * Copyright (c) Jakub Fiala
 * Copyright (c) Steve 'Cutter' Blades
 *
 * This library is free software; you can redistribute it and/or
 * modify it under the terms of the GNU Lesser General Public
 * License as published by the Free Software Foundation; either
 * version 2.1 of the License, or (at your option) any later version.
 *
 * This library is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the GNU
 * Lesser General Public License for more details.
 *
 * You should have received a copy of the GNU Lesser General Public
 * License along with this library; if not, write to the Free Software
 * Foundation, Inc., 59 Temple Place, Suite 330, Boston, MA  02111-1307  USA
 *
 * SoundChanger local patches:
 * - Rewritten from Babel ES5 output to native ES6 classes; removed dead
 *   FilterSupport/SimpleFilter/ScriptProcessorNode/PitchShifter code and
 *   unused rate/tempo/pitchSemitones AudioParams (only `pitch` is exposed).
 * - Configures Stretch with the AudioWorkletGlobalScope `sampleRate`.
 * - Pre-allocates `_samples` and `_processedSamples` to avoid per-quantum GC.
 * - Clears `midBuffer` and resets `RateTransposer` state on `port.postMessage('reset')`.
 * - Eliminates per-quantum subarray allocations, uses geometric FIFO growth,
 *   fixes `-Infinity` correlation seed, declares `k-rate` pitch automation,
 *   and removes the dead `createBuffers` branch.
 * - Zero-fills underruns and clamps NaN output samples to 0.
 */

'use strict';

class FifoSampleBuffer {
  constructor() {
    this._vector = new Float32Array();
    this._position = 0;
    this._frameCount = 0;
  }

  get vector() {
    return this._vector;
  }

  get position() {
    return this._position;
  }

  get startIndex() {
    return this._position * 2;
  }

  get frameCount() {
    return this._frameCount;
  }

  get endIndex() {
    return (this._position + this._frameCount) * 2;
  }

  clear() {
    this.receive(this._frameCount);
    this.rewind();
  }

  put(numFrames) {
    this._frameCount += numFrames;
  }

  putSamples(samples, position = 0, numFrames = 0) {
    const sourceOffset = position * 2;
    if (!(numFrames >= 0)) {
      numFrames = (samples.length - sourceOffset) / 2;
    }
    const numSamples = numFrames * 2;
    this.ensureCapacity(numFrames + this._frameCount);
    const destOffset = this.endIndex;
    const dest = this._vector;
    for (let i = 0; i < numSamples; i += 1) {
      dest[destOffset + i] = samples[sourceOffset + i];
    }
    this._frameCount += numFrames;
  }

  putBuffer(buffer, position = 0, numFrames = 0) {
    if (!(numFrames >= 0)) {
      numFrames = buffer.frameCount - position;
    }
    this.putSamples(buffer.vector, buffer.position + position, numFrames);
  }

  receive(numFrames) {
    if (!(numFrames >= 0) || numFrames > this._frameCount) {
      numFrames = this._frameCount;
    }
    this._frameCount -= numFrames;
    this._position += numFrames;
  }

  receiveSamples(output, numFrames = 0) {
    const numSamples = numFrames * 2;
    const sourceOffset = this.startIndex;
    const src = this._vector;
    for (let i = 0; i < numSamples; i += 1) {
      output[i] = src[sourceOffset + i];
    }
    this.receive(numFrames);
  }

  ensureCapacity(numFrames = 0) {
    const minLength = (numFrames * 2) | 0;
    if (this._vector.length < minLength) {
      const nextLength = Math.max(minLength, this._vector.length * 2);
      const newVector = new Float32Array(nextLength);
      const src = this._vector;
      const start = this.startIndex;
      const count = this.endIndex - start;
      for (let i = 0; i < count; i += 1) {
        newVector[i] = src[start + i];
      }
      this._vector = newVector;
      this._position = 0;
    } else {
      this.rewind();
    }
  }

  ensureAdditionalCapacity(numFrames = 0) {
    this.ensureCapacity(this._frameCount + numFrames);
  }

  rewind() {
    if (this._position > 0) {
      this._vector.copyWithin(0, this.startIndex, this.endIndex);
      this._position = 0;
    }
  }
}

class AbstractFifoSamplePipe {
  constructor() {
    this._inputBuffer = null;
    this._outputBuffer = null;
  }

  get inputBuffer() {
    return this._inputBuffer;
  }

  set inputBuffer(inputBuffer) {
    this._inputBuffer = inputBuffer;
  }

  get outputBuffer() {
    return this._outputBuffer;
  }

  set outputBuffer(outputBuffer) {
    this._outputBuffer = outputBuffer;
  }

  clear() {
    this._inputBuffer.clear();
    this._outputBuffer.clear();
  }
}

class RateTransposer extends AbstractFifoSamplePipe {
  constructor() {
    super();
    this.reset();
    this._rate = 1;
  }

  set rate(rate) {
    this._rate = rate;
  }

  reset() {
    this.slopeCount = 0;
    this.prevSampleL = 0;
    this.prevSampleR = 0;
  }

  process() {
    const numFrames = this._inputBuffer.frameCount;
    if (numFrames === 0) {
      return;
    }
    this._outputBuffer.ensureAdditionalCapacity(((numFrames / this._rate) | 0) + 2);
    const numFramesOutput = this.transpose(numFrames);
    this._inputBuffer.receive();
    this._outputBuffer.put(numFramesOutput);
  }

  transpose(numFrames = 0) {
    if (numFrames === 0) {
      return 0;
    }
    const src = this._inputBuffer.vector;
    const srcOffset = this._inputBuffer.startIndex;
    const dest = this._outputBuffer.vector;
    const destOffset = this._outputBuffer.endIndex;
    let used = 0;
    let i = 0;

    while (this.slopeCount < 1.0) {
      dest[destOffset + 2 * i] = (1.0 - this.slopeCount) * this.prevSampleL + this.slopeCount * src[srcOffset];
      dest[destOffset + 2 * i + 1] = (1.0 - this.slopeCount) * this.prevSampleR + this.slopeCount * src[srcOffset + 1];
      i += 1;
      this.slopeCount += this._rate;
    }
    this.slopeCount -= 1.0;

    if (numFrames !== 1) {
      out: while (true) {
        while (this.slopeCount > 1.0) {
          this.slopeCount -= 1.0;
          used += 1;
          if (used >= numFrames - 1) {
            break out;
          }
        }
        const srcIndex = srcOffset + 2 * used;
        dest[destOffset + 2 * i] = (1.0 - this.slopeCount) * src[srcIndex] + this.slopeCount * src[srcIndex + 2];
        dest[destOffset + 2 * i + 1] = (1.0 - this.slopeCount) * src[srcIndex + 1] + this.slopeCount * src[srcIndex + 3];
        i += 1;
        this.slopeCount += this._rate;
      }
    }

    this.prevSampleL = src[srcOffset + 2 * numFrames - 2];
    this.prevSampleR = src[srcOffset + 2 * numFrames - 1];
    return i;
  }
}

const USE_AUTO_SEQUENCE_LEN = 0;
const USE_AUTO_SEEKWINDOW_LEN = 0;
const DEFAULT_OVERLAP_MS = 8;

const SCAN_OFFSETS = [
  [124, 186, 248, 310, 372, 434, 496, 558, 620, 682, 744, 806, 868, 930, 992, 1054, 1116, 1178, 1240, 1302, 1364, 1426, 1488, 0],
  [-100, -75, -50, -25, 25, 50, 75, 100, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
  [-20, -15, -10, -5, 5, 10, 15, 20, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
  [-4, -3, -2, -1, 1, 2, 3, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]
];

const AUTOSEQ_TEMPO_LOW = 0.25;
const AUTOSEQ_TEMPO_TOP = 4.0;
const AUTOSEQ_AT_MIN = 125.0;
const AUTOSEQ_AT_MAX = 50.0;
const AUTOSEQ_K = (AUTOSEQ_AT_MAX - AUTOSEQ_AT_MIN) / (AUTOSEQ_TEMPO_TOP - AUTOSEQ_TEMPO_LOW);
const AUTOSEQ_C = AUTOSEQ_AT_MIN - AUTOSEQ_K * AUTOSEQ_TEMPO_LOW;

const AUTOSEEK_AT_MIN = 25.0;
const AUTOSEEK_AT_MAX = 15.0;
const AUTOSEEK_K = (AUTOSEEK_AT_MAX - AUTOSEEK_AT_MIN) / (AUTOSEQ_TEMPO_TOP - AUTOSEQ_TEMPO_LOW);
const AUTOSEEK_C = AUTOSEEK_AT_MIN - AUTOSEEK_K * AUTOSEQ_TEMPO_LOW;

class Stretch extends AbstractFifoSamplePipe {
  constructor() {
    super();
    this.midBuffer = null;
    this.overlapLength = 0;
    this.autoSeqSetting = true;
    this.autoSeekSetting = true;
    this._tempo = 1;
    const effectiveSampleRate = typeof sampleRate === 'number' && sampleRate > 0 ? sampleRate : 44100;
    this.setParameters(effectiveSampleRate, USE_AUTO_SEQUENCE_LEN, USE_AUTO_SEEKWINDOW_LEN, DEFAULT_OVERLAP_MS);
  }

  clear() {
    super.clear();
    this.clearMidBuffer();
  }

  clearMidBuffer() {
    this.midBuffer = null;
  }

  setParameters(rate, sequenceMs, seekWindowMs, overlapMs) {
    if (rate > 0) {
      this.sampleRate = rate;
    }
    if (overlapMs > 0) {
      this.overlapMs = overlapMs;
    }
    if (sequenceMs > 0) {
      this.sequenceMs = sequenceMs;
      this.autoSeqSetting = false;
    } else {
      this.autoSeqSetting = true;
    }
    if (seekWindowMs > 0) {
      this.seekWindowMs = seekWindowMs;
      this.autoSeekSetting = false;
    } else {
      this.autoSeekSetting = true;
    }
    this.calculateSequenceParameters();
    this.calculateOverlapLength(this.overlapMs);
    this.tempo = this._tempo;
  }

  get tempo() {
    return this._tempo;
  }

  set tempo(newTempo) {
    this._tempo = newTempo;
    this.calculateSequenceParameters();
    this.nominalSkip = this._tempo * (this.seekWindowLength - this.overlapLength);
    this.skipFract = 0;
    const intskip = Math.floor(this.nominalSkip + 0.5);
    this.sampleReq = Math.max(intskip + this.overlapLength, this.seekWindowLength) + this.seekLength;
  }

  calculateOverlapLength(overlapInMsec = 0) {
    let newOvl = (this.sampleRate * overlapInMsec) / 1000;
    newOvl = newOvl < 16 ? 16 : newOvl;
    newOvl -= newOvl % 8;
    this.overlapLength = newOvl;
    this.refMidBuffer = new Float32Array(this.overlapLength * 2);
    this.midBuffer = new Float32Array(this.overlapLength * 2);
  }

  checkLimits(x, mi, ma) {
    return x < mi ? mi : x > ma ? ma : x;
  }

  calculateSequenceParameters() {
    if (this.autoSeqSetting) {
      const seq = this.checkLimits(AUTOSEQ_C + AUTOSEQ_K * this._tempo, AUTOSEQ_AT_MAX, AUTOSEQ_AT_MIN);
      this.sequenceMs = Math.floor(seq + 0.5);
    }
    if (this.autoSeekSetting) {
      const seek = this.checkLimits(AUTOSEEK_C + AUTOSEEK_K * this._tempo, AUTOSEEK_AT_MAX, AUTOSEEK_AT_MIN);
      this.seekWindowMs = Math.floor(seek + 0.5);
    }
    this.seekWindowLength = Math.floor((this.sampleRate * this.sequenceMs) / 1000);
    this.seekLength = Math.floor((this.sampleRate * this.seekWindowMs) / 1000);
  }

  seekBestOverlapPositionStereoQuick() {
    this.preCalculateCorrelationReferenceStereo();
    let bestCorrelation = -Infinity;
    let bestOffset = 0;
    let correlationOffset = 0;
    const mixing = this._inputBuffer.vector;
    const baseStart = this._inputBuffer.startIndex;
    const compare = this.refMidBuffer;
    const calcLength = 2 * this.overlapLength;

    for (let scanCount = 0; scanCount < 4; scanCount += 1) {
      const offsets = SCAN_OFFSETS[scanCount];
      let j = 0;
      while (offsets[j]) {
        const tempOffset = correlationOffset + offsets[j];
        if (tempOffset >= this.seekLength) {
          break;
        }
        const mixingPosition = baseStart + 2 * tempOffset;
        let correlation = 0;
        for (let i = 2; i < calcLength; i += 2) {
          const mixingOffset = i + mixingPosition;
          correlation += mixing[mixingOffset] * compare[i] + mixing[mixingOffset + 1] * compare[i + 1];
        }
        if (correlation > bestCorrelation) {
          bestCorrelation = correlation;
          bestOffset = tempOffset;
        }
        j += 1;
      }
      correlationOffset = bestOffset;
    }

    return bestOffset;
  }

  preCalculateCorrelationReferenceStereo() {
    for (let i = 0; i < this.overlapLength; i += 1) {
      const temp = i * (this.overlapLength - i);
      const context = i * 2;
      this.refMidBuffer[context] = this.midBuffer[context] * temp;
      this.refMidBuffer[context + 1] = this.midBuffer[context + 1] * temp;
    }
  }

  overlapStereo(inputPosition) {
    const input = this._inputBuffer.vector;
    inputPosition += this._inputBuffer.startIndex;
    const output = this._outputBuffer.vector;
    const outputPosition = this._outputBuffer.endIndex;
    const frameScale = 1 / this.overlapLength;

    for (let i = 0; i < this.overlapLength; i += 1) {
      const tempFrame = (this.overlapLength - i) * frameScale;
      const fi = i * frameScale;
      const context = 2 * i;
      const inputOffset = context + inputPosition;
      const outputOffset = context + outputPosition;
      output[outputOffset] = input[inputOffset] * fi + this.midBuffer[context] * tempFrame;
      output[outputOffset + 1] = input[inputOffset + 1] * fi + this.midBuffer[context + 1] * tempFrame;
    }
  }

  process() {
    if (this.midBuffer === null) {
      if (this._inputBuffer.frameCount < this.overlapLength) {
        return;
      }
      this.midBuffer = new Float32Array(this.overlapLength * 2);
      this._inputBuffer.receiveSamples(this.midBuffer, this.overlapLength);
    }

    while (this._inputBuffer.frameCount >= this.sampleReq) {
      const offset = this.seekBestOverlapPositionStereoQuick();
      this._outputBuffer.ensureAdditionalCapacity(this.overlapLength);
      this.overlapStereo(2 * Math.floor(offset));
      this._outputBuffer.put(this.overlapLength);

      const temp = this.seekWindowLength - 2 * this.overlapLength;
      if (temp > 0) {
        this._outputBuffer.putBuffer(this._inputBuffer, offset + this.overlapLength, temp);
      }

      const start = this._inputBuffer.startIndex + 2 * (offset + this.seekWindowLength - this.overlapLength);
      const copyLen = 2 * this.overlapLength;
      const src = this._inputBuffer.vector;
      for (let i = 0; i < copyLen; i += 1) {
        this.midBuffer[i] = src[start + i];
      }
      this.skipFract += this.nominalSkip;
      const overlapSkip = Math.floor(this.skipFract);
      this.skipFract -= overlapSkip;
      this._inputBuffer.receive(overlapSkip);
    }
  }
}

const differs = (a, b) => (a > b ? a - b : b - a) > 1e-10;

class SoundTouch {
  constructor() {
    this.transposer = new RateTransposer();
    this.stretch = new Stretch();
    this._inputBuffer = new FifoSampleBuffer();
    this._intermediateBuffer = new FifoSampleBuffer();
    this._outputBuffer = new FifoSampleBuffer();
    this._rate = 0;
    this._tempo = 0;
    this.virtualPitch = 1.0;
    this.calculateEffectiveRateAndTempo();
  }

  clear() {
    this.transposer.clear();
    this.transposer.reset();
    this.stretch.clear();
    this._inputBuffer.clear();
    this._intermediateBuffer.clear();
    this._outputBuffer.clear();
  }

  set pitch(pitch) {
    if (pitch === this.virtualPitch) {
      return;
    }
    this.virtualPitch = pitch;
    this.calculateEffectiveRateAndTempo();
  }

  get inputBuffer() {
    return this._inputBuffer;
  }

  get outputBuffer() {
    return this._outputBuffer;
  }

  calculateEffectiveRateAndTempo() {
    const previousTempo = this._tempo;
    const previousRate = this._rate;
    this._tempo = 1.0 / this.virtualPitch;
    this._rate = this.virtualPitch;

    if (differs(this._tempo, previousTempo)) {
      this.stretch.tempo = this._tempo;
    }
    if (differs(this._rate, previousRate)) {
      this.transposer.rate = this._rate;
    }

    if (this._rate > 1.0) {
      if (this._outputBuffer !== this.transposer.outputBuffer) {
        this.stretch.inputBuffer = this._inputBuffer;
        this.stretch.outputBuffer = this._intermediateBuffer;
        this.transposer.inputBuffer = this._intermediateBuffer;
        this.transposer.outputBuffer = this._outputBuffer;
      }
    } else if (this._outputBuffer !== this.stretch.outputBuffer) {
      this.transposer.inputBuffer = this._inputBuffer;
      this.transposer.outputBuffer = this._intermediateBuffer;
      this.stretch.inputBuffer = this._intermediateBuffer;
      this.stretch.outputBuffer = this._outputBuffer;
    }
  }

  process() {
    if (this._rate > 1.0) {
      this.stretch.process();
      this.transposer.process();
    } else {
      this.transposer.process();
      this.stretch.process();
    }
  }
}

class SoundTouchWorklet extends AudioWorkletProcessor {
  static get parameterDescriptors() {
    return [
      {
        name: 'pitch',
        defaultValue: 1.0,
        minValue: 0.25,
        maxValue: 4.0,
        automationRate: 'k-rate'
      }
    ];
  }

  constructor() {
    super();
    this.bufferSize = 128;
    this._samples = new Float32Array(this.bufferSize * 2);
    this._processedSamples = new Float32Array(this.bufferSize * 2);
    this._pipe = new SoundTouch();
    this._lastPitch = 1.0;
    this.port.onmessage = (e) => {
      if (e.data === 'reset') {
        this._pipe.clear();
      }
    };
  }

  process(inputs, outputs, parameters) {
    if (!inputs[0].length) {
      return true;
    }

    const leftInput = inputs[0][0];
    const rightInput = inputs[0].length > 1 ? inputs[0][1] : inputs[0][0];
    const leftOutput = outputs[0][0];
    const rightOutput = outputs[0].length > 1 ? outputs[0][1] : outputs[0][0];

    if (!leftOutput || !leftOutput.length) {
      return false;
    }

    const requiredLength = leftInput.length * 2;
    if (this._samples.length < requiredLength) {
      this._samples = new Float32Array(requiredLength);
    }
    if (this._processedSamples.length < requiredLength) {
      this._processedSamples = new Float32Array(requiredLength);
    }

    const pitchArr = parameters.pitch;
    const pitch = pitchArr.length > 0 ? pitchArr[0] : 1.0;
    if (pitch !== this._lastPitch) {
      this._lastPitch = pitch;
      this._pipe.pitch = pitch;
    }

    const samples = this._samples;
    for (let i = 0; i < leftInput.length; i += 1) {
      samples[i * 2] = leftInput[i];
      samples[i * 2 + 1] = rightInput[i];
    }

    this._pipe.inputBuffer.putSamples(samples, 0, leftInput.length);
    this._pipe.process();

    const processedSamples = this._processedSamples;
    const availableFrames = Math.min(this._pipe.outputBuffer.frameCount, leftOutput.length);
    if (availableFrames > 0) {
      this._pipe.outputBuffer.receiveSamples(processedSamples, availableFrames);
    }
    if (availableFrames < leftOutput.length) {
      processedSamples.fill(0, availableFrames * 2, leftOutput.length * 2);
    }

    for (let i = 0; i < leftInput.length; i += 1) {
      const l = processedSamples[i * 2];
      const r = processedSamples[i * 2 + 1];
      const invalid = l !== l || r !== r;
      leftOutput[i] = invalid ? 0 : l;
      rightOutput[i] = invalid ? 0 : r;
    }

    return true;
  }
}

registerProcessor('soundtouch-processor', SoundTouchWorklet);
