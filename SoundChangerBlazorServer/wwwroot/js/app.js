// =============
// SoundChanger - Browser JavaScript Utilities
// =============
// Provides drag-and-drop support for file inputs and audio playback utilities.
// All functions are exposed to the Blazor runtime via window.* for JS interop.

(() => {
  let dragAndDropInitialized = false;

  // Initialize drag-and-drop support for Blazor InputFile components
  window.initDragAndDrop = () => {
    if (dragAndDropInitialized) {
      return;
    }

    dragAndDropInitialized = true;

    const dragOver = (event) => {
      const label = event.target?.closest?.('.file-input-label');
      if (!label) {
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

      // Ignore transitions between child elements inside the same dropzone.
      if (event.relatedTarget && label.contains(event.relatedTarget)) {
        return;
      }

      label.classList.remove('drag-over');
    };

    const drop = (event) => {
      const label = event.target?.closest?.('.file-input-label');
      if (!label) {
        return;
      }

      event.preventDefault();
      label.classList.remove('drag-over');

      const input = label.querySelector('.file-input');
      if (!input || !event.dataTransfer?.files?.length) {
        return;
      }

      input.files = event.dataTransfer.files;
      input.dispatchEvent(new Event('change', { bubbles: true }));
    };

    document.addEventListener('dragover', dragOver);
    document.addEventListener('dragleave', dragLeave);
    document.addEventListener('drop', drop);
  };

  // Set the volume of an audio HTML element
  window.setAudioVolume = (elementId, volume) => {
    const element = document.getElementById(elementId);
    if (element && typeof volume === 'number' && Number.isFinite(volume)) {
      element.volume = Math.max(0, Math.min(1, volume));
    }
  };

  // Trigger a file download from a given URL
  window.downloadFileFromFile = (fileName, url) => {
    const link = document.createElement('a');
    link.href = url;
    link.setAttribute('download', fileName || 'download');
    document.body.appendChild(link);
    link.click();
    document.body.removeChild(link);
  };

  // Smoothly scroll a target section into view
  window.scrollToElement = (elementId) => {
    const element = document.getElementById(elementId);
    if (element) {
      element.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }
  };

  // Initialize when the DOM is ready
  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', window.initDragAndDrop, { once: true });
  } else {
    window.initDragAndDrop();
  }
})();
