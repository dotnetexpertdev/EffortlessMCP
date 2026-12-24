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

// Narrows a long list of tools while someone types.
(function () {
  var box = document.querySelector("[data-filter]"); if (!box) return;
  box.addEventListener("input", function () { var words = box.value.toLowerCase().split(/\s+/); document.querySelectorAll("#tools label").forEach(function (l) { var t = l.textContent.toLowerCase(); l.hidden = !words.every(function (w) { return t.indexOf(w) >= 0; }); }); });
  box.addEventListener("keydown", function (e) { if (e.key === "Enter") e.preventDefault(); });
})();
