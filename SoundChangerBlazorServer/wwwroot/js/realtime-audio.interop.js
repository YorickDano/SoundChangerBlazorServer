// =============
// SoundChanger Real-Time Audio Interop (ES Module)
// =============
// Lazy-loaded by StudioPlayerDock. Defers creating AudioContext and loading
// worklets until Live Preview is enabled, bypasses all DSP nodes cleanly when
// Live Preview is OFF, runs user monitor volume after the limiter, and caches
// per-element Web Audio graphs in a WeakMap so re-attaching the same <audio>
// element never throws InvalidStateError or strands the element muted.

const SOUNDTOUCH_WORKLET_URL = new URL('./soundtouch-worklet.js', import.meta.url).href;
const LIMITER_WORKLET_URL = new URL('./limiter-worklet.js', import.meta.url).href;
const RAMP_TIME_SECONDS = 0.015;
const IDLE_SUSPEND_MS = 1500;
const START_TIMEOUT_MS = 250;
const LIVE_KEYS = ['tempo', 'pitch', 'volume', 'bassGainDb'];

// Pre-worklet 4th-order Butterworth anti-aliasing low-pass Q values (pitch > 1)
// converted to Web Audio dB scale (lowpass Q is resonance in dB: 20 * log10(Q_linear)).
const BUTTERWORTH_Q1_DB = 20 * Math.log10(0.5411961);
const BUTTERWORTH_Q2_DB = 20 * Math.log10(1.3065630);

// Web Audio forbids calling createMediaElementSource twice on the same element,
// and permanently routes that element through its first MediaElementAudioSourceNode.
// Keep the graph per element so re-attaching reuses it and detach leaves neutral passthrough.
const boundGraphs = new WeakMap();

let controller;
let connectedElement;
let activeGraph;
let idleTimer = 0;
let warnedUnavailable = false;
let monitorVolume = 0.6;
let monitorMuted = false;

function cancelIdleSuspend() {
  clearTimeout(idleTimer);
  idleTimer = 0;
}

function scheduleIdleSuspend() {
  cancelIdleSuspend();
  idleTimer = setTimeout(() => {
    idleTimer = 0;
    const ctx = activeGraph?.audioContext;
    if (ctx?.state === 'running' && (!connectedElement || connectedElement.paused)) {
      ctx.suspend().catch(() => {});
    }
  }, IDLE_SUSPEND_MS);
}

function resumeGraph() {
  cancelIdleSuspend();
  const ctx = activeGraph?.audioContext;
  if (ctx?.state === 'suspended') {
    ctx.resume().catch(() => {});
  }
}

// resume() without a gesture stalls in WebKit: wait at most START_TIMEOUT_MS and check state.
async function startContext(ctx) {
  if (ctx.state !== 'running') {
    await Promise.race([
      ctx.resume().catch(() => {}),
      new Promise((resolve) => setTimeout(resolve, START_TIMEOUT_MS))
    ]);
  }
  return ctx.state === 'running';
}

function onUserGesture() {
  if (!connectedElement) {
    return;
  }

  if (activeGraph) {
    resumeGraph();
    if (connectedElement.paused) {
      // Click was not Play — return to sleep after idle timeout.
      scheduleIdleSuspend();
    }
  } else if (latestState.enabled) {
    // Graph creation was deferred until a user gesture (WebKit).
    void ensureAudioGraphAsync(connectedElement);
  }
}

// Ranges supplied by C# AudioRanges via attach(..., ranges) — no hardcoded copies.
let bounds = null;

let latestState = {
  enabled: false,
  tempo: 1.0,
  pitch: 1.0,
  volume: 1.0,
  bassGainDb: 0.0
};
let lastServerState = null;

function finiteOr(value, fallback) {
  return typeof value === 'number' && Number.isFinite(value) ? value : fallback;
}

