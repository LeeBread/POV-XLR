"use strict";
// POV-XLR panel. Talks to the local service over a WebSocket; closing this window never
// affects the mixer, because the service keeps running in the tray.
// Layout follows the official app: file library + mixer view on top, then the tabs
// Mic / Mixer / Configure / Effects / Sampler / Lighting / Routing / System.

const $ = (sel, root = document) => root.querySelector(sel);
const el = (tag, attrs = {}, ...kids) => {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) {
    if (v === undefined || v === null || v === false) continue;
    if (k === "class") e.className = v;
    else if (k.startsWith("on")) e.addEventListener(k.slice(2), v);
    else if (k === "style") e.style.cssText = v;
    else if (v === true) e.setAttribute(k, "");
    else e.setAttribute(k, v);
  }
  for (const kid of kids.flat(Infinity)) if (kid !== null && kid !== undefined && kid !== false) e.append(kid.nodeType ? kid : String(kid));
  return e;
};

let state = null;
let library = { profiles: [], micProfiles: [], presets: [], samples: [] };
let tab = localStorage.getItem("tab2") || "mixer";
let libTab = localStorage.getItem("libTab") || "profiles";
let lightTab = localStorage.getItem("lightTab") || "mixer";
let selFader = 0, selCfgFader = 0, selPad = 0, selLightFader = 0;
let ws = null;
let dragging = false;
let pendingRender = false;
let reqId = 0;

const CHANNEL_NAMES = {
  mic: "Mic", chat: "Chat", music: "Music", game: "Game", console: "Console", lineIn: "Line In",
  system: "System", sample: "Samples", headphone: "Headphones", mic2headphoneSub: "Mic Monitor", lineOut: "Line Out",
};
const INPUTS = ["mic", "chat", "music", "game", "console", "lineIn", "system", "sample"];
const OUTPUTS = ["lineOut", "headphone", "mic2headphoneSub"];
const FADER_SOURCES = ["mic", "chat", "music", "game", "console", "lineIn", "system", "sample", "headphone"];
const MUTE_FUNCTIONS = ["Mute All", "Mute to Stream", "Mute to Chat Mic", "Mute to Phones", "Mute to Line Out"];
const OFF_STYLES = [["DIMMED", "Dim Active Colour"], ["COLOUR2", "Inactive Colour"], ["DIMMEDCOLOUR2", "Dim Inactive Colour"]];
const PLAY_MODES = ["Play-Next", "Play-Stop", "Play-Fade", "Stop On Release", "Fade On Release"];
const ANIMATIONS = [[5, "Off"], [0, "Mode 0"], [1, "Mode 1"], [2, "Mode 2"], [3, "Mode 3"], [4, "Mode 4"]];
const SWATCHES = ["#00ffff", "#ff0000", "#ffcc00", "#00a000"];
const pct = v => Math.round((v / 255) * 100) + " %";
// GoXLR Mini: no fader screens, effects, encoders or sampler pads (its Sampler channel still routes).
const isMini = () => !!state?.device?.mini;
const MINI_HIDDEN_TABS = ["effects", "sampler"];

// ------------------------------------------------------------------ connection

function connect() {
  ws = new WebSocket(`ws://${location.host}/ws`);
  ws.onmessage = ev => {
    const msg = JSON.parse(ev.data);
    if (msg.type === "state") { state = msg.data; scheduleRender(); }
    else if (msg.type === "library") { library = msg.data; scheduleRender(); }
    else if (msg.type === "result" && msg.data && msg.data.ok === false) showBanner(msg.data.error);
  };
  ws.onclose = () => {
    setStatus("Service not reachable - is POV-XLR running in the tray?", "bad");
    setTimeout(connect, 1500);
  };
}

function send(op) {
  op.id = ++reqId;
  if (ws && ws.readyState === 1) ws.send(JSON.stringify(op));
}

async function post(op) {
  try {
    const res = await (await fetch("/api/op", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(op) })).json();
    if (res.ok === false) showBanner(res.error || "That did not work.");
    return res;
  } catch { showBanner("POV-XLR is not reachable."); return { ok: false }; }
}

async function refreshLibrary() {
  try { library = await (await fetch("/api/profiles")).json(); scheduleRender(); } catch { }
}

function showBanner(text) {
  const b = $("#banner");
  b.textContent = text;
  b.hidden = false;
  clearTimeout(showBanner.t);
  showBanner.t = setTimeout(() => (b.hidden = true), 6000);
}

function setStatus(text, kind) {
  $("#status").textContent = text;
  $("#connDot").className = "dot " + (kind === "ok" ? "ok" : kind === "wait" ? "wait" : "");
}

// Re-rendering while a slider is being dragged would fight the user; defer until release.
document.addEventListener("pointerdown", e => { if (e.target.matches("input[type=range], input[type=color]")) dragging = true; });
document.addEventListener("pointerup", () => { dragging = false; if (pendingRender) scheduleRender(); });

function scheduleRender() {
  if (dragging || document.activeElement?.matches("input[type=text], input[type=number]")) { pendingRender = true; return; }
  pendingRender = false;
  render();
}
document.addEventListener("focusout", () => { if (pendingRender) setTimeout(scheduleRender, 0); });

