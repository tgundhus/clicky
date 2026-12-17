import assert from "node:assert/strict";
import { randomBytes } from "node:crypto";
import test from "node:test";
import { build } from "esbuild";
import { Miniflare, Response } from "miniflare";

async function bundle(entry) {
  const result = await build({ entryPoints: [entry], bundle: true, format: "esm", write: false });
  return result.outputFiles[0].text;
}
const windowsWorker = await bundle("src/windows.ts");
const sharedWorker = await bundle("src/index.ts");
const authorization = randomBytes(32).toString("hex");
const providerKey = randomBytes(32).toString("hex");
const endpoint = "https://clicky.test/v1/chat/completions";
const chat = {
  model: "example/model", stream: true,
  messages: [{ role: "system", content: "Guide the user." }, { role: "user", content: "Explain this." }],
};

function fixture(context, bindings = {}, respond = () => Response.json({ choices: [] }), script = windowsWorker) {
  const outgoing = [];
  const worker = new Miniflare({
    modules: true,
    compatibilityDate: "2024-01-01",
    script,
    bindings: {
      CLICKY_GATEWAY_TOKEN: authorization,
      CLICKY_PROVIDER_KEY: providerKey,
      CLICKY_PROVIDER: "openai",
      ...bindings,
    },
    // Intercept every outgoing fetch. No network access to AI providers.
    outboundService: async request => {
      const { method, url, headers } = request;
      const body = request.body === null ? null : await request.json();
      outgoing.push({ method, url, headers, body });
      return respond(request);
    },
  });
  context.after(() => worker.dispose());
  function post(payload, headers = {}, url = endpoint) {
    return worker.dispatchFetch(url, {
      method: "POST",
      headers: {
        "content-type": "application/json; charset=utf-8",
        authorization: "Bearer " + authorization,
        "x-private-header": "private",
        ...headers,
      },
      body: typeof payload === "string" ? payload : JSON.stringify(payload),
    });
  }
  function audit(token = authorization, url = endpoint) {
    return worker.dispatchFetch(url, { headers: { authorization: "Bearer " + token } });
  }
  return { post, audit, outgoing };
}

test("provider discovery requires the gateway token and only lists explicitly configured names", async context => {
  const { audit, outgoing } = fixture(context, {
    CLICKY_GEMINI_KEY: providerKey, CLICKY_OPENROUTER_KEY: " ", ANTHROPIC_API_KEY: providerKey,
  });
  for (const token of ["", "wrong", providerKey]) {
    const denied = await audit(token);
    assert.equal(denied.status, 401);
    assert.deepEqual(await denied.json(), { error: "Unauthorized" });
  }
  const response = await audit();
  assert.equal(response.status, 200);
  assert.equal(response.headers.get("cache-control"), "no-store");
  assert.deepEqual(await response.json(), { providers: ["gemini"] });
  assert.equal((await audit(authorization, "https://clicky.test/chat")).status, 404);
  assert.equal(outgoing.length, 0);
});

test("discovery never exposes the legacy key or contacts a vendor", async context => {
  const legacy = fixture(context);
  assert.deepEqual(await (await legacy.audit()).json(), { providers: [] });
  assert.equal(legacy.outgoing.length, 0);
  const disabled = fixture(context, { CLICKY_GATEWAY_TOKEN: "missing" });
  assert.equal((await disabled.audit("missing")).status, 503);
  assert.equal(disabled.outgoing.length, 0);
});

test("the Windows path requires authentication and strictly bounded text", async context => {
  const { post, outgoing } = fixture(context);
  assert.equal((await post(chat, { authorization: "" })).status, 401);
  assert.equal((await post(chat, { authorization: "Bearer incorrect" })).status, 401);
  assert.equal((await post(chat, { "content-type": "text/plain" })).status, 415);
  assert.equal((await post("x".repeat(48 * 1024 + 1))).status, 413);
  for (const payload of [
    "{", null, { ...chat, tools: [] }, { ...chat, stream: false }, { ...chat, model: "" },
    { ...chat, messages: [...chat.messages, chat.messages[1]] },
    { ...chat, messages: [chat.messages[0], { role: "user", content: "x".repeat(4097) }] },
    { ...chat, messages: [chat.messages[0], { role: "user", content: [{ type: "image_url" }] }] },
    { ...chat, messages: [chat.messages[0], { ...chat.messages[1], audio: "buffer" }] },
    { ...chat, messages: chat.messages.toReversed() },
  ]) {
    assert.equal((await post(payload)).status, 400);
  }
  assert.equal(outgoing.length, 0);
});

