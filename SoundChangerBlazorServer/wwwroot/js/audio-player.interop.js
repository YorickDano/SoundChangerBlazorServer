// ==========================================================
// SoundChanger — Global Sumi-e Ink Noir Custom Audio Player
// ==========================================================
// Enhances every <AudioPlayerBar> instance across Studio,
// Version History, and Cutter via document-level event delegation
// (zero per-instance Blazor JS interop), shared volume persistence,
// and global mutual-exclusion playback across all <audio> elements.

(() => {
  const VOLUME_KEY = 'sc.volume';
  const DEFAULT_VOLUME = 0.6;
  const views = new WeakMap();
  let activeScrubView = null;

  function clamp(value, min, max) {
    return Math.min(max, Math.max(min, value));
  }

  function readStoredVolume() {
    try {
      const raw = localStorage.getItem(VOLUME_KEY);
      if (raw !== null) {
        const parsed = Number(raw);
        if (Number.isFinite(parsed)) {
          return clamp(parsed, 0, 1);
        }
      }
    } catch {
      // Private browsing or blocked storage.
    }
    return DEFAULT_VOLUME;
  }

  function writeStoredVolume(value) {
    const num = Number(value);
    const next = Number.isFinite(num) ? clamp(num, 0, 1) : DEFAULT_VOLUME;
    try {
      localStorage.setItem(VOLUME_KEY, next.toFixed(2));
    } catch {
      // Ignore storage errors in private browsing.
    }
    return next;
  }

  window.soundChangerVolume = {
    get: readStoredVolume,
    set: writeStoredVolume
  };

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

  function getView(root) {
    if (!root) {
      return null;
    }

    const existing = views.get(root);
    if (existing) {
      return existing;
    }

    const audio = root.querySelector('audio');
    const playBtn = root.querySelector('[data-role="play"]');
    const seekEl = root.querySelector('[data-role="seek"]');
    if (!audio || !playBtn || !seekEl) {
      return null;
    }

    const stored = readStoredVolume();
    const view = {
      root,
      audio,
      playBtn,
      currentEl: root.querySelector('[data-role="current"]'),
      durationEl: root.querySelector('[data-role="duration"]'),
      seekEl,
      bufferedEl: root.querySelector('[data-role="buffered"]'),
      progressEl: root.querySelector('[data-role="progress"]'),
      thumbEl: root.querySelector('[data-role="thumb"]'),
      tooltipEl: root.querySelector('[data-role="tooltip"]'),
      muteBtn: root.querySelector('[data-role="mute"]'),
      volumeEl: root.querySelector('[data-role="volume"]'),
      isScrubbing: false,
      scrubRatio: 0,
      lastNonZeroVolume: stored > 0.01 ? stored : DEFAULT_VOLUME
    };

    views.set(root, view);
    return view;
  }

  function getViewFromAudio(target) {
    if (!(target instanceof HTMLAudioElement)) {
      return null;
    }

    const root = target.closest('.ink-player');
    return root ? getView(root) : null;
  }

  function updatePlayState(view) {
    const playing = !view.audio.paused && !view.audio.ended;
    view.root.classList.toggle('is-playing', playing);
    view.playBtn.setAttribute('aria-pressed', playing ? 'true' : 'false');
    view.playBtn.setAttribute('aria-label', playing ? 'Pause' : 'Play');
    view.playBtn.title = playing ? 'Pause' : 'Play';
  }

  function updateBuffered(view) {
    if (!view.bufferedEl) {
      return;
    }

    const duration = getEffectiveDuration(view.root, view.audio);
    if (duration <= 0 || !view.audio.buffered || view.audio.buffered.length === 0) {
      view.bufferedEl.style.width = '0%';
      return;
    }

    let bufferedEnd = 0;
    for (let i = 0; i < view.audio.buffered.length; i++) {
      const end = view.audio.buffered.end(i);
      if (end > bufferedEnd) {
        bufferedEnd = end;
      }
    }

    const pct = clamp((bufferedEnd / duration) * 100, 0, 100);
    view.bufferedEl.style.width = `${pct.toFixed(2)}%`;
  }

  function renderProgress(view, currentTime, duration) {
    const safeDuration = Number.isFinite(duration) && duration > 0 ? duration : 0;
    const safeCurrent = Number.isFinite(currentTime) && currentTime > 0 ? currentTime : 0;
    const ratio = safeDuration > 0 ? clamp(safeCurrent / safeDuration, 0, 1) : 0;
    const pct = `${(ratio * 100).toFixed(3)}%`;

    if (view.progressEl) {
      view.progressEl.style.width = pct;
    }
    if (view.thumbEl) {
      view.thumbEl.style.left = pct;
    }
    if (view.currentEl) {
      view.currentEl.textContent = formatTime(safeCurrent);
    }
    if (view.durationEl) {
      // Preserve the Blazor-owned text node so subsequent Blazor updates do not target a detached node.
      const text = view.durationEl.firstChild;
      if (text?.nodeType === Node.TEXT_NODE) {
        text.nodeValue = formatTime(safeDuration);
      }
    }

    view.seekEl.setAttribute('aria-valuemax', String(Math.round(safeDuration)));
    view.seekEl.setAttribute('aria-valuenow', String(Math.round(safeCurrent)));
    view.seekEl.setAttribute('aria-valuetext', `${formatTime(safeCurrent)} of ${formatTime(safeDuration)}`);
  }

  function updateTimeUI(view) {
    const duration = getEffectiveDuration(view.root, view.audio);
    if (view.isScrubbing) {
      renderProgress(view, view.scrubRatio * duration, duration);
      return;
    }

    renderProgress(view, view.audio.currentTime, duration);
  }

  function getMonitor(audio) {
    const monitor = window.soundChangerMonitor;
    return monitor && monitor.element === audio ? monitor : null;
  }

  function getAudioVolumeState(view) {
    const monitor = getMonitor(view.audio);
    if (monitor) {
      const state = monitor.getVolume();
      return {
        volume: clamp(Number(state?.volume ?? DEFAULT_VOLUME), 0, 1),
        muted: Boolean(state?.muted)
      };
    }

    return {
      volume: clamp(view.audio.volume, 0, 1),
      muted: Boolean(view.audio.muted)
    };
  }

  function setAudioVolumeState(view, volume, muted) {
    const nextVol = clamp(volume, 0, 1);
    const nextMuted = Boolean(muted);
    const monitor = getMonitor(view.audio);
    if (monitor) {
      monitor.setVolume(nextVol, nextMuted);
      return;
    }

    view.audio.volume = nextVol;
    view.audio.muted = nextMuted;
  }

  function updateVolumeUI(view) {
    const { volume, muted } = getAudioVolumeState(view);
    const effectiveVolume = muted ? 0 : volume;
    if (!muted && volume > 0.01) {
      view.lastNonZeroVolume = volume;
    }

    let level = 'high';
    if (effectiveVolume <= 0.001) {
      level = 'muted';
    } else if (effectiveVolume < 0.5) {
      level = 'low';
    }

    view.root.dataset.volumeLevel = level;

    if (view.muteBtn) {
      const isMuted = level === 'muted';
      view.muteBtn.setAttribute('aria-pressed', isMuted ? 'true' : 'false');
      view.muteBtn.setAttribute('aria-label', isMuted ? 'Unmute' : 'Mute');
      view.muteBtn.title = isMuted ? 'Unmute' : `Mute (${Math.round(effectiveVolume * 100)}%)`;
    }

    if (view.volumeEl) {
      view.volumeEl.value = effectiveVolume.toFixed(2);
      view.volumeEl.style.setProperty('--vol-fill', `${(effectiveVolume * 100).toFixed(1)}%`);
    }
  }

  function getRatioFromClientX(view, clientX) {
    const rect = view.seekEl.getBoundingClientRect();
    if (rect.width <= 0) {
      return 0;
    }
    return clamp((clientX - rect.left) / rect.width, 0, 1);
  }

  function updateTooltip(view, clientX) {
    if (!view.tooltipEl) {
      return;
    }

    const duration = getEffectiveDuration(view.root, view.audio);
    if (duration <= 0) {
      view.tooltipEl.classList.remove('is-visible');
      return;
    }

    const ratio = getRatioFromClientX(view, clientX);
    view.tooltipEl.textContent = formatTime(ratio * duration);
    view.tooltipEl.style.left = `${(ratio * 100).toFixed(2)}%`;
    view.tooltipEl.classList.add('is-visible');
  }

  function seekToRatio(view, ratio) {
    const duration = getEffectiveDuration(view.root, view.audio);
    if (duration <= 0) {
      return;
    }

    const target = clamp(ratio, 0, 1) * duration;
    if (view.audio.readyState === 0) {
      view.audio.preload = 'metadata';
    }
    try {
      view.audio.currentTime = target;
    } catch {
      // Ignore if browser rejects seek before resource selection.
    }
    renderProgress(view, target, duration);
  }

  function finishScrub(event) {
    const view = activeScrubView;
    if (!view || !view.isScrubbing) {
      return;
    }

    activeScrubView = null;
    view.isScrubbing = false;
    view.root.classList.remove('is-scrubbing');

    if (event && typeof event.clientX === 'number') {
      view.scrubRatio = getRatioFromClientX(view, event.clientX);
    }

    if (event && view.seekEl.hasPointerCapture && view.seekEl.hasPointerCapture(event.pointerId)) {
      try {
        view.seekEl.releasePointerCapture(event.pointerId);
      } catch {
        // Ignore release errors.
      }
    }

    seekToRatio(view, view.scrubRatio);
  }

  // Play / Pause and Mute clicks
  document.addEventListener('click', (event) => {
    const target = event.target instanceof Element
      ? event.target.closest('.ink-player [data-role="play"], .ink-player [data-role="mute"]')
      : null;
    if (!target) {
      return;
    }

    const view = getView(target.closest('.ink-player'));
    if (!view) {
      return;
    }

    if (target === view.playBtn) {
      if (view.audio.paused || view.audio.ended) {
        const current = getAudioVolumeState(view);
        setAudioVolumeState(view, readStoredVolume(), current.muted);
        updateVolumeUI(view);
        const promise = view.audio.play();
        if (promise && typeof promise.catch === 'function') {
          promise.catch(() => {
            updatePlayState(view);
          });
        }
      } else {
        view.audio.pause();
      }
      return;
    }

    if (target === view.muteBtn) {
      const current = getAudioVolumeState(view);
      if (current.muted || current.volume <= 0.001) {
        const restored = clamp(view.lastNonZeroVolume || readStoredVolume() || DEFAULT_VOLUME, 0.05, 1);
        setAudioVolumeState(view, restored, false);
        writeStoredVolume(restored);
      } else {
        view.lastNonZeroVolume = current.volume;
        setAudioVolumeState(view, current.volume, true);
      }
      updateVolumeUI(view);
    }
  });

  // Seek bar pointer scrubbing
  document.addEventListener('pointerdown', (event) => {
    const seekEl = event.target instanceof Element
      ? event.target.closest('.ink-player [data-role="seek"]')
      : null;
    if (!seekEl || (event.button !== 0 && event.pointerType === 'mouse')) {
      return;
    }

    const view = getView(seekEl.closest('.ink-player'));
    if (!view) {
      return;
    }

    event.preventDefault();
    view.isScrubbing = true;
    activeScrubView = view;
    view.root.classList.add('is-scrubbing');
    view.scrubRatio = getRatioFromClientX(view, event.clientX);

    if (seekEl.setPointerCapture) {
      try {
        seekEl.setPointerCapture(event.pointerId);
      } catch {
        // Ignore pointer capture errors on synthetic events.
      }
    }

    const duration = getEffectiveDuration(view.root, view.audio);
    renderProgress(view, view.scrubRatio * duration, duration);
    updateTooltip(view, event.clientX);
  });

  document.addEventListener('pointermove', (event) => {
    if (activeScrubView && activeScrubView.isScrubbing) {
      const view = activeScrubView;
      view.scrubRatio = getRatioFromClientX(view, event.clientX);
      const duration = getEffectiveDuration(view.root, view.audio);
      renderProgress(view, view.scrubRatio * duration, duration);
      updateTooltip(view, event.clientX);
      return;
    }

    if (event.pointerType === 'touch') {
      return;
    }

    const seekEl = event.target instanceof Element
      ? event.target.closest('.ink-player [data-role="seek"]')
      : null;
    if (!seekEl) {
      return;
    }

    const view = getView(seekEl.closest('.ink-player'));
    if (view) {
      updateTooltip(view, event.clientX);
    }
  });

  document.addEventListener('pointerup', finishScrub);
  document.addEventListener('pointercancel', finishScrub);

  document.addEventListener('pointerleave', (event) => {
    if (!(event.target instanceof Element) || !event.target.matches('[data-role="seek"]')) {
      return;
    }

    const view = views.get(event.target.closest('.ink-player'));
    if (view && !view.isScrubbing && view.tooltipEl) {
      view.tooltipEl.classList.remove('is-visible');
    }
  }, { capture: true });

  // Keyboard seeking on the slider
  document.addEventListener('keydown', (event) => {
    const seekEl = event.target instanceof Element
      ? event.target.closest('.ink-player [data-role="seek"]')
      : null;
    if (!seekEl) {
      return;
    }

    const view = getView(seekEl.closest('.ink-player'));
    if (!view) {
      return;
    }

    if (event.key === ' ' || event.key === 'Enter') {
      event.preventDefault();
      view.playBtn.click();
      return;
    }

    const duration = getEffectiveDuration(view.root, view.audio);
    if (duration <= 0) {
      return;
    }

    const step = event.shiftKey ? 15 : 5;
    if (event.key === 'ArrowRight' || event.key === 'ArrowUp') {
      event.preventDefault();
      seekToRatio(view, clamp((view.audio.currentTime + step) / duration, 0, 1));
    } else if (event.key === 'ArrowLeft' || event.key === 'ArrowDown') {
      event.preventDefault();
      seekToRatio(view, clamp((view.audio.currentTime - step) / duration, 0, 1));
    } else if (event.key === 'Home') {
      event.preventDefault();
      seekToRatio(view, 0);
    } else if (event.key === 'End') {
      event.preventDefault();
      seekToRatio(view, 1);
    }
  });

  // Volume range slider
  document.addEventListener('input', (event) => {
    const volEl = event.target instanceof HTMLInputElement
      ? event.target.closest('.ink-player [data-role="volume"]')
      : null;
    if (!volEl) {
      return;
    }

    const view = getView(volEl.closest('.ink-player'));
    if (!view) {
      return;
    }

    const nextVol = clamp(Number(volEl.value), 0, 1);
    setAudioVolumeState(view, nextVol, nextVol <= 0.001);
    if (nextVol > 0.01) {
      view.lastNonZeroVolume = nextVol;
    }
    writeStoredVolume(nextVol);
    updateVolumeUI(view);
  });

  // Native <audio> media events (capture phase: media events do not bubble)
  document.addEventListener('play', (event) => {
    if (event.target instanceof HTMLAudioElement) {
      for (const other of document.querySelectorAll('audio')) {
        if (other !== event.target && !other.paused) {
          other.pause();
        }
      }
    }

    const view = getViewFromAudio(event.target);
    if (view) {
      updatePlayState(view);
    }
  }, { capture: true });

  function onAudioEvent(type, handler) {
    document.addEventListener(type, (event) => {
      const view = getViewFromAudio(event.target);
      if (view) {
        handler(view);
      }
    }, { capture: true });
  }

  function updateMetadataUI(view) {
    updateTimeUI(view);
    updateBuffered(view);
  }

  onAudioEvent('loadstart', (view) => {
    const current = getAudioVolumeState(view);
    setAudioVolumeState(view, readStoredVolume(), current.muted);
    updateVolumeUI(view);
    updatePlayState(view);
    updateMetadataUI(view);
  });

  onAudioEvent('pause', updatePlayState);
  onAudioEvent('ended', (view) => {
    updatePlayState(view);
    updateTimeUI(view);
  });
  onAudioEvent('timeupdate', updateTimeUI);
  onAudioEvent('loadedmetadata', updateMetadataUI);
  onAudioEvent('durationchange', updateMetadataUI);
  onAudioEvent('progress', updateBuffered);
  onAudioEvent('emptied', (view) => {
    if (activeScrubView === view) {
      activeScrubView = null;
    }
    view.isScrubbing = false;
    view.root.classList.remove('is-scrubbing');
    updatePlayState(view);
    updateMetadataUI(view);
  });
  onAudioEvent('volumechange', updateVolumeUI);
})();
