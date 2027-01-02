// =============
// SoundChanger - Browser JavaScript Utilities
// =============
// Lightweight global utilities always needed across pages: drag-and-drop for
// Blazor InputFile and small DOM/download helpers under window.soundChanger.

(() => {
  document.getElementById('reconnect-reload')?.addEventListener('click', () => location.reload());

  let activeUploadController = null;

  function initDragAndDrop() {
    const isFileDrag = (event) =>
      Array.from(event.dataTransfer?.types ?? []).includes('Files');

    const dragOver = (event) => {
      const label = event.target?.closest?.('.file-input-label');
      const input = label?.querySelector('.file-input');
      const canDrop = Boolean(label && input && !input.disabled);
      if (isFileDrag(event)) {
        event.preventDefault();
        if (event.dataTransfer) {
          event.dataTransfer.dropEffect = canDrop ? 'copy' : 'none';
        }
      }

      if (!label) {
        return;
      }

      if (!canDrop) {
        label.classList.remove('drag-over');
        return;
      }

      event.preventDefault();
      label.classList.add('drag-over');
    };

    const dragLeave = (event) => {
      const label = event.target?.closest?.('.file-input-label');
      if (!label) {
        return;
      }

      if (event.relatedTarget && label.contains(event.relatedTarget)) {
        return;
      }

      label.classList.remove('drag-over');
    };

    const drop = (event) => {
      const label = event.target?.closest?.('.file-input-label');
      if (isFileDrag(event)) {
        event.preventDefault();
      }

      if (!label) {
        return;
      }

      event.preventDefault();
      label.classList.remove('drag-over');

      const input = label.querySelector('.file-input');
      if (!input || input.disabled || !event.dataTransfer?.files?.length) {
        return;
      }

      const dt = new DataTransfer();
      for (const file of event.dataTransfer.files) {
        dt.items.add(file);
      }
      input.files = dt.files;
      input.dispatchEvent(new Event('change', { bubbles: true }));
    };

    document.addEventListener('dragover', dragOver);
    document.addEventListener('dragleave', dragLeave);
    document.addEventListener('drop', drop);
  }

  window.soundChanger = {
    pauseRejectedCircuit() {
      // Let the render and interop acknowledgement finish before closing the connection.
      // Retry and sign-in use full-page links so they still work while paused.
      setTimeout(() => window.Blazor.pauseCircuit().catch(() => {}), 0);
    },

    hasActiveUpload() {
      return activeUploadController !== null;
    },

    confirmSignIn() {
      const dialog = document.getElementById('sign-in-confirmation');
      if (!dialog || dialog.open) return false;
      const uploading = activeUploadController !== null;
      const defaultWarning = document.getElementById('sign-in-warning');
      const uploadWarning = document.getElementById('sign-in-upload-warning');
      if (defaultWarning && uploadWarning) {
        defaultWarning.hidden = uploading;
        uploadWarning.hidden = !uploading;
        dialog.setAttribute('aria-describedby', uploading ? 'sign-in-upload-warning' : 'sign-in-warning');
      }
      dialog.returnValue = 'wait';
      dialog.showModal();
      return new Promise(resolve => {
        dialog.addEventListener('close', () => resolve(dialog.returnValue === 'sign-in'), { once: true });
      });
    },

    triggerDownload(fileName, url) {
      if (!url) {
        return;
      }

      const link = document.createElement('a');
      link.href = url;
      link.setAttribute('download', fileName || 'download');
      document.body.appendChild(link);
      link.click();
      document.body.removeChild(link);
    },

    syncStudioSliders() {
      document.querySelectorAll('#edit-section input[type="range"][data-format]').forEach(updateRangeFill);
    },

    scrollToElement(elementId) {
      const element = document.getElementById(elementId);
      if (element) {
        element.scrollIntoView({ block: 'start' });
      }
    },

    pulseElement(elementId, className = 'is-pulsing') {
      const element = document.getElementById(elementId);
      if (!element) {
        return;
      }

      element.classList.remove(className);
      void element.offsetWidth;
      element.classList.add(className);
      element.addEventListener('animationend', () => element.classList.remove(className), { once: true });
    },

    notifications: (() => {
      const STORAGE_KEY = 'sc.notifications';

      const readPreference = () => {
        try {
          return localStorage.getItem(STORAGE_KEY) === 'on';
        } catch {
          return false;
        }
      };

      const writePreference = (enabled) => {
        try {
          localStorage.setItem(STORAGE_KEY, enabled ? 'on' : 'off');
        } catch {
          // Ignore storage quota or private-mode restrictions.
        }
      };

      const getState = () => {
        if (typeof Notification === 'undefined') {
          return 'unsupported';
        }

        if (Notification.permission === 'denied') {
          return 'denied';
        }

        if (Notification.permission === 'granted' && readPreference()) {
          return 'enabled';
        }

        return 'disabled';
      };

      return {
        getState,

        async toggle() {
          if (typeof Notification === 'undefined') {
            return 'unsupported';
          }

          if (getState() === 'enabled') {
            writePreference(false);
            return 'disabled';
          }

          if (Notification.permission === 'denied') {
            return 'denied';
          }

          if (Notification.permission === 'granted') {
            writePreference(true);
            return 'enabled';
          }

          try {
            const permission = await Notification.requestPermission();
            if (permission === 'granted') {
              writePreference(true);
              return 'enabled';
            }

            return permission === 'denied' ? 'denied' : 'disabled';
          } catch {
            return 'disabled';
          }
        },

        notifyIfHidden(title, body, tag) {
          if (!document.hidden || getState() !== 'enabled') {
            return false;
          }

          try {
            const notification = new Notification(title || 'SoundChanger', {
              body: body || '',
              tag: tag || undefined
            });
            notification.onclick = () => {
              window.focus();
              notification.close();
            };
            return true;
          } catch {
            return false;
          }
        }
      };
    })(),

    async uploadSelectedFile(inputId, antiforgeryToken, maxUploadBytes, uploadId) {
      const input = document.getElementById(inputId);
      const files = input?.files ? Array.from(input.files) : [];
      if (input) {
        input.value = '';
      }

      if (files.length === 0) {
        return { status: 'empty' };
      }

      if (files.length > 1) {
        return { status: 'error', code: 'multiple' };
      }

      const file = files[0];
      if (file.size <= 0) {
        return { status: 'error', code: 'empty-file' };
      }

      if (maxUploadBytes > 0 && file.size > maxUploadBytes) {
        return { status: 'error', code: 'too-large' };
      }

      activeUploadController?.abort();
      const controller = new AbortController();
      activeUploadController = controller;

      try {
        const response = await fetch('/media/upload', {
          method: 'POST',
          credentials: 'same-origin',
          headers: {
            'RequestVerificationToken': antiforgeryToken || '',
            'X-File-Name': encodeURIComponent(file.name),
            'X-Upload-Id': uploadId || '',
            'Content-Type': 'application/octet-stream'
          },
          body: file,
          signal: controller.signal
        });

        let payload = null;
        try {
          payload = await response.json();
        } catch {
          payload = null;
        }

        if (response.ok && payload && payload.trackId > 0) {
          return { status: 'ok', trackId: payload.trackId };
        }

        return payload?.error
          ? { status: 'error', error: payload.error }
          : { status: 'error', code: 'unexpected' };
      } catch (err) {
        if (err?.name === 'AbortError') {
          return { status: 'aborted' };
        }

        return { status: 'error', code: 'network' };
      } finally {
        if (activeUploadController === controller) {
          activeUploadController = null;
        }
      }
    },

    abortUpload() {
      if (activeUploadController) {
        activeUploadController.abort();
        activeUploadController = null;
      }
    },

    presets: (() => {
      const STORAGE_KEY = 'sc.presets';
      const DEFAULT_MAX_PRESETS = 24;

      const finiteNumberOr = (value, fallback) =>
        typeof value === 'number' && Number.isFinite(value) ? value : fallback;

      const normalizeLimit = (maxCount) =>
        typeof maxCount === 'number' && Number.isInteger(maxCount) && maxCount > 0
          ? maxCount
          : DEFAULT_MAX_PRESETS;

      const sanitizeEntry = (item) => ({
        id: typeof item.id === 'string' ? item.id : '',
        name: typeof item.name === 'string' ? item.name : '',
        tempo: finiteNumberOr(item.tempo, 1.0),
        pitch: finiteNumberOr(item.pitch, 1.0),
        volume: finiteNumberOr(item.volume, 1.0),
        bassGainDb: finiteNumberOr(item.bassGainDb, 0.0),
        quality: finiteNumberOr(item.quality, 1.0)
      });

      const readAll = (maxCount) => {
        const limit = normalizeLimit(maxCount);
        const raw = localStorage.getItem(STORAGE_KEY);
        if (!raw) {
          return [];
        }

        const parsed = JSON.parse(raw);
        if (!Array.isArray(parsed)) {
          return [];
        }

        const seenNames = new Set();
        const result = [];
        for (const item of parsed) {
          if (result.length >= limit) {
            break;
          }
          if (!item || typeof item !== 'object') {
            continue;
          }

          const entry = sanitizeEntry(item);
          const key = entry.name.trim().toLowerCase();
          if (!key || seenNames.has(key)) {
            continue;
          }

          seenNames.add(key);
          result.push(entry);
        }

        return result;
      };

      return {
        load(maxCount) {
          try {
            return readAll(maxCount);
          } catch {
            return null;
          }
        },

        upsert(preset, maxCount) {
          try {
            if (!preset || typeof preset !== 'object') {
              return { status: 'error', presets: null };
            }

            const limit = normalizeLimit(maxCount);
            const current = readAll(limit);
            const entry = sanitizeEntry(preset);
            const targetName = entry.name.trim().toLowerCase();
            if (!targetName) {
              return { status: 'error', presets: null };
            }

            const existing = current.find((p) => p.name.trim().toLowerCase() === targetName);
            if (!existing && current.length >= limit) {
              return { status: 'limit', presets: current };
            }

            const saved = existing ? { ...entry, id: existing.id || entry.id } : entry;
            const next = [
              saved,
              ...current.filter((p) =>
                p.id !== saved.id && p.name.trim().toLowerCase() !== targetName)
            ].slice(0, limit);

            localStorage.setItem(STORAGE_KEY, JSON.stringify(next));
            return { status: 'ok', presets: next };
          } catch {
            return { status: 'error', presets: null };
          }
        },

        remove(presetId, maxCount) {
          try {
            const limit = normalizeLimit(maxCount);
            const current = readAll(limit);
            const next = current.filter((p) => p.id !== presetId);
            if (next.length !== current.length) {
              localStorage.setItem(STORAGE_KEY, JSON.stringify(next));
            }
            return { status: 'ok', presets: next };
          } catch {
            return { status: 'error', presets: null };
          }
        }
      };
    })()
  };

  const formatSignedTenths = (value, unit) => {
    const rounded = Math.round(value * 10) / 10;
    return Math.abs(rounded) < 0.05 ? `0 ${unit}` : `${rounded > 0 ? '+' : ''}${rounded} ${unit}`;
  };

  function updateRangeFill(el) {
    const min = +el.min;
    const max = +el.max;
    if (!el.classList.contains('range-static')) {
      el.style.setProperty('--fill', `${max > min ? Math.round((+el.value - min) / (max - min) * 1000) / 10 : 0}%`);
    }
  }

  const rangeFormats = {
    x: (v) => String(Math.round(v * 100) / 100),
    db: (v) => formatSignedTenths(v, 'dB'),
    st: (v) => formatSignedTenths(v, 'st'),
    f1: (v) => v.toFixed(1),
    f2: (v) => v.toFixed(2)
  };

  document.addEventListener('input', (e) => {
    const el = e.target;
    if (!(el instanceof HTMLInputElement) || el.type !== 'range' || !el.dataset.format) {
      return;
    }

    if (el.dataset.unsnapped === 'true') {
      el.dataset.commitOnRelease = 'true';
    }

    const v = +el.value;
    updateRangeFill(el);

    const text = el.id ? document.querySelector(`[data-value-for="${el.id}"]`)?.firstChild : null;
    if (text?.nodeType === Node.TEXT_NODE) {
      text.nodeValue = (rangeFormats[el.dataset.format] ?? rangeFormats.x)(v);
    }
  });

  document.addEventListener('change', (e) => {
    const el = e.target;
    if (el instanceof HTMLInputElement && el.dataset.commitOnRelease) {
      delete el.dataset.commitOnRelease;
    }
  });

  const flushUnsnappedRange = (el) => {
    if (el instanceof HTMLInputElement && el.dataset.commitOnRelease === 'true') {
      delete el.dataset.commitOnRelease;
      el.dispatchEvent(new Event('change', { bubbles: true }));
    }
  };

  document.addEventListener('pointerup', () => {
    document.querySelectorAll('input[type="range"][data-commit-on-release="true"]').forEach(flushUnsnappedRange);
  });

  document.addEventListener('keyup', (e) => flushUnsnappedRange(e.target));
  document.addEventListener('blur', (e) => flushUnsnappedRange(e.target), true);

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', initDragAndDrop, { once: true });
  } else {
    initDragAndDrop();
  }
})();