test("previous text exchanges are optional, limited and scoped to one request", async context => {
  const { post, outgoing } = fixture(context);
  const [instruction] = chat.messages;
  const previous = { role: "user", content: "å".repeat(600) };
  const answer = { role: "assistant", content: "å".repeat(2048) };
  const current = { role: "user", content: "å".repeat(4096) };
  const messages = [instruction, previous, answer, current];
  const escaped = JSON.stringify({ ...chat, messages }).replaceAll("å", "\\u00e5");
  assert.equal((await post(escaped)).status, 200);
  assert.deepEqual(outgoing[0].body.messages, messages);
  const recent = { role: "user", content: "Which game am I playing?" };
  const clarification = { role: "assistant", content: "Do you mean World of Warcraft?" };
  const conversation = [instruction, previous, answer, recent, clarification, current];
  assert.equal((await post({ ...chat, messages: conversation })).status, 200);
  assert.deepEqual(outgoing[1].body.messages, conversation);
  assert.equal((await post(chat)).status, 200);
  assert.deepEqual(outgoing[2].body.messages, chat.messages);
  for (const invalid of [
    [instruction, answer, previous, current],
    [instruction, previous, answer, recent, current],
    [instruction, previous, answer, clarification, recent, current],
    [instruction, previous, answer, recent, instruction, current],
    [instruction, previous, answer, previous, answer, previous, answer, current],
    [instruction, previous, answer, { ...previous, content: previous.content + "a" }, clarification, current],
    [instruction, previous, answer, recent, { ...answer, content: answer.content + "a" }, current],
    [instruction, previous, answer, recent, { ...clarification, tool_calls: [] }, current],
    [instruction, { ...previous, content: previous.content + "a" }, answer, current],
    [instruction, previous, { ...answer, content: answer.content + "a" }, current],
    [instruction, previous, { ...answer, content: " " }, current],
    [instruction, previous, { ...answer, tool_calls: [] }, current],
    [instruction, previous, answer, { ...current, content: current.content + "a" }],
  ]) {
    assert.equal((await post({ ...chat, messages: invalid })).status, 400);
  }
  assert.equal(outgoing.length, 3);
});

test("a Windows-only deployment never registers the legacy macOS routes", async context => {
  const { post, outgoing } = fixture(context, {
    ANTHROPIC_API_KEY: providerKey, ASSEMBLYAI_API_KEY: providerKey, ELEVENLABS_API_KEY: providerKey,
  });
  for (const path of ["/chat", "/tts", "/transcribe-token", "/v1/other"]) {
    assert.equal((await post(chat, {}, "https://clicky.test" + path)).status, 404);
    assert.equal((await post(chat, { authorization: "" }, "https://clicky.test" + path)).status, 404);
  }
  assert.equal(outgoing.length, 0);
});

test("missing gateway credentials disable only the Windows route on existing mixed deployments", async context => {
  const { post, outgoing } = fixture(context,
    { CLICKY_GATEWAY_TOKEN: "", ANTHROPIC_API_KEY: providerKey }, undefined, sharedWorker);
  assert.equal((await post(chat)).status, 503);
  assert.equal(outgoing.length, 0);
  assert.equal((await post(chat, { authorization: "" }, "https://clicky.test/chat")).status, 200);
  assert.equal(outgoing[0].url, "https://api.anthropic.com/v1/messages");
});

test("an arbitrary upstream is never allowed", async context => {
  const { post, outgoing } = fixture(context, { CLICKY_PROVIDER: "https://example.invalid" });
  assert.equal((await post(chat)).status, 503);
  for (const value of ["https://example.invalid", "openai, gemini", "other", ""]) {
    assert.equal((await post(chat, { "X-Clicky-Provider": value })).status, 400);
  }
  assert.equal(outgoing.length, 0);
});