function clamp(value, min, max, fallback) {
  if (typeof value !== 'number' || !Number.isFinite(value)) {
    return fallback;
  }
  let v = value;
  if (typeof min === 'number' && Number.isFinite(min) && v < min) {
    v = min;
  }
  if (typeof max === 'number' && Number.isFinite(max) && v > max) {
    v = max;
  }
  return v;
}

function setBounds(raw) {
  if (!raw || typeof raw !== 'object') {
    return;
  }

  bounds = {
    minPreviewFactor: finiteOr(raw.minPreviewFactor, bounds?.minPreviewFactor),
    minTempo: finiteOr(raw.minTempo, bounds?.minTempo),
    maxTempo: finiteOr(raw.maxTempo, bounds?.maxTempo),
    minPitch: finiteOr(raw.minPitch, bounds?.minPitch),
    maxPitch: finiteOr(raw.maxPitch, bounds?.maxPitch),
    maxVolume: finiteOr(raw.maxVolume, bounds?.maxVolume),
    maxBassDb: finiteOr(raw.maxBassDb, bounds?.maxBassDb)
  };
}

function normalizeState(state) {
  const minTempo = bounds
    ? Math.max(bounds.minTempo, bounds.minPreviewFactor)
    : undefined;
  const minPitch = bounds
    ? Math.max(bounds.minPitch, bounds.minPreviewFactor)
    : undefined;
  const maxBassDb = bounds?.maxBassDb;
  return {
    enabled: state?.enabled === true,
    tempo: clamp(state?.tempo, minTempo, bounds?.maxTempo, 1.0),
    pitch: clamp(state?.pitch, minPitch, bounds?.maxPitch, 1.0),
    volume: clamp(state?.volume, 0.0, bounds?.maxVolume, 1.0),
    bassGainDb: clamp(
      state?.bassGainDb,
      typeof maxBassDb === 'number' ? -maxBassDb : undefined,
      maxBassDb,
      0.0
    )
  };
}

// Take enabled from the server and only the keys that actually changed on the server
// (Reset, Revert, track switch, commit echo) so an in-flight drag on another slider is not rolled back.
function mergeServerState(raw) {
  const next = normalizeState(raw);
  const prev = lastServerState;
  lastServerState = next;
  if (!prev) {
    return next;
  }

  const merged = { ...latestState, enabled: next.enabled };
  for (const key of LIVE_KEYS) {
    if (next[key] !== prev[key]) {
      merged[key] = next[key];
    }
  }
  return merged;
}

function onLiveInput(e) {
  const key = e.target?.dataset?.liveKey;
  let patch;
  if (key === 'pitchSemitones') {
    const semitones = Number(e.target.value);
    if (!Number.isFinite(semitones)) {
      return;
    }
    patch = { pitch: Math.pow(2, semitones / 12) };
  } else if (key === 'volumeDb') {
    const db = Number(e.target.value);
    if (!Number.isFinite(db)) {
      return;
    }
    patch = { volume: Math.abs(db) < 0.05 ? 1.0 : Math.pow(10, db / 20) };
  } else if (LIVE_KEYS.includes(key)) {
    patch = { [key]: Number(e.target.value) };
  } else {
    return;
  }

  latestState = normalizeState({ ...latestState, ...patch });
  if (latestState.enabled && connectedElement) {
    void ensureAudioGraphAsync(connectedElement);
  } else {
    applyState();
  }
}

function applyMonitorGain(graph, immediate = false) {
  if (!graph?.monitorGain || !graph.audioContext || graph.audioContext.state === 'closed') {
    return;
  }

  const target = monitorMuted ? 0 : clamp(monitorVolume, 0, 1, 0.6);
  const now = graph.audioContext.currentTime;
  if (immediate) {
    graph.monitorGain.gain.setValueAtTime(target, now);
  } else {
    graph.monitorGain.gain.setTargetAtTime(target, now, RAMP_TIME_SECONDS);
  }
}