function throttle(fn, ms = 40) {
  let last = 0, timer = null, lastArgs;
  return (...args) => {
    lastArgs = args;
    const now = Date.now();
    if (now - last >= ms) { last = now; fn(...args); }
    else { clearTimeout(timer); timer = setTimeout(() => { last = Date.now(); fn(...lastArgs); }, ms); }
  };
}

$("#tabs").addEventListener("click", e => {
  const t = e.target.closest("button")?.dataset.tab;
  if (!t) return;
  tab = t;
  localStorage.setItem("tab2", t);
  render();
});

// ------------------------------------------------------------------ building blocks

// A titled group of panels, like the official app's framed sections.
const group = (title, ...kids) => el("section", { class: "group" }, el("h3", {}, title), el("div", { class: "group-body" }, kids));

// A selectable list column with a header.
function list(title, items, current, onpick, attrs = {}) {
  return el("div", { class: "col" + (attrs.wide ? " wide" : "") },
    title ? el("div", { class: "col-head" }, title) : null,
    el("div", { class: "vlist" }, items.map(it => {
      const [value, label, extra] = Array.isArray(it) ? it : [it, it];
      return el("button", { class: String(value) === String(current) ? "sel" : "", onclick: () => onpick(value) }, label, extra || null);
    })));
}

// A vertical slider panel: label on top, slider, value readout underneath.
function vslider(label, value, min, max, fmt, oninput, step = 1) {
  const out = el("div", { class: "vs-val" }, fmt(value));
  return el("div", { class: "vs" },
    el("div", { class: "vs-label" }, label),
    el("input", { type: "range", min, max, step, value, class: "vertical",
      oninput: e => { out.textContent = fmt(+e.target.value); oninput(+e.target.value); } }),
    out);
}

// Colour wheel stand-in: native picker + quick swatches + hex field (+ "none").
function colourPicker(argb, onpick) {
  const hex = toHex(argb);
  const isNone = (argb || "").toUpperCase().startsWith("00") && (argb || "").length === 8;
  const pick = throttle(v => onpick(v), 80);
  return el("div", { class: "colour" },
    el("input", { type: "color", value: hex, oninput: e => pick(e.target.value) }),
    el("div", { class: "swatches" },
      el("button", { class: "swatch none" + (isNone ? " sel" : ""), title: "Off", onclick: () => onpick("#000000") }),
      SWATCHES.map(s => el("button", { class: "swatch" + (s === hex ? " sel" : ""), style: `background:${s}`, title: s, onclick: () => onpick(s) }))),
    el("input", { type: "text", class: "hex", value: hex.slice(1), maxlength: 6,
      onchange: e => /^[0-9a-fA-F]{6}$/.test(e.target.value) ? onpick("#" + e.target.value) : showBanner("Use 6 hex digits, like 00ffff.") }));
}
const toHex = argb => "#" + ((argb || "FF000000").slice(-6)).toLowerCase();
const setColour = (element, slot, value) => send({ op: "setColour", element, slot, value });

// ------------------------------------------------------------------ render

function render() {
  if (state && isMini() && MINI_HIDDEN_TABS.includes(tab)) tab = "mixer";
  for (const b of document.querySelectorAll("#tabs button")) {
    b.classList.toggle("active", b.dataset.tab === tab);
    b.hidden = !!state && isMini() && MINI_HIDDEN_TABS.includes(b.dataset.tab);
  }
  if (!state) return;
  setStatus(state.status + (state.mock ? "  (test mode - no hardware)" : ""), state.connected ? "ok" : "wait");
  const keepX = [...document.querySelectorAll(".hscroll")].map(e => e.scrollLeft);
  $("#library").replaceChildren(...[].concat(libraryPanel()));
  $("#device").replaceChildren(...[].concat(devicePanel()));
  const view = $("#view");
  const m = state.mixer;
  if (!m && tab !== "system") {
    view.replaceChildren(el("div", { class: "empty" }, "No profile loaded. Put .goxlr profiles in Documents\\GoXLR\\Profiles."));
    return;
  }
  const builders = { mic, mixer, configure, effects, sampler, lighting, routing, system };
  const scrollY = window.scrollY;
  view.replaceChildren(el("div", { class: "hscroll" }, [].concat(builders[tab](m))));
  [...document.querySelectorAll(".hscroll")].forEach((e, i) => (e.scrollLeft = keepX[i] || 0));
  window.scrollTo(0, scrollY);
}

// ------------------------------------------------------------------ upper half: library

