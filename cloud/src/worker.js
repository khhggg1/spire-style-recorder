const MAX_RUN_BYTES = 256 * 1024;
const MAX_FRAME_BYTES = 2 * 1024 * 1024;
const MAX_RUNS_PER_HOUR = 30;
const VALID_OUTCOMES = new Set(["VICTORY", "DEFEAT", "ABANDONED"]);
const PII_KEYS = new Set(["player_name", "player_id", "steam_id", "local_steam_id"]);

export default {
  async fetch(request, env, ctx) {
    const url = new URL(request.url);
    const method = request.method.toUpperCase();

    if (method === "OPTIONS") {
      return new Response(null, { status: 204, headers: corsHeaders() });
    }

    try {
      if (method === "GET" && url.pathname === "/health") {
        return jsonResponse({
          ok: true,
          service: "spire-style-telemetry",
          version: "1.0.0",
          has_r2: Boolean(env.FRAMES_BUCKET),
        });
      }

      if (method === "POST" && url.pathname === "/v1/runs") {
        return await handlePostRun(request, env);
      }

      if (method === "POST" && url.pathname === "/v1/frames") {
        return await handlePostFrames(request, env);
      }

      if (method === "GET" && url.pathname === "/v1/stats") {
        return await handleGetStats(url, env);
      }

      if (method === "GET" && url.pathname === "/v1/export") {
        return await handleExport(request, url, env);
      }

      return jsonResponse({ ok: false, error: "not_found" }, 404);
    } catch (err) {
      console.error(JSON.stringify({
        event: "unhandled_error",
        path: url.pathname,
        method,
        error: err instanceof Error ? err.message : String(err),
      }));
      return jsonResponse({ ok: false, error: "internal_error" }, 500);
    }
  },
};

