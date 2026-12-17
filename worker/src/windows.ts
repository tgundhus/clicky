export interface WindowsBindings {
  CLICKY_PROVIDER?: string;
  CLICKY_PROVIDER_KEY?: string;
  CLICKY_OPENAI_KEY?: string;
  CLICKY_GEMINI_KEY?: string;
  CLICKY_OPENROUTER_KEY?: string;
  CLICKY_GATEWAY_TOKEN?: string;
}

// Bind each allowed destination to exactly one provider secret.
function providerFor(name: string, env: WindowsBindings) {
  switch (name) {
    case "openai":
      return { root: "https://api.openai.com/v1/", key: env.CLICKY_OPENAI_KEY };
    case "gemini":
      return { root: "https://generativelanguage.googleapis.com/v1beta/openai/", key: env.CLICKY_GEMINI_KEY };
    case "openrouter":
      return { root: "https://openrouter.ai/api/v1/", key: env.CLICKY_OPENROUTER_KEY };
  }
}

const maximumRequestBytes = 48 * 1024;
const maximumImageBytes = 2 * 1024 * 1024;
const maximumBase64Length = 4 * Math.ceil(maximumImageBytes / 3);
const maximumPriorTurns = 10;
const maximumHistoryUnits = 4000;

function reject(status: number, error: string): Response {
  return Response.json({ error }, { status, headers: { "cache-control": "no-store" } });
}

async function authorized(request: Request, token: string): Promise<boolean> {
  const encoder = new TextEncoder();
  const [actual, expected] = await Promise.all([
    crypto.subtle.digest("SHA-256", encoder.encode(request.headers.get("authorization") ?? "")),
    crypto.subtle.digest("SHA-256", encoder.encode("Bearer " + token)),
  ]);
  return crypto.subtle.timingSafeEqual(actual, expected);
}

