// Lecteurs HLS de la régie (hls.js, ou lecture native sur Safari / iOS).
// Pensé pour le direct : on reste près du bord du direct, on rattrape doucement le retard,
// on répare les erreurs sur place, et un chien de garde relance un lecteur figé.
const patient = (maxLoadTimeMs) => ({ default: {
  maxTimeToFirstByteMs: 8000, maxLoadTimeMs,
  timeoutRetry: { maxNumRetry: 20, retryDelayMs: 0, maxRetryDelayMs: 0 },
  errorRetry: { maxNumRetry: 40, retryDelayMs: 800, maxRetryDelayMs: 1600 },
} });

window.narPlayer = {
  attach(video, url) {
    this.detach(video);
    if (!video) return;
    const state = { lastTime: -1, frozenSince: 0, restarts: 0, cuts: 0, waiting: false, started: false };
    video._nar = state;

    const restart = (delay) => {
      clearTimeout(state.retry);
      state.retry = setTimeout(() => { if (video._nar === state) build(); }, delay);
    };

    const build = () => {
      if (state.hls) { state.hls.destroy(); state.hls = null; }
      if (video.canPlayType("application/vnd.apple.mpegurl") && !(window.Hls && Hls.isSupported())) {
        video.src = url;
        video.play().catch(() => {});
        return;
      }
      if (!(window.Hls && Hls.isSupported())) return;
      const hls = new Hls({
        lowLatencyMode: false,
        // Qualité adaptative : pas plus que la taille du lecteur à l'écran (aperçu léger,
        // pleine qualité en plein écran), et départ prudent pour démarrer vite.
        capLevelToPlayerSize: true,
        abrEwmaDefaultEstimate: 1000000,
        startLevel: 0,
        // Avance confortable : ~6 segments (24 s) derrière le direct. Une connexion qui faiblit une
        // vingtaine de secondes ne se voit pas ; pour surveiller une antenne, ce retard ne gêne pas.
        liveSyncDurationCount: 6,
        liveMaxLatencyDurationCount: 16,
        maxBufferLength: 60,
        backBufferLength: 20,
        // Prudent pour monter en qualité, rapide pour redescendre.
        abrBandWidthFactor: 0.7,
        abrBandWidthUpFactor: 0.5,
        // Après une panne de réseau : nouvel essai toutes les secondes ou deux, sans espacer davantage.
        manifestLoadPolicy: patient(10000),
        playlistLoadPolicy: patient(10000),
        fragLoadPolicy: patient(60000),
      });
      state.hls = hls;
      hls.loadSource(url);
      hls.attachMedia(video);
      hls.on(Hls.Events.MANIFEST_PARSED, () => video.play().catch(() => {}));
      hls.on(Hls.Events.FRAG_BUFFERED, () => { state.restarts = 0; });
      hls.on(Hls.Events.ERROR, (_, d) => {
        // Tampon à sec : hls.js reprend seul dès que le segment arrive. Surtout ne pas sauter vers le
        // direct, cela jetterait ce qui reste d'avance et provoquerait la coupure suivante.
        if (!d.fatal) return;
        if (d.type === Hls.ErrorTypes.MEDIA_ERROR && state.restarts < 3) {
          state.restarts++;
          hls.recoverMediaError();
        } else if (d.type === Hls.ErrorTypes.NETWORK_ERROR && state.restarts < 3) {
          state.restarts++;
          setTimeout(() => state.hls === hls && hls.startLoad(), 1500);
        } else {
          state.restarts = 0;
          restart(3000);
        }
      });
    };

    // Diagnostic affiché sous l'aperçu : avance, qualité, débit mesuré, coupures.
    video.addEventListener("playing", state.onPlaying = () => { state.started = true; state.waiting = false; });
    video.addEventListener("waiting", state.onWaiting = () => {
      if (state.started && !state.waiting && !video.seeking) { state.waiting = true; state.cuts++; }
    });
    state.diag = setInterval(() => {
      const out = video.parentElement && video.parentElement.querySelector(".player-diag");
      if (!out) return;
      let ahead = 0;
      for (let i = 0; i < video.buffered.length; i++)
        if (video.buffered.start(i) <= video.currentTime + 0.1 && video.buffered.end(i) > video.currentTime)
          ahead = video.buffered.end(i) - video.currentTime;
      const mbps = state.hls && state.hls.bandwidthEstimate ? (state.hls.bandwidthEstimate / 1e6).toFixed(1).replace(".", ",") + " Mbit/s" : "–";
      const text = `Lecture : ${Math.round(ahead)} s d'avance · ${video.videoHeight || "–"}p · ${mbps} · ${state.cuts} coupure${state.cuts > 1 ? "s" : ""}`;
      if (out.textContent !== text) out.textContent = text;
      out.classList.toggle("low", state.started && !video.paused && ahead < 4);
    }, 1000);

    // Chien de garde : image figée 20 s alors que le lecteur devrait jouer → relance complète.
    state.watch = setInterval(() => {
      if (video.paused || video.seeking || document.hidden) { state.frozenSince = 0; return; }
      if (video.currentTime !== state.lastTime) { state.lastTime = video.currentTime; state.frozenSince = 0; return; }
      if (!state.frozenSince) state.frozenSince = Date.now();
      else if (Date.now() - state.frozenSince > 20000) { state.frozenSince = 0; build(); }
    }, 2000);

    build();
  },
  detach(video) {
    if (!video || !video._nar) return;
    const state = video._nar;
    clearTimeout(state.retry);
    clearInterval(state.watch);
    clearInterval(state.diag);
    video.removeEventListener("playing", state.onPlaying);
    video.removeEventListener("waiting", state.onWaiting);
    if (state.hls) state.hls.destroy();
    video._nar = null;
  },
};

// Défilement d'un conteneur (grille de la semaine).
window.narScrollTo = (id, y) => { const el = document.getElementById(id); if (el) el.scrollTop = y; };

// Grille de la semaine : hauteur de la souris dans la colonne du jour pendant le glisser-déposer.
window.narPlannerOver = (e, column) => {
  e.preventDefault();
  window._narPlannerY = e.clientY - column.getBoundingClientRect().top;
};
window.narPlannerY = () => window._narPlannerY ?? 0;
