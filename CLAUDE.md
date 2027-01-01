# Muesli Windows development guide

Muesli is a local-first Windows dictation and meeting-transcription app. The shipping product is
the packaged WinUI 3 application in `windows-native/Muesli.Windows.WinUI/`, targeting .NET 10 and
x64. The old WPF product shell and WPF indicator companion have been removed; the floating indicator is drawn in-process.

Shared behavior belongs in `Muesli.Windows.Core` or `Muesli.Windows.Platform`. The WinUI project
owns active pages, view models, dialogs, activation, and packaged Windows App SDK integration.
There is no Python worker in the shipping runtime.

## Contributions

- Follow the [DCO contribution requirements](CONTRIBUTING.md#developer-certificate-of-origin).
  For authorized commits, use `git commit --signoff`. Before pushing or merging,
  verify the author's `Signed-off-by` trailer on every non-merge commit in the PR
  or check the author's individual remediation. Preserve authorship and never
  sign for someone else.
- Use the [pull request template](.github/pull_request_template.md), including
  validation, contribution rights, third-party sources and licenses, and material
  AI assistance. Only mark certifications the contributor has confirmed.

## Shared Windows handoffs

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

## Build and launch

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

## Package

```powershell
.\scripts\package-windows-v1.ps1
```

That compatibility command routes to the WinUI MSIX packager and produces an unsigned package.

## Release

```powershell
.\scripts\release-windows.ps1 -Version 0.1.0 -DryRun
.\scripts\release-windows.ps1 -Version 0.1.0
```

The release is built by the `Windows release` GitHub Actions workflow, not locally; the script
checks preconditions, starts the workflow, verifies the draft's assets and publishes. GitHub
Releases carries the unsigned developer build as a pre-release; signed distribution is through the
Microsoft Store. Read `docs/WINDOWS_RELEASE.md` before changing the release path. Never publish,
tag or submit to the Store without the owner's explicit go-ahead.

## Product rules

- Local transcription is the default and must fail closed when its selected model is unavailable.
- Microphone and meeting-loopback capture must always be explicit and visibly disclosed.
- Never add fake history or placeholder product data.
- Library history lives in SQLite (`data\muesli.db`); read `database-schema.md` before changing persistence. Never edit a shipped schema version; add a new numbered migration. Preserve compatibility with existing settings files. JSON history files from pre-release builds are ignored: the app never reads, converts or deletes them.
- Keep the retired WPF product shell out of the active solution and release path.
