// =============
// SoundChanger Real-Time Audio Interop (ES Module)
// =============
// Lazy-loaded by StudioPlayerDock. Defers creating AudioContext and loading
// soundtouch-worklet.js until Live Preview is actually enabled, bypasses the
// worklet node when pitch is 1.0x, and caches per-element Web Audio graphs in
// a WeakMap so re-attaching the same <audio> element never throws InvalidStateError
// or strands the element muted.

const WORKLET_URL = '/js/soundtouch-worklet.js';
const RAMP_TIME_SECONDS = 0.015;

// Web Audio forbids calling createMediaElementSource twice on the same element,
// and permanently routes that element through its first MediaElementAudioSourceNode.
// Keep the graph per element so re-attaching reuses it and detach leaves neutral passthrough.
const boundGraphs = new WeakMap();

let controller;
let connectedElement;
let activeGraph;

let latestState = {
  enabled: false,
  tempo: 1.0,
  pitch: 1.0,
  volume: 1.0,
  bassGainDb: 0.0
};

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
    bassGainDb: clamp(state?.bassGainDb, -10.0, 10.0, 0.0)
  };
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

    const audioContext = new AudioCtx();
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

  if (!audioElement.paused && graph.audioContext.state === 'suspended') {
    graph.audioContext.resume().catch(() => {});
  }

  applyState();

  if (latestState.enabled && Math.abs(latestState.pitch - 1.0) > 0.001 && controller) {
    await ensureWorkletLoaded(graph, controller.signal);
  }
}

export function detach() {
  controller?.abort();
  controller = undefined;

  // Reset the element and graph to neutral passthrough without closing the cached
  // AudioContext, so playback and future attach() calls on the same element stay audible.
  applyGraphValues(activeGraph, 1.0, 1.0, 1.0, 0.0, connectedElement, false);

  connectedElement = undefined;
  activeGraph = undefined;
}

export async function attach(elementId, state) {
  if (state) {
    latestState = normalizeState(state);
  }

  const audioElement = document.getElementById(elementId);
  if (!audioElement) {
    return;
  }

  if (connectedElement !== audioElement) {
    detach();
    connectedElement = audioElement;
    activeGraph = boundGraphs.get(audioElement);
    controller = new AbortController();
    const { signal } = controller;

    audioElement.addEventListener('play', () => {
      if (activeGraph && activeGraph.audioContext.state === 'suspended') {
        activeGraph.audioContext.resume().catch(() => {});
      }
      applyState();
    }, { signal });

    audioElement.addEventListener('seeking', () => {
      resetWorkletBuffers(activeGraph);
    }, { signal });

    audioElement.addEventListener('loadedmetadata', () => {
      resetWorkletBuffers(activeGraph);
      applyState();
    }, { signal });
  }

  if (latestState.enabled) {
    await ensureAudioGraphAsync(audioElement);
  }

  applyState();
}

export async function update(state) {
  latestState = normalizeState(state);

  if (latestState.enabled && connectedElement) {
    await ensureAudioGraphAsync(connectedElement);
  }

  if (activeGraph && activeGraph.audioContext.state === 'suspended' && connectedElement && !connectedElement.paused) {
    activeGraph.audioContext.resume().catch(() => {});
  }

  applyState();
}
