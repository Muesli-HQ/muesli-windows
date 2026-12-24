# 0006 — History lists own the page scrolling

Status: accepted, 2026-12-20

## Context

Timeline and Dictations put one `ListView` per day inside another `ListView`, inside a `ScrollViewer`.
A list measured with unlimited height builds every row. With 1,011 dictations, opening Timeline
blocked the window for 3.1 s, opening Dictations used 11.4 s of processor time, and the second visit
to Dictations could end the app with a `LayoutCycleException`. Every finished dictation also reread
the library and rebuilt all the rows.

## Decision

- Each page has one `ListView` that fills the page. The title, statistics, toolbar and empty message
  are its `Header`, and days are groups. Nothing around the list may give
  it unlimited height; `DayGroupsTests` checks this.
- `DayGroups.Sync` changes only the rows that differ, so a new or deleted dictation keeps the
  reader's place. Changing the sort order rebuilds the list.
- A dictation opened from Timeline is scrolled to by its item. Its row does not exist until then.
- `TabNavigation` is `Local` on the list and `Once` on the rows panel, so Tab reaches the header
  buttons without stopping at every row.
- `WinUiLibraryContext.ReadSnapshot` returns the last snapshot while the library's revision and the
  date are unchanged. The app is the only writer, so the revision sees every change. The snapshot
  stays in memory, transcripts included.
- Dictation text is still saved before it is pasted. The save takes 0 to 2 ms after the first one,
  and a crash during the paste must not lose the words.

## Later

Meetings follows the same rule since 0009.

The empty message was first the list's `Footer`. A list with no rows draws its footer at the bottom
of the window, so the message moved to the `Header` (0014). Vocabulary and Meetings do the same.
