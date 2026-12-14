// Section 12 (voice): push-to-talk, hands-free wake word, spoken replies with barge-in.
// Speech goes to the local sidecar through /api/voice. The browser's own speech APIs are only a fallback,
// and never in private mode, because browsers may send that audio to a cloud service.
window.jarvis = window.jarvis || {};
window.jarvis.voice = {
  ref: null,
  status: { stt: false, tts: false, wake: false, browserFallback: false },
  privateMode: false,
  rec: null,        // { recorder | recognition, stream, timer, ctx }
  playing: null,    // HTMLAudioElement or "synth"
  hands: null,      // { ws, stream, ctx, node, rms }

  async init(ref, privateMode) {
    this.ref = ref;
    this.privateMode = !!privateMode;
    await this.refresh();
    const mic = document.getElementById("mic");
    const hands = document.getElementById("handsfree");
    if (mic && !mic.dataset.wired) {
      mic.dataset.wired = "1";
      // Hold to talk; a short click toggles recording instead.
      let downAt = 0;
      mic.addEventListener("pointerdown", (e) => {
        e.preventDefault();
        downAt = Date.now();
        if (this.rec) return;
        this.stopSpeaking();
        this.startRecording(false);
      });
      mic.addEventListener("pointerup", () => {
        if (Date.now() - downAt > 400) this.stopRecording();
        else if (this.rec && this.rec.started && Date.now() - this.rec.started > 400) this.stopRecording();
      });
      mic.addEventListener("click", (e) => e.preventDefault());
    }
    if (hands && !hands.dataset.wired) {
      hands.dataset.wired = "1";
      hands.addEventListener("change", () => (hands.checked ? this.startHandsfree() : this.stopHandsfree()));
    }
    this.render();
  },

  async refresh() {
    try {
      const r = await fetch("/api/voice/status", { credentials: "same-origin" });
      if (r.ok) this.status = await r.json();
    } catch { /* offline: keep the last status */ }
    if (this.privateMode) this.status.browserFallback = false;
  },

  async setPrivate(on) {
    this.privateMode = !!on;
    await this.refresh();
    this.render();
  },

  browserStt() {
    return this.status.browserFallback && (window.SpeechRecognition || window.webkitSpeechRecognition);
  },

  canListen() { return this.status.stt || !!this.browserStt(); },

  render() {
    const box = document.getElementById("voice-controls");
    if (!box) return;
    box.hidden = !this.canListen();
    const mic = document.getElementById("mic");
    if (mic) {
      mic.classList.toggle("live", !!this.rec);
      mic.title = this.status.stt ? "Push to talk (local speech recognition)" : "Push to talk (browser speech recognition)";
    }
    const hands = document.getElementById("handsfree");
    if (hands) {
      hands.disabled = !this.status.wake || !this.status.stt;
      hands.parentElement.title = hands.disabled ? "Hands-free needs the voice sidecar with wake word and speech recognition" : "Say “Hey Jarvis”, then speak";
      if (hands.disabled && hands.checked) { hands.checked = false; this.stopHandsfree(); }
    }
  },

  // ---- Listening ----------------------------------------------------------------------------------------
  async startRecording(auto) {
    if (this.rec) return;
    if (!this.status.stt) return this.startBrowserRecognition();
    let stream;
    try {
      stream = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true } });
    } catch {
      this.toast("Microphone access was denied.");
      return;
    }
    const type = ["audio/webm;codecs=opus", "audio/ogg;codecs=opus", "audio/webm"].find((t) => window.MediaRecorder && MediaRecorder.isTypeSupported(t)) || "";
    const recorder = new MediaRecorder(stream, type ? { mimeType: type } : undefined);
    const chunks = [];
    recorder.ondataavailable = (e) => e.data.size && chunks.push(e.data);
    recorder.onstop = async () => {
      stream.getTracks().forEach((t) => t.stop());
      const blob = new Blob(chunks, { type: recorder.mimeType || "audio/webm" });
      this.rec = null;
      this.render();
      if (blob.size < 2000) return; // too short to be speech
      try {
        const r = await fetch("/api/voice/stt", { method: "POST", credentials: "same-origin", headers: { "Content-Type": blob.type.split(";")[0] || "audio/webm" }, body: blob });
        const body = await r.json().catch(() => ({}));
        if (!r.ok) return this.toast(body.error || "Speech recognition failed.");
        this.send(body.text);
      } catch {
        this.toast("Speech recognition failed.");
      }
    };
    this.rec = { recorder, stream, started: Date.now() };
    recorder.start(250);
    if (auto) this.watchSilence(stream);
    this.rec.timer = setTimeout(() => this.stopRecording(), 30000); // hard limit
    this.render();
  },

  // Hands-free: stop after ~1.2 s of quiet once speech started, or after 6 s without any speech.
  watchSilence(stream) {
    const ctx = new AudioContext();
    const analyser = ctx.createAnalyser();
    analyser.fftSize = 1024;
    ctx.createMediaStreamSource(stream).connect(analyser);
    const data = new Float32Array(analyser.fftSize);
    let spoke = false, quietSince = Date.now();
    const started = Date.now();
    const tick = () => {
      if (!this.rec) { ctx.close(); return; }
      analyser.getFloatTimeDomainData(data);
      const rms = Math.sqrt(data.reduce((s, v) => s + v * v, 0) / data.length);
      if (rms > 0.02) { spoke = true; quietSince = Date.now(); }
      if ((spoke && Date.now() - quietSince > 1200) || (!spoke && Date.now() - started > 6000)) { ctx.close(); this.stopRecording(); return; }
      requestAnimationFrame(tick);
    };
    tick();
  },

  stopRecording() {
    const rec = this.rec;
    if (!rec) return;
    clearTimeout(rec.timer);
    if (rec.recognition) rec.recognition.stop();
    else if (rec.recorder && rec.recorder.state !== "inactive") rec.recorder.stop();
  },

  startBrowserRecognition() {
    const SR = this.browserStt();
    if (!SR) return this.toast("Speech recognition is not available.");
    const recognition = new SR();
    recognition.lang = document.documentElement.lang || "en-US";
    recognition.interimResults = false;
    recognition.maxAlternatives = 1;
    recognition.onresult = (e) => this.send(Array.from(e.results).map((r) => r[0].transcript).join(" "));
    recognition.onerror = (e) => e.error !== "no-speech" && e.error !== "aborted" && this.toast("Speech recognition error: " + e.error);
    recognition.onend = () => { this.rec = null; this.render(); };
    this.rec = { recognition, started: Date.now() };
    recognition.start();
    this.render();
  },

  send(text) {
    text = (text || "").trim();
    if (text && this.ref) this.ref.invokeMethodAsync("VoiceText", text);
  },

  // ---- Speaking -----------------------------------------------------------------------------------------
  async speak(text) {
    this.stopSpeaking();
    if (!text) return;
    if (this.status.tts) {
      try {
        const r = await fetch("/api/voice/tts", { method: "POST", credentials: "same-origin", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ text }) });
        if (r.ok) {
          const url = URL.createObjectURL(await r.blob());
          const audio = new Audio(url);
          audio.onended = () => { URL.revokeObjectURL(url); if (this.playing === audio) this.playing = null; };
          this.playing = audio;
          await audio.play().catch(() => {});
          return;
        }
      } catch { /* fall through */ }
    }
    if (this.status.browserFallback && window.speechSynthesis) {
      const u = new SpeechSynthesisUtterance(text.replace(/```[\s\S]*?```/g, " ").replace(/[*_`#>|]/g, "").slice(0, 1500));
      u.onend = () => { if (this.playing === "synth") this.playing = null; };
      this.playing = "synth";
      speechSynthesis.speak(u);
    }
  },

  stopSpeaking() {
    if (this.playing === "synth") speechSynthesis.cancel();
    else if (this.playing) this.playing.pause();
    this.playing = null;
  },

  // ---- Hands-free (wake word) ---------------------------------------------------------------------------
  async startHandsfree() {
    if (this.hands || !this.status.wake) return;
    let stream;
    try {
      stream = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true, channelCount: 1 } });
    } catch {
      this.toast("Microphone access was denied.");
      document.getElementById("handsfree").checked = false;
      return;
    }
    const ws = new WebSocket((location.protocol === "https:" ? "wss://" : "ws://") + location.host + "/ws/voice/wake");
    ws.binaryType = "arraybuffer";
    const ctx = new AudioContext();
    const source = ctx.createMediaStreamSource(stream);
    const node = ctx.createScriptProcessor(4096, 1, 1);
    const ratio = ctx.sampleRate / 16000;
    let loud = 0;
    node.onaudioprocess = (e) => {
      const input = e.inputBuffer.getChannelData(0);
      // Barge-in: speech while JARVIS is talking stops the playback.
      const rms = Math.sqrt(input.reduce((s, v) => s + v * v, 0) / input.length);
      loud = rms > 0.06 ? loud + 1 : 0;
      if (this.playing && loud >= 2) { this.stopSpeaking(); if (!this.rec) this.startRecording(true); }
      if (ws.readyState !== WebSocket.OPEN || this.rec) return;
      const out = new Int16Array(Math.floor(input.length / ratio));
      for (let i = 0; i < out.length; i++) {
        const s = Math.max(-1, Math.min(1, input[Math.floor(i * ratio)]));
        out[i] = s < 0 ? s * 0x8000 : s * 0x7fff;
      }
      ws.send(out.buffer);
    };
    source.connect(node);
    node.connect(ctx.destination);
    ws.onmessage = (e) => {
      try {
        if (JSON.parse(e.data).wake && !this.rec) { this.stopSpeaking(); this.chime(ctx); this.startRecording(true); }
      } catch { /* ignore */ }
    };
    ws.onclose = () => { if (this.hands && this.hands.ws === ws) { this.toast("Hands-free stopped (voice service disconnected)."); this.stopHandsfree(); } };
    this.hands = { ws, stream, ctx, node };
  },

  stopHandsfree() {
    const h = this.hands;
    this.hands = null;
    if (!h) return;
    try { h.ws.close(); } catch { }
    h.node.disconnect();
    h.stream.getTracks().forEach((t) => t.stop());
    h.ctx.close();
    const box = document.getElementById("handsfree");
    if (box) box.checked = false;
  },

  chime(ctx) {
    const o = ctx.createOscillator(), g = ctx.createGain();
    o.frequency.value = 880;
    g.gain.value = 0.05;
    o.connect(g).connect(ctx.destination);
    o.start();
    o.stop(ctx.currentTime + 0.12);
  },

  toast(msg) {
    const box = document.querySelector(".toasts") || document.body;
    const el = document.createElement("div");
    el.className = "toast kind-taskfailed";
    el.textContent = msg;
    box.appendChild(el);
    setTimeout(() => el.remove(), 5000);
  },

  dispose() {
    this.stopRecording();
    this.stopSpeaking();
    this.stopHandsfree();
    this.ref = null;
  },
};
