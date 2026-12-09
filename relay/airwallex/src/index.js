// Receives Airwallex webhooks, keeps a short queue of "new payment / new subscriber" summaries in KV,
// and serves them plus MRR / active-subscriber stats to AgentDeck on the PC. The PC polls; nothing reaches it inbound.

// KV budget (free tier: 100k reads, 1k writes and 1k lists a day): every event lives in ONE record, "recent",
// so a poll is a single read and a webhook is a read plus a write. No KV list() calls anywhere.
const KEEP_MS = 30 * 24 * 3600 * 1000;
const KEEP_MAX = 500;
const TOLERANCE_MS = 5 * 60 * 1000;
const STATS_CACHE_S = 300;
const STATS_CACHE_KEY = "https://relay.internal/stats";

export default {
  async fetch(req, env) {
    const url = new URL(req.url);
    try {
      if (req.method === "POST" && url.pathname === "/webhook") return await webhook(req, env);
      if (req.method === "POST" && url.pathname === "/test") {
        if (!authorized(req, env)) return new Response("unauthorized", { status: 401 });
        const id = `test_${Date.now()}`;
        const fake = { id, kind: "payment", ref: id, label: "test@example.com", amount: 49, currency: "AUD", at: Date.now(),
          url: env.PAYMENT_URL.replace("{id}", id), country: "NZ", customer: "Test Customer", email: "test@example.com",
          method: "VISA •••• 4242", cardCountry: "NZ", funding: "credit", description: "Pro plan (test)", orderId: "order-test", risk: 12 };
        return Response.json(await append(env, fake));
      }
      if (req.method === "GET" && (url.pathname === "/events" || url.pathname === "/stats")) {
        if (!authorized(req, env)) return new Response("unauthorized", { status: 401 });
        return url.pathname === "/events" ? await events(url, env) : await stats(env, url.searchParams.has("fresh"));
      }
      return new Response("not found", { status: 404 });
    } catch (e) {
      console.error(e);
      return new Response("error", { status: 500 });
    }
  },
};

function authorized(req, env) {
  const got = req.headers.get("authorization") ?? "";
  return !!env.RELAY_TOKEN && timingSafeEqual(got, `Bearer ${env.RELAY_TOKEN}`);
}