test("a provider selection never borrows the default key or another provider's key", async context => {
  const { post, outgoing } = fixture(context, { CLICKY_GEMINI_KEY: randomBytes(32).toString("hex") });
  for (const value of ["openai", "openrouter"]) {
    assert.equal((await post(chat, { "X-Clicky-Provider": value })).status, 503);
  }
  assert.equal((await post(chat, { authorization: "", "X-Clicky-Provider": "gemini" })).status, 401);
  assert.equal(outgoing.length, 0);
});

const destinations = [
  ["openai", "https://api.openai.com/v1/chat/completions"],
  ["gemini", "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions"],
  ["openrouter", "https://openrouter.ai/api/v1/chat/completions"],
];

test("named providers work without a default and never become an implicit default", async context => {
  const { post, outgoing } = fixture(context, {
    CLICKY_PROVIDER: "", CLICKY_PROVIDER_KEY: "", CLICKY_GEMINI_KEY: providerKey,
  });
  assert.equal((await post(chat, { "X-Clicky-Provider": "gemini" })).status, 200);
  assert.equal((await post(chat)).status, 503);
  assert.equal(outgoing.length, 1);
});

const automatic = { ...chat, model: "auto-fast" };
const useOpenAI = { "X-Clicky-Provider": "openai" };
const routerModel = {
  id: "google/gemini-3.5-flash-lite",
  architecture: { input_modalities: ["text"], output_modalities: ["text"] },
  endpoints: ["/api/v1/chat/completions"],
  supported_parameters: ["max_tokens"],
};

const visionHeader = { "X-Clicky-Image": "jpeg" };
const question = { type: "text", text: "Hvordan fullfører jeg dette oppdraget?" };
const metadata = { type: "text", text: "World of Warcraft · Local match unavailable" };
// The Worker checks the envelope and byte bounds. Pixel decoding belongs to the provider.
function jpeg(size = 16) {
  const bytes = Buffer.alloc(size, 0xfe);
  bytes.set([0xff, 0xd8, 0xff]);
  bytes.set([0xff, 0xd9], size - 2);
  return "data:image/jpeg;base64," + bytes.toString("base64");
}
const part = url => ({ type: "image_url", image_url: { url } });
function visual(content = [question, metadata, part(jpeg())], history = []) {
  return { ...chat, messages: [chat.messages[0], ...history, { role: "user", content }] };
}

test("the limit is ten text pairs and 4,000 units before the current text or visual question", async context => {
  const { post, outgoing } = fixture(context, { CLICKY_OPENAI_KEY: providerKey });
  const full = Array.from({ length: 10 }, (_, index) => [
    { role: "user", content: "æ".repeat(150) + index },
    { role: "assistant", content: "ø".repeat(248) + index },
  ]).flat();
  const overflow = [...full.slice(0, -1), { role: "assistant", content: "ø".repeat(250) }];
  const extra = Array.from({ length: 11 }, () => [chat.messages[1], { role: "assistant", content: "OK" }]).flat();
  const current = { ...question, text: "å".repeat(4096) };
  for (const withImage of [false, true]) {
    const headers = withImage ? visionHeader : {};
    const conversation = turns => withImage
      ? visual([current, metadata, part(jpeg())], turns)
      : { ...chat, messages: [chat.messages[0], ...turns, { role: "user", content: current.text }] };
    const payload = conversation(full);
    assert.equal((await post(payload, headers)).status, 200);
    assert.deepEqual(outgoing.at(-1).body.messages, payload.messages);
    for (const turns of [extra, overflow, full.slice(1), [...full.slice(0, -1), { role: "system", content: "OK" }]]) {
      const invalid = { ...conversation(turns), model: "auto-fast" };
      assert.equal((await post(invalid, { ...headers, ...useOpenAI })).status, 400);
    }
  }
  assert.equal(outgoing.length, 2);
});

