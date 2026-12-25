# 0004 — Cohere Transcribe 2.0 Nano runs on ONNX Runtime directly, not through sherpa

Status: accepted, 2026-12-20

## Context

`CohereLabs/cohere-transcribe-2.0-nano` (Apache 2.0, 14 languages) needs sherpa-onnx's v2 Cohere
support, which was merged after the latest sherpa release. Muesli ships sherpa 1.13.4. The shipping
runtime has no Python, so running the PyTorch model itself is not an option.

Measured on the development laptop (RTX 4070 Laptop, 8 CPU threads), 27 chunks of English, German,
Spanish and French:

| Runtime | RTF | Difference from the PyTorch transcript |
|---|---|---|
| PyTorch transformers, GPU | 0.044 | reference |
| ONNX FP16, CUDA | 0.018 to 0.022 warm, 0.035 with first-use cost | 0 of 5,393 characters |
| ONNX INT8, CPU | 0.043 to 0.080 | 0 of 5,393 characters |

## Decision

- Nano follows Bodhan: two exported graphs run by `CohereNanoRecognizer` through the managed ONNX
  Runtime API, FP16 on CUDA only and INT8 on the CPU only. The one exception is a lost graphics card
  (ADR 0012): the loaded model then continues with its FP16 files on the processor. `NativeAsrModelKind.CohereNano` is
  separate from `CohereTranscribe`, which carries sherpa's configuration, a CPU preference and the
  low-memory Parakeet fallback.
- On CUDA the encoder's cross-attention tensors stay in GPU memory between the two graphs. Copying
  them through the CPU was measurably slower (RTF 0.030 against 0.022).
- Transcripts use the model's `clean` mode, which leaves out fillers. It also returned nothing for
  30 s of silence, where `verbatim` ran to the token limit.
- Audio under one second is centred in one second of silence. Unpadded half-second silence was
  transcribed as "Okay."
- Audio up to 30 s is one pass. Longer audio is cut at the quietest 100 ms in the last 5 s before
  35 s, as the reference processor does. Chunks do not overlap, so Bodhan's overlap merger is not
  used, and Chinese and Japanese chunks join without a space.
- The token limit is 12 per second of audio with a minimum of 32, as in sherpa's v2 support. The
  fastest reference speech used 5.5 per second. Reaching the limit keeps the text so far and writes a
  log line, because failing would lose the whole dictation.
- Automatic language uses the model's own `<|unklang|>` prompt. It differed from the named-language
  transcripts by 2 of 5,393 characters.
- Nano uses all of ONNX Runtime's graph optimizations on CUDA. Bodhan's limit to basic ones works
  around a fault in Bodhan's encoder that Nano does not have: 54 of 54 reference transcripts are
  identical either way, at RTF 0.027 instead of 0.042.
- The first run after loading takes 1.3 to 1.8 s, and a GPU idle for a few seconds adds about 0.1 s.
  `InitializeAsync`, called at launch and at every key press, therefore transcribes one second of
  silence when the model has not run in the last second (five minutes on the CPU).

## Recommended model

- Nano is the recommended model in first-run setup and on the Models page: Pro where the PC has a
  supported NVIDIA GPU and the CUDA pack, Cohere Transcribe 2 Nano (below) everywhere else.
- When the Windows display language is not one of Nano's 14, Parakeet v3 stays recommended.
- First-run setup selects the recommended model only for someone who has not chosen one yet. It never
  changes the model of a finished setup.
- A profile that never had a settings file starts with Cohere Transcribe 2 Nano, as in 0.2.1.
- `DefaultModelId` stays `parakeet-v3`. It is the fallback for settings files that name no model or
  an unknown one, so changing it would silently switch people who already have Parakeet.
- Setup uses one model for dictation and meetings, so there is one download. Nano Pro and Lite give no word
  times, so in a meeting where speakers alternate quickly a sentence can land under the wrong
  speaker. Parakeet v3 and
  Cohere Transcribe 2 Nano have word times and are selectable for meetings.

## Two processor versions since 0.2.1

0.2.1 shipped its own version of the same model, `cohere-transcribe-2-nano-q4`: 4-bit ONNX files from
`onnx-community`, run by `CohereTranscribe2Recognizer`. It keeps every word (`verbatim`) and aligns
word times. Lite and Pro leave out fillers and have no word times. All three stay, because saved
settings name each of them, and they share one card on the Models page.

Measured on Cohere's 28 published clips, two for each of the 14 languages, on 8 CPU threads:

| Version | Errors against the reference | Same words as Cohere's own output | Speed | Peak memory |
|---|---|---|---|---|
| Cohere Transcribe 2 Nano (4-bit) | 11.7 % | 21 of 28 | 11 times real time | 1,135 MB |
| Cohere Nano Lite (INT8) | 11.6 % | 27 of 28 | 13 times real time | 1,255 MB |

The first word of a sentence starts within 0.24 s of Cohere's published time.

- A long recording is cut with `CohereNanoChunker` for both, at 25 s for the 4-bit version.
- The 4-bit version has no CUDA path, so a lost graphics card does not affect it.
- `SelectedModelPreparer` loads a model as soon as it is selected. Every engine's `InitializeAsync`
  keeps it warm afterwards, so there is one warm-up path. The preparer waits for a dictation, a retry
  and a re-transcription, because all of them share one client and a switch in between would load the
  wrong model.

## Tried and rejected

- Keeping the decoder's own cache on the GPU: about 5 % faster, and the process crashed on exit.
- Other convolution search settings. A recording whose length differs from the previous one costs
  about 110 ms more to encode. `HEURISTIC` made no difference and `DEFAULT` was ten times slower.
- Waking the model every two seconds while recording. The gain, up to 0.1 s, was within the noise of
  nine runs, and it was never exercised in a real dictation.

## Not done

- The Pro and Lite export leaves out the word timestamp heads, so meeting segments have proportional times, as
  with Bodhan, and live dictation is not offered for Nano. It is not offered for Cohere Transcribe
  either, although macOS does, because sherpa gives no word times for it.
- Pro has been checked in English, German, Spanish and French only.
