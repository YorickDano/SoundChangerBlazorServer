window.cutterInterop = (() => {
    let controller;
    let dotNetReference;
    let player;
    let playButton;
    let previousStart;

    function getNumber(id) {
        const element = document.getElementById(id);
        return element ? Number(element.value) : 0;
    }

    function init(reference) {
        dispose();
        dotNetReference = reference;

        player = document.getElementById('hPlayer');
        playButton = document.getElementById('playBut');
        const cutButton = document.getElementById('cutBut');

        if (!player || !playButton || !cutButton) {
            return;
        }

        controller = new AbortController();
        const { signal } = controller;

        player.addEventListener('timeupdate', () => {
            const start = getNumber('fromSlider');
            const end = getNumber('toSlider');

            if (player.currentTime >= end) {
                player.pause();
                player.currentTime = start;
                playButton.value = 'Play';
            }
        }, { signal });

        cutButton.addEventListener('click', () => {
            const start = Math.trunc(getNumber('fromSlider'));
            const end = Math.trunc(getNumber('toSlider'));
            dotNetReference?.invokeMethodAsync('Cut', start, end);
        }, { signal });

        playButton.addEventListener('click', () => {
            const start = getNumber('fromSlider');

            if (player.currentTime < start || previousStart !== start) {
                player.currentTime = start;
            }

            previousStart = start;

            if (player.paused) {
                player.play().catch(() => { });
                playButton.value = 'Pause';
            } else {
                player.pause();
                playButton.value = 'Play';
            }
        }, { signal });
    }

    function dispose() {
        controller?.abort();
        controller = undefined;
        dotNetReference = undefined;
        player = undefined;
        playButton = undefined;
        previousStart = undefined;
    }

    return { init, dispose };
})();
