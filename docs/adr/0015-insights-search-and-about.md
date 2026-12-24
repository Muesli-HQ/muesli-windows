# 0015: Insights, Search and About match macOS

## Status

Accepted

## Context

The Insights, Search and About pages were brought in line with the macOS views. Several choices are
not visible in the code.

## Decision

- **Meeting words on Insights count what was said.** The figure is taken from the transcript without
  timestamps and speaker labels. The stored `word_count` of a meeting includes both, so the meeting
  page can show a slightly higher number for the same meeting.
- **Only finished meetings count.** A recording, failed or cancelled session is left out of the
  totals, the streaks and the activity grid. Computer Use commands are left out of dictation habits.
- **Search is the macOS global search, on a page.** macOS opens a panel. Windows keeps the search box
  in the sidebar and shows the same results, filters and people list on the Search page. The results
  are one list in order of relevance, not one section per kind.
- **The arrow keys, Enter and Esc work from the sidebar box.** The Search page listens on the window
  while it is open and only reacts when that box has the focus, because the box belongs to the shell.
- **A dictation opens as a preview.** Meetings and chats open in their own page. A dictation, a command
  or AutoType text is shown in full on the Search page, as on macOS, with a link to Dictations.
- **Back from a meeting opened by a search goes to Meetings.** The page's button says "Back to
  Meetings", so the Search page is replaced in the back stack.
- **The Updates row says who updates the app.** A Store install points to the Microsoft Store and a
  developer build to its GitHub releases. "Check Now" appears only when a signed update channel is
  configured, because no other check exists in the app.
- **About shows "Share usage analytics", not "Disable anonymous analytics".** It is the same setting
  as in Settings and must read the same way in both places.

## Consequences

The Search page depends on the automation id of the sidebar search box. A change to that id also
needs a change in `SearchPage.xaml.cs`.
