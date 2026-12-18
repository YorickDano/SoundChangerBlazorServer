// =============
// SoundChanger - Browser JavaScript Utilities
// =============
// Lightweight global utilities always needed across pages: drag-and-drop for
// Blazor InputFile and small DOM/download helpers under window.soundChanger.

(() => {
  let dragAndDropInitialized = false;

  function initDragAndDrop() {
    if (dragAndDropInitialized) {
      return;
    }

    dragAndDropInitialized = true;

    const isFileDrag = (event) =>
      Array.from(event.dataTransfer?.types ?? []).includes('Files');

    const dragOver = (event) => {
      const label = event.target?.closest?.('.file-input-label');
      if (isFileDrag(event)) {
        event.preventDefault();
        if (event.dataTransfer) {
          event.dataTransfer.dropEffect = label ? 'copy' : 'none';
        }
      }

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
      if (!input || !event.dataTransfer?.files?.length) {
        return;
      }

      const dt = new DataTransfer();
      dt.items.add(event.dataTransfer.files[0]);
      input.files = dt.files;
      input.dispatchEvent(new Event('change', { bubbles: true }));
    };

    document.addEventListener('dragover', dragOver);
    document.addEventListener('dragleave', dragLeave);
    document.addEventListener('drop', drop);
  }

  window.soundChanger = {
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
    }
  };

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', initDragAndDrop, { once: true });
  } else {
    initDragAndDrop();
  }
})();
