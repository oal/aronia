// ../preview/dist/slot.js
var e = "aronia_preview_slot", t = "aronia_slot", n = "aronia_locale";
function r(e) {
	return typeof e == "string" && /^[A-Za-z0-9-]{1,35}$/.test(e);
}
function i(e) {
	return typeof e == "string" && /^[A-Za-z0-9]{8,32}$/.test(e);
}
function a(e) {
	try {
		let t = e.sessionStorage.getItem("aronia:preview");
		if (t === null) return null;
		let n = JSON.parse(t);
		return {
			slot: i(n?.slot) ? n.slot : null,
			secure: n?.secure !== !1,
			locale: r(n?.locale) ? n.locale : null
		};
	} catch {
		return null;
	}
}
function o(t = typeof document > "u" ? void 0 : document) {
	let n = t?.defaultView;
	if (!t || !n) return null;
	let r = a(n);
	if (r === null) return null;
	let i = r.secure ? "; Path=/; Secure; SameSite=None; Partitioned" : "; Path=/; SameSite=Lax";
	try {
		t.cookie = r.slot === null ? `${e}=${i}; Max-Age=0` : `${e}=${r.slot}${i}`;
	} catch {}
	return r.slot;
}
function s(e, r, i, a = null) {
	let o = new URL(e, i);
	return o.searchParams.set(t, r), a !== null && o.searchParams.set(n, a), o.toString();
}
function c(e) {
	let r = e.indexOf("?");
	if (r < 0) return e;
	let i = new URLSearchParams(e.slice(r + 1));
	if (!i.has("aronia_slot") && !i.has("aronia_locale")) return e;
	i.delete(t), i.delete(n);
	let a = i.toString();
	return e.slice(0, r) + (a.length > 0 ? `?${a}` : "");
}
function l(e = typeof document > "u" ? void 0 : document) {
	let t = e?.defaultView;
	if (!t) return;
	let n = a(t), r = n?.slot ?? null, i = r === null ? t.location.href : s(t.location.href, r, void 0, n?.locale ?? null);
	i === t.location.href ? t.location.reload() : t.location.replace(i);
}
var u = /* @__PURE__ */ new WeakMap();
function d(e, t) {
	try {
		let n = new URL(t, e.location.href);
		return n.origin === e.location.origin ? n : null;
	} catch {
		return null;
	}
}
function f(e = typeof document > "u" ? void 0 : document) {
	let r = e?.defaultView;
	if (!e || !r) return () => {};
	let i = a(r), o = i?.slot ?? null;
	if (o === null) return () => {};
	let c = i?.locale ?? null, l = u.get(r);
	if (l) return l.count += 1, p(r, l);
	let f = r.fetch, m = r.Request, h = function(e, t) {
		let n = m !== void 0 && e instanceof m ? e : null, i = n === null ? e instanceof URL ? e.href : String(e) : n.url;
		if (d(r, i) !== null) {
			let i = new Headers(t?.headers ?? n?.headers);
			return i.has("aronia-preview-slot") || i.set("aronia-preview-slot", o), c !== null && !i.has("aronia-preview-locale") && i.set("aronia-preview-locale", c), f.call(r, e, {
				...t,
				headers: i
			});
		}
		return f.call(r, e, t);
	};
	typeof f == "function" && (r.fetch = h);
	let g = (e) => e.button === 0 && !e.metaKey && !e.ctrlKey && !e.shiftKey && !e.altKey, _ = (e) => {
		if (e.defaultPrevented || !g(e)) return;
		let t = e.target?.closest?.("a[href]");
		if (!t || t.hasAttribute("download")) return;
		let n = t.getAttribute("target");
		if (n !== null && n !== "" && n !== "_self") return;
		let i = d(r, t.href);
		i !== null && i.searchParams.get("aronia_slot") !== o && (i.hash.length > 0 && i.pathname === r.location.pathname && i.search === r.location.search || (e.preventDefault(), r.location.assign(s(i, o, void 0, c))));
	}, v = (i) => {
		if (i.defaultPrevented) return;
		let a = i.target;
		if (!a || typeof a.getAttribute != "function") return;
		let l = a.getAttribute("target");
		if (l !== null && l !== "" && l !== "_self") return;
		let u = d(r, a.getAttribute("action") ?? r.location.href);
		if (u !== null) {
			if ((a.getAttribute("method") ?? "get").toLowerCase() === "get") {
				let r = a.querySelector(`input[name="${t}"]`);
				if (r === null && (r = e.createElement("input"), r.type = "hidden", r.name = t, a.appendChild(r)), r.value = o, c !== null) {
					let t = a.querySelector(`input[name="${n}"]`);
					t === null && (t = e.createElement("input"), t.type = "hidden", t.name = n, a.appendChild(t)), t.value = c;
				}
			} else a.setAttribute("action", s(u, o, void 0, c));
		}
	};
	r.addEventListener("click", _), r.addEventListener("submit", v);
	let y = {
		count: 1,
		remove: () => {
			r.fetch === h && (r.fetch = f), r.removeEventListener("click", _), r.removeEventListener("submit", v);
		}
	};
	return u.set(r, y), p(r, y);
}
function p(e, t) {
	let n = !1;
	return () => {
		n || (n = !0, --t.count, t.count === 0 && (t.remove(), u.delete(e)));
	};
}
// ../preview/dist/editable.js
function m(e) {
	if (!e) return null;
	let t = e.indexOf(":"), n = t < 0 ? -1 : e.indexOf(":", t + 1);
	return t <= 0 || n <= t + 1 || n === e.length - 1 ? null : {
		entry: e.slice(0, t),
		locale: e.slice(t + 1, n),
		path: e.slice(n + 1)
	};
}
// ../preview/dist/stega.js
var h = "⁤";
function g(e) {
	switch (e) {
		case "​": return 0;
		case "‌": return 1;
		case "‍": return 2;
		case "⁠": return 3;
		default: return -1;
	}
}
new TextEncoder();
var _ = new TextDecoder("utf-8", {
	fatal: !0,
	ignoreBOM: !0
});
function v(e) {
	if (e.length === 0 || e.length % 4 != 0) return null;
	let t = new Uint8Array(e.length / 4);
	for (let n = 0; n < t.length; n++) {
		let r = 0;
		for (let t = 0; t < 4; t++) r = r << 2 | g(e[n * 4 + t]);
		t[n] = r;
	}
	let n;
	try {
		n = _.decode(t);
	} catch {
		return null;
	}
	return m(n) ? n : null;
}
function y(e) {
	let t = [], n = "", r = 0, i = 0;
	for (; i < e.length;) {
		let a = e[i];
		if (a !== h) {
			n += a, i++;
			continue;
		}
		let o = i + 1;
		for (; o < e.length && g(e[o]) >= 0;) o++;
		let s = o < e.length && e[o] === h, c = s ? v(e.slice(i + 1, o)) : null;
		i = s ? o + 1 : o, c !== null && (t.push({
			text: n,
			address: c,
			start: r,
			end: i
		}), n = "", r = i);
	}
	return n.length > 0 && t.push({
		text: n,
		address: null,
		start: r,
		end: e.length
	}), t;
}
function b(e) {
	if (!e.includes(h)) return e;
	let t = "", n = 0;
	for (; n < e.length;) {
		let r = e[n];
		if (r !== h) t += r, n++;
		else {
			for (n++; n < e.length && g(e[n]) >= 0;) n++;
			n < e.length && e[n] === h && n++;
		}
	}
	return t;
}
function x(e) {
	if (typeof e == "string") return b(e);
	if (Array.isArray(e)) return e.map((e) => x(e));
	if (typeof e == "object" && e && Object.getPrototypeOf(e) === Object.prototype) {
		let t = {};
		for (let [n, r] of Object.entries(e)) t[n] = x(r);
		return t;
	}
	return e;
}
function S(e) {
	return typeof e == "string" && e.includes(h);
}
// ../preview/dist/marks.js
var ee = [
	"alt",
	"title",
	"aria-label"
], te = 4, C = /* @__PURE__ */ new Set([
	"A",
	"ABBR",
	"B",
	"CITE",
	"CODE",
	"DEL",
	"EM",
	"I",
	"INS",
	"KBD",
	"MARK",
	"S",
	"SMALL",
	"STRONG",
	"SUB",
	"SUP",
	"U"
]), w = /* @__PURE__ */ new Set([
	"BLOCKQUOTE",
	"DD",
	"DT",
	"FIGCAPTION",
	"H1",
	"H2",
	"H3",
	"H4",
	"H5",
	"H6",
	"LI",
	"P",
	"TD",
	"TH"
]);
function T(e) {
	for (let t = e.firstChild; t !== null; t = t.nextSibling) if (t.nodeType === 1 || t.nodeType === 3 && t.data.trim().length > 0) return t;
	return null;
}
function E(e) {
	let t = y(e)[0];
	return t !== void 0 && t.address !== null && t.text.trim().length === 0 && m(t.address) !== null;
}
function D(e) {
	let t = e.parentElement;
	if (t === null || !C.has(t.tagName) || !E(e.data)) return t;
	let n = e;
	for (let e = 0; e < 8 && t !== null && C.has(t.tagName) && T(t) === n; e++) {
		let e = t.parentElement;
		if (e === null || T(e) !== t) break;
		if (w.has(e.tagName)) return e;
		if (!C.has(e.tagName)) break;
		n = t, t = e;
	}
	return e.parentElement;
}
var O = /^[\u200b\u200c\u200d\u2060]+(?:\u2064|$)/;
function k(e) {
	return x(e.replace(O, ""));
}
function ne(e) {
	return S(e) || O.test(e);
}
function A(e, t, n) {
	let r = t < e.left ? e.left - t : t > e.right ? t - e.right : 0, i = n < e.top ? e.top - n : n > e.bottom ? n - e.bottom : 0;
	return Math.hypot(r, i);
}
var re = class {
	doc;
	ignored;
	regions = /* @__PURE__ */ new WeakMap();
	elements = /* @__PURE__ */ new Set();
	constructor(e, t) {
		this.doc = e, this.ignored = t;
	}
	scan(e) {
		if (this.ignored(e)) return;
		if (e.nodeType === 3) {
			this.readText(e);
			return;
		}
		if (e.nodeType !== 1 && e.nodeType !== 9 && e.nodeType !== 11) return;
		e.nodeType === 1 && this.readAttributes(e);
		let t = this.doc.createTreeWalker(e, te);
		for (let e = t.nextNode(); e !== null; e = t.nextNode()) this.ignored(e) || this.readText(e);
		if (e.nodeType === 1 || e.nodeType === 9 || e.nodeType === 11) {
			let t = ee.map((e) => `[${e}]`).join(",");
			for (let n of e.querySelectorAll(t)) this.ignored(n) || this.readAttributes(n);
		}
	}
	get found() {
		return this.elements.size > 0;
	}
	update(e) {
		let t = !1;
		for (let n of e) if (n.type === "childList" && n.removedNodes.length > 0 && (t = !0), !this.ignored(n.target)) {
			if (n.type === "characterData") this.readText(n.target);
			else if (n.type === "attributes") this.readAttributes(n.target);
			else for (let e of n.addedNodes) this.scan(e);
		}
		t && this.prune();
	}
	prune() {
		for (let e of this.elements) e.isConnected || this.elements.delete(e);
	}
	entries(e) {
		let t = this.regions.get(e);
		return t || (t = /* @__PURE__ */ new Map(), this.regions.set(e, t)), t;
	}
	readText(e) {
		let t = D(e);
		if (!t) return;
		let n = e.data;
		if (!S(n)) {
			this.regions.get(t)?.delete(e);
			return;
		}
		let r = [], i = E(n);
		for (let a of y(n)) {
			let n = a.address === null ? null : m(a.address);
			n && r.push({
				element: t,
				ref: n,
				node: e,
				start: a.start,
				end: a.end,
				...i && r.length === 0 ? { opens: !0 } : {}
			});
		}
		this.store(t, e, r);
	}
	readAttributes(e) {
		for (let t of ee) {
			let n = e.getAttribute(t), r = [];
			if (S(n)) for (let t of y(n)) {
				let n = t.address === null ? null : m(t.address);
				n && r.push({
					element: e,
					ref: n,
					node: null,
					start: 0,
					end: 0
				});
			}
			(r.length > 0 || this.regions.get(e)?.has(`attr:${t}`)) && this.store(e, `attr:${t}`, r);
		}
	}
	store(e, t, n) {
		let r = this.entries(e);
		n.length === 0 ? r.delete(t) : (r.set(t, n), this.elements.add(e));
	}
	regionsOf(e) {
		let t = this.regions.get(e);
		if (!t) return [];
		let n = [];
		for (let [r, i] of t) typeof r != "string" && (!r.isConnected || D(r) !== e) ? t.delete(r) : n.push(...i);
		return n;
	}
	all() {
		let e = [];
		for (let t of this.elements) t.isConnected ? e.push(...this.regionsOf(t)) : this.elements.delete(t);
		return e;
	}
	boxes(e) {
		if (!(e.node === null || e.opens === !0 || this.regionsOf(e.element).length <= 1) && e.node !== null) {
			let t = this.doc.createRange();
			t.setStart(e.node, e.start), t.setEnd(e.node, Math.min(e.end, e.node.data.length));
			let n = [...t.getClientRects()].filter((e) => e.width > 0 || e.height > 0);
			if (n.length > 0) return n;
		}
		return [e.element.getBoundingClientRect()];
	}
	at(e, t, n) {
		for (let r = e; r !== null; r = r.parentElement) {
			let e = this.regionsOf(r);
			if (e.length === 0) continue;
			if (e.length === 1) return e[0];
			let i = null, a = 1e400;
			for (let r of e) for (let e of this.boxes(r)) {
				let o = A(e, t, n);
				(o < a || o === a && i?.opens === !0 && r.opens !== !0) && (i = r, a = o);
			}
			return i ?? e[0];
		}
		return null;
	}
}, j = "⁤";
function ie(e, t) {
	if (typeof e != "object" || !e) return null;
	let n = e;
	if (n.type !== "aronia:fields" || n.version !== t || typeof n.entry != "string" || n.entry.length === 0 || n.locale !== null && typeof n.locale != "string" || !Array.isArray(n.editable)) return null;
	let r = [];
	for (let e of n.editable) {
		if (typeof e != "object" || !e) continue;
		let t = e;
		typeof t.path == "string" && t.path.length > 0 && r.push({
			path: t.path,
			label: typeof t.label == "string" ? t.label : t.path,
			multiLine: t.multiLine === !0
		});
	}
	let i = {};
	if (typeof n.messages == "object" && n.messages !== null) for (let e of [
		"start",
		"startMultiLine",
		"commit",
		"cancel",
		"linkHint"
	]) {
		let t = n.messages[e];
		typeof t == "string" && (i[e] = t);
	}
	return {
		type: "aronia:fields",
		version: t,
		entry: n.entry,
		locale: n.locale,
		editable: r,
		messages: i
	};
}
function M(e) {
	return [...e.childNodes].filter((e) => e.nodeType === 1 || e.nodeType === 3 && e.data.trim().length > 0);
}
function ae(e) {
	let t = y(e.data);
	return t.length > 0 && t[0].address !== null && t.slice(1).every((e) => e.address === null && e.text.trim().length === 0);
}
function oe(e, t, n) {
	if (e === null || n === null) return null;
	let r = null, i = null, a = null, o = typeof e.closest == "function" ? e.closest("[data-aronia]") : null;
	if (o) {
		a = m(o.getAttribute("data-aronia"));
		let e = M(o), t = e.length === 1 && e[0].nodeType === 3 ? e[0] : null;
		a && t && (!S(t.data) || ae(t) && y(t.data)[0].address === o.getAttribute("data-aronia")) && (r = o, i = t);
	} else if (t?.node && t.element === t.node.parentElement && ae(t.node)) {
		let e = M(t.element);
		e.length === 1 && e[0] === t.node && (r = t.element, i = t.node, a = t.ref);
	}
	if (r === null || i === null || a === null) return null;
	let s = se(n, a);
	return s ? {
		element: r,
		node: i,
		ref: a,
		field: s
	} : null;
}
function se(e, t) {
	return t.entry !== e.entry || e.locale !== null && t.locale !== e.locale ? null : e.editable.find((e) => e.path === t.path) ?? null;
}
function N(e, t) {
	let n = "", r = (t) => {
		for (let i = t.firstChild; i !== null; i = i.nextSibling) if (i.nodeType === 3) n += i.data;
		else if (i.nodeType === 1) {
			let t = i.tagName;
			t === "BR" ? i !== e.lastChild && (n += "\n") : ((t === "DIV" || t === "P") && n.length > 0 && !n.endsWith("\n") && (n += "\n"), r(i));
		}
	};
	r(e);
	let i = k(n);
	return t ? i : i.replace(/ /g, " ");
}
var ce = [
	"contenteditable",
	"role",
	"aria-label",
	"aria-multiline",
	"data-aronia-editing",
	"spellcheck"
];
function P(e, t) {
	return e.replace(/\{label\}/g, t);
}
var le = class {
	options;
	element;
	node;
	children;
	attributes = /* @__PURE__ */ new Map();
	lead;
	trail;
	mark;
	after;
	startValue;
	last;
	ended = !1;
	nbsp;
	listeners = [];
	constructor(e) {
		this.options = e;
		let { target: t } = e;
		this.element = t.element, this.node = t.node, this.children = [...this.element.childNodes];
		let n = this.node.data, r = n, i = "", a = "", o = y(n)[0];
		if (o && o.address !== null) {
			let e = n.lastIndexOf(j, o.end - 2);
			r = n.slice(0, e), i = n.slice(e, o.end), a = n.slice(o.end);
		}
		this.lead = /^\s*/.exec(r)[0], this.trail = r.length > this.lead.length ? /\s*$/.exec(r)[0] : "", this.startValue = r.slice(this.lead.length, r.length - this.trail.length), this.mark = i, this.after = a, this.last = this.startValue, this.nbsp = this.startValue.includes("\xA0");
	}
	get multiLine() {
		return this.options.target.field.multiLine;
	}
	start() {
		let { element: e, node: t, options: n } = this, { doc: r, target: i, messages: a } = n;
		for (let t of ce) this.attributes.set(t, e.getAttribute(t));
		e.replaceChildren(t), t.data = this.startValue, e.setAttribute("contenteditable", "plaintext-only"), e.contentEditable !== "plaintext-only" && e.setAttribute("contenteditable", "true"), e.setAttribute("role", "textbox"), e.setAttribute("aria-label", i.field.label), this.multiLine ? e.setAttribute("aria-multiline", "true") : e.removeAttribute("aria-multiline"), e.setAttribute("data-aronia-editing", ""), this.on("keydown", (e) => this.onKey(e)), this.on("input", () => this.onInput()), this.on("paste", (e) => this.onPaste(e)), this.on("drop", (e) => e.preventDefault()), this.on("beforeinput", (e) => this.onBeforeInput(e)), this.on("focusout", () => this.end("commit")), e.focus({ preventScroll: !0 }), this.placeCaret(r), n.post("start", this.startValue);
		let o = this.multiLine ? a.startMultiLine ?? a.start : a.start;
		n.announce(P(o ?? (this.multiLine ? "Editing {label}. Ctrl+Enter saves, Escape cancels." : "Editing {label}. Enter saves, Escape cancels."), i.field.label));
	}
	on(e, t) {
		this.element.addEventListener(e, t), this.listeners.push([e, t]);
	}
	placeCaret(e) {
		let t = e.getSelection?.();
		if (!t) return;
		let n = e.createRange(), r = this.options.point, i = r ? ue(e, r.x, r.y) : null;
		i && i.node === this.node ? n.setStart(this.node, Math.min(i.offset, this.node.data.length)) : n.setStart(this.node, this.node.data.length), n.collapse(!0), t.removeAllRanges(), t.addRange(n);
	}
	onKey(e) {
		e.stopPropagation(), e.key === "Escape" ? (e.preventDefault(), this.end("cancel")) : e.key === "Enter" && !e.isComposing && (!this.multiLine || e.ctrlKey || e.metaKey) && (e.preventDefault(), this.end("commit"));
	}
	onBeforeInput(e) {
		let t = e.inputType ?? "";
		(t.startsWith("format") || !this.multiLine && (t === "insertParagraph" || t === "insertLineBreak")) && e.preventDefault();
	}
	onInput() {
		if (this.ended) return;
		let e = N(this.element, this.nbsp);
		e !== this.last && (this.last = e, this.options.post("input", e));
	}
	onPaste(e) {
		e.preventDefault();
		let t = k(e.clipboardData?.getData("text/plain") ?? "");
		if (t = this.multiLine ? t.replace(/\r\n?/g, "\n") : t.replace(/\s*[\r\n]+\s*/g, " "), t.length === 0) return;
		let n = this.options.doc, r = n, i = !1;
		try {
			i = typeof r.execCommand == "function" && r.execCommand("insertText", !1, t);
		} catch {
			i = !1;
		}
		if (!i) {
			let e = n.getSelection?.();
			if (e && e.rangeCount > 0 && this.element.contains(e.getRangeAt(0).startContainer)) {
				let r = e.getRangeAt(0);
				r.deleteContents();
				let i = n.createTextNode(t);
				r.insertNode(i), r.setStartAfter(i), r.collapse(!0), e.removeAllRanges(), e.addRange(r);
			} else this.element.append(t);
			this.onInput();
		}
	}
	end(e) {
		if (this.ended) return;
		let t = e === "cancel" ? this.startValue : N(this.element, this.nbsp);
		this.last = t, this.ended = !0;
		for (let [e, t] of this.listeners) this.element.removeEventListener(e, t);
		let { element: n, node: r } = this, i = n.ownerDocument.activeElement === n;
		n.replaceChildren(...this.children), r.data = this.lead + t + this.trail + (t.length > 0 ? this.mark : "") + this.after;
		for (let [e, t] of this.attributes) t === null ? n.removeAttribute(e) : n.setAttribute(e, t);
		i && n.blur(), this.options.post(e, t);
		let { messages: a, target: o } = this.options;
		this.options.announce(P((e === "commit" ? a.commit : a.cancel) ?? (e === "commit" ? "{label} changed." : "Edit cancelled."), o.field.label)), this.options.onEnd({
			phase: e,
			value: t,
			node: r,
			lead: this.lead,
			trail: this.trail
		});
	}
};
function ue(e, t, n) {
	let r = e;
	try {
		if (typeof r.caretPositionFromPoint == "function") {
			let e = r.caretPositionFromPoint(t, n);
			return e ? {
				node: e.offsetNode,
				offset: e.offset
			} : null;
		}
		if (typeof r.caretRangeFromPoint == "function") {
			let e = r.caretRangeFromPoint(t, n);
			return e ? {
				node: e.startContainer,
				offset: e.startOffset
			} : null;
		}
	} catch {}
	return null;
}
// ../preview/dist/patch.js
var de = "⁤", F = 64, fe = class {
	nodes = /* @__PURE__ */ new WeakMap();
	values = /* @__PURE__ */ new Map();
	remember(e, ...t) {
		let n = this.values.get(e) ?? [];
		for (let e of t) {
			let t = n.indexOf(e);
			t >= 0 && n.splice(t, 1), n.push(e);
		}
		n.length > F && n.splice(0, n.length - F), this.values.set(e, n);
	}
	had(e, t) {
		return this.values.get(e)?.includes(t) ?? !1;
	}
	take(e, t, n, r) {
		this.nodes.set(e, {
			address: t,
			lead: n,
			trail: r
		});
	}
};
function pe(e, t, n) {
	return `${e}:${t ?? "*"}:${n}`;
}
function I(e, t) {
	if (e.trim() !== t.trim()) return null;
	if (e.trim().length === 0) return {
		lead: e.slice(0, Math.max(0, e.length - t.length)),
		trail: ""
	};
	let n = /^\s*/.exec(e)[0].length, r = /\s*$/.exec(e)[0].length, i = /^\s*/.exec(t)[0].length, a = /\s*$/.exec(t)[0].length;
	return {
		lead: e.slice(0, Math.max(0, n - i)),
		trail: e.slice(e.length - Math.max(0, r - a))
	};
}
function L(e, t) {
	return e !== null && e.entry === t.entry && e.path === t.path && (t.locale === null || e.locale === t.locale);
}
function R(e, t, n, r, i) {
	if (n?.address === r) {
		let a = e.startsWith(n.lead) && e.endsWith(n.trail) && e.length >= n.lead.length + n.trail.length, o = a ? n.lead : /^\s*/.exec(e)[0], s = a ? n.trail : e.length > o.length ? /\s*$/.exec(e)[0] : "", c = e.slice(o.length, e.length - s.length);
		if (c === t.previous || i.had(r, c)) return {
			lead: o,
			trail: s
		};
	}
	return I(e, t.previous);
}
function z(e, t, n, r, i) {
	let a = e.data, o = y(a), s = o.filter((e) => e.address !== null);
	if (s.length !== 1 || !L(m(s[0].address), t) || o[0] !== s[0] || o.slice(1).some((e) => e.text.trim().length > 0)) return null;
	let c = s[0], l = a.lastIndexOf(de, c.end - 2);
	if (l < c.start) return null;
	let u = R(x(a.slice(c.start, l)), t, n, r, i);
	return u === null ? null : {
		data: u.lead + t.value + u.trail + a.slice(l),
		...u
	};
}
function me(e, t, n, r, i = () => !1) {
	let a = pe(n.entry, n.locale, n.path);
	r.remember(a, n.previous);
	let o = 0, s = (e, t, n) => {
		r.take(e, a, n.lead, n.trail), e.data !== t && (e.data = t, o++);
	}, c = /* @__PURE__ */ new Set();
	for (let e of t.all()) {
		let t = e.node;
		if (t === null || c.has(t) || !L(e.ref, n) || i(t)) continue;
		c.add(t);
		let o = z(t, n, r.nodes.get(t), a, r);
		o !== null && s(t, o.data, o);
	}
	for (let t of e.querySelectorAll("[data-aronia]")) {
		if (!L(m(t.getAttribute("data-aronia")), n) || t.childNodes.length !== 1) continue;
		let e = t.firstChild;
		if (e.nodeType !== 3 || S(e.data) || i(e)) continue;
		let o = R(e.data, n, r.nodes.get(e), a, r);
		o !== null && s(e, o.lead + n.value + o.trail, o);
	}
	return r.remember(a, n.value), o;
}
// ../preview/dist/bridge.js
function B(e) {
	let t = e.EventSource ?? globalThis.EventSource;
	if (!t) return () => {};
	let n = e.document ?? (typeof document > "u" ? void 0 : document), r = n ? U(n) : null, i = o(n), a = f(n), s = e.streamUrl ?? "/__aronia/preview/stream", c = new t(i === null ? s : `${s}${s.includes("?") ? "&" : "?"}slot=${i}`, { withCredentials: !0 }), u, d = e.debounceMs ?? 150, p = (t) => {
		clearTimeout(u), u = setTimeout(() => {
			r && r.count > 0 ? r.pending = !0 : e.refresh();
		}, t);
	};
	c.addEventListener("change", () => p(d));
	let m = () => p(Math.max(d, V));
	return r?.listeners.add(m), c.addEventListener("expired", () => {
		c.close(), (e.onExpired ?? (() => l(n)))();
	}), () => {
		clearTimeout(u), r?.listeners.delete(m), c.close(), a();
	};
}
var V = 400, H = /* @__PURE__ */ new WeakMap();
function U(e) {
	let t = H.get(e);
	return t || (t = {
		count: 0,
		pending: !1,
		listeners: /* @__PURE__ */ new Set()
	}, H.set(e, t)), t;
}
function he(e) {
	let t = U(e);
	t.count++;
	let n = !1;
	return () => {
		if (!n && (n = !0, t.count--, t.count === 0 && t.pending)) {
			t.pending = !1;
			for (let e of t.listeners) e();
		}
	};
}
var ge = [
	"stega",
	"patch",
	"edit"
];
function _e(e, t) {
	return e === t || e.startsWith(`${t}.`) || e.startsWith(`${t}[`);
}
function ve(e) {
	if (typeof e != "object" || !e) return null;
	let t = e;
	return t.type !== "aronia:highlight" || t.version !== 2 || t.entry !== null && typeof t.entry != "string" || t.path !== void 0 && typeof t.path != "string" ? null : {
		type: "aronia:highlight",
		version: 2,
		entry: t.entry,
		...typeof t.path == "string" ? { path: t.path } : {}
	};
}
function ye(e) {
	if (typeof e != "object" || !e) return null;
	let t = e;
	if (t.type !== "aronia:patch" || t.version !== 2) return null;
	let { entry: n, locale: r, path: i, value: a, previous: o } = t;
	return typeof n != "string" || r !== null && typeof r != "string" || typeof i != "string" || typeof a != "string" || typeof o != "string" || n.length === 0 || i.length === 0 ? null : {
		type: "aronia:patch",
		version: 2,
		entry: n,
		locale: r,
		path: i,
		value: a,
		previous: o
	};
}
var be = "@layer aronia{\nhtml[data-aronia-overlay] [data-aronia]{cursor:pointer;outline:var(--aronia-region-width,2px) var(--aronia-region-style,solid) transparent;outline-offset:var(--aronia-region-offset,4px)}\nhtml[data-aronia-overlay][data-aronia-settled] [data-aronia]{transition:outline-color var(--aronia-region-fade-out,.25s) ease-out}\nhtml[data-aronia-overlay] [data-aronia]:is(:hover:not(:has([data-aronia]:hover)),:focus-visible){outline-color:var(--aronia-region-color,#2563eb);transition-duration:var(--aronia-region-fade-in,.12s);transition-delay:var(--aronia-region-delay,80ms)}\nhtml[data-aronia-overlay] [data-aronia]:has([data-aronia]):hover:not(:has([data-aronia]:hover)){outline-color:color-mix(in srgb,var(--aronia-region-color,#2563eb) var(--aronia-region-group-strength,40%),transparent)}\nhtml[data-aronia-overlay][data-aronia-link-hover] [data-aronia]:hover:not(:has([data-aronia]:hover)){outline-color:transparent}\n@media (prefers-reduced-motion:reduce){html[data-aronia-overlay] [data-aronia]{transition:none!important}}\n[data-aronia].aronia-highlight{outline:calc(var(--aronia-region-width,2px) + 1px) solid var(--aronia-region-color,#2563eb);outline-offset:var(--aronia-region-offset,4px);background-color:var(--aronia-highlight-fill,color-mix(in srgb,var(--aronia-region-color,#2563eb) 10%,transparent))}\n#aronia-regions{position:absolute;top:0;left:0;width:0;height:0;overflow:visible;z-index:2147483646;pointer-events:none}\n#aronia-regions>div{position:absolute;box-sizing:border-box;pointer-events:none;border-radius:1px;outline:var(--aronia-region-width,2px) var(--aronia-region-style,solid) var(--aronia-region-color,#2563eb);outline-offset:var(--aronia-region-offset,4px)}\n#aronia-regions>.aronia-mark-hover{opacity:0}\nhtml[data-aronia-settled] #aronia-regions>.aronia-mark-hover{transition:opacity var(--aronia-region-fade-out,.25s) ease-out}\n#aronia-regions>.aronia-mark-hover[data-on]{opacity:1;transition-duration:var(--aronia-region-fade-in,.12s);transition-delay:var(--aronia-region-delay,80ms)}\n#aronia-regions>.aronia-mark-highlight{outline-width:calc(var(--aronia-region-width,2px) + 1px);background-color:var(--aronia-highlight-fill,color-mix(in srgb,var(--aronia-region-color,#2563eb) 10%,transparent))}\nhtml[data-aronia-overlay][data-aronia-mark-hover],html[data-aronia-overlay][data-aronia-mark-hover] *{cursor:pointer}\nhtml[data-aronia-overlay] [data-aronia-editing],html[data-aronia-overlay] [data-aronia-editing] *{cursor:text}\n[data-aronia-editing]{outline:calc(var(--aronia-region-width,2px) + 1px) solid var(--aronia-region-color,#2563eb)!important;outline-offset:var(--aronia-region-offset,4px);background-color:var(--aronia-highlight-fill,color-mix(in srgb,var(--aronia-region-color,#2563eb) 10%,transparent))}\n#aronia-regions>.aronia-link-hint{outline:none;border-radius:4px;padding:.2em .5em;background:#111;color:#fff;font:12px/1.3 system-ui,sans-serif;white-space:nowrap;box-shadow:0 1px 4px rgba(0,0,0,.3);opacity:0}\n#aronia-regions>.aronia-link-hint[data-on]{opacity:1;transition:opacity var(--aronia-region-fade-in,.12s) var(--aronia-region-delay,80ms)}\n#aronia-live{position:absolute;width:1px;height:1px;margin:-1px;padding:0;overflow:hidden;clip:rect(0 0 0 0);white-space:nowrap;border:0}\n@media (prefers-reduced-motion:reduce){#aronia-regions>div{transition:none!important}}\n#aronia-preview-badge{position:fixed;z-index:2147483647;right:12px;bottom:12px;display:flex;gap:.6em;align-items:center;\npadding:.45em .8em;border-radius:999px;background:#111;color:#fff;font:13px/1.3 system-ui,sans-serif;box-shadow:0 2px 8px rgba(0,0,0,.3)}\n#aronia-preview-badge a{color:#8ab4f8!important}\n}";
function xe(e) {
	let t = [];
	return e.shared && t.push("shared drafts"), e.changesets.length > 0 && t.push(`${e.changesets.length} changeset${e.changesets.length === 1 ? "" : "s"}`), t.length > 0 ? t.join(" + ") : "published content";
}
function W(e) {
	let t = e.document ?? document, n = t.defaultView ?? window, r = o(t), i = f(t), a = () => void o(t), s = t.createElement("style");
	s.textContent = be, t.head.appendChild(s);
	let l = t.createElement("div");
	l.id = "aronia-preview-badge", l.setAttribute("data-aronia-ui", ""), l.setAttribute("role", "status");
	let u = t.createElement("span"), d = e.session.expiresAt ? ` · until ${new Date(e.session.expiresAt).toLocaleTimeString([], {
		hour: "2-digit",
		minute: "2-digit"
	})}` : "";
	u.textContent = `Preview · ${xe(e.session)}${d}`;
	let p = t.createElement("a"), h = () => `${e.exitUrl ?? "/__aronia/preview/exit"}?path=${encodeURIComponent(c(n.location.pathname + n.location.search))}${r === null ? "" : `&slot=${r}`}`;
	p.href = h(), p.textContent = "Exit", l.append(u, p), t.body.appendChild(l);
	let g = t.createElement("div");
	g.id = "aronia-regions", g.setAttribute("data-aronia-ui", ""), g.setAttribute("aria-hidden", "true");
	let _ = t.createElement("div");
	_.className = "aronia-mark-hover", g.appendChild(_);
	let v = t.createElement("div");
	v.className = "aronia-link-hint", g.appendChild(v), t.body.appendChild(g);
	let y = (e) => (e.nodeType === 1 ? e : e.parentElement)?.closest?.("[data-aronia-ui],script,style,noscript,template") != null, b = new re(t, y);
	b.scan(t.body);
	let x = (e) => {
		let t = e.target;
		return !t || typeof t.closest != "function" || t.closest("[data-aronia]") || y(t) ? null : b.at(t, e.clientX, e.clientY);
	}, S = (e) => {
		let t = e, n = t && typeof t.nodeType == "number" ? t.nodeType === 1 ? t : t.parentElement : null;
		return !n || typeof n.closest != "function" || y(n) ? null : n.closest("a[href]");
	}, te = (e) => {
		let t = e.closest?.("[data-aronia]");
		if (t) return m(t.getAttribute("data-aronia"));
		let n = e.getBoundingClientRect();
		return b.at(e, n.left + n.width / 2, n.top + n.height / 2)?.ref ?? null;
	}, C = (e, t) => {
		let r = Math.min(...t.map((e) => e.left)), i = Math.min(...t.map((e) => e.top)), a = Math.max(...t.map((e) => e.right)), o = Math.max(...t.map((e) => e.bottom));
		e.style.left = `${r + n.scrollX}px`, e.style.top = `${i + n.scrollY}px`, e.style.width = `${a - r}px`, e.style.height = `${o - i}px`;
	}, w = null, T = null, E = null, D = !1, O = () => {
		let e = T !== null && T.isConnected && L.hasAttribute("data-aronia-overlay");
		if (e) {
			let e = [...T.getClientRects()], t = e[e.length - 1] ?? T.getBoundingClientRect();
			v.textContent = U?.messages?.linkHint ?? "Alt-click to open its field";
			let r = v.offsetWidth, i = L.clientWidth - 4, a = t.right + 8 + r <= i;
			v.style.left = `${(a ? t.right + 8 : Math.max(4, Math.min(t.left, i - r))) + n.scrollX}px`, v.style.top = `${(a ? t.top + (t.height - v.offsetHeight) / 2 : t.bottom + 4) + n.scrollY}px`;
		}
		v.toggleAttribute("data-on", e);
	}, A = () => {
		let e = w !== null && w.element.isConnected && L.hasAttribute("data-aronia-overlay");
		e && C(_, b.boxes(w)), _.toggleAttribute("data-on", e), L.toggleAttribute("data-aronia-mark-hover", e);
	}, j = (e, t) => {
		E = e;
		let n = I && !t && W === null ? S(e.target) : null, r = n !== null && (n.closest("[data-aronia]") !== null || x(e) !== null || b.at(n, e.clientX, e.clientY) !== null);
		L.toggleAttribute("data-aronia-link-hover", n !== null);
		let i = r ? n : null;
		i !== T && (T = i, O());
		let a = n === null ? x(e) : null;
		a !== w && (w = a, A());
	}, M = (e) => {
		D = e.altKey, j(e, e.altKey);
	}, ae = () => {
		if (E === null) return;
		let e = typeof t.elementFromPoint == "function" ? t.elementFromPoint(E.clientX, E.clientY) : null;
		e === null ? T !== null && !T.isConnected && (T = null, L.removeAttribute("data-aronia-link-hover"), O()) : j({
			target: e,
			clientX: E.clientX,
			clientY: E.clientY
		}, D);
	}, N = (e) => {
		e.relatedTarget === null && (E = null, L.removeAttribute("data-aronia-link-hover"), T !== null && (T = null, O()), w !== null && (w = null, A()));
	}, ce = (e) => {
		let r = n.getSelection(), i = r?.toString() ?? "";
		if (!e || !ne(i)) return !1;
		if (e.setData("text/plain", k(i)), r && r.rangeCount > 0) {
			let n = t.createElement("div");
			for (let e = 0; e < r.rangeCount; e++) n.appendChild(r.getRangeAt(e).cloneContents());
			let i = t.createTreeWalker(n, 4);
			for (let e = i.nextNode(); e !== null; e = i.nextNode()) e.data = k(e.data);
			e.setData("text/html", n.innerHTML);
		}
		return !0;
	}, P = (e) => {
		ce(e.clipboardData) && e.preventDefault();
	}, ue = (e) => {
		let t = n.getSelection();
		t && !t.isCollapsed && ce(e.dataTransfer);
	}, de = n.parent !== n, F = e.adminOrigin === void 0 ? e.session.adminOrigin ?? null : e.adminOrigin, I = de && typeof F == "string" && F.length > 0, L = t.documentElement, R = (e) => {
		e ? L.setAttribute("data-aronia-overlay", I ? "linked" : "alt") : L.removeAttribute("data-aronia-overlay");
	};
	R(I);
	let z = n.requestAnimationFrame(() => {
		z = n.requestAnimationFrame(() => L.setAttribute("data-aronia-settled", ""));
	}), B = (e) => {
		I || R(e.altKey), e.key === "Alt" && (D = e.type === "keydown", E !== null && j(E, D)), A();
	}, V = () => {
		I || R(!1), A();
	}, H = (e) => {
		if (W && e.target instanceof Node && W.element.contains(e.target)) {
			(e.target.closest?.("a") || W.element.closest("a")) && e.preventDefault(), e.stopPropagation();
			return;
		}
		if (I && !e.altKey && S(e.target) !== null) return;
		let t = e.target?.closest?.("[data-aronia]"), r = t ? m(t.getAttribute("data-aronia")) : x(e)?.ref ?? null;
		if (!r) I && e.altKey && S(e.target) !== null && e.preventDefault();
		else if (I) {
			e.target.closest?.("summary") || e.preventDefault(), e.stopPropagation();
			let t = {
				type: "aronia:focus",
				version: 2,
				...r
			};
			(e.detail <= 1 || e.altKey) && n.parent.postMessage(t, F);
		} else if (e.altKey) {
			e.preventDefault();
			let t = `aronia get ${r.entry} --locale ${r.locale} --path ${r.path}`;
			n.navigator.clipboard?.writeText(t), u.textContent = `Copied: ${t}`;
		}
	}, U = null, W = null, G = null, Se = () => W?.end("cancel"), K = t.createElement("div");
	K.id = "aronia-live", K.setAttribute("data-aronia-ui", ""), K.setAttribute("role", "status"), K.setAttribute("aria-live", "polite"), t.body.appendChild(K);
	let Ce = (e) => {
		K.textContent = "", n.setTimeout(() => K.textContent = e, 50);
	}, we = (e, t) => !I || e === null || y(e) || S(e) !== null ? null : oe(e, e.closest?.("[data-aronia]") ? null : t ? x(t) : b.at(e, 0, 0), U), Te = (e, r) => {
		if (W !== null) return !1;
		let i = we(e, r);
		if (!i) return !1;
		let a = pe(i.ref.entry, U?.locale ?? null, i.ref.path), o = he(t), s = new le({
			doc: t,
			target: i,
			messages: U?.messages ?? {},
			announce: Ce,
			...r ? { point: {
				x: r.clientX,
				y: r.clientY
			} } : {},
			post: (e, t) => {
				let r = {
					type: "aronia:edit",
					version: 2,
					entry: i.ref.entry,
					locale: i.ref.locale,
					path: i.ref.path,
					value: t,
					phase: e
				};
				n.parent.postMessage(r, F);
			},
			onEnd: ({ value: e, node: t, lead: n, trail: r }) => {
				W = null, G = null, o(), Ae.remember(a, s.startValue, e), t.isConnected && (Ae.take(t, a, n, r), b.scan(t)), Me();
			}
		});
		return W = s, G = i, w = null, A(), s.start(), !0;
	}, Ee = (e) => {
		if (!I || W !== null) return;
		let t = e.target;
		t && Te(t, e) && (e.preventDefault(), e.stopPropagation());
	}, De = (e) => {
		if (!I || W !== null || e.key !== "Enter" || e.ctrlKey || e.metaKey || e.shiftKey || e.isComposing) return;
		let r = t.activeElement;
		if (r && r !== t.body && !y(r)) {
			if (e.altKey) {
				let t = te(r);
				if (t) {
					e.preventDefault(), e.stopPropagation();
					let r = {
						type: "aronia:focus",
						version: 2,
						...t
					};
					n.parent.postMessage(r, F);
				}
			} else Te(r) && (e.preventDefault(), e.stopPropagation());
		}
	}, q = null, J = [], Oe = () => {
		let e = [...g.querySelectorAll(".aronia-mark-highlight")];
		J = J.filter((e) => e.element.isConnected), J.forEach((n, r) => {
			let i = e[r];
			i || (i = t.createElement("div"), i.className = "aronia-mark-highlight", g.appendChild(i)), C(i, b.boxes(n));
		});
		for (let t of e.slice(J.length)) t.remove();
	}, ke = (e) => {
		for (let e of t.querySelectorAll(".aronia-highlight")) e.classList.remove("aronia-highlight");
		if (J = [], q === null || q.entry === null) {
			Oe();
			return;
		}
		let n = [];
		for (let e of t.querySelectorAll("[data-aronia]")) {
			let t = m(e.getAttribute("data-aronia"));
			t && t.entry === q.entry && n.push({
				element: e,
				path: t.path
			});
		}
		for (let e of b.all()) e.ref.entry === q.entry && !e.element.closest("[data-aronia]") && n.push({
			element: e.element,
			path: e.ref.path,
			mark: e
		});
		let r = q.path, i = r === void 0 ? n : n.filter((e) => _e(e.path, r));
		if (i.length === 0 && r !== void 0) {
			let e = n.filter((e) => _e(r, e.path)), t = Math.max(0, ...e.map((e) => e.path.length));
			i = e.filter((e) => e.path.length === t);
		}
		for (let { element: e, mark: t } of i) t ? J.push(t) : e.classList.add("aronia-highlight");
		Oe();
		let a = i[0]?.element;
		e && a?.scrollIntoView && a.scrollIntoView({
			block: "nearest",
			behavior: "smooth"
		});
	}, Ae = new fe(), je = (e) => {
		if (!I || e.origin !== F || e.source !== n.parent) return;
		let r = ye(e.data);
		if (r) {
			me(t, b, r, Ae, (e) => W !== null && W.element.contains(e));
			return;
		}
		let i = ie(e.data, 2);
		if (i) {
			U = i, G !== null && !se(i, G.ref) && Se();
			return;
		}
		let a = ve(e.data);
		a && (q = a, ke(!0));
	}, Y = !1, Me = () => {
		Y || (Y = !0, n.requestAnimationFrame(() => {
			Y = !1, q !== null && ke(!1), w !== null && !w.element.isConnected && (w = null), ae(), A();
		}));
	}, Ne = typeof n.MutationObserver == "function" ? new n.MutationObserver((e) => {
		W !== null && !W.element.isConnected && Se();
		let t = e.filter((e) => !y(e.target));
		t.length !== 0 && (b.update(t), Me());
	}) : null;
	(I || b.found) && Ne?.observe(t.body, {
		childList: !0,
		subtree: !0,
		characterData: !0,
		attributes: !0,
		attributeFilter: [...ee]
	});
	let X = () => {
		(J.length !== 0 || w !== null || T !== null) && n.requestAnimationFrame(() => {
			Oe(), A(), O();
		});
	}, Pe = null, Fe = () => {
		let e = c(n.location.pathname + n.location.search);
		if (p.href = h(), !I || e === Pe) return;
		Pe !== null && Se(), Pe = e;
		let t = {
			type: "aronia:ready",
			version: 2,
			path: e,
			features: [...ge]
		};
		n.parent.postMessage(t, F);
	};
	Fe();
	let Z = n.navigation, Q = n.history, Ie = Q.pushState, Le = Q.replaceState, Re, $ = () => {
		n.clearTimeout(Re), Re = n.setTimeout(Fe, 0);
	};
	Z?.addEventListener ? Z.addEventListener("currententrychange", $) : (Q.pushState = function(...e) {
		Ie.apply(this, e), $();
	}, Q.replaceState = function(...e) {
		Le.apply(this, e), $();
	}), n.addEventListener("popstate", $), t.addEventListener("click", H, !0), t.addEventListener("dblclick", Ee, !0), t.addEventListener("keydown", De, !0), t.addEventListener("mousemove", M, !0), t.addEventListener("mouseout", N, !0), t.addEventListener("copy", P, !0), t.addEventListener("dragstart", ue, !0), n.addEventListener("scroll", X, {
		capture: !0,
		passive: !0
	}), n.addEventListener("resize", X), n.addEventListener("message", je), t.addEventListener("keydown", B, !0), t.addEventListener("keyup", B, !0), n.addEventListener("blur", V);
	for (let e of ["pointerdown", "keydown"]) t.addEventListener(e, a, !0);
	return n.addEventListener("focus", a), n.addEventListener("pageshow", a), () => {
		n.clearTimeout(Re), Ne?.disconnect(), Z?.removeEventListener ? Z.removeEventListener("currententrychange", $) : (Q.pushState = Ie, Q.replaceState = Le), n.removeEventListener("popstate", $), W?.end("cancel"), t.removeEventListener("click", H, !0), t.removeEventListener("dblclick", Ee, !0), t.removeEventListener("keydown", De, !0), t.removeEventListener("mousemove", M, !0), t.removeEventListener("mouseout", N, !0), t.removeEventListener("copy", P, !0), t.removeEventListener("dragstart", ue, !0), n.removeEventListener("scroll", X, { capture: !0 }), n.removeEventListener("resize", X), L.removeAttribute("data-aronia-mark-hover"), L.removeAttribute("data-aronia-link-hover"), n.removeEventListener("message", je), t.removeEventListener("keydown", B, !0), t.removeEventListener("keyup", B, !0), n.removeEventListener("blur", V), L.removeAttribute("data-aronia-overlay"), n.cancelAnimationFrame(z), L.removeAttribute("data-aronia-settled");
		for (let e of ["pointerdown", "keydown"]) t.removeEventListener(e, a, !0);
		n.removeEventListener("focus", a), n.removeEventListener("pageshow", a), i(), l.remove(), g.remove(), K.remove(), s.remove();
	};
}
// src/overlay.ts
var G = class extends HTMLElement {
	#e;
	connectedCallback() {
		let e = JSON.parse(this.dataset.session ?? "null");
		if (!e) return;
		let t = W({ session: e }), n = B({ refresh: () => l() });
		this.#e = () => {
			n(), t();
		};
	}
	disconnectedCallback() {
		this.#e?.();
	}
};
customElements.get("aronia-preview") || customElements.define("aronia-preview", G);
