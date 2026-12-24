# 0007: Recover from a lost graphics device, and keep every failed dictation

Date: 2026-12-24
Status: accepted

## Context

On 23 December 2026 the NVIDIA driver on the development PC reset twice (nvlddmkm events at 13:39
and 22:37). After each reset every dictation with Cohere Nano FP16 failed with
`CUDA failure 999: unknown error` until Muesli was restarted, because the ONNX Runtime session kept
handles to a device that no longer existed. The person saw the raw CUDA text. A 20.9 second
dictation was lost, because its only copy was `last-dictation.wav`, which the next dictation
replaces.

## Decision

**A lost device is retried once, with the same model.** `GpuDeviceLoss` recognises the CUDA codes
that mean the device or its context is gone, plus a native fault while the session ran on the
graphics card. `NativeTranscriptionClient` then unloads the session, loads a new one and repeats the
call once. Out-of-memory and invalid-input errors are not on the list. The check sits at the shared
session, so dictation, imports and meetings all use it.

**If the retry also fails, Muesli says so and does not change model.** The message names the driver
reset and asks for a restart. Later calls make one attempt each instead of two, so a device that comes
back is used again and one that stays lost does not double every wait.

**Muesli does not call `cudaDeviceReset`.** It destroys every CUDA context in the process, including
those of sessions still in use, and there is no evidence that it repairs this state.

**Every failed dictation is kept.** The recording is added to `Dictation Recovery` in the profile
before the capture file is deleted. It is a hard link where the file system allows it, so it needs no
extra space for audio, which matters when the failure is a full disk. A recording leaves that folder
only after its text is in history, or when the person discards it. Retry never opens the microphone
and never pastes.

## Consequences

- Retry after a real driver reset is unproven. It is tested only with injected failures. The CUDA
  context belongs to the process, so a new session may fail the same way. In that case the restart
  message and the kept recording are the outcome.
- Recordings of failed dictations stay on disk until the person acts on them.
- Recordings saved by earlier versions, which have no `failure.json`, are listed as well.
