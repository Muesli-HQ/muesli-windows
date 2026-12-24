# 0008: The live meeting views share one surface, and each audio warning has one plain message

Date: 2026-12-24
Status: accepted

## Context

The recording page and the live transcript panel both read the running meeting.
Checking their look needed a real recording, which captures the room. Capture warnings are written for
the saved meeting and name internal causes, and a warning on screen could not be closed.

## Decision

- The live views read `IMeetingLiveSurface`. `MeetingRuntimeSurface` forwards to the real meeting.
  `MeetingLivePreviewSurface` returns synthetic states, is compiled only in Debug, opens no audio
  device and writes nothing.
- `MeetingRecordingPhases` alone decides which phase is shown. Every phase except idle has a
  disclosure line, so the page always says what is happening to the audio. A failed save is
  "Needs attention", not "Paused", because the recording exists only as recoverable audio.
- `MeetingAudioWarningTracker` matches the start of each capture warning to one message a person can
  act on. A test reads the capture source and fails if the wording there changes. Losing saved audio
  outranks the rest.
- Dismissing a warning lasts for that warning in that meeting. A silent-side warning also closes when
  the live transcript shows that side was heard. Dismissing never changes what is recorded or the
  warnings kept with the saved meeting.
- **Reconnect audio is Pause followed by Resume.** That path already checkpoints both tracks and
  reopens both devices. Stop is unavailable for that moment. If reopening fails, the meeting stays
  paused, nothing is lost, and the page says so.
- Escape closes the live transcript panel and never stops a meeting.
- The completion notice does not read the surface. `MeetingCompleted` raises it once per saved meeting.

## Consequences

- A reconnect leaves a short gap in the audio, as a pause does.
- The previews cover layout and text only. They do not show that capture or reconnecting works.