function libraryPanel() {
  const tabs = el("div", { class: "subtabs" }, [["profiles", "Profiles"], ["samples", "Samples"], ["presets", "Presets"]].map(([k, t]) =>
    el("button", { class: libTab === k ? "active" : "", onclick: () => { libTab = k; localStorage.setItem("libTab", k); render(); } }, t)));
  let body;
  if (libTab === "profiles") {
    body = [
      el("div", { class: "vlist files" }, library.profiles.map(n => el("button", { class: n === state.profile ? "sel" : "",
        onclick: () => n !== state.profile && send({ op: "loadProfile", name: n }) }, n === state.profile ? "✓ " + n : n))),
      el("div", { class: "filebar" },
        el("button", { title: "Save", onclick: () => send({ op: "saveProfile" }) }, "Save"),
        el("button", { title: "Save as a new profile", onclick: async () => {
          const name = prompt("New profile name:", "New Profile"); if (name) { await post({ op: "saveProfileAs", name }); refreshLibrary(); } } }, "New"),
        el("button", { title: "Duplicate", onclick: async () => {
          const name = prompt("Copy this profile as:", (state.profile || "Profile") + " (copy)"); if (name) { await post({ op: "saveProfileAs", name }); refreshLibrary(); } } }, "Duplicate"),
        el("button", { class: "danger", title: "Delete a profile (moves it to the Recycle Bin)", onclick: () => deletePrompt("deleteProfile", library.profiles, state.profile) }, "Delete")),
    ];
  } else if (libTab === "samples") {
    body = el("div", { class: "vlist files" }, library.samples.length
      ? library.samples.map(s => el("div", { class: "file" }, s.split("\\").pop()))
      : el("div", { class: "muted small pad" }, "No samples yet. Hold an empty sample pad on the mixer to record one, or put audio files in Documents\\GoXLR\\Samples."));
  } else {
    const bank = state.mixer?.effects?.bank ?? 0;
    body = [
      el("div", { class: "muted small pad" }, `Click a preset to load it into effect preset ${bank + 1}.`),
      el("div", { class: "vlist files" }, library.presets.map(p => el("button", {
        onclick: () => send({ op: "loadPresetIntoBank", bank, name: p }) }, p))),
    ];
  }
  return [tabs, el("div", { class: "lib-body" }, body)];
}

async function deletePrompt(op, names, current) {
  const others = names.filter(n => n !== current);
  if (!others.length) { showBanner("There is nothing to delete except the loaded profile."); return; }
  const name = prompt("Type the name of the profile to delete (it goes to the Recycle Bin):\n\n" + others.join("\n"));
  if (!name) return;
  if (!others.includes(name)) { showBanner("No profile with that name (the loaded one can't be deleted)."); return; }
  await post({ op, name });
  refreshLibrary();
}

// ------------------------------------------------------------------ upper half: live mixer view

function devicePanel() {
  const m = state.mixer;
  if (!m) return el("div", { class: "muted" }, state.status);
  const fx = m.effects;
  const mini = isMini();
  const strips = m.faders.map((f, i) => el("div", { class: "dstrip" },
    mini ? el("div", { class: "dscreen blank" }, f.label) : el("img", { class: "dscreen", alt: f.label, src: `/api/scribble/${i}?v=${state.scribbles?.version}-${encodeURIComponent(state.profile || "")}`,
      onerror: e => e.target.replaceWith(el("div", { class: "dscreen blank" }, f.label)) }),
    el("div", { class: "dlevel" }, el("div", { style: `height:${Math.round((m.channels[f.channel]?.level ?? 0) / 2.55)}%` })),
    el("button", { class: "dmute m" + f.mute, title: "Mute (shift-click = mute to all)",
      onclick: e => send({ op: "setMute", target: i, state: e.shiftKey ? (f.mute === 2 ? 0 : 2) : (f.mute ? 0 : 1) }) },
      f.mute === 2 ? "All" : f.mute ? "Muted" : "Mute")));
  const banks = el("div", { class: "dbanks" }, [0, 1, 2, 3, 4, 5].map(i =>
    el("button", { class: fx.bank === i ? "on" : "", title: fx.bankNames[i], onclick: () => send({ op: "setEffectBank", bank: i }) }, i + 1)));
  const knob = (name, v) => el("div", { class: "dknob" }, el("b", {}, v), el("span", {}, name));
  const fxBtn = (name, label, on) => el("button", { class: on ? "on" : "", onclick: () => send({ op: "setEffectToggle", name, on: !on }) }, label);
  const sb = m.sampler;
  const cough = el("div", { class: "dcough" },
      el("button", { class: m.bleep ? "on" : "", disabled: true, title: "Bleep (hold on the mixer)" }, "Bleep"),
      el("button", { class: "dmute m" + m.cough.mute, onclick: () => send({ op: "setMute", target: "cough", state: m.cough.mute ? 0 : 1 }) }, m.cough.mute ? "Mic muted" : "Cough"));
  if (mini) return el("div", { class: "dwrap" }, el("div", { class: "dfaders" }, strips), cough);
  return el("div", { class: "dwrap" },
    el("div", { class: "dfaders" }, strips),
    el("div", { class: "dfx" },
      banks,
      el("div", { class: "dknobs" }, knob("Reverb", fx.knobs.reverb), knob("Pitch", fx.knobs.pitch), knob("Echo", fx.knobs.echo), knob("Gender", fx.knobs.gender)),
      el("div", { class: "dfxbtns" }, fxBtn("megaphone", "Megaphone", fx.megaphone), fxBtn("robot", "Robot", fx.robot),
        fxBtn("hardtune", "HardTune", fx.hardtune), fxBtn("fx", "FX", fx.fx))),
    el("div", { class: "dsampler" },
      el("div", { class: "dsbanks" }, ["A", "B", "C"].map((n, i) => el("button", { class: sb.bank === i ? "on" : "", onclick: () => send({ op: "setSampleBank", bank: i }) }, n))),
      el("div", { class: "dpads" }, (state.samplerPads?.[sb.bank] || []).map((p, i) =>
        el("button", { class: "dpad " + p.state, title: p.tracks.length ? p.tracks.join("\n") : "Empty", onclick: () => p.tracks.length && send({ op: "samplerPreview", bank: sb.bank, pad: i }) }, p.tracks.length ? "▶" : "")))),
    cough);
}

// ------------------------------------------------------------------ Mic