async function handlePostRun(request, env) {
  const rawBytes = await readBodyBounded(request, MAX_RUN_BYTES);
  if (rawBytes === null) {
    return jsonResponse({ ok: false, error: "payload_too_large" }, 413);
  }

  let jsonText;
  try {
    const enc = (request.headers.get("content-encoding") || "").toLowerCase();
    if (enc.includes("gzip")) {
      const ds = new DecompressionStream("gzip");
      const decompressed = new Response(new Blob([rawBytes]).stream().pipeThrough(ds));
      const ab = await readResponseBytesBounded(decompressed, MAX_RUN_BYTES * 4);
      if (ab === null) {
        return jsonResponse({ ok: false, error: "decompressed_payload_too_large" }, 413);
      }
      jsonText = new TextDecoder().decode(ab);
    } else {
      jsonText = new TextDecoder().decode(rawBytes);
    }
  } catch {
    return jsonResponse({ ok: false, error: "invalid_encoding" }, 400);
  }

  let payload;
  try {
    payload = JSON.parse(jsonText);
  } catch {
    return jsonResponse({ ok: false, error: "invalid_json" }, 400);
  }

  if (!payload || typeof payload !== "object" || Array.isArray(payload)) {
    return jsonResponse({ ok: false, error: "invalid_payload_object" }, 400);
  }

  const clientId = String(payload.client_id || "").trim();
  const character = String(payload.character || "").trim().toUpperCase();
  const outcome = String(payload.outcome || "").trim().toUpperCase();
  const floor = Number.isFinite(Number(payload.floor)) ? Math.trunc(Number(payload.floor)) : -1;

  if (clientId.length < 8 || clientId.length > 64 || !character || character.length > 80) {
    return jsonResponse({ ok: false, error: "invalid_identity_or_character" }, 400);
  }
  if (!VALID_OUTCOMES.has(outcome) || floor < 0 || floor > 500) {
    return jsonResponse({ ok: false, error: "invalid_outcome_or_floor" }, 400);
  }

  const ip = request.headers.get("cf-connecting-ip") || "unknown";
  const ipHash = await sha256Hex(ip);
  const hourBucket = new Date().toISOString().slice(0, 13);
  const allowed = await checkRateLimit(env.DB, ipHash, hourBucket, MAX_RUNS_PER_HOUR);
  if (!allowed) {
    return jsonResponse({ ok: false, error: "rate_limited" }, 429);
  }

  stripPiiInPlace(payload);

  const runHash = await resolveRunHash(payload, clientId, character, floor, outcome);
  const submittedAt = new Date().toISOString();
  const hasModded = payload.has_modded ? 1 : 0;
  const isMultiplayer = payload.is_multiplayer ? 1 : 0;
  const playerCount = clampInt(payload.player_count, 1, 16, 1);
  const ascension = clampInt(payload.ascension, 0, 100, 0);
  const act = clampInt(payload.act, 1, 20, 1);
  const totalDamage = clampInt(payload.total_damage, 0, 100_000_000, 0);
  const deckSize = clampInt(payload.deck_size, 0, 1000, 0);
  const humanSteps = clampInt(payload.human_steps, 0, 100_000, 0);
  const attempts = clampInt(payload.attempts, 1, 1000, 1);
  const durationSec = Number.isFinite(Number(payload.duration_sec)) ? Math.max(0, Number(payload.duration_sec)) : 0;

  const summaryJson = JSON.stringify(payload);
  const insertRes = await env.DB.prepare(
    `INSERT OR IGNORE INTO runs (
      run_hash, client_id, submitted_at, recorder_version, game_version, vocab_hash,
      character, ascension, game_mode, outcome, floor, act, is_multiplayer, player_count,
      has_modded, duration_sec, killed_by, total_damage, deck_size, human_steps, attempts, summary_json
    ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`
  ).bind(
    runHash,
    clientId,
    submittedAt,
    truncateStr(payload.recorder_version, 32),
    truncateStr(payload.game_version, 32),
    truncateStr(payload.vocab_hash, 32),
    character,
    ascension,
    truncateStr(payload.game_mode, 32),
    outcome,
    floor,
    act,
    isMultiplayer,
    playerCount,
    hasModded,
    durationSec,
    truncateStr(payload.killed_by, 128),
    totalDamage,
    deckSize,
    humanSteps,
    attempts,
    summaryJson,
  ).run();

  const changes = insertRes?.meta?.changes ?? 0;
  if (changes === 0) {
    return jsonResponse({ ok: true, accepted: true, duplicate: true, run_hash: runHash });
  }

  // Aggregate card choices once per unique card_id to minimize D1 batch size
  const choices = Array.isArray(payload.card_choices) ? payload.card_choices : [];
  const agg = new Map();
  for (const ch of choices) {
    if (!ch || typeof ch !== "object") continue;
    const cardId = String(ch.card_id || ch.id || "").trim().toUpperCase();
    if (!cardId || cardId.length > 96) continue;
    let entry = agg.get(cardId);
    if (!entry) {
      entry = { offered: 0, picked: 0 };
      agg.set(cardId, entry);
    }
    entry.offered += 1;
    if (ch.was_picked === true) {
      entry.picked += 1;
    }
  }

  if (agg.size > 0) {
    const stmts = [];
    const upsertSql = `INSERT INTO card_pick_agg (character, vanilla_only, card_id, offered, picked)
      VALUES (?, ?, ?, ?, ?)
      ON CONFLICT(character, vanilla_only, card_id)
      DO UPDATE SET offered = offered + excluded.offered, picked = picked + excluded.picked`;
    for (const [cardId, counts] of agg.entries()) {
      stmts.push(env.DB.prepare(upsertSql).bind(character, 0, cardId, counts.offered, counts.picked));
      if (!hasModded) {
        stmts.push(env.DB.prepare(upsertSql).bind(character, 1, cardId, counts.offered, counts.picked));
      }
    }
    // D1 batch handles arrays cleanly; split into chunks of 80 if huge
    for (let i = 0; i < stmts.length; i += 80) {
      await env.DB.batch(stmts.slice(i, i + 80));
    }
  }

  console.log(JSON.stringify({
    event: "run_ingested",
    run_hash: runHash,
    character,
    outcome,
    ascension,
    floor,
    has_modded: hasModded,
    cards_aggregated: agg.size,
  }));

  return jsonResponse({ ok: true, accepted: true, duplicate: false, run_hash: runHash });
}

async function handlePostFrames(request, env) {
  if (!env.FRAMES_BUCKET) {
    return jsonResponse({ ok: false, error: "r2_not_enabled", message: "R2 training frames bucket is not configured yet." }, 501);
  }
  const bytes = await readBodyBounded(request, MAX_FRAME_BYTES);
  if (bytes === null) {
    return jsonResponse({ ok: false, error: "payload_too_large" }, 413);
  }
  const runHash = String(request.headers.get("x-run-hash") || "").replace(/[^a-fA-F0-9_-]/g, "").slice(0, 64);
  if (runHash.length < 16) {
    return jsonResponse({ ok: false, error: "missing_run_hash" }, 400);
  }
  const day = new Date().toISOString().slice(0, 10);
  const key = `frames/${day}/${runHash}.tar.gz`;
  await env.FRAMES_BUCKET.put(key, bytes, {
    httpMetadata: { contentType: "application/gzip" },
  });
  console.log(JSON.stringify({ event: "frames_stored", key, bytes: bytes.byteLength }));
  return jsonResponse({ ok: true, key, bytes: bytes.byteLength });
}