test("a fresh inline window JPEG accompanies two text exchanges and never leaks into follow-ups", async context => {
  const { post, outgoing } = fixture(context, {
    CLICKY_OPENAI_KEY: providerKey, CLICKY_GEMINI_KEY: providerKey, CLICKY_OPENROUTER_KEY: providerKey,
  });
  const previous = [
    chat.messages[1], { role: "assistant", content: "Your quest tracker." },
    { role: "user", content: "Hvilket spill er det?" }, { role: "assistant", content: "World of Warcraft." },
  ];
  for (const [provider, url] of destinations) {
    const payload = visual(undefined, previous);
    assert.equal((await post(payload, { ...visionHeader, "X-Clicky-Provider": provider })).status, 200);
    const sent = outgoing.at(-1);
    assert.equal(sent.url, url);
    assert.equal(sent.headers.has("X-Clicky-Image"), false);
    assert.deepEqual(sent.body.messages, payload.messages);
  }
  const limit = visual([question, metadata, part(jpeg(2 * 1024 * 1024))]);
  assert.equal((await post(limit, visionHeader)).status, 200);
  assert.deepEqual(outgoing.at(-1).body.messages, limit.messages);
  assert.equal((await post(chat)).status, 200);
  assert.deepEqual(outgoing.at(-1).body.messages, chat.messages);
  assert.equal(outgoing.length, 5);
});

test("malformed or misplaced visual data stops before any catalog or chat request", async context => {
  const { post, outgoing } = fixture(context, { CLICKY_OPENAI_KEY: providerKey });
  const image = part(jpeg());
  const headers = { ...visionHeader, ...useOpenAI };
  assert.equal((await post(visual(), useOpenAI)).status, 400);
  assert.equal((await post(visual(), { ...headers, authorization: "" })).status, 401);
  assert.equal((await post(visual(), { ...headers, "X-Clicky-Image": "png" })).status, 400);
  assert.equal((await post(chat, headers)).status, 400);
  assert.equal((await post("x".repeat(3 * 1024 * 1024), headers)).status, 413);
  assert.equal((await post(visual(undefined, [visual().messages[1], { role: "assistant", content: "OK" }]), headers)).status, 400);
  const pair = [chat.messages[1], { role: "assistant", content: "OK" }];
  for (const history of [
    [visual().messages[1], pair[1], ...pair],
    [...pair, visual().messages[1], pair[1]],
    [...pair, pair[0], { role: "assistant", content: [image] }],
    [...pair, ...pair, ...pair, pair[0], { role: "assistant", content: [image] }],
  ]) assert.equal((await post({ ...visual(undefined, history), model: "auto-fast" }, headers)).status, 400);
  for (const content of [
    [question, image], [question, image, metadata], [question, metadata, image, image],
    [{ ...question, text: " " }, metadata, image], [{ ...question, text: "x".repeat(4097) }, metadata, image],
    [question, { ...metadata, text: "x".repeat(513) }, image], [question, { ...metadata, text: "app\nspoof" }, image],
    [question, metadata, { ...image, extra: true }], [question, { ...metadata, role: "system" }, image],
    [question, metadata, { type: "image_url", image_url: { ...image.image_url, detail: "high" } }],
    ...["https://example.invalid/x.jpg", "data:image/png;base64,/9j//9k=", "data:image/jpeg;base64,/9j/AAA=",
      "data:image/jpeg;base64,/9j//9l=", "data:image/jpeg;base64,/9j//*==", "data:image/jpeg;base64,YWJj/9k=",
      jpeg(2 * 1024 * 1024 + 1)].map(url => [question, metadata, part(url)]),
  ]) {
    assert.equal((await post({ ...visual(content), model: "auto-fast" }, headers)).status, 400);
  }
  assert.equal(outgoing.length, 0);
});

test("OpenRouter automatic vision selection cannot reuse a text-only model or replay a rejected frame", async context => {
  const vision = { ...routerModel, id: "example/vision", architecture: {
    input_modalities: ["text", "image"], output_modalities: ["text"],
  } };
  const { post, outgoing } = fixture(context, { CLICKY_OPENROUTER_KEY: providerKey }, request =>
    request.method === "GET" ? Response.json({ data: [routerModel, vision] }) : Response.json({ choices: [] }));
  const headers = { "X-Clicky-Provider": "openrouter" };
  const payload = { ...visual(), model: "auto-fast" };
  for (const isVisual of [false, true, false, true]) {
    const result = await post(isVisual ? payload : automatic, isVisual ? { ...headers, ...visionHeader } : headers);
    assert.equal(result.status, 200);
    assert.equal(outgoing.at(-1).body.model, isVisual ? vision.id : routerModel.id);
    assert.deepEqual(outgoing.at(-1).body.messages, (isVisual ? payload : automatic).messages);
  }
  assert.equal(outgoing.filter(item => item.method === "GET").length, 2);
  const noVision = fixture(context, { CLICKY_OPENROUTER_KEY: providerKey }, () => Response.json({ data: [routerModel] }));
  assert.equal((await noVision.post(payload, { ...headers, ...visionHeader })).status, 503);
  assert.deepEqual(noVision.outgoing.map(item => item.method), ["GET"]);
  const rejected = fixture(context, { CLICKY_OPENROUTER_KEY: providerKey }, request => request.method === "GET" ?
    Response.json({ data: [vision] }) : Response.json({ error: "Image unsupported" }, { status: 400 }));
  assert.equal((await rejected.post(payload, { ...headers, ...visionHeader })).status, 502);
  assert.deepEqual(rejected.outgoing.map(item => item.method), ["GET", "POST"]);
});