const EQ_BANDS = ["31.5HZ", "63HZ", "125HZ", "250HZ", "500HZ", "1KHZ", "2KHZ", "4KHZ", "8KHZ", "16KHZ"];
const EQ_LABELS = ["31.5", "63", "125", "250", "500", "1K", "2K", "4K", "8K", "16K"];
// The Mini's mic EQ is 6 bands (MIC_MINI_EQ_*), sent in the 0x80b float block.
const MINI_EQ_BANDS = ["90HZ", "250HZ", "500HZ", "1KHZ", "3KHZ", "8KHZ"];
const MINI_EQ_LABELS = ["90", "250", "500", "1K", "3K", "8K"];
const sendMic = throttle((key, value) => send({ op: "setMicParam", key, value }), 60);
const COMP_RATIOS = ["1:1", "1.1:1", "1.2:1", "1.4:1", "1.6:1", "1.8:1", "2:1", "2.5:1", "3.2:1", "4:1", "5.6:1", "8:1", "16:1", "32:1", "64:1"];

function mic() {
  const mp = state.mic;
  const profiles = el("div", { class: "col wide micprofiles" },
    el("div", { class: "col-head" }, "Mic Profiles"),
    el("div", { class: "vlist" }, library.micProfiles.map(n => el("button", { class: n === state.micProfile ? "sel" : "",
      onclick: () => n !== state.micProfile && send({ op: "loadMicProfile", name: n }) }, n === state.micProfile ? "✓ " + n : n))),
    el("div", { class: "filebar" },
      el("button", { title: "Save changes to this mic profile", onclick: () => send({ op: "saveMicProfile" }) }, "Save"),
      el("button", { title: "Save as a new mic profile", onclick: async () => {
        const name = prompt("New mic profile name:", (state.micProfile || "Mic") + " (copy)"); if (name) { await post({ op: "saveMicProfileAs", name }); refreshLibrary(); } } }, "Save as"),
      el("button", { class: "danger", onclick: () => deletePrompt("deleteMicProfile", library.micProfiles, state.micProfile) }, "Delete")));
  if (!mp) return [profiles, el("div", { class: "empty" }, "No mic profile loaded.")];
  const d = mp.dspTreeMicProfile || {}, s = mp.setupTreeMicProfile || {};
  const type = s.MIC_TYPE ?? 0;
  const gainKey = ["DYNAMIC_MIC_GAIN", "CONDENSER_MIC_GAIN", "TRS_MIC_GAIN"][type] || "DYNAMIC_MIC_GAIN";
  const gainDb = Math.round((s[gainKey] || 0) / 65536);
  const v = (key, def = 0) => d[key] ?? def;

  return [
    profiles,
    group("Mic Setup",
      list("Type", [[0, "Dynamic (XLR)"], [1, "Condenser (XLR, +48V)"], [2, "Jack (3.5 mm)"]], type, t => send({ op: "setMicParam", key: "MIC_TYPE", value: +t })),
      vslider("Gain", gainDb, 0, 72, x => x + " dB", x => sendMic(gainKey, x * 65536))),
    group("Gate",
      el("label", { class: "check vs-check" }, el("input", { type: "checkbox", checked: v("MIC_GATE_ENABLE") == 1,
        onchange: e => sendMic("MIC_GATE_ENABLE", e.target.checked ? 1 : 0) }), "On"),
      vslider("Threshold", v("MIC_GATE_THRESOLD", -30), -59, 0, x => x + " dB", x => sendMic("MIC_GATE_THRESOLD", x)),
      vslider("Attenuation", v("MIC_GATE_ATTEN", 50), 0, 100, x => x + "%", x => sendMic("MIC_GATE_ATTEN", x)),
      vslider("Attack", v("MIC_GATE_ATTACK"), 0, 45, x => "step " + x, x => sendMic("MIC_GATE_ATTACK", x)),
      vslider("Release", v("MIC_GATE_RELEASE"), 0, 45, x => "step " + x, x => sendMic("MIC_GATE_RELEASE", x))),
    group("Equalizer", isMini()
      ? MINI_EQ_BANDS.map((b, i) => vslider(MINI_EQ_LABELS[i], v(`MIC_MINI_EQ_${b}_GAIN`), -9, 9, x => x + " dB", x => sendMic(`MIC_MINI_EQ_${b}_GAIN`, x)))
      : EQ_BANDS.map((b, i) => vslider(EQ_LABELS[i], v(`MIC_EQ_${b}_GAIN`), -9, 9, x => x + " dB", x => sendMic(`MIC_EQ_${b}_GAIN`, x)))),
    group("Compressor",
      vslider("Threshold", v("MIC_COMP_THRESHOLD"), -40, 0, x => x + " dB", x => sendMic("MIC_COMP_THRESHOLD", x)),
      vslider("Ratio", v("MIC_COMP_RATIO"), 0, 14, x => COMP_RATIOS[x] || x, x => sendMic("MIC_COMP_RATIO", x)),
      vslider("Attack", v("MIC_COMP_ATTACK"), 0, 19, x => "step " + x, x => sendMic("MIC_COMP_ATTACK", x)),
      vslider("Release", v("MIC_COMP_RELEASE"), 0, 19, x => "step " + x, x => sendMic("MIC_COMP_RELEASE", x)),
      vslider("Make-up", v("MIC_COMP_MAKEUPGAIN"), -6, 24, x => x + " dB", x => sendMic("MIC_COMP_MAKEUPGAIN", x))),
    group("De-Esser",
      vslider("Amount", v("MIC_DEESS_AMOUNT"), 0, 100, x => x + "%", x => sendMic("MIC_DEESS_AMOUNT", x))),
  ];
}

