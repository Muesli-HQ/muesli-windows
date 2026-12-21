# 7. Quitting is bounded twice

Date: 2026-12-21

## Status

Accepted

## Context

Quitting waits at most eight seconds for dictation to cancel and for the meeting to be checkpointed.
Closing the window then disposes the same services on the UI thread, and those disposals wait without
a limit on the lifecycle gate and on running transcriptions. The operation that used up the first
deadline could therefore block the exit again.

## Decision

A dedicated background thread ends the process if closing takes longer than eight seconds, or two
seconds when the first deadline was already missed. It does not use the UI thread or the thread pool,
because either may be blocked.

## Consequences

- A stalled operation is abandoned with the process. Meetings are checkpointed before this point when
  that step finished; otherwise the next launch recovers what is on disk.
- A normal quit is not delayed, because a background thread does not keep the process alive.
