# 0021: Saving settings, clearing history and what scripts may touch

## Saving settings

A virus scanner or a sync program can hold the settings file open for a moment. `AtomicJsonFile`
therefore tries the replace five times over half a second before it fails.

Everything that saves a setting from a click goes through `WinUiSettingsContext.TrySave`. It returns
false, writes the log and shows a message instead of letting the error close Muesli. When the settings
file comes from a newer Muesli, nothing can be saved, so setup is not opened: it could never finish.

Settings recovered from a damaged file are written to disk at once. Usage sharing is off in them, and
without that write the next start read the older file again and switched sharing back on.

## Setup

Setup keeps a draft and writes only the fields it owns (`OnboardingSettings.Apply`) onto the current
settings. The rest of the app stays usable while setup is open, so a setting changed there must
survive, including the choice about sharing usage. When meetings use the same microphone as dictation,
the meeting microphone follows the one chosen in setup.

## Clearing and finding history

"Clear meeting history" follows macOS: the same words, refused while a meeting is recorded, processed
or imported, and it deletes Muesli's own meeting audio. The audio goes first. If a file cannot be
deleted, every meeting stays, so no recording is left without a meeting to delete it from. Imported
originals are never deleted.

The search index holds the recognizer's transcript and the edited one. `LibrarySearch` drops a meeting
that matches only words the edited transcript no longer has. This needs no migration.

At start Muesli removes kept dictation recordings whose dictation is gone, but only those made after
the oldest dictation in the library. Older ones belong to a library that was moved away and may come
back. This narrows ADR 0010.

## Scripts and UI tests

`package-winui-msix.ps1` never stops a running Muesli. If one runs from the folder the script is about
to rebuild, the script says so and ends.

The UI tests start a development slot by its app ID and look only at that slot, so the normal Muesli
can stay open. The tests that press F8 and Escape for the whole PC need `MUESLI_UI_REAL_KEYS=1`.
