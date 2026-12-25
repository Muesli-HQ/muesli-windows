# 0014: One dictation row for both pages, and what deleting a dictation removes

Timeline and Dictations show the same dictation with the same `DictationRow` control, as macOS does
with `DictationRowView`. A long dictation shows two trimmed lines until "Show more". Text can be
selected for a correction only in the full text, because the trimmed text ends in an ellipsis that is
not part of the dictation. Clicking a row copies its text after 300 ms, so that a double click that
selects a word does not also copy.

`DictationRecordings` is the only code that deletes dictation audio for the user. One dictation can
leave audio in three places: its kept recording, the failed recording it was recovered from, and
`last-dictation.wav`. Deleting a dictation removes all three. The latest copy is removed even when it
belongs to a different dictation: it is only a convenience copy, and it does not say whose it is.

Clearing the dictation history removes the audio before the rows. If the app stops halfway, the user
sees rows without recordings, never recordings that no row mentions. Every file is tried, also when
one fails, and the caller is told that something remains. The history is still cleared then, because a
locked file must not keep the text.

Work on a saved recording gives way. Starting a dictation, clearing the history or closing the app
cancels a running retry or retranscription. The recording stays, so the user can start it again. The
alternative is a microphone that waits for the model.

Replacing the rows of a `ListView` moves keyboard focus from its header to the first button on the
page, so typing in the Timeline search box would stop after the first result. The pages refuse that
focus change while their view model reports `IsReplacingRows`.

The empty message is the last part of the list header, not the footer that 0006 describes. A `ListView`
without rows pushes its footer to the bottom of the window, far from the filters that explain it.

A `TextBox` keeps its taller height when it becomes wider, which left a gap under a row after the
sidebar collapsed. `FitFullText` sets the same text again once the width has settled, unless the text
box has focus, because that would drop the user's selection.

Deleting a row moves focus to the row after it first. Otherwise Windows gives the focus to the next
control in the window, which is the chat box, and the chat box opens.

When an app's icon cannot be found, the row shows a placeholder symbol and the tooltip
"Dictated into" with the app's name. macOS does the same and never writes the name in the row.

## Rows that move within the page (2026-12-25)

When a list replaces a row, WinUI can raise `Unloaded` for the old position after `Loaded` for the new
one. The recording player then cancelled its own loading and stayed on "Loading recording", and a row
could lose its hover buttons and its progress. A control inside a list row therefore ignores
`Unloaded` while `IsLoaded` is true, and subscribes in `Loaded` in a way that is safe to repeat.
