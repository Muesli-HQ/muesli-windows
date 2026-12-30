# Releasing Muesli for Windows

One command releases Muesli for Windows:

```powershell
.\scripts\release-windows.ps1 -Version 0.1.0
```

It checks the repository, has GitHub Actions build and verify the package, verifies what GitHub
then serves, and publishes. Nothing is built or signed on your machine.

## What a release is today

| Channel | What ships | Who it is for |
|---|---|---|
| GitHub Releases | The **unsigned developer build**, marked as a pre-release | Developers and testers with Developer Mode on |
| Microsoft Store | The Store package, signed by Microsoft after certification | Everyone else |

There is no code-signing certificate, so the GitHub build cannot be installed by double-click.
Each release carries `Install-MuesliDeveloperBuild.ps1`, which unpacks and registers the package
for the current user. The package keeps the development identity (`Muesli.Windows`,
`CN=AppPublisher`) and sends no usage analytics.

When a certificate exists, `scripts/build-signed-release.ps1` already packages, signs and verifies
a production MSIX; the release workflow gains a signing step and the GitHub build stops being a
pre-release. Until then the release script refuses a package that carries a production publisher.

## Prerequisites

- Windows PowerShell 5.1 or later, `git`, and the GitHub CLI (`gh auth status` must pass) with
  write access to the repository.
- The version is set and merged (see below), and `docs/release-notes/<version>.md` is written.
  Notes are hand-written, in the same style as the macOS app: a `##` heading, bold-lead bullets,
  then `### A few details`. The install steps and checksums are appended automatically.
- A clean checkout of `main`, level with `origin/main`, whose CI (`ci-gate`) passed.

## Setting the version

The version lives in `Directory.Build.props` (`MuesliVersion`), the manifest, and the project
references recorded in the NuGet lock files; `-SetVersion` updates all three. `main` is
protected, so the bump goes through a pull request:

```powershell
.\scripts\release-windows.ps1 -Version 0.1.1 -SetVersion
```

Write `docs/release-notes/0.1.1.md`, commit both on a branch, and merge the pull request. Tags
are `v<version>`.

## Rehearsing

```powershell
.\scripts\release-windows.ps1 -Version 0.1.0 -DryRun
```

A dry run does everything except create a tag or a release: preconditions, the full build and
gates on GitHub Actions, then a download and verification of the result into
`artifacts\release-dry-run\<version>`. It works from any pushed branch. A pull request that
touches the release tooling also runs the workflow as a dry run.

## What each stage does

1. **Preconditions** (local). Version set consistently, release notes present, clean tree on
   `main` level with `origin/main`, CI passed on the commit, no tag or release for the version.
   A manifest with a development-slot identity is refused.
2. **Build and verify** (`.github/workflows/windows-release.yml`). Runs the unit tests, builds
   the Release x64 MSIX through `rehearse-windows-release.ps1`, runs the smoke checks and
   `qualify-windows-release.ps1`, then `stage-release-assets.ps1` checks the package identity
   and writes the assets with `SHA256SUMS.txt`. A second job creates a **draft** pre-release
   with those assets. No tag exists yet.
3. **Verify** (local). Downloads the draft's assets from GitHub, checks every file against
   `SHA256SUMS.txt`, and re-checks the package identity and version.
4. **Publish** (local). Publishes the draft, which creates the tag at the built commit, and
   prints the release URL, tag and asset checksums.

Every stage stops the release on failure, with a message saying what to fix. Only stage 4 makes
anything public.

## The command line tool in the package

`muesli-cli.exe` ships inside the MSIX beside the app. The WinUI project references
`Muesli.Windows.Cli`, which is built self-contained for `win-x64` so it starts from the .NET
runtime the package already carries. The manifest declares a console execution alias, so after
install `muesli-cli` is on PATH for that user (through `%LOCALAPPDATA%\Microsoft\WindowsApps`)
with no setup. `test-winui-msix.ps1` fails a package that is missing any of its four files.

A development slot registers the alias as `muesli-cli-dev<slot>` instead, so testing a branch
never takes `muesli-cli` away from the installed Muesli.

Keep the alias on the app's own `Application` entry. A second `Application` would have to carry
the Store display name, and the Store packager rejects one that does not.

