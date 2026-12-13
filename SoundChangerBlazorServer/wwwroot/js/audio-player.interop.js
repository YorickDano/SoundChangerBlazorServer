// ==========================================================
// SoundChanger — Global Sumi-e Ink Noir Custom Audio Player
// ==========================================================
// Enhances every <AudioPlayerBar> instance across Studio,
// Version History, and Cutter with custom transport controls,
// scrubbable ink-wash timeline, hover time preview, volume
// slider, keyboard support, and mutual-exclusion playback.

window.audioPlayerBar = (() => {
  const instances = new WeakMap();
  const activeAudios = new Set();

  function formatTime(seconds) {
    if (!Number.isFinite(seconds) || seconds < 0) {
      return '0:00';
    }

    const totalSeconds = Math.floor(seconds);
    const hours = Math.floor(totalSeconds / 3600);
    const minutes = Math.floor((totalSeconds % 3600) / 60);
    const secs = totalSeconds % 60;

    if (hours > 0) {
      return `${hours}:${String(minutes).padStart(2, '0')}:${String(secs).padStart(2, '0')}`;
    }

    return `${minutes}:${String(secs).padStart(2, '0')}`;
  }

  function clamp(value, min, max) {
    return Math.min(max, Math.max(min, value));
  }

  function pauseOtherPlayers(currentAudio) {
    // Pause all other registered custom players
    for (const other of activeAudios) {
      if (other !== currentAudio && !other.paused) {
        other.pause();
      }
    }

    // Also pause any other <audio> element on the page (e.g. #cutterAudio)
    const allAudios = document.querySelectorAll('audio');
    for (const el of allAudios) {
      if (el !== currentAudio && !el.paused) {
        el.pause();
      }
    }
  }

  function getFallbackDuration(root) {
    const raw = Number(root.dataset.fallbackDuration);
    return Number.isFinite(raw) && raw > 0 ? raw : 0;
  }

  function getEffectiveDuration(root, audio) {
    if (Number.isFinite(audio.duration) && audio.duration > 0) {
      return audio.duration;
    }

    return getFallbackDuration(root);
  }

  function init(root) {
    if (!root) {
      return;
    }

    if (instances.has(root)) {
      sync(root);
      return;
    }

    const audio = root.querySelector('audio');
    const playBtn = root.querySelector('[data-role="play"]');
    const currentEl = root.querySelector('[data-role="current"]');
    const durationEl = root.querySelector('[data-role="duration"]');
    const seekEl = root.querySelector('[data-role="seek"]');
    const bufferedEl = root.querySelector('[data-role="buffered"]');
    const progressEl = root.querySelector('[data-role="progress"]');
    const thumbEl = root.querySelector('[data-role="thumb"]');
    const tooltipEl = root.querySelector('[data-role="tooltip"]');
    const muteBtn = root.querySelector('[data-role="mute"]');
    const volumeEl = root.querySelector('[data-role="volume"]');

    if (!audio || !playBtn || !seekEl) {
      return;
    }

    const initialVolumeRaw = Number(root.dataset.initialVolume);
    if (Number.isFinite(initialVolumeRaw) && initialVolumeRaw >= 0 && initialVolumeRaw <= 1) {
      audio.volume = initialVolumeRaw;
    }

    const controller = new AbortController();
    const { signal } = controller;

    const state = {
      audio,
      controller,
      isScrubbing: false,
      scrubRatio: 0,
      lastNonZeroVolume: audio.volume > 0 ? audio.volume : 0.65
    };

    activeAudios.add(audio);

    function updatePlayState() {
      const playing = !audio.paused && !audio.ended;
      root.classList.toggle('is-playing', playing);
      playBtn.setAttribute('aria-pressed', playing ? 'true' : 'false');
      playBtn.setAttribute('aria-label', playing ? 'Pause' : 'Play');
      playBtn.title = playing ? 'Pause' : 'Play';
    }

    function updateBuffered() {
      if (!bufferedEl) {
        return;
      }

      const duration = getEffectiveDuration(root, audio);
      if (duration <= 0 || !audio.buffered || audio.buffered.length === 0) {
        bufferedEl.style.width = '0%';
        return;
      }

      let bufferedEnd = 0;
      for (let i = 0; i < audio.buffered.length; i++) {
        const end = audio.buffered.end(i);
        if (end > bufferedEnd) {
          bufferedEnd = end;
        }
      }

      const pct = clamp((bufferedEnd / duration) * 100, 0, 100);
      bufferedEl.style.width = `${pct.toFixed(2)}%`;
    }

    function renderProgress(currentTime, duration) {
      const safeDuration = Number.isFinite(duration) && duration > 0 ? duration : 0;
      const safeCurrent = Number.isFinite(currentTime) && currentTime > 0 ? currentTime : 0;
      const ratio = safeDuration > 0 ? clamp(safeCurrent / safeDuration, 0, 1) : 0;
      const pct = `${(ratio * 100).toFixed(3)}%`;

      if (progressEl) {
        progressEl.style.width = pct;
      }
      if (thumbEl) {
        thumbEl.style.left = pct;
      }
      if (currentEl) {
        currentEl.textContent = formatTime(safeCurrent);
      }
      if (durationEl) {
        durationEl.textContent = formatTime(safeDuration);
      }

      seekEl.setAttribute('aria-valuemax', String(Math.round(safeDuration)));
      seekEl.setAttribute('aria-valuenow', String(Math.round(safeCurrent)));
      seekEl.setAttribute('aria-valuetext', `${formatTime(safeCurrent)} of ${formatTime(safeDuration)}`);
    }

    function updateTimeUI() {
      const duration = getEffectiveDuration(root, audio);
      if (state.isScrubbing) {
        renderProgress(state.scrubRatio * duration, duration);
        return;
      }

      renderProgress(audio.currentTime, duration);
    }

    function updateVolumeUI() {
      const effectiveVolume = audio.muted ? 0 : clamp(audio.volume, 0, 1);
      if (!audio.muted && audio.volume > 0.01) {
        state.lastNonZeroVolume = audio.volume;
      }

      let level = 'high';
      if (effectiveVolume <= 0.001) {
        level = 'muted';
      } else if (effectiveVolume < 0.5) {
        level = 'low';
      }

      root.dataset.volumeLevel = level;

      if (muteBtn) {
        const isMuted = level === 'muted';
        muteBtn.setAttribute('aria-pressed', isMuted ? 'true' : 'false');
        muteBtn.setAttribute('aria-label', isMuted ? 'Unmute' : 'Mute');
        muteBtn.title = isMuted ? 'Unmute' : `Mute (${Math.round(effectiveVolume * 100)}%)`;
      }

      if (volumeEl) {
        volumeEl.value = effectiveVolume.toFixed(2);
        volumeEl.style.setProperty('--vol-fill', `${(effectiveVolume * 100).toFixed(1)}%`);
      }
    }

    function getRatioFromClientX(clientX) {
      const rect = seekEl.getBoundingClientRect();
      if (rect.width <= 0) {
        return 0;
      }
      return clamp((clientX - rect.left) / rect.width, 0, 1);
    }

    function updateTooltip(clientX) {
      if (!tooltipEl) {
        return;
      }

      const duration = getEffectiveDuration(root, audio);
      if (duration <= 0) {
        tooltipEl.classList.remove('is-visible');
        return;
      }

      const ratio = getRatioFromClientX(clientX);
      tooltipEl.textContent = formatTime(ratio * duration);
      tooltipEl.style.left = `${(ratio * 100).toFixed(2)}%`;
      tooltipEl.classList.add('is-visible');
    }

    function seekToRatio(ratio) {
      const duration = getEffectiveDuration(root, audio);
      if (duration <= 0) {
        return;
      }

      const target = clamp(ratio, 0, 1) * duration;
      if (Number.isFinite(audio.duration) && audio.duration > 0) {
        audio.currentTime = target;
      }
      renderProgress(target, duration);
    }

    // Play / Pause button
    playBtn.addEventListener('click', () => {
      if (audio.paused || audio.ended) {
        pauseOtherPlayers(audio);
        const promise = audio.play();
        if (promise && typeof promise.catch === 'function') {
          promise.catch(() => {
            updatePlayState();
          });
        }
      } else {
        audio.pause();
      }
    }, { signal });

    // Seek bar pointer scrubbing
    seekEl.addEventListener('pointerdown', (event) => {
      if (event.button !== 0 && event.pointerType === 'mouse') {
        return;
      }

      event.preventDefault();
      state.isScrubbing = true;
      root.classList.add('is-scrubbing');
      state.scrubRatio = getRatioFromClientX(event.clientX);

      if (seekEl.setPointerCapture) {
        try {
          seekEl.setPointerCapture(event.pointerId);
        } catch {
          // Ignore pointer capture errors on synthetic events.
        }
      }

      const duration = getEffectiveDuration(root, audio);
      renderProgress(state.scrubRatio * duration, duration);
      updateTooltip(event.clientX);
    }, { signal });

    seekEl.addEventListener('pointermove', (event) => {
      if (state.isScrubbing) {
        state.scrubRatio = getRatioFromClientX(event.clientX);
        const duration = getEffectiveDuration(root, audio);
        renderProgress(state.scrubRatio * duration, duration);
        updateTooltip(event.clientX);
        return;
      }

      if (event.pointerType !== 'touch') {
        updateTooltip(event.clientX);
      }
    }, { signal });

    function finishScrub(event) {
      if (!state.isScrubbing) {
        return;
      }

      state.isScrubbing = false;
      root.classList.remove('is-scrubbing');

      if (event && typeof event.clientX === 'number') {
        state.scrubRatio = getRatioFromClientX(event.clientX);
      }

      if (event && seekEl.hasPointerCapture && seekEl.hasPointerCapture(event.pointerId)) {
        try {
          seekEl.releasePointerCapture(event.pointerId);
        } catch {
          // Ignore release errors.
        }
      }

      seekToRatio(state.scrubRatio);
    }

    seekEl.addEventListener('pointerup', finishScrub, { signal });
    seekEl.addEventListener('pointercancel', finishScrub, { signal });
    seekEl.addEventListener('pointerleave', () => {
      if (!state.isScrubbing && tooltipEl) {
        tooltipEl.classList.remove('is-visible');
      }
    }, { signal });

    // Keyboard seeking on the slider
    seekEl.addEventListener('keydown', (event) => {
      const duration = getEffectiveDuration(root, audio);
      if (event.key === ' ' || event.key === 'Enter') {
        event.preventDefault();
        playBtn.click();
        return;
      }

      if (duration <= 0) {
        return;
      }

      const step = event.shiftKey ? 15 : 5;
      if (event.key === 'ArrowRight' || event.key === 'ArrowUp') {
        event.preventDefault();
        seekToRatio(clamp((audio.currentTime + step) / duration, 0, 1));
      } else if (event.key === 'ArrowLeft' || event.key === 'ArrowDown') {
        event.preventDefault();
        seekToRatio(clamp((audio.currentTime - step) / duration, 0, 1));
      } else if (event.key === 'Home') {
        event.preventDefault();
        seekToRatio(0);
      } else if (event.key === 'End') {
        event.preventDefault();
        seekToRatio(1);
      }
    }, { signal });

    // Mute toggle
    if (muteBtn) {
      muteBtn.addEventListener('click', () => {
        if (audio.muted || audio.volume <= 0.001) {
          audio.muted = false;
          audio.volume = clamp(state.lastNonZeroVolume || 0.65, 0.05, 1);
        } else {
          state.lastNonZeroVolume = audio.volume;
          audio.muted = true;
        }
        updateVolumeUI();
      }, { signal });
    }

    // Volume range slider
    if (volumeEl) {
      volumeEl.addEventListener('input', () => {
        const nextVol = clamp(Number(volumeEl.value), 0, 1);
        audio.volume = nextVol;
        audio.muted = nextVol <= 0.001;
        if (nextVol > 0.01) {
          state.lastNonZeroVolume = nextVol;
        }
        updateVolumeUI();
      }, { signal });
    }

    // Native <audio> media events
    audio.addEventListener('play', () => {
      pauseOtherPlayers(audio);
      updatePlayState();
    }, { signal });

    audio.addEventListener('pause', updatePlayState, { signal });

    audio.addEventListener('ended', () => {
      updatePlayState();
      updateTimeUI();
    }, { signal });

    audio.addEventListener('timeupdate', updateTimeUI, { signal });
    audio.addEventListener('loadedmetadata', () => {
      updateTimeUI();
      updateBuffered();
    }, { signal });

    audio.addEventListener('durationchange', () => {
      updateTimeUI();
      updateBuffered();
    }, { signal });

    audio.addEventListener('progress', updateBuffered, { signal });

    audio.addEventListener('emptied', () => {
      state.isScrubbing = false;
      root.classList.remove('is-scrubbing');
      updatePlayState();
      updateTimeUI();
      updateBuffered();
    }, { signal });

    audio.addEventListener('volumechange', updateVolumeUI, { signal });

    state.sync = () => {
      updatePlayState();
      updateTimeUI();
      updateBuffered();
      updateVolumeUI();
    };

    instances.set(root, state);
    state.sync();
  }

  function sync(root) {
    if (!root) {
      return;
    }

    const state = instances.get(root);
    if (state) {
      state.sync();
    } else {
      init(root);
    }
  }

  function dispose(root) {
    if (!root) {
      return;
    }

    const state = instances.get(root);
    if (!state) {
      return;
    }

    state.controller.abort();
    activeAudios.delete(state.audio);
    instances.delete(root);
  }

  return { init, sync, dispose };
})();
