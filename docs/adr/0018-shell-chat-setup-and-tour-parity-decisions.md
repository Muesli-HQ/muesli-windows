# 0018: Shell, Chat, setup and tour parity decisions

## Sidebar

The upper list scrolls and the lower group (Models, Shortcuts, Settings, About) stays fixed, as on
macOS. WinUI cuts a scrolling list at a hard edge, so the list fades at an edge only while there is
more to scroll to, and a hairline separates it from the fixed group. The selected row is brought into
view when the selection, the window height or the folder list changes.

"All Meetings" and folders are children of "Meetings". The open child uses a softer highlight than
its parent row, so one destination reads as selected.

## Focus when a page opens another page

WinUI moves focus to the next control when the focused one is removed, and after navigation that was
the docked chat box. `MainPage.Focus.cs` handles this once, in `ContentFrame.Navigating`:

- If focus was on the page, it moves to the frame before the old page goes away. After keyboard use
  it then moves to the first control of the new page, with a focus ring. After a mouse click it stays
  on the frame, with no ring.
- A page that sets its own focus wins, because the frame only gives focus away while it still has it.
- If focus was in the sidebar, the search box or the docked chat, nothing is moved.

The frame is a tab stop only while it holds focus, so it adds no stop to the keyboard order. At launch
the frame takes the first focus, so the sidebar button does not open with a ring.

## Feature tour

The tour is offered at most once for each tour release, and the offer is recorded before it is shown.
Skipping, finishing, closing the window or a crash all count as offered. A new install gets the
introduction at the first launch after setup. An update gets "what's new". A build older than
`FeatureTourCatalog.ReleaseVersion` records no offer, so the later update can still make the offer.
Replay from About always starts the tour.

AutoType is in the tour only when the build includes it, because its settings are hidden otherwise.

The callout and the spotlight are moved with render transforms, not margins. The tour is redrawn from
`LayoutUpdated`. A margin changes the measured size of the card, which started another layout pass and
could end in a `LayoutCycleException` that closed the app.

## Setup

- Continue is disabled until the step is complete. The microphone step is the exception: it can be
  passed, and the last step then names what is missing and keeps Finish disabled.
- "Skip" passes the optional steps. "Set up later" closes setup on the required steps, and About
  offers "Resume setup".
- The summary step has one tab for each provider. The open tab is saved on Continue, not when it is
  opened. Skip puts a saved provider without a key or sign-in back to "Local", so summaries never
  point at a provider that cannot work.
- "Voice notes" alone makes the shortcut save a note instead of pasting. An answer with Dictation in
  it makes the shortcut paste. Meetings alone changes nothing.
- The test step shows the microphone level only while the shortcut is held, because arriving on a
  step must not open the microphone.
- The chosen shortcut is checked on Continue. A shortcut that Windows refuses is reported on the
  step where it can be changed.
- Setup offers hold-to-talk only, because the setup test can record only while the key is held.
  "Press to toggle" is on the Shortcuts page.
- The setup window is always dark, as on macOS.

## Chat

The Chat title sits on the same gutter and line as every other page title, while the conversation
keeps its narrower centred column. The composer spans the page (0024).
