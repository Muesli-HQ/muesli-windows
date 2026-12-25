# 0012: Recover from a lost graphics device, and keep every failed dictation

Date: 2026-12-24, recovery rewritten 2026-12-25
Status: accepted

## Context

On 23 December 2026 the NVIDIA driver on the development PC reset twice (nvlddmkm events at 13:39
and 22:37). After each reset every dictation with Cohere Nano FP16 failed with
`CUDA failure 999: unknown error` until Muesli was restarted, because the ONNX Runtime session kept
handles to a device that no longer existed. The person saw the raw CUDA text. A 20.9 second
dictation was lost, because its only copy was `last-dictation.wav`, which the next dictation
replaces.

## Decision

The first version unloaded the dead session, loaded a new one on the card and tried again. With a
broken CUDA context in a test program that closed the process (Cohere Nano, Parakeet) or was never
reached (Whisper), and a second session in the same process never worked.

**The card is asked, not the error text.** sherpa swallows ONNX Runtime errors for Whisper, SenseVoice
and Cohere Transcribe and returns empty text, and errors from CUBLAS or from loading carry no CUDA
code. `GpuDeviceHealth` therefore calls the CUDA runtime after every operation that ran on the card,
successful ones included, and once more when a session is released. Out of memory counts as healthy.

**A session on a lost card is never disposed.** ONNX Runtime throws inside a destructor when it frees
memory of a dead context, and that ends the process. `GpuDeviceHealth.Release` keeps such sessions in
a list until Muesli closes. Everything that lets go of a session uses it: retry, model switch,
language change, delete and quit.

**The same call is repeated at once on the processor, with the same model.** From then on every engine
uses the processor until Muesli restarts. The model never changes. Cohere Nano Pro and Bodhan FP16 are
offered only with a graphics card, but their files also run on the processor, so no other download is
needed. The first dictation delivered after the loss, usually the same one, says that the card was
reset and that a restart brings the speed back. The message appears once.

**A model does not start loading on the card while another one is using it.** It waits for the running
decode, gets its turn before the next one, and asks the card again before it loads. A decode never
waits for a load that has already started, and with one model loaded nothing waits at all.

**A result is checked for a lost card before anyone else may use the model.** Dictation, meetings and
Re-transcribe can share one loaded model. Without this, another user could move the model to the
processor first, and an empty result from the lost card would look like silence.

**A long recording lets others use the model after every piece.** Pieces are at most 30 seconds long
(28 for Bodhan). A dictation during Re-transcribe waits for one piece, not for the whole recording: a
3-second dictation went from 60.7 to 1.1 seconds. Whisper Large Turbo through whisper.cpp decodes a
recording in one run and still makes others wait, about 1.5 seconds for each minute of audio.

**If the model cannot run on the processor, Muesli says so.** The message names the driver reset and
asks for a restart, and the recording is kept.

**whisper.cpp is not used again after any error.** Its failed processor is kept, not disposed, and
Whisper Large Turbo continues with its sherpa files.

**Muesli does not call `cudaDeviceReset`.** It destroys every CUDA context in the process, including
those of sessions still in use, and there is no evidence that it repairs this state.

**Every failed dictation is kept.** The recording is added to `Dictation Recovery` in the profile
before the capture file is deleted. It is a hard link where the file system allows it, so it needs no
extra space for audio, which matters when the failure is a full disk. A recording leaves that folder
only after its text is in history, or when the person discards it. Retry never opens the microphone
and never pastes. The same folder receives a recording that could not be finished, and recordings found
at start that Muesli never transcribed because it closed. In privacy mode neither is kept.

## Consequences

- Tested with a CUDA context broken on purpose (status 719) and with Vulkan calls that report a lost
  device, not with a real driver reset (status 999).
- One case is not proven on a card. Parakeet v3 on CUDA closed the test program once, when the card was
  lost while one copy was decoding and a second copy was loading. The cause was not seen. The rule
  above was made after that and is covered by unit tests only. A loss in the middle of loading a sherpa
  model may still close Muesli. The recording is then offered for retry at the next start.
- A dead session keeps its memory until Muesli closes.
- FP16 Cohere Nano needs about 2 GB of memory and 15 seconds to load on the processor. One minute of
  speech then takes about 9 seconds.
- Recordings of failed dictations stay on disk until the person acts on them.
- Recordings saved by earlier versions, which have no `failure.json`, are listed as well.
