# 0013: Match rolling dictation to the selected decoder's window

The generic offline client splits every input after at most 25 seconds, at the quietest
100 ms of the last five. Waiting for 30
seconds before submitting audio therefore runs two decodes (25 + 5) and can
require a third decode immediately after release. Submit the first 25 seconds
as soon as they are available instead. Parakeet v3 uses its own long-audio
chunker and keeps the 30-second rolling limit, and so does Cohere Nano, which takes up
to 35 seconds in one decode. Bodhan is cut at its own 28-second window. Pause cuts still take priority
when available. This does not enable rolling capture for any new session.

To reproduce the boundary case, concatenate the Whisper Turbo test WAVs
`1.wav` and `0.wav`, pad to 25 seconds with zeroes, then append `0.wav`.
Use a warmed CPU Whisper Turbo client with no pause detector. Feed the first
25 seconds, then five more after five seconds, then the final 1.625 seconds
after 1.625 seconds. Measure `FinishAsync` on the complete WAV. Compare the
queue wait, number of decoder windows, transcription and total sample count.
The recombined final sentence may differ from two independent fragments.
Do not use this test as a microphone, typical latency or language-quality gate.