// ------------------------------------------------------------------ Mixer

const sendVolume = throttle((channel, value, mix) => send({ op: "setVolume", channel, value, mix }));

function mixer(m) {
  const vol = stem => m.channels[stem] ? vslider(CHANNEL_NAMES[stem], m.channels[stem].level, 0, 255, pct, x => sendVolume(stem, x, 0)) : null;
  return [
    group("Inputs", INPUTS.map(vol)),
    group("Outputs", OUTPUTS.map(vol)),
  ];
}

// ------------------------------------------------------------------ Configure

function configure(m) {
  const f = m.faders[selCfgFader];
  const c = m.cough;
  return [
    group("Faders",
      list("Channel", m.faders.map((x, i) => [i, `Channel ${i + 1}`, el("span", { class: "muted small" }, " " + (CHANNEL_NAMES[x.channel] || x.channel))]), selCfgFader,
        i => { selCfgFader = +i; render(); }),
      list("Source", FADER_SOURCES.map(s => [s, CHANNEL_NAMES[s]]), f.channel, s => send({ op: "setFader", fader: selCfgFader, channel: s })),
      list("Mute Option", MUTE_FUNCTIONS.map((t, k) => [k, t]), f.muteFunction, k => send({ op: "setMuteFunction", target: selCfgFader, function: +k }))),
    group("Cough Button Settings",
      list("Behavior", [["false", "Hold"], ["true", "Toggle"]], String(c.toggle), t => send({ op: "setCoughMode", toggle: t === "true" })),
      list("Mute Option", MUTE_FUNCTIONS.map((t, k) => [k, t.replace("Mute All", "Mute to All")]), c.muteFunction,
        k => send({ op: "setMuteFunction", target: "cough", function: +k }))),
  ];
}

// ------------------------------------------------------------------ Effects

function effects(m) {
  const fx = m.effects;
  const k = fx.knobs;
  const knobSend = throttle((tree, attr, value) => send({ op: "setEffectParam", tree, attr, value }), 60);
  const params = (tree) => {
    const values = fx.params[tree] || {};
    const keys = Object.keys(values).filter(x => /^[A-Z0-9_]+$/.test(x) && !x.endsWith("_KNOB_POSITION") && typeof values[x] === "number");
    if (!keys.length) return null;
    return el("details", { class: "adv" }, el("summary", {}, "Advanced"),
      el("div", { class: "paramgrid" }, keys.map(key => el("label", { class: "param" },
        el("span", { title: key }, key.replace(/^[A-Z]+_/, "").replaceAll("_", " ").toLowerCase()),
        el("input", { type: "number", value: values[key], onchange: e => send({ op: "setEffectParam", tree, attr: key, value: Math.trunc(+e.target.value) }) })))));
  };
  const amount = (label, tree, attr, value, min, max) => vslider(label, value, min, max, x => String(x), x => knobSend(tree, attr, x));
  const onOff = (name, on) => el("button", { class: "toggle" + (on ? " on" : ""), onclick: () => send({ op: "setEffectToggle", name, on: !on }) }, on ? "On" : "Off");
  return [
    group("Preset",
      list("Group", fx.bankNames.map((n, i) => [i, `${i + 1}: ${n}`]), fx.bank, i => send({ op: "setEffectBank", bank: +i }), { wide: true }),
      el("div", { class: "col" }, el("div", { class: "col-head" }, "Effects"), onOff("fx", fx.fx),
        el("p", { class: "muted small" }, "FX turns the effect section on and off, like the FX button on the mixer."))),
    group("Reverb", amount("Amount", "reverbEncoder", "REVERB_KNOB_POSITION", k.reverb, 0, 24), params("reverbEncoder")),
    group("Echo", amount("Amount", "echoEncoder", "DELAY_KNOB_POSITION", k.echo, 0, 24), params("echoEncoder")),
    group("Pitch", amount("Amount", "pitchEncoder", "PITCH_KNOB_POSITION", k.pitch, -24, 24), params("pitchEncoder")),
    group("Gender", amount("Amount", "genderEncoder", "GENDER_KNOB_POSITION", k.gender, -24, 24), params("genderEncoder")),
    group("Megaphone", el("div", { class: "col" }, el("div", { class: "col-head" }, "Megaphone"), onOff("megaphone", fx.megaphone)), params("megaphoneEffect")),
    group("Robot", el("div", { class: "col" }, el("div", { class: "col-head" }, "Robot"), onOff("robot", fx.robot)), params("robotEffect")),
    group("HardTune",
      el("div", { class: "col" }, el("div", { class: "col-head" }, "HardTune"), onOff("hardtune", fx.hardtune)),
      list("HardTune Source", [["ALL", "All"], ["MUSIC", "Music"], ["GAME", "Game"], ["LINEIN", "Line In"], ["SYSTEM", "System"]], fx.hardtuneSource,
        v => send({ op: "setHardtuneSource", source: v })),
      params("hardtuneEffect")),
  ];
}

// ------------------------------------------------------------------ Sampler

