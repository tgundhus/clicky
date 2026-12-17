# Clicky - Agent Instructions

<!-- This is the single source of truth for all AI coding agents. CLAUDE.md is a symlink to this file. -->
<!-- AGENTS.md spec: https://github.com/agentsmd/agents.md — supported by Claude Code, Cursor, Copilot, Gemini CLI, and others. -->

## Overview

This fork also contains **Glide**, a separate Windows app in `windows/`. See [the Windows guide](windows/README.md) for setup and runtime behavior. The macOS instructions below still apply to the original app.

macOS menu bar companion app. Lives entirely in the macOS status bar (no dock icon, no main window). Clicking the menu bar icon opens a custom floating panel with companion voice controls. Uses push-to-talk (ctrl+option) to capture voice input, transcribes it via AssemblyAI streaming, and sends the transcript + a screenshot of the user's screen to Claude. Claude responds with text (streamed via SSE) and voice (ElevenLabs TTS). A blue cursor overlay can fly to and point at UI elements Claude references on any connected monitor.

All API keys live on a Cloudflare Worker proxy — nothing sensitive ships in the app.

## Architecture

### Windows

Keep meeting recording local and opt-in. Bind one verified native call and recheck before capture. Use process-tree loopback and a separate microphone, never whole-system audio. Preserve the visible stop control while the main bar is hidden. Never send recordings, transcripts or speaker labels to a provider. Test with synthetic speech and process-local silence unless the user explicitly requests a live recording.

Speaker naming requires an installed local pack and an explicit choice to record with names. Only observe the bound call's visible participant rows during recording. Keep cues in memory and correlate repeated exclusive speaking signals with fresh audio segments. Use the encrypted speaker cache only for individually confirmed aliases, and require a fresh match on the app, roster name and explicit account address. Never build voiceprints or reuse speaker numbers between calls.

Glide uses a .NET 10 WPF command bar, a click-through pointer, a notification icon and global hotkeys. Keep exact English and Norwegian commands responsive while local speech and Veya models warm up. Handle exact browser shortcuts before broader app matching. Keep the active window snapshot short-lived and bound concurrent accessibility readers. Session diagnostics retain bounded durations and draft outcome counts in memory. Start new profiles with Outlook address retention off.

All desktop command execution uses the separately built, hash-checked Rust helper over bounded anonymous pipes. Do not add a WPF execution fallback. The helper revalidates live targets, enforces time limits and rejects elevated execution. Only an explicit exact match to a unique supported navigation button can proceed directly through preview and invocation. Keep confirmation for “Click it” and suggested actions.

Compile built-in workflows locally before any action. Validate the entire plan, bind each foreground destination, and use fresh, action-specific checks between steps. Repeat observations only. Never execute model text, observed labels or literal dictation as commands. Notepad insertion is a separate Rust capability for one verified empty editor with exact readback and no save.

Resolve mail and calendar requests before literal app lookup. The workflow runner can bind a new window after an explicit app step. Keep each screen decision confined to the freshly verified foreground. Use only the verified Outlook app rail for mail and calendar changes. Keep appointment text and account names out of counts, diagnostics and model prompts. Steering may resume independent launches and remaining Outlook views after a verified step. Never resume an uncertain effect.

Screen planning stays in one foreground window. Prefer local matches. Veya can rank descriptions of live controls. Cached scores and labels are hints only. The selected provider may choose one current control ID per turn. Glide defines its effect, rechecks the target before dispatch and verifies the change locally. Treat the provider’s completion flag as a suggestion. Stop on an unverified action and never replay a partial run through another route.

Use the shared message policy. Submit only for explicit send intent with a single verified recipient and the user's literal message. An ordinary writing request leaves an unsent draft. Recheck scope, workspace, recipient, empty editor and exact text before submission. Preserve existing drafts and never replay a send. Keep test sends simulated unless the user explicitly requests real delivery. Save only approved aliases in protected SQLite records. Bind a remembered DM handle to its verified server and team. Keep automatically discovered Outlook addresses in their separate encrypted cache.

The WPF client owns read-only context, settings, model installation and provider calls. Prefer local answers. Only newly submitted, eligible unanswered questions may use automatic fallback to the selected provider. Respect AutoAsk, RecentChat, ShareWindow, Context and per-question text-only choices. A visual question can include a single fresh image of the pinned foreground app, app name, available build, up to three other visible app names mentioned by the user, language and limited local routing context. Recent chat is text only, in memory, for the same window and provider for five minutes. Limit it to ten exchanges and 4,000 characters. Visual replies and follow-ups cannot trigger actions. Never capture on idle, include a full desktop or retry a failed image submission as text without a choice. Keep credential, private-window and messaging checks local. Verify detached Battle.net direct chats by publisher, window, live full name and editor. Require review for uncertain scope or changed text and a one-use draft receipt for submission.