// Count the bytes received, even if the request has no Content-Length.
async function readBody(message: Request | Response, remainingBytes: number): Promise<string | null> {
  if (!message.body) return "";
  const reader = message.body.getReader();
  const decoder = new TextDecoder("utf-8", { fatal: true, ignoreBOM: false });
  let text = "";
  while (true) {
    const { value, done } = await reader.read();
    if (done) return text + decoder.decode();
    remainingBytes -= value.byteLength;
    if (remainingBytes < 0) {
      await reader.cancel();
      return null;
    }
    text += decoder.decode(value, { stream: true });
  }
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function isMessage(value: unknown, role: string, limit: number): value is { role: string; content: string } {
  return isRecord(value) && Object.keys(value).length === 2 &&
    value.role === role && typeof value.content === "string" &&
    value.content.length <= limit && value.content.trim().length > 0;
}

function isInlineJpeg(value: unknown): boolean {
  const prefix = "data:image/jpeg;base64,";
  if (typeof value !== "string" || !value.startsWith(prefix + "/9j/")) return false;
  const encoded = value.slice(prefix.length);
  if (encoded.length < 8 || encoded.length > maximumBase64Length || encoded.length % 4 !== 0 ||
      !/^[A-Za-z0-9+/]+={0,2}$/.test(encoded)) return false;
  // /9j/ is FF D8 FF. Decode only the last two groups to check the end
  // marker, padding and byte count without buffering a second image.
  const tail = encoded.slice(-8);
  const bytes = atob(tail);
  return bytes.endsWith("\xff\xd9") && btoa(bytes) === tail &&
    (encoded.length - tail.length) / 4 * 3 + bytes.length <= maximumImageBytes;
}

function isVisualQuestion(message: unknown): boolean {
  if (!isRecord(message) || Object.keys(message).length !== 2 || message.role !== "user" ||
      !Array.isArray(message.content) || message.content.length !== 3) return false;
  const [question, metadata, image] = message.content;
  return isRecord(question) && Object.keys(question).length === 2 && question.type === "text" &&
    typeof question.text === "string" && question.text.length <= 4096 && question.text.trim().length > 0 &&
    isRecord(metadata) && Object.keys(metadata).length === 2 && metadata.type === "text" &&
    typeof metadata.text === "string" && metadata.text.length <= 512 && metadata.text.trim().length > 0 &&
    !/[\u0000-\u001f\u007f-\u009f\u2028\u2029]/.test(metadata.text) &&
    isRecord(image) && Object.keys(image).length === 2 && image.type === "image_url" &&
    isRecord(image.image_url) && Object.keys(image.image_url).length === 1 && isInlineJpeg(image.image_url.url);
}

function isConversation(messages: unknown, visual: boolean): boolean {
  if (!Array.isArray(messages) || messages.length < 2 || messages.length % 2 !== 0 ||
      messages.length > 2 + 2 * maximumPriorTurns ||
      !isMessage(messages[0], "system", 1024)) return false;
  // Only the final question may have an attachment. Previous turns are text pairs.
  let historyUnits = 0;
  for (let index = 1; index < messages.length - 1; index += 2) {
    const question = messages[index];
    const answer = messages[index + 1];
    if (!isMessage(question, "user", 600) || !isMessage(answer, "assistant", 2048)) return false;
    historyUnits += question.content.length + answer.content.length;
    if (historyUnits > maximumHistoryUnits) return false;
  }
  const current = messages[messages.length - 1];
  return visual ? isVisualQuestion(current) : isMessage(current, "user", 4096);
}

function isChat(value: unknown, visual: boolean): value is { model: string; messages: unknown[]; stream: true } {
  return isRecord(value) && Object.keys(value).length === 3 && value.stream === true &&
    typeof value.model === "string" && /^\S{1,128}$/.test(value.model) &&
    isConversation(value.messages, visual);
}

function fastChatModel(name: string, catalog: unknown, visual: boolean): string | undefined {
  if (!isRecord(catalog) || !Array.isArray(catalog.data) || catalog.error != null) return;
  // The direct APIs do not publish comparable timings. Prefer stable fast text
  // families, then the newest listed version in that family. Never invent an ID.
  const families = name === "openai" ? ["luna", "terra", "mini"] : ["flash-lite", "hydrogen", "flash"];
  const pattern = name === "openai" ? /^gpt-(\d{1,2})(?:\.(\d{1,2}))?-([a-z-]+)$/ :
    /^gemini-(\d{1,2})(?:\.(\d{1,2}))?-([a-z-]+)$/;
  let best: { id: string; family: number; version: number } | undefined;
  for (const model of catalog.data) {
    if (!isRecord(model) || typeof model.id !== "string" || model.id.length > 128 ||
        model.shutdown_date != null || model.expiration_date != null) continue;
    if (visual && Array.isArray(model.input_modalities) && !model.input_modalities.includes("image")) continue;
    if (name === "openrouter") {
      // The account-filtered catalog is already ordered by recent median latency.
      const architecture = model.architecture;
      if (/^[a-z0-9][a-z0-9._-]*\/[a-z0-9][a-z0-9._-]*$/.test(model.id) &&
          !model.id.startsWith("openrouter/") && isRecord(architecture) &&
          Array.isArray(architecture.input_modalities) && architecture.input_modalities.includes("text") &&
          (!visual || architecture.input_modalities.includes("image")) &&
          Array.isArray(architecture.output_modalities) && architecture.output_modalities.length === 1 &&
          architecture.output_modalities[0] === "text" && Array.isArray(model.endpoints) &&
          model.endpoints.includes("/api/v1/chat/completions") && Array.isArray(model.supported_parameters) &&
          model.supported_parameters.includes("max_tokens")) return model.id;
      continue;
    }
    const match = pattern.exec(model.id);
    if (!match) continue;
    const family = families.indexOf(match[3]);
    const version = Number(match[1]) * 100 + Number(match[2] ?? 0);
    // Earlier families don't consistently accept the requested reasoning effort.
    const minimumVersion = name === "openai" ? 5 * 100 + 4 : 3 * 100;
    if (family < 0 || version < minimumVersion) continue;
    if (!best || family < best.family || (family === best.family && version > best.version))
      best = { id: model.id, family, version };
  }
  return best?.id;
}

// At most one model ID per vendor and input type, with no credentials, prompts,
// catalog responses, streams or in-flight promises shared between requests.
interface ModelChoice {
  id: string;
  route: string;
  scope: ArrayBuffer;
  refreshAfter: number;
  expires: number;
}
const choices = new Map<string, ModelChoice>();
const refreshMilliseconds = 60_000;
const lifetimeMilliseconds = 5 * refreshMilliseconds;

async function chooseModel(name: string, root: string, key: string, token: string,
    signal: AbortSignal, ctx: ExecutionContext, visual: boolean): Promise<ModelChoice | undefined> {
  const scope = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(JSON.stringify([token, key])));
  const route = visual ? name + ":image" : name;
  const cached = choices.get(route);
  async function refresh() {
    const path = name === "openrouter" ? "models/user?output_modalities=text&sort=latency-low-to-high&limit=100" : "models";
    let id: string | undefined;
    try {
      const response = await fetch(root + path, {
        redirect: "manual",
        headers: { authorization: "Bearer " + key, accept: "application/json", "cache-control": "no-store" },
        signal: AbortSignal.any([signal, AbortSignal.timeout(3000)]),
      });
      const contentType = response.headers.get("content-type")?.split(";")[0].trim().toLowerCase();
      if (response.status === 200 && contentType === "application/json") {
        const body = await readBody(response, 512 * 1024);
        if (body) id = fastChatModel(name, JSON.parse(body), visual);
      } else {
        await response.body?.cancel();
      }
    } catch {
      // Treat malformed catalogs, timeouts and failures as unavailable.
    }
    const checkedAt = Date.now();
    const next = id ? { id, route, scope, refreshAfter: checkedAt + refreshMilliseconds, expires: checkedAt + lifetimeMilliseconds } : undefined;
    if (choices.get(route) === cached) {
      if (next) choices.set(route, next);
      else choices.delete(route);
    }
    return next;
  }
  const now = Date.now();
  if (!cached || !crypto.subtle.timingSafeEqual(cached.scope, scope) || now >= cached.expires) return refresh();
  if (now >= cached.refreshAfter) {
    cached.refreshAfter = now + refreshMilliseconds;
    ctx.waitUntil(refresh());
  }
  return cached;
}

