# 0006 — History lists own the page scrolling

Status: accepted, 2026-12-20

## Context

Timeline and Dictations put one `ListView` per day inside another `ListView`, inside a `ScrollViewer`.
A list measured with unlimited height builds every row. With 1,011 dictations, opening Timeline
blocked the window for 3.1 s, opening Dictations used 11.4 s of processor time, and the second visit
to Dictations could end the app with a `LayoutCycleException`. Every finished dictation also reread
the library and rebuilt all the rows.

## Decision

- Each page has one `ListView` that fills the page. The title, statistics and toolbar are its
  `Header`, the empty message is its `Footer`, and days are groups. Nothing around the list may give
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

## Not done

Meetings still builds every row. It is fast with a few meetings and would need the same change for
hundreds.
