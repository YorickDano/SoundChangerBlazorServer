// =============
// SoundChanger Real-Time Audio Interop (ES Module)
// =============
// Lazy-loaded by StudioPlayerDock. Defers creating AudioContext and loading
// soundtouch-worklet.js until Live Preview is actually enabled, bypasses the
// worklet node when pitch is 1.0x, and caches per-element Web Audio graphs in
// a WeakMap so re-attaching the same <audio> element never throws InvalidStateError
// or strands the element muted.

const WORKLET_URL = new URL('./soundtouch-worklet.js', import.meta.url).href;
const RAMP_TIME_SECONDS = 0.015;
const IDLE_SUSPEND_MS = 1500;
const START_TIMEOUT_MS = 250;
const LIVE_KEYS = ['tempo', 'pitch', 'volume', 'bassGainDb'];

// Web Audio forbids calling createMediaElementSource twice on the same element,
// and permanently routes that element through its first MediaElementAudioSourceNode.
// Keep the graph per element so re-attaching reuses it and detach leaves neutral passthrough.
const boundGraphs = new WeakMap();

let controller;
let connectedElement;
let activeGraph;
let idleTimer = 0;
let warnedUnavailable = false;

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

let latestState = {
  enabled: false,
  tempo: 1.0,
  pitch: 1.0,
  volume: 1.0,
  bassGainDb: 0.0,
  minPreviewFactor: 0.25
};
let lastServerState = null;

function clamp(value, min, max, fallback) {
  return typeof value === 'number' && Number.isFinite(value)
    ? Math.max(min, Math.min(max, value))
    : fallback;
}

function normalizeState(state) {
  const minFactor = clamp(state?.minPreviewFactor, 0.1, 1.0, 0.25);
  return {
    enabled: state?.enabled === true,
    tempo: clamp(state?.tempo, minFactor, 2.0, 1.0),
    pitch: clamp(state?.pitch, minFactor, 2.0, 1.0),
    volume: clamp(state?.volume, 0.0, 10.0, 1.0),
    bassGainDb: clamp(state?.bassGainDb, -10.0, 10.0, 0.0),
    minPreviewFactor: minFactor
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

  const merged = { ...latestState, enabled: next.enabled, minPreviewFactor: next.minPreviewFactor };
  for (const key of LIVE_KEYS) {
    if (next[key] !== prev[key]) {
      merged[key] = next[key];
    }
  }
  return merged;
}

function onLiveInput(e) {
  const key = e.target?.dataset?.liveKey;
  if (!LIVE_KEYS.includes(key)) {
    return;
  }

  latestState = normalizeState({ ...latestState, [key]: Number(e.target.value) });
  if (latestState.enabled && connectedElement) {
    void ensureAudioGraphAsync(connectedElement);
  } else {
    applyState();
  }
}

function resetWorkletBuffers(graph) {
  try {
    graph?.soundTouchNode?.port?.postMessage('reset');
  } catch {
    // Ignore port messaging errors on torn-down nodes.
  }
}

function updateGraphRouting(graph, shouldUseWorklet) {
  if (!graph || !graph.sourceNode || !graph.bassFilter) {
    return;
  }

  const routeWorklet = Boolean(graph.soundTouchNode && shouldUseWorklet);
  if (routeWorklet === graph.soundTouchRouted) {
    return;
  }

  try {
    graph.sourceNode.disconnect();
    graph.soundTouchNode?.disconnect();
  } catch {
    // Ignore disconnect errors while re-routing.
  }

  if (routeWorklet) {
    resetWorkletBuffers(graph);
    graph.sourceNode.connect(graph.soundTouchNode);
    graph.soundTouchNode.connect(graph.bassFilter);
    graph.soundTouchRouted = true;
  } else {
    graph.sourceNode.connect(graph.bassFilter);
    graph.soundTouchRouted = false;
  }
}

function applyGraphValues(graph, tempo, pitch, volume, bassDb, element, previewEnabled) {
  if (element) {
    element.playbackRate = tempo;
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
  updateGraphRouting(graph, shouldUseWorklet);

  const now = graph.audioContext.currentTime;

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
      await graph.audioContext.audioWorklet.addModule(WORKLET_URL);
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

    if (connectedElement !== audioElement || boundGraphs.has(audioElement)) {
      // Element changed or a concurrent call created the graph during await.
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

    const bassFilter = audioContext.createBiquadFilter();
    bassFilter.type = 'lowshelf';
    bassFilter.frequency.setValueAtTime(100, audioContext.currentTime);

    const gainNode = audioContext.createGain();

    const limiterNode = audioContext.createDynamicsCompressor();
    limiterNode.threshold.setValueAtTime(-1, audioContext.currentTime);
    limiterNode.knee.setValueAtTime(6, audioContext.currentTime);
    limiterNode.ratio.setValueAtTime(12, audioContext.currentTime);
    limiterNode.attack.setValueAtTime(0.003, audioContext.currentTime);
    limiterNode.release.setValueAtTime(0.1, audioContext.currentTime);

    bassFilter.connect(gainNode);
    gainNode.connect(limiterNode);
    limiterNode.connect(audioContext.destination);

    sourceNode.connect(bassFilter);

    graph = {
      audioContext,
      sourceNode,
      bassFilter,
      gainNode,
      limiterNode,
      soundTouchNode: undefined,
      soundTouchRouted: false,
      pitchShiftActivated: false,
      workletModuleLoaded: false,
      workletLoading: false
    };
    boundGraphs.set(audioElement, graph);
  }

  activeGraph = graph;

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

  // Reset the element and graph to neutral passthrough without closing the cached
  // AudioContext, so playback and future attach() calls on the same element stay audible.
  applyGraphValues(activeGraph, 1.0, 1.0, 1.0, 0.0, connectedElement, false);

  connectedElement = undefined;
  activeGraph = undefined;
  lastServerState = null;
}

// Called when the dock is destroyed: the element leaves DOM with the component, so the context
// is no longer needed. Never call this from detach() or when Live Preview is turned off.
export function dispose() {
  const element = connectedElement;
  const graph = element ? boundGraphs.get(element) : undefined;
  detach();
  if (graph) {
    boundGraphs.delete(element);
    graph.audioContext.close().catch(() => {});
  }
}

export async function attach(elementId, state) {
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