test("auto-fast requires an authenticated valid chat with an explicit configured provider", async context => {
  const { post, audit, outgoing } = fixture(context, { CLICKY_OPENAI_KEY: providerKey });
  assert.equal((await audit()).status, 200);
  assert.equal((await post(automatic)).status, 400);
  assert.equal((await post(automatic, { "X-Clicky-Provider": "gemini" })).status, 503);
  assert.equal((await post(automatic, { ...useOpenAI, authorization: "" })).status, 401);
  assert.equal((await post({ ...automatic, tools: [] }, useOpenAI)).status, 400);
  assert.equal(outgoing.length, 0);
});

test("auto-fast only uses eligible discovered chat models, and isolates each provider and manual choice", async context => {
  const bindings = {
    CLICKY_OPENAI_KEY: providerKey, CLICKY_GEMINI_KEY: randomBytes(32).toString("hex"),
    CLICKY_OPENROUTER_KEY: randomBytes(32).toString("hex"),
  };
  const catalogs = [
    [{ id: "gpt-5.4-mini" }, { id: "gpt-6.1-terra" }, { id: "gpt-6-luna" }, { id: "gpt-5.6-luna" }],
    [{ id: "gemini-3.1-flash-lite" }, { id: "gemini-4-hydrogen" }, { id: "gemini-3.5-flash-lite" }],
    [
      { ...routerModel, id: "openrouter/auto" }, { ...routerModel, id: "private/preset:free" },
      { ...routerModel, id: "example/tool", endpoints: ["/api/v1/responses"] },
      { ...routerModel, id: "example/image", architecture: { input_modalities: ["text"], output_modalities: ["image"] } },
      routerModel, { ...routerModel, id: "openai/gpt-6-luna" },
    ],
  ];
  const expected = [
    { model: "gpt-6-luna", reasoning_effort: "none", max_completion_tokens: 1024 },
    { model: "gemini-3.5-flash-lite", reasoning_effort: "minimal", max_tokens: 1024 },
    { model: routerModel.id, provider: { sort: "latency", allow_fallbacks: false }, max_tokens: 1024 },
  ];
  const { post, outgoing } = fixture(context, bindings, request => request.method === "GET" ?
    Response.json({ data: catalogs.shift(), endpoint: "https://example.invalid" }) : Response.json({ choices: [] }));
  for (const [index, [provider, url]] of destinations.entries()) {
    const headers = { "X-Clicky-Provider": provider };
    const auth = "Bearer " + bindings["CLICKY_" + provider.toUpperCase() + "_KEY"];
    assert.equal((await post(automatic, headers)).status, 200);
    const discovery = outgoing.at(-2);
    const path = provider === "openrouter" ? "models/user?output_modalities=text&sort=latency-low-to-high&limit=100" : "models";
    assert.equal(discovery.url, url.replace("chat/completions", path));
    assert.equal(discovery.method, "GET");
    assert.equal(discovery.body, null);
    assert.equal(discovery.headers.get("authorization"), auth);
    assert.equal(discovery.headers.get("x-private-header"), null);
    assert.equal(discovery.headers.get("X-Clicky-Provider"), null);
    assert.equal(outgoing.at(-1).url, url);
    assert.equal(outgoing.at(-1).headers.get("authorization"), auth);
    assert.deepEqual(outgoing.at(-1).body, { ...chat, ...expected[index] });
    assert.equal((await post(automatic, headers)).status, 200);
    assert.deepEqual(outgoing.at(-1).body, { ...chat, ...expected[index] });
    assert.equal((await post(chat, headers)).status, 200);
    assert.deepEqual(outgoing.at(-1).body, {
      ...chat, [provider === "openai" ? "max_completion_tokens" : "max_tokens"]: 1024,
    });
  }
  assert.equal(outgoing.filter(request => request.method === "GET").length, 3);
  assert.equal(outgoing.filter(request => request.method === "POST").length, 9);
});

