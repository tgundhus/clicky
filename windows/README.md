# Glide for Windows

## Private beta 0.9.0-beta.17

Use Windows 11 on Intel or AMD x64. [Start here](START%20HERE.txt) covers the first minute. The build is unsigned. Request a copy from your test coordinator and follow your device’s software policies.

- **Glide-Setup-x64.exe** installs in your Windows account and adds a Start shortcut. Allow 2 GB. The bundled Whisper Large v3 Turbo and Veya English INT8 models load directly from the install folder. No account, download or separate runtime is needed for these features.
- **Glide-Windows-x64.zip** is the smaller alternative. Extract the whole folder. Open `Glide.exe`, then **Settings → Downloads**. Install Veya from the included archive and choose a speech download. Typed commands already work.
- **Whisper** needs AVX2, FMA and F16C. For an older CPU, try Vosk for short English commands. Windows needs to allow microphone access for desktop apps.

To update, quit Glide in the tray and run the new installer or extract the ZIP into a fresh folder. To remove the app, use Windows Installed apps or delete the extracted portable folder after quitting. Both versions keep user settings, downloads and saved data in `%LOCALAPPDATA%\Clicky`. Check that directory for anything you still use before removing data.

Under **General → Test report**, inspect the version, Windows build, local model status, shortcut availability and timing samples. **Copy report** copies the displayed text to your clipboard. Paste it into private feedback with the input method, language, steps, expected result, actual result and frequency. Redact personal information. Glide never sends a report automatically.

## Controls

Press **Ctrl + Space** or click the tray icon to type. Right-click the icon to see your current shortcut, open **Settings** or quit Glide. Hold **Ctrl + Shift + Space** while speaking and release to transcribe. Drag the blue character to move the bar. Press **Esc** to stop or hide Glide. You can also open Settings with **…** or **Ctrl + ,**.

The bar stays under your grip as you drag it. The floating companion follows just below and to the right of your cursor. Short visits to the taskbar keep that offset, even if part of the character leaves the screen. After two seconds near an edge it glides back into view. Captions stay visible immediately. Turning off Windows animation effects removes the trail. **Settings → General → Follow my cursor** controls whether the companion stays beside your pointer between tasks.

