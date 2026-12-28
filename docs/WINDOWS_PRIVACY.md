# Muesli for Windows — Privacy

Muesli is a local-first dictation and meeting-transcription application.

## Usage analytics

Usage analytics are enabled by default in released builds. Turn off **Settings → General → Share usage analytics** to stop sending events. The choice takes effect immediately and is remembered across restarts. If Muesli cannot read its settings file, it treats analytics as turned off.

When enabled, Muesli sends these events to TelemetryDeck, using the same names as Muesli for macOS:

| Event | When | Extra fields |
| --- | --- | --- |
| `TelemetryDeck.Session.started` | The app is launched | none |
| `onboarding.completed` | Setup is finished | none |
| `dictation.started`, `dictation.finished` | A dictation starts recording and ends | `outcome`, `saved` (yes/no), `delivery` (success/failed/none) |
| `meeting.started`, `meeting.finished` | A meeting recording starts and is saved, discarded or fails | `outcome`, `saved` |
| `workflow.started`, `workflow.finished` | A media file import starts and ends | `feature` (imported), `outcome` |

`outcome` is one of success, cancelled, failed, discarded or partial. Every event also carries the platform (Windows), the app version, the release channel, a session ID that is new on each launch, and a hash of a random installation ID stored in the Muesli profile. That ID is not derived from the PC, the Windows account or anything you entered. As with any request, TelemetryDeck's server sees the sending IP address; TelemetryDeck states that it does not store it.

Audio, transcripts, notes, titles, file paths, window and app names, microphone names, model names, API keys, account details and error messages are never part of an event: the code that builds events accepts only the fixed values listed above.

Only a release package reports to the production TelemetryDeck app. Builds made from source, development slots and CI builds carry no analytics channel and send nothing unless a developer opts a build into the separate development app. Events are best effort: they are never queued to disk or retried, and an event still waiting when you opt out is dropped.

## Audio and transcripts

