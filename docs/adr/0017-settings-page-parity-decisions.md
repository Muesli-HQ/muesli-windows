# 0017: Settings decisions behind the macOS parity work

## One key and one model per provider

Dictation cleanup and meeting summaries show the same provider rows
(`Pages/SummaryProviderRows`) and share one API key and one model per provider.
Windows stores a single model field for each provider, so showing separate
pickers would let one page silently change the other. Because the rows are
shared, signing in to ChatGPT there does not switch the meeting summary
provider. macOS stores a separate cleanup model; adding that needs new saved
fields first.

## A dropped key is a lost key

`WinUiSettingsContext.Save` writes every resolved provider key to the secret
store and clears it from the settings it writes to disk. A provider missing
from that list loses its key the next time any other setting is saved.
`SettingsParityTests` finds the keys by reflection, so a new provider fails the
test until it is added.

## Opening Settings does not open the microphone

The Permissions card reads the state from Windows (`AppCapability`), which opens
no device. Only "Test microphone" records a moment of sound to prove that the
microphone works. Windows shows its microphone sign then, and only then.

## Ultra Dark loads as itself

`ultra_dark` is a saved macOS theme. Windows keeps the value and uses the dark
element theme with the Ultra Dark palette. An unknown theme follows Windows.
Blank means dark, as before.

## Computer Use stays in the markup but collapsed

Version 1 does not offer Computer Use. Its Shortcuts card is collapsed, like its
Settings section, so the bindings and saved fields keep working when it returns.
While Computer Use is off its shortcut is not reserved: another feature may take
those keys, as ADR 0005 says.

## Press to toggle records its own shortcut

Press to toggle needs a modifier and a key. When the saved shortcut is a single
key, choosing the mode starts recording a new shortcut, and the mode is saved
only with a valid one. Cancelling leaves Hold to talk.