| Settings | What you can change |
|---|---|
| General | Manage the pointer and spoken replies. View a test report, clear session data or quit. |
| Shortcuts | Choose **Hold** or **Active listening**. Active listening starts on one press, runs each command when you pause and keeps listening while it works. Press again to stop. The mode saves immediately. To rebind, select **Ask Glide** or **Talk to Glide**, press new keys and select **Save keys**. |
| AI provider | Choose a client, model server, gateway or Glide only. Control [automatic questions](#questions-and-screenshots), screenshot sharing and [screen planning](#screen-planning) separately. |
| Downloads | Choose a speech model and language, add spelling hints, install Veya or download meeting speaker labels. |
| Apps | Find mailboxes, import suggestions from an assistant, teach Glide names and manage trusted apps. |

## Local meeting recording

1. Get everyone's permission. Use headphones to keep call audio out of the microphone. Glide does not notify other participants.
2. Open **Settings → Downloads → Meeting Assistant**. Choose **Install** for speaker labels and name suggestions. The download is 156 MB when Whisper Large v3 Turbo is present. The portable version adds Turbo if needed (about 1.03 GB total). Both models run locally. Without this installation, Glide still offers audio recording and, with Turbo, a basic transcript.
3. Show the call controls in one desktop meeting. Say **Record my meeting** or **Kan du ta opp møtet mitt?**. Check the app name and choose **Record with names** or **Numbers only**. For name suggestions, keep the participant list or gallery visible. Numbers only skips roster access. If the models are missing, choose **Downloads** to install them or **Record** for basic recording. Glide verifies the call again before opening audio devices.
4. The red indicator stays visible when you hide the command bar. Drag it to move it. Select **Stop**, say **Stop recording** or **Kan du stoppe opptaket?**. Wait for transcription to finish before quitting Glide. Cancelling transcription leaves the audio files intact.
5. After transcription, select **Names** to review suggestions or fill in missing names. Blank entries stay numbered. **Save named copy** writes `transcript-named.txt` once and leaves the numbered transcript untouched.
6. **Show files** opens the timestamped folder in `%LOCALAPPDATA%\Clicky\Meetings`. It contains `mic.wav`, `call.wav` and, if available, `transcript.txt` and any named copy. The WAVs and plain-text transcript stay on disk until you delete them. Allow about 230 MB per hour of audio.

Glide checks the app identity and live English or Norwegian call controls in Teams, Zoom, Slack, Discord and Webex. Detection depends on which controls the app exposes. An ambiguous call, a browser meeting or a changed target blocks recording. **The microphone stays live when muted in the meeting app.** The call track includes sounds from the selected Windows process tree, including its notifications. Some apps route sound through a separate process, which can leave the track silent. Glide never falls back to recording the entire desktop.

Glide checks for the pinned call every five seconds and stops after two failed checks. Click **Stop** when you finish. Hiding the controls can end recording early. App exit, device failure, low space and the eight-hour limit also stop recording. Meeting audio and transcript data are excluded from provider requests.

Whisper detects language again at speech boundaries. The optional [NVIDIA Sortformer v2](https://huggingface.co/nvidia/diar_streaming_sortformer_4spk-v2) pack uses [NeMo-Speech.cpp](https://github.com/NVIDIA/NeMo-Speech.cpp/releases/tag/v0.3.1) to label up to four remote voices. The microphone is one separate track. Numbers are local to the recording. Glide does not create voiceprints. Without the pack, the transcript distinguishes **Mic** and **Call**. Similar voices, background noise, overlapping speech and language switches mid-sentence can cause errors.

### How speaker names work

Only **Record with names** checks visible participant rows in the selected call. Glide compares explicit English or Norwegian speaking indicators with local audio timing. It requires repeated observations across separate speaking runs. Overlaps, conflicting signals, duplicate names and missing indicators can leave speakers unnamed. The app may expose only a visual highlight. You can then add a name manually for this transcript.

**Remember** is available only with a matching participant row that explicitly provides an email address. Turn it on for each person you want to remember before saving. **Update** replaces a previously saved alias. On your next call, **Remembered** indicates a saved name and **New match** indicates a fresh suggestion. **This meeting only** means there was no matching account address. Remembered names require a fresh speaking match in the same app with the same displayed name and address. These hints cannot verify someone's identity.

Glide encrypts up to 128 confirmed names, matching hashes and confirmation dates for your Windows account. They expire after 90 days and are pruned on access. **Settings → Downloads → Forget speaker names** clears that cache. Audio files and exported text, including names, stay in the meeting folder until you delete them.

## Multi-step requests

Try **Open my email and check my calendar for today** or **Åpne e-posten min og sjekk kalenderen for i dag**. Choose a default under **Settings → Apps → Open mail and calendar with**. Automatic mode respects saved mailbox shortcuts and asks when several match. With no saved choice it can use the installed new Outlook app. Exact requests use local rules. For a supported ambiguous English phrase such as “pull up my agenda”, Veya can rank the available views on this PC. No account details, email content or screenshots go to an AI provider for these commands.

In new Outlook, Glide verifies the main window, switches to Mail and checks the calendar date. **Open Outlook** brings the Outlook window you already have forward, because starting Outlook again from Start adds a second window. With several Outlook windows open, Glide uses the one in front. **Check my meetings for tomorrow** or **Sjekk kalenderen min i morgen** opens the calendar on today and counts tomorrow's column when the days Outlook shows include tomorrow. In a day view, or on the last day of the visible week, Glide says it couldn't verify tomorrow's count. Other dates are not supported yet. When Glide can't verify a mail or calendar request and a provider is connected, it offers **Ask for a plan**. Nothing is sent until you press it; then the provider receives your sentence and the active app name, and can only answer with the Mail, Calendar, Today and Tomorrow views, which you review before they run. Requests with an address, a message or another private detail are never offered. It counts visible timed blocks when the English calendar layout exposes enough information. The count excludes all-day items, can include the same event in several calendars and may miss offscreen items. On unsupported layouts Glide reports what it verified and leaves the count unknown. Gmail and Outlook web shortcuts open one view at a time. These launches can't confirm the account or read the calendar.

The checklist shows up to three steps at once. Use the typing or talk shortcut to change a task. Glide checks the action in progress before handing control back. Give a replacement command, or use **skip** or **continue** for remaining independent app launches or Outlook views in the same window within one minute. For a pending mail or calendar view, try **use Gmail instead**. A guarded action or a write needs a fresh command. **Show timings** or **Vis ytelse** reports step counts and local timings for this session.

With a window active, summon Glide and type or say one request. Local window recognition is on by default. For the built-in workflows below, Glide validates the whole request locally, including both sides of a choice. There is no fixed step count. Requests can contain up to 4,096 characters. Each goal has a 25-second deadline, with shorter checks for individual actions. No account or model server is required.

Glide chooses the next action from the live window. It can skip work that is already done, search tabs, follow a visible condition or switch apps to find a control. Use the same labels and language as the application. Keep the window in front.

| Try this | What Glide checks |
|---|---|
| Open my email and check my calendar for today, then open Calculator | Verifies the new Outlook views and the final Calculator window. Keeps the calendar answer. |
| Open Teams, then go to Calendar | Looks for one matching selectable tab in the verified Teams window and checks the resulting selection. |
| Find the tab with Search then point to Search | Checks the active page for a unique accessible label, moves to the next verified tab as needed and checks again. On a complete miss, returns to the original tab. |
| Find or open example.org then copy the domain to Notepad | Looks for the exact host in the active browser window. Opens the website only on a verified miss or when starting outside a browser. A missing address or changed tab can stop the search. |
| Scroll down until Results is visible | Rechecks the page and scroll position between movements. Keep the mouse over the page. Requires a readable address and scroll percentage. |
| Find History across Calculator and File Explorer | Checks the named apps in order. Stops at the first unique visible match. Can open a named app if there is no eligible open window. |
| If Search is visible, open Calculator otherwise if Results is visible, open File Explorer | Checks Search first. Only a positive match for Results can authorize the alternative. Ambiguous results stop the run. |
| Find History on screen | Looks up a visible control first. If absent, uses local Windows OCR on the foreground window. This points only and cannot authorize a click. |
| Open Calculator, then open Notepad and type “Call Sam” | The foreground application after each switch, an empty Notepad editor and the exact text after insertion. |
| Show me History in Calculator | The Calculator process and a single visible control named History. Use the label in the app’s language. |
| If Search is visible, open Calculator | A live, unambiguous Search control in the starting window. A missing or ambiguous match stops the request. |
| Wait for Search then open Notepad | The control must appear before the short wait expires. Glide checks again without repeating actions. |
| Next tab then point to Search | Browser tab identity and order, then a fresh lookup on the newly selected tab. |
| Open example.org and copy the current domain to Notepad | The browser address matches the requested host. Only the domain is inserted into Notepad. |
| Copy the visible buttons into Notepad | Up to ten short accessible button names from the starting app, treated as text even if a name sounds like a command. |
| Åpne kalkulatoren og så åpne Notisblokk og skriv «Hei og velkommen!» | The same checks as for an English note. |

**During a sequence**, the bar shows the current step. Press **Esc** or the red stop button to cancel. Completed actions stay in place. Changing focus unexpectedly stops the sequence. When a result is uncertain, inspect the app before trying again. Glide never repeats a write or click to recover a missing response. Ask **What did you do?** or **Hva gjorde du?** within one minute for a recap. **Clear session** clears the recap.

**What can run automatically.** Exact app launches, website visits, supported browser navigation, named controls and explicit Notepad drafts can run without step-by-step approval. Some goals, such as copying button names, expand into several steps. Text to type should come last. Use quotes around literal text with words like “then” or “and”. Notepad needs a single empty, focused editor and accepts one line of up to 400 UTF-16 code units. Glide never saves the file. Windows can retain unsaved tabs. A sequence can finish with a draft or an explicitly requested send to one verified recipient. See [Messaging](#messaging).

**Screen access and limits.** Glide uses Windows accessibility information. It can check the address bar, outer document scroll percentage, zoom, tab selection and a requested label inside the active document. Domain checks use the address, never page text. Glide compares URL components locally and holds only the host and temporary hashes for the check. Local “Find … on screen” lookups can render the active window in memory and use installed Windows OCR languages. That OCR image stays on the device. [Screen questions](#questions-and-screenshots) can share a different, fresh frame. Protected windows, ambiguous matches and missing accessibility metadata can stop a run. A different host after a redirect also stops verification. Website visits use the default browser. Screen content and provider replies cannot issue commands. Ambiguous recipients and suggested actions still require review.

## Screen planning

Keep the app in front. Try **Plan on screen bring up the person chooser for a new direct message** in Mattermost. If Direct Messages is open, try **Put the cursor in the people search box**. Neither request selects a person or types a message. You can also start a task with **Planlegg på skjermen**.

**On this PC.** Glide checks known commands and workflows locally. For a single navigation request, it can match an exact control or ask Veya to rank up to eight options from the current window. The local app index, saved aliases and recent control names help narrow the search. Veya works with text. Its cached scores cannot authorize a click. Glide checks the live control and the requested action independently.

**When local matching falls short.** Choose a provider under **Settings → AI provider**. For eligible tasks, review the request and select **Plan & run** once. The provider chooses one control at a time from a fresh list. Glide checks the window again before acting and verifies the resulting state locally. A step can also press a plain button, link or menu item, so a goal such as “turn on the dark theme” is reached one press at a time without you naming a button. A name that can have a consequence, such as Send, Delete, Save or Sign in, is never offered as a step, and each control is pressed at most once. If a press opens another window, the task ends there. For a task you send to the provider, Glide also reads the visible buttons, links and fields of a web page and the first items of a short list, and tells the provider which controls belong to the page. Page text, field values and the lists of File Explorer and mail apps are never read. A control the helper cannot find again is skipped and the provider picks another. If the layout changes while the model is thinking, Glide can ask again. **Ask only** opens a separate text-only preview.

**What the provider receives.** Each planning turn includes the task, app name, up to 24 control labels with roles, states and available actions, and up to four recent verified steps. Labels can contain private names. Glide excludes screenshots, field values, document text, chat history, account lists and the app index. In Mattermost, the planner sees standard control labels only. **Auto-plan unfamiliar tasks this session** is off by default. Enabling it skips the initial review for eligible navigation requests with the selected provider. Changing providers, clearing the session or quitting Glide resets it.

**Limits.** A screen plan stays in one window, accepts up to 600 characters and runs for up to two minutes. It can point, select a tab, focus a field, expand or collapse a control, or open the Mattermost people picker. The provider cannot supply code, keystrokes, coordinates or text to insert. Switching windows, pressing **Esc** or failing to verify a change stops the run. Check the last reported action before retrying.

Glide checks each new step locally before asking the provider. Within an automatic planning session, a completed, verified route can be reused for the same request, window and control states. Glide keeps up to 64 hashed choices in memory and finds the control again before acting. A changed screen or a failed run cannot authorize replay. Clear the session or disable the option to forget these routes.

## Local memory

Under **Settings → Apps**, both options are off by default. Each works while Glide is running, including when the bar is hidden. Turn off each option to clear its local history. Glide does not send these histories to an AI provider.

**Remember apps I use** matches a stable foreground window to a single eligible Start app by its executable or package identity. Glide stores the display name, visit count and time in `%LOCALAPPDATA%\Clicky\app-usage.bin`, encrypted by Windows for your account. Up to 128 apps can be suggested for 30 days after use. The app list is separate from people and sites. Clear or disable an option to remove that history. Clear leaves observation enabled.

Try **Show recent apps**, **Most used apps**, **Vis siste apper** or **Mest brukte apper**. Choose an app to open it. Usage ranks matching installed apps and known product spellings for local speech. An ambiguous match still needs a choice and the Rust helper checks the app again before launch.

### People and sites

**Settings → Apps → Remember people and sites** is off by default. With window recognition enabled, Glide observes foreground changes and window titles after a brief pause. It can identify direct chats in supported Teams, Slack and Mattermost layouts and HTTPS domains in recognizable regular Chrome, Edge and Brave profiles. It skips unrecognized layouts, private profiles and ambiguous names. It does not import browsing history or scan old conversations.

Glide saves up to 128 names and domains with usage counts, timestamps and hashed workspace identifiers. Windows encrypts the file for the current user under %LOCALAPPDATA%\Clicky\recent.bin. Entries stop matching after 30 days. Clear removes this file. Switching off the option also clears it. Disabling window recognition pauses observation. Glide uses recent spellings for local speech recognition and checks live identities before navigating.

Try **Vis siste nettsider**, **Åpne siste nettside**, **Hvem snakket jeg sist med på Teams?** or **Recent contacts in Slack**. The lists reflect viewed chats, not confirmed conversations. A short site name such as **Åpne VG** can match a remembered domain after app lookup. The shortcut opens the HTTPS homepage, never a saved page path.

## Messaging

The same rule applies in supported direct chats. **Write** places a draft. **Send** can submit your exact words immediately after Glide verifies the app, recipient, editor and text. An app can sync a draft before you send it. If the destination is ambiguous, the text was reworded or a receipt is missing, check the result before doing anything else. Glide never retries a submission. A local submission cannot prove delivery or read status.

New Outlook, Gmail, Slack and Discord are recognized as messaging destinations for spelling and routing. They do not have verified submission adapters in this build. Glide can offer the wording for copying and will not redirect a message meant for one of these apps to a different chat.

## Microsoft Teams

With people and site memory enabled, try **Open my last Teams chat** or **Åpne siste chat på Teams**. Glide requires one known workspace or a current matching Teams context. The remembered name and workspace have to match live Teams before Glide can proceed. This command only navigates.

Glide can match a first name to one visible direct chat. If two people share a first name, use a full name. Glide checks the original name again after a switch, even if the previous chat was in memory. A group mentioning someone does not count as a direct chat.

Type **Vis logg** or **Show log** to inspect the current session, or open **Settings → General → Test report**. The local Teams log holds the 24 newest events in memory. It shows lookup type, counts, elapsed milliseconds and verification results. It excludes names, accounts, window titles, message text and identifiers. **Clear session** and quitting Glide both discard the log. For a read-only developer check, run `Glide.Checks.exe --diagnose-teams` with one visible Teams window. It checks the example first name Johan without changing chats or entering text.

Use the current Microsoft Store desktop app with the Chat tab selected and a visible direct chat. Try **Åpne chatten med Alex på Teams** for a read-only test A single full name is safest. Glide checks the signed-in workspace, sidebar row, chat header and editor. It can switch to a visible chat when the accessibility provider supports selection. It stops when the identity is ambiguous or a draft already exists. It does not search the tenant directory.

Use only a consenting test contact for drafts and sends. Rust checks the empty editor and verifies the inserted text before accepting a single-use send action. Teams may sync drafts. The local Teams route does not use the AI provider.

For a read-only integration check, run Glide.Checks.exe with **--live-teams** while the intended direct chat is active. The sample expects a unique Johan and checks that both local readers agree about draft occupancy. **--live-screen-local** checks two-step navigation in a separate test app with zero provider calls.

## Battle.net direct messages

In the English Battle.net desktop app, open a direct chat with a consenting test contact. Choose **Open chat in a new window** and leave that window visible with an empty editor. Try **Skriv til Alex på Battle.net: «Er du ledig i kveld?»** Replace Alex with the contact’s display name.

Glide checks the signed Battle.net app, the detached chat header and the editor locally. It accepts a full display name or a first name that matches only one visible direct chat. It stops if it cannot verify the recipient, finds multiple matches or sees an existing draft. Group chats and the in-game chat box are outside this workflow.

The example can place a draft immediately. A separate explicit send request can submit the message. If the result is unclear, check Battle.net before retrying.

## Context and dictation

Use the app name beside the microphone to explore the current window. Glide looks up controls locally when focus changes and when you summon it. It keeps one snapshot for up to three seconds, with at most 48 short control labels and roles. It skips passwords, field contents, browser tab titles and document text. In Mattermost, sidebar links supply visible chat names and a workspace identity when the server and team agree. Glide checks live targets again before acting. If an older profile disabled recognition, use **General → Enable window recognition** to restore it. Explicit point or button requests can still search a window.

Under **Downloads**, choose a speech model and language, then click **Use** or the download button. Whisper Large v3 Turbo (~875 MB) and Whisper Small (~265 MB) offer **English**, **Norwegian** and **Auto-detect**. Glide defaults to Auto-detect on compatible accelerated Whisper installations. When decoding on CPU, a new installation uses a fixed language based on Windows preferences to reduce delay. Your manual choice always wins. Pick Norwegian if most requests are short and in Norwegian. The local command grammar supports English and basic Norwegian. Vosk (~41 MB) provides live partial results in English. Whisper uses Vulkan with a CPU fallback. Set `CLICKY_WHISPER_CPU_ONLY=1` before starting to force CPU decoding. Microphone audio stays on the PC.

### Spoken replies

Under **General**, enable **Read voice replies aloud**. Under **Downloads → Spoken replies**, select **Get 149 MB**. Try **Listen in Norwegian** and **Listen in English**. The pack is a separate download for both editions. It includes the Talesyntese and Alba neural voices, pronunciation data and license notices. Glide verifies the pinned files, runs synthesis on this PC in a separate process and preloads both voices when spoken replies are on. Recording a new request interrupts playback.

Glide combines the transcript with Whisper’s language hint on each request. It checks the actual reply too, so a clear Norwegian answer uses a Norwegian voice even if the question was in English. Short or mixed-language phrases can be ambiguous. If synthesis is unavailable, Glide uses a matching installed Windows voice or leaves the answer on screen. There is no online speech fallback. Claude and compatible streaming gateways can start reading at the first complete sentence. Codex returns the complete answer before playback begins.

For unattended setup, run `Glide.exe --install-reply-voices` and wait for exit code 0. Code 15 indicates installation or verification failed. From a development build inside this checkout run `Glide.Checks.exe --check-replies` with the pack installed. This writes two synthetic files under `.tmp/glide-voice/samples/` and checks their transcription when Whisper Turbo is installed. No microphone or playback device is used.

Voice runs on release in Hold mode. In Active listening, press the shortcut once and speak. A pause of about a second ends the command and Glide runs it, so “open my email”, a pause, “find my calendar” runs as two commands in order, while the same words spoken without a pause reach the workflow compiler as one request. The microphone stays open for the whole session: Glide keeps recording while it transcribes and runs a command, so you can say the next one straight away. Up to twelve commands spoken while Glide is still working wait their turn, and each runs in whichever window the previous one left in front. The status line shows how many are queued. Say “stop” or “cancel that” while a command runs to end it and drop everything queued behind it; listening stays on. Each spoken command applies to the window in front when it runs, so you can keep working in other windows while you talk. Glide can bring an open app forward for a spoken command even though you pressed nothing in Glide. “Open Notepad” brings a Notepad that is already running to the front instead of starting a second one. “Minimize Notepad” takes that app's window off the screen wherever it is, and “minimize this” takes the window in front. In active listening, each thing you say is sorted before it runs: an aside is dropped, “stop” ends the work and empties the queue, half a sentence waits for the rest, and commands, questions and text to write join the queue in order. The same sentence heard twice within three seconds counts once. “No, open Outlook instead” or “actually, …” said while Glide is still busy replaces the last command waiting in the queue. Several commands in one breath are split and run one after another: “minimize Notepad and open the calculator” or “open Brave, go to vg.no and then scroll down”. A split only happens where the next words start a new command, so “search for cats and dogs” stays whole, and a sentence Glide already reads as one request (mail and calendar, a message, text to write, a verified sequence of steps) is left in one piece. When one command from a split sentence fails, the commands after it from the same sentence are skipped and Glide says how many. “Add …”, “also write …” or “legg til …” puts your words after the text already in a plain one-line box; a rich editor that already holds a draft is still left untouched. When Glide asks before doing something, the microphone now stays open and a spoken “yes”, “do it”, “send it” or “ja” presses the highlighted button, while “no”, “cancel” or “nei” cancels; anything else said then is ignored. Prompts for an assistant app go by voice too: “write fix the failing test in Claude”, “send summarize my day to ChatGPT”, “tell Codex to run the checks”, “open the conversation release notes in Claude” and “start a new chat in ChatGPT” open or switch to that app, pick the conversation by the name you said, write your words into its empty prompt box, and for “send” and “tell” point at the app's Send button and ask before pressing it. Codex means the ChatGPT app when no separate Codex app is installed. When no control carries the name you said, the on-screen planner asks the provider for the way. The provider is also told what kind of app is in front (assistant, chat, mail, browser, document or files), and with a question screenshot which other chat, mail, assistant, browser and document apps have a window open, by program name only. The screenshot is of the one window in front unless you turn on **Show the whole monitor, not only the window in front** in Settings. Then it shows everything on the monitor that window is on, and the names of your running apps with a window are sent with it. Chats, mail and other windows on that monitor can be in the picture. When a password manager, a private browser window, a protected window or another window Glide never shares is showing on that monitor, Glide captures only the window in front instead. Other monitors are never captured. Claude can also look things up for a question: in **Settings → Claude → Advanced**, **Connectors for questions** takes up to five names of connectors from your Claude account or Claude Code setup, such as `Atlassian, HubSpot`. It is empty by default, which gives Claude no tools at all. With names in it, a question may call those connectors' tools whose name starts with get, list, search, find, read, fetch or lookup, or ends in search; every other tool, every other connector and all of Claude Code's own tools are refused. This goes by the tool's name, so check what a connector offers before naming it. The answer appears when the lookup is finished instead of word by word. Screen plans and action plans never get tools. A Store app such as Calculator is recognised while minimized by the app its frame window shows. A spoken question that Glide sends to the provider includes one screenshot of the window in front when **screenshots** are allowed in Settings and that window may be shared, so “what is this about?” or a headline you read out is answered from what you are looking at. An app whose only window is minimized is brought back up when you ask to open or switch to it, and “put it in focus” or “bring it to the front” means the app you named last. A command that opens with “and”, “then”, “okay”, “now”, “og” or “så” drops that word. The bar shows **Listening · pause to run** and the microphone button stays lit for as long as Glide can hear you. Press the shortcut again to stop listening; commands you had already spoken still run. Esc stops and cancels. Glide also stops after two quiet minutes. A failed command leaves the session on, so you can say it again. The microphone closes while Glide speaks a reply and while a step waits for your choice, and opens again afterwards. Use Hold for dictation with longer pauses. A single command can be 30 seconds long. Whisper often writes a spoken address straight after the verb, such as “OpenVG.no”; Glide reads that as “Open VG.no”. Older profiles with transcript review enabled can still edit the words and press Enter. To return to immediate voice commands, turn off **Show transcript first** in General. Stay in the original window and confirm within one minute. Wait for **Listening…** before speaking. If you release before the microphone is ready, Glide discards the recording. **Downloads → Names and terms** adds local spelling hints to Whisper. Glide also draws hints from local apps, saved corrections and visible Mattermost contacts. The manual terms field is stored in plain text with ordinary preferences.

**Apps → Remembered names → Add name** lets you map a nickname or transcription error to a contact spelling or an exact Start app name. An approved app alias takes priority over partial matches. Conflicting exact matches and close spellings prompt a choice. Remove entries individually under **Remembered names**. Glide loads up to 128 approved mappings into memory from `%LOCALAPPDATA%\Clicky\names.db`. Windows DPAPI protects each SQLite record for the current user. The database contains no message history.

## Try it

| Request | Expected behavior |
|---|---|
| What can you do? | Get a local answer. Voice requests can receive spoken answers from the local voice pack or a matching Windows voice. |
| Open vg.no in my browser | Open the site in the default browser. Simple spoken domains like “vg dot no” work too. |
| I want to read the news, open vg.no | Run only the command. A spoken reason before it is dropped, unless the command points back at it (“open it”). |
| Search for cute cats | With Google, Bing, DuckDuckGo, YouTube or Wikipedia in front, open that site's results for the words. “Search YouTube for jazz” or “Google …” works from anywhere. Glide opens the results address in the default browser and types nothing into the page. |
| Okay so, um, could you open up the calculator for me? | Fillers and polite endings are dropped. “Pull up”, “take me to”, “fire up” and “head over to” work like “open”. |
| What do I have on my calendar tomorrow? | Same as “Check my calendar for tomorrow”. |
| Open vg.no, bbc.com and nrk.no in separate tabs | Open each site in its own tab, up to six. |
| I want to read the newspaper | Open the news site you visit most, if “Remember people and sites” is on. Otherwise choose from a short list. |
| I want to send a mail → Write how are you → Send to name@example.com → Yes, send | Put a mail together over several sentences. After your “yes, send”, Glide opens it in Gmail or Outlook on the web with the address and text filled in and presses Send there once. If you are not signed in, or the Send button is not found, the draft stays unsent and Glide tells you. |
| Write see you at five / Type cute cats in the search box | Write your words into the text box you clicked, or into the one field with that name. One line, only into an empty field, never a password field. Nothing is submitted. |
| Open Notepad, Calculator and Paint | Open each app in turn, up to six. |
| Make a shopping list with milk, eggs and bread / Take a note, call the dentist tomorrow | Open Notepad and write it as one line. The note is left unsaved. Notepad must have an empty tab. |
| What is 12 times 8? | Answered at once: plus, minus, times, divided by and percent of two numbers. |
| Calculate 144 divided by 12 | Also keys the sum into Windows Calculator and checks its display. |
| Ask Claude who wrote Hamlet | Sent to your provider as the question itself. |
| Click send | Point at the window’s Send button and ask before pressing it. |
| Hmm, let me think | Ignored during active listening. A sentence cut by a pause, like “Search for” … “cute cats”, is joined. |
| Bring Outlook into focus | Switch to the app's open window. “Focus Outlook” and “Take the Outlook application into focus” work too. |
| Open Calculator | Start Calculator. Glide also indexes eligible Windows Start apps in memory when it starts. |
| What can I do here? | Get a local summary of visible controls. Try “Find the search box” to point to a match. |
| Write a message to Alex Morgan and say “Are you free?” | In Mattermost, place an unsent draft after verifying the chat. Ambiguous names prompt a choice. |
| Open Mattermost, then find Alex Morgan, send a message | Glide asks what to write. Answer within one minute in the same window. |
| What can I click? | Read up to ten button labels in the current window. Some apps expose little to Windows UI Automation. |
| Point to Downloads | Look for one visible control with this exact name. The companion moves to it. |
| Click Next / Press the Subscribe button / Click on the Sport link / Klikk på Innstillinger | Press the one button, link or menu item with that name in the window in front, in any app or web page. Glide asks first when the name can have a consequence, such as Send, Delete, Pay, Install, Sign out, Save, Close, OK or Yes. |
| Click it | Within 30 seconds of pointing, request a fresh preview on the same window and confirm the click. |
| Next tab, zoom in, go back | Try individually or join with “then” in a supported browser. Some browsers don’t expose enough information to verify zoom or history changes. Place the pointer over the target window for scrolling. |
| Can you scroll lower? | Veya can suggest a shortcut. Confirm, correct, or remember it for this app for the rest of the session. |
| Don’t switch to the next tab | Glide holds the request. It takes no action and shares nothing. |
| Find my Outlook accounts | Count addresses in local Outlook profiles even when Outlook is minimized. Choose **Review** to see the addresses in Glide. |
| Open my inbox | Choose a saved or recently detected mailbox. “Open my work inbox” or “Open work at example dot com” opens a unique saved `work@example.com` shortcut directly. |
| Open Gmail | Open Gmail in the browser or choose a saved address. |
| Ask Duet to compare these offers | With Duet installed, review the text and choose **Copy and open**. Paste it yourself. The same flow supports Dots and GrokBot. |

Try one Norwegian request at a time. **Bytt til neste fane**, **Rull ned** and **Zoom inn** control a supported browser. **Åpne kalkulator**, **Hva kan jeg gjøre her?**, **Sjekk innboksen for work** and **Skriv en melding til Ada på Mattermost og si hei** run locally.

**Show performance** or **Vis ytelse** displays local session measurements. It counts verified draft placements, attempts without a verified outcome, and requests for a username. An unverified attempt may have left text in the editor. Check the chat before trying again.

The timings cover the next WPF frame after the typing hotkey, microphone readiness, release to transcript, command decisions, shortcut dispatch, verified automatic drafts and provider replies. Decision timing covers direct shortcuts, built-in apps, websites and control commands. It excludes time spent reviewing a transcript. Each row shows the sample count, median and p95 in milliseconds. The p95 is the time at or below which 95% of samples finished. Glide keeps the latest 64 durations per stage in memory. It saves no measurements or request content to disk. Reset the samples with **General → Clear session**.

**Click Downloads** can run without a second prompt only for an explicit, unique exact match. The same rule covers any named button, link or menu item, except names that can have a consequence (Send, Delete, Pay, Buy, Install, Sign in, Sign out, Save, Close, OK, Yes and similar), which always ask first. Rust verifies the window, control identity and bounds before invocation. A suggested action or **Click it** still needs confirmation.

### Mattermost direct messages

Glide may open the chat to verify the recipient. It preserves existing drafts. The English desktop app must expose a verified Send Now button for submission. Edits, corrections and uncertain matches require review. If an attempt fails, check the chat before retrying.

Glide supports the desktop app at `C:\Program Files\Mattermost\Mattermost.exe` with English accessibility labels. It checks existing direct messages first. If the person is missing, it can open **Write a direct message**, search **Direct Messages → Search for people**, then choose **Go** for one verified match. It checks the resulting sidebar link and empty composer again. Different labels, incomplete results or an ambiguous name can stop the operation. When asked, enter the exact `@username` within a minute in the same window. Glide keeps the wording while you answer.

If Glide hears “Lars Kristian” and offers one correction, choose **Remember Lars Christian…**. Check the verified `@username` and workspace, then select **Remember “Lars Kristian”** beside **Place draft**. This saves the correction for that server and team only. When automatic placement is off, the same save action can appear after you choose among several suggestions. Entries added manually or imported provide general name suggestions.

Use **Apps → Add app** for a trusted executable outside the Start menu. Glide uses its filename without the extension and checks the file hash again before opening it. If it updates, add it again. Clipboard handoffs replace your clipboard and are subject to your Windows clipboard history and sync settings.

### Mailboxes and names

Ask Glide **Find my Outlook accounts** or **Vis Outlook-kontoene mine**. It checks new Outlook’s local settings and classic Outlook’s account address fields, even while Outlook is minimized. It cannot verify sign-in. Aliases, delegated mailboxes and unsupported layouts may be absent. **Scan Outlook window** verifies the Outlook package or Office installation and checks visible top-level headings in a recognized English or Norwegian folder tree. It can briefly restore a minimized window and minimize it again if it stays in the background. Automatic lookups never restore Outlook.

**Apps → Mailbox options → Remember Outlook accounts** is off for new profiles. Existing choices are preserved. When enabled, Glide caches up to 128 recently seen Outlook addresses in `%LOCALAPPDATA%\Clicky\mail-cache.bin`, encrypted for the current Windows user with DPAPI. Each entry expires 30 days after its last observation. Glide refreshes local profiles at startup and on opening Apps. When active window recognition is enabled, focusing Outlook also refreshes profiles and visible mailbox headings. Typed and spoken inbox requests use the in-memory index. Glide supplies short name and domain spellings to local Whisper, excluding full addresses and plus tags. **Clear cache** removes recent entries. Turn off **Remember Outlook accounts** to clear them and stop automatic repopulation. Saved shortcuts remain separate.

**Apps → Find accounts** also looks for email fields in local Chrome, Edge and Brave profiles. Browser-only suggestions appear separately for review and never enter the automatic Outlook cache. Glide skips cookies and messages.

Check the mail service for each suggestion, select the addresses you want, then click **Save selected**. A Gmail address found in Outlook suggests Gmail. You can also enter an address manually. Only one unambiguous saved shortcut matching the full address or complete mailbox name opens directly. Generic, partial, conflicting and cache-only matches show choices. Opening a shortcut puts its address in a URL that can appear in browser history. The browser may still ask you to choose an account.

**Apps → Get prompt** lets you ask another assistant for mailbox addresses and app or contact nicknames you’ve already confirmed. Glide suggests familiar assistants including GrokBot, Grok, Dots and Duet from Start entries, added apps and running process names. You can use any assistant. Copy the generic prompt, paste it yourself, then paste the JSON reply into Glide and select **Review suggestions**. Check each entry before saving. Glide never sends this prompt automatically. It skips existing entries and app names missing from Start. Extra fields and ambiguous corrections are rejected. Pasted text is cleared when you leave Apps.

## Optional AI

Hover over a setting label or focus it with the keyboard for details on what Glide shares. Status and errors remain visible.

Open **AI provider**. Glide checks the local sign-in status of the [Codex CLI](https://developers.openai.com/codex/cli/) and [Claude Code](https://code.claude.com/docs/en/setup), plus the local Ollama and LM Studio ports. The **Glide only** default keeps unmatched questions local. Finding a client never selects it.

- For **ChatGPT** or **Claude**, click **Use** beside a signed-in client. **Install…** opens the official setup guide. **Sign in** opens the vendor’s login flow. **Refresh** checks again. A desktop chat app alone may lack the required CLI. Sign-in checks don’t verify billing, quotas or access to a particular model.
- With no model override, Glide reads the local Codex model catalog on each request. It prefers speed-oriented models such as Luna when available. If the catalog is missing, invalid, older than 24 hours or has no suitable entry, Codex chooses its default. Claude Code resolves the [Haiku alias](https://code.claude.com/docs/en/model-config). Glide requests low effort where supported. Check the model shown under **AI provider**. Network conditions and account limits affect actual speed.
- Open **Advanced** beside a client to update it, browse for the signed Windows executable or set arguments. Leave both fields empty for automatic detection and speed-based model selection. Supported options are `--model <id>` and `--effort low`, `medium`, `high` or `xhigh`. For example, use `--model sonnet --effort low` for Claude. Glide passes arguments individually and rejects scripts, arbitrary flags and tool or permission overrides. **Restore defaults** takes effect after **Check and save**.
- Under **Local model → Choose**, pick a detected server and chat model, then **Use model**. If you run a different server, choose **Other local server…** or use the address field directly. Enter its address, for example `http://127.0.0.1:8080`, then select **Find models**. This reads `/v1/models` on the same PC without a token or prompt. A compatible server must expose that list and accept `/v1/chat/completions`. Some servers forward requests online. Local model selection keeps the saved gateway and its credentials separate.
- Under **Gateway**, select **Custom gateway** and enter the full chat completions URL if your server needs a token, uses a different path or runs on another machine. For a [Clicky Worker](../worker/WINDOWS.md), choose OpenAI, Google Gemini or OpenRouter and enter the gateway token. Keep vendor API keys on the Worker. **Check providers** asks the gateway for configured vendor names. The local Worker URL defaults to `http://127.0.0.1:8787/v1/chat/completions`. New OpenAI and Gemini connections use `auto-fast` with the updated Windows Worker. For older Workers, enter a specific model. For OpenRouter, dynamic routing is opt-in. See [model selection and privacy](../worker/WINDOWS.md#automatic-model-selection).

Glide checks Windows signatures against the expected vendor using local trust data without an online revocation lookup. Client login and updates run only when requested. The local clients use online accounts. Glide supplies requests via standard input in a fresh working folder with restricted client options. The clients may include their own instructions or runtime metadata. Glide never reads their credential files. Failure never switches providers automatically.

### Questions and screenshots

Open **Settings → AI provider**. Selecting a provider enables fallback for questions Glide cannot answer locally. **Ask automatically** and **Include a screenshot for screen questions** default to on, including after an upgrade. **Glide only** never selects a provider for you.

- **Ask automatically** skips the extra send button on eligible unanswered questions. Turn it off to review each request. When recent chat is available, choose **Include recent chat…** to review the earlier text before sharing it. Local commands, private operations and [screen planning](#screen-planning) keep separate handling.
- **Include recent chat in follow-ups** is on by default. When Glide recognizes a follow-up in the same window with the same provider, it can share up to 10 recent question and answer pairs. The conversation expires after five minutes of inactivity. Glide shortens older exchanges to keep the total within 4,000 characters. Earlier replies may describe private details from a screenshot. Glide never resends earlier images. Turn this setting off to keep questions separate.
- **Include a screenshot for screen questions** lets Glide include one image of the active app when a question depends on what you see. Ordinary questions such as “How far away is Saturn?” get no image.
- For example, with a quest tracker visible in World of Warcraft, try **“How do I finish my current quest?”** or **“Hvordan fullfører jeg dette oppdraget?”** Glide asks the provider to identify the visible title and objective and give the next steps. If the tracker is ambiguous, it should ask which quest you mean. Guidance relies on the model’s knowledge and may vary by game version.
- While typing, check which app Glide proposes to share. Choose **Text only** to omit the image for this turn. Use **Ctrl + Enter** to include the current window for a question Glide did not recognize as visual. The reply shows the provider and whether Glide sent a screenshot. **Vis ytelse** or **Show timings** includes capture time.
- Screen questions can expose **everything visible within the chosen window**, including chat and personal details. Glide checks for restricted applications, password inputs and private browser titles. It asks before sharing images of known messaging and mail apps. These safeguards cannot detect every private detail. Choose **Glide only** or turn screenshots off whenever appropriate.

Glide uses Windows Graphics Capture on the pinned app window. It checks the window and process again, rejects blank or stale frames and limits the JPEG to a 2,560-pixel long edge and 2 MiB. An unsuccessful capture offers retry or an explicit text-only request. Try borderless or windowed mode for games with exclusive fullscreen.

A screen question includes the active app name, its version when available, a language hint and a short explanation of the local routing decision. Try **“Which version am I playing?”** with World of Warcraft in front. Glide asks the provider to distinguish a reported build number from a guess about the game release. Hover over the question above the reply to inspect the metadata. If you mention other apps in a screen question, Glide can confirm up to three matching visible app names. **“What apps are open?”** or **“Hvilke apper er åpne?”** lists visible apps locally.

Glide does not append audio, file paths, window titles, cached contacts or account lists. Private details may still appear in the image or conversation. Glide never captures screenshots for automatic chat while idle.

Visual answers cannot trigger actions. Claude accepts image data over standard input. Codex requires a temporary image file, which Glide opens for deletion at close. Clients can add runtime metadata and providers may retain requests under their own policies. Local servers must accept image content and the Windows Worker must be updated for screenshots and multiple exchanges. Glide never retries a rejected image as plain text or changes providers on failure.

For an offline check with a loopback provider, run `Glide.Checks.exe --check-questions`. It passes synthetic English and Norwegian requests through the Windows question flow, exercises the screenshot and privacy guards and checks the resulting HTTP body. No live account or microphone is needed.

Use the Windows-only Worker entry point `worker/src/windows.ts` and `worker/wrangler.windows.toml` for development and deployment. It exposes authenticated provider discovery and chat at `/v1/chat/completions`. The macOS Worker configuration exposes additional routes. See the [Windows gateway guide](../worker/WINDOWS.md) for setup.

Glide saves settings, custom paths, file hashes and mailbox shortcuts under `%LOCALAPPDATA%\Clicky\glide.json`. Windows DPAPI protects the gateway token for the current user and endpoint. Other settings are stored in plain text. Additional model downloads live under `%LOCALAPPDATA%\Clicky\models`. Learned phrases and chat context are in memory only.

## Execution boundary

Glide starts one non-elevated Rust process from its own directory. The WPF client verifies the helper against its embedded build hash, strips inherited provider variables and uses redirected anonymous pipes. Each request has one structured action, an increasing sequence number, a five-second deadline and an 8 KiB limit. Invalid frames close the channel. A cancelled or failed exchange is never automatically repeated. If an action was already delivered, cancellation cannot undo it.

Rust verifies foreground window and process identity, re-resolves Start entries, pins executable paths and checks fingerprints for custom apps. The helper accepts fixed gestures, one-use click previews and navigation operations bound to verified controls. It cannot run arbitrary command strings. The processes share the Windows user account. This limits mistakes and separates failures, but a compromised Windows account or client remains outside the protection it provides. The interface owns microphone input, provider access, reading window labels, settings, clipboard handoffs and the explicit model installation workflow.

## Build

Use Windows x64, the .NET 10 SDK and stable Rust with the MSVC x64 toolchain, Visual Studio C++ build tools and Windows SDK. The .NET build runs Cargo with the checked-in lockfile and includes the resulting helper. Place [Veya](https://github.com/tgundhus/Veya) next to this checkout as `Veya` or `Laya-Pro`, or set `VeyaRoot` in the environment. Run these commands in the Clicky root.

```powershell
dotnet publish windows/Clicky -c Release --artifacts-path .tmp/windows/build -o releases/Glide --self-contained false
.\releases\Glide\Glide.exe
```

Keep the published directory together, including the matching `glide-executor.exe`. Rust is needed only for building. The framework-dependent build needs the .NET 10 Windows Desktop Runtime. All three speech model downloads use pinned SHA-256 checks. For a portable Windows release, use `--self-contained true -r win-x64` in a fresh output folder to include .NET. Run `.\windows\package-veya.ps1 -Destination releases/Glide` with a verified English INT8 export installed locally, or pass its folder via `-Source`. Distribute `veya-english-int8.zip` and `VEYA-NOTICE.txt` with the executable. Under **Downloads → Veya · Laya engine**, **Install** verifies four pinned files and installs the model locally. The package is about 463 MB with 603 MB of installed model data. No Python or checkout is needed on the recipient’s PC.

A distributor can instead set `CLICKY_VEYA_DOWNLOAD_URL` to a direct HTTPS link to the same archive, with redirects disabled. The action becomes **Download** when no bundled package or model is present. There is no default public mirror. For development, Glide also recognizes a prebuilt `models\veya\english` beside the executable or `onnx\english` in the checkout. The last fallback uses the [Python exporter](https://github.com/tgundhus/Veya/blob/main/veya-dotnet/MODELS.md) in the Veya checkout to download and convert the checkpoint.

For scripted setup use `.\windows\setup-voice.ps1` and `.\windows\setup-veya.ps1`. The latter accepts `-Offline` for a cached checkpoint. Existing local model directories can be specified with `CLICKY_VOICE_MODEL` and `CLICKY_VEYA_MODEL`.

## Package a test release

Use PowerShell 7.2+, the VS 2022 C++ tools with the release x64 redistributables, Rust with `rust-docs` and, for the offline installer, Inno Setup 6 installed for your account. The build expects the pinned Veya export and Turbo checkpoint from local model setup. You can supply alternative source paths via `-VeyaSource` and `-VoiceFile`. Only files that match the required hashes are bundled. For a ZIP alone omit `-WithInstaller` from both commands.

```powershell
.\windows\package-glide.ps1 -WithInstaller
.\windows\verify-release.ps1 -WithInstaller
```

The packager writes the installer, portable archive and SHA-256 sidecars to `releases`. It verifies the paired Rust helper and removes developer paths and debug files. The verifier is for trusted local builds. It checks the sidecars, extracts to a unique project-local directory without registering a Windows installation, compares both payloads and runs `Glide.exe --check-install` with a minimal PATH. This command does not register hotkeys or access the microphone, Outlook or AI providers. Exit 0 means success. Codes 10 to 14 identify the UI, Rust executor, command router, Veya and speech model respectively. A portable check verifies the Veya archive. The verifier rejects repeated installer extraction to the same folder and checks the full build with both normal and CPU-only Whisper startup, including Veya inference in each run. Rebuild with serviced runtimes and review the packaged notices before further distribution.

## Verify

Run `Glide.Checks.exe --check-mail-plan` for the focused local tests and `--check-workflows` for transitions and interruption. With a visible new Outlook main window, run `--live-outlook-view journey` and press the test button to switch to Mail, select Today and independently check the view and count. The `handoff` variant uses a Norwegian request and ends in Calculator. Both interactive tests change the active view. They do not send messages or edit events.

```powershell
cargo clippy --locked --manifest-path windows/Executor/Cargo.toml --target-dir .tmp/rust/target --all-targets -- -D warnings
cargo test --locked --manifest-path windows/Executor/Cargo.toml --target-dir .tmp/rust/target
dotnet build windows/Checks -c Release --artifacts-path .tmp/windows/checks
.\.tmp\windows\checks\bin\Checks\release_win-x64\Glide.Checks.exe
```

Windows checks exercise the Rust pipe, command routing, stalled accessibility providers, invisible UI fixtures, an in-memory gateway and a simulated microphone. Voice and model checks skip when assets are unavailable. `Glide.Checks.exe --check-active-listening` runs the pause detection on synthetic audio, the spoken site names, and three commands through one continuous simulated recording when a speech model is installed. `Glide.Checks.exe --speech-hear turbo-en "Open vg.no"` prints what the installed Whisper model writes for a synthesized phrase and where the local router sends it. Timings cover routing, local inference and synthetic speech finalization. For offline install and rollback tests, put the packaged ZIP beside `Glide.Checks.exe`. Append `--render .tmp/connect/ui` to render settings offscreen and check signed client status without sending questions. Run `npm run typecheck` and `npm test` separately in `worker`.

To compare language identification and word accuracy, install the neural voices and Whisper Turbo, then run `Glide.Checks.exe --bilingual-benchmark`. It generates 12 Norwegian and 6 English clips and transcribes each twice, with and without a fixed list of synthetic spelling hints. It prints mismatches and decoding time. The model can vary between runs. This test measures synthetic speech only and executes no commands.

For a repeatable local English speech test, run the checks executable with `--speech-benchmark turbo-en`. The other modes are `turbo-auto`, `en` and `auto`. Install the matching speech model in Glide and at least one of the Windows desktop voices Zira, Hazel or George. The test synthesizes 14 phrases per available voice. It scores the transcript and the expected command, recipient and message separately, reports transcription time, and fails on a reversed negation. It uses synthetic names and never opens a chat or uses your microphone.

The two live Rust checks are optional. To read the Windows Start catalog without launching anything, run only the catalog test.

```powershell
cargo test --locked --manifest-path windows/Executor/Cargo.toml --target-dir .tmp/rust/target catalog::tests::resolves_live_apps_without_launching -- --include-ignored --exact
```

To inspect the Mattermost picker, first open **Direct Messages** with a complete, nonempty result list. Keep its window visible. The test uses the foreground window or the decimal window handle in `GLIDE_TEST_MATTERMOST_HWND`. It checks accessibility roles and available actions without typing, selecting a person or invoking controls.

```powershell
cargo test --locked --manifest-path windows/Executor/Cargo.toml --target-dir .tmp/rust/target mattermost::picker::tests::reads_open_picker_without_actions -- --ignored --exact
```

For fast offline workflow regression tests, run `Glide.Checks.exe --check-workflows`. For interactive checks, run the built `Glide.Checks.exe --live-browser` and `Glide.Checks.exe --live-workflows` separately. The browser check creates a disposable Edge profile and three local pages under the checkout’s `.tmp/adaptive/browser`. The desktop check opens a fixture, then a test command bar. Select the fixture if necessary and press **Run Glide test**. Leave focus alone while Glide checks Windows OCR, Calculator and File Explorer. The check leaves real application windows open. The regular suite never starts these live workflows.

Run `Glide.Checks.exe --live-journey` for the combined check. It runs the browser tests, then uses the test bar to launch a single guarded request that selects two specific pages and switches to Calculator. Use at most one visible Calculator window. The test verifies the native title of each local page and Calculator’s identity and controls.

### Screen planning checks

Run `Glide.Checks.exe --check-screen` for offline checks of control discovery, simulated providers, replanning, cancellation and session permissions. The full suite also exercises Veya when the checkpoint is installed.

Run interactive checks one at a time. For the provider checks, set `$model` to the installed model ID and adjust the loopback endpoint to match your local chat server. Use a server that accepts requests without a token and keeps them on this PC.

```powershell
$checks = '.\.tmp\windows\checks\bin\Checks\release_win-x64\Glide.Checks.exe'
$endpoint = 'http://127.0.0.1:8080/v1/chat/completions'
& $checks --live-screen $endpoint $model
& $checks --live-mattermost-veya
& $checks --live-mattermost $endpoint $model
```

- `--live-screen` opens a disposable test window. Activate it if needed. The model selects a tab and then sees a newly visible field. The test verifies keyboard focus and empty fields.
- `--live-mattermost-veya` requires the installed Veya checkpoint and fails if the run calls a provider.
- `--live-mattermost` tests the same app with the local chat server. The request uses a fixed goal and standard control labels.

For either Mattermost test, bring the desktop app to the foreground. Start with **Write a direct message** visible or with **Direct Messages** open and focus away from **Search for people**. Both tests check that the search field receives focus. They leave the picker open without typing, choosing a person or sending anything.