function sampler(m) {
  const bank = m.sampler.bank;
  const pads = state.samplerPads?.[bank] || [];
  const p = pads[selPad] || { mode: "Play-Next", order: "Sequential", tracks: [], state: "empty" };
  const names = ["Top Left", "Top Right", "Bottom Left", "Bottom Right"];
  return [
    group("Bank",
      list("Bank", ["A", "B", "C"].map((n, i) => [i, n]), bank, i => send({ op: "setSampleBank", bank: +i })),
      list("Button", names.map((n, i) => [i, n, pads[i]?.tracks.length ? el("span", { class: "muted small" }, ` (${pads[i].tracks.length})`) : null]), selPad,
        i => { selPad = +i; render(); }),
      list("Function", PLAY_MODES, p.mode, v => send({ op: "samplerSetMode", bank, pad: selPad, mode: v, order: p.order })),
      list("Play Order", ["Sequential", "Random"], p.order, v => send({ op: "samplerSetMode", bank, pad: selPad, mode: p.mode, order: v }))),
    group("Sampler",
      el("div", { class: "col wide" },
        el("div", { class: "col-head" }, "Samples"),
        el("div", { class: "vlist" }, p.tracks.length ? p.tracks.map(t => el("div", { class: "file" }, t.split("\\").pop()))
          : el("div", { class: "muted small pad" }, "Empty - hold this pad on the mixer to record, or add a file below.")),
        el("select", { onchange: e => e.target.value && send({ op: "samplerAddTrack", bank, pad: selPad, file: e.target.value }) },
          el("option", { value: "" }, "+ Add a sample..."), library.samples.map(s => el("option", { value: s }, s.split("\\").pop())))),
      el("div", { class: "col" },
        el("div", { class: "col-head" }, "Playback"),
        el("button", { disabled: !p.tracks.length, onclick: () => send({ op: "samplerPreview", bank, pad: selPad }) }, "▶ Play"),
        el("button", { onclick: () => send({ op: "samplerStop" }) }, "■ Stop all"),
        el("button", { class: "danger", disabled: !p.tracks.length, onclick: () => confirm("Remove all samples from this pad?") && send({ op: "samplerClear", bank, pad: selPad }) }, "Clear pad"))),
  ];
}

// ------------------------------------------------------------------ Lighting

function lighting(m) {
  const mini = isMini();
  if (mini && MINI_HIDDEN_TABS.includes(lightTab)) lightTab = "mixer";
  const subs = [["mixer", "Mixer"], ["effects", "Effects"], ["sampler", "Sampler"], ["cough", "Cough/Bleep"], ["global", "Global"]]
    .filter(([k]) => !(mini && MINI_HIDDEN_TABS.includes(k)));
  const tabs = el("div", { class: "subtabs" }, subs.map(([k, t]) =>
    el("button", { class: lightTab === k ? "active" : "", onclick: () => { lightTab = k; localStorage.setItem("lightTab", k); render(); } }, t)));
  const L = m.lighting;
  const offStyle = name => L[name]?.offStyle !== undefined
    ? list("Inactive Option", OFF_STYLES, L[name].offStyle, v => send({ op: "setOffStyle", element: name, value: v })) : null;
  const colourCol = (title, name, slot) => L[name]?.["colour" + slot] !== undefined
    ? el("div", { class: "col" }, el("div", { class: "col-head" }, title), colourPicker(L[name]["colour" + slot], v => setColour(name, slot, v))) : null;
  // One button family with a chooser on the left (like the official sub-pages).
  const family = (title, items, pick, setPick) => {
    const name = items[Math.min(pick, items.length - 1)][0];
    return group(title,
      list(title, items, name, v => setPick(items.findIndex(x => x[0] === v))),
      colourCol("Active", name, 0), colourCol("Inactive", name, 1), offStyle(name));
  };
  let body;
  if (lightTab === "mixer") {
    const i = selLightFader;
    body = [
      group("Faders", list("Channel", m.faders.map((f, k) => [k, `Channel ${k + 1}`]), i, k => { selLightFader = +k; render(); })),
      mini ? null : group("Screen", screenEditor(i), colourCol("Display Colour", "scribble" + (i + 1), 0)),
      group("Fader",
        faderStyle(i, m.faders[i].display),
        colourCol("Top Colour", "FaderMeter" + i, 0), colourCol("Bottom Colour", "FaderMeter" + i, 1)),
      group("Mute Button", colourCol("Active", "mute" + (i + 1), 0), colourCol("Inactive", "mute" + (i + 1), 1), offStyle("mute" + (i + 1))),
    ];
  } else if (lightTab === "effects") {
    body = [
      family("Preset", [0, 1, 2, 3, 4, 5].map(k => ["effects" + (k + 1), `Preset ${k + 1}`]), lighting.fxPick || 0, v => { lighting.fxPick = v; render(); }),
      family("Buttons", [["megaphoneEffect", "Megaphone"], ["robotEffect", "Robot"], ["hardtuneEffect", "HardTune"], ["fxClear", "FX"]],
        lighting.btnPick || 0, v => { lighting.btnPick = v; render(); }),
      (() => {
        const encs = [["reverbEncoder", "Reverb"], ["pitchEncoder", "Pitch"], ["echoEncoder", "Echo"], ["genderEncoder", "Gender"]];
        const name = encs[lighting.encPick || 0][0];
        return group("Encoders", list("Encoder", encs, name, v => { lighting.encPick = encs.findIndex(x => x[0] === v); render(); }),
          colourCol("Colour 1", name, 1), colourCol("Colour 2", name, 0), colourCol("Colour 3", name, 2));
      })(),
    ];
  } else if (lightTab === "sampler") {
    body = [
      family("Bank", [["sampleBankA", "A"], ["sampleBankB", "B"], ["sampleBankC", "C"]], lighting.bankPick || 0, v => { lighting.bankPick = v; render(); }),
      family("Pads", [["sampleTopLeft", "Top Left"], ["sampleTopRight", "Top Right"], ["sampleBottomLeft", "Bottom Left"], ["sampleBottomRight", "Bottom Right"], ["sampleClear", "Clear"]],
        lighting.padPick || 0, v => { lighting.padPick = v; render(); }),
    ];
  } else if (lightTab === "cough") {
    body = [family("Cough / Bleep", [["muteChat", "Cough"], ["swear", "Bleep"]], lighting.coughPick || 0, v => { lighting.coughPick = v; render(); })];
  } else {
    body = [
      group("Global",
        el("div", { class: "col" }, el("div", { class: "col-head" }, "Everything"), colourPicker("FF00FFFF", v => send({ op: "setAllColours", value: v }))),
        colourCol("Logo", "logoX", 0),
        // The Mini has no mode 4 (Ripple); the official app turns it off there.
        list("Animation", mini ? ANIMATIONS.filter(([k]) => k !== 4) : ANIMATIONS, mini && m.animation === 4 ? 5 : m.animation,
          v => send({ op: "setAnimation", mode: +v }))),
    ];
  }
  return [tabs, el("div", { class: "row-groups" }, body)];
}

