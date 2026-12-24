# 0010: Check for a text field before pasting, and keep long recordings as files

Date: 2026-12-24
Status: accepted

## Context

Muesli pasted into whatever window was in front. With the desktop or a taskbar focused, the text went
nowhere and the person was told it had been inserted. macOS probes the focused element through
accessibility first (#902, #822). macOS also offers to keep the audio of long dictations so they can
be transcribed again (0.8.7).

## Decision

**The paste probe uses window handles, not UI Automation.** `PasteTargetProbe` reads the focused
window and caret with `GetGUIThreadInfo` and looks at window classes. It makes no cross-process
accessibility call before the paste, and does not make Chromium and Electron apps build their
accessibility tree.

**Only a clear "nowhere to type" stops a paste.** In that case the text is copied and the pill says so.
Any doubt pastes as before, because browsers and Electron apps draw their own fields and look like a
plain window from outside.

**Kept recordings are files named after their dictation**, in `Dictation Recordings` in the profile.
The database does not change, so older builds still read it. The setting is off by default. A recording
is removed with its dictation. At start, recordings whose dictation is gone are removed, but only with
SQLite history: a damaged JSON history loads as an empty list, which would look like every dictation
had been deleted.

**A long recording that gives no text becomes a failed dictation** when keeping is on, so it can be
retried. Without it, a quiet "Didn't catch that" is enough.

**Media pause is unchanged.** macOS fixed a global play/pause key that could reach calls (#878).
Windows already pauses only the media sessions that report they are playing, and resumes only those.

## Consequences

- A page without a focused field in a browser still receives the paste and may ignore it.
- Players that do not register with the Windows media controls are not paused.