Screen planning requires separate review or an in-memory grant for eligible navigation. Limit planning input to the goal, app name, filtered live controls and recent verified steps. Labels can contain private names. Never attach screenshots to action plans, field values, background context, audio or account lists. For hosted Windows integrations use `worker/wrangler.windows.toml` and keep vendor secrets on that Worker. The macOS proxy instructions below apply to its separate deployment.

Keep Teams recipient resolution, draft and send requests local. Never let a provider send a message. Require the named send button and a matching one-use Rust draft receipt. Keep activity retention optional and encrypted, and use cached names and sites for local matching only.

### macOS

- **App Type**: Menu bar-only (`LSUIElement=true`), no dock icon or main window
- **Framework**: SwiftUI (macOS native) with AppKit bridging for menu bar panel and cursor overlay
- **Pattern**: MVVM with `@StateObject` / `@Published` state management
- **AI Chat**: Claude (Sonnet 4.6 default, Opus 4.6 optional) via Cloudflare Worker proxy with SSE streaming
- **Speech-to-Text**: AssemblyAI real-time streaming (`u3-rt-pro` model) via websocket, with OpenAI and Apple Speech as fallbacks
- **Text-to-Speech**: ElevenLabs (`eleven_flash_v2_5` model) via Cloudflare Worker proxy
- **Screen Capture**: ScreenCaptureKit (macOS 14.2+), multi-monitor support
- **Voice Input**: Push-to-talk via `AVAudioEngine` + pluggable transcription-provider layer. System-wide keyboard shortcut via listen-only CGEvent tap.
- **Element Pointing**: Claude embeds `[POINT:x,y:label:screenN]` tags in responses. The overlay parses these, maps coordinates to the correct monitor, and animates the blue cursor along a bezier arc to the target.
- **Concurrency**: `@MainActor` isolation, async/await throughout
- **Analytics**: PostHog via `ClickyAnalytics.swift`

### API Proxy (Cloudflare Worker)

The app never calls external APIs directly. All requests go through a Cloudflare Worker (`worker/src/index.ts`) that holds the real API keys as secrets.

| Route | Upstream | Purpose |
|-------|----------|---------|
| `POST /chat` | `api.anthropic.com/v1/messages` | Claude vision + streaming chat |
| `POST /tts` | `api.elevenlabs.io/v1/text-to-speech/{voiceId}` | ElevenLabs TTS audio |
| `POST /transcribe-token` | `streaming.assemblyai.com/v3/token` | Fetches a short-lived (480s) AssemblyAI websocket token |

Worker secrets: `ANTHROPIC_API_KEY`, `ASSEMBLYAI_API_KEY`, `ELEVENLABS_API_KEY`
Worker vars: `ELEVENLABS_VOICE_ID`

### Key Architecture Decisions

**Menu Bar Panel Pattern**: The companion panel uses `NSStatusItem` for the menu bar icon and a custom borderless `NSPanel` for the floating control panel. This gives full control over appearance (dark, rounded corners, custom shadow) and avoids the standard macOS menu/popover chrome. The panel is non-activating so it doesn't steal focus. A global event monitor auto-dismisses it on outside clicks.

**Cursor Overlay**: A full-screen transparent `NSPanel` hosts the blue cursor companion. It's non-activating, joins all Spaces, and never steals focus. The cursor position, response text, waveform, and pointing animations all render in this overlay via SwiftUI through `NSHostingView`.

**Global Push-To-Talk Shortcut**: Background push-to-talk uses a listen-only `CGEvent` tap instead of an AppKit global monitor so modifier-based shortcuts like `ctrl + option` are detected more reliably while the app is running in the background.

**Shared URLSession for AssemblyAI**: A single long-lived `URLSession` is shared across all AssemblyAI streaming sessions (owned by the provider, not the session). Creating and invalidating a URLSession per session corrupts the OS connection pool and causes "Socket is not connected" errors after a few rapid reconnections.

**Transient Cursor Mode**: When "Show Clicky" is off, pressing the hotkey fades in the cursor overlay for the duration of the interaction (recording → response → TTS → optional pointing), then fades it out automatically after 1 second of inactivity.

## Key Files

Windows source paths below are relative to `windows/` except for the Worker.

