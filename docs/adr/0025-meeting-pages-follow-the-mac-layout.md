# 0025: The meeting pages follow the Mac's layout

Status: accepted, 2026-12-25

## Windows without a frame

`FramelessWindow` gives notifications, the dictionary suggestion and the floating transcript one kind of window. It
removes the caption and sizing styles that WinUI leaves behind, because Windows drew them as a light line. Its corners
are transparent pixels, because a window region has hard, jagged edges. The floating transcript may take the keyboard
focus, the two cards never do.

## Words on notification cards

They are the Mac's. Two sentences exist only on Windows, because only Windows knows the facts: "Your call has ended.
Recording continues." and "You're in a different meeting now."

## A saved meeting

This replaces the layout parts of 0011.

- The header is 980 wide, the text below it stays at 720. Folder, people and the three tabs share one card.
- Resume is a split button with "Start a follow-up" behind the arrow. Export and "…" stand beside it.
- Copy, the saved state and the formatting buttons are in a row above the text, because they act on the text. That row
  does not scroll away.
- Below a page height of 620 the player still moves into the text while reading. While somebody types it stays in the
  header, because an editor scrolls by itself and would hide it.
- The editor uses the reading view's indents and weights, so nothing jumps when Edit is chosen. Heading levels are read
  back from the text size, so levels 3 to 6 stay slightly larger than body text.

## The live page

- While a meeting is being prepared, Cancel ends the start. The token belongs to `WinUiMeetingContext`, so it works for
  each way to start a meeting. Resuming a paused meeting has no Cancel, because Stop and Resume are there.
- The chat box is shown, as on every other meeting page.

## Icons

A folder icon on a list row is filled and in the accent colour when the meeting is in a folder. Every built-in
template has its own icon in the menus.

## The Granola guide

The picture is the Mac's with the two Mac keys painted over, because those keys do not exist on a PC. There is no "I'll do
this later": Windows has no reminder that could bring the dialog back.