// A Windows deployment uses this entry point without registering the legacy macOS routes.
export default { fetch: handleWindowsChat };

async function handleWindowsChat(request: Request, env: WindowsBindings, ctx: ExecutionContext): Promise<Response> {
  if (new URL(request.url).pathname !== "/v1/chat/completions") return reject(404, "Not found");
  if (request.method !== "GET" && request.method !== "POST") return reject(405, "Method not allowed");
  const token = env.CLICKY_GATEWAY_TOKEN;
  if (!token || token.trim().length < 32) return reject(503, "Windows gateway unavailable");
  if (!(await authorized(request, token))) return reject(401, "Unauthorized");

  // Discovery uses the same URL and authentication as a chat request. Report only
  // providers that can be selected explicitly. The legacy default key cannot be routed.
  if (request.method === "GET") {
    const providers = ["openai", "gemini", "openrouter"].filter(name => providerFor(name, env)?.key?.trim());
    return Response.json({ providers }, { headers: { "cache-control": "no-store" } });
  }

  const selected = request.headers.get("X-Clicky-Provider");
  const name = selected ?? env.CLICKY_PROVIDER ?? "";
  const provider = providerFor(name, env);
  if (!provider) return reject(selected === null ? 503 : 400, "Unknown provider");
  // Keep existing default deployments working. A client cannot route the legacy key.
  const key = provider.key ?? (selected === null ? env.CLICKY_PROVIDER_KEY : undefined);
  if (!key?.trim()) return reject(503, "Provider unavailable");
  if (request.headers.get("content-type")?.split(";")[0].trim().toLowerCase() !== "application/json") {
    return reject(415, "Expected JSON");
  }

  const image = request.headers.get("X-Clicky-Image");
  if (image !== null && image !== "jpeg") return reject(400, "Unsupported image format");
  const visual = image === "jpeg";
  let chat: unknown;
  try {
    const body = await readBody(request, maximumRequestBytes + (visual ? maximumBase64Length : 0));
    if (body === null) return reject(413, "Request too large");
    chat = JSON.parse(body);
    if (!isChat(chat, visual)) return reject(400, "Invalid chat content");
  } catch {
    return reject(400, "Invalid JSON");
  }

  try {
    let choice: ModelChoice | undefined;
    if (chat.model === "auto-fast") {
      if (selected === null) return reject(400, "Select a provider for auto-fast");
      choice = await chooseModel(name, provider.root, key, token, request.signal, ctx, visual);
      if (!choice) return reject(503, "No eligible fast chat model available");
    }
    const options = !choice ? {} : name === "openrouter" ?
      { model: choice.id, provider: { sort: "latency", allow_fallbacks: false } } :
      { model: choice.id, reasoning_effort: name === "openai" ? "none" : "minimal" };
    const limit = name === "openai" ? { max_completion_tokens: 1024 } : { max_tokens: 1024 };
    const response = await fetch(provider.root + "chat/completions", {
      method: "POST",
      redirect: "manual",
      headers: {
        authorization: "Bearer " + key,
        "content-type": "application/json",
        accept: "text/event-stream",
      },
      body: JSON.stringify({ ...chat, ...options, ...limit }),
      signal: request.signal,
    });
    const contentType = response.headers.get("content-type")?.split(";")[0].trim().toLowerCase();
    if (!response.ok || (contentType !== "text/event-stream" && contentType !== "application/json")) {
      if (choice && choices.get(choice.route) === choice) choices.delete(choice.route);
      await response.body?.cancel();
      return reject(response.status === 429 ? 429 : 502, "Provider did not accept the request");
    }
    return new Response(response.body, {
      headers: { "content-type": contentType, "cache-control": "no-store, no-transform" },
    });
  } catch {
    // Never echo a provider error body, request text, or authorization headers.
    return reject(502, "Provider unavailable");
  }
}
