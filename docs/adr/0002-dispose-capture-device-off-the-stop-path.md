# 0002 — Dispose the WASAPI capture client off the dictation stop path

Status: accepted, 2026-11-23

## Context

Dictation latency logs showed `captureStopMs` at roughly 230–535 ms. That is time before
recognition can even start. Per-step timing on the Realtek microphone array:
`stopMs=27; disposeMs=195; drainMs=2`. Releasing the shared-mode `AudioClient` is slow on this
driver, just as initializing it is (~650 ms, which is why `PrepareAsync` exists).

## Decision

`CaptureSession.StopCoreAsync` stops the device, waits for the capture thread, unsubscribes,
drains the buffer pump and closes the WAV writer. It then disposes `WasapiCapture` on the thread
pool. Disposal cannot add audio: events are already unsubscribed and the capture thread has ended,
so the file is complete before recognition reads it. Disposal faults stay contained, as before.