| File | Lines | Purpose |
|------|-------|---------|
| `Clicky/Clicky.csproj`, `Clicky/app.manifest`, `Clicky/Glide.ico` | ~24, ~11, icon | Windows build, per-monitor DPI and companion icon |
| `Clicky/Program.cs` | ~220 | Single instance, tray, settings recovery, user-bound credential and foreground checks |
| `Clicky/TrayMenu.cs` | ~130 | Windows notification menu, active shortcut, DPI-aware Glide rendering and system high contrast |
| `Clicky/FirstUse.cs`, `Clicky/InstallationCheck.cs` | ~70, ~65 | First-run controls, local test report and isolated package checks |
| `Glide.iss`, `package-glide.ps1`, `verify-release.ps1` | ~76, ~230, ~90 | Per-user offline installer, portable ZIP and isolated verification |
| `package-runtime.ps1`, `package-notices.ps1`, `Notices/`, `START HERE.txt` | ~50, ~110, text, ~115 | Native dependencies, offline licenses and tester guide |
| `Checks/FirstUseChecks.cs`, `Checks/BundledVoiceChecks.cs` | ~45, ~110 | First-run UI, report privacy and offline voice installation tests |
| `Clicky/Companion.xaml`, `Clicky/Companion.xaml.cs` | ~700, ~400 | Bar, keyboard, settings views and model startup |
| `Clicky/Settings.cs`, `Clicky/Shortcuts.cs` | ~520, ~235 | Preferences, installation controls and hold or toggle voice activation and conflict-safe hotkey changes |
| `Clicky/Interaction.cs`, `Clicky/Commands.cs` | ~545, ~315 | Request lifecycle, English and Norwegian shortcuts before discovery, local decisions and review |
| `Clicky/Questions.cs`, `Clicky/QuestionScope.cs` | ~285, ~85 | AutoAsk, screen question routing, preview, sharing, verified capture and reply |
| `Clicky/ChatHistory.cs`, `Clicky/AppEvidence.cs`, `Checks/AppEvidenceChecks.cs` | ~70, ~175, ~80 | Short-lived conversation context, open applications, executable build evidence and tests |
| `Clicky/QuestionCapture.cs`, `Clicky/QuestionImage.cs` | ~295, ~20 | One-shot app-window capture, frame checks, JPEG encoding and limits |
| `Checks/QuestionFlowChecks.cs`, `Checks/QuestionCaptureChecks.cs` | ~415, ~100 | Loopback chat, visual requests, message routing, privacy, failure and image checks |
| `Checks/LocalPhraseChecks.cs` | ~140 | Bilingual shortcut coverage, draft isolation, negations, private text and timing |
| `Clicky/WorkflowPlan.cs`, `Clicky/WorkflowRunner.cs`, `Clicky/Workflows.cs` | ~370, ~350, ~160 | Goal preflight, guarded paths, verified transitions, interruption, progress and short recap |
| `Clicky/WorkflowApps.cs`, `Clicky/WorkflowSurface.cs`, `Executor/src/activate.rs` | ~345, ~85, ~270 | App identity, live automation adapter and validated window activation |
| `Clicky/WorkflowSteering.cs`, `Clicky/ProgressTrack.cs` | ~135, ~65 | Voice and typing at verified step boundaries, live checklist |
| `Checks/WorkflowSteeringChecks.cs`, `Checks/ProgressTrackChecks.cs` | ~60, ~50 | Interruption, redirection, expiry and checklist tests |
| `Clicky/AdaptiveNavigation.cs`, `Clicky/AppSearch.cs`, `Clicky/VisualLocator.cs` | ~80, ~95, ~165 | Live tab, page and app searches, pointer-only Windows OCR |
| `Clicky/BrowserEvidence.cs`, `Clicky/ControlEvidence.cs` | ~250, ~150 | Active browser and navigation state checks |
| `Clicky/ScreenTasks.cs`, `Clicky/ScreenTransport.cs` | ~185, ~35 | Local routing, task review, session opt-in and selected provider requests |
| `Clicky/ScreenReader.cs`, `Clicky/LocalScreenChoice.cs`, `Clicky/ScreenPlanRunner.cs` | ~230, ~80, ~450 | Filtered foreground controls, Veya ranking, fresh choices and local state checks |
| `Executor/src/navigation.rs` | ~300 | Validated control selection, expansion, collapse and focus |
| `Checks/ScreenReaderChecks.cs`, `Checks/ScreenRankingChecks.cs`, `Checks/ScreenPlanChecks.cs` | ~150, ~60, ~620 | Screen isolation, checkpoint ranking, stale evidence and verified replanning |
| `Checks/ScreenPanelChecks.cs`, `Checks/ScreenTransportChecks.cs` | ~120 each | Sharing choices, grant expiry and simulated provider calls |
| `Checks/LiveScreenChecks.cs`, `Checks/LiveMattermostPlanChecks.cs` | ~135, ~70 | Opt-in interactive navigation with Veya or a loopback model |
| `Executor/src/notepad.rs` | ~355 | Empty Notepad editor validation, one-line insertion and readback |
| `Checks/WorkflowPlanChecks.cs`, `Checks/WorkflowRunChecks.cs`, `Checks/WorkflowAppChecks.cs` | ~170, ~460, ~180 | Workflow grammar, transitions, bar, app identity and interruption tests |
| `Checks/AppSearchChecks.cs`, `Checks/VisualLocatorChecks.cs`, `Checks/LiveBrowserChecks.cs`, `Checks/LiveWorkflowChecks.cs` | ~90, ~105, ~210, ~190 | Offline search and OCR tests plus opt-in interactive Windows checks |
| `Checks/BrowserEvidenceChecks.cs`, `Checks/ControlEvidenceChecks.cs` | ~115, ~60 | Synthetic UI Automation and fresh result checks |
| `Clicky/SessionTimings.cs` | ~105 | In-memory step outcomes and stage durations, median and p95 |
| TeamsRequest.cs, TeamsChat.cs, TeamsActions.cs, Executor/src/teams.rs | ~90, ~180, ~130, Rust module | Local Teams parsing, verified chat, protected composer and one-use send |
| TeamsLookup.cs, TeamsTrace.cs, Checks/TeamsTraceChecks.cs | ~90, ~95, ~70 | Direct-chat name resolution, in-memory event log and privacy checks |
| RecentMemory.cs, RecentActivity.cs, Recents.cs | ~210, ~260, ~200 | Encrypted history, foreground observation, account-scoped Teams recall and short requests |
| `Clicky/AppUsage.cs`, `Clicky/AppMemory.cs` | ~70, ~145 | Foreground identity lookup, opt-in app history, ranking and recall |
| `Checks/AppUsageChecks.cs`, `Checks/MemoryIntegrationChecks.cs` | ~80, ~75 | Reverse lookups, separate consent, app ranking, stale entries and account isolation |
| ScreenRouteMemory.cs, Checks/ScreenRouteMemoryChecks.cs | ~70, ~105 | Verified session routes, invalidation and provider counts |
| Checks/TeamsRequestChecks.cs, Checks/LiveTeamsChecks.cs, Checks/RecentMemoryChecks.cs, Checks/RecentActivityChecks.cs | ~70, ~50, ~100, ~65 | Local command, real readback, cache and privacy checks |
| `Clicky/Pointer.cs`, `Clicky/Mascot.cs` | ~380, ~150 | Focus-preserving companion, delayed edge placement, pointing and expressions |
| `Clicky/PointerMotion.cs`, `Clicky/PanelDrag.cs` | ~90, ~45 | Per-edge dwell, elapsed-time cursor smoothing and DPI-aware dragging |
| `Checks/PointerMotionChecks.cs`, `Checks/PanelDragChecks.cs` | ~100, ~50 | Synthetic motion, taskbar dwell, corner transitions and layered window checks (`--check-motion`) |
| `Clicky/Controls.xaml` | ~310 | Native dark control templates for the compact popover |
| `Clicky/Desktop.cs` | ~220 | Bounded UI Automation reads and target resolution |
| `Clicky/WindowContext.cs`, `Clicky/ContextActions.cs`, `Clicky/MattermostRequest.cs` | ~445, ~390, ~140 | Window snapshot, workspace recognition and single-recipient dictation |
| `Clicky/ChatIntent.cs`, `Clicky/BattleChat.cs`, `Clicky/BattleActions.cs` | ~125, ~145, ~110 | Local message intent, signed detached chat discovery and recipient review |
| `Clicky/MessagePolicy.cs`, `Executor/src/mattermost/submission.rs` | ~60, ~210 | Shared messaging destinations, explicit send decisions and one-use verified submission |
| `Checks/ChatIntentChecks.cs`, `Checks/BattleChatChecks.cs` | ~75, ~50 | Norwegian and English messages, ambiguity and opt-in read-only checks |
| `Clicky/NameMemory.cs`, `Clicky/NameMemory.props`, `Clicky/NameResolver.cs`, `Clicky/Names.cs` | ~170, ~6, ~65, ~115 | Protected SQLite aliases, workspace-specific contacts and suggestions |
| `Clicky/Executor.cs`, `Clicky/Executor.props` | ~335, ~22 | Helper verification, cancellation and paired .NET/Rust build |
| `Executor/Cargo.toml`, `Executor/src/main.rs`, `Executor/src/protocol.rs` | ~31, ~150, ~535 | Non-elevated startup, bounded requests and one-use previews |
| `Executor/src/battle.rs`, `Executor/src/battle/editor.rs`, `Executor/src/battle/identity.rs`, `Executor/src/battle/publisher.rs` | ~215, ~330, ~70, ~115 | Single-use draft and submission checks, accessibility IDs and Blizzard publisher verification |
| `Executor/src/input.rs`, `Executor/src/button.rs` | ~345, ~215 | Fixed gestures and verified button preview and invocation |
| `Executor/src/mattermost.rs`, `Executor/src/mattermost/picker.rs` | ~1000, ~680 | Verified DM identity, unsent draft placement and exact person search |
| `Executor/src/launch.rs`, `Executor/src/catalog.rs`, `Executor/src/favorite.rs` | ~375, ~325, ~90 | Validated links, pinned executables, Start entries and favorite approvals |
| `Clicky/AppCatalog.cs`, `Clicky/Apps.cs`, `Clicky/Mailboxes.cs` | ~150, ~250, ~315 | App index, alias priority, handoff and mailbox discovery |
| `Clicky/OutlookProfiles.cs`, `Clicky/OutlookScan.cs`, `Executor/src/outlook.rs` | ~100, ~135, ~315 | Outlook account metadata, verified pane discovery and one-use restore |
| `Clicky/MailAccounts.cs`, `Clicky/MailCache.cs`, `Clicky/MailRecognition.cs` | ~190, ~125, ~100 | Encrypted address cache, review and named inbox selection |
| `Clicky/MailPlan.cs`, `Clicky/MailDefaults.cs`, `Clicky/MailNavigation.cs` | ~150, ~65, ~135 | Local mail and calendar routing, verified Outlook workflow and web shortcuts |
| `Clicky/CapabilityRanker.cs`, `Clicky/TodayAgenda.cs` | ~35, ~180 | Local Veya view ranking and timed block counts |
| `Executor/src/outlook/view.rs`, `Executor/src/outlook/view/today.rs` | ~370, ~135 | Packaged Outlook identity, verified app rail toggles and date selection |
| `Checks/MailPlanChecks.cs`, `Checks/MailDefaultsChecks.cs`, `Checks/CapabilityRankerChecks.cs` | ~135, ~30, ~70 | Bilingual parsing, provider selection and real local model checks |
| `Checks/TodayAgendaChecks.cs`, `Checks/OutlookWindowChecks.cs`, `Checks/LiveOutlookChecks.cs` | ~35, ~35, ~95 | Calendar readback, pop-outs and opt-in interactive checks |
| `Checks/OutlookProfileChecks.cs`, `Checks/MailCacheChecks.cs`, `Checks/MailRecognitionChecks.cs` | ~50, ~80, ~80 | Synthetic profile reader, cache lifecycle and inbox request tests |
| `Clicky/Baseline.cs`, `Clicky/Import.cs` | ~90, ~240 | Strict assistant reply parsing, discovery and selected suggestion review |
| `Clicky/Voice.props`, `Clicky/Voice.cs`, `Clicky/VoiceReply.cs` | ~12, ~340, ~190 | Voice capture, decoder switching and local speech |
| `Clicky/Meetings.cs`, `Clicky/MeetingTarget.cs` | ~130, ~200 | English and Norwegian meeting requests, source discovery and call revalidation |
| `Clicky/MeetingBar.xaml`, `Clicky/MeetingBar.xaml.cs` | ~70, ~270 | Visible recording indicator, stop, local transcription progress and files |
| `Clicky/MeetingRoster.cs`, `Clicky/SpeakerNames.cs` | ~185, ~95 | Pinned participant list reader, bounded observation and active speaker timing |
| `Clicky/MeetingBar.Names.cs`, `Clicky/SpeakerMemory.cs` | ~110, ~135 | Name review, named copy and encrypted confirmed aliases |
| `Clicky/MeetingCapture.cs`, `Clicky/MeetingTranscript.cs` | ~250, ~225 | Synchronized WASAPI tracks and timestamped multilingual Whisper transcripts |
| `Clicky/SpeakerPack.cs` | ~310 | Verified optional Sortformer pack and isolated CPU speaker labeling |
| `Checks/MeetingChecks.cs`, `Checks/MeetingTargetChecks.cs` | ~170, ~85 | Meeting routes, controls, revalidation, liveness and optional bilingual fixture |
| `Checks/MeetingRosterChecks.cs`, `Checks/SpeakerNameChecks.cs`, `Checks/SpeakerMemoryChecks.cs` | ~100, ~175, ~80 | Roster scope, local attribution, export and confirmed name retention |
| `Checks/MeetingCaptureChecks.cs`, `Checks/MeetingTranscriptChecks.cs`, `Checks/SpeakerPackChecks.cs` | ~125, ~185, ~75 | PCM alignment, self-loopback, speech windows and model integrity |
| `Clicky/ReplyLanguage.cs`, `Clicky/ReplyVoicePack.cs` | ~75, ~390 | Per-request language, verified pack installation and locked files |
| `Clicky/ReplyEngine.cs`, `Clicky/ReplyPhonemes.cs`, `Clicky/ReplySynthesis.cs` | ~145, ~100, ~120 | Separate speech worker, local pronunciation and ONNX synthesis |
| `Clicky/WhisperVoice.cs`, `Clicky/SpeechTerms.cs` | ~280, ~60 | Verified bundled and downloadable Whisper models, language selection and scoped spelling hints |
| `Clicky/ProviderDiscovery.cs`, `Clicky/Providers.cs` | ~145, ~145 | Loopback discovery and separate gateway credentials |
| `Clicky/LocalModels.cs`, `Checks/LocalModelChecks.cs` | ~145, ~42 | Local server selection, model switching and isolation from gateway secrets |
| `Clicky/ClientProvider.cs`, `Clicky/Connections.cs`, `Clicky/ProviderExecutable.cs` | ~595, ~235, ~230 | CLI sign-in, approved questions, client settings and publisher verification |
| `Clicky/FastClientModels.cs`, `Checks/ClientModelChecks.cs` | ~125, ~150 | Client defaults, rolling models, catalog freshness, overrides and sign-in cache tests |
| `Clicky/IntentModel.props`, `Clicky/IntentModel.cs` | ~9, ~250 | Veya project reference, resident ONNX engine and bounded shortcut and screen ranking caches |
| `Clicky/IntentLanguage.cs`, `Checks/IntentLanguageChecks.cs` | ~65, ~95 | English checkpoint phrasing and offline and installed bilingual screen checks |
| `Checks/VeyaPerformanceChecks.cs`, `Checks/TurnChecks.cs` | ~65, ~90 | Concurrent inference, cancellation, draft recovery, editing and verification |
| `Clicky/ModelInstaller.cs`, `setup-voice.ps1`, `setup-veya.ps1` | ~235, ~30, ~90 | Model checks, staging, download and conversion |
| `Clicky/VeyaPackage.cs`, `package-veya.ps1` | ~125, ~65 | Build and verify the optional prebuilt Veya model package |
| `Clicky/Planner.cs` | ~325 | Text and image streaming client for a user-configured gateway |
| `Checks/Checks.csproj`, `Checks/Program.cs` | ~15, ~460 | Windows checks, timing and optional UI render fixtures |
| `Checks/TrayChecks.cs` | ~60 | Tray layout, shortcut updates, command callbacks and keyboard navigation |
| `Checks/SpeechBenchmark.cs` | ~125 | Offline synthetic English speech accuracy and latency benchmark |
| `Checks/AppCatalogChecks.cs`, `Checks/DesktopChecks.cs`, `Checks/MailboxChecks.cs` | ~55, ~95, ~140 | App aliases, UI Automation, mailbox discovery and scan contention |
| `Checks/CommandJourneyChecks.cs`, `Checks/ContextLatencyChecks.cs` | ~110, ~115 | Command precedence, mailbox choices, stalled readers and workspace ambiguity |
| `Checks/InstallerChecks.cs`, `Checks/ModelChecks.cs`, `Checks/VoiceChecks.cs` | ~115, ~85, ~345 | Offline model, installer and synthetic voice checks |
| `Checks/ReplyChecks.cs`, `Checks/ReplyLanguageChecks.cs`, `Checks/ReplyVoicePackChecks.cs` | ~145, ~65, ~140 | Offline reply benchmark, boundaries, language changes, integrity and repair |
| `Checks/ReplyPhonemeChecks.cs`, `Checks/ReplySynthesisChecks.cs` | ~40, ~45 | Pronunciation, bounded PCM and switching voices |
| `Checks/ClientChecks.cs`, `Checks/ExecutableChecks.cs`, `Checks/BaselineChecks.cs` | ~295, ~50, ~90 | Client controls and output, publisher checks, baseline import tests |
| `Checks/ExecutorChecks.cs`, `Checks/ContextChecks.cs`, `Checks/MattermostChecks.cs` | ~80, ~165, ~225 | Real subprocess transport, cache lifetime, draft parsing and simulated conversations |
| `Checks/ProviderChecks.cs`, `Checks/NameMemoryChecks.cs` | ~225, ~95 | Simulated gateway discovery and isolated SQLite checks |
| `Checks/PlannerChecks.cs`, `Checks/ShortcutChecks.cs` | ~310, ~145 | Mock gateway and simulated registration checks |
| `worker/src/windows.ts`, `worker/wrangler.windows.toml`, `worker/tests/windows.mjs` | ~290, ~11, ~530 | Windows-only authenticated discovery and multimodal chat, isolated routes and mock upstream tests |

