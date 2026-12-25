# 0024: Page width, icons and the differences from macOS we keep

## Pages fill the window

Every page has the same padding (`MuesliPageContentPadding`) at every window width and no maximum
width, as on macOS. Two pages keep a centred column because macOS has one: Insights (1240) and the
conversation and chat list in Chat (752). The chat composer spans the page.

## Icons

Segoe Fluent Icons has no sign for several macOS symbols, such as people talking, a tray or a word
meter. Those come from Microsoft's Fluent UI System Icons (MIT), as path data scaled to a 16 x 16 box
in `Themes/MuesliIcons.xaml`. An icon that Segoe Fluent Icons has is still used from there. Meetings
has the same icon in the open and the collapsed sidebar.

## Lists in a chat answer

The mark of a list item is a small element inside the paragraph, with a negative first-line indent.
That puts the second line under the text, and an answer stays one block of text, so it can be
selected across list items. A blank line has its own small height, as on macOS.

## Kept differences

- Timeline and Dictations keep the Sort button. macOS has none.
- The collapsed sidebar keeps a button for the folders. macOS hides them.
- An empty Timeline says what will appear there. macOS says to try another search, which does not help
  a new user. An empty Insights page has a message; macOS shows its cards with zeros.
- About keeps Logs, Downloaded Models, Diagnostics and Setup. Windows has no menu bar for them.
- Menus mark the current choice with a dot. That is the Windows sign for one choice out of several.
- The app filter in Search is a menu of the apps in the library, the same control as on Timeline and
  Dictations. macOS has a text field.
- Insights names the speech engine of a local model ("On-device · Parakeet"). macOS names its own
  engines there.
- The Chat title is on the same line as every other page title. macOS puts it lower.
