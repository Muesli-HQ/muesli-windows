# 0009 — Meetings browser

Status: accepted, 2026-12-24

## Context

The Meetings page had grown its own folder editor, a second search box and three loud import buttons,
and its list began almost halfway down the window. It also built a row for every meeting. The macOS
app shows a title, a Meetings/People switch, one folder heading with Import and Templates, and the
list.

## Decision

- The page is one `ListView`, as in 0006. Everything above the rows is its header and the empty
  message is its footer, for meetings, people and one person's meetings alike.
- Folders are managed only from the sidebar. A row can still be filed, or filed in a new folder.
- Imports belong to the app, not to the page (`MeetingMediaImports`). Leaving Meetings does not stop
  a batch, and a failure nobody has read is shown when the page is opened again.
- A batch keeps going when one file fails. Files run one at a time because they share one local
  model.
- A person is the name and email stored with a meeting. There is no contacts link. People are read
  from `meeting-participants.json`, so nothing is stored twice and older libraries work unchanged.
- Merging never rewrites those names. `meeting-people-merges.json` records which identity stands for
  which, so a merge can be undone. Only people who share an email can be merged. A merges file that
  cannot be read is left alone and the change is refused.
- The default notes template is stored by name on Windows, so renaming a template moves the default
  with it and deleting one returns to the built-in default.

## Differences from macOS

- Row times leave out seconds, and previews leave out section headings such as "Summary".
- Folder icons in rows are outlined and grey. Accent colour is kept for the folder a meeting is in.
- The number of meetings shares a line with the sort and date filters.
- "Recovered" is an extra badge, for meetings rebuilt after an interruption.
- Import accepts video files, because Windows already took the sound track from them.
- "Coming Up" is absent. Windows has no calendar source to fill it.