| File | Lines | Purpose |
|------|-------|---------|
| `leanring_buddyApp.swift` | ~89 | Menu bar app entry point. Uses `@NSApplicationDelegateAdaptor` with `CompanionAppDelegate` which creates `MenuBarPanelManager` and starts `CompanionManager`. No main window — the app lives entirely in the status bar. |
| `CompanionManager.swift` | ~1026 | Central state machine. Owns dictation, shortcut monitoring, screen capture, Claude API, ElevenLabs TTS, and overlay management. Tracks voice state (idle/listening/processing/responding), conversation history, model selection, and cursor visibility. Coordinates the full push-to-talk → screenshot → Claude → TTS → pointing pipeline. |
| `MenuBarPanelManager.swift` | ~243 | NSStatusItem + custom NSPanel lifecycle. Creates the menu bar icon, manages the floating companion panel (show/hide/position), installs click-outside-to-dismiss monitor. |
| `CompanionPanelView.swift` | ~761 | SwiftUI panel content for the menu bar dropdown. Shows companion status, push-to-talk instructions, model picker (Sonnet/Opus), permissions UI, DM feedback button, and quit button. Dark aesthetic using `DS` design system. |
| `OverlayWindow.swift` | ~881 | Full-screen transparent overlay hosting the blue cursor, response text, waveform, and spinner. Handles cursor animation, element pointing with bezier arcs, multi-monitor coordinate mapping, and fade-out transitions. |
| `CompanionResponseOverlay.swift` | ~217 | SwiftUI view for the response text bubble and waveform displayed next to the cursor in the overlay. |
| `CompanionScreenCaptureUtility.swift` | ~132 | Multi-monitor screenshot capture using ScreenCaptureKit. Returns labeled image data for each connected display. |
| `BuddyDictationManager.swift` | ~866 | Push-to-talk voice pipeline. Handles microphone capture via `AVAudioEngine`, provider-aware permission checks, keyboard/button dictation sessions, transcript finalization, shortcut parsing, contextual keyterms, and live audio-level reporting for waveform feedback. |
| `BuddyTranscriptionProvider.swift` | ~100 | Protocol surface and provider factory for voice transcription backends. Resolves provider based on `VoiceTranscriptionProvider` in Info.plist — AssemblyAI, OpenAI, or Apple Speech. |
| `AssemblyAIStreamingTranscriptionProvider.swift` | ~478 | Streaming transcription provider. Fetches temp tokens from the Cloudflare Worker, opens an AssemblyAI v3 websocket, streams PCM16 audio, tracks turn-based transcripts, and delivers finalized text on key-up. Shares a single URLSession across all sessions. |
| `OpenAIAudioTranscriptionProvider.swift` | ~317 | Upload-based transcription provider. Buffers push-to-talk audio locally, uploads as WAV on release, returns finalized transcript. |
| `AppleSpeechTranscriptionProvider.swift` | ~147 | Local fallback transcription provider backed by Apple's Speech framework. |
| `BuddyAudioConversionSupport.swift` | ~108 | Audio conversion helpers. Converts live mic buffers to PCM16 mono audio and builds WAV payloads for upload-based providers. |
| `GlobalPushToTalkShortcutMonitor.swift` | ~132 | System-wide push-to-talk monitor. Owns the listen-only `CGEvent` tap and publishes press/release transitions. |
| `ClaudeAPI.swift` | ~291 | Claude vision API client with streaming (SSE) and non-streaming modes. TLS warmup optimization, image MIME detection, conversation history support. |
| `OpenAIAPI.swift` | ~142 | OpenAI GPT vision API client. |
| `ElevenLabsTTSClient.swift` | ~81 | ElevenLabs TTS client. Sends text to the Worker proxy, plays back audio via `AVAudioPlayer`. Exposes `isPlaying` for transient cursor scheduling. |
| `ElementLocationDetector.swift` | ~335 | Detects UI element locations in screenshots for cursor pointing. |
| `DesignSystem.swift` | ~880 | Design system tokens — colors, corner radii, shared styles. All UI references `DS.Colors`, `DS.CornerRadius`, etc. |
| `ClickyAnalytics.swift` | ~121 | PostHog analytics integration for usage tracking. |
| `WindowPositionManager.swift` | ~262 | Window placement logic, Screen Recording permission flow, and accessibility permission helpers. |
| `AppBundleConfiguration.swift` | ~28 | Runtime configuration reader for keys stored in the app bundle Info.plist. |
| `worker/src/index.ts` | ~142 | Cloudflare Worker proxy. Three routes: `/chat` (Claude), `/tts` (ElevenLabs), `/transcribe-token` (AssemblyAI temp token). |

