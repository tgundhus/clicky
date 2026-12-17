# Glide for Windows · beta 9 review

17 December 2026 · Windows x64 · Private test build

**Decision** — Ready for supervised testing with consenting users. Keep automatic sending out of the speech evaluation. A transcription can identify a person correctly and still change what the user wanted to say.

## What changed

- **Bilingual speech.** Glide formerly preferred an English Windows voice even for Norwegian text. It now considers the latest speech metadata, command wording and actual reply. Clear Norwegian replies use a Norwegian voice. No matching voice leaves a readable answer. Automatic language detection is the initial choice for accelerated Whisper. A manual choice takes precedence. CPU-only users can avoid the large cost of detection by selecting one language.
- **Local synthesis.** The optional 149 MB download contains [Talesyntese](https://huggingface.co/rhasspy/piper-voices/tree/614fc090ceb399b07c52e6c9e4c8cc6523a44b9f/no/no_NO/talesyntese/medium), [Alba](https://huggingface.co/rhasspy/piper-voices/tree/614fc090ceb399b07c52e6c9e4c8cc6523a44b9f/en/en_GB/alba/medium), eSpeak NG and notices. A separate process verifies the pack, warms both voices and returns bounded PCM over local pipes. Starting a new recording interrupts playback. The default audio path does not create recordings on disk.
- **Provider readiness.** The app checks the vendor executable on every request. It reuses positive sign-in results for up to 15 seconds, invalidates them on changes and runs independent capability checks together. Manual model choices stay pinned. The automatic Codex path rereads the local catalog on each request and uses the client default if the catalog is unusable or older than a day. This machine listed [Luna](https://developers.openai.com/api/docs/models/gpt-6-luna). Claude uses its [Haiku alias](https://code.claude.com/docs/en/model-config). These are preferences based on available information. No private question was sent to competing models to compare their speed.
- **First answer.** Claude clients supporting partial results and streaming chat gateways can start speech at the first complete sentence. Already heard words cannot be retracted if the stream later fails. Codex waits for its complete answer. A preview never executes an action.
- **Repeated actions.** A previously verified route can skip both Veya ranking and an external planning turn. Each step still depends on live target and effect checks. Conflicting identities, a changed target and an unverified action must stop the route.
- **Optional Windows gateway.** The updated Worker supports automatic selection for OpenAI and Gemini, with explicit opt-in for dynamic OpenRouter routing. Only the local code and test doubles were exercised. No remote deployment was made. Older Workers need a fixed model ID.

## Measurements on this PC

| Measurement | Result | Interpretation |
| --- | --- | --- |
| Codex follow-up readiness, median | 310 → 267 ms | 14% less local setup time |
| Claude follow-up readiness, median | 438 → 275 ms | 37% less local setup time |
| Norwegian and English voice warm-up | 1.45 s and 1.22 s | Once per fresh speech worker, in the background |
| First synthesized greeting after warm-up | 62 ms Norwegian, 60 ms English | Audio generation before device buffering |
| Packaged executable with cold speech worker | 2.61 s | Three complete synthesized responses, Norwegian → English → Norwegian |
| Whisper Turbo Auto, Norwegian test phrase | 451 ms on Vulkan, 11.37 s on CPU | Single synthetic sample under each backend |
| Veya screen ranking | 94 ms initial, 0.011 ms mean on 100 cache hits | Installed checkpoint, simulated controls |
| Verified two-step repeat | 2 provider calls → 0 | Simulated initial run and repeat, with live-state checks in the test |
| Warm Rust round trip | 0.054 ms median, 0.074 ms p95 | Pipe ping only, excludes UI Automation and application delay |

Readiness timings used seven follow-ups without submitting any question. Network generation time, human microphone accuracy, speaker latency and live completion time in Teams were outside these measurements. Type **Vis ytelse** or **Show timings** in Glide for the current session’s stage timings. The first-audio timer begins when Glide asks to speak.

## Accuracy and verification

- With the two voice packs and Whisper Turbo installed, run `Glide.Checks.exe --check-replies` from a development build to exercise pronunciation, model switching, cancellation and two greetings. Whisper recovered both greetings in the expected language and with all words intact.
- Run `Glide.Checks.exe --bilingual-benchmark` for a harder comparison. The same 12 Norwegian and 6 English synthetic clips went through Turbo Auto twice. Without hints the run yielded **17/18 languages, 12/18 exact word sequences** and a median of 290 ms. With fixed spelling hints the result was **17/18 languages, 13/18 exact word sequences** and 308 ms. Case and punctuation are ignored. The second run recovered “Lars Christian” and “Mattermost”. “Hei, hvordan går det?” was misidentified even with extra silence. A separate request misheard Teams. The synthesized audio varies between runs.
- The separate fixed-English test scored 39/42 normalized transcripts, 42/42 expected routes and no reversed negations. The local shortcut suite passed 46 positive and 27 rejection cases. Veya identified 11 of 12 bilingual navigation pairs and abstained on all eight negative cases.
- Windows release checks, Rust checks and Worker typecheck and tests passed. The app and installer hashes were checked, then portable startup, missing-executor rejection, installer extraction into a Unicode path, file parity, Veya inference and Whisper startup on default and CPU backends were exercised. Interactive desktop tests and real messages were excluded. The build is unsigned.

## Competing with Skydive

The review covered the Windows companion and settings, capture and recognition, speech playback, local memory, Veya routing, Rust execution, planning, provider clients, Windows Worker and packaging. Claude Opus 5.5 independently reviewed a high-level architecture description. It received no source, chat history, screen contents or audio. Its largest concerns were serialized work, fresh client processes on each request, speech quality and missing end-to-end timing.

[OpenAI’s Skydive demonstration](https://openai.com/index/meet-skydive/) is a reference for the experience. There was no controlled head-to-head test. The next release decision should depend on four measurements.

1. **Can it understand real Norwegian?** Collect 200 consented English and Norwegian utterances with dialects, short commands, room noise, names and mixed-language app labels. Separate the development and evaluation speakers. Compare recognition engines on exact names, negation, intent, word errors and time to result. Run a blind listening comparison with native speakers.
2. **Can it finish real work?** Exercise Teams, Mattermost, Outlook and a browser with test accounts. Include duplicate names, delayed pickers, channel changes, existing drafts and focus loss. Score verified completions, wrong-target actions and unnecessary interventions. A single wrong recipient should block wider rollout.
3. **Can it answer quickly across vendors?** Measure key release to first audible output and to verified completion, cold and warm, with p50 and p95 by backend. Compare a restricted reusable connection against fresh CLI processes with synthetic data. Require isolation between requests and invalidate sessions on sign-out or provider changes before enabling reuse.
4. **Does information stay within the intended boundary?** Verify network traffic using synthetic secrets before any sharing decision. Test hostile text in on-screen labels and chat previews. Inspect signed builds, installer upgrades and third-party distribution obligations before public release.