test("missing, malformed, oversized or redirected model lists fail closed without disclosing chat or secrets", async context => {
  const replies = [
    () => new Response(providerKey, { status: 307, headers: { location: "https://example.invalid" } }),
    () => Response.json({ data: [{ id: "gpt-6-luna" }] }, { status: 401 }),
    () => new Response("{", { headers: { "content-type": "application/json" } }),
    () => new Response('{"data":[{"id":"gpt-6-luna"}]}'),
    () => Response.json({ data: [{ id: "gpt-6-luna" }], extra: "x".repeat(512 * 1024) }),
    () => Response.json({ data: [
      null, { id: 1 }, { id: "gpt-6-luna\n" }, { id: "gpt-6-luna-preview" }, { id: "gemini-3.5-flash-lite" },
      { id: "gpt-6-luna", shutdown_date: "2027-01-01" }, { id: "gpt-4o-mini-tts" }, { id: "gpt-image-1-mini" },
    ] }),
  ];
  const attempts = replies.length;
  const { post, outgoing } = fixture(context, { CLICKY_OPENAI_KEY: providerKey }, () => replies.shift()());
  for (let attempt = 0; attempt < attempts; attempt++) {
    const response = await post(automatic, useOpenAI);
    assert.equal(response.status, 503);
    assert.equal(response.headers.get("cache-control"), "no-store");
    assert.deepEqual(await response.json(), { error: "No eligible fast chat model available" });
  }
  assert.equal(outgoing.length, attempts);
  assert.ok(outgoing.every(request => request.method === "GET" && request.body === null));
});

test("a rejected auto-fast model is forgotten for the next request without replaying this one", async context => {
  const models = ["gpt-6-luna", "gpt-6.1-terra"];
  const { post, outgoing } = fixture(context, { CLICKY_OPENAI_KEY: providerKey }, request =>
    request.method === "GET" ? Response.json({ data: [{ id: models.shift() }] }) :
      Response.json({ choices: [] }, { status: models.length ? 404 : 200 }), sharedWorker);
  assert.equal((await post(automatic, useOpenAI)).status, 502);
  assert.equal(outgoing.length, 2);
  assert.equal(outgoing[1].body.model, "gpt-6-luna");
  assert.equal((await post(automatic, useOpenAI)).status, 200);
  assert.equal(outgoing.length, 4);
  assert.equal(outgoing[3].body.model, "gpt-6.1-terra");
});

test("auto-fast refreshes off the warm path, expires, and isolates key rotation in the same Worker", async context => {
  // Test-only wrapper to advance the clock and rotate secrets without replacing the isolate.
  const script = await build({
    stdin: { resolveDir: process.cwd(), contents: `
      import windows from "./src/windows";
      let now = 0;
      Date.now = () => now;
      export default {
        async fetch(request, env, ctx) {
          now += Number(request.headers.get("test-seconds")) * 1000;
          const key = request.headers.has("test-rotate") ? env.NEW_KEY : env.CLICKY_OPENAI_KEY;
          const background = [];
          const result = await windows.fetch(request, { ...env, CLICKY_OPENAI_KEY: key }, {
            waitUntil(job) { background.push(job); ctx.waitUntil(job); }
          });
          await Promise.all(background);
          result.headers.set("test-background", String(background.length));
          return result;
        }
      }
    ` },
    bundle: true, format: "esm", write: false,
  });
  const newKey = randomBytes(32).toString("hex");
  const models = ["gpt-6-luna", "gpt-6.1-terra", "gpt-5.4-mini", "gpt-5.6-luna"];
  const { post, outgoing } = fixture(context, { CLICKY_OPENAI_KEY: providerKey, NEW_KEY: newKey },
    request => request.method === "GET" ? Response.json({ data: [{ id: models.shift() }] }) : Response.json({ choices: [] }),
    script.outputFiles[0].text);
  for (const [seconds, model, background, rotated] of [
    [0, "gpt-6-luna", "0"], [60, "gpt-6-luna", "1"], [1, "gpt-6.1-terra", "0"],
    [300, "gpt-5.4-mini", "0"], [0, "gpt-5.6-luna", "0", true],
  ]) {
    const response = await post(automatic, {
      ...useOpenAI, "test-seconds": String(seconds), ...(rotated ? { "test-rotate": "yes" } : {}),
    });
    assert.equal(response.status, 200);
    assert.equal(response.headers.get("test-background"), background);
    assert.equal(outgoing.filter(request => request.method === "POST").at(-1).body.model, model);
  }
  const lookups = outgoing.filter(request => request.method === "GET");
  assert.equal(lookups.length, 4);
  assert.equal(lookups.at(-1).headers.get("authorization"), "Bearer " + newKey);
});

