# Optional Windows gateway

Glide works without a Worker. In **Settings → AI provider**, you can stay with **Glide only**, select a signed-in client or use a local model server. For OpenAI, Google Gemini or OpenRouter through a gateway, the [Windows Worker](wrangler.windows.toml) stores vendor keys separately from Glide.

The gateway receives the question and a short system instruction. **Ask automatically** lets Glide send eligible questions to your selected provider when local matching falls short. Turn it off under **Settings → AI provider** to review each handoff. A follow-up can include up to ten recent question and answer pairs as text, oldest first. This can include the words from an earlier visual exchange. Previous screenshots stay out of the request. The Worker keeps no conversation state and accepts no microphone audio.

## Questions about the current window

Use **Include a screenshot for screen questions** in the same settings to control image sharing. A visual question such as “How do I finish the quest on screen?” can include one fresh JPEG of the app window and a short description of the local context. For a follow-up such as “What version am I playing?”, the model can use the current app identity and any available executable build information. A file version alone may be insufficient to identify the game patch or edition. The image may show private content such as in-game chat or notifications inside the app. Text-only questions, previous turns and screen planning requests carry no images.

Update your Windows Worker before using this feature and select a vision-capable model. The app sends the question, a separate app context text part and an inline JPEG as the final user message. It follows the Chat Completions image format for [OpenAI](https://developers.openai.com/api/docs/guides/images-vision?api-mode=chat), [Gemini](https://aistudio.google.com/docs/openai) and [OpenRouter](https://openrouter.ai/collections/vision-models). Local servers and custom gateways must support the same format. Some third-party servers can ignore images. A rejected request stops without resending it as text or switching providers. Glide treats visual answers as guidance only.

## Discover available providers

In **Settings → AI provider**, Glide lists the models a server advertises at `GET /v1/models` on `127.0.0.1`. It checks the standard ports for [Ollama](https://docs.ollama.com/api/openai-compatibility) (11434) and [LM Studio](https://lmstudio.ai/docs/developer/openai-compat/models) (1234). Discovery sends no credentials, conversation or audio to these ports. A port number alone cannot identify the software or tell you where the model runs. A local server can forward approved questions online.

Choose **Local models and gateways** to select a detected server and model. If the list is empty, start the server, load a chat model and choose **Refresh**. For a different server, choose **Custom gateway**, enter the full chat completions URL and model ID, and supply an access token only if that server requires one.

## Run the gateway locally

In `worker/`, install the pinned packages with `npm ci`. Create or update the ignored `.dev.vars` file beside `wrangler.windows.toml`. Set a gateway token and add only the keys for the providers you want to enable. Preserve any existing macOS settings.

| Name | Value |
| --- | --- |
| `CLICKY_GATEWAY_TOKEN` | A separate random token of at least 32 characters. Use a password manager to generate 64 hex characters. Anyone with it can use the gateway at your expense. |
| `CLICKY_OPENAI_KEY` | Optional OpenAI key. |
| `CLICKY_GEMINI_KEY` | Optional Google Gemini key. |
| `CLICKY_OPENROUTER_KEY` | Optional OpenRouter key. |
| `CLICKY_PROVIDER` | Optional default for clients that omit the provider. Choose `openai`, `gemini` or `openrouter`. |

Start the Windows Worker from `worker/` and leave it running while using Glide. A local Worker still sends requests to the selected provider.

```powershell
npm run dev -- --config wrangler.windows.toml --ip 127.0.0.1 --port 8787
```

## Connect Glide

1. Open **Settings → AI provider → Local models and gateways** and select the vendor.
2. Use `http://127.0.0.1:8787/v1/chat/completions` for the local Worker or your hosted HTTPS URL ending in `/v1/chat/completions`.
3. Enter the gateway token and choose **Check providers**. Glide sends an authenticated `GET` to that same URL. The check lists configured keys without contacting vendors. It cannot verify credit, key validity or model access.
4. Choose the model and select **Save provider**. New OpenAI and Gemini setups start with `auto-fast`. For OpenRouter, type a model ID or explicitly enter `auto-fast` to opt into dynamic model and host selection. Existing model IDs stay pinned.

Windows protects the saved token for your account and exact endpoint. Changing the URL clears the token field. If you previously relied on the `CLICKY_GATEWAY_TOKEN` environment variable on Windows, enter the token in Glide once and save. Only the Worker reads that variable now. Keep vendor API keys on the gateway.

Each explicit vendor choice sends an `X-Clicky-Provider` header with the lowercase name. The Worker uses only the corresponding named key. A missing key returns HTTP 503 without contacting a provider. Unsupported names return HTTP 400. Older or third-party gateways can ignore the header and use a different vendor. Use a gateway you control and update it before selecting a vendor.

For the gateway default, omit the header. The Worker uses the named key for `CLICKY_PROVIDER`. Existing single-provider installations can still use `CLICKY_PROVIDER_KEY` for the default if that named key is absent. When switching to provider selection, move the legacy key to the matching named secret and remove the legacy key before changing the default.

## Automatic model selection

Use `auto-fast` with the updated Windows Worker and a named provider. A fixed model ID skips model discovery and keeps its existing request settings. Use a fixed ID for the gateway default, older Workers and custom servers.

For an `auto-fast` question or planning turn, the Worker checks the selected provider’s catalog using that provider’s key. The catalog request contains no messages or images. The Worker sends the current request to one model and never retries it through another route.

- For [OpenAI](https://developers.openai.com/api/reference/resources/models/methods/list), the Worker looks for Luna, then Terra, then mini, starting at GPT-5.4. It requests [no reasoning](https://developers.openai.com/api/docs/models/gpt-6-luna) to reduce delay.
- For [Gemini](https://aistudio.google.com/docs/choosing-a-model), the Worker looks for Flash-Lite, then Hydrogen, then Flash, starting at Gemini 3. It requests the [lowest supported thinking level](https://aistudio.google.com/docs/openai#thinking).
- For OpenRouter, the Worker requests the first 100 text models in the [account-filtered catalog](https://openrouter.ai/docs/api/api-reference/models/list-models-filtered-by-user-provider-preferences-privacy-settings-and-guardrails), sorted by recent median latency. It takes the first eligible text chat model, requests [low time to first token](https://openrouter.ai/docs/guides/routing/provider-selection) and disables provider fallbacks. **Models, hosting providers and prices can vary.** Check your OpenRouter privacy and spending settings before opting in.

OpenAI and Gemini selection favors the newest numbered version in each family and skips previews, snapshots and models with a listed shutdown date. These are speed preferences. Actual response time varies with availability, workload and network conditions.

On a cold request the Worker allows up to three seconds for a model lookup. It stores separate choices for text and visual questions. OpenRouter visual requests require a listed model that accepts both text and image inputs. Each Worker instance keeps only the selected model ID, a credential fingerprint and expiration times in memory per provider and input type. After one minute, the next automatic request uses the cached choice while refreshing it in the background. At five minutes or after a credential change, a fresh lookup is required. If a lookup fails or finds no eligible model, the Worker clears that choice. Without a valid choice it returns HTTP 503 before sending the question or image. A rejected chat also clears its cached choice for the next request.

## Hosting and limits

Use `wrangler.windows.toml` for both deployment and [Cloudflare secrets](https://developers.cloudflare.com/workers/configuration/secrets/). Run these commands in `worker/`, substituting the vendor key names you need. Enter each value at the prompt. The route stays unavailable until the gateway token is configured.

```powershell
npm run deploy -- --config wrangler.windows.toml
npx wrangler secret put CLICKY_GATEWAY_TOKEN --config wrangler.windows.toml
npx wrangler secret put CLICKY_OPENAI_KEY --config wrangler.windows.toml
```

The `glide-windows` Worker serves only authenticated discovery and chat at `/v1/chat/completions`. The original `wrangler.toml` deployment also exposes the macOS routes `/chat`, `/tts` and `/transcribe-token`. Those routes accept requests without the Windows token. Keep Windows and macOS deployments separate and set an appropriate provider spending limit.

The Worker accepts streamed text chat requests up to 48 KiB. It caps the system instruction at 1,024 UTF-16 units, the current request at 4,096 and the model ID at 128. The combined history budget is 4,000 UTF-16 units across up to ten earlier pairs. Each pair can contain up to 600 units for the user question and 2,048 for the assistant answer. These limits apply to both text and image requests. Update older Windows Workers before using this feature. They reject requests with more than one previous pair.

The Worker sets a 1,024-token completion budget. It supports the [OpenAI](https://developers.openai.com/api/reference/resources/chat), [Gemini](https://ai.google.dev/gemini-api/docs/openai) and [OpenRouter](https://openrouter.ai/docs/api/reference/overview) chat APIs at fixed endpoints.

Visual requests use the `X-Clicky-Image: jpeg` header. The Worker requires one single-line context part up to 512 UTF-16 units and one `data:image/jpeg;base64,` URL. It allows up to 2 MiB of JPEG bytes plus base64 overhead above the 48 KiB body budget. It checks the base64 alphabet, padding, size and JPEG markers. It never fetches an image URL. The Worker removes the routing headers before forwarding the request.

## Check without provider access

Run `npm run typecheck` and `npm test` in `worker/` with Node 22 or 24. Tests run both entry points in Miniflare and intercept all outbound requests. They check Windows route isolation, provider discovery, automatic selection, bounded text history, image integrity, rejection of malformed or misplaced images and first-event streaming.
