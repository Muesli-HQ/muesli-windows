# 0022: App shell, shortcut and dialog decisions

## Which keys can be a global shortcut

- `GlobalShortcutPolicy` decides, and it is asked only when a new shortcut is recorded or set by voice. It follows
  the Mac's `isValidVoiceShortcut`: a key people type with is refused on its own and with Shift alone, a letter
  needs more than Ctrl (Ctrl+C would stop working in every app), and Enter, Tab, Backspace, Delete and Escape are
  never accepted.
- Windows differs in one place: F1 to F24 are accepted on their own, because F8 and F9 are the defaults here.
- Registration, loading and switching a shortcut on do not ask the policy. A shortcut saved under the older rules
  keeps working until the person changes it, so `MeetingRecordingShortcut.Problem` stays as it was.
- Recording a shortcut ends when Muesli's window loses focus or is minimised, because every Muesli shortcut is paused
  meanwhile. A minimised window can still be the active one, so losing focus alone is not enough.

## Opening Muesli keeps the page

A second start, the Start menu and "Open Muesli" in the tray only bring the window forward, as on the Mac. The page
changes only while a meeting is recording, to that meeting. Entries that name a page still go to it.

## Leaving an unsaved cleanup preset

The draft is kept in memory for as long as Muesli runs and is opened again with the page. Muesli does not ask before
leaving: the sidebar, search, the tray and notifications all leave the page, and each would need the question.

## Commands that open a dialog

They allow concurrent executions and take no cancellation token. A command that does not allow them disables its
button while the dialog is open, and keyboard focus then lands on the first button in the window. A command that has
both a token and concurrent executions cancels its first run when it is started again; that also stopped a model
download when a second one was started.

## Timers in rows

Controls that are made again on each page visit use `DispatcherTimer`. The handler of a `DispatcherQueueTimer` keeps
its control alive for good, because XAML does not track that reference; with 24 dictations each visit to Timeline
left about 100 timers and 12 MB behind.

## Transparent windows and the theme

`TransparentBackdrop` answers a theme change by doing nothing. The base method throws for a transparent window that was
made but never shown, and that closed Muesli on the first theme change.