// Official "Style" column: Gradient and Meter are two independent options.
function faderStyle(i, display) {
  const g = /GRADIENT/.test(display || ""), mt = /METER/.test(display || "");
  const set = (ng, nm) => send({ op: "setFaderDisplay", fader: i, style: ng && nm ? "GRADIENT_METER" : ng ? "GRADIENT" : nm ? "METER" : "TWO COLOR" });
  return el("div", { class: "col" }, el("div", { class: "col-head" }, "Style"),
    el("div", { class: "vlist" },
      el("button", { class: g ? "sel" : "", onclick: () => set(!g, mt) }, "Gradient"),
      el("button", { class: mt ? "sel" : "", onclick: () => set(g, !mt) }, "Meter")));
}

// Fader screen: preview of what the mixer shows, plus "use my own picture".
function screenEditor(i) {
  const sc = state.scribbles || { version: 0, custom: [] };
  const opts = screenEditor.opts[i] || (screenEditor.opts[i] = { dither: true, invert: false, fill: false });
  const file = el("input", { type: "file", accept: "image/*", hidden: true, onchange: async e => {
    const f = e.target.files[0];
    if (!f) return;
    if (f.size > 20 * 1024 * 1024) { showBanner("That picture is over 20 MB."); return; }
    const data = await new Promise(res => { const r = new FileReader(); r.onload = () => res(r.result); r.readAsDataURL(f); });
    screenEditor.last[i] = data;
    await post({ op: "setScribbleImage", fader: i, data, ...opts });
  } });
  const toggle = (key, label, title) => el("label", { class: "check small", title },
    el("input", { type: "checkbox", checked: opts[key], onchange: async e => {
      opts[key] = e.target.checked;
      if (screenEditor.last[i]) await post({ op: "setScribbleImage", fader: i, data: screenEditor.last[i], ...opts });
    } }), label);
  return el("div", { class: "col screen" },
    el("div", { class: "col-head" }, "Preview"),
    el("img", { class: "scribble", alt: `Fader ${i + 1} screen`, src: `/api/scribble/${i}?v=${sc.version}-${encodeURIComponent(state.profile || "")}`,
      onerror: e => { e.target.replaceWith(el("div", { class: "scribble empty small" }, "No image")); } }),
    el("div", { class: "row" },
      el("button", { onclick: () => file.click() }, "Use my picture"),
      sc.custom[i] ? el("button", { onclick: () => { delete screenEditor.last[i]; send({ op: "clearScribbleImage", fader: i }); } }, "Reset") : null,
      file),
    el("div", { class: "row" },
      toggle("dither", "Dither", "Best for photos: shades become dot patterns"),
      toggle("invert", "Invert", "Swap black and white"),
      toggle("fill", "Fill", "Crop to fill the whole screen instead of fitting")));
}
screenEditor.opts = {};
screenEditor.last = {};

// ------------------------------------------------------------------ Routing