test("each request routes to the selected vendor with its own key and completion settings", async context => {
  const bindings = {
    CLICKY_OPENAI_KEY: randomBytes(32).toString("hex"),
    CLICKY_GEMINI_KEY: randomBytes(32).toString("hex"),
    CLICKY_OPENROUTER_KEY: randomBytes(32).toString("hex"),
    CLICKY_PROVIDER_KEY: "",
  };
  const { post, outgoing } = fixture(context, bindings);
  for (const [provider, url] of destinations) {
    assert.equal((await post(chat, { "X-Clicky-Provider": provider })).status, 200);
    const request = outgoing.at(-1);
    assert.equal(request.url, url);
    assert.equal(request.headers.get("authorization"), "Bearer " + bindings["CLICKY_" + provider.toUpperCase() + "_KEY"]);
    assert.equal(request.headers.get("X-Clicky-Provider"), null);
    assert.deepEqual(request.body, {
      ...chat, [provider === "openai" ? "max_completion_tokens" : "max_tokens"]: 1024,
    });
  }
  assert.equal((await post(chat)).status, 200);
  assert.equal(outgoing.at(-1).headers.get("authorization"), "Bearer " + bindings.CLICKY_OPENAI_KEY);
  assert.equal(outgoing.length, destinations.length + 1);
});

for (const [provider, url] of destinations) {
  test(provider + " uses a separate provider credential and streams the first event before completion",
    { timeout: 10000 }, async context => {
      let stream;
      const encoder = new TextEncoder();
      const firstEvent = 'data: {"choices":[{"delta":{"content":"Hello"}}]}\n\n';
      const { post, outgoing } = fixture(context, { CLICKY_PROVIDER: provider }, () => {
        const body = new ReadableStream({
          start(controller) {
            stream = controller;
            controller.enqueue(encoder.encode(firstEvent));
          },
        });
        return new Response(body, { headers: { "content-type": "text/event-stream", "x-private": "private" } });
      });
      const response = await post(chat);
      const reader = response.body.getReader();
      const firstChunk = await reader.read();
      stream.enqueue(encoder.encode("data: [DONE]\n\n"));
      stream.close();
      assert.equal(response.status, 200);
      assert.equal(response.headers.get("content-type"), "text/event-stream");
      assert.equal(response.headers.get("x-private"), null);
      assert.equal(new TextDecoder().decode(firstChunk.value), firstEvent);
      assert.equal(new TextDecoder().decode((await reader.read()).value), "data: [DONE]\n\n");
      assert.equal(outgoing.length, 1);
      assert.equal(outgoing[0].url, url);
      assert.equal(outgoing[0].headers.get("authorization"), "Bearer " + providerKey);
      assert.equal(outgoing[0].headers.get("x-private-header"), null);
      assert.deepEqual(outgoing[0].body, {
        ...chat, [provider === "openai" ? "max_completion_tokens" : "max_tokens"]: 1024,
      });
    });
}

test("redirects and upstream errors never echo secrets or trigger a second request", async context => {
  const { post, outgoing } = fixture(context, {}, () =>
    new Response(providerKey, { status: 307, headers: { location: "https://example.invalid" } }));
  const response = await post(chat);
  assert.equal(response.status, 502);
  assert.equal((await response.text()).includes(providerKey), false);
  assert.equal(outgoing.length, 1);
});
