// =============
// SoundChanger Real-Time Audio Interop
// =============
// Attaches a live Web Audio processing chain (SoundTouch pitch shifting,
// low-shelf bass boost, gain, and soft limiting) to the Studio <audio> player
// so slider adjustments take effect immediately during playback.

window.realtimeAudio = (() => {
  const WORKLET_URL = '/js/soundtouch-worklet.js';
  const RAMP_TIME_SECONDS = 0.015;

  let controller;
  let connectedElement;
  let audioContext;
  let sourceNode;
  let soundTouchNode;
  let bassFilter;
  let gainNode;
  let limiterNode;
  let workletSupported = true;

  let latestState = {
    enabled: true,
    tempo: 1.0,
    pitch: 1.0,
    volume: 1.0,
    bass: 1.0
  };

  function clamp(value, min, max, fallback) {
    return typeof value === 'number' && Number.isFinite(value)
      ? Math.max(min, Math.min(max, value))
      : fallback;
  }

  function normalizeState(state) {
    return {
      enabled: state?.enabled !== false,
      tempo: clamp(state?.tempo, 0.25, 2.0, 1.0),
      pitch: clamp(state?.pitch, 0.25, 2.0, 1.0),
      volume: clamp(state?.volume, 0.0, 10.0, 1.0),
      bass: clamp(state?.bass, 0.0, 2.0, 1.0)
    };
  }

  function applyState() {
    const active = latestState.enabled;
    const tempo = active ? latestState.tempo : 1.0;
    const pitch = active ? latestState.pitch : 1.0;
    const volume = active ? latestState.volume : 1.0;
    const bassDb = active ? (latestState.bass - 1.0) * 10.0 : 0.0;

    if (connectedElement) {
      connectedElement.playbackRate = tempo;
      if ('preservesPitch' in connectedElement) {
        connectedElement.preservesPitch = true;
      }
      if ('mozPreservesPitch' in connectedElement) {
        connectedElement.mozPreservesPitch = true;
      }
      if ('webkitPreservesPitch' in connectedElement) {
        connectedElement.webkitPreservesPitch = true;
      }
    }

    if (!audioContext || audioContext.state === 'closed') {
      return;
    }

    const now = audioContext.currentTime;

    const pitchParam = soundTouchNode?.parameters?.get('pitch');
    if (pitchParam) {
      pitchParam.setTargetAtTime(pitch, now, RAMP_TIME_SECONDS);
    }

    if (bassFilter) {
      bassFilter.gain.setTargetAtTime(bassDb, now, RAMP_TIME_SECONDS);
    }

    if (gainNode) {
      gainNode.gain.setTargetAtTime(volume, now, RAMP_TIME_SECONDS);
    }
  }

  function detach() {
    controller?.abort();
    controller = undefined;

    if (connectedElement) {
      connectedElement.playbackRate = 1.0;
    }

    try {
      sourceNode?.disconnect();
      soundTouchNode?.disconnect();
      bassFilter?.disconnect();
      gainNode?.disconnect();
      limiterNode?.disconnect();
    } catch {
      // Ignore disconnect errors during teardown.
    }

    connectedElement = undefined;
    sourceNode = undefined;
    soundTouchNode = undefined;
    bassFilter = undefined;
    gainNode = undefined;
    limiterNode = undefined;

    if (audioContext && audioContext.state !== 'closed') {
      audioContext.close().catch(() => {});
    }
    audioContext = undefined;
  }

  async function attach(elementId, state) {
    if (state) {
      latestState = normalizeState(state);
    }

    const audioElement = document.getElementById(elementId);
    if (!audioElement) {
      return { attached: false, pitchSupported: false };
    }

    // MediaElementAudioSourceNode can only be created once per <audio> element.
    if (connectedElement === audioElement && audioContext && audioContext.state !== 'closed') {
      applyState();
      return { attached: true, pitchSupported: Boolean(soundTouchNode) };
    }

    detach();

    const AudioCtx = window.AudioContext || window.webkitAudioContext;
    if (!AudioCtx) {
      connectedElement = audioElement;
      applyState();
      return { attached: true, pitchSupported: false };
    }

    controller = new AbortController();
    const { signal } = controller;

    connectedElement = audioElement;
    audioContext = new AudioCtx();

    // Register play listener immediately so autoplay resume works even while
    // the AudioWorklet module is still loading.
    audioElement.addEventListener('play', () => {
      if (audioContext && audioContext.state === 'suspended') {
        audioContext.resume().catch(() => {});
      }
      applyState();
    }, { signal });

    // Re-apply playbackRate when the <audio> src switches to a different track,
    // since browsers reset playbackRate to defaultPlaybackRate on loadstart.
    audioElement.addEventListener('loadedmetadata', () => {
      applyState();
    }, { signal });

    sourceNode = audioContext.createMediaElementSource(audioElement);

    bassFilter = audioContext.createBiquadFilter();
    bassFilter.type = 'lowshelf';
    bassFilter.frequency.setValueAtTime(100, audioContext.currentTime);

    gainNode = audioContext.createGain();

    limiterNode = audioContext.createDynamicsCompressor();
    limiterNode.threshold.setValueAtTime(-1, audioContext.currentTime);
    limiterNode.knee.setValueAtTime(6, audioContext.currentTime);
    limiterNode.ratio.setValueAtTime(12, audioContext.currentTime);
    limiterNode.attack.setValueAtTime(0.003, audioContext.currentTime);
    limiterNode.release.setValueAtTime(0.1, audioContext.currentTime);

    bassFilter.connect(gainNode);
    gainNode.connect(limiterNode);
    limiterNode.connect(audioContext.destination);

    // Connect directly first so playback works immediately if the user hits
    // Play before the worklet module finishes loading.
    sourceNode.connect(bassFilter);
    applyState();

    if (workletSupported && audioContext.audioWorklet) {
      try {
        await audioContext.audioWorklet.addModule(WORKLET_URL);
        if (signal.aborted || !audioContext || audioContext.state === 'closed') {
          return { attached: false, pitchSupported: false };
        }

        soundTouchNode = new AudioWorkletNode(audioContext, 'soundtouch-processor');
        sourceNode.disconnect();
        sourceNode.connect(soundTouchNode);
        soundTouchNode.connect(bassFilter);
        applyState();
      } catch {
        workletSupported = false;
        soundTouchNode = undefined;
      }
    }

    return { attached: true, pitchSupported: Boolean(soundTouchNode) };
  }

  function update(state) {
    latestState = normalizeState(state);

    if (audioContext && audioContext.state === 'suspended' && connectedElement && !connectedElement.paused) {
      audioContext.resume().catch(() => {});
    }

    applyState();
  }

  return { attach, update, detach };
})();
