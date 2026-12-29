# Muesli Windows Native

This is the active Windows-native app path. It has no Python worker, virtual
environment, or embedded Python runtime.

## Transcription

Muesli exposes pinned offline choices: Parakeet v3, Whisper Tiny/Small/Medium
English, SenseVoice Small INT8, Qwen3-ASR 0.6B INT8, Cohere Transcribe INT8, and
Cohere Transcribe 2 Nano. The last runs on CPU only, directly on the ONNX Runtime
library sherpa-onnx ships, because no released sherpa-onnx build can load it.
Dictation and final meeting/import transcription have separate persisted roles.
Live meeting transcription is Off by default and can explicitly use the
packaged-runtime-qualified multilingual Nemotron 3.5 560 ms INT8 model with
native Silero VAD.

Selecting a role never downloads or activates a model. Models are prepared
explicitly, and both the archive and every runtime-required file are checked
against pinned SHA-256 hashes before recognition. Downloads, extraction, and
verification run away from the WinUI dispatcher. Dictation owns one warm
recognizer; recorded meetings and imports share another. Switching a role waits
for active inference and disposes the previous recognizer deterministically.

## Stack

- Packaged WinUI 3 / .NET 10 x64 desktop app
- Native `RegisterHotKey` global shortcut handling
- NAudio WASAPI microphone capture plus process-tree meeting loopback where Windows supports it, with an explicit render-endpoint fallback
- Durable meeting-session state/journal recovery and in-app retained-track playback
- sherpa-onnx offline ASR for five model families and seven catalog choices
- sherpa-onnx online Nemotron 3.5 plus native Silero VAD for opt-in live meetings
- sherpa-onnx native speaker diarization for recorded meetings
- LLamaSharp / llama.cpp optional GGUF transcript cleanup
- Persistent library under `%USERPROFILE%\Muesli`, outside AppData; settings and logs under `%APPDATA%\muesli`

## Build

```powershell
dotnet build .\windows-native\Muesli.Windows.WinUI\Muesli.Windows.WinUI.csproj --no-restore -p:Platform=x64
```

## Run

```powershell
.\scripts\run-windows.ps1
```

This uses the supported packaged launch path and opens the production `%USERPROFILE%\Muesli` library.
The retired WPF product shell and WPF indicator companion were removed. The floating indicator and meeting prompts are WinUI windows in the app process.

## Command line (`muesli-cli`)

`Muesli.Windows.Cli` builds `muesli-cli.exe`, which lets coding agents and scripts read the
library as JSON. It matches the macOS `muesli-cli` in command names, output envelope and exit
codes. It ships inside the app package and is on PATH after install, with no setup:

```powershell
muesli-cli spec
```

A development slot's copy is `muesli-cli-dev<slot>` (for example `muesli-cli-deva`) and reads that
slot's profile. To run it straight from a build instead:

```powershell
dotnet build .\windows-native\Muesli.Windows.Cli\Muesli.Windows.Cli.csproj -p:Platform=x64
.\windows-native\Muesli.Windows.Cli\bin\x64\Debug\net10.0-windows\win-x64\muesli-cli.exe spec
```

Commands so far: `spec`, `info`, `meetings list`, `meetings get <id>`, `dictations list`,
`dictations get <id>`, `history sample` and `history read dictations <id>`.

`history sample --from <time> --until <time> --sources meetings,dictations [--query <text>]` returns
a bounded sample of an interval of at most 31 days: the interval is cut into six equal portions and
at most two records per source are taken from each, so it is never the whole history. Both times
must carry a timezone. Records with no text are passed over before the two are counted. `--query`
narrows dictations as macOS does: the whole query must appear in the dictation's text or title,
ignoring case. macOS finds meetings through a retrieval index Windows does not have, so here a
meeting is kept when its notes and displayed transcript together contain every word of the query as
a whole word, ignoring case and accents, and its excerpt starts just before the first of them.
Each meeting contributes one excerpt of at most 800 bytes; `history read`
returns at most 16,000 bytes of a dictation and a `revision` that changes when the record does.
The sources macOS has and Windows does not (`commands`, `quill`, `cotypist`, `chat`, `vidshots`)
are accepted and come back empty with a warning.

The library is chosen by `--db-path`, `--support-dir` (the profile root),
`MUESLI_DB_PATH`, `MUESLI_SUPPORT_DIR`, then the default profile. It only reads: it never
migrates, writes or creates a library, and it uses neither the credential store nor the network.

## Deterministic benchmark

```powershell
.\scripts\benchmark-native-transcription.ps1 `
  -AudioPath .\testdata\dictation.wav `
  -ReferencePath .\testdata\dictation.txt `
  -Runs 5
```

The JSON report records audio and transcript hashes, repeated-output
determinism, model load and transcription wall time, real-time factor, provider,
device, compute type, model reuse, timestamps, and optional WER/CER.
