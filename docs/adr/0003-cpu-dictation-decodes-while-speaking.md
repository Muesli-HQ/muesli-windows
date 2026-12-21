# 0003 — Push-to-talk stays one pass, also on CPU

Status: accepted, 2026-11-23

## Context

On CPU, the whole decode happens after the key is released. Parakeet v3 runs at RTF
~0.12–0.14 on a laptop CPU, so a 30 s dictation waits ~4 s. Turning on
`DictationRollingTranscriber` for CPU push-to-talk would hide most of that wait.

## Decision

Rejected. The rolling transcriber cuts audio at pauses into 5–30 s chunks, decodes each chunk
independently and joins the texts. Each chunk loses the context of the others, and each seam
can leave a stray full stop and capital letter. Muesli prefers one whole-recording pass for
accuracy, as macOS does (commit `4e7d9ac`). CPU wait is reduced by model choice and inference
speed, never by splitting the audio.

Rolling decode stays limited to hands-free sessions, which have no length bound, and to
low-memory starts.

## Measured, not built

Handing the captured samples straight to the recognizer instead of re-reading the WAV: the
read plus 48 kHz→16 kHz resample of a 6.5 s dictation costs 12–21 ms. The CommandHost benchmark
on that recording gives a 382 ms warm wall, which is the inference time itself. Not worth an
interface change.
