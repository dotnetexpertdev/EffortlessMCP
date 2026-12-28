// Every page works without this file. It moves focus to problems, folds the menu on small screens and remembers a selection across pages.
"use strict";
document.querySelector("[data-focus]")?.focus();
const nav = document.querySelector("[data-nav]");
if (nav && matchMedia("(max-width:48rem)").matches) nav.open = false;
const pick = document.querySelector("[data-pick]");
if (pick) {
  const key = "pick:" + pick.dataset.pick, boxes = [...pick.querySelectorAll("input[type=checkbox][name=pick]")], count = pick.querySelector("[data-count]");
  let kept = {}; try { kept = JSON.parse(sessionStorage.getItem(key)) || {}; } catch { /* start empty */ }
  if (new URLSearchParams(location.search).has("pick")) { kept = {}; for (const i of pick.querySelectorAll("input[name=pick]")) if (i.type === "hidden" || i.checked) kept[i.value.split("|")[0]] = i.value; }
  if (document.querySelector(".notice") && !new URLSearchParams(location.search).has("pick")) kept = {};
  pick.querySelectorAll("input[type=hidden][name=pick]").forEach(i => i.remove());
  const show = () => { count.textContent = Object.keys(kept).length; sessionStorage.setItem(key, JSON.stringify(kept)); };
  for (const b of boxes) { const id = b.value.split("|")[0]; b.checked = id in kept; if (b.checked) kept[id] = b.value; b.addEventListener("change", () => { if (b.checked) kept[id] = b.value; else delete kept[id]; show(); }); }
  pick.querySelector("[data-clear]")?.addEventListener("click", () => sessionStorage.removeItem(key));
  pick.addEventListener("submit", () => { const here = new Set(boxes.map(b => b.value.split("|")[0])); for (const [id, v] of Object.entries(kept)) if (!here.has(id)) { const i = document.createElement("input"); i.type = "hidden"; i.name = "pick"; i.value = v; pick.append(i); } });
  show();
}

// Narrows a long list of tools while someone types, and counts what is ticked.
(function () {
  const list = document.getElementById("tools"); if (!list) return;
  const boxes = [...list.querySelectorAll("input[name=pick]")], find = document.querySelector("[data-filter]"), chosen = document.querySelector("[data-chosen]"), none = document.querySelector("[data-untick]");
  find?.addEventListener("input", () => { const words = find.value.toLowerCase().split(/\s+/); list.querySelectorAll("label.tool").forEach(l => { const t = l.textContent.toLowerCase(); l.hidden = !words.every(w => t.includes(w)); }); });
  find?.addEventListener("keydown", e => { if (e.key === "Enter") e.preventDefault(); });
  const show = () => { const n = boxes.filter(b => b.checked).length; chosen.textContent = n === 0 ? "Nothing ticked yet" : n + " ticked" + (n > 40 ? ". That is a lot: an AI works best with fewer than 40" : ""); none.hidden = n === 0; };
  if (chosen && none) { chosen.hidden = false; none.addEventListener("click", () => { boxes.forEach(b => { b.checked = false; }); show(); }); list.addEventListener("change", show); show(); }
})();

// Shows only the fields that belong to the chosen kind of login.
document.querySelectorAll("form").forEach(form => {
  const parts = form.querySelectorAll("[data-for]"), kinds = form.querySelectorAll("[name=kind]"); if (!parts.length || !kinds.length) return;
  const show = () => { const k = form.querySelector("[name=kind]:checked")?.value ?? form.querySelector("select[name=kind]")?.value ?? ""; parts.forEach(p => { p.hidden = !p.dataset.for.split(" ").includes(k); }); };
  kinds.forEach(k => k.addEventListener("change", show)); show();
});

// Opens the part that a link or a problem points to.
const reveal = id => { const e = id && document.getElementById(id); if (!e) return; for (let d = e; d; d = d.parentElement?.closest("details")) if (d.tagName === "DETAILS") d.open = true; return e; };
document.querySelectorAll("#problems a[href^='#']").forEach(a => { const id = decodeURIComponent(a.getAttribute("href").slice(1)); reveal(id); a.addEventListener("click", e => { const t = reveal(id); if (t) { e.preventDefault(); t.scrollIntoView({ block: "center" }); (t.matches("input,select,textarea,button") ? t : t.querySelector("input,select,textarea"))?.focus(); } }); });
reveal(decodeURIComponent(location.hash.slice(1)));

document.querySelectorAll("[data-copy]").forEach(b => {
  if (!navigator.clipboard) return; b.hidden = false; const word = b.textContent;
  b.addEventListener("click", async () => { try { await navigator.clipboard.writeText(document.getElementById(b.dataset.copy).textContent); b.textContent = "Copied"; } catch { b.textContent = "Select the text and press Ctrl+C"; } setTimeout(() => { b.textContent = word; }, 2500); });
});

// Times are written in UTC by the server. A person thinks in their own time.
(function () {
  const form = /(\d{1,2} [A-Z][a-z]{2} \d{4} \d\d:\d\d:\d\d) UTC/g, walk = document.createTreeWalker(document.getElementById("main") ?? document.body, NodeFilter.SHOW_TEXT), nodes = [];
  while (walk.nextNode()) if (!walk.currentNode.parentElement.closest("pre,code,textarea,script") && walk.currentNode.data.includes(" UTC")) nodes.push(walk.currentNode);
  for (const n of nodes) {
    const was = n.data; n.data = was.replace(form, (all, t) => { const d = new Date(t + " UTC"); if (isNaN(d)) return all; const time = d.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" }), days = Math.round((new Date().setHours(0, 0, 0, 0) - new Date(d).setHours(0, 0, 0, 0)) / 864e5); return days === 0 ? "today at " + time : days === 1 ? "yesterday at " + time : days === -1 ? "tomorrow at " + time : d.toLocaleDateString([], { day: "numeric", month: "short", year: "numeric" }) + " " + time; });
    if (n.data !== was && !n.parentElement.title) n.parentElement.title = was.trim();
  }
})();

// Asks the server every few seconds, only while the page is visible.
const every = (ms, work) => { const go = async () => { if (!document.hidden) try { if (await work() === false) return; } catch { /* EffortlessMCP may be restarting */ } setTimeout(go, ms); }; go(); };
const ask = async url => { const r = await fetch(url, { headers: { Accept: "application/json" } }); if (!r.ok || r.redirected) throw new Error(); return r.json(); };
const badge = document.querySelector("[data-count-waiting]");
if (badge) {
  const shown = document.querySelector("[data-waiting]"), title = document.title, line = document.querySelector("[data-ask]");
  every(4000, async () => { const { waiting } = await ask(badge.dataset.countWaiting); if (shown && waiting !== Number(shown.dataset.waiting)) { location.replace(location.pathname); return false; } badge.textContent = waiting; badge.hidden = waiting === 0; if (line) line.hidden = waiting === 0; document.title = (waiting ? "(" + waiting + ") " : "") + title; });
}
const seen = document.querySelector("[data-seen]");
if (seen) { seen.hidden = false; every(3000, async () => { if (!(await ask(seen.dataset.seen)).seen) return; seen.textContent = "Connected. Your AI application has reached EffortlessMCP."; seen.classList.replace("wait", "yes"); return false; }); }