function registerMonitorHook(audioElement, graph) {
  const stored = window.soundChangerVolume?.get();
  monitorVolume = clamp(
    typeof stored === 'number' ? stored : audioElement.volume,
    0,
    1,
    0.6
  );
  monitorMuted = Boolean(audioElement.muted) || monitorVolume <= 0.001;

  window.soundChangerMonitor = {
    element: audioElement,
    setVolume(volume, muted) {
      monitorVolume = clamp(volume, 0, 1, monitorVolume);
      monitorMuted = Boolean(muted);
      // Keep the media element at unity so the limiter always sees full-scale signal.
      if (audioElement.volume !== 1) {
        audioElement.volume = 1;
      }
      if (audioElement.muted) {
        audioElement.muted = false;
      }
      applyMonitorGain(graph);
    },
    getVolume() {
      return { volume: monitorVolume, muted: monitorMuted };
    }
  };

  audioElement.volume = 1;
  audioElement.muted = false;
  applyMonitorGain(graph, true);
}

function unregisterMonitorHook(audioElement, graph, restoreElementVolume) {
  if (window.soundChangerMonitor?.element === audioElement) {
    delete window.soundChangerMonitor;
  }

  if (restoreElementVolume && audioElement) {
    if (graph?.monitorGain && graph.audioContext && graph.audioContext.state !== 'closed') {
      graph.monitorGain.gain.setValueAtTime(1.0, graph.audioContext.currentTime);
    }
    audioElement.volume = clamp(monitorVolume, 0, 1, 0.6);
    audioElement.muted = Boolean(monitorMuted);
  }
}

function resetWorkletBuffers(graph) {
  try {
    graph?.soundTouchNode?.port?.postMessage('reset');
  } catch {
    // Ignore port messaging errors on torn-down nodes.
  }
  try {
    graph?.limiterNode?.port?.postMessage('reset');
  } catch {
    // Ignore port messaging errors on torn-down nodes.
  }
}

function disconnectSafe(node) {
  try {
    node?.disconnect();
  } catch {
    // Ignore disconnect errors while re-routing.
  }
}

// Routes one of three clean topologies:
// - 'bypass':  source -> monitorGain -> destination (OFF: zero DSP nodes in path)
// - 'direct':  source -> bassFilter -> limiterNode -> gainNode -> clipNode -> monitorGain -> destination
// - 'worklet': source -> aaFilter1 -> aaFilter2 -> soundTouchNode -> bassFilter -> limiterNode -> gainNode -> clipNode -> monitorGain -> destination
function updateGraphRouting(graph, previewEnabled, shouldUseWorklet) {
  if (!graph || !graph.sourceNode || !graph.monitorGain) {
    return;
  }

  const nextMode = !previewEnabled
    ? 'bypass'
    : (graph.soundTouchNode && shouldUseWorklet ? 'worklet' : 'direct');

  if (nextMode === graph.routingMode) {
    return;
  }

  const prevMode = graph.routingMode;

  disconnectSafe(graph.sourceNode);
  disconnectSafe(graph.aaFilter1);
  disconnectSafe(graph.aaFilter2);
  disconnectSafe(graph.soundTouchNode);
  disconnectSafe(graph.bassFilter);
  disconnectSafe(graph.limiterNode);
  disconnectSafe(graph.gainNode);
  disconnectSafe(graph.clipNode);

  if (nextMode === 'bypass') {
    graph.sourceNode.connect(graph.monitorGain);
  } else {
    if (prevMode === 'bypass') {
      resetWorkletBuffers(graph);
    }

    if (nextMode === 'worklet') {
      if (prevMode !== 'bypass') {
        try {
          graph.soundTouchNode?.port?.postMessage('reset');
        } catch {
          // Ignore port errors.
        }
      }
      graph.sourceNode.connect(graph.aaFilter1);
      graph.aaFilter1.connect(graph.aaFilter2);
      graph.aaFilter2.connect(graph.soundTouchNode);
      graph.soundTouchNode.connect(graph.bassFilter);
    } else {
      graph.sourceNode.connect(graph.bassFilter);
    }

    graph.bassFilter.connect(graph.limiterNode);
    graph.limiterNode.connect(graph.gainNode);
    graph.gainNode.connect(graph.clipNode);
    graph.clipNode.connect(graph.monitorGain);
  }

  graph.routingMode = nextMode;
}