async function handleGetStats(url, env) {
  const charParam = (url.searchParams.get("character") || "ALL").trim().toUpperCase();
  const vanillaOnly = url.searchParams.get("vanilla") === "0" ? 0 : 1;

  const whereMod = vanillaOnly ? "WHERE has_modded = 0" : "";
  const overall = await env.DB.prepare(
    `SELECT
       COUNT(*) AS total_runs,
       SUM(CASE WHEN outcome = 'VICTORY' THEN 1 ELSE 0 END) AS wins,
       SUM(CASE WHEN outcome IN ('VICTORY', 'DEFEAT') THEN 1 ELSE 0 END) AS finished_runs,
       AVG(floor) AS avg_floor
     FROM runs ${whereMod}`
  ).first();

  const byCharRes = await env.DB.prepare(
    `SELECT
       character,
       COUNT(*) AS total_runs,
       SUM(CASE WHEN outcome = 'VICTORY' THEN 1 ELSE 0 END) AS wins,
       SUM(CASE WHEN outcome IN ('VICTORY', 'DEFEAT') THEN 1 ELSE 0 END) AS finished_runs,
       AVG(floor) AS avg_floor
     FROM runs ${whereMod}
     GROUP BY character
     ORDER BY total_runs DESC
     LIMIT 30`
  ).all();

  let cards = [];
  if (charParam && charParam !== "ALL") {
    const cRes = await env.DB.prepare(
      `SELECT card_id, offered, picked, CAST(picked AS REAL) / offered AS pick_rate
       FROM card_pick_agg
       WHERE character = ? AND vanilla_only = ? AND offered > 0
       ORDER BY pick_rate DESC, offered DESC
       LIMIT 150`
    ).bind(charParam, vanillaOnly).all();
    cards = cRes.results || [];
  } else {
    const cRes = await env.DB.prepare(
      `SELECT card_id, SUM(offered) AS offered, SUM(picked) AS picked,
              CAST(SUM(picked) AS REAL) / SUM(offered) AS pick_rate
       FROM card_pick_agg
       WHERE vanilla_only = ? AND offered > 0
       GROUP BY card_id
       ORDER BY pick_rate DESC, offered DESC
       LIMIT 150`
    ).bind(vanillaOnly).all();
    cards = cRes.results || [];
  }

  return jsonResponse({
    ok: true,
    vanilla_only: vanillaOnly === 1,
    character: charParam,
    overall: overall || { total_runs: 0, wins: 0, finished_runs: 0, avg_floor: 0 },
    characters: byCharRes.results || [],
    cards,
  }, 200, { "Cache-Control": "public, max-age=300" });
}

async function handleExport(request, url, env) {
  const configuredToken = env.ADMIN_TOKEN;
  if (!configuredToken) {
    return jsonResponse({ ok: false, error: "export_disabled_no_admin_token" }, 403);
  }
  const auth = request.headers.get("authorization") || "";
  const supplied = auth.startsWith("Bearer ") ? auth.slice(7).trim() : "";
  if (!supplied || !(await timingSafeEqualStr(supplied, configuredToken))) {
    return jsonResponse({ ok: false, error: "unauthorized" }, 403);
  }

  const limit = clampInt(url.searchParams.get("limit"), 1, 500, 100);
  const offset = clampInt(url.searchParams.get("offset"), 0, 1_000_000, 0);
  const vanillaOnly = url.searchParams.get("vanilla") === "1";
  const outcomeFilter = (url.searchParams.get("outcome") || "").trim().toUpperCase();

  const clauses = [];
  const binds = [];
  if (vanillaOnly) {
    clauses.push("has_modded = 0");
  }
  if (VALID_OUTCOMES.has(outcomeFilter)) {
    clauses.push("outcome = ?");
    binds.push(outcomeFilter);
  }
  const whereSql = clauses.length > 0 ? `WHERE ${clauses.join(" AND ")}` : "";

  const rows = await env.DB.prepare(
    `SELECT run_hash, submitted_at, game_version, character, ascension, game_mode, outcome, floor, act, is_multiplayer, has_modded, summary_json
     FROM runs ${whereSql}
     ORDER BY submitted_at DESC
     LIMIT ? OFFSET ?`
  ).bind(...binds, limit, offset).all();

  return jsonResponse({
    ok: true,
    count: (rows.results || []).length,
    offset,
    limit,
    runs: rows.results || [],
  });
}

