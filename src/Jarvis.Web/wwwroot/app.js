window.jarvis = {
  // Enter sends, Shift+Enter inserts a new line.
  initComposer() {
    const box = document.getElementById("prompt");
    if (!box || box.dataset.wired) return;
    box.dataset.wired = "1";
    box.addEventListener("keydown", (e) => {
      if (e.key === "Enter" && !e.shiftKey && !e.isComposing) {
        e.preventDefault();
        document.getElementById("send")?.click();
      }
    });
  },

  // Keep the newest message in view unless the user scrolled up to read.
  scrollToBottom(id) {
    const el = document.getElementById(id);
    if (!el) return;
    const nearBottom = el.scrollHeight - el.scrollTop - el.clientHeight < 160;
    if (nearBottom || !el.dataset.seen) {
      el.scrollTop = el.scrollHeight;
      el.dataset.seen = "1";
    }
    jarvis.addCopyButtons(el);
  },

  // A copy button on each code block.
  addCopyButtons(root) {
    root.querySelectorAll("pre > code").forEach((code) => {
      const pre = code.parentElement;
      if (pre.querySelector(".copy")) return;
      const btn = document.createElement("button");
      btn.className = "copy";
      btn.type = "button";
      btn.textContent = "Copy";
      btn.addEventListener("click", async () => {
        try {
          await navigator.clipboard.writeText(code.innerText);
          btn.textContent = "Copied";
        } catch {
          btn.textContent = "Copy failed";
        }
        setTimeout(() => (btn.textContent = "Copy"), 1500);
      });
      pre.appendChild(btn);
    });
  },

  setTheme(theme) {
    document.documentElement.dataset.theme = theme;
  },
};

// Workspace screen: Monaco editor from the CDN, with a textarea fallback when it cannot load (offline / private mode).
window.jarvis.monaco = {
  base: "https://cdn.jsdelivr.net/npm/monaco-editor@0.52.2/min/vs",
  loading: null,
  editors: {},

  load() {
    if (window.monaco) return Promise.resolve(true);
    if (this.loading) return this.loading;
    this.loading = new Promise((resolve) => {
      const timer = setTimeout(() => resolve(!!window.monaco), 15000);
      const s = document.createElement("script");
      s.src = this.base + "/loader.js";
      s.onload = () => {
        try {
          window.require.config({ paths: { vs: this.base } });
          window.require(["vs/editor/editor.main"], () => { clearTimeout(timer); resolve(true); }, () => { clearTimeout(timer); resolve(false); });
        } catch { clearTimeout(timer); resolve(false); }
      };
      s.onerror = () => { clearTimeout(timer); resolve(false); };
      document.head.appendChild(s);
    });
    return this.loading;
  },

  async create(id, value, language) {
    if (!(await this.load())) return false;
    const el = document.getElementById(id);
    if (!el) return false;
    this.dispose(id);
    const dark = document.documentElement.dataset.theme !== "light";
    this.editors[id] = window.monaco.editor.create(el, {
      value, language: language || "plaintext", theme: dark ? "vs-dark" : "vs",
      automaticLayout: true, minimap: { enabled: false }, fontSize: 13, scrollBeyondLastLine: false,
    });
    return true;
  },

  getValue(id) { return this.editors[id] ? this.editors[id].getValue() : null; },

  dispose(id) {
    if (this.editors[id]) { this.editors[id].dispose(); delete this.editors[id]; }
  },
};

// Electronics block diagrams: Mermaid from the CDN, rendered locally; the plain text stays if it cannot load.
window.jarvis.mermaid = async function (id, text) {
  const el = document.getElementById(id);
  if (!el) return;
  try {
    if (!window.mermaid) {
      await new Promise((resolve, reject) => {
        const s = document.createElement("script");
        s.src = "https://cdn.jsdelivr.net/npm/mermaid@10.9.1/dist/mermaid.min.js";
        s.onload = resolve; s.onerror = reject;
        document.head.appendChild(s);
        setTimeout(() => reject(new Error("timeout")), 10000);
      });
      window.mermaid.initialize({ startOnLoad: false, securityLevel: "strict", theme: "default" });
    }
    const { svg } = await window.mermaid.render("m" + Date.now(), text);
    el.innerHTML = svg;
  } catch { /* keep the text version */ }
};