function applyGraphValues(graph, tempo, pitch, volume, bassDb, element, previewEnabled) {
  if (element) {
    element.playbackRate = previewEnabled ? tempo : 1.0;
    if ('preservesPitch' in element) {
      element.preservesPitch = true;
    }
    if ('mozPreservesPitch' in element) {
      element.mozPreservesPitch = true;
    }
    if ('webkitPreservesPitch' in element) {
      element.webkitPreservesPitch = true;
    }
  }

  if (!graph || !graph.audioContext || graph.audioContext.state === 'closed') {
    return;
  }

  const needsPitchShift = Math.abs(pitch - 1.0) > 0.001;
  if (!previewEnabled) {
    graph.pitchShiftActivated = false;
  } else if (needsPitchShift) {
    graph.pitchShiftActivated = true;
  }

  // Keep the worklet routed for the remainder of the preview session once pitch
  // shift has been activated to avoid a ~100 ms discontinuity when crossing 1.00x.
  const shouldUseWorklet = previewEnabled && (needsPitchShift || graph.pitchShiftActivated);
  updateGraphRouting(graph, previewEnabled, shouldUseWorklet);

  // When OFF, leave bass/gain AudioParams intact; nodes are disconnected in bypass mode.
  if (!previewEnabled) {
    return;
  }

  const now = graph.audioContext.currentTime;
  const sr = graph.audioContext.sampleRate || 48000;
  const nyquistLimit = 0.5 * sr - 1;
  const aaCutoff = pitch > 1.0
    ? Math.min((0.45 * sr) / pitch, nyquistLimit)
    : nyquistLimit;

  graph.aaFilter1.frequency.setTargetAtTime(aaCutoff, now, RAMP_TIME_SECONDS);
  graph.aaFilter2.frequency.setTargetAtTime(aaCutoff, now, RAMP_TIME_SECONDS);

  const pitchParam = graph.soundTouchNode?.parameters?.get('pitch');
  if (pitchParam) {
    pitchParam.setTargetAtTime(pitch, now, RAMP_TIME_SECONDS);
  }

  graph.bassFilter.gain.setTargetAtTime(bassDb, now, RAMP_TIME_SECONDS);
  graph.gainNode.gain.setTargetAtTime(volume, now, RAMP_TIME_SECONDS);
}

function applyState() {
  const active = latestState.enabled;
  applyGraphValues(
    activeGraph,
    active ? latestState.tempo : 1.0,
    active ? latestState.pitch : 1.0,
    active ? latestState.volume : 1.0,
    active ? latestState.bassGainDb : 0.0,
    connectedElement,
    active
  );
}

async function ensureWorkletLoaded(graph, signal) {
  if (
    !graph
    || graph.soundTouchNode
    || graph.workletLoading
    || !graph.audioContext
    || graph.audioContext.state === 'closed'
    || !graph.audioContext.audioWorklet
  ) {
    return;
  }

  graph.workletLoading = true;
  try {
    if (!graph.workletModuleLoaded) {
      await graph.audioContext.audioWorklet.addModule(SOUNDTOUCH_WORKLET_URL);
      graph.workletModuleLoaded = true;
    }

    if (signal.aborted || graph.audioContext.state === 'closed') {
      return;
    }

    graph.soundTouchNode = new AudioWorkletNode(graph.audioContext, 'soundtouch-processor', {
      channelCount: 2,
      channelCountMode: 'explicit',
      outputChannelCount: [2]
    });
    if (activeGraph === graph) {
      applyState();
    }
  } catch {
    // Do not permanently disable worklet support on transient fetch errors.
    graph.soundTouchNode = undefined;
  } finally {
    graph.workletLoading = false;
  }
}