## Microsoft Store

Store drafts and submissions now include [repository-managed listing content](../store/README.md)
and versioned release notes. For a metadata or artwork change without a new package, use the
separate **Windows Store listing** workflow on main. Start with **preview**.

The published product is [9NL9X2427H2F](https://apps.microsoft.com/detail/9NL9X2427H2F).
Use **Windows release** on main, including for the usual GitHub developer prerelease.
A push, a PR, a GitHub release created by hand and a dry run cannot submit packages.

### Connect once

1. Associate the publisher's Entra tenant in Partner Center. Register a single-tenant application
   for this repository, then add it as a Manager in Partner Center user management.
   [Microsoft prerequisites](https://learn.microsoft.com/windows/uwp/monetize/create-and-manage-submissions-using-windows-store-services)
2. Restrict the GitHub environment `microsoft-store` to the main branch only.
   Add a [federated credential](https://docs.github.com/en/actions/how-tos/secure-your-work/security-harden-deployments/oidc-in-azure)
   with issuer `https://token.actions.githubusercontent.com`, audience `api://AzureADTokenExchange`
   and subject `repo:Muesli-HQ/muesli-windows:environment:microsoft-store`.
   Check the repository's actual OIDC subject format before granting access.
   Set environment variables `PARTNER_CENTER_TENANT_ID` and `PARTNER_CENTER_CLIENT_ID` to the two GUIDs.
   No client secret is used. Limit changes to main workflows since other jobs targeting the
   same environment can also request a token.
3. Run Windows release on main with the current version, dry run checked and
   `store_submission=check`. This only reads the app and its published submission.
   Expect the product ID and pending status in the job summary. Resolve any existing draft first.
4. For the first real update, qualify the package and use an explicit `-StoreSubmission submit`.
   After confirming the result, set **repository** variable `WINDOWS_STORE_MODE` to `submit`
   for the normal one-command cadence. Unset it or set it to `none` to disable automatic delivery.

### Release an update

```powershell
.\scripts\release-windows.ps1 -Version 0.2.3
```

The default `auto` follows the repository variable. Override with `-StoreSubmission none` for
a developer-only release. The Store job checks the same-run evidence, SHA-256 and MSIX identity,
copies the live listing, replaces its single x64 package, uploads a ZIP and verifies manual
publication before requesting certification. The GitHub asset has a different identity.

Draft and submit require the expected Store product ID and package identity name.
The workflow verifies the MSIX name and publisher against `windows-native/store-identity.json`.
Partner Center can omit `packageFamilyName` or `publisherName`. When returned, each must
match exactly. A blank, null or conflicting value stops the run before it creates a draft.

A successful request starts processing. Check certification in Partner Center and choose
**Publish now** when ready. This does not automate WACK, interactive QA or listing edits.

`draft` creates a real uncommitted API submission. Use this only for a supervised API rehearsal.
Save the ID from the run. To continue, read back that exact submission, check the package and
Manual mode and [commit it via the API](https://learn.microsoft.com/windows/uwp/monetize/manage-app-submissions).
Do not edit an API draft in the web UI. After a timeout or partial failure, inspect the ID and
status before retrying. The workflow never removes a pending submission or retries a write.
Multiple architectures or packages require a separate package replacement plan.

## Recovering from a failed release

| Where it stopped | State | What to do |
|---|---|---|
| Preconditions | Nothing happened | Fix what the message names and run the command again |
| Workflow failed | No draft, no tag | Open the run it links, fix and merge, run again |
| Draft created, verification failed | Draft exists, not public | Delete the draft on the Releases page, then run again |
| Draft created, script interrupted | Draft exists, not public | Run the same command again: it finds the draft for this commit, verifies and publishes it |
| Draft created, Store step failed | Draft exists, not public | Check Partner Center for a partial submission first. Once safe, fix the cause, run `gh run rerun <run id> --failed`, wait for it, then run the same command again. The script refuses to publish while that run is failed |
| Published | Public release and tag | Do not move the tag. Fix forward with the next version |

A draft for the version that the release did not create (different commit or different assets)
is never touched; the script stops and asks you to delete it or pick another version.
