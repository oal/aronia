// What the link picker takes for an address (docs/spec/13-admin.md#rich-text). Words with a dot in them are an address or
// a title ("Node.js"), which their ending tells: a country's, or one of the common others. Whether the address may be
// linked is `isSafeHref`'s to say.

/** The endings of countries and the like, as they are in use, but for `md` and `nr`: "README.md" and "Org.nr" are rarely sites. */
const COUNTRIES =
  "ac ad ae af ag ai al am ao aq ar as at au aw ax az ba bb bd be bf bg bh bi bj bm bn bo br bs bt bw by bz ca cc cd cf cg ch ci ck cl cm cn co cr cu cv cw cx cy cz de dj dk dm do dz ec ee eg er es et eu fi fj fk fm fo fr ga gd ge gf gg gh gi gl gm gn gp gq gr gs gt gu gw gy hk hm hn hr ht hu id ie il im in io iq ir is it je jm jo jp ke kg kh ki km kn kp kr kw ky kz la lb lc li lk lr ls lt lu lv ly ma mc me mg mh mk ml mm mn mo mp mq mr ms mt mu mv mw mx my mz na nc ne nf ng ni nl no np nu nz om pa pe pf pg ph pk pl pm pn pr ps pt pw py qa re ro rs ru rw sa sb sc sd se sg sh si sk sl sm sn so sr ss st su sv sx sy sz tc td tf tg th tj tk tl tm tn to tr tt tv tw tz ua ug uk us uy uz va vc ve vg vi vn vu wf ws ye yt za zm zw";

const COMMON =
  "com org net edu gov mil int info biz name pro mobi jobs museum coop aero asia cat eus gal scot wales post tel travel app dev page web blog wiki news media press shop store online site website space tech technology digital cloud host hosting email software systems network solutions services agency studio design art photo photography video film music radio live events tickets fun games social community club team group company business ventures consulting marketing finance bank insurance legal law health care clinic dental doctor hospital school academy education university training science farm garden kitchen cafe restaurant pub bar beer wine coffee pizza food recipes fashion shoes clothing jewelry boutique gifts toys sport fitness run bike yoga camp fish golf ski surf football tours holiday hotel hostel villas rentals apartments house homes estate land properties build builders construction energy solar green eco organic earth world global international today city town london berlin paris amsterdam brussels wien koeln hamburg bayern tirol zuerich swiss nyc boston vegas miami tokyo sydney melbourne quebec africa foundation charity ngo ong church guide guru expert center directory support help tools works work zone one plus xyz top link click vip";

const ENDINGS = new Set(`${COUNTRIES} ${COMMON}`.split(" "));

export interface TypedAddress {
  href: string;
  /**
   * `only`: it can't be anything else (a scheme, a path, an email address), so nothing is searched for. `first`: it looks
   * like an address, and what the search finds comes after it. `last`: it is more likely a title, and comes after what is found.
   */
  place: "only" | "first" | "last";
}

/** The address typed in the box, or null for words to search for. */
export function typedAddress(text: string): TypedAddress | null {
  const typed = text.trim();
  if (typed.length === 0 || /\s/.test(typed)) return null;
  // Whatever follows it: "www.foo_bar.com" too, and what ends a sentence.
  if (/^www\.[^.]/i.test(typed)) return { href: `https://${typed.replace(/\.+$/, "")}`, place: "only" };
  const host = /^[\p{L}\p{N}-]+(?:\.[\p{L}\p{N}-]+)*\.(\p{L}{2,}|xn--[a-z0-9-]+)(:\d{1,5})?([/?#].*)?$/iu.exec(typed);
  // "example.com:8080" has the shape of a scheme too.
  if (host !== null && host[2] !== undefined) return { href: `https://${typed}`, place: "only" };
  if (/^([a-z][a-z0-9+.-]*:|[/\\#?]|\.\.?\/)/i.test(typed)) return { href: typed, place: "only" };
  if (/^[^@/]+@[^@/]+\.\p{L}{2,}$/iu.test(typed)) return { href: `mailto:${typed}`, place: "only" };
  if (host === null) return null;
  // A path says the name before it is a host's. "contact.html#form" is a file.
  return { href: `https://${typed}`, place: host[3]?.startsWith("/") || knownEnding(host[1]!) ? "first" : "last" };
}

/** "Dr.No" and "ASP.NET" are names: an address is written in small letters, or all in capitals, where .NET is the platform. */
function knownEnding(ending: string): boolean {
  const small = ending.toLowerCase();
  if (small.startsWith("xn--")) return true;
  return ENDINGS.has(small) && (ending === small || (ending === ending.toUpperCase() && ending !== "NET"));
}
