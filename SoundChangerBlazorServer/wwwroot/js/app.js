// =============
// SoundChanger - Browser JavaScript Utilities
// =============
// Lightweight global utilities always needed across pages: drag-and-drop for
// Blazor InputFile and small DOM/download helpers under window.soundChanger.

(() => {
  let dragAndDropInitialized = false;
  let activeUploadController = null;

  function initDragAndDrop() {
    if (dragAndDropInitialized) {
      return;
    }

    dragAndDropInitialized = true;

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

    confirmSignIn() {
      const dialog = document.getElementById('sign-in-confirmation');
      if (!dialog || dialog.open) return false;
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

    scrollToElement(elementId) {
      const element = document.getElementById(elementId);
      if (element) {
        element.scrollIntoView({ behavior: 'smooth', block: 'start' });
      }
    },

    async uploadSelectedFile(inputId, antiforgeryToken, maxUploadBytes) {
      const input = document.getElementById(inputId);
      const files = input?.files ? Array.from(input.files) : [];
      if (input) {
        input.value = '';
      }

      if (files.length === 0) {
        return { status: 'empty' };
      }

      if (files.length > 1) {
        return { status: 'error', error: 'Please upload one audio file at a time.' };
      }

      const file = files[0];
      if (file.size <= 0) {
        return {
          status: 'error',
          error: 'Could not read this audio file. Make sure it is a valid, uncorrupted audio track.'
        };
      }

      if (maxUploadBytes > 0 && file.size > maxUploadBytes) {
        const limitMb = Math.round(maxUploadBytes / 1024 / 1024);
        return {
          status: 'error',
          error: `Files larger than ${limitMb} MB are not supported.`
        };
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

        return {
          status: 'error',
          error: payload?.error || 'Could not open the selected file. Please choose a valid audio file.'
        };
      } catch (err) {
        if (err?.name === 'AbortError') {
          return { status: 'aborted' };
        }

        return {
          status: 'error',
          error: 'Could not upload the selected file. Please try again.'
        };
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
    }
  };

  const rangeFormats = {
    x: (v) => String(Math.round(v * 100) / 100),
    db: (v) => {
      const d = Math.round(v * 10) / 10;
      return Math.abs(d) < 0.05 ? '0 dB' : `${d > 0 ? '+' : ''}${d} dB`;
    },
    f1: (v) => v.toFixed(1),
    f2: (v) => v.toFixed(2)
  };

  document.addEventListener('input', (e) => {
    const el = e.target;
    if (!(el instanceof HTMLInputElement) || el.type !== 'range' || !el.dataset.format) {
      return;
    }

    const v = +el.value;
    const min = +el.min;
    const max = +el.max;
    if (!el.classList.contains('range-static')) {
      el.style.setProperty('--fill', `${max > min ? Math.round((v - min) / (max - min) * 1000) / 10 : 0}%`);
    }

    const text = el.id ? document.querySelector(`[data-value-for="${el.id}"]`)?.firstChild : null;
    if (text?.nodeType === Node.TEXT_NODE) {
      text.nodeValue = (rangeFormats[el.dataset.format] ?? rangeFormats.x)(v);
    }
  });

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', initDragAndDrop, { once: true });
  } else {
    initDragAndDrop();
  }
})();
