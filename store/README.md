# Microsoft Store listing

[listing.json](listing.json) manages selected fields of the existing Windows listing.
The initial English description, short description and features come from the published
0.2.2 listing. Screenshots, keywords, logos and other unconfigured content stay in Partner
Center until a PR explicitly manages those fields. Use only public, rights-cleared media
with demonstration data. Files committed here are public before certification.

## Update the Store without a build

1. Edit the content here, run the checks below and merge the reviewed PR.
2. On GitHub open **Actions → Windows Store listing → Run workflow** on `main`.
   Choose **preview** (default). This reads the published submission, prints the changed
   fields and number of new files, and performs no writes. Review the copy and media in
   the PR. An empty diff skips creating a submission in every listing-only mode.
3. Run **submit** on the same reviewed main revision when ready for certification.
   This clones the live submission, keeps its package set, applies the managed content,
   uploads any new assets, then checks the saved listing, package set and manual publishing
   mode before committing. No version bump, MSIX, tag or GitHub release is needed.
4. Check certification in Partner Center. Select **Publish now** when ready.

**draft** creates a real, uncommitted submission. Use it only for a supervised API rehearsal.
A pending submission blocks writes, including a second run with **submit**. Keep its ID.
Follow the [API recovery instructions](../docs/WINDOWS_RELEASE.md#microsoft-store) to finish
that exact draft. Never edit an API-created draft in the web UI. After a partial failure,
inspect the printed submission ID and status before retrying.

## Release with a build

The existing **Windows release** workflow uses this same listing when Store delivery is
requested. The verified package and new media go in one ZIP. Package-only releases with no
listing changes still deliver the new build. `store_submission=none` skips Store delivery.
The authentication check stays read-only. No workflow changes the automatic delivery setting.

## Content format

Each key under `locales` must already exist in Partner Center. Locale matching ignores case.
Add a locale in Partner Center before managing it here. Unspecified fields, other locales,
platform overrides, pricing and policy URLs are preserved. Managed fields replace their
current values on each update. Keep edits in Git to avoid overwriting manual changes.

- `description` is a UTF-8 .txt path (10,000 characters). `shortDescription` is inline text
  (1,000). `features` is a list of up to 20 items (200 each). `keywords` holds up to seven
  terms (30 each). Use nonempty lists.
- `useReleaseNotes: true` imports docs/release-notes/VERSION.md for a build, removing the
  opening heading, bold markers, backticks and link destinations. Listing-only runs keep
  the published notes. Alternatively set `releaseNotes` to a locale-specific .txt path
  for an explicit update in either workflow. Limit notes to 1,500 characters.
- All paths use forward slashes relative to this directory. No parent traversal or external
  file references. Validate locally with Python 3.11+ from the repository root.

```sh
python3 -I scripts/store_listing.py --release
python3 -I -m unittest discover -s scripts/tests -p 'test_store_*.py'
```

### Screenshots and artwork

Inside a locale, set `images` to an object keyed by the image types below. Example syntax
for a future gallery and icon, once those files are checked in:

```json
{
  "Screenshot": [
    {"file": "en-US/screenshots/dictation.png", "caption": "Dictate into a Windows app."},
    {"file": "en-US/screenshots/meeting.png", "caption": "Review a meeting transcript."}
  ],
  "Icon": [{"file": "branding/icon.png"}]
}
```

**Each configured group replaces the entire group for that locale.** Include every
screenshot to keep in display order. The first managed gallery replaces existing
Partner Center screenshots. Review the preview before submitting. Omit a group to
leave it alone. Empty groups are rejected. Uploaded filenames include a content hash.
Caption-only edits and reordering reuse matching uploaded images.

| Image type | Accepted PNG dimensions |
| --- | --- |
| Screenshot | 1–10 images, long side 1366–3840, short side 768–2160, caption up to 200 characters |
| Icon | 300 × 300 |
| StoreLogoSquare | 1080 × 1080 or 2160 × 2160 |
| StoreLogo9x16 | 720 × 1080 or 1440 × 2160 |
| PromotionalArt16x9 | 1920 × 1080 or 3840 × 2160 |
| PromotionalArtwork2400X1200 | 2400 × 1200 |

One image per artwork type, up to 50 MB per PNG. Validation covers PNG structure,
checksums and dimensions. Review visual quality and actual rendering separately.

### Optional trailers

For apps with advanced listing permission, add a top-level `trailers` array alongside
`locales`. Example entry:

```json
{
  "file": "branding/demo.mp4",
  "locales": {"en-US": {"title": "Muesli for Windows", "thumbnail": "en-US/demo.png"}}
}
```

Use a 1920 × 1080 MP4 or MOV and a 1920 × 1080 PNG thumbnail. Install ffprobe for local
video validation. Titles allow 255 characters. New videos append to existing trailers
(up to 15 total). This workflow does not delete trailers or modify existing trailer
metadata. Use files within GitHub's ordinary Git file-size limits. Do not use LFS pointers.
Review codecs, rights and any additional requirements against
[Microsoft’s media guide](https://learn.microsoft.com/windows/apps/publish/publish-your-app/msix/screenshots-and-images)
and [submission schema](https://learn.microsoft.com/windows/uwp/monetize/manage-app-submissions).
