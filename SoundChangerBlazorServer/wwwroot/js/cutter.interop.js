// =============
// SoundChanger Cutter Interop
// =============
// Bridge between the Blazor UI and the audio cutter logic.
// Exposes init() and dispose() methods for the Blazor component to manage lifecycle.

const cutterState = (() => {
  let controller;
  let dotNetReference;
  let player;
  let playButton;
  let fromSlider;
  let toSlider;
  let fromValue;
  let toValue;
  let previousStart = 0;

  const getNumber = (element) => {
    if (!element) {
      return 0;
    }

    const parsed = Number(element.value);
    return Number.isFinite(parsed) ? parsed : 0;
  };

  const formatTime = (totalSeconds) => {
    const clamped = Math.max(0, Math.floor(totalSeconds));
    const hours = Math.floor(clamped / 3600);
    const minutes = Math.floor((clamped % 3600) / 60);
    const seconds = clamped % 60;
    const pad = (n) => String(n).padStart(2, '0');

    return hours > 0
      ? `${pad(hours)}:${pad(minutes)}:${pad(seconds)}`
      : `${pad(minutes)}:${pad(seconds)}`;
  };

  const syncLabels = () => {
    if (fromValue && fromSlider) {
      fromValue.textContent = formatTime(getNumber(fromSlider));
    }

    if (toValue && toSlider) {
      toValue.textContent = formatTime(getNumber(toSlider));
    }
  };

  const syncPlayLabel = () => {
    if (!playButton || !player) {
      return;
    }

    const label = player.paused ? 'Play' : 'Pause';
    if (playButton.tagName === 'INPUT') {
      playButton.value = label;
    } else {
      playButton.textContent = label;
    }
  };

  const init = (reference) => {
    dispose();

    dotNetReference = reference;

    player = document.getElementById('player');
    playButton = document.getElementById('playBut');
    const cutButton = document.getElementById('cutBut');
    fromSlider = document.getElementById('fromSlider');
    toSlider = document.getElementById('toSlider');
    fromValue = document.getElementById('fromValue');
    toValue = document.getElementById('toValue');

    if (!player || !playButton || !cutButton || !fromSlider || !toSlider) {
      return;
    }

    controller = new AbortController();
    const { signal } = controller;

    syncLabels();
    syncPlayLabel();

    player.addEventListener('loadedmetadata', () => {
      if (Number.isFinite(player.duration) && player.duration > 0) {
        const currentMax = Number(toSlider.max) || 0;
        if (currentMax <= 0) {
          const durationStr = player.duration.toFixed(2);
          fromSlider.max = durationStr;
          toSlider.max = durationStr;
          toSlider.value = durationStr;
          syncLabels();
        }
      }
    }, { signal });

    fromSlider.addEventListener('input', () => {
      const start = getNumber(fromSlider);
      const end = getNumber(toSlider);

      if (start >= end) {
        const minGap = 0.1;
        const max = Number(toSlider.max) || end;
        const adjustedEnd = Math.min(max, start + minGap);
        if (adjustedEnd > start) {
          toSlider.value = String(adjustedEnd);
        } else {
          fromSlider.value = String(Math.max(0, end - minGap));
        }
      }

      syncLabels();
    }, { signal });

    toSlider.addEventListener('input', () => {
      const start = getNumber(fromSlider);
      const end = getNumber(toSlider);

      if (end <= start) {
        const minGap = 0.1;
        const adjustedStart = Math.max(0, end - minGap);
        if (adjustedStart < end) {
          fromSlider.value = String(adjustedStart);
        } else {
          toSlider.value = String(Math.min(Number(toSlider.max) || end, start + minGap));
        }
      }

      syncLabels();
    }, { signal });

    player.addEventListener('timeupdate', () => {
      const start = getNumber(fromSlider);
      const end = getNumber(toSlider);

      if (end > start && player.currentTime >= end) {
        player.pause();
        player.currentTime = start;
        syncPlayLabel();
      }
    }, { signal });

    player.addEventListener('play', syncPlayLabel, { signal });
    player.addEventListener('pause', syncPlayLabel, { signal });
    player.addEventListener('ended', syncPlayLabel, { signal });

    cutButton.addEventListener('click', () => {
      if (cutButton.disabled || !dotNetReference) {
        return;
      }

      const start = Number(getNumber(fromSlider).toFixed(2));
      const end = Number(getNumber(toSlider).toFixed(2));

      dotNetReference.invokeMethodAsync('Cut', start, end).catch(() => {
        // Circuit may have disconnected while the cut request was in flight.
      });
    }, { signal });

    playButton.addEventListener('click', () => {
      const start = getNumber(fromSlider);
      const end = getNumber(toSlider);

      if (player.currentTime < start || player.currentTime >= end || previousStart !== start) {
        player.currentTime = start;
      }

      previousStart = start;

      if (player.paused) {
        player.play().catch(() => {
          syncPlayLabel();
        });
      } else {
        player.pause();
      }

      syncPlayLabel();
    }, { signal });
  };

  const dispose = () => {
    controller?.abort();
    controller = undefined;
    dotNetReference = undefined;
    player = undefined;
    playButton = undefined;
    fromSlider = undefined;
    toSlider = undefined;
    fromValue = undefined;
    toValue = undefined;
    previousStart = 0;
  };

  return { init, dispose };
})();

window.cutterInterop = cutterState;
