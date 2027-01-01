# AGENTS.md — Muesli Windows

## Project Context

- Windows-native WinUI 3 app for local-first dictation and meeting transcription.
- OG macOS reference repo: `C:\Users\madha\Downloads\muesli-main\muesli-main`.
- Shipping app: `windows-native/Muesli.Windows.WinUI/`.
- Shared product code: `windows-native/Muesli.Windows.Core/` and `windows-native/Muesli.Windows.Platform/`.
- The retired WPF product shell and WPF indicator companion have been removed. The floating indicator and meeting prompts are WinUI windows in the app process.
- Legacy Electron/web files exist on disk but are excluded from git.

## User Preferences

### Git / Version Control

- **NEVER auto-push to git unless the user explicitly says "push to git".**
- The user will review and push manually when ready.
- Keep changes in the working directory until explicitly approved for commit.
- Follow the [DCO contribution requirements](CONTRIBUTING.md#developer-certificate-of-origin).
  For authorized commits, use `git commit --signoff`. Before pushing or merging,
  verify the author's `Signed-off-by` trailer on every non-merge commit in the PR
  or check the author's individual remediation. Preserve authorship and never
  sign for someone else.
- Use the [pull request template](.github/pull_request_template.md), including
  validation, contribution rights, third-party sources and licenses, and material
  AI assistance. Only mark certifications the contributor has confirmed.

### Shared Windows handoffs

For maintainers with the private context checkout, Codex and Claude use the same
`~/muesli-context-backup/Context/windows/` folder across machines and source worktrees.
Keep private notes outside this repository. Contributors without access can use public PRs
and Git history and continue without the private skills.

- Before substantial work, use `muesli-windows-historical-context` to refresh a clean
  checkout, find earlier decisions, and verify them against current source and PR state.
- Before switching machines, pausing significant work, or ending a session, use
  `muesli-windows-context-handoff`. Record the branch and SHA, machine, agent, lane,
  decisions, failed attempts, verification gaps, and next action. Flag uncommitted files.
- On PR review, enqueue, or merge, use `muesli-windows-merge-pr-handoff`. Update one
  record per Windows PR in place. Verify the merge SHA before marking it merged.
- Publish only reviewed, authorized Markdown to the private backup. Exclude credentials,
  raw chats, recordings, and user data. If offline or facing conflicting edits, preserve
  drafts and report pending sync. Never force-push or overwrite another session's work.
  The handoff workflow grants no permission to push, approve, or merge application code.

### Code Style

- Follow existing WinUI 3/XAML patterns in the active app.
- Prefer exact clone of macOS behavior where possible.
- Put reusable nonvisual behavior in Core or Platform, not the UI project.
- No placeholders or fake data.

### Testing Workflow

- **After every project update made by Codex, automatically build and launch/relaunch Muesli with its dashboard visibly open and foregrounded before reporting completion.**

#### Reusable Windows dev lanes

Use only **A, B, or C** for local Windows development on each machine. Codex and Claude share
these three lanes across all checkouts, PRs, benchmarks, and QA sessions. Never create a slot
named after a branch, PR, task, or agent.

1. Check `Get-AppxPackage MuesliDev* | Select-Object Name, InstallLocation` and
   `Get-Process Muesli.Windows.WinUI -ErrorAction SilentlyContinue | Select-Object Id, Path`.
   Reuse this task's lane. For new work, choose the first free lane in A/B/C order.
   An installed lane is reusable. Check for active builds and manual testing before replacing it.
2. Keep the same lane through verification and report the machine and letter. If all three are
   busy, wait or coordinate a handoff. Never stop another session or use production as overflow.
3. Build and launch from the intended checkout. Substitute the chosen letter for A.

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\run-windows-dev.ps1 -Slot A
```

The launcher builds by default. Use `-SkipBuild` only after building the same checkout with
`dotnet build .\windows-native\Muesli.Windows.WinUI\Muesli.Windows.WinUI.csproj --no-restore -p:Platform=x64`.

Verify that the running executable is under the intended checkout's `bin\dev-slots\MuesliDevA\AppX`.
If Windows launches a different checkout, stop and resolve the registration before testing.
Only close instances you started in your own lane. Preserve lane data, settings, permissions,
and the shared model cache. `-FreshProfile` skips initial settings seeding and does not reset a lane.

Use `scripts\run-windows.ps1` only when testing the regular package is explicitly requested.
Always launch through a packaged launcher. Never run the WinUI executable directly.

After launch, check the latest `muesli-*.log` entries in the chosen lane's
`%APPDATA%\MuesliDevA\logs` or its package's `LocalCache\Roaming\MuesliDevA\logs` for fresh
`ERROR`, `Unhandled UI exception`, or `XamlParseException` entries.

- If the change is packaging-related, also run the relevant MSIX package smoke tests.

## Shared Swift Core (MuesliCore)

- Portable domain algorithms (transcript normalization, word count, insights text analysis, LZFSE, crypto, mel) live in the shared Swift `MuesliCore` package at `native/MuesliNative` in the macOS repo.
- Windows consumes selected shared algorithms through `MuesliCoreABI.dll` (`Sources/MuesliCoreABI`). The bridge is built and staged by `scripts/build-swift-core-bridge.ps1` and loaded only by full path from the application directory (`Services/Text/TranscriptTextProcessingBootstrap.cs`).
- **Windows SQLite remains authoritative for Windows persistence.** macOS and Windows intentionally use platform-specific persistence adapters. The Swift `DictationStore` ABI exports (`open`/`insert`/`recent`) remain a tested capability and are **not** connected to the live Windows database; do not migrate `muesli.db` or create a shadow database.
- New duplicated C# business logic should not be added when an equivalent canonical Swift implementation exists. `LibraryMetrics.CountWords` and dictation transcript normalization route through `ITranscriptTextProcessor`.
- A parity-tested managed fallback (`ManagedTranscriptTextProcessor`) keeps dictation working if the bridge is missing; it must stay behaviorally identical to Swift.
- UI and OS integrations (WinUI, WPF pill, hotkeys, audio, tray, packaging) remain native to each platform.

## Architecture Notes

- `Muesli.Windows.WinUI/App.xaml` — shared WinUI resources and styles.
- `Muesli.Windows.WinUI/MainWindow.xaml` and `MainPage.xaml` — active application shell.
- `Muesli.Windows.WinUI/Pages/` and `ViewModels/` — feature UI.
- `Muesli.Windows.Core/` — platform-neutral domain, persistence, and transcription behavior.
- `Muesli.Windows.Platform/` — Windows capture, hotkey, shell, and OS integrations.
- The library (SQLite and captures) is in `%USERPROFILE%\Muesli\`, or `%USERPROFILE%\Muesli Library\` when something else has that name, and survives uninstall. Settings (JSON), logs and caches are in `%APPDATA%\muesli\`. Never delete, move or adopt a folder without a valid `muesli-library.json`, and never continue deleting a library at startup without asking. Do not store user content in AppData, and do not add `unvirtualizedResources` or disable write virtualization: Microsoft denied that exception.

## Known Risks

- WinUI is now the only shipping shell; stale WPF release scripts or documentation must not be reintroduced as defaults.
- Package identity, startup registration, notifications, and activation must be tested through the packaged launch path.
- Always verify real UI behavior after changes; do not rely on build success alone.
