// Drag and drop support for the Blazor InputFile component.
document.addEventListener('dragover', event => {
    const label = event.target.closest?.('.file-input-label');
    if (!label) {
        return;
    }

    event.preventDefault();
    label.classList.add('drag-over');
});

document.addEventListener('dragleave', event => {
    const label = event.target.closest?.('.file-input-label');
    if (label) {
        label.classList.remove('drag-over');
    }
});

document.addEventListener('drop', event => {
    const label = event.target.closest?.('.file-input-label');
    if (!label) {
        return;
    }

    event.preventDefault();
    label.classList.remove('drag-over');

    const input = label.querySelector('.file-input');
    if (!input || !event.dataTransfer?.files.length) {
        return;
    }

    input.files = event.dataTransfer.files;
    input.dispatchEvent(new Event('change', { bubbles: true }));
});

window.setAudioVolume = (elementId, volume) => {
    const element = document.getElementById(elementId);
    if (element) {
        element.volume = volume;
    }
};

window.downloadFileFromFile = (fileName, url) => {
    const link = document.createElement('a');
    link.href = url;
    link.setAttribute('download', fileName || 'download');
    document.body.appendChild(link);
    link.click();
    document.body.removeChild(link);
};
