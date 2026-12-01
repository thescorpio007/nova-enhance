/* Nova Chat — the page inside Nova's AI window. The work is done by the Nova app (C#); this page only shows it. Designed by A.HAMROUNI */
(function () {
  var W = window.chrome && window.chrome.webview;
  var chats = [], cur = null, ctx = newCtx(), detail = false, recording = false, busy = false;

  function $(id) { return document.getElementById(id); }
  function post(o) { if (W) W.postMessage(o); }
  function el(tag, cls, text) { var e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; }
  function newCtx() { return { about: true, folder: null, files: [], emails: [] }; }

  // ---------------------------------------------------------------- chats list
  function drawList() {
    var q = $("find").value.toLowerCase(), list = $("list");
    list.innerHTML = "";
    var now = Date.now(), groups = [["Today", 864e5], ["This week", 7 * 864e5], ["Older", Infinity]], g = -1;
    chats.filter(function (c) { return !q || c.title.toLowerCase().indexOf(q) >= 0; }).forEach(function (c) {
      var age = now - c.updated, k = 0;
      while (age > groups[k][1]) k++;
      if (k !== g) { list.appendChild(el("div", "grp", groups[k][0])); g = k; }
      var it = el("div", "it" + (cur && cur.id === c.id ? " on" : ""), c.title);
      var d = el("span", "del", "✕"); d.title = "Delete this chat";
      d.onclick = function (e) { e.stopPropagation(); post({ t: "delete", id: c.id }); };
      it.appendChild(d);
      it.onclick = function () { post({ t: "open", id: c.id }); };
      list.appendChild(it);
    });
  }

  // ---------------------------------------------------------------- context chips
  function drawChips() {
    var c = $("chips"); c.innerHTML = "";
    var a = el("span", "chip" + (ctx.about ? " on" : ""), "👤 About me");
    a.title = "Use your About me and terms (Settings → About me)";
    a.onclick = function () { ctx.about = !ctx.about; drawChips(); };
    c.appendChild(a);
    if (ctx.folder) c.appendChild(removable("📁 " + short(ctx.folder), function () { ctx.folder = null; }));
    ctx.files.forEach(function (f, i) { c.appendChild(removable("📄 " + f.split("\\").pop(), function () { ctx.files.splice(i, 1); })); });
    ctx.emails.forEach(function (m, i) { c.appendChild(removable("✉ " + m.from + " · " + m.subject, function () { ctx.emails.splice(i, 1); })); });
    add("＋ Attach file", function () { post({ t: "pickFiles" }); });
    add("＋ Folder", function () { post({ t: "pickFolder" }); });
    add("＋ Email", function () { $("picker").className = ""; $("pq").focus(); });
    function add(t, f) { var b = el("span", "chip add", t); b.onclick = f; c.appendChild(b); }
  }
  function removable(text, onRemove) {
    var s = el("span", "chip on", text.length > 60 ? text.substring(0, 58) + "…" : text);
    var x = el("span", "x", "✕"); x.onclick = function (e) { e.stopPropagation(); onRemove(); drawChips(); };
    s.appendChild(x); return s;
  }
  function short(p) { var parts = p.split("\\"); return parts.length > 3 ? parts[0] + "\\…\\" + parts.slice(-2).join("\\") : p; }

  // ---------------------------------------------------------------- messages
  // ---------------------------------------------------------------- 🎯 guided mode: numbered options, ⏱ time limit
  var G = { on: false, menu: false, min: 15, items: [], wrap: [], summary: "" };
  var clock = { start: 0, min: 15, ended: false };
  function newClock() { clock = { start: 0, min: G.min, ended: false }; }
  function clockUp() { return G.on && clock.start && !clock.ended && clock.min > 0 && Date.now() - clock.start >= clock.min * 60000; }
  function clockLabel() {
    if (clock.min <= 0) return "⏱ no limit";
    if (!clock.start) return "⏱ " + clock.min + " min";
    if (clockUp()) return "⏱ time is up";
    return "⏱ " + Math.max(1, Math.ceil((clock.start + clock.min * 60000 - Date.now()) / 60000)) + " min left";
  }
  var OPT = /^\s*(?:\*\*)?(\d{1,2})[.)]\s*(?:\*\*)?\s*(.+?)\s*$/;
  function options(text) {
    var lines = (text || "").split("\n"), at = -1, res = [];
    for (var i = lines.length - 1; i >= 0; i--) if (lines[i].indexOf("▶ Options") >= 0 || /^(\*\*)?▶?\s*Options\s*:?\s*(\*\*)?$/i.test(lines[i].trim())) { at = i; break; }
    if (at < 0) return { list: [], text: text || "" };
    var end = at + 1;
    for (; end < lines.length; end++) {
      var m = OPT.exec(lines[end]);
      if (m) res.push(m[2].replace(/\*+$/, "").trim());
      else if (lines[end].trim() && res.length) break;
    }
    if (!res.length) return { list: [], text: text || "" };
    lines.splice(at, end - at);
    return { list: res.slice(0, 8), text: lines.join("\n").replace(/\s+$/, "") };
  }
  function optButtons(list, onPick) {
    var o = el("div", "opts");
    list.forEach(function (t, i) { var a = el("a", "opt"); a.appendChild(el("b", null, String(i + 1))); a.appendChild(document.createTextNode(t)); a.onclick = function () { onPick(t, i); }; o.appendChild(a); });
    return o;
  }
  function lastOptions() {
    if (!cur) return [];
    for (var i = cur.messages.length - 1; i >= 0; i--) if (cur.messages[i].role !== "user") return options(cur.messages[i].text).list;
    return [];
  }
  function drawClock() {
    var b = $("gclock");
    if (!b) { b = el("span", "chip gclock"); b.id = "gclock"; b.title = "🎯 Time limit of this chat — click to change"; b.onclick = cycleClock; var c = $("chips"); if (c && c.parentNode) c.parentNode.insertBefore(b, c); }
    b.style.display = G.on ? "" : "none";
    b.textContent = clockLabel();
    b.className = "chip gclock" + (clockUp() ? " up" : "");
  }
  function cycleClock() {
    var ch = [5, 10, 15, 30, 60, 0], i = ch.indexOf(clock.min);
    clock.min = ch[(i + 1) % ch.length]; if (clock.start) clock.start = Date.now(); clock.ended = false;
    drawClock(); drawChat();
  }
  var wasUp = false;
  setInterval(function () { if (!G.on) return; drawClock(); var u = clockUp(); if (u && !wasUp && !busy) drawChat(); wasUp = u; }, 15000);

  function drawChat() {
    var box = $("msgs"); box.innerHTML = "";
    drawClock();
    if (!cur || !cur.messages.length) { box.appendChild(emptyView()); return; }
    cur.messages.forEach(function (m, i) { box.appendChild(m.role === "user" ? userMsg(m) : aiMsg(m, i)); });
    if (clockUp() && !busy) {
      var w = el("div", "gmenu wrapup");
      w.appendChild(el("div", "t", "⏱ Time is up")); w.appendChild(el("div", "s", "How do you want to finish?"));
      w.appendChild(optButtons(G.wrap, function (t, i) {
        if (i === 0) { clock.min += 10; if (clockUp()) { clock.start = Date.now(); clock.min = 10; } drawChat(); }
        else if (i === 1) { clock.ended = true; send(G.summary); }
        else { clock.ended = true; drawChat(); }
      }));
      box.appendChild(w);
    }
    box.scrollTop = box.scrollHeight;
  }
  function emptyView() {
    var e = el("div", "empty");
    e.appendChild(el("div", "big", "✦ Nova Chat"));
    if (G.on && G.menu) {
      var g = el("div", "gmenu");
      g.appendChild(el("div", "t", "🎯 What do you want to work on?"));
      g.appendChild(el("div", "s", "Pick a number (or type it), or write your own step · ⏱ " + (G.min > 0 ? G.min + " min" : "no limit") + " · nothing is analysed until you pick."));
      g.appendChild(optButtons(G.items, function (t) { send(t); }));
      e.appendChild(g);
    }
    var p = el("div"); p.innerHTML = "Ask anything. Add <b>About me</b>, a <b>folder</b>, <b>files</b> or <b>emails</b> below and Nova answers from them, with sources you can open. 📎 Paste (Ctrl+V) a screenshot or copied files, or drop files here — then ask: <b>read it</b> · <b>check it</b> · <b>compare them in a table</b>.";
    e.appendChild(p);
    var ex = el("div", "ex");
    ["Which doors need a 90-minute fire rating in this folder?", "Summarise the attached email and list what I must reply to.", "Rewrite this method statement paragraph in clear professional English:", "What are the usual clear widths for escape corridors in offices?"].forEach(function (t) {
      var d = el("div", null, t); d.onclick = function () { $("input").value = t; $("input").focus(); }; ex.appendChild(d);
    });
    e.appendChild(ex);
    return e;
  }
  function userMsg(m) {
    var f = document.createDocumentFragment();
    f.appendChild(el("div", "mu", m.text));
    if (m.ctxLabel) f.appendChild(el("div", "mctx", m.ctxLabel));
    return f;
  }
  function aiMsg(m, idx) {
    var d = el("div", "ma");
    if (m.label) d.appendChild(el("div", "lab", m.label));
    var t = el("div", "txt");
    var op = options(m.text || "");
    render(t, op.text, m.sources || []);
    d.appendChild(t);
    if (op.list.length) {
      d.appendChild(el("div", "optlab", "▶ Options — click, or type the number"));
      d.appendChild(optButtons(op.list, function (x) { send(x); }));
    }
    if (m.sources && m.sources.length) {
      var s = el("div", "srcs");
      m.sources.forEach(function (src, i) {
        var a = el("span", null, "[" + (i + 1) + "] " + src.label);
        a.title = "Open · right-click or ⋯ = every option";
        if (src.path && src.kind !== "email") { a.setAttribute("data-path", src.path); a.setAttribute("data-loc", src.loc || ""); a.setAttribute("data-go", src.goto || ""); }
        a.onclick = function () { post({ t: "openSource", src: src }); };
        s.appendChild(a);
      });
      d.appendChild(s);
    }
    var acts = el("div", "acts");
    btn("⧉ Copy", function () { post({ t: "copy", text: op.text }); });
    if (/^\s*\|.*\|/m.test(m.text || "")) {
      btn("📊 Comparison sheet → Excel", function () { post({ t: "exportTable", text: m.text, title: (cur && cur.title) || "Comparison" }); });
      btn("⧉ Copy table", function () { post({ t: "copyTable", text: m.text }); });
    }
    if (cur.ctxUsed && cur.ctxUsed.emails && cur.ctxUsed.emails.length) btn("✉ Draft reply to " + cur.ctxUsed.emails[0].from.split(" ")[0], function () { post({ t: "draftReply", id: cur.id, idx: idx }); });
    btn("⇩ Save as Word", function () { post({ t: "saveWord", id: cur.id, idx: idx }); });
    btn("📌 Save as task", function () { post({ t: "saveTask", id: cur.id, idx: idx }); });
    if (m.agResult) {
      // 🧭 the agent's answer: CSV, the same conversation in the 📋 log
      if ((m.agResult.rows || []).length) {
        btn("⬇ Excel (with email links)", function () { post({ t: "agCsv", id: cur.id, idx: idx }); });
        btn("⇩ Word (with email links)", function () { post({ t: "agWord", id: cur.id, idx: idx }); });
      }
      btn("📋 Show in the log", function () { post({ t: "ag.toLog", id: cur.id }); });
    } else if (!m.detailed) btn("More detail", function () { send(m.question || "", true); });
    d.appendChild(acts);
    function btn(t, f) { var b = el("button", null, t); b.onclick = f; acts.appendChild(b); }
    return d;
  }
  // Light formatting: **bold**, bullets, and [n] citations that open the source.
  function render(box, text, sources) {
    var lines = text.split("\n"), tbl = null;
    // 📊 Markdown tables (comparison sheets) become real tables.
    function flushTable() {
      if (!tbl) return;
      var rows = tbl.filter(function (l) { return !/^\|?\s*:?-{2,}/.test(l.trim()); }).map(function (l) {
        return l.trim().replace(/^\||\|$/g, "").split("|").map(function (c) { return c.trim().replace(/\*\*(.+?)\*\*/g, "$1"); });
      });
      tbl = null;
      if (rows.length < 2) return;
      var wrap = el("div", "tblwrap"), t = el("table", "cmp");
      rows.forEach(function (r, ri) {
        var tr = el("tr");
        var note = r[r.length - 1] || "";
        if (ri > 0 && note.indexOf("⚠") >= 0) tr.className = "diff"; else if (ri > 0 && note.indexOf("✓") >= 0) tr.className = "best";
        for (var i = 0; i < rows[0].length; i++) {
          var cell = el(ri === 0 ? "th" : "td");
          if (ri > 0) inline(cell, r[i] || ""); else cell.textContent = r[i] || "";
          tr.appendChild(cell);
        }
        var em = ri > 0 && tr.querySelector(".cite[data-entry]");
        if (em) { tr.setAttribute("data-entry", em.getAttribute("data-entry")); tr.setAttribute("data-store", em.getAttribute("data-store")); tr.title = "right-click: every option for this email"; }
        t.appendChild(tr);
      });
      wrap.appendChild(t); box.appendChild(wrap);
    }
    // **bold** and [n] links: click = the email in Nova's view · Ctrl+click = in Outlook (also inside tables)
    function inline(into, line) {
      var parts = line.split(/(\*\*[^*]+\*\*|\[\d+(?:\s*[,;]\s*\d+)*\])/);
      parts.forEach(function (p) {
        if (/^\*\*[^*]+\*\*$/.test(p)) into.appendChild(el("b", null, p.slice(2, -2)));
        else if (/^\[\d/.test(p)) {
          p.slice(1, -1).split(/[,;]/).forEach(function (n, k) {
            var i = parseInt(n, 10) - 1;
            var c = el("span", "cite", (k ? "" : "[") + (i + 1) + (k < p.slice(1, -1).split(/[,;]/).length - 1 ? "," : "]"));
            if (sources[i]) {
              c.title = sources[i].label + (sources[i].kind === "email" ? "\nclick: open in Nova · Ctrl+click: open in Outlook" : "");
              c.onclick = function (e) { post({ t: "openSource", src: sources[i], ctrl: !!(e && e.ctrlKey) }); };
              if (sources[i].path && sources[i].kind !== "email") { c.setAttribute("data-path", sources[i].path); c.setAttribute("data-loc", sources[i].loc || ""); c.setAttribute("data-go", sources[i].goto || ""); }
              if (sources[i].kind === "email" && sources[i].entry) { c.setAttribute("data-entry", sources[i].entry); c.setAttribute("data-store", sources[i].store || ""); }
            }
            into.appendChild(c);
          });
        } else into.appendChild(document.createTextNode(p));
      });
    }
    lines.forEach(function (line, li) {
      if (/^\s*\|.*\|/.test(line)) { (tbl = tbl || []).push(line); return; }
      flushTable();
      var bullet = /^\s*[-*•]\s+/.test(line);
      if (bullet) line = "• " + line.replace(/^\s*[-*•]\s+/, "");
      line = line.replace(/^#{1,4}\s+/, "");
      inline(box, line);
      if (li < lines.length - 1) box.appendChild(document.createTextNode("\n"));
    });
    flushTable();
  }

  function ctxLabel(c) {
    var p = [];
    if (c.folder) p.push("📁 " + short(c.folder));
    if (c.files.length) p.push("📄 " + c.files.length + " file" + (c.files.length > 1 ? "s" : ""));
    if (c.emails.length) p.push("✉ " + c.emails.length + " email" + (c.emails.length > 1 ? "s" : ""));
    if (c.about) p.push("👤 About me");
    return p.join(" · ");
  }

  function setBusy(b) { busy = b; $("send").disabled = b; $("deep").disabled = b; $("stop").style.display = b ? "" : "none"; }

  function send(text, moreDetail, deep, resume) {
    text = (text || "").trim();
    if (!text || busy) return;
    // 🎯 a bare number picks that option of the last answer
    var pn = /^\s*(?:option\s*)?#?(\d{1,2})\s*\.?\s*$/i.exec(text);
    if (G.on && pn) { var lo = lastOptions(), k = parseInt(pn[1], 10); if (k >= 1 && k <= lo.length) text = lo[k - 1]; }
    if (G.on && !clock.start) clock.start = Date.now();
    if (!cur) cur = { id: null, title: text.substring(0, 60), messages: [] };
    var d = moreDetail ? true : detail;
    if (!moreDetail) cur.messages.push({ role: "user", text: text, ctxLabel: ctxLabel(ctx) });
    drawChat();
    var th = el("div"); th.id = "thinking";
    $("msgs").appendChild(th);
    var title = deep ? "Deep search — this takes a few minutes…" : ctx.folder ? "Reading the folder and thinking…" : "Thinking…";
    thk = window.Thinking ? Thinking.start(th, title, { onStop: function () { post({ t: "stop" }); } }) : null;
    if (!thk) th.textContent = "✦ " + title, th.className = "thinking";
    $("msgs").scrollTop = 1e9;
    setBusy(true);
    post({ t: "send", id: cur.id, text: text, ctx: ctx, detailed: d, again: !!moreDetail, deep: !!deep, resume: resume || "" });
    $("input").value = ""; fitInput();
  }

  // ● ● ● the thinking card: a step (✓ when the next one starts) or a line inside the step
  var thk = null;
  function thinking(t, isStep) {
    if (thk && thk.active()) { if (isStep) thk.step(t); else thk.detail(t); $("msgs").scrollTop = 1e9; return; }
    var e = $("thinking"); if (e) e.textContent = "✦ " + t;
  }

  // ---------------------------------------------------------------- from Nova
  function onMsg(m) {
    if (m && m.t === "ready") { renderReady(m.ready); return; }
    if (m && m.t === "init" && m.ready) { renderReady(m.ready); }
    if (m.t === "init") {
      chats = m.chats || []; $("ai").textContent = m.ai ? "AI: " + m.ai : "No AI key — add one in Settings";
      $("sign").textContent = m.sign;
      if (m.guided) { G = m.guided; newClock(); fitInput(); }
      drawList(); drawChips(); drawChat();
      if (m.text) { $("input").value = m.text; $("input").focus(); fitInput(); }
    } else if (m.t === "chats") { chats = m.chats || []; drawList(); }
    else if (m.t === "chat") { cur = m.chat; ctx = m.chat.ctx || newCtx(); newClock(); drawList(); drawChips(); drawChat(); }
    else if (m.t === "progress") thinking(m.text, !!m.step);
    else if (m.t === "local") {
      // ⚡ found on this PC before the AI answers: click to open while it writes
      var box = $("msgs"), d = el("div", "localhits");
      d.appendChild(el("div", "lt", m.text));
      (m.sources || []).forEach(function (src) {
        var a = el("a", "lh", (src.kind === "email" ? "✉ " : src.kind === "passage" ? "📄 " : "📎 ") + (src.label || src.path || ""));
        if (src.path && src.kind !== "email") { a.setAttribute("data-path", src.path); a.setAttribute("data-loc", src.loc || ""); a.setAttribute("data-go", src.goto || ""); }
        a.onclick = function (e) { post({ t: "openSource", src: src, ctrl: !!(e && e.ctrlKey) }); };
        d.appendChild(a);
      });
      var th = box.querySelector(".thinking");
      if (th && th.parentNode === box) box.insertBefore(d, th); else box.appendChild(d);
      box.scrollTop = box.scrollHeight;
    }
    else if (m.t === "answer") {
      setBusy(false); if (thk) thk.done(); thk = null;
      cur = m.chat; drawList(); drawChat();
    } else if (m.t === "error") {
      setBusy(false); if (thk) { thk.fail(m.text); thk = null; return; }
      var e = $("thinking"); if (e) { e.className = "thinking err"; e.textContent = "⚠ " + m.text; }
      else { var x = el("div", "thinking err", "⚠ " + m.text); $("msgs").appendChild(x); }
    } else if (m.t === "folder") { ctx.folder = m.path; drawChips(); }
    else if (m.t === "files") { m.paths.forEach(function (p) { if (ctx.files.indexOf(p) < 0) ctx.files.push(p); }); drawChips(); refreshReady(); }
    else if (m.t === "emails") {
      var r = $("presults"); r.innerHTML = "";
      if (!m.list.length) r.appendChild(el("div", "muted small", m.note || "Nothing found."));
      m.list.forEach(function (h) {
        var d = el("div", "pr");
        d.appendChild(el("div", "s", h.subject || "(no subject)"));
        d.appendChild(el("div", "m", h.from + " · " + h.date + (h.sent ? " · sent" : "") + " — " + h.lines));
        d.onclick = function () { ctx.emails.push(h); $("picker").className = "hide"; drawChips(); };
        r.appendChild(d);
      });
    } else if (m.t === "mic") {
      recording = m.on; $("mic").className = m.on ? "rec" : ""; $("mic").textContent = m.on ? "■ Stop" : "🎤";
      if (m.text) { $("input").value = ($("input").value ? $("input").value + " " : "") + m.text; $("input").focus(); fitInput(); }
      if (m.error) { var x2 = el("div", "thinking err", "⚠ " + m.error); $("msgs").appendChild(x2); }
    } else if (m.t === "insert") { $("input").value = ($("input").value ? $("input").value + "\n" : "") + m.text; $("input").focus(); fitInput(); }
    else if (m.t === "askNow") send(m.text);
    else if (m.t === "ag.confirm") agConfirm(m);
    else if (m.t === "continueDeep") { if (busy) return; newChat(); send(m.text, false, true, m.resume); }
    else if (m.t === "new") newChat();
  }
  // 🧭 Nova agent: “are these the kind of emails you mean?” ✓ / ✗, then it continues.
  function agConfirm(m) {
    var card = el("div", "msg nova"); card.style.cssText = "border:1px solid #3A3F55;border-radius:12px;padding:10px 12px;margin:6px 0";
    card.appendChild(el("div", null, "✓ / ✗ " + m.question)).style.fontWeight = "600";
    var verdict = {};
    (m.items || []).forEach(function (h) {
      var r = el("div"); r.style.cssText = "display:flex;gap:8px;padding:6px 0;border-bottom:1px solid #232836";
      var y = el("button", null, "✓"), n = el("button", null, "✗");
      y.onclick = function () { verdict[h.id] = true; y.style.background = "#7C6CFF"; n.style.background = ""; };
      n.onclick = function () { verdict[h.id] = false; n.style.background = "#7C6CFF"; y.style.background = ""; };
      var c = el("div"); var s = el("div", null, h.subject || "(no subject)"); s.style.cssText = "font-weight:600;cursor:pointer"; s.onclick = function () { post({ t: "openSource", src: { kind: "email", entry: h.entry, store: h.store } }); };
      c.appendChild(s); c.appendChild(el("div", "muted small", h.date + " · from " + h.from + " · to " + h.to + (h.cc ? " · cc " + h.cc : "")));
      if (h.lines) c.appendChild(el("div", "muted small", h.lines));
      r.appendChild(y); r.appendChild(n); r.appendChild(c); card.appendChild(r);
    });
    var note = el("input"); note.placeholder = "anything to add? e.g. “only formal approval requests”"; note.style.cssText = "width:100%;margin-top:6px";
    card.appendChild(note);
    var go = el("button", null, "Continue →"); go.style.marginTop = "6px";
    go.onclick = function () {
      var yes = [], no = []; Object.keys(verdict).forEach(function (k) { (verdict[k] ? yes : no).push(+k); });
      card.querySelectorAll("button,input").forEach(function (b) { b.disabled = true; });
      post({ t: "ag.confirmed", yes: yes, no: no, note: note.value });
    };
    card.appendChild(go);
    if (thk) thk.pause("waiting for your ✓ / ✗ above");
    go.addEventListener("click", function () { if (thk) { thk.resume(); thk.detail("continuing with your ✓ / ✗…"); } });
    var th = $("thinking"); $("msgs").insertBefore(card, th || null);
    card.scrollIntoView({ block: "nearest" });
  }
  function newChat() { cur = null; ctx = newCtx(); newClock(); drawList(); drawChips(); drawChat(); $("input").focus(); }

  // ---------------------------------------------------------------- wiring
  $("newchat").onclick = newChat;
  $("find").oninput = drawList;
  $("send").onclick = function () { send($("input").value); };
  // ✎ the typing box: starts at N lines, grows while you type (Settings → 🎯 Guided mode), drag its top edge to make it bigger
  var dragH = 0;
  try { dragH = parseInt(localStorage.getItem("nova_input_h") || "0", 10) || 0; } catch (e) { }
  function fitInput() {
    var t = $("input"); if (!t) return;
    var px = Math.round((G.font || 11) * 1.33), lh = Math.round(px * 1.45);
    t.style.fontSize = px + "px"; t.style.lineHeight = lh + "px";
    t.style.height = "auto";
    var min = (G.lines || 4) * lh + 12, max = (G.maxLines || 12) * lh + 12;
    var h = Math.min(Math.max(t.scrollHeight, min), max);
    t.style.height = Math.max(h, Math.min(dragH, window.innerHeight * 0.6)) + "px";
    t.style.overflowY = t.scrollHeight > max ? "auto" : "hidden";
  }
  $("input").addEventListener("input", fitInput);
  (function () {
    var t = $("input"), grip = document.createElement("div");
    grip.className = "grip"; grip.title = "Drag to make the typing box bigger · double-click to reset";
    t.parentNode.insertBefore(grip, t);
    var y0 = 0, h0 = 0;
    grip.onmousedown = function (e) { y0 = e.clientY; h0 = t.offsetHeight; e.preventDefault();
      document.onmousemove = function (ev) { dragH = Math.max(40, h0 + (y0 - ev.clientY)); fitInput(); };
      document.onmouseup = function () { document.onmousemove = document.onmouseup = null; try { localStorage.setItem("nova_input_h", String(dragH)); } catch (x) { } }; };
    grip.ondblclick = function () { dragH = 0; try { localStorage.removeItem("nova_input_h"); } catch (x) { } fitInput(); };
  })();
  fitInput();
  $("input").onkeydown = function (e) { if (e.key === "Enter" && !e.shiftKey) { e.preventDefault(); send($("input").value); } };
  $("deep").onclick = function () { send($("input").value || "Check in my records whether this system, or parts of it, was submitted or approved earlier.", false, true); };
  $("stop").onclick = function () { post({ t: "stop" }); thinking("Stopping…"); };
  // ✓ / ✗ examples: the thinking card waits for you meanwhile
  $("short").onclick = function () { detail = false; $("short").className = "on"; $("detail").className = ""; };
  $("detail").onclick = function () { detail = true; $("detail").className = "on"; $("short").className = ""; };
  $("mic").onclick = function () { post({ t: "mic", on: !recording }); };
  $("pclose").onclick = function () { $("picker").className = "hide"; };
  $("pq").onkeydown = function (e) { if (e.key === "Enter") { $("presults").innerHTML = "<div class='muted small'>Searching…</div>"; post({ t: "findEmail", q: $("pq").value }); } if (e.key === "Escape") $("picker").className = "hide"; };
  // 📎 Paste (Ctrl+V a screenshot or files copied in Explorer) or drop files: attached to the question.
  function sendFile(f) {
    if (f.size > 40 * 1024 * 1024) { thinking("⚠ " + f.name + " is too big to drop here — use 📄 Files"); return; }
    var r = new FileReader();
    r.onload = function () { var s = String(r.result); post({ t: "pasteFile", name: f.name || "", b64: s.substring(s.indexOf(",") + 1) }); };
    r.readAsDataURL(f);
  }
  document.addEventListener("paste", function (e) {
    var cd = e.clipboardData; if (!cd) return;
    var types = Array.prototype.slice.call(cd.types || []);
    if (types.indexOf("Files") < 0) return;
    e.preventDefault();
    post({ t: "pasteClipboard" });
  });
  document.addEventListener("dragover", function (e) { e.preventDefault(); e.dataTransfer.dropEffect = "copy"; });
  document.addEventListener("drop", function (e) {
    e.preventDefault();
    var fs = e.dataTransfer && e.dataTransfer.files;
    if (fs) for (var i = 0; i < fs.length && i < 6; i++) sendFile(fs[i]);
  });
  function refreshReady() {
    var names = (ctx.files || []).join(" ") + " " + (ctx.folder || "");
    var code = (names.match(/[A-Za-z]{2,6}-[A-Za-z]{2,6}-[A-Za-z]{2,4}-[A-Za-z]{2,4}-\d{3,6}|[A-Za-z]{2,5}-\d{3,6}/) || [""])[0];
    var lower = names.toLowerCase(), tags = [];
    if (/rfi/.test(lower)) tags.push("rfi");
    if (/mar|wir|ssm|sds|pqs|shd|submittal|material/.test(lower)) tags.push("submittal");
    if (/dwg|drawing|ifc|detail|plan/.test(lower)) tags.push("drawing");
    if (/spec|division/.test(lower)) tags.push("spec");
    if (/\.msg|\.eml|email|mail/.test(lower)) tags.push("email");
    post({ t: "readyFor", tags: tags.join(" "), code: code });
  }

  function renderReady(list) {
    var r = $("ready"); if (!r) return; r.innerHTML = "";
    (list || []).forEach(function (p) {
      var b = document.createElement("button");
      b.textContent = p.chip;
      b.title = p.text;
      b.addEventListener("click", function () {
        var inp = $("input"); inp.value = p.text; inp.focus();
        try { fitInput(); } catch (e) {}
        inp.setSelectionRange(inp.value.length, inp.value.length);
      });
      r.appendChild(b);
    });
  }

  if (W) W.addEventListener("message", function (e) { onMsg(e.data); });
  drawChips(); drawChat();
  post({ t: "init" });
})();
