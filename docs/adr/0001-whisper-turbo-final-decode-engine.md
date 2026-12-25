# 0001 — Whisper Large Turbo final decodes: whisper.cpp on a discrete GPU, sherpa otherwise

Status: accepted, 2026-11-23

## Context

Dictation latency logs showed `asrWallMs` at 85–97 % of total stop-to-paste time for
`whisper-large-turbo-multilingual`. The sherpa-onnx INT8 model on CUDA leaves 1,841 graph nodes on
the CPU (`provider-qualification.json`), so a GPU run is little faster than a CPU one.

Measured on an i7-13620H + RTX 4070 Laptop, warm runs:

| Engine | 7.8 s clip | 16.8 s clip |
|---|---|---|
| sherpa INT8, CUDA | 1,970 ms | — |
| sherpa INT8, CPU (8 threads; 4/6/10 no better) | — | 4,917 ms |
| whisper.cpp q5_0, Vulkan | 690 ms | — |
| whisper.cpp q5_0, Vulkan, DTW on | 780 ms | — |
| whisper.cpp q5_0, Vulkan, flash attention | 372 ms | 467–632 ms |
| whisper.cpp q5_0, CPU | — | ~54,000 ms |

Transcripts matched across engines.

## Decision

- `NativeOfflineAsrClient` routes Whisper Turbo final decodes (dictation, files, meetings) to
  `WhisperCppPreviewDecoder.TranscribeAsync` when the ggml model is present, the execution-provider
  preference is not CPU, and whisper.cpp lists a discrete Vulkan device (`uma: 0`).
- That device's own number is passed to both factories. On a laptop with two graphics chips the
  integrated one is often device 0, and whisper.cpp must never run there: it is slower than sherpa.
- The final-decode factory has flash attention on and DTW off; whisper.cpp cannot combine the two,
  so live previews keep their own DTW factory.
- `WithNoContext()` keeps each 30 s window independent, matching the old sherpa chunking and
  avoiding repetition loops on long audio.
- The device list comes from `WhisperFactory.GetRuntimeInfo()`, which prints it without loading a
  model. Without a discrete device the ggml model is not downloaded.
- Any whisper.cpp failure, including a missing `Whisper.net` assembly, falls back to sherpa until
  Muesli restarts, for final text and for live text. Fail-closed readiness still depends on the sherpa model files.
- CPU and integrated-GPU machines stay on sherpa, because whisper.cpp on CPU is about 10× slower.

## Not done

- Integrated-GPU (UMA) machines have not been measured; they stay on sherpa.
- Push-to-talk still decodes in one pass after release (macOS parity, commit `4e7d9ac`). Decoding
  during capture would hide most CPU latency but changes that parity decision.
