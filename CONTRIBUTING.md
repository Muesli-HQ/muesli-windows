# Contributing to Muesli for Windows

For larger changes, open an issue first to discuss the design. Keep pull requests
focused and add regression tests for behavior changes.

## Contribution license

By submitting a contribution, you agree to license it under the project's
[MIT License](README.md#license). Only submit work you have the right to share
under those terms. Obtain any required permission from your employer, client,
institution, or other rights holder before contributing.

## Developer Certificate of Origin

Read the [Developer Certificate of Origin 1.1](DCO). Signing off certifies that
you have the right to contribute the work under the project's license. Your
name and email will be part of the public commit history.

Sign off each non-merge commit you author. Check that your Git name and email
are correct before you commit.

```powershell
git var GIT_AUTHOR_IDENT
git var GIT_COMMITTER_IDENT
git commit --signoff -m "Describe the change"
```

Git uses the committer's identity for the trailer. It must match the commit
author's name and email. The trailer looks like this.

```text
Signed-off-by: Your Name <your-email@example.com>
```

A cryptographic signature (`git commit -S`) alone does not certify the DCO.
When editing on GitHub, use the sign-off option in the commit dialog.

### Check your branch

For a pull request targeting `main`, compare each author with the sign-offs
on their commit. Substitute the actual base branch for a stacked pull request.

```powershell
git fetch origin main
git log --no-merges --format="%h %an <%ae>%n%(trailers:key=Signed-off-by,valueonly)" origin/main..HEAD
```

If you forgot to sign off your own latest commit, confirm you can certify it
and that your Git identity matches the author. Then amend it before pushing.

```powershell
git commit --amend --no-edit --only --signoff
```

For an earlier commit, amend just your own affected commit during an interactive
rebase. Amending or rebasing changes commit IDs. On a shared branch, follow
the DCO check's individual remediation instructions to add a signed-off
follow-up commit without rewriting history. Only the original author may do
this. Never sign on someone else's behalf or override a missing sign-off.

This applies to all pull requests merged after adoption, including those
already open. Resolve any DCO failures before merging.

## Pull requests

Use the [pull request template](.github/pull_request_template.md) even if you
open the PR with a CLI. Complete the certification checklist and both
disclosures. Write “None” when a disclosure does not apply.

- Describe the change and what you verified. Run the
  [Windows tests](README.md#tests-and-qualification) and launch a
  [packaged dev lane](AGENTS.md#reusable-windows-dev-lanes). Report any checks
  you could not run. Packaging changes also need MSIX smoke tests.
- Identify third-party code, models, datasets, media, and other assets.
  Include each source and its license or applicable terms.
- Name any AI tools that materially assisted and describe their role. You
  remain responsible for reviewing and testing the resulting changes and
  checking for third-party obligations.
- Keep credentials, private recordings, transcripts, local app data, downloaded
  models, and build outputs out of commits and PR descriptions.
