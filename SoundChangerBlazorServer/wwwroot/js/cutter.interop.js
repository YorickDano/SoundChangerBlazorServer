// ==========================================================
// SoundChanger — Single-Bar Interactive Waveform Cutter Interop (ES Module)
// ==========================================================
// Lazy-loaded by Cutter.razor. Renders a HiDPI waveform timeline with a unified
// selection bar, draggable handles, zoom/minimap, live fade preview, and splice-skip.

const cutterModule = (() => {
  const MIN_SELECTION_SEC = 0.1;
  const RULER_HEIGHT = 26;
  const HANDLE_HIT_PX = 14;
  const MIN_VISIBLE_SEC = 1;
  const BAR_STEP_PX = 3;
  const IDLE_SUSPEND_MS = 1500;
  const START_TIMEOUT_MS = 250;
  const VOLUME_RAMP_SECONDS = 0.015;
  const FADE_CURVE_POINTS = 64;

  const boundAudioGraphs = new WeakMap();

  let dotNetRef = null;
  let abortController = null;
  let peaksAbortController = null;
  let resizeObserver = null;
  let rafId = null;
  let transportTimer = null;
  let redrawRafId = null;
  let overlayRedrawRafId = null;
  let readoutsDirty = false;
  let idleSuspendTimer = 0;
  let activeAudioGraph = null;
  let peaksToken = 0;
  let lastCurrentTimeText = '';
  let lastTotalTimeText = '';

  let root = null;
  let audio = null;
  let canvas = null;
  let ctx = null;
  let overlayCanvas = null;
  let overlayCtx = null;
  let waveActiveCanvas = null;
  let waveActiveCtx = null;
  let waveInactiveCanvas = null;
  let waveInactiveCtx = null;
  let waveCacheKey = '';
  let minimapPeaksCanvas = null;
  let minimapPeaksCacheKey = '';
  let bgGrad = null;
  let mistGrad = null;
  let keepSelGrad = null;
  let activeGradKeep = null;
  let activeGradRemove = null;
  let activeGradWaveHeight = 0;
  let cachedMonoCharWidth = 6;
  let minimapCanvas = null;
  let minimapCtx = null;
  let minimapWrap = null;
  let loadingOverlay = null;
  let unavailableOverlay = null;

  let elPlayBtn = null;
  let elPlayIcon = null;
  let elCurrentTime = null;
  let elTotalTime = null;
  let elStartInput = null;
  let elEndInput = null;
  let elSelectionDur = null;
  let elOutputDur = null;
  let elZoomLabel = null;
  let elLoopBtn = null;
  let elMuteBtn = null;
  let elVolSlider = null;
  let elCrossfadeHint = null;

  let state = createDefaultState();

  function createDefaultState() {
    return {
      audioUrl: '',
      peaksUrl: '',
      duration: 0,
      start: 0,
      end: 0,
      mode: 'keep', // 'keep' | 'remove'
      fadeIn: 0,
      fadeOut: 0,
      crossfade: 0,
      loop: false,
      zoom: 1,
      viewStart: 0,
      playhead: 0,
      isPlaying: false,
      splicePreviewEnd: null,
      baseVolume: window.soundChangerVolume?.get() ?? 0.6,
      muted: false,
      peaks: null,
      isLoadingPeaks: false,
      waveformFailed: false,
      hoverTime: null,
      hoverZone: null,
      drag: null,
      canvasWidth: 800,
      canvasHeight: 168,
      minimapWidth: 800,
      minimapHeight: 28
    };
  }

  // ---------- Formatting & Parsing ----------

  function formatTime(sec, showTenths = true) {
    if (!Number.isFinite(sec) || sec < 0) sec = 0;
    if (!showTenths) {
      const s = Math.round(sec);
      return `${String(Math.floor(s / 60)).padStart(2, '0')}:${String(s % 60).padStart(2, '0')}`;
    }
    const t = Math.round(sec * 10);
    const mm = String(Math.floor(t / 600)).padStart(2, '0');
    const ss = String(Math.floor((t % 600) / 10)).padStart(2, '0');
    return `${mm}:${ss}.${t % 10}`;
  }

  function parseTimeInput(raw) {
    if (typeof raw !== 'string') return NaN;
    const trimmed = raw.trim().replace(',', '.');
    if (!trimmed) return NaN;
    if (trimmed.includes(':')) {
      const parts = trimmed.split(':').map(Number);
      if (parts.some(Number.isNaN)) return NaN;
      if (parts.length === 2) return parts[0] * 60 + parts[1];
      if (parts.length === 3) return parts[0] * 3600 + parts[1] * 60 + parts[2];
      return NaN;
    }
    return Number(trimmed);
  }

  function clamp(v, min, max) {
    return Math.min(max, Math.max(min, v));
  }

  // ---------- Coordinate Conversions ----------

  function getVisibleDuration() {
    if (state.duration <= 0) return 1;
    return state.duration / state.zoom;
  }

  function clampViewStart() {
    const maxStart = Math.max(0, state.duration - getVisibleDuration());
    state.viewStart = clamp(state.viewStart, 0, maxStart);
  }

  function timeToX(t) {
    const vis = getVisibleDuration();
    if (vis <= 0) return 0;
    return ((t - state.viewStart) / vis) * state.canvasWidth;
  }

  function xToTime(x) {
    const vis = getVisibleDuration();
    return clamp(state.viewStart + (x / Math.max(1, state.canvasWidth)) * vis, 0, state.duration);
  }

  // ---------- Server-Side Waveform Peaks ----------

  function invalidateWaveCache() {
    waveCacheKey = '';
    minimapPeaksCacheKey = '';
  }

  function cancelPendingOverlayRedraw() {
    if (overlayRedrawRafId !== null) {
      cancelAnimationFrame(overlayRedrawRafId);
      overlayRedrawRafId = null;
    }
  }

  function drawOverlayLayer() {
    drawOverlay();
    drawMinimap();
  }

  function requestRedraw() {
    if (redrawRafId !== null || !ctx || !canvas) return;
    cancelPendingOverlayRedraw();
    redrawRafId = requestAnimationFrame(() => {
      redrawRafId = null;
      draw();
    });
  }

  function requestOverlayRedraw() {
    if (redrawRafId !== null || overlayRedrawRafId !== null || !ctx || !canvas) return;
    overlayRedrawRafId = requestAnimationFrame(() => {
      overlayRedrawRafId = null;
      drawOverlayLayer();
    });
  }

  function cancelPendingRedraw() {
    if (redrawRafId !== null) {
      cancelAnimationFrame(redrawRafId);
      redrawRafId = null;
    }
    cancelPendingOverlayRedraw();
  }

  const PEAKS_RETRY_STATUSES = new Set([429, 503]);
  const PEAKS_MAX_RETRIES = 3;

  async function fetchPeaksWithRetry(url, signal) {
    for (let attempt = 0; ; attempt++) {
      const response = await fetch(url, { signal, credentials: 'same-origin' });
      if (!PEAKS_RETRY_STATUSES.has(response.status) || attempt >= PEAKS_MAX_RETRIES) return response;
      const retryAfter = Number(response.headers.get('Retry-After'));
      const delayMs = Math.min(5000, Number.isFinite(retryAfter) && retryAfter > 0 ? retryAfter * 1000 : 500 * 2 ** attempt);
      await new Promise((resolve, reject) => {
        const timer = setTimeout(resolve, delayMs);
        signal.addEventListener('abort', () => {
          clearTimeout(timer);
          reject(new DOMException('Aborted', 'AbortError'));
        }, { once: true });
      });
    }
  }

  async function loadPeaks(peaksUrl, expectedAudioUrl) {
    peaksAbortController?.abort();
    peaksAbortController = new AbortController();
    const { signal } = peaksAbortController;

    const myToken = ++peaksToken;
    state.peaks = null;
    state.waveformFailed = false;
    state.isLoadingPeaks = true;
    setLoadingOverlay(true);
    setUnavailableOverlay(false);
    invalidateWaveCache();
    requestRedraw();

    try {
      const response = await fetchPeaksWithRetry(peaksUrl, signal);
      if (!response.ok || response.redirected) throw new Error(`HTTP ${response.status}`);
      const contentType = (response.headers?.get('content-type') || '').toLowerCase();
      if (!contentType.includes('application/octet-stream')) {
        throw new Error('Unexpected waveform peaks content type');
      }
      const bytes = new Uint8Array(await response.arrayBuffer());
      if (bytes.length === 0) throw new Error('Empty waveform peaks payload');
      if (myToken !== peaksToken || signal.aborted || state.audioUrl !== expectedAudioUrl) return;

      state.peaks = bytes;
      state.waveformFailed = false;
      invalidateWaveCache();
      setUnavailableOverlay(false);
      clampZoom();
    } catch (err) {
      if (signal.aborted || err?.name === 'AbortError') return;
      if (myToken !== peaksToken || state.audioUrl !== expectedAudioUrl) return;

      state.peaks = null;
      state.waveformFailed = true;
      invalidateWaveCache();
      setUnavailableOverlay(true);
      dotNetRef?.invokeMethodAsync('OnWaveformFailed', expectedAudioUrl).catch(() => {});
    } finally {
      if (myToken === peaksToken) {
        state.isLoadingPeaks = false;
        setLoadingOverlay(false);
        requestRedraw();
      }
    }
  }

  function setLoadingOverlay(visible) {
    if (loadingOverlay) {
      loadingOverlay.classList.toggle('is-visible', visible);
    }
  }

  function setUnavailableOverlay(visible) {
    if (unavailableOverlay) {
      unavailableOverlay.classList.toggle('is-visible', visible);
    }
  }

  // ---------- Canvas Sizing & Rendering ----------

  function rebuildStaticGraphics() {
    if (!ctx) return;
    const w = state.canvasWidth;
    const h = state.canvasHeight;
    const waveTop = RULER_HEIGHT;
    const waveHeight = Math.max(1, h - RULER_HEIGHT);

    bgGrad = ctx.createLinearGradient(0, 0, 0, h);
    bgGrad.addColorStop(0, '#0b0b0e');
    bgGrad.addColorStop(1, '#060608');

    mistGrad = ctx.createRadialGradient(w * 0.5, waveTop, 10, w * 0.5, waveTop, Math.max(11, w * 0.55));
    mistGrad.addColorStop(0, 'rgba(255, 255, 255, 0.045)');
    mistGrad.addColorStop(1, 'rgba(255, 255, 255, 0)');

    keepSelGrad = ctx.createLinearGradient(0, waveTop, w, h);
    keepSelGrad.addColorStop(0, 'rgba(247, 245, 240, 0.11)');
    keepSelGrad.addColorStop(0.55, 'rgba(236, 234, 229, 0.065)');
    keepSelGrad.addColorStop(1, 'rgba(247, 245, 240, 0.095)');

    ctx.font = '600 10px "Cascadia Code", "SF Mono", Consolas, monospace';
    cachedMonoCharWidth = Math.max(5, ctx.measureText('0').width);

    if (waveActiveCtx && activeGradWaveHeight !== waveHeight) {
      rebuildWaveActiveGradients(waveHeight);
    }
  }

  function rebuildWaveActiveGradients(waveHeight) {
    if (!waveActiveCtx) return;
    activeGradWaveHeight = waveHeight;

    activeGradKeep = waveActiveCtx.createLinearGradient(0, 0, 0, waveHeight);
    activeGradKeep.addColorStop(0, '#f7f5f0');
    activeGradKeep.addColorStop(0.5, '#d6d3cc');
    activeGradKeep.addColorStop(1, '#9e9b94');

    activeGradRemove = waveActiveCtx.createLinearGradient(0, 0, 0, waveHeight);
    activeGradRemove.addColorStop(0, '#f7f5f0');
    activeGradRemove.addColorStop(0.5, '#cfccc4');
    activeGradRemove.addColorStop(1, '#f7f5f0');
  }

  function resizeCanvases() {
    if (canvas && ctx) {
      const rect = canvas.getBoundingClientRect();
      const dpr = Math.min(window.devicePixelRatio || 1, 2);
      const w = Math.max(100, Math.round(rect.width));
      const h = Math.max(100, Math.round(rect.height));
      state.canvasWidth = w;
      state.canvasHeight = h;
      canvas.width = Math.round(w * dpr);
      canvas.height = Math.round(h * dpr);
      ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
      if (overlayCanvas && overlayCtx) {
        overlayCanvas.width = canvas.width;
        overlayCanvas.height = canvas.height;
        overlayCtx.setTransform(dpr, 0, 0, dpr, 0, 0);
      }
      rebuildStaticGraphics();
      invalidateWaveCache();
    }

    if (minimapCanvas && minimapCtx) {
      const rect = minimapCanvas.getBoundingClientRect();
      if (rect.width > 0 && rect.height > 0) {
        const dpr = Math.min(window.devicePixelRatio || 1, 2);
        const w = Math.round(rect.width);
        const h = Math.round(rect.height);
        state.minimapWidth = w;
        state.minimapHeight = h;
        minimapCanvas.width = Math.round(w * dpr);
        minimapCanvas.height = Math.round(h * dpr);
        minimapCtx.setTransform(dpr, 0, 0, dpr, 0, 0);
      }
    }

    clampZoom();
    draw();
  }

  function chooseTickStep(pixelsPerSec) {
    const steps = [0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300];
    const minPxBetweenMajor = 74;
    for (const s of steps) {
      if (s * pixelsPerSec >= minPxBetweenMajor) return s;
    }
    return 600;
  }

  function draw() {
    cancelPendingRedraw();
    drawScene();
    drawOverlay();
    drawMinimap();
  }

  function drawScene() {
    if (readoutsDirty) {
      readoutsDirty = false;
      updateReadouts();
    }
    if (!ctx || !canvas) return;
    const w = state.canvasWidth;
    const h = state.canvasHeight;
    const waveTop = RULER_HEIGHT;
    const waveHeight = h - RULER_HEIGHT;
    const midY = waveTop + waveHeight / 2;

    if (!bgGrad || !mistGrad || !keepSelGrad) {
      rebuildStaticGraphics();
    }

    ctx.clearRect(0, 0, w, h);

    // 1. Deep sumi-ink studio background matching main.css tokens
    ctx.fillStyle = bgGrad;
    ctx.fillRect(0, 0, w, h);

    // Subtle diffused ink mist at top center
    ctx.fillStyle = mistGrad;
    ctx.fillRect(0, waveTop, w, waveHeight);

    // Ruler strip
    ctx.fillStyle = 'rgba(255, 255, 255, 0.025)';
    ctx.fillRect(0, 0, w, RULER_HEIGHT);
    ctx.strokeStyle = 'rgba(244, 241, 235, 0.08)';
    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.moveTo(0, RULER_HEIGHT + 0.5);
    ctx.lineTo(w, RULER_HEIGHT + 0.5);
    ctx.stroke();

    // Subtle centerline
    ctx.strokeStyle = 'rgba(244, 241, 235, 0.06)';
    ctx.beginPath();
    ctx.moveTo(0, midY);
    ctx.lineTo(w, midY);
    ctx.stroke();

    if (state.duration <= 0) {
      return;
    }

    const visDur = getVisibleDuration();
    const pxPerSec = w / visDur;
    const startX = timeToX(state.start);
    const endX = timeToX(state.end);
    const isKeep = state.mode === 'keep';

    // 2. Adaptive time ruler
    drawRuler(w, visDur, pxPerSec);

    // 3. Selection region backdrop
    const selLeft = clamp(startX, 0, w);
    const selRight = clamp(endX, 0, w);
    const selW = Math.max(0, selRight - selLeft);

    if (isKeep) {
      if (selW > 0) {
        ctx.fillStyle = keepSelGrad;
        ctx.fillRect(selLeft, waveTop, selW, waveHeight);
      }
    } else {
      if (selLeft > 0) {
        ctx.fillStyle = 'rgba(247, 245, 240, 0.045)';
        ctx.fillRect(0, waveTop, selLeft, waveHeight);
      }
      if (selRight < w) {
        ctx.fillStyle = 'rgba(247, 245, 240, 0.045)';
        ctx.fillRect(selRight, waveTop, w - selRight, waveHeight);
      }
      if (selW > 0) {
        ctx.fillStyle = 'rgba(214, 40, 40, 0.17)';
        ctx.fillRect(selLeft, waveTop, selW, waveHeight);
        drawDiagonalHatch(selLeft, waveTop, selW, waveHeight);
      }
    }

    // 4. Waveform bars
    drawWaveformBars(w, waveTop, waveHeight, midY, startX, endX, isKeep);

    // 5. Excluded region veil (Keep mode)
    if (isKeep) {
      ctx.fillStyle = 'rgba(6, 6, 8, 0.62)';
      if (selLeft > 0) ctx.fillRect(0, waveTop, selLeft, waveHeight);
      if (selRight < w) ctx.fillRect(selRight, waveTop, w - selRight, waveHeight);
    }

    // 6. Fade-In / Fade-Out / Crossfade envelopes
    drawFadeEnvelopes(waveTop, waveHeight, startX, endX, pxPerSec, isKeep);

    // 7. Selection rails & drag pill
    if (selW > 0) {
      const accent = isKeep ? 'rgba(247, 245, 240, 0.85)' : '#d62828';
      ctx.fillStyle = accent;
      ctx.fillRect(selLeft, waveTop, selW, 2);
      ctx.fillRect(selLeft, h - 2, selW, 2);

      if (selW > 76) {
        const pillW = 36;
        const pillH = 5;
        const pillX = selLeft + (selW - pillW) / 2;
        const pillY = waveTop + 6;
        ctx.fillStyle = isKeep ? 'rgba(247, 245, 240, 0.36)' : 'rgba(214, 40, 40, 0.55)';
        roundRect(ctx, pillX, pillY, pillW, pillH, 2.5);
        ctx.fill();
      }
    }

    // 8. Left & Right trim handles
    drawHandle(startX, waveTop, waveHeight, 'start', isKeep);
    drawHandle(endX, waveTop, waveHeight, 'end', isKeep);

    // 9. Handle timestamp pills
    drawHandleBadges(w, waveTop, startX, endX, isKeep);
  }

  function drawOverlay() {
    if (!overlayCtx || !overlayCanvas) return;
    const w = state.canvasWidth;
    const h = state.canvasHeight;
    overlayCtx.clearRect(0, 0, w, h);

    if (state.duration <= 0) {
      return;
    }

    // 10. Hover hairline + timestamp chip
    if (state.hoverTime !== null && !state.drag) {
      const hx = timeToX(state.hoverTime);
      if (hx >= 0 && hx <= w) {
        overlayCtx.save();
        overlayCtx.strokeStyle = 'rgba(244, 241, 235, 0.32)';
        overlayCtx.setLineDash([3, 3]);
        overlayCtx.lineWidth = 1;
        overlayCtx.beginPath();
        overlayCtx.moveTo(hx + 0.5, RULER_HEIGHT);
        overlayCtx.lineTo(hx + 0.5, h);
        overlayCtx.stroke();
        overlayCtx.restore();

        const label = formatTime(state.hoverTime);
        overlayCtx.font = '600 10px "Cascadia Code", "SF Mono", Consolas, monospace';
        const tw = label.length * cachedMonoCharWidth + 12;
        const bx = clamp(hx - tw / 2, 4, w - tw - 4);
        overlayCtx.fillStyle = 'rgba(16, 16, 20, 0.94)';
        roundRect(overlayCtx, bx, h - 23, tw, 18, 9);
        overlayCtx.fill();
        overlayCtx.strokeStyle = 'rgba(244, 241, 235, 0.2)';
        overlayCtx.lineWidth = 1;
        overlayCtx.stroke();
        overlayCtx.fillStyle = '#eceae5';
        overlayCtx.textAlign = 'center';
        overlayCtx.textBaseline = 'middle';
        overlayCtx.fillText(label, bx + tw / 2, h - 14);
      }
    }

    // 11. Playhead (crimson bleeding ink droplet — translucent halo instead of shadowBlur)
    const px = timeToX(state.playhead);
    if (px >= -2 && px <= w + 2) {
      overlayCtx.save();
      overlayCtx.strokeStyle = 'rgba(214, 40, 40, 0.28)';
      overlayCtx.lineWidth = 6;
      overlayCtx.beginPath();
      overlayCtx.moveTo(px, 12);
      overlayCtx.lineTo(px, h);
      overlayCtx.stroke();

      overlayCtx.fillStyle = 'rgba(214, 40, 40, 0.28)';
      overlayCtx.beginPath();
      overlayCtx.arc(px, 11, 9, 0, Math.PI * 2);
      overlayCtx.fill();

      overlayCtx.strokeStyle = '#d62828';
      overlayCtx.lineWidth = 2;
      overlayCtx.beginPath();
      overlayCtx.moveTo(px, 12);
      overlayCtx.lineTo(px, h);
      overlayCtx.stroke();

      overlayCtx.fillStyle = '#d62828';
      overlayCtx.beginPath();
      overlayCtx.arc(px, 11, 5.5, 0, Math.PI * 2);
      overlayCtx.fill();
      overlayCtx.fillStyle = '#f7f5f0';
      overlayCtx.beginPath();
      overlayCtx.arc(px, 11, 2, 0, Math.PI * 2);
      overlayCtx.fill();
      overlayCtx.restore();
    }
  }

  function drawRuler(w, visDur, pxPerSec) {
    const majorStep = chooseTickStep(pxPerSec);
    const minorStep = majorStep / 4;
    const firstMinor = Math.floor(state.viewStart / minorStep) * minorStep;
    const viewEnd = state.viewStart + visDur;
    const minor = new Path2D();
    const major = new Path2D();

    ctx.font = '500 10px "Cascadia Code", "SF Mono", Consolas, monospace';
    ctx.textAlign = 'left';
    ctx.textBaseline = 'top';
    ctx.fillStyle = '#9e9b94';

    for (let t = firstMinor; t <= viewEnd + minorStep; t += minorStep) {
      if (t < 0 || t > state.duration + 0.001) continue;
      const x = Math.round(timeToX(t)) + 0.5;
      if (x < -1 || x > w + 1) continue;

      const isMajor = Math.abs(t / majorStep - Math.round(t / majorStep)) < 0.01;
      const target = isMajor ? major : minor;
      target.moveTo(x, isMajor ? 14 : 20);
      target.lineTo(x, RULER_HEIGHT);

      if (isMajor && x < w - 34) {
        ctx.fillText(formatTime(t, majorStep < 1), x + 4, 4);
      }
    }

    ctx.lineWidth = 1;
    ctx.strokeStyle = 'rgba(244, 241, 235, 0.12)';
    ctx.stroke(minor);
    ctx.strokeStyle = 'rgba(244, 241, 235, 0.32)';
    ctx.stroke(major);
  }

  function resizeOffscreenCanvas(offscreen, pixelW, pixelH) {
    if (offscreen.width !== pixelW || offscreen.height !== pixelH) {
      offscreen.width = pixelW;
      offscreen.height = pixelH;
    }
  }

  // Adjacent bars share a boundary. Rounding the right edge up independently
  // would draw a single transient in both bars at high zoom.
  function barPeak(peaks, i, bars, first = 0, count = peaks.length) {
    const from = first + Math.floor(i * count / bars);
    const to = first + Math.floor((i + 1) * count / bars);
    let max = 0;
    for (let j = from; j < to; j++) {
      if (peaks[j] > max) max = peaks[j];
    }
    return max;
  }

  function drawWaveformBars(w, waveTop, waveHeight, midY, startX, endX, isKeep) {
    const peaks = state.peaks;
    if (!peaks || peaks.length === 0) {
      if (state.waveformFailed) {
        ctx.save();
        ctx.strokeStyle = 'rgba(244, 241, 235, 0.28)';
        ctx.lineWidth = 1.5;
        ctx.setLineDash([4, 4]);
        ctx.beginPath();
        ctx.moveTo(0, midY);
        ctx.lineTo(w, midY);
        ctx.stroke();
        ctx.restore();
      }
      return;
    }

    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    const cacheKey = `${w}|${waveHeight}|${dpr}|${state.zoom}|${state.viewStart}|${isKeep ? 1 : 0}|${peaks.length}|${state.duration}|${peaksToken}`;

    if (waveCacheKey !== cacheKey || !waveActiveCanvas || !waveActiveCtx || !waveInactiveCanvas || !waveInactiveCtx) {
      if (!waveActiveCanvas) {
        waveActiveCanvas = document.createElement('canvas');
        waveActiveCtx = waveActiveCanvas.getContext('2d');
      }
      if (!waveInactiveCanvas) {
        waveInactiveCanvas = document.createElement('canvas');
        waveInactiveCtx = waveInactiveCanvas.getContext('2d');
      }

      const pixelW = Math.max(1, Math.round(w * dpr));
      const pixelH = Math.max(1, Math.round(waveHeight * dpr));
      resizeOffscreenCanvas(waveActiveCanvas, pixelW, pixelH);
      resizeOffscreenCanvas(waveInactiveCanvas, pixelW, pixelH);

      if (activeGradWaveHeight !== waveHeight || !activeGradKeep || !activeGradRemove) {
        rebuildWaveActiveGradients(waveHeight);
      }

      waveActiveCtx.setTransform(dpr, 0, 0, dpr, 0, 0);
      waveActiveCtx.clearRect(0, 0, w, waveHeight);
      waveInactiveCtx.setTransform(dpr, 0, 0, dpr, 0, 0);
      waveInactiveCtx.clearRect(0, 0, w, waveHeight);

      const barWidth = 2;
      const bars = Math.min(peaks.length, Math.ceil(w / BAR_STEP_PX));
      const maxBarHalf = (waveHeight / 2) - 10;
      const localMidY = waveHeight / 2;
      const count = Math.max(bars, Math.round(peaks.length / state.zoom));
      const first = clamp(Math.round(state.viewStart / state.duration * peaks.length), 0, peaks.length - count);
      const path = new Path2D();

      for (let i = 0; i < bars; i++) {
        const x = Math.round(i * w / bars);
        const amp = Math.max(0.04, barPeak(peaks, i, bars, first, count) / 255);
        const halfH = Math.max(2, amp * maxBarHalf);
        addRoundedRectToPath(path, x, localMidY - halfH, barWidth, halfH * 2, 1);
      }

      const activeGrad = isKeep ? activeGradKeep : activeGradRemove;
      const inactiveColor = isKeep
        ? 'rgba(244, 241, 235, 0.24)'
        : 'rgba(214, 40, 40, 0.50)';

      waveActiveCtx.fillStyle = activeGrad;
      waveActiveCtx.fill(path);

      waveInactiveCtx.fillStyle = inactiveColor;
      waveInactiveCtx.fill(path);

      waveCacheKey = cacheKey;
    }

    const baseCanvas = isKeep ? waveInactiveCanvas : waveActiveCanvas;
    const selCanvas = isKeep ? waveActiveCanvas : waveInactiveCanvas;
    const selLeft = clamp(startX, 0, w);
    const selRight = clamp(endX, 0, w);
    const selW = Math.max(0, selRight - selLeft);

    if (selLeft > 0 || selRight < w) {
      ctx.save();
      ctx.beginPath();
      if (selLeft > 0) ctx.rect(0, waveTop, selLeft, waveHeight);
      if (selRight < w) ctx.rect(selRight, waveTop, w - selRight, waveHeight);
      ctx.clip();
      ctx.drawImage(baseCanvas, 0, waveTop, w, waveHeight);
      ctx.restore();
    }

    if (selW > 0) {
      ctx.save();
      ctx.beginPath();
      ctx.rect(selLeft, waveTop, selW, waveHeight);
      ctx.clip();
      ctx.drawImage(selCanvas, 0, waveTop, w, waveHeight);
      ctx.restore();
    }
  }

  function drawDiagonalHatch(x, y, width, height) {
    ctx.save();
    ctx.beginPath();
    ctx.rect(x, y, width, height);
    ctx.clip();

    ctx.strokeStyle = 'rgba(214, 40, 40, 0.24)';
    ctx.lineWidth = 1.5;
    const spacing = 14;
    ctx.beginPath();
    for (let offset = -height; offset < width + height; offset += spacing) {
      ctx.moveTo(x + offset, y + height);
      ctx.lineTo(x + offset + height, y);
    }
    ctx.stroke();
    ctx.restore();
  }

  function drawFadeEnvelopes(waveTop, waveHeight, startX, endX, pxPerSec, isKeep) {
    const outDur = computeOutputDuration();
    const { fi, fo } = scaledFades(outDur);
    const fadeInFill = 'rgba(247, 245, 240, 0.14)';
    const fadeInStroke = '#f7f5f0';
    const fadeOutFill = 'rgba(214, 40, 40, 0.16)';
    const fadeOutStroke = '#d62828';

    if (isKeep) {
      if (fi > 0.01) {
        drawFadeCurveSegment(startX, startX + fi * pxPerSec, waveTop, waveHeight, 0, 1, true, fadeInFill, fadeInStroke);
      }
      if (fo > 0.01) {
        drawFadeCurveSegment(endX - fo * pxPerSec, endX, waveTop, waveHeight, 0, 1, false, fadeOutFill, fadeOutStroke);
      }
      return;
    }

    const partA = Math.max(0, state.start);
    const partB = Math.max(0, state.duration - state.end);
    const cf = effectiveCrossfade();

    if (fi > 0.01) {
      if (partA <= 0.0001) {
        drawFadeCurveSegment(endX, timeToX(Math.min(state.duration, state.end + fi)), waveTop, waveHeight, 0, 1, true, fadeInFill, fadeInStroke);
      } else if (fi <= partA) {
        const x0 = timeToX(0);
        drawFadeCurveSegment(x0, timeToX(fi), waveTop, waveHeight, 0, 1, true, fadeInFill, fadeInStroke);
      } else {
        const splitU = partA / fi;
        drawFadeCurveSegment(timeToX(0), startX, waveTop, waveHeight, 0, splitU, true, fadeInFill, fadeInStroke);
        const bStart = Math.min(state.duration, state.end + cf);
        const bEnd = Math.min(state.duration, bStart + (fi - partA));
        if (bEnd > bStart + 0.001) {
          drawFadeCurveSegment(timeToX(bStart), timeToX(bEnd), waveTop, waveHeight, splitU, 1, true, fadeInFill, fadeInStroke);
        }
      }
    }

    if (fo > 0.01) {
      if (partB <= 0.0001) {
        drawFadeCurveSegment(timeToX(Math.max(0, state.start - fo)), startX, waveTop, waveHeight, 0, 1, false, fadeOutFill, fadeOutStroke);
      } else if (fo <= partB) {
        drawFadeCurveSegment(timeToX(state.duration - fo), timeToX(state.duration), waveTop, waveHeight, 0, 1, false, fadeOutFill, fadeOutStroke);
      } else {
        const spillA = fo - partB;
        const splitU = spillA / fo;
        const aEnd = Math.max(0, state.start - cf);
        const aStart = Math.max(0, aEnd - spillA);
        if (aEnd > aStart + 0.001) {
          drawFadeCurveSegment(timeToX(aStart), timeToX(aEnd), waveTop, waveHeight, 0, splitU, false, fadeOutFill, fadeOutStroke);
        }
        drawFadeCurveSegment(endX, timeToX(state.duration), waveTop, waveHeight, splitU, 1, false, fadeOutFill, fadeOutStroke);
      }
    }

    if (cf > 0.01) {
      const cfPx = cf * pxPerSec;
      if (cfPx > 2) {
        ctx.fillStyle = 'rgba(214, 40, 40, 0.22)';
        ctx.fillRect(startX - cfPx, waveTop, cfPx, waveHeight);
        ctx.fillRect(endX, waveTop, cfPx, waveHeight);
      }
    }
  }

  function raisedCosine(u, isFadeIn) {
    const phase = isFadeIn ? u : (1 - u);
    return 0.5 * (1 - Math.cos(Math.PI * phase));
  }

  function drawFadeCurveSegment(x0, x1, waveTop, waveHeight, u0, u1, isFadeIn, fillStyle, strokeStyle) {
    if (x1 <= x0 + 0.5) return;
    const steps = 20;
    const bottom = waveTop + waveHeight;

    ctx.save();
    ctx.beginPath();
    ctx.moveTo(x0, waveTop);
    ctx.lineTo(x1, waveTop);
    for (let i = steps; i >= 0; i--) {
      const frac = i / steps;
      const u = u0 + (u1 - u0) * frac;
      ctx.lineTo(x0 + (x1 - x0) * frac, bottom - raisedCosine(u, isFadeIn) * waveHeight);
    }
    ctx.closePath();
    ctx.fillStyle = fillStyle;
    ctx.fill();

    ctx.beginPath();
    for (let i = 0; i <= steps; i++) {
      const frac = i / steps;
      const u = u0 + (u1 - u0) * frac;
      const x = x0 + (x1 - x0) * frac;
      const y = bottom - raisedCosine(u, isFadeIn) * waveHeight;
      if (i === 0) ctx.moveTo(x, y);
      else ctx.lineTo(x, y);
    }
    ctx.strokeStyle = strokeStyle;
    ctx.lineWidth = 2;
    ctx.stroke();
    ctx.restore();
  }

  function drawHandle(x, waveTop, waveHeight, side, isKeep) {
    if (x < -16 || x > state.canvasWidth + 16) return;
    const isHovered = state.hoverZone === side || state.drag?.type === side;
    const color = isKeep
      ? (side === 'start' ? '#f7f5f0' : '#d6d3cc')
      : '#d62828';

    ctx.save();
    const pillW = isHovered ? 14 : 11;
    const pillH = 38;
    const pillY = waveTop + (waveHeight - pillH) / 2;

    if (isHovered) {
      ctx.fillStyle = isKeep ? 'rgba(255, 255, 255, 0.16)' : 'rgba(214, 40, 40, 0.26)';
      roundRect(ctx, x - pillW / 2 - 4, pillY - 4, pillW + 8, pillH + 8, pillW / 2 + 4);
      ctx.fill();
    }

    ctx.fillStyle = color;
    ctx.fillRect(x - 1.5, waveTop, 3, waveHeight);

    roundRect(ctx, x - pillW / 2, pillY, pillW, pillH, pillW / 2);
    ctx.fill();

    ctx.strokeStyle = isKeep ? 'rgba(10, 10, 14, 0.45)' : 'rgba(255, 255, 255, 0.65)';
    ctx.lineWidth = 1;
    ctx.stroke();

    ctx.fillStyle = isKeep ? '#09090b' : '#ffffff';
    for (let dy = -7; dy <= 7; dy += 7) {
      ctx.beginPath();
      ctx.arc(x, waveTop + waveHeight / 2 + dy, 1.3, 0, Math.PI * 2);
      ctx.fill();
    }
    ctx.restore();
  }

  function drawHandleBadges(w, waveTop, startX, endX, isKeep) {
    const startText = formatTime(state.start);
    const endText = formatTime(state.end);
    ctx.font = '600 10px "Cascadia Code", "SF Mono", Consolas, monospace';
    const badgeH = 18;
    const padX = 7;
    const sw = startText.length * cachedMonoCharWidth + padX * 2;
    const ew = endText.length * cachedMonoCharWidth + padX * 2;

    let sx = clamp(startX + 6, 4, w - sw - 4);
    let ex = clamp(endX - ew - 6, 4, w - ew - 4);

    if (sx + sw + 4 > ex) {
      sx = clamp(startX - sw - 6, 4, w - sw - 4);
      ex = clamp(endX + 6, 4, w - ew - 4);
    }

    const by = waveTop + 6;
    if (startX >= -20 && startX <= w + 20) {
      drawBadge(sx, by, sw, badgeH, startText, isKeep ? 'rgba(247, 245, 240, 0.94)' : 'rgba(214, 40, 40, 0.92)', isKeep ? '#09090b' : '#ffffff');
    }
    if (endX >= -20 && endX <= w + 20) {
      drawBadge(ex, by, ew, badgeH, endText, isKeep ? 'rgba(214, 211, 204, 0.94)' : 'rgba(214, 40, 40, 0.92)', isKeep ? '#09090b' : '#ffffff');
    }
  }

  function drawBadge(x, y, w, h, text, fill, textColor) {
    ctx.fillStyle = fill;
    roundRect(ctx, x, y, w, h, h / 2);
    ctx.fill();
    ctx.fillStyle = textColor || '#ffffff';
    ctx.textAlign = 'center';
    ctx.textBaseline = 'middle';
    ctx.fillText(text, x + w / 2, y + h / 2 + 0.5);
  }

  function ensureMinimapPeaks(w, h, dpr) {
    const peaks = state.peaks;
    const key = `${w}|${h}|${dpr}|${peaksToken}|${peaks?.length ?? 0}`;
    if (key === minimapPeaksCacheKey) return minimapPeaksCanvas;
    minimapPeaksCacheKey = key;
    if (!peaks || peaks.length === 0) return (minimapPeaksCanvas = null);
    minimapPeaksCanvas ??= document.createElement('canvas');
    resizeOffscreenCanvas(minimapPeaksCanvas, Math.max(1, Math.round(w * dpr)), Math.max(1, Math.round(h * dpr)));
    const c = minimapPeaksCanvas.getContext('2d');
    c.setTransform(dpr, 0, 0, dpr, 0, 0);
    c.clearRect(0, 0, w, h);
    c.fillStyle = 'rgba(244, 241, 235, 0.34)';
    const bars = Math.min(w, 300, peaks.length);
    const bw = w / bars;
    for (let i = 0; i < bars; i++) {
      const max = barPeak(peaks, i, bars);
      const bh = Math.max(2, (max / 255) * (h - 6));
      c.fillRect(i * bw, (h - bh) / 2, Math.max(1, bw - 0.5), bh);
    }
    return minimapPeaksCanvas;
  }

  function drawMinimap() {
    if (!minimapWrap || !minimapCtx) return;
    const show = state.zoom > 1.01 && state.duration > 0;
    minimapWrap.classList.toggle('is-visible', show);
    if (!show) return;

    const w = state.minimapWidth;
    const h = state.minimapHeight;
    minimapCtx.clearRect(0, 0, w, h);

    minimapCtx.fillStyle = '#060608';
    minimapCtx.fillRect(0, 0, w, h);

    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    const bmp = ensureMinimapPeaks(w, h, dpr);
    if (bmp) {
      minimapCtx.drawImage(bmp, 0, 0, w, h);
    }

    const sx = (state.start / state.duration) * w;
    const ex = (state.end / state.duration) * w;
    minimapCtx.fillStyle = state.mode === 'keep'
      ? 'rgba(247, 245, 240, 0.24)'
      : 'rgba(214, 40, 40, 0.38)';
    minimapCtx.fillRect(sx, 0, Math.max(2, ex - sx), h);

    const vw = Math.max(12, w / state.zoom);
    const center = (state.viewStart + getVisibleDuration() / 2) / state.duration * w;
    const vx = clamp(center - vw / 2, 0, w - vw);
    minimapCtx.fillStyle = 'rgba(247, 245, 240, 0.1)';
    minimapCtx.fillRect(vx, 1, vw, h - 2);
    minimapCtx.strokeStyle = 'rgba(247, 245, 240, 0.85)';
    minimapCtx.lineWidth = 1.5;
    minimapCtx.strokeRect(vx + 0.75, 1, vw - 1.5, h - 2);

    const px = (state.playhead / state.duration) * w;
    minimapCtx.fillStyle = '#d62828';
    minimapCtx.fillRect(px - 1, 0, 2, h);
  }

  function addRoundedRectToPath(path, x, y, w, h, r) {
    if (typeof path.roundRect === 'function') {
      path.roundRect(x, y, w, h, r);
      return;
    }
    const radius = Math.min(r, w / 2, h / 2);
    path.moveTo(x + radius, y);
    path.arcTo(x + w, y, x + w, y + h, radius);
    path.arcTo(x + w, y + h, x, y + h, radius);
    path.arcTo(x, y + h, x, y, radius);
    path.arcTo(x, y, x + w, y, radius);
    path.closePath();
  }

  function roundRect(c, x, y, w, h, r) {
    c.beginPath();
    addRoundedRectToPath(c, x, y, w, h, r);
  }

  // ---------- Pointer Interactions ----------

  function hitTest(x, y) {
    if (state.duration <= 0) return null;
    if (y <= RULER_HEIGHT) return 'playhead';

    const startX = timeToX(state.start);
    const endX = timeToX(state.end);
    const dStart = Math.abs(x - startX);
    const dEnd = Math.abs(x - endX);

    if (dStart <= HANDLE_HIT_PX && dStart <= dEnd) return 'start';
    if (dEnd <= HANDLE_HIT_PX) return 'end';

    if (x > startX && x < endX) return 'region';
    return 'wave';
  }

  function updateCursor(zone) {
    if (!canvas) return;
    if (state.drag) {
      if (state.drag.type === 'start' || state.drag.type === 'end') {
        canvas.style.cursor = 'ew-resize';
      } else if (state.drag.type === 'region') {
        canvas.style.cursor = 'grabbing';
      } else {
        canvas.style.cursor = 'col-resize';
      }
      return;
    }

    switch (zone) {
      case 'start':
      case 'end':
        canvas.style.cursor = 'ew-resize';
        break;
      case 'region':
        canvas.style.cursor = 'grab';
        break;
      case 'playhead':
        canvas.style.cursor = 'col-resize';
        break;
      default:
        canvas.style.cursor = 'crosshair';
        break;
    }
  }

  function isHandleZone(zone) {
    return zone === 'start' || zone === 'end';
  }

  function onCanvasPointerDown(e) {
    if (e.button !== 0 || state.duration <= 0) return;
    const x = e.offsetX;
    const y = e.offsetY;
    const t = xToTime(x);

    try {
      canvas.setPointerCapture(e.pointerId);
    } catch {
      // Ignore pointer capture errors on synthetic or cancelled events.
    }

    if (e.shiftKey && y > RULER_HEIGHT) {
      state.drag = { type: 'create', anchorTime: t, startX: x, moved: false };
      updateCursor('start');
      return;
    }

    const zone = hitTest(x, y);
    if (isHandleZone(zone)) {
      state.drag = { type: zone, startX: x, moved: true };
      updateCursor(zone);
      requestRedraw();
    } else if (zone === 'region') {
      state.drag = {
        type: 'region',
        startX: x,
        clickTime: t,
        origStart: state.start,
        origEnd: state.end,
        moved: false
      };
      updateCursor(zone);
      requestRedraw();
    } else {
      state.drag = { type: 'playhead', startX: x, moved: true };
      previewPlayhead(t);
      updateCursor(zone);
    }
  }

  function onCanvasPointerMove(e) {
    if (!canvas || state.duration <= 0) return;
    const x = clamp(e.offsetX, 0, state.canvasWidth);
    const y = e.offsetY;
    const t = xToTime(x);

    state.hoverTime = t;

    if (!state.drag) {
      const prevZone = state.hoverZone;
      state.hoverZone = hitTest(x, y);
      updateCursor(state.hoverZone);
      const prevHandle = isHandleZone(prevZone) ? prevZone : null;
      const nextHandle = isHandleZone(state.hoverZone) ? state.hoverZone : null;
      if (prevHandle !== nextHandle) {
        requestRedraw();
      } else {
        requestOverlayRedraw();
      }
      return;
    }

    const dx = x - state.drag.startX;

    if (state.drag.type === 'start') {
      state.start = clamp(t, 0, Math.max(0, state.end - MIN_SELECTION_SEC));
      readoutsDirty = true;
    } else if (state.drag.type === 'end') {
      state.end = clamp(t, Math.min(state.duration, state.start + MIN_SELECTION_SEC), state.duration);
      readoutsDirty = true;
    } else if (state.drag.type === 'region') {
      if (!state.drag.moved && Math.abs(dx) >= 4) {
        state.drag.moved = true;
        updateCursor('region');
      }
      if (state.drag.moved) {
        const deltaSec = (dx / Math.max(1, state.canvasWidth)) * getVisibleDuration();
        const len = state.drag.origEnd - state.drag.origStart;
        const newStart = clamp(state.drag.origStart + deltaSec, 0, Math.max(0, state.duration - len));
        state.start = newStart;
        state.end = newStart + len;
        readoutsDirty = true;
      }
    } else if (state.drag.type === 'create') {
      state.drag.moved = true;
      const a = Math.min(state.drag.anchorTime, t);
      const b = Math.max(state.drag.anchorTime, t);
      if (b - a >= MIN_SELECTION_SEC) {
        state.start = a;
        state.end = b;
        readoutsDirty = true;
      }
    } else if (state.drag.type === 'playhead') {
      previewPlayhead(t);
      return;
    }

    requestRedraw();
  }

  function onCanvasPointerUp(e) {
    if (!state.drag) return;
    const drag = state.drag;
    state.drag = null;

    if (canvas && canvas.hasPointerCapture(e.pointerId)) {
      canvas.releasePointerCapture(e.pointerId);
    }

    updateCursor(state.hoverZone);
    if (drag.type === 'playhead') {
      seekTo(state.playhead);
    } else if (drag.type === 'region' && !drag.moved) {
      seekTo(drag.clickTime);
    } else if (drag.type === 'start' || drag.type === 'end' || drag.type === 'region' || drag.type === 'create') {
      readoutsDirty = false;
      updateReadouts();
      notifyRangeChanged();
      requestRedraw();
    } else {
      requestRedraw();
    }
  }

  function onCanvasPointerLeave() {
    if (!state.drag) {
      const hadHandleHover = isHandleZone(state.hoverZone);
      state.hoverTime = null;
      state.hoverZone = null;
      if (hadHandleHover) {
        requestRedraw();
      } else {
        requestOverlayRedraw();
      }
    }
  }

  function onCanvasWheel(e) {
    if (state.duration <= 0) return;

    const x = clamp(e.offsetX, 0, state.canvasWidth);

    if (e.shiftKey && state.zoom > 1 && !(e.ctrlKey || e.altKey)) {
      e.preventDefault();
      const panSec = (e.deltaY / 300) * getVisibleDuration();
      state.viewStart += panSec;
      clampViewStart();
      requestRedraw();
      return;
    }

    if (!(e.ctrlKey || e.altKey)) {
      return;
    }

    e.preventDefault();
    let deltaY = e.deltaY;
    if (e.deltaMode === 1) deltaY *= 16;
    else if (e.deltaMode === 2) deltaY *= 120;
    deltaY = clamp(deltaY, -300, 300);

    const anchorTime = xToTime(x);
    const factor = Math.exp(-deltaY * 0.0015);
    applyZoom(state.zoom * factor, anchorTime, x / Math.max(1, state.canvasWidth));
  }

  function onMinimapPointerDown(e) {
    if (state.zoom <= 1 || state.duration <= 0) return;
    try {
      minimapCanvas.setPointerCapture(e.pointerId);
    } catch {
      // Ignore pointer capture errors on synthetic or cancelled events.
    }
    panMinimapToClientX(e.clientX);
    state.drag = { type: 'minimap' };
  }

  function onMinimapPointerMove(e) {
    if (state.drag?.type !== 'minimap') return;
    panMinimapToClientX(e.clientX);
  }

  function onMinimapPointerUp(e) {
    if (state.drag?.type !== 'minimap') return;
    state.drag = null;
    if (minimapCanvas.hasPointerCapture(e.pointerId)) {
      minimapCanvas.releasePointerCapture(e.pointerId);
    }
  }

  function panMinimapToClientX(clientX) {
    const rect = minimapCanvas.getBoundingClientRect();
    const ratio = clamp((clientX - rect.left) / Math.max(1, rect.width), 0, 1);
    state.viewStart = ratio * state.duration - getVisibleDuration() / 2;
    clampViewStart();
    requestRedraw();
  }

  // ---------- Zoom Helpers ----------

  // Never zoom deeper than 1 bucket per bar or a 1 s window.
  function getMaxZoom() {
    const { duration, canvasWidth } = state;
    if (!Number.isFinite(duration) || duration <= 0 ||
        !Number.isFinite(canvasWidth) || canvasWidth <= 0) return 1;
    const byTime = duration / MIN_VISIBLE_SEC;
    const peakCount = state.peaks?.length ?? 0;
    const bars = Math.ceil(canvasWidth / BAR_STEP_PX);
    const byPeaks = peakCount > 0 ? peakCount / bars : byTime;
    return Math.max(1, Math.min(byTime, byPeaks));
  }

  function clampZoom() {
    const maxZoom = getMaxZoom();
    if (state.zoom > maxZoom) {
      applyZoom(maxZoom);
    }
  }

  function applyZoom(newZoom, anchorTime = null, anchorRatio = 0.5) {
    const clampedZoom = clamp(newZoom, 1, getMaxZoom());
    const targetTime = anchorTime !== null
      ? anchorTime
      : state.viewStart + getVisibleDuration() * anchorRatio;

    state.zoom = clampedZoom;
    state.viewStart = targetTime - getVisibleDuration() * anchorRatio;
    clampViewStart();
    updateZoomLabel();
    requestRedraw();
  }

  function zoomIn() {
    const center = (state.start + state.end) / 2;
    applyZoom(state.zoom * 1.5, state.isPlaying ? state.playhead : center, 0.5);
  }

  function zoomOut() {
    applyZoom(state.zoom / 1.5);
  }

  function zoomReset() {
    state.zoom = 1;
    state.viewStart = 0;
    updateZoomLabel();
    requestRedraw();
  }

  function zoomToSelection() {
    const selDur = Math.max(MIN_SELECTION_SEC, state.end - state.start);
    state.zoom = clamp(state.duration / (selDur * 1.25), 1, getMaxZoom());
    state.viewStart = (state.start + state.end) / 2 - getVisibleDuration() / 2;
    clampViewStart();
    updateZoomLabel();
    requestRedraw();
  }

  function updateZoomLabel() {
    if (elZoomLabel) {
      elZoomLabel.firstChild.nodeValue = `${state.zoom.toFixed(1)}x`;
    }
  }

  // ---------- Web Audio Gain Graph (Volume & Smooth Fades) ----------

  function cancelIdleSuspend() {
    clearTimeout(idleSuspendTimer);
    idleSuspendTimer = 0;
  }

  function scheduleIdleSuspend() {
    cancelIdleSuspend();
    idleSuspendTimer = setTimeout(() => {
      idleSuspendTimer = 0;
      const ac = activeAudioGraph?.audioContext;
      if (ac?.state === 'running' && (!audio || audio.paused)) {
        ac.suspend().catch(() => {});
      }
    }, IDLE_SUSPEND_MS);
  }

  function resumeAudioGraph() {
    cancelIdleSuspend();
    const ac = activeAudioGraph?.audioContext;
    if (ac?.state === 'suspended') {
      ac.resume().catch(() => {});
    }
  }

  // resume() without a gesture stalls in WebKit: wait at most START_TIMEOUT_MS and check state.
  async function startContext(ac) {
    if (ac.state !== 'running') {
      await Promise.race([
        ac.resume().catch(() => {}),
        new Promise((resolve) => setTimeout(resolve, START_TIMEOUT_MS))
      ]);
    }
    return ac.state === 'running';
  }

  function onUserGesture() {
    if (!audio || !activeAudioGraph) return;
    resumeAudioGraph();
    if (audio.paused) {
      scheduleIdleSuspend();
    }
  }

  async function ensureAudioGraphAsync() {
    const el = audio;
    if (!el) return null;

    let graph = boundAudioGraphs.get(el);
    if (!graph || graph.audioContext.state === 'closed') {
      const AudioCtx = window.AudioContext || window.webkitAudioContext;
      if (!AudioCtx) return null;

      let audioContext;
      try {
        audioContext = new AudioCtx();
      } catch {
        return null;
      }

      if (!(await startContext(audioContext))) {
        // Never bind a media element to a suspended AudioContext.
        audioContext.close().catch(() => {});
        return null;
      }

      if (audio !== el || boundAudioGraphs.has(el) || audioContext.state === 'closed') {
        audioContext.close().catch(() => {});
        return boundAudioGraphs.get(el) ?? null;
      }

      let sourceNode;
      try {
        sourceNode = audioContext.createMediaElementSource(el);
      } catch {
        audioContext.close().catch(() => {});
        return null;
      }

      const fadeGain = audioContext.createGain();
      const volumeGain = audioContext.createGain();
      sourceNode.connect(fadeGain);
      fadeGain.connect(volumeGain);
      volumeGain.connect(audioContext.destination);

      el.volume = 1;
      el.muted = false;

      graph = { audioContext, sourceNode, fadeGain, volumeGain };
      boundAudioGraphs.set(el, graph);
    }

    activeAudioGraph = graph;
    applyVolumeGain(true);
    return graph;
  }

  function applyVolumeGain(immediate = false) {
    const target = state.muted ? 0 : clamp(state.baseVolume, 0, 1);
    const graph = activeAudioGraph;
    if (graph && graph.audioContext.state !== 'closed') {
      const now = graph.audioContext.currentTime;
      if (immediate) {
        graph.volumeGain.gain.setValueAtTime(target, now);
      } else {
        graph.volumeGain.gain.setTargetAtTime(target, now, VOLUME_RAMP_SECONDS);
      }
      return;
    }

    if (audio) {
      audio.volume = target;
    }
  }

  function effectiveCrossfade() {
    if (state.mode !== 'remove' || state.crossfade <= 0) return 0;
    const partA = Math.max(0, state.start);
    const partB = Math.max(0, state.duration - state.end);
    return (partA > 0 && partB > 0) ? Math.min(state.crossfade, partA, partB) : 0;
  }

  function scaledFades(outDur) {
    if (outDur <= 0) return { fi: 0, fo: 0 };
    let fi = Math.max(0, state.fadeIn);
    let fo = Math.max(0, state.fadeOut);
    if (fi + fo > outDur) {
      const scale = outDur / (fi + fo);
      fi *= scale;
      fo *= scale;
    }
    return { fi, fo };
  }

  function outputTimeOf(t) {
    if (state.mode === 'keep') {
      return t - state.start;
    }
    const cf = effectiveCrossfade();
    return t < state.start ? t : t - (state.end - state.start) - cf;
  }

  function computeFadeGainAtOutputTime(outT, outDur, fi, fo) {
    let gain = 1.0;
    if (fi > 0.001 && outT >= 0 && outT < fi) {
      gain *= raisedCosine(outT / fi, true);
    }
    const rem = outDur - outT;
    if (fo > 0.001 && rem >= 0 && rem < fo) {
      gain *= raisedCosine(1 - rem / fo, false);
    }
    return clamp(gain, 0, 1);
  }

  function buildRaisedCosineCurve(u0, u1, isFadeIn) {
    const curve = new Float32Array(FADE_CURVE_POINTS);
    for (let i = 0; i < FADE_CURVE_POINTS; i++) {
      const u = u0 + ((u1 - u0) * i) / (FADE_CURVE_POINTS - 1);
      curve[i] = raisedCosine(u, isFadeIn);
    }
    return curve;
  }

  function cancelFadeAutomation(param, now) {
    if (typeof param.cancelAndHoldAtTime === 'function') {
      try {
        param.cancelAndHoldAtTime(now);
        return;
      } catch {
        // Fall through to full cancel if browser rejects cancelAndHoldAtTime.
      }
    }
    param.cancelScheduledValues(0);
  }

  function scheduleFadeEnvelope(sourceTime) {
    const graph = activeAudioGraph;
    if (!graph || graph.audioContext.state === 'closed') {
      return;
    }

    const ac = graph.audioContext;
    const param = graph.fadeGain.gain;
    const now = ac.currentTime;
    cancelFadeAutomation(param, now);

    const outDur = computeOutputDuration();
    if (outDur <= 0) {
      param.setValueAtTime(1.0, now);
      return;
    }

    const { fi, fo } = scaledFades(outDur);
    const rawOutNow = outputTimeOf(sourceTime);
    const currentGain = rawOutNow < 0
      ? 1.0
      : computeFadeGainAtOutputTime(clamp(rawOutNow, 0, outDur), outDur, fi, fo);

    if (!state.isPlaying) {
      param.setValueAtTime(currentGain, now);
      return;
    }

    let segmentEnd;
    if (state.mode === 'keep') {
      segmentEnd = state.end;
    } else if (sourceTime < state.start) {
      segmentEnd = state.start;
    } else {
      segmentEnd = state.splicePreviewEnd !== null
        ? Math.min(state.duration, state.splicePreviewEnd)
        : state.duration;
    }

    const segLen = Math.max(0, segmentEnd - sourceTime);
    if (segLen <= 0.001) {
      param.setValueAtTime(currentGain, now);
      return;
    }

    let fadeInSpec = null;
    if (fi > 0.001 && rawOutNow < fi) {
      const startOffset = Math.max(0, -rawOutNow);
      const endOffset = Math.min(segLen, fi - rawOutNow);
      const dur = endOffset - startOffset;
      if (dur > 0.001) {
        fadeInSpec = {
          u0: clamp((rawOutNow + startOffset) / fi, 0, 1),
          u1: clamp((rawOutNow + endOffset) / fi, 0, 1),
          startOffset,
          dur
        };
      }
    }

    let fadeOutSpec = null;
    if (fo > 0.001) {
      const fadeOutStartOut = outDur - fo;
      let startOffset = Math.max(0, fadeOutStartOut - rawOutNow);
      if (fadeInSpec) {
        const fadeInEndOffset = fadeInSpec.startOffset + fadeInSpec.dur;
        if (startOffset <= fadeInEndOffset) {
          startOffset = fadeInEndOffset + 0.0005;
        }
      }
      const endOffset = Math.min(segLen, outDur - rawOutNow);
      const dur = endOffset - startOffset;
      if (dur > 0.001) {
        fadeOutSpec = {
          u0: clamp((rawOutNow + startOffset - fadeOutStartOut) / fo, 0, 1),
          u1: clamp((rawOutNow + endOffset - fadeOutStartOut) / fo, 0, 1),
          startOffset,
          dur
        };
      }
    }

    // Per W3C Web Audio, setValueCurveAtTime throws NotSupportedError if another
    // event (such as setValueAtTime) occupies [startTime, startTime + duration).
    // Only anchor now with setValueAtTime when no curve begins immediately at now.
    const curveStartsAtNow =
      Boolean(fadeInSpec && fadeInSpec.startOffset === 0)
      || Boolean(fadeOutSpec && fadeOutSpec.startOffset === 0);
    if (!curveStartsAtNow) {
      param.setValueAtTime(currentGain, now);
    }

    if (fadeInSpec) {
      param.setValueCurveAtTime(
        buildRaisedCosineCurve(fadeInSpec.u0, fadeInSpec.u1, true),
        now + fadeInSpec.startOffset,
        fadeInSpec.dur
      );
    }

    if (fadeOutSpec) {
      param.setValueCurveAtTime(
        buildRaisedCosineCurve(fadeOutSpec.u0, fadeOutSpec.u1, false),
        now + fadeOutSpec.startOffset,
        fadeOutSpec.dur
      );
    }
  }

  // ---------- Playback Engine ----------

  function previewPlayhead(sec) {
    state.playhead = clamp(sec, 0, state.duration);
    state.splicePreviewEnd = null;
    updateTimecodeOnly();
    requestOverlayRedraw();
  }

  function seekTo(sec) {
    state.playhead = clamp(sec, 0, state.duration);
    state.splicePreviewEnd = null;
    if (audio) {
      try {
        audio.currentTime = state.playhead;
      } catch {
        // Metadata may still be loading.
      }
    }
    if (state.isPlaying) {
      scheduleFadeEnvelope(state.playhead);
    }
    updateTimecodeOnly();
    requestOverlayRedraw();
  }

  async function startPlayback() {
    if (!audio || state.duration <= 0) return;

    if (window.soundChangerVolume) {
      state.baseVolume = window.soundChangerVolume.get();
      updateVolumeUi();
    }

    if (state.mode === 'keep') {
      if (state.playhead < state.start || state.playhead >= state.end - 0.03) {
        state.playhead = state.start;
        audio.currentTime = state.start;
      }
    } else {
      const resumeB = state.end + effectiveCrossfade();
      if (state.playhead >= state.start && state.playhead < resumeB) {
        state.playhead = resumeB < state.duration - 0.05 ? resumeB : 0;
        audio.currentTime = state.playhead;
      } else if (state.playhead >= state.duration - 0.05) {
        state.playhead = state.start > 0 ? 0 : state.end;
        audio.currentTime = state.playhead;
      }
    }

    await ensureAudioGraphAsync();
    if (!audio) return;
    resumeAudioGraph();

    applyVolumeGain(true);
    scheduleFadeEnvelope(state.playhead);
    audio.play().then(() => {
      state.isPlaying = true;
      resumeAudioGraph();
      scheduleFadeEnvelope(audio.currentTime);
      updatePlayButton();
      startTransport();
    }).catch((err) => {
      state.isPlaying = false;
      updatePlayButton();
      stopTransport();
      scheduleIdleSuspend();
      if (err?.name === 'NotAllowedError' && elPlayBtn) {
        elPlayBtn.title = 'Click Play again to allow audio';
      }
    });
  }

  function pausePlayback() {
    if (audio) audio.pause();
    state.isPlaying = false;
    state.splicePreviewEnd = null;
    scheduleFadeEnvelope(state.playhead);
    scheduleIdleSuspend();
    updatePlayButton();
    stopTransport();
    requestRedraw();
  }

  function playPause() {
    if (state.isPlaying) {
      pausePlayback();
    } else {
      state.splicePreviewEnd = null;
      startPlayback();
    }
  }

  function previewSelection() {
    if (!audio || state.duration <= 0) return;

    if (state.mode === 'keep') {
      state.splicePreviewEnd = null;
      state.playhead = state.start;
      audio.currentTime = state.start;
      startPlayback();
    } else {
      const cf = effectiveCrossfade();
      const preRoll = Math.max(0, state.start - 2.0);
      const postEnd = Math.min(state.duration, state.end + cf + 2.5);
      state.splicePreviewEnd = postEnd;
      state.playhead = state.start > 0 ? preRoll : state.end;
      audio.currentTime = state.playhead;
      startPlayback();
    }
  }

  function startTransport() {
    if (transportTimer === null) {
      transportTimer = setInterval(transportTick, 15);
    }
    startRafLoop();
  }

  function stopTransport() {
    if (transportTimer !== null) {
      clearInterval(transportTimer);
      transportTimer = null;
    }
    stopRafLoop();
  }

  function transportTick() {
    if (!state.isPlaying || !audio) {
      stopTransport();
      return;
    }

    if (state.drag?.type === 'playhead') {
      return; // seek happens on pointerup
    }

    let t = audio.currentTime;
    let jumped = false;

    if (state.mode === 'keep') {
      if (t >= state.end) {
        if (state.loop) {
          t = state.start;
          audio.currentTime = t;
          jumped = true;
        } else {
          state.playhead = state.start;
          audio.currentTime = state.start;
          pausePlayback();
          updateTimecodeOnly();
          return;
        }
      }
    } else {
      const resumeB = state.end + effectiveCrossfade();
      if (t >= state.start && t < resumeB - 0.02) {
        if (resumeB < state.duration - 0.04) {
          t = resumeB;
          audio.currentTime = t;
          jumped = true;
        } else if (state.loop) {
          t = state.splicePreviewEnd !== null ? Math.max(0, state.start - 2.0) : 0;
          audio.currentTime = t;
          jumped = true;
        } else {
          state.playhead = 0;
          audio.currentTime = 0;
          pausePlayback();
          updateTimecodeOnly();
          return;
        }
      }

      if (state.splicePreviewEnd !== null && t >= state.splicePreviewEnd) {
        if (state.loop) {
          t = state.start > 0 ? Math.max(0, state.start - 2.0) : state.end;
          audio.currentTime = t;
          jumped = true;
        } else {
          pausePlayback();
          return;
        }
      }
    }

    state.playhead = t;
    if (jumped) {
      scheduleFadeEnvelope(t);
    }
  }

  function startRafLoop() {
    if (rafId !== null) return;
    const tick = () => {
      if (!state.isPlaying || !audio) {
        rafId = null;
        return;
      }

      const t = state.playhead;
      const prevViewStart = state.viewStart;
      if (state.zoom > 1) {
        const visEnd = state.viewStart + getVisibleDuration();
        if (t > visEnd - getVisibleDuration() * 0.05 || t < state.viewStart) {
          state.viewStart = t - getVisibleDuration() * 0.15;
          clampViewStart();
        }
      }

      updateTimecodeOnly();
      if (state.viewStart !== prevViewStart || redrawRafId !== null) {
        draw();
      } else {
        cancelPendingOverlayRedraw();
        drawOverlayLayer();
      }
      rafId = requestAnimationFrame(tick);
    };

    rafId = requestAnimationFrame(tick);
  }

  function stopRafLoop() {
    if (rafId !== null) {
      cancelAnimationFrame(rafId);
      rafId = null;
    }
  }

  // ---------- Quick Actions ----------

  function toggleLoop() {
    state.loop = !state.loop;
    if (elLoopBtn) {
      elLoopBtn.classList.toggle('is-active', state.loop);
      elLoopBtn.setAttribute('aria-pressed', String(state.loop));
    }
    return state.loop;
  }

  function setStartAtPlayhead() {
    if (state.duration <= 0) return;
    state.start = clamp(state.playhead, 0, Math.max(0, state.end - MIN_SELECTION_SEC));
    updateReadouts();
    requestRedraw();
    notifyRangeChanged();
  }

  function setEndAtPlayhead() {
    if (state.duration <= 0) return;
    state.end = clamp(state.playhead, Math.min(state.duration, state.start + MIN_SELECTION_SEC), state.duration);
    updateReadouts();
    requestRedraw();
    notifyRangeChanged();
  }

  function nudgeHandle(which, deltaSec) {
    if (state.duration <= 0) return;
    if (which === 'start') {
      state.start = clamp(state.start + deltaSec, 0, Math.max(0, state.end - MIN_SELECTION_SEC));
    } else {
      state.end = clamp(state.end + deltaSec, Math.min(state.duration, state.start + MIN_SELECTION_SEC), state.duration);
    }
    updateReadouts();
    requestRedraw();
    notifyRangeChanged();
  }

  function setVolume(vol) {
    state.baseVolume = clamp(Number(vol) || 0, 0, 1);
    state.muted = state.baseVolume === 0;
    window.soundChangerVolume?.set(state.baseVolume);
    applyVolumeGain();
    updateVolumeUi();
  }

  function toggleMute() {
    state.muted = !state.muted;
    if (!state.muted && state.baseVolume <= 0.001) {
      state.baseVolume = 0.6;
      window.soundChangerVolume?.set(state.baseVolume);
    }
    applyVolumeGain();
    updateVolumeUi();
  }

  // ---------- DOM Sync ----------

  function updatePlayButton() {
    if (!elPlayBtn) return;
    elPlayBtn.classList.toggle('is-playing', state.isPlaying);
    if (elPlayIcon) {
      elPlayIcon.firstChild.nodeValue = state.isPlaying ? '❚❚' : '▶';
    }
    elPlayBtn.title = state.isPlaying ? 'Pause (Space)' : 'Play (Space)';
    elPlayBtn.setAttribute('aria-label', state.isPlaying ? 'Pause' : 'Play');
  }

  function updateVolumeUi() {
    if (elMuteBtn) {
      const muted = state.muted || state.baseVolume === 0;
      elMuteBtn.classList.toggle('is-muted', muted);
      elMuteBtn.setAttribute('aria-label', muted ? 'Unmute' : 'Mute');
      elMuteBtn.firstChild.nodeValue = muted ? 'Muted' : `${Math.round(state.baseVolume * 100)}%`;
    }
    if (elVolSlider && !state.muted && document.activeElement !== elVolSlider) {
      elVolSlider.value = String(state.baseVolume);
    }
  }

  function updateTimecodeOnly() {
    if (elCurrentTime) {
      const currentText = formatTime(state.playhead);
      if (currentText !== lastCurrentTimeText) {
        elCurrentTime.firstChild.nodeValue = currentText;
        lastCurrentTimeText = currentText;
      }
    }
    if (elTotalTime) {
      const totalText = formatTime(state.duration);
      if (totalText !== lastTotalTimeText) {
        elTotalTime.firstChild.nodeValue = totalText;
        lastTotalTimeText = totalText;
      }
    }
  }

  function computeOutputDuration() {
    const sel = Math.max(0, state.end - state.start);
    if (state.mode === 'keep') return sel;
    const partA = Math.max(0, state.start);
    const partB = Math.max(0, state.duration - state.end);
    const cf = effectiveCrossfade();
    return Math.max(0, partA + partB - cf);
  }

  function updateCrossfadeHint() {
    if (elCrossfadeHint) {
      elCrossfadeHint.hidden = !(state.mode === 'remove' && state.crossfade > 0);
    }
  }

  function syncTimeInput(input, sec) {
    if (!input) return;
    input.value = input.dataset.formatted = formatTime(sec);
  }

  function updateReadouts() {
    updateTimecodeOnly();
    updateCrossfadeHint();

    if (elStartInput && document.activeElement !== elStartInput) {
      syncTimeInput(elStartInput, state.start);
    }
    if (elEndInput && document.activeElement !== elEndInput) {
      syncTimeInput(elEndInput, state.end);
    }
    if (elSelectionDur) {
      elSelectionDur.firstChild.nodeValue = formatTime(Math.max(0, state.end - state.start));
    }
    if (elOutputDur) {
      elOutputDur.firstChild.nodeValue = formatTime(computeOutputDuration());
    }
  }

  function notifyRangeChanged() {
    if (state.isPlaying && audio) {
      scheduleFadeEnvelope(audio.currentTime);
    }
    dotNetRef?.invokeMethodAsync(
      'OnRangeUpdated',
      Math.round(state.start * 1000) / 1000,
      Math.round(state.end * 1000) / 1000
    ).catch(() => {});
  }

  // ---------- Keyboard Shortcuts ----------

  function onKeyDown(e) {
    const t = e.target instanceof Element ? e.target : null;
    const isTextEntry = t && (t.isContentEditable || t.closest(
      'input:not([type=button]):not([type=checkbox]):not([type=radio]):not([type=range]), textarea, select, [contenteditable]:not([contenteditable="false"])'));
    const isSlider = t?.closest('input[type=range], [role="slider"]');
    const isActivator = t?.closest('button, a, [role="button"], input[type=button], input[type=checkbox], input[type=radio]');
    if (isTextEntry) return;
    if (isSlider && (e.code === 'ArrowLeft' || e.code === 'ArrowRight')) return;
    if (isActivator && (e.code === 'Space' || e.code === 'Enter')) return;
    if (e.ctrlKey || e.metaKey) return;
    if (e.repeat && (e.code === 'Space' || e.code === 'KeyL')) { e.preventDefault(); return; }

    switch (e.code) {
      case 'Space':
        e.preventDefault();
        playPause();
        break;
      case 'BracketLeft':
      case 'KeyI':
        e.preventDefault();
        setStartAtPlayhead();
        break;
      case 'BracketRight':
      case 'KeyO':
        e.preventDefault();
        setEndAtPlayhead();
        break;
      case 'KeyL':
        e.preventDefault();
        toggleLoop();
        break;
      case 'ArrowLeft':
        e.preventDefault();
        seekTo(state.playhead - (e.shiftKey ? 2.0 : e.altKey ? 0.1 : 0.5));
        break;
      case 'ArrowRight':
        e.preventDefault();
        seekTo(state.playhead + (e.shiftKey ? 2.0 : e.altKey ? 0.1 : 0.5));
        break;
      case 'Equal':
      case 'NumpadAdd':
        e.preventDefault();
        zoomIn();
        break;
      case 'Minus':
      case 'NumpadSubtract':
        e.preventDefault();
        zoomOut();
        break;
      case 'Digit0':
        e.preventDefault();
        zoomReset();
        break;
    }
  }

  function bindTimeInput(input, which) {
    if (!input) return;
    const { signal } = abortController;

    const getBoundValue = () => (which === 'start' ? state.start : state.end);

    const commit = () => {
      if (input.value.trim() === input.dataset.formatted) {
        input.value = input.dataset.formatted;
        updateReadouts();
        return;
      }
      const parsed = parseTimeInput(input.value);
      if (!Number.isFinite(parsed)) {
        syncTimeInput(input, getBoundValue());
        updateReadouts();
        return;
      }
      if (which === 'start') {
        state.start = clamp(parsed, 0, Math.max(0, state.end - MIN_SELECTION_SEC));
      } else {
        state.end = clamp(parsed, Math.min(state.duration, state.start + MIN_SELECTION_SEC), state.duration);
      }
      syncTimeInput(input, getBoundValue());
      updateReadouts();
      requestRedraw();
      notifyRangeChanged();
    };

    input.addEventListener('change', commit, { signal });
    input.addEventListener('keydown', (e) => {
      if (e.key === 'Enter') {
        e.preventDefault();
        commit();
        input.blur();
      }
    }, { signal });
  }

  // ---------- Lifecycle ----------

  const ACTIONS = {
    'zoom-out': zoomOut,
    'zoom-in': zoomIn,
    'zoom-fit': zoomToSelection,
    'zoom-reset': zoomReset,
    play: playPause,
    preview: previewSelection,
    loop: toggleLoop,
    'mark-start': setStartAtPlayhead,
    'mark-end': setEndAtPlayhead,
    mute: toggleMute
  };

  const PRESETS = {
    first30: () => [0, Math.min(30, state.duration)],
    middle50: () => [state.duration * 0.25, state.duration * 0.75],
    last30: () => [Math.max(0, state.duration - 30), state.duration],
    full: () => [0, state.duration]
  };

  function init(reference, config) {
    dispose();
    dotNetRef = reference;

    root = document.getElementById('cutterRoot');
    audio = document.getElementById('cutterAudio');
    canvas = document.getElementById('cutterWaveform');
    overlayCanvas = document.getElementById('cutterOverlay');
    minimapCanvas = document.getElementById('cutterMinimap');
    minimapWrap = document.getElementById('cutterMinimapWrap');
    loadingOverlay = document.getElementById('cutterWaveLoading');
    unavailableOverlay = document.getElementById('cutterWaveUnavailable');

    elPlayBtn = document.getElementById('cutterPlayBtn');
    elPlayIcon = document.getElementById('cutterPlayIcon');
    elCurrentTime = document.getElementById('cutterCurrentTime');
    elTotalTime = document.getElementById('cutterTotalTime');
    elStartInput = document.getElementById('cutterStartInput');
    elEndInput = document.getElementById('cutterEndInput');
    elSelectionDur = document.getElementById('cutterSelectionDur');
    elOutputDur = document.getElementById('cutterOutputDur');
    elZoomLabel = document.getElementById('cutterZoomLabel');
    elLoopBtn = document.getElementById('cutterLoopBtn');
    elMuteBtn = document.getElementById('cutterMuteBtn');
    elVolSlider = document.getElementById('cutterVolSlider');
    elCrossfadeHint = document.getElementById('cutterCrossfadeHint');

    if (!audio || !canvas) return;

    ctx = canvas.getContext('2d');
    overlayCtx = overlayCanvas ? overlayCanvas.getContext('2d') : null;
    minimapCtx = minimapCanvas ? minimapCanvas.getContext('2d') : null;
    abortController = new AbortController();
    const { signal } = abortController;

    canvas.addEventListener('pointerdown', onCanvasPointerDown, { signal });
    canvas.addEventListener('pointermove', onCanvasPointerMove, { signal });
    canvas.addEventListener('pointerup', onCanvasPointerUp, { signal });
    canvas.addEventListener('pointercancel', onCanvasPointerUp, { signal });
    canvas.addEventListener('pointerleave', onCanvasPointerLeave, { signal });
    canvas.addEventListener('wheel', onCanvasWheel, { passive: false, signal });

    if (minimapCanvas) {
      minimapCanvas.addEventListener('pointerdown', onMinimapPointerDown, { signal });
      minimapCanvas.addEventListener('pointermove', onMinimapPointerMove, { signal });
      minimapCanvas.addEventListener('pointerup', onMinimapPointerUp, { signal });
      minimapCanvas.addEventListener('pointercancel', onMinimapPointerUp, { signal });
    }

    audio.addEventListener('loadedmetadata', () => {
      if (Number.isFinite(audio.duration) && audio.duration > 0) {
        const prevStart = state.start;
        const prevEnd = state.end;
        state.duration = audio.duration;
        if (state.end <= 0 || state.end > state.duration) {
          state.end = state.duration;
        }
        state.start = clamp(state.start, 0, Math.max(0, state.end - MIN_SELECTION_SEC));
        clampZoom();
        updateReadouts();
        requestRedraw();
        if (state.start !== prevStart || state.end !== prevEnd) {
          notifyRangeChanged();
        }
      }
    }, { signal });

    audio.addEventListener('play', () => {
      resumeAudioGraph();
    }, { signal });

    audio.addEventListener('pause', () => {
      if (state.isPlaying) {
        pausePlayback();
      } else {
        scheduleIdleSuspend();
      }
    }, { signal });

    audio.addEventListener('ended', () => {
      if (state.loop) {
        state.playhead = state.mode === 'keep'
          ? state.start
          : (state.start > 0 ? 0 : state.end);
        audio.currentTime = state.playhead;
        resumeAudioGraph();
        scheduleFadeEnvelope(state.playhead);
        audio.play().then(() => {
          scheduleFadeEnvelope(audio.currentTime);
        }).catch(() => {});
      } else {
        pausePlayback();
      }
    }, { signal });

    for (const type of ['click', 'keydown']) {
      document.addEventListener(type, onUserGesture, { capture: true, passive: true, signal });
    }

    bindTimeInput(elStartInput, 'start');
    bindTimeInput(elEndInput, 'end');
    window.addEventListener('keydown', onKeyDown, { signal });

    root?.addEventListener('click', (e) => {
      const btn = e.target instanceof Element ? e.target.closest('[data-cutter-action]') : null;
      if (!btn || !root.contains(btn) || btn.disabled) return;
      const { cutterAction: action, which, delta, preset } = btn.dataset;
      if (action === 'nudge') {
        nudgeHandle(which, Number(delta));
      } else if (action === 'preset' && PRESETS[preset] && state.duration > 0) {
        setRange(...PRESETS[preset]());
        notifyRangeChanged();
      } else {
        ACTIONS[action]?.();
      }
    }, { signal });

    root?.addEventListener('input', (e) => {
      const key = e.target?.dataset?.cutterOption;
      if (key === 'fadeIn' || key === 'fadeOut' || key === 'crossfade') {
        state[key] = Math.max(0, Number(e.target.value) || 0);
        updateReadouts();
        if (state.isPlaying && audio) {
          scheduleFadeEnvelope(audio.currentTime);
        }
        requestRedraw();
      } else if (e.target === elVolSlider) {
        setVolume(elVolSlider.value);
      }
    }, { signal });

    resizeObserver = new ResizeObserver(() => resizeCanvases());
    resizeObserver.observe(canvas);
    if (minimapCanvas) resizeObserver.observe(minimapCanvas);

    const watchDpr = () => {
      if (signal.aborted) return;
      matchMedia(`(resolution: ${window.devicePixelRatio || 1}dppx)`)
        .addEventListener('change', () => { resizeCanvases(); watchDpr(); }, { once: true, signal });
    };
    watchDpr();

    loadTrack(config);
    root?.setAttribute('data-ready', '');
  }

  function loadTrack(config) {
    if (!config) return;
    pausePlayback();
    peaksToken++;
    peaksAbortController?.abort();
    peaksAbortController = null;
    state.isLoadingPeaks = false;

    const seconds = Number(config.duration);
    const duration = Number.isFinite(seconds) && seconds > 0 ? seconds : 0;
    const defaultStart = Number.isFinite(config.start)
      ? clamp(config.start, 0, Math.max(0, duration - MIN_SELECTION_SEC))
      : 0;
    const defaultEnd = Number.isFinite(config.end) && config.end > defaultStart
      ? clamp(config.end, defaultStart + MIN_SELECTION_SEC, duration)
      : duration;

    state.audioUrl = config.audioUrl || '';
    state.peaksUrl = config.peaksUrl || '';
    state.duration = duration;
    state.start = defaultStart;
    state.end = defaultEnd;
    state.mode = config.mode === 'remove' ? 'remove' : 'keep';
    state.fadeIn = Math.max(0, Number(config.fadeIn) || 0);
    state.fadeOut = Math.max(0, Number(config.fadeOut) || 0);
    state.crossfade = Math.max(0, Number(config.crossfade) || 0);
    state.zoom = 1;
    state.viewStart = 0;
    state.playhead = defaultStart;
    state.hoverTime = null;
    state.drag = null;
    state.peaks = null;
    state.waveformFailed = false;
    invalidateWaveCache();
    setUnavailableOverlay(false);

    if (audio) {
      audio.src = state.audioUrl;
      audio.load();
      applyVolumeGain(true);
    }

    updateVolumeUi();
    updatePlayButton();
    updateZoomLabel();
    updateReadouts();
    resizeCanvases();

    if (state.peaksUrl) {
      loadPeaks(state.peaksUrl, state.audioUrl);
    } else {
      setLoadingOverlay(false);
    }
  }

  function updateOptions(options) {
    if (!options) return;
    if (options.mode === 'keep' || options.mode === 'remove') {
      state.mode = options.mode;
    }
    if (Number.isFinite(options.fadeIn)) state.fadeIn = Math.max(0, options.fadeIn);
    if (Number.isFinite(options.fadeOut)) state.fadeOut = Math.max(0, options.fadeOut);
    if (Number.isFinite(options.crossfade)) state.crossfade = Math.max(0, options.crossfade);

    updateReadouts();
    if (state.isPlaying && audio) {
      scheduleFadeEnvelope(audio.currentTime);
    }
    requestRedraw();
  }

  function setRange(startSec, endSec) {
    if (state.duration <= 0) return;
    const s = clamp(Number(startSec) || 0, 0, Math.max(0, state.duration - MIN_SELECTION_SEC));
    const e = clamp(Number(endSec) || state.duration, s + MIN_SELECTION_SEC, state.duration);
    state.start = s;
    state.end = e;
    updateReadouts();
    requestRedraw();
  }

  function dispose() {
    peaksToken++;
    peaksAbortController?.abort();
    peaksAbortController = null;
    cancelIdleSuspend();
    stopTransport();
    cancelPendingRedraw();
    if (audio) {
      audio.pause();
      const graph = boundAudioGraphs.get(audio);
      if (graph) {
        boundAudioGraphs.delete(audio);
        graph.audioContext.close().catch(() => {});
      }
    }
    activeAudioGraph = null;
    abortController?.abort();
    abortController = null;
    resizeObserver?.disconnect();
    resizeObserver = null;
    root?.removeAttribute('data-ready');
    root = null;
    dotNetRef = null;
    audio = null;
    canvas = null;
    ctx = null;
    overlayCanvas = null;
    overlayCtx = null;
    waveActiveCanvas = null;
    waveActiveCtx = null;
    waveInactiveCanvas = null;
    waveInactiveCtx = null;
    waveCacheKey = '';
    minimapPeaksCanvas = null;
    minimapPeaksCacheKey = '';
    readoutsDirty = false;
    bgGrad = null;
    mistGrad = null;
    keepSelGrad = null;
    activeGradKeep = null;
    activeGradRemove = null;
    activeGradWaveHeight = 0;
    cachedMonoCharWidth = 6;
    minimapCanvas = null;
    minimapCtx = null;
    minimapWrap = null;
    loadingOverlay = null;
    unavailableOverlay = null;
    elPlayBtn = null;
    elPlayIcon = null;
    elCurrentTime = null;
    elTotalTime = null;
    elStartInput = null;
    elEndInput = null;
    elSelectionDur = null;
    elOutputDur = null;
    elZoomLabel = null;
    elLoopBtn = null;
    elMuteBtn = null;
    elVolSlider = null;
    elCrossfadeHint = null;
    lastCurrentTimeText = '';
    lastTotalTimeText = '';
    state = createDefaultState();
  }

  return {
    init,
    loadTrack,
    updateOptions,
    dispose
  };
})();

export const {
  init,
  loadTrack,
  updateOptions,
  dispose
} = cutterModule;