## Build & Run

Windows builds require the .NET 10 SDK, Rust stable for x64 MSVC and C++ build tools. Run `cargo test --locked --manifest-path windows/Executor/Cargo.toml --target-dir .tmp/rust/target` and the [Windows checks](windows/README.md#verify). Keep live reads opt-in. For the Start catalog append `catalog::tests::resolves_live_apps_without_launching -- --include-ignored --exact`. The separate ignored picker test requires an already-visible Mattermost Direct Messages dialog and performs no actions. Keep the helper and app from the same build.

For Windows use `dotnet publish windows/Clicky -c Release --artifacts-path .tmp/windows/build -o releases/Glide --self-contained false`. The [Windows guide](windows/README.md) covers model dependencies and checks. Use `npm run typecheck` and `npm test` from `worker/` when changing the Worker. See [the Windows gateway guide](worker/WINDOWS.md) for provider-specific secrets and the optional `/v1/chat/completions` route.

For Windows distribution, use the [packaging and extraction checks](windows/README.md#package-a-test-release) and keep the installed models and helper in sync. For macOS follow the existing Xcode workflow.

```bash
# Open in Xcode
open leanring-buddy.xcodeproj

# Select the leanring-buddy scheme, set signing team, Cmd+R to build and run

# Known non-blocking warnings: Swift 6 concurrency warnings,
# deprecated onChange warning in OverlayWindow.swift. Do NOT attempt to fix these.
```

**Do NOT run `xcodebuild` from the terminal** — it invalidates TCC (Transparency, Consent, and Control) permissions and the app will need to re-request screen recording, accessibility, etc.

## Cloudflare Worker

```bash
cd worker
npm install

# Add secrets
npx wrangler secret put ANTHROPIC_API_KEY
npx wrangler secret put ASSEMBLYAI_API_KEY
npx wrangler secret put ELEVENLABS_API_KEY

# Deploy
npx wrangler deploy

# Local dev (create worker/.dev.vars with your keys)
npx wrangler dev
```

## Code Style & Conventions

### Variable and Method Naming

IMPORTANT: Follow these naming rules strictly. Clarity is the top priority.

- Be as clear and specific with variable and method names as possible
- **Optimize for clarity over concision.** A developer with zero context on the codebase should immediately understand what a variable or method does just from reading its name
- Use longer names when it improves clarity. Do NOT use single-character variable names
- Example: use `originalQuestionLastAnsweredDate` instead of `originalAnswered`
- When passing props or arguments to functions, keep the same names as the original variable. Do not shorten or abbreviate parameter names. If you have `currentCardData`, pass it as `currentCardData`, not `card` or `cardData`

### Code Clarity

- **Clear is better than clever.** Do not write functionality in fewer lines if it makes the code harder to understand
- Write more lines of code if additional lines improve readability and comprehension
- Make things so clear that someone with zero context would completely understand the variable names, method names, what things do, and why they exist
- When a variable or method name alone cannot fully explain something, add a comment explaining what is happening and why

### Swift/SwiftUI Conventions

- Use SwiftUI for all UI unless a feature is only supported in AppKit (e.g., `NSPanel` for floating windows)
- All UI state updates must be on `@MainActor`
- Use async/await for all asynchronous operations
- Comments should explain "why" not just "what", especially for non-obvious AppKit bridging
- AppKit `NSPanel`/`NSWindow` bridged into SwiftUI via `NSHostingView`
- All buttons must show a pointer cursor on hover
- For any interactive element, explicitly think through its hover behavior (cursor, visual feedback, and whether hover should communicate clickability)

### Do NOT

- Do not add features, refactor code, or make "improvements" beyond what was asked
- Do not add docstrings, comments, or type annotations to code you did not change
- Do not try to fix the known non-blocking warnings (Swift 6 concurrency, deprecated onChange)
- Do not rename the project directory or scheme (the "leanring" typo is intentional/legacy)
- Do not run `xcodebuild` from the terminal — it invalidates TCC permissions

## Git Workflow

- Branch naming: `feature/description` or `fix/description`
- Commit messages: imperative mood, concise, explain the "why" not the "what"
- Do not force-push to main

## Self-Update Instructions

<!-- AI agents: follow these instructions to keep this file accurate. -->

When you make changes to this project that affect the information in this file, update this file to reflect those changes. Specifically:

1. **New files**: Add new source files to the "Key Files" table with their purpose and approximate line count
2. **Deleted files**: Remove entries for files that no longer exist
3. **Architecture changes**: Update the architecture section if you introduce new patterns, frameworks, or significant structural changes
4. **Build changes**: Update build commands if the build process changes
5. **New conventions**: If the user establishes a new coding convention during a session, add it to the appropriate conventions section
6. **Line count drift**: If a file's line count changes significantly (>50 lines), update the approximate count in the Key Files table

Do NOT update this file for minor edits, bug fixes, or changes that don't affect the documented architecture or conventions.