async function checkRateLimit(db, ipHash, hourBucket, maxPerHour) {
  await db.prepare(
    `INSERT INTO rate_limits (ip_hash, hour_bucket, count) VALUES (?, ?, 1)
     ON CONFLICT(ip_hash, hour_bucket) DO UPDATE SET count = count + 1`
  ).bind(ipHash, hourBucket).run();
  const row = await db.prepare(
    `SELECT count FROM rate_limits WHERE ip_hash = ? AND hour_bucket = ?`
  ).bind(ipHash, hourBucket).first();
  return (row?.count ?? 0) <= maxPerHour;
}

function stripPiiInPlace(obj) {
  if (!obj || typeof obj !== "object") return;
  if (Array.isArray(obj)) {
    for (const item of obj) stripPiiInPlace(item);
    return;
  }
  for (const key of Object.keys(obj)) {
    if (PII_KEYS.has(key.toLowerCase())) {
      delete obj[key];
    } else if (typeof obj[key] === "object") {
      stripPiiInPlace(obj[key]);
    }
  }
}

async function resolveRunHash(payload, clientId, character, floor, outcome) {
  const provided = String(payload.run_hash || "").replace(/[^a-fA-F0-9]/g, "").slice(0, 64);
  if (provided.length >= 32) {
    return provided.toLowerCase();
  }
  const seed = String(payload.seed || "");
  const ts = String(payload.start_time_unix || "");
  return sha256Hex(`${clientId}|${seed}|${ts}|${character}|${floor}|${outcome}`);
}

async function readBodyBounded(request, maxBytes) {
  const cl = Number(request.headers.get("content-length"));
  if (Number.isFinite(cl) && cl > maxBytes) {
    return null;
  }
  if (!request.body) {
    return new Uint8Array(0);
  }
  return readStreamBounded(request.body, maxBytes);
}

async function readResponseBytesBounded(response, maxBytes) {
  if (!response.body) {
    return new Uint8Array(0);
  }
  return readStreamBounded(response.body, maxBytes);
}

async function readStreamBounded(stream, maxBytes) {
  const reader = stream.getReader();
  const chunks = [];
  let total = 0;
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) break;
      total += value.byteLength;
      if (total > maxBytes) {
        await reader.cancel();
        return null;
      }
      chunks.push(value);
    }
  } finally {
    reader.releaseLock();
  }
  const out = new Uint8Array(total);
  let off = 0;
  for (const c of chunks) {
    out.set(c, off);
    off += c.byteLength;
  }
  return out;
}

async function sha256Hex(str) {
  const bytes = new TextEncoder().encode(str);
  const hash = await crypto.subtle.digest("SHA-256", bytes);
  return [...new Uint8Array(hash)].map((b) => b.toString(16).padStart(2, "0")).join("");
}

async function timingSafeEqualStr(a, b) {
  const enc = new TextEncoder();
  const ha = new Uint8Array(await crypto.subtle.digest("SHA-256", enc.encode(a)));
  const hb = new Uint8Array(await crypto.subtle.digest("SHA-256", enc.encode(b)));
  if (typeof crypto.subtle.timingSafeEqual === "function") {
    return crypto.subtle.timingSafeEqual(ha, hb);
  }
  let diff = 0;
  for (let i = 0; i < ha.length; i++) {
    diff |= ha[i] ^ hb[i];
  }
  return diff === 0;
}

function clampInt(val, min, max, fallback) {
  const n = Number(val);
  if (!Number.isFinite(n)) return fallback;
  return Math.min(max, Math.max(min, Math.trunc(n)));
}

function truncateStr(val, maxLen) {
  if (val == null) return "";
  return String(val).trim().slice(0, maxLen);
}

function corsHeaders() {
  return {
    "Access-Control-Allow-Origin": "*",
    "Access-Control-Allow-Methods": "GET, POST, OPTIONS",
    "Access-Control-Allow-Headers": "Content-Type, Content-Encoding, Authorization, X-Run-Hash",
  };
}

function jsonResponse(data, status = 200, extraHeaders = {}) {
  return new Response(JSON.stringify(data), {
    status,
    headers: {
      "Content-Type": "application/json; charset=utf-8",
      ...corsHeaders(),
      ...extraHeaders,
    },
  });
}
