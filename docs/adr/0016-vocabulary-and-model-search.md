# 0016 — Vocabulary page and model search

Status: accepted, 2026-12-24

## Context

The Dictionary page edited every row in place. Its editor did not know about shortcuts, common
mishearings, import sources or words that are off, so saving a row could drop them. The Models page
had no search, although Core could already match a model to a spoken language. A cleanup download
belonged to the page that started it: its card stayed busy after the download ended, and leaving the
page lost sight of it.

## Decision

- Vocabulary has two sections, Words and Shortcuts, in one `ListView`, as in 0006. Rows are read
  only. One dialog adds and edits both kinds.
- The dialog edits a draft of the stored entry (`DictionaryBook.Draft`). What it does not show, such
  as the import source or whether the word is on, is copied from the entry. A replacement whose only
  difference is the form of its line breaks is left as it was.
- Model search matches the languages a model can hear, not its language setting. A model can hear a
  language that it cannot be asked for, as Parakeet v3 does. Only the language picker sets a
  language.
- Typing filters the model states the page already has. It reads no disk, loads no model and writes
  no setting. Family cards and result cards share the same model items, so a download that is running
  shows the same progress on both.
- A search shows one card per model, not per family, because the match belongs to one model.
- Cleanup downloads belong to the app (`CleanupModelOperations`), like dictation model downloads.
  Pausing keeps the bytes, and several can run at once.
- "Use for Cleanup" also sets cleanup to run on this PC. Without that, a user with hosted cleanup
  would choose a model that is never used.

## Differences from macOS

- Search is on Live Meetings as well as Dictation. On Windows both tabs list the same models.
- The live preview model is chosen in Settings, so Live Meetings has no live caption cards.
- A model that is in use cannot be deleted. macOS deletes it and picks another; here a missing model
  must stop transcription instead of changing it silently.
- The variant picker stays enabled for a variant this PC cannot run, so the user can leave it.
- Cleanup files that were never checked offer Repair.
- Legacy and other models opens by itself when the cleanup model in use is in it.
- Legacy cleanup cards show their language support and license.