function timingSafeEqual(a, b) {
  if (a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
  return diff === 0;
}

async function hmacHex(secret, message) {
  const key = await crypto.subtle.importKey("raw", new TextEncoder().encode(secret), { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
  const sig = await crypto.subtle.sign("HMAC", key, new TextEncoder().encode(message));
  return [...new Uint8Array(sig)].map(b => b.toString(16).padStart(2, "0")).join("");
}

async function webhook(req, env) {
  const body = await req.text(); // raw body: the signature covers it byte for byte
  const ts = req.headers.get("x-timestamp") ?? "";
  const sig = (req.headers.get("x-signature") ?? "").toLowerCase();
  if (!env.WEBHOOK_SECRET || !ts || !sig) return new Response("missing signature", { status: 401 });
  if (Math.abs(Date.now() - Number(ts)) > TOLERANCE_MS) return new Response("stale", { status: 401 });
  if (!timingSafeEqual(await hmacHex(env.WEBHOOK_SECRET, ts + body), sig)) return new Response("bad signature", { status: 401 });

  const evt = JSON.parse(body);
  const summary = summarize(evt, env);
  if (summary) await append(env, { id: evt.id, ...summary });
  return new Response("ok"); // 200 for every verified event, including ones we ignore
}

async function loadRecent(env) {
  return (await env.EVENTS.get("recent", "json")) ?? [];
}

// Adds an event to "recent" unless it's a retry (same event id) or a second created/pending for the same checkout.
// Read-modify-write of one key: two webhooks in the same instant could drop one, which is fine for a desk notifier.
async function append(env, e) {
  const recent = await loadRecent(env);
  const dup = recent.some(r => r.id === e.id || (e.kind === "intent" && r.kind === "intent" && r.ref === e.ref));
  if (dup) return e;
  const now = Date.now();
  // Keys sort by arrival; the PC keeps the last one it saw as its cursor.
  e.key = `evt:${String(now).padStart(15, "0")}:${e.id}`;
  e.at ??= now;
  const arrived = r => Number(r.key.slice(4, 19));
  // Keep 30 days; test events only an hour.
  const kept = recent.filter(r => now - arrived(r) < (String(r.ref).startsWith("test_") ? 3600e3 : KEEP_MS));
  kept.push(e);
  await env.EVENTS.put("recent", JSON.stringify(kept.slice(-KEEP_MAX)));
  return e;
}

// Payment-intent fields vary by payment method and API version; look in the likely places.
function details(o) {
  const pm = o.latest_payment_attempt?.payment_method ?? o.payment_method ?? {};
  const card = pm.card ?? {};
  const billing = card.billing ?? pm.billing ?? o.customer?.address ?? o.order?.shipping ?? {};
  const country = billing.address?.country_code ?? billing.country_code ?? card.issuer_country_code
    ?? o.customer?.address?.country_code ?? o.order?.shipping?.address?.country_code ?? null;
  const name = [billing.first_name ?? o.customer?.first_name, billing.last_name ?? o.customer?.last_name].filter(Boolean).join(" ")
    || card.name || null;
  const brand = card.brand ?? pm.type ?? null;
  return {
    country,
    customer: name,
    email: billing.email ?? o.customer?.email ?? null,
    method: brand ? [String(brand).toUpperCase(), card.last4 ? `•••• ${card.last4}` : null].filter(Boolean).join(" ") : null,
    cardCountry: card.issuer_country_code ?? null,
    funding: card.card_type ?? card.funding ?? null,
    description: o.descriptor ?? o.order?.products?.[0]?.name ?? null,
    orderId: o.merchant_order_id ?? null,
    risk: o.latest_payment_attempt?.risk_score ?? null,
  };
}

function summarize(evt, env) {
  const o = evt.data?.object ?? {};
  const name = evt.name ?? "";
  const at = Date.parse(evt.created_at ?? "") || Date.now();
  const who = o.customer?.email ?? o.descriptor ?? o.merchant_order_id ?? "";
  if (name === "payment_intent.created" || name === "payment_intent.pending") {
    return { kind: "intent", ref: o.id, label: who || "Checkout started", amount: o.amount ?? null, ...details(o),
             currency: o.currency ?? null, url: env.PAYMENT_URL.replace("{id}", o.id ?? ""), at };
  }
  if (name === "payment_intent.succeeded") {
    return { kind: "payment", ref: o.id, label: who || "Payment received", amount: o.captured_amount ?? o.amount ?? null, ...details(o),
             currency: o.currency ?? null, url: env.PAYMENT_URL.replace("{id}", o.id ?? ""), at };
  }
  if (name === "subscription.created" || name === "subscription.active") {
    return { kind: "subscriber", ref: o.id, label: o.customer?.email ?? o.customer_id ?? "New subscriber", amount: null,
             currency: o.currency ?? null, url: env.SUBSCRIPTION_URL.replace("{id}", o.id ?? ""), at };
  }
  return null;
}

async function events(url, env) {
  // ?latest=1 returns only a cursor (first run); ?after=<key> returns everything newer.
  const recent = await loadRecent(env);
  const after = url.searchParams.get("after");
  const newer = recent.filter(e => !after || e.key > after);
  const cursor = recent.at(-1)?.key ?? after ?? "evt:0";
  return Response.json({ events: url.searchParams.has("latest") ? [] : newer, cursor });
}

async function airwallexToken(env) {
  const res = await fetch(`${env.AIRWALLEX_API}/api/v1/authentication/login`, {
    method: "POST",
    headers: { "x-client-id": env.AIRWALLEX_CLIENT_ID, "x-api-key": env.AIRWALLEX_API_KEY },
  });
  if (!res.ok) throw new Error(`airwallex login ${res.status}`);
  return (await res.json()).token;
}

async function get(env, token, path) {
  const res = await fetch(`${env.AIRWALLEX_API}${path}`, { headers: { authorization: `Bearer ${token}` } });
  if (!res.ok) throw new Error(`airwallex ${path} ${res.status}`);
  return res.json();
}

// Fraction of one billing cycle that falls in a month (every `period` units of DAY/WEEK/MONTH/YEAR).
function perMonth(recurring) {
  const n = Number(recurring?.period) || 1;
  const unit = String(recurring?.period_unit ?? "MONTH").toUpperCase();
  const months = { DAY: 12 / 365, WEEK: 12 / 52, MONTH: 1, YEAR: 12 }[unit] ?? 1;
  return 1 / (n * months);
}

// The item response shape is not fully documented; accept the price inline or nested.
function itemAmount(item) {
  const p = item.price ?? item;
  const qty = Number(item.quantity ?? 1);
  return Number(p.unit_amount ?? 0) * qty + Number(p.flat_amount ?? 0);
}

// How many `to` one unit of `from` buys, from Airwallex's current rate quote.
async function airwallexRate(env, token, from, to) {
  const q = new URLSearchParams({ sell_currency: from, buy_currency: to, sell_amount: "1000" });
  const r = await get(env, token, `/api/v1/fx/rates/current?${q}`);
  // Prefer the quoted amounts (unambiguous); fall back to client_rate oriented by the currency pair.
  const rate = Number(r.buy_amount) / Number(r.sell_amount) ||
    (String(r.currency_pair ?? "").startsWith(from) ? Number(r.client_rate) : 1 / Number(r.client_rate));
  if (!(rate > 0 && isFinite(rate))) throw new Error(`fx ${from}->${to}: ${JSON.stringify(r)}`);
  return rate;
}

// Loads conversion rates into `currency` (how many `currency` one unit of `c` buys) for all `needed` currencies.
// Cached in the edge cache for 1 hour. Tries Airwallex first; if the API key lacks FX scope (401), falls back to a
// single Frankfurter ECB call covering all currencies at once.
async function loadFxRates(env, token, currency, needed) {
  const table = { [currency]: 1 };
  const missing = () => needed.filter(c => c && !(c in table));
  if (!missing().length) return { rates: { [currency]: 1 }, unconverted: [] };

  const fxCacheKey = `https://relay.internal/fx/${currency}`;
  const cachedRes = await caches.default.match(fxCacheKey);
  if (cachedRes) Object.assign(table, await cachedRes.json());

  let toFetch = missing();
  if (toFetch.length) {
    let airwallexOk = true;
    for (const c of [...toFetch]) {
      if (!airwallexOk) break;
      try { table[c] = await airwallexRate(env, token, c, currency); }
      catch (e) {
        console.log(`airwallex fx unavailable (${e.message}); using frankfurter`);
        airwallexOk = false;
      }
    }
    toFetch = missing();
    if (toFetch.length) {
      try {
        const res = await fetch(`https://api.frankfurter.dev/v1/latest?base=${encodeURIComponent(currency)}`);
        if (!res.ok) throw new Error(`frankfurter base=${currency} ${res.status}`);
        const raw = (await res.json()).rates ?? {};
        for (const [c, perBase] of Object.entries(raw)) {
          const inv = 1 / Number(perBase);
          if (inv > 0 && isFinite(inv)) table[c] ??= inv;
        }
      } catch (e) { console.error(e); }
    }
    if (Object.keys(table).length > 1) {
      await caches.default.put(fxCacheKey, Response.json(table, { headers: { "cache-control": "max-age=3600" } }));
    }
  }

  const rates = { [currency]: 1 };
  const unconverted = [];
  for (const c of needed) {
    if (!c || c === currency) continue;
    if (table[c] > 0) rates[c] = table[c];
    else unconverted.push(c);
  }
  return { rates, unconverted };
}

function subStamp(s) {
  return `${s.updated_at ?? ""}|${s.recurring?.period ?? ""}|${s.recurring?.period_unit ?? ""}`;
}

async function stats(env, fresh) {
  if (!fresh) {
    const cached = await caches.default.match(STATS_CACHE_KEY);
    if (cached) return cached;
  }
  const token = await airwallexToken(env);
  const subs = [];
  let page, pages = 0;
  do {
    const q = new URLSearchParams({ status: "ACTIVE", page_size: "100" });
    if (page) q.set("page", page);
    const res = await get(env, token, `/api/v1/billing/subscriptions?${q}`);
    subs.push(...(res.items ?? []));
    page = res.page_after;
    pages++;
  } while (page);

  // Cache each subscription's monthly amount in one KV record ("sub_monthly"), invalidated when updated_at or
  // billing cadence changes. Avoids N+1 /items calls that otherwise hit Cloudflare's 50-subrequest Worker limit.
  const subCache = (await env.EVENTS.get("sub_monthly", "json")) ?? {};
  const stale = subs.filter(s => {
    const entry = subCache[s.id];
    return !entry || entry.u !== subStamp(s) || typeof entry.m !== "number";
  });
  const itemBudget = Math.max(1, 25 - pages);
  const batch = stale.slice(0, itemBudget);
  const pending = stale.length - batch.length;
  let cacheDirty = batch.length > 0;

  // Fetch uncached /items in small parallel chunks so cold cache fills stay fast and gentle on Airwallex rate limits.
  for (let i = 0; i < batch.length; i += 5) {
    await Promise.all(batch.slice(i, i + 5).map(async s => {
      const items = await get(env, token, `/api/v1/billing/subscriptions/${s.id}/items`);
      const monthly = (items.items ?? []).reduce((sum, item) => sum + itemAmount(item), 0) * perMonth(s.recurring);
      subCache[s.id] = { u: subStamp(s), m: monthly };
    }));
  }

  if (pending > 0) {
    await env.EVENTS.put("sub_monthly", JSON.stringify(subCache));
    return Response.json({
      subscribers: subs.length,
      mrr: 0,
      currency: (env.REPORTING_CURRENCY || "USD").toUpperCase(),
      at: Date.now(),
      pending,
    });
  }

  // Prune cancelled/inactive subscriptions once we have a complete pass.
  const activeIds = new Set(subs.map(s => s.id));
  for (const id of Object.keys(subCache)) {
    if (!activeIds.has(id)) { delete subCache[id]; cacheDirty = true; }
  }
  if (cacheDirty) await env.EVENTS.put("sub_monthly", JSON.stringify(subCache));

  const byCurrency = {};
  for (const s of subs) {
    byCurrency[s.currency] = (byCurrency[s.currency] ?? 0) + subCache[s.id].m;
  }
  // The deck shows one number: everything converted into REPORTING_CURRENCY (default: the largest bucket)
  // at live rates. The unconverted breakdown stays in byCurrency.
  const largest = Object.entries(byCurrency).sort((a, b) => b[1] - a[1])[0]?.[0] ?? "USD";
  const currency = (env.REPORTING_CURRENCY || largest).toUpperCase();

  const recent = await loadRecent(env);
  const needed = [...new Set([
    ...Object.keys(byCurrency),
    ...recent.filter(e => e?.kind === "payment" && !String(e.ref).startsWith("test_") && e.currency).map(e => e.currency),
  ])];
  const { rates, unconverted } = await loadFxRates(env, token, currency, needed);

  let mrr = 0;
  for (const [c, amt] of Object.entries(byCurrency)) if (rates[c]) mrr += amt * rates[c];

  // Takings from the payments this relay has seen (kept 30 days), in the same currency.
  const now = Date.now(), dayAgo = now - 864e5;
  let today = 0, todayCount = 0, month = 0, monthCount = 0;
  for (const e of recent) {
    if (e?.kind !== "payment" || String(e.ref).startsWith("test_")) continue;
    const amt = (Number(e.amount) || 0) * (rates[e.currency] ?? 0);
    if (!amt) continue;
    month += amt; monthCount++;
    if (e.at >= dayAgo) { today += amt; todayCount++; }
  }

  const round = n => Math.round(n * 100) / 100;
  const result = { subscribers: subs.length, mrr: round(mrr), currency, byCurrency, rates,
                   ...(unconverted.length ? { unconverted: [...new Set(unconverted)] } : {}),
                   today: round(today), todayCount, month: round(month), monthCount, at: now };
  // Cached in the edge cache, not KV: free, and keeps KV writes for events.
  await caches.default.put(STATS_CACHE_KEY, Response.json(result, { headers: { "cache-control": `max-age=${STATS_CACHE_S}` } }));
  return Response.json(result);
}