function routing(m) {
  const mutedCells = new Set();
  m.faders.forEach(f => {
    if (f.mute === 1 && f.muteFunction > 0) mutedCells.add(f.channel + ":" + ["", "Stream", "Chat", "HP", "LineOut"][f.muteFunction]);
  });
  const outs = [["HP", "Headphones"], ["Stream", "Broadcast Stream Mix"], ["LineOut", "Line Out"], ["Chat", "Chat Mic"]];
  const cell = (i, o) => {
    const disabled = (i.stem === "chat" && o === "Chat") || (i.stem === "sample" && o === "Sampler");
    if (disabled) return el("td", { class: "off" });
    const on = m.routing[i.stem][o];
    return el("td", {}, el("button", {
      class: "cell" + (on ? " on" : "") + (mutedCells.has(i.stem + ":" + o) ? " muted-out" : ""),
      title: on ? "Routed - click to remove" : "Not routed - click to add",
      onclick: () => send({ op: "setRoute", input: i.stem, output: o, on: !on }) }, on ? "✓" : ""));
  };
  const ins = m.routingInputs;
  return group("Routing",
    el("table", { class: "matrix" },
      el("thead", {},
        el("tr", {}, el("th", { colspan: 2 }), el("th", { colspan: ins.length, class: "axis" }, "Inputs")),
        el("tr", {}, el("th", { colspan: 2 }), ins.map(i => el("th", {}, i.name)))),
      el("tbody", {},
        outs.map(([o, name], r) => el("tr", {},
          r === 0 ? el("th", { rowspan: outs.length, class: "axis vert" }, "Outputs") : null,
          el("th", { class: "rowname" }, name), ins.map(i => cell(i, o)))),
        el("tr", { class: "gap" }, el("td", { colspan: ins.length + 2 })),
        el("tr", {}, el("th", { colspan: 2, class: "rowname" }, "Sampler"), ins.map(i => cell(i, "Sampler"))))),
    el("p", { class: "muted small" }, "Dashed outline: currently silenced by a fader's \"mute to\" button."));
}

// ------------------------------------------------------------------ System

function system() {
  const d = state.device;
  return [
    group("System",
      el("div", { class: "tile" }, el("b", {}, "Start with Windows"),
        el("label", { class: "check" }, el("input", { type: "checkbox", checked: state.autostart, onchange: e => send({ op: "setSetting", key: "autostart", value: e.target.checked }) }), "Run in the tray at sign-in")),
      el("div", { class: "tile" }, el("b", {}, "Profile saving"),
        el("label", { class: "check" }, el("input", { type: "checkbox", checked: state.autosave, onchange: e => send({ op: "setSetting", key: "autosave", value: e.target.checked }) }), "Save changes automatically")),
      el("div", { class: "tile" }, el("b", {}, "About this GoXLR"),
        d ? el("div", { class: "small" }, `${d.product}`, el("br"), `Serial ${d.serial || state.mixer?.serial || "-"}`, el("br"), `Firmware ${d.firmware || "-"}`)
          : el("div", { class: "muted small" }, state.status)),
      el("div", { class: "tile" }, el("b", {}, "Closing this window"),
        el("div", { class: "muted small" }, "The mixer keeps working. To stop POV-XLR completely, right-click its tray icon and choose Exit."))),
    hotkeysGroup(),
  ];
}

function hotkeyActions() {
  const acts = [];
  for (const p of library.profiles) acts.push(["profile:" + p, "Load profile: " + p]);
  for (let i = 0; i < 4; i++) acts.push(["mute:" + i, `Toggle fader ${i + 1} mute`]);
  acts.push(["cough", "Toggle cough (mic) mute"]);
  if (!isMini()) {
    for (const fx of ["fx", "megaphone", "robot", "hardtune"]) acts.push([fx, "Toggle " + fx]);
    for (let i = 1; i <= 6; i++) acts.push(["bank:" + i, "Effect preset " + i]);
  }
  const ins = state?.mixer?.routingInputs || [], outs = state?.mixer?.routingOutputs || [];
  for (const i of ins) for (const o of outs) acts.push([`route:toggle:${i.stem}:${o.stem}`, `Toggle ${i.name} → ${o.name}`]);
  return acts;
}

function hotkeysGroup() {
  const hk = state.hotkeys || {};
  const acts = hotkeyActions();
  const label = a => (acts.find(x => x[0] === a) || [a, a])[1];
  let combo = "", action = acts[0]?.[0] || "";
  const capture = el("input", { type: "text", placeholder: "Click, then press keys", readonly: true, style: "width:200px",
    onkeydown: e => {
      e.preventDefault();
      if (["Control", "Shift", "Alt", "Meta"].includes(e.key)) return;
      const parts = [];
      if (e.ctrlKey) parts.push("Ctrl");
      if (e.altKey) parts.push("Alt");
      if (e.shiftKey) parts.push("Shift");
      if (e.metaKey) parts.push("Win");
      let k = e.key.length === 1 ? e.key.toUpperCase() : e.key;
      if (/^[0-9]$/.test(k)) k = "D" + k;
      const map = { ArrowUp: "Up", ArrowDown: "Down", ArrowLeft: "Left", ArrowRight: "Right", " ": "Space" };
      parts.push(map[k] || k);
      combo = parts.join("+");
      e.target.value = combo;
    } });
  const picker = el("select", { onchange: e => (action = e.target.value) }, acts.map(([v, t]) => el("option", { value: v }, t)));
  return group("Hotkeys (work everywhere, even with this window closed)",
    el("div", { class: "col wide" },
      Object.keys(hk).length ? Object.entries(hk).map(([c, a]) => el("div", { class: "row" },
        el("code", { style: "min-width:150px" }, c), el("span", { class: "spacer" }, label(a)),
        el("button", { class: "danger", onclick: () => send({ op: "removeHotkey", combo: c }) }, "Remove")))
        : el("div", { class: "muted small" }, "No hotkeys yet."),
      el("div", { class: "row" }, capture, picker,
        el("button", { onclick: () => combo && send({ op: "setHotkey", combo, action }) }, "Add hotkey"))));
}

connect();
refreshLibrary();
