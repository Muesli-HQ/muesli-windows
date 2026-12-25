# L09 Windows UI Automation

This project starts the packaged WinUI app out of process and drives it through
Windows UI Automation. It is an explicit opt-in gate for an interactive desktop:
the tests bring windows to the front, so run them when nobody is using the PC.
Each run creates a deterministic seed profile under the OS temporary directory
and passes it to the app as `--profile-root`, so neither the '%APPDATA%\muesli'
history nor the slot's own profile is touched.

The app under test is a development slot, not the normal Muesli. Register it once
for the build you want to test, close it, then run the tests:

    .\scripts\run-windows-dev.ps1 -Slot A
    $env:MUESLI_UI_AUTOMATION = '1'
    dotnet test windows-native\Muesli.Windows.UITests\Muesli.Windows.UITests.csproj -c Debug --no-build

Set `MUESLI_UI_SLOT` to use another slot letter. `PackagedDictationShortcutTests`
presses F8 and Escape for the whole PC and records the microphone, so every
running Muesli reacts to it. It runs only with `MUESLI_UI_REAL_KEYS=1` as well.

The harness never terminates a running Muesli. It refuses to run while the same
slot is open and ignores every other Muesli; the three tests of the unpackaged
build refuse to run while any Muesli is open. It terminates only the primary
and secondary processes that it started. The app only opens a SQLite library, so
fixtures authored as JSON are imported into `data\muesli.db` by the harness
(`MuesliCleanProfile.ImportSeededHistory`, through the same adapter the app uses)
before the app is launched.

Shell navigation relies on the production controls' stable
'AutomationProperties.Name' values, and the meeting-detail controls now expose
stable accessible names (with explicit AutomationIds where practical) for edit,
save, cancel, retranscribe, accept, and reject. Live OS detection, paste,
microphone, accessibility, and physical qualification remain outside this harness.

The WinUI qualification flow uses `MuesliWinUiSession.LaunchPopulated()` for a
truthful local library fixture (six dictations, three meetings, three folders,
four dictionary entries, three suggestions, and three meeting templates). It
captures the eleven reference states plus meeting templates, search, and
meeting-detail surfaces with stable `winui-populated-*`/`winui-secondary-*`
slugs. Requested viewport sizes are effective DIPs (1280×820, 1440×900, and
1600×900); the session converts them to physical pixels using
`GetDpiForWindow`. The capability manifest records the observed scale and
explicitly reports High Contrast as unexercised. Captures are written under
`artifacts/ui-automation/`.