- Dictation audio is captured to one or more reserved `dictation-tmp-*.wav` segments. Route changes close the current segment before Windows default-device or selected-device recovery, and reserved `dictation-merged-*.wav` files are created locally only when needed. After local transcription finishes (including failure, cancellation, and no-speech paths), all temporary segments and merged files are removed; the next app start removes any reserved files left by a crash before opening the microphone. At most one `last-dictation.wav` file is retained for the local benchmark tool; retention is limited to 10 minutes and 96 MiB, and an over-limit capture removes the previous alias instead of retaining new audio.
- Meeting microphone and system audio are captured into separate, session-owned parts under `%APPDATA%\muesli\captures\in-progress\<meeting-id>\`. A redacted, versioned journal retains those parts across suspend, shutdown, capture failure, finalization cancellation, or a crash so the user can explicitly recover an interrupted recording. Empty or unusable parts are not promoted to a meeting.
- If **Save meeting recording** is enabled, Muesli stores unique `microphone.wav` and `system.wav` files under `%APPDATA%\muesli\captures\recordings\<meeting-id>\`. If it is disabled, Muesli removes session-owned meeting audio only after the meeting record is durably persisted. Cancelling a recording attempts to delete its temporary session directory; a deletion failure is reported rather than treated as success.
- Imported media remains in its original location and is user-owned. Muesli never deletes an imported source file.
- If you choose **Remember**, Muesli saves the profile name and binary voice embedding in `muesli.db`, protected with Windows DPAPI for the current user. Meeting IDs, original speaker labels, source hashes and model fingerprints are stored separately from the encrypted fields in the same database. Database backups include this data. Deleting a meeting removes its links and temporary samples. Use **Manage voice profiles** to delete an enrolled voice and its embeddings. The first upgrade imports the previous encrypted profile file before removing it. See [Voice Memory](VOICE_MEMORY.md).
- Dictation history, meetings, raw and edited transcripts, generated and manual notes, folders, templates, dictionary entries and remembered corrections are stored in `%APPDATA%\muesli\data\muesli.db`. Each dictation pasted into an app also records that app's executable and display name (for example `slack` and `Slack`), read from the process once the paste succeeds (a failed or cancelled paste records no app); window titles are never read or stored, and private-mode dictations are not saved at all. That app's icon is kept as `%APPDATA%\muesli\app-icons\<app>.png` (from the program file, or a Store app's package logo) so dictation rows can show it; it is refreshed after 30 days and stays after the app is uninstalled. Deleting the last dictation for an app, or clearing all dictations, deletes that app's icon. Settings and in-progress recording recovery journals remain atomic JSON; audio and downloaded models remain files.
- Deleting a dictation or a meeting removes it from the database and from search. Muesli keeps no backup copies of the database. SQLite does not overwrite freed space immediately: deleted text can remain in unused pages inside `muesli.db` until that space is reused, although it is no longer reachable through the app.
- Muesli does not read, convert or delete `windows-*.json` history files left in the data folder by pre-release development builds; it ignores them. `database-schema.md` in the repository documents what the database holds.

The About page includes an explicit capture-inspection action for legacy or interrupted top-level capture files. It reports file count and size and asks for confirmation. It excludes retained meeting recordings, imports, transcripts, settings, models, and the bounded latest-dictation file.

## Models and optional cloud processing

- Offline ASR and speaker-diarization models download only after an explicit user action from pinned HTTPS release URLs into `%USERPROFILE%\.cache\muesli`. Archives and every ASR file required at runtime are SHA-256 verified before native initialization. Choosing a dictation or final-meeting role does not access the network.
- Live transcription is off by default. Preparing Nemotron 3.5 and Silero is an explicit network download into `%APPDATA%\muesli\streaming-models`; preparing does not select or enable live transcription. Archive, ASR-file, and VAD SHA-256 hashes are pinned and verified. Once prepared, live preview, VAD, final ownership, and measured-gap recovery run locally and do not send audio or transcript text over the network.
- Optional Qwen/GGUF cleanup is disabled by default. Models offers explicit download and verification; existing manually placed GGUF files remain usable.
- The **local** summary provider keeps meeting summarization on the device.
- **Ollama**, **LM Studio**, and the **Custom HTTP** provider send the transcript only to the endpoint you configure. On a loopback (localhost) endpoint nothing leaves the machine; pointing any of them at a non-loopback host is disclosed in the UI as leaving the machine. LM Studio needs no credential.
- Selecting **OpenAI** or **OpenRouter** sends the full meeting transcript and the selected summary instructions to that provider. Their service terms and privacy policies then apply. Provider failures are disclosed in the UI and Muesli preserves the transcript while producing a local fallback summary.
- **Chat** uses the provider chosen for meeting notes; there is no separate chat provider. Nothing is sent until you send a question. Each question sends the question, the earlier questions and answers of that chat, any files you attached, and a short list of the skills and tools chat has.
- With no meeting attached (the composer says **Saved history**), the model can also search your saved dictations, meetings and other chats, including with read-only database queries. It decides when a question needs them. What a search returns is sent to the provider; the steps shown above an answer list each search. A question that needs none of it, such as "what is 17 × 23", sends none of it.
- With meetings, a folder or a date range attached, the model can read only those meetings: no other meeting, no dictation and no other chat. A meeting you attach by name is sent with its title, date and the passages that fit, before the model asks for more.
- Attached files stay where they are; Muesli stores their path, size and a hash. Text is read from documents on this PC (Windows OCR for scans), and images are sent only to providers that accept them. A follow-up question can open a file from an earlier message of the same chat again; the steps above the answer show when it does.
- Chat can list and change a fixed set of everyday preferences, such as the theme or the dictation mode, when you ask it to. It cannot change providers, keys, privacy choices or whether Muesli starts with Windows.
- **MCP connections** are off until you add one in **Settings > Experimental**, and a new connection starts with no tools allowed. Chat can use a connection only for a message you pick it for, from the **+** menu or the **@** list; typing its name does not pick it, and one message uses up the choice. It can call only the tools you allowed, at most 12 times for one answer.
- When a connection is picked, the model decides what to put in a tool request, which can include details from your question, meetings, dictations and earlier chats. The request goes to that server, and its reply goes to your AI provider. The steps shown above an answer name the server and tool and show exactly what was sent. Muesli treats replies as untrusted text, limits their size, and does not let a server ask the model or you for anything. A server's own terms and privacy policy apply to what it receives.
- A local MCP server is a program that runs on this PC with your Windows account's access; Muesli does not restrict what it reads or sends. It starts when you inspect its tools or when an answer uses it, and it is ended, with everything it started, when that is done. It gets basic Windows environment variables and the ones its configuration names, not the rest. A hosted server is contacted over HTTPS (HTTP only on this PC), and a redirect to another server is refused.
- A connection's address, arguments, headers, tokens and environment values are stored in Windows Credential Manager for the current Windows user. The files under `%APPDATA%\muesli\MCP` hold only its name, the server's host or command, and the allowed tools with their descriptions. Removing a connection deletes both. Importing reads the MCP configuration of Codex or Claude Code by running that app's own command, only when you ask; Claude Code contacts its configured servers when it lists them. Logs never record requests, replies or credentials.
- The **local** notes provider cannot answer questions, so with it selected chat is unavailable and sends nothing; chat never falls back to another provider. The composer names the model that will answer, and its menu says where each provider sends text. Changing it there changes it for meeting notes too.
- Chats are stored only in `muesli.db`. An answer and its quoted passages are deleted with any dictation, meeting or chat it was written from. Logs record a chat failure as a reason code, never the question, the answer or your history.
- API keys can come from `OPENAI_API_KEY`, `OPENROUTER_API_KEY`, or `MUESLI_CUSTOM_LLM_API_KEY`. Keys entered in the UI are masked and stored in Windows Credential Manager for the current Windows user (the custom HTTP key under `custom-llm-api-key`); they are not written to `windows-settings.json`.

## Meeting detection

When enabled, Muesli examines foreground and visible-window metadata, supported meeting-app process names, and—where browser accessibility permits—meeting URLs to recognize Google Meet, Zoom, Teams, and Webex. Detection happens locally. Logs record process/platform diagnostics and hashes or redacted values rather than complete titles, URLs, meeting codes, document names, or email subjects.

While a meeting records, Muesli checks on this PC whether it seems to have ended: whether the meeting app is still using audio, and whether the last transcribed words sound like a goodbye followed by quiet. It then offers **Stop & save** once. The check sends nothing, logs no transcript text, and never stops a recording by itself. Separately, Muesli stops and saves a recording when the drive it records to has less than 1 GB free.

For a detected meeting with a live process ID on a supported Windows build, Muesli first attempts Windows process-tree loopback for the remote-participant track. If targeted activation is unavailable or fails, the app explicitly warns that it is using render-endpoint loopback. Endpoint loopback can include unrelated sounds played through that Windows output device. Manual recordings do not claim process isolation.

## Optional post-meeting automation

Post-meeting executable hooks and automatic Markdown export are disabled by default and apply only to future completed recordings or successful recovery completions after the meeting is durably saved. Opening, editing, manually exporting, or re-summarizing a meeting does not run automation.

The user chooses an exact `.exe`; Muesli starts it directly without a command shell and sends a versioned JSON payload over standard input. Audio and provider secrets are never payload fields. Transcript exposure is a separate explicit setting: metadata only (default), inline transcript, or the path of a successful automatic export. Generated and manual notes are payload fields when the hook is enabled.

Hook output is untrusted. When a production meeting contains transcript or notes content, retained stdout/stderr is replaced with a redaction marker; the metadata-only manual test retains only bounded secret-pattern-redacted output. Automatic Markdown files are written to a user-selected, user-owned destination with collision-safe names; Muesli does not overwrite or delete published/user files there. It owns only hidden `.muesli-automation` idempotency records and hidden temporary files, which it may recover or remove.

## Optional Computer Use

Computer Use is disabled by default and can start only from its dedicated voice-session control after explicit provider/model, application allowlist, limits, and credential configuration. Ordinary dictation text, meetings, saved records, clipboard content, and post-meeting hooks cannot enter planner mode. OpenAI receives the explicit command and a privacy-minimized description of the single approved foreground window; there is no silent provider fallback.

The observation excludes password fields, element values, titles, unrelated windows, Credential Manager, clipboard data/history, browser history, cookies, and downloads. Window text, page text, and screenshots remain disabled until a separately qualified masking implementation exists. Browser control, when enabled, uses only an explicit loopback DevTools endpoint and exact allowlisted HTTPS origins. The bounded local trace stores action categories and outcomes, never commands, values, URLs, titles, screenshots, provider bodies, credentials, or exception text.

## Logs and deletion

Logs are stored under `%APPDATA%\muesli\logs`, rotate after 14 days or a bounded total size, and contain runtime state, model/provider identity, timings, process name, capture mode, route state, repair counts, redacted errors, and operational counts. Dictation does not read or hash the active window title for diagnostics. Meeting-session diagnostics do not record transcript text, meeting titles, URLs, meeting codes, or audio paths. Logs are not intended to contain transcript text, API keys, full URLs, or full window titles.

Users can delete history in the app, delete owned audio when deleting a meeting, clear stored provider keys, clear model caches, inspect legacy captures, and remove remaining Muesli data through normal Windows file-management or uninstall workflows. Uninstall does not silently delete transcripts or recordings.