function createFallbackCompressor(audioContext) {
  const compressor = audioContext.createDynamicsCompressor();
  compressor.threshold.setValueAtTime(-1, audioContext.currentTime);
  compressor.knee.setValueAtTime(6, audioContext.currentTime);
  compressor.ratio.setValueAtTime(12, audioContext.currentTime);
  compressor.attack.setValueAtTime(0.003, audioContext.currentTime);
  compressor.release.setValueAtTime(0.1, audioContext.currentTime);
  return compressor;
}

async function ensureAudioGraphAsync(audioElement) {
  let graph = boundGraphs.get(audioElement);

  if (!graph || graph.audioContext.state === 'closed') {
    const AudioCtx = window.AudioContext || window.webkitAudioContext;
    if (!AudioCtx) {
      return;
    }

    let audioContext;
    try {
      audioContext = new AudioCtx();
    } catch (err) {
      if (!warnedUnavailable) {
        warnedUnavailable = true;
        console.warn('Live preview: AudioContext unavailable', err);
      }
      return;
    }

    if (!(await startContext(audioContext)) && !audioElement.paused) {
      // Do not mute a playing track; retry on the next user gesture.
      audioContext.close().catch(() => {});
      return;
    }

    // Load limiter worklet before claiming MediaElementAudioSourceNode so concurrent
    // calls or detaches during addModule cleanly discard the temporary context.
    let limiterNode = null;
    if (audioContext.audioWorklet) {
      try {
        await audioContext.audioWorklet.addModule(LIMITER_WORKLET_URL);
        if (audioContext.state !== 'closed') {
          limiterNode = new AudioWorkletNode(audioContext, 'limiter-processor', {
            channelCount: 2,
            channelCountMode: 'explicit',
            outputChannelCount: [2]
          });
        }
      } catch {
        limiterNode = null;
      }
    }

    if (connectedElement !== audioElement || boundGraphs.has(audioElement) || audioContext.state === 'closed') {
      audioContext.close().catch(() => {});
      return;
    }

    // Re-check after awaiting addModule: playback may have started while suspended.
    if (!audioElement.paused && !(await startContext(audioContext))) {
      audioContext.close().catch(() => {});
      return;
    }

    if (connectedElement !== audioElement || boundGraphs.has(audioElement) || audioContext.state === 'closed') {
      audioContext.close().catch(() => {});
      return;
    }

    let sourceNode;
    try {
      sourceNode = audioContext.createMediaElementSource(audioElement);
    } catch {
      audioContext.close().catch(() => {});
      return;
    }

    const now = audioContext.currentTime;
    const nyquistLimit = 0.5 * (audioContext.sampleRate || 48000) - 1;

    const aaFilter1 = audioContext.createBiquadFilter();
    aaFilter1.type = 'lowpass';
    aaFilter1.Q.setValueAtTime(BUTTERWORTH_Q1_DB, now);
    aaFilter1.frequency.setValueAtTime(nyquistLimit, now);

    const aaFilter2 = audioContext.createBiquadFilter();
    aaFilter2.type = 'lowpass';
    aaFilter2.Q.setValueAtTime(BUTTERWORTH_Q2_DB, now);
    aaFilter2.frequency.setValueAtTime(nyquistLimit, now);

    const bassFilter = audioContext.createBiquadFilter();
    bassFilter.type = 'lowshelf';
    bassFilter.frequency.setValueAtTime(100, now);

    const gainNode = audioContext.createGain();
    const clipNode = audioContext.createWaveShaper();
    clipNode.curve = new Float32Array([-1, 1]);
    const effectiveLimiter = limiterNode ?? createFallbackCompressor(audioContext);
    const monitorGain = audioContext.createGain();
    monitorGain.connect(audioContext.destination);

    graph = {
      audioContext,
      sourceNode,
      aaFilter1,
      aaFilter2,
      bassFilter,
      gainNode,
      clipNode,
      limiterNode: effectiveLimiter,
      monitorGain,
      soundTouchNode: undefined,
      routingMode: null,
      pitchShiftActivated: false,
      workletModuleLoaded: false,
      workletLoading: false
    };
    boundGraphs.set(audioElement, graph);
  }

  activeGraph = graph;
  if (window.soundChangerMonitor?.element !== audioElement) {
    registerMonitorHook(audioElement, graph);
  }

  if (audioElement.paused) {
    scheduleIdleSuspend();
  } else {
    resumeGraph();
  }

  applyState();

  if (latestState.enabled && Math.abs(latestState.pitch - 1.0) > 0.001 && controller) {
    await ensureWorkletLoaded(graph, controller.signal);
  }
}

