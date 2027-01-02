// The demonstration journal's article page, drawn from the draft the admin demo holds: it asks for the article in its
// preview token's layer and its address's locale over the demo's BroadcastChannel ("aronia-demo:preview:<the fragment's channel>", not part of
// any protocol), and asks again whenever the admin says a write happened. To the pane that frames it, it speaks the
// preview protocol as a site's bridge would (version 2, PREVIEW_PROTOCOL_VERSION in @aronia-cms/preview, which a plain script can't import): aronia:ready after
// loading, aronia:focus when a region is clicked, and it outlines the region aronia:highlight names. Of the overlay's other
// features it does `browse` (a click opens no field) and `compare` (M24): aronia:outline (the changed fields outlined, solid or dashed), aronia:scrollTo (an
// entry's region, else how far down) and aronia:scroll after the person scrolls (by how far down only), so the compare route
// shows the article as a real site would. Demonstration content only.
(function () {
  "use strict";
  var ENTRY = "0195f3b0-0000-7000-8000-00000000b001";
  var VERSION = 2;
  var hash = new URLSearchParams(location.hash.replace(/^#/, ""));
  var token = hash.get("token") || "demo-shared";
  var adminOrigin = hash.get("admin") || location.origin;
  var path = new URLSearchParams(location.search).get("path") || "/";
  var locale = /^\/nb(\/|$)/.test(path) ? "nb" : "en";
  var framed = window.parent !== window;
  document.documentElement.lang = locale;

  var text = {
    en: { kicker: "Journal · Travel", date: "4 March 2027", footer: "The Journal · Demonstration content", nav: ["Travel", "Food", "Outdoors", "About"] },
    nb: { kicker: "Journal · Reise", date: "4. mars 2027", footer: "The Journal · Demonstrasjonsinnhold", nav: ["Reise", "Mat", "Friluft", "Om oss"] },
  }[locale];
  document.querySelector("[data-kicker]").textContent = text.kicker;
  document.querySelector("[data-date]").textContent = text.date;
  document.querySelector(".site-footer p").textContent = text.footer;
  document.querySelectorAll(".site-header nav a").forEach(function (a, i) { a.textContent = text.nav[i]; });

  // Regions as editable() marks them: entry:locale:path.
  document.querySelectorAll("[data-field]").forEach(function (el) {
    el.setAttribute("data-aronia", ENTRY + ":" + locale + ":" + el.getAttribute("data-field"));
  });

  // ---- Rich text (the document format) to DOM ----
  function marked(node, marks) {
    var out = node;
    (marks || []).forEach(function (mark) {
      var tag = { bold: "strong", italic: "em", underline: "u", strike: "s", code: "code", subscript: "sub", superscript: "sup" }[mark.type];
      var el;
      if (mark.type === "link") {
        el = document.createElement("a");
        var attrs = mark.attrs || {};
        el.href = attrs.kind === "external" && typeof attrs.href === "string" && /^(https?:|mailto:)/i.test(attrs.href) ? attrs.href : "#";
        if (attrs.newTab === true) {
          el.target = "_blank";
          el.rel = "noopener";
        }
      } else if (tag) {
        el = document.createElement(tag);
      } else {
        return;
      }
      el.appendChild(out);
      out = el;
    });
    return out;
  }
  function render(node) {
    if (!node || typeof node !== "object") return document.createDocumentFragment();
    if (node.type === "text") return marked(document.createTextNode(node.text || ""), node.marks);
    if (node.type === "hardBreak") return document.createElement("br");
    var tag = {
      paragraph: "p",
      heading: "h" + Math.min(6, Math.max(2, (node.attrs && node.attrs.level) || 2)),
      bulletList: "ul",
      orderedList: "ol",
      listItem: "li",
      blockquote: "blockquote",
      horizontalRule: "hr",
      codeBlock: "pre",
    }[node.type];
    var el = tag ? document.createElement(tag) : document.createDocumentFragment();
    (node.content || []).forEach(function (child) { el.appendChild(render(child)); });
    return el;
  }

  function show(fields) {
    if (!fields) return;
    var set = function (name, value) {
      var el = document.querySelector('[data-field="' + name + '"]');
      if (el) el.textContent = value;
    };
    set("heading", typeof fields.heading === "string" ? fields.heading : "");
    var summary = document.querySelector('[data-field="summary"]');
    summary.hidden = !(typeof fields.summary === "string" && fields.summary.length > 0);
    set("summary", fields.summary || "");
    set("author", fields.author && fields.author.sys && fields.author.sys.title ? fields.author.sys.title : "");
    var body = document.querySelector('[data-field="body"]');
    body.replaceChildren();
    if (fields.body && Array.isArray(fields.body.content)) fields.body.content.forEach(function (n) { body.appendChild(render(n)); });
    document.title = (fields.heading || "") + " · The Journal";
  }

  // ---- The draft, from the admin demo ----
  if (typeof BroadcastChannel !== "undefined") {
    var channel = new BroadcastChannel("aronia-demo:preview:" + (hash.get("channel") || ""));
    var ask = function () { channel.postMessage({ type: "ask", token: token, locale: locale }); };
    channel.addEventListener("message", function (event) {
      var m = event.data || {};
      if (m.type === "changed") ask();
      else if (m.type === "draft" && m.token === token && m.locale === locale) show(m.fields);
    });
    ask();
  }

  // ---- The preview protocol, to the pane ----
  if (framed) {
    var ready = function (features) {
      window.parent.postMessage({ type: "aronia:ready", version: VERSION, path: path, features: features }, adminOrigin);
    };
    // Comments are the overlay's own code (demo/preview-comments.ts, built beside this page), which says when it is there.
    var comments = document.querySelector("script[data-comments]");
    if (!comments) ready(["compare", "browse"]);
    else {
      document.addEventListener("aronia-demo:comments", function () { ready(["compare", "browse", "comments"]); });
      comments.addEventListener("error", function () { ready(["compare", "browse"]); });
    }
    // Browse: the page is as a visitor has it, and a click opens no field.
    var browsing = false;
    document.addEventListener("click", function (event) {
      if (browsing) return;
      var region = event.target instanceof Element ? event.target.closest("[data-aronia]") : null;
      if (!region) return;
      event.preventDefault();
      var parts = region.getAttribute("data-aronia").split(":");
      window.parent.postMessage({ type: "aronia:focus", version: VERSION, entry: parts[0], locale: parts[1], path: parts.slice(2).join(":") }, adminOrigin);
    });
    // How far down, said only after the person's own gesture, so two frames never echo each other.
    var gesture = 0;
    ["wheel", "touchmove", "keydown", "pointerdown"].forEach(function (name) { window.addEventListener(name, function () { gesture = Date.now(); }, { passive: true }); });
    window.addEventListener("scroll", function () {
      if (Date.now() - gesture > 1000) return;
      var room = Math.max(1, document.documentElement.scrollHeight - window.innerHeight);
      window.parent.postMessage({ type: "aronia:scroll", version: VERSION, anchors: [], ratio: Math.min(1, Math.max(0, window.scrollY / room)) }, adminOrigin);
    }, { passive: true });
    window.addEventListener("message", function (event) {
      if (event.source !== window.parent || event.origin !== adminOrigin) return;
      var m = event.data || {};
      if (m.type === "aronia:browse" && m.version === VERSION) {
        browsing = m.on === true;
        document.documentElement.toggleAttribute("data-browsing", browsing);
        return;
      }
      if (m.type === "aronia:outline" && m.version === VERSION) {
        document.querySelectorAll(".is-outlined").forEach(function (el) { el.classList.remove("is-outlined", "is-dashed"); });
        (Array.isArray(m.entries) ? m.entries : []).forEach(function (o) {
          if (!o || o.entry !== ENTRY) return;
          var fields = Array.isArray(o.paths) ? o.paths.map(function (p) { return String(p).split(/[.[#]/)[0]; }) : null;
          document.querySelectorAll("[data-aronia]").forEach(function (el) {
            if (fields !== null && fields.indexOf(el.getAttribute("data-field")) < 0) return;
            el.classList.add("is-outlined");
            if (m.style === "dashed") el.classList.add("is-dashed");
          });
        });
        return;
      }
      if (m.type === "aronia:scrollTo" && m.version === VERSION) {
        var at = typeof m.entry === "string" ? document.querySelector(".is-outlined") || document.querySelector("[data-aronia]") : null;
        if (at && m.entry === ENTRY) at.scrollIntoView({ block: "start" });
        else if (typeof m.entry !== "string" && typeof m.ratio === "number") window.scrollTo(0, m.ratio * Math.max(0, document.documentElement.scrollHeight - window.innerHeight));
        return;
      }
      if (m.type !== "aronia:highlight" || m.version !== VERSION) return;
      document.querySelectorAll(".is-highlighted").forEach(function (el) { el.classList.remove("is-highlighted"); });
      if (m.entry !== ENTRY || typeof m.path !== "string") return;
      var field = m.path.split(/[.[]/)[0];
      var el = document.querySelector('[data-field="' + field + '"]');
      if (el) el.classList.add("is-highlighted");
    });
  }
})();
