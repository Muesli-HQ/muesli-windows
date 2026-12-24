# 0011 — The saved meeting page: one column, no Save button, labels stay as transcribed

Status: accepted, 2026-12-24

## Context

The page for a saved meeting changed width between Notes and Transcript, put cards inside cards, and
had a permanent Save button. Typing in the notes box could also rewrite Markdown the user had not
touched, and renaming "Speaker 1" also changed "Speaker 10" and names inside sentences.

## Decision

- The header, the notices and the document share one centred column of 720. Other pages align their
  content to the left; this page is for reading, so it follows the macOS document instead.
- There are always three tabs: Summary, Your notes, Transcript. Summary and Transcript are read-only
  until Edit is chosen. Your notes is always an editor, because macOS keeps it apart from the summary.
- Nothing needs a Save button. An edit is written one second after typing stops, and at once when
  the tab changes, the window loses focus, editing ends or the page is left. A failed save keeps the
  text on the page, says so, retries every five seconds, and stops the first attempt to leave.
- Each save starts from the stored meeting and changes only the fields that were edited.
- The editor remembers which source line every shown line came from. Only lines that were edited are
  written again; the others keep their exact Markdown.
- Speaker labels are stored as transcribed. A rename is an entry in the meeting's speaker names and is
  applied when the text is shown, copied or exported, to the label at the start of a line only.
  Generated notes get the same change for numbered labels ("Speaker 2") only. Text edited while a
  rename is active is turned back to the stored label, so a rename can always be reverted.
- Notes that are written again keep the tick on every checklist item whose words did not change, and
  the previous version can be brought back from the notice.
- Choosing a template does not start anything. It shows a strip with Apply Template and Cancel.
- Below a page height of 620 the player moves into the scrolling document, so the text keeps room.

- The editor saves nothing before its first layout. Until then WinUI has not applied the text sizes the
  editor reads headings from, and a save would turn `# Title` into bold text.
- "Ask in Chat" is in the "…" menu. The header keeps the three macOS actions: Copy, Export, Resume.
- A passage that Chat cites is scrolled into view and outlined.
- While notes are written in the background the page waits for them. An export opens when it is ready.

## Not done

Pictures cannot be added to notes yet. macOS stores them beside the notes and needs the same in
export, search and the text sent to a summary provider.