export function detach() {
  cancelIdleSuspend();
  controller?.abort();
  controller = undefined;

  const element = connectedElement;
  const graph = activeGraph;

  // Reset the element and graph to neutral bypass without closing the cached
  // AudioContext, so playback and future attach() calls on the same element stay audible.
  applyGraphValues(graph, 1.0, 1.0, 1.0, 0.0, element, false);
  unregisterMonitorHook(element, graph, true);

  connectedElement = undefined;
  activeGraph = undefined;
  lastServerState = null;
}

// Called when the dock is destroyed: the element leaves DOM with the component, so the context
// is no longer needed. Never call this from detach() or when Live Preview is turned off.
export function dispose() {
  const element = connectedElement;
  const graph = element ? boundGraphs.get(element) : undefined;
  cancelIdleSuspend();
  controller?.abort();
  controller = undefined;
  unregisterMonitorHook(element, graph, false);
  connectedElement = undefined;
  activeGraph = undefined;
  lastServerState = null;
  if (graph) {
    boundGraphs.delete(element);
    graph.audioContext.close().catch(() => {});
  }
}

export async function attach(elementId, state, ranges) {
  if (ranges) {
    setBounds(ranges);
  }

  const audioElement = document.getElementById(elementId);
  if (!audioElement) {
    if (state) {
      latestState = mergeServerState(state);
    }
    return;
  }

  if (connectedElement !== audioElement) {
    detach();
    connectedElement = audioElement;
    activeGraph = boundGraphs.get(audioElement);
    if (activeGraph) {
      registerMonitorHook(audioElement, activeGraph);
    }
    controller = new AbortController();
    const { signal } = controller;

    audioElement.addEventListener('play', () => {
      resumeGraph();
      applyState();
    }, { signal });

    audioElement.addEventListener('pause', scheduleIdleSuspend, { signal });
    audioElement.addEventListener('ended', scheduleIdleSuspend, { signal });

    for (const type of ['click', 'keydown']) {
      document.addEventListener(type, onUserGesture, { capture: true, passive: true, signal });
    }

    document.addEventListener('input', onLiveInput, { signal });

    audioElement.addEventListener('seeking', () => {
      resetWorkletBuffers(activeGraph);
    }, { signal });

    audioElement.addEventListener('loadedmetadata', () => {
      resetWorkletBuffers(activeGraph);
      applyState();
    }, { signal });
  }

  if (state) {
    latestState = mergeServerState(state);
  }

  if (latestState.enabled) {
    await ensureAudioGraphAsync(audioElement);
  }

  applyState();
}

export async function update(state) {
  latestState = mergeServerState(state);

  if (latestState.enabled && connectedElement) {
    await ensureAudioGraphAsync(connectedElement);
  }

  if (connectedElement && !connectedElement.paused) {
    resumeGraph();
  }

  applyState();
}
