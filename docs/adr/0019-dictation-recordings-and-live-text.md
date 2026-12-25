# 0019: What a dictation keeps, and how live text ends

Date: 2026-12-25
Status: accepted

## Live text

**A live transcript that is not whole is replaced by one pass over the recording.** This happens when
the stream did not finish, or when the session lost its word times and went on in separate two-second
pieces, which cuts words. macOS stops with an error in the first case and keeps the pieces in the
second. Windows already repeats the whole recording when a rolling decode has a gap, so live text now
does the same. The person waits a little longer instead of losing words. Cancel still cancels.

**Word times ignore the durations from sherpa.** The .NET class of sherpa-onnx 1.13.4 reads a memory
address where it expects durations. A token without a duration is an emission point, as on macOS.

**Fields that cannot be read back get cleaned text piece by piece.** `BufferedAppendOnlyText` is a port
of the macOS `BufferedAppendOnlyTextPipeline`: fillers and dictionary rules are applied to each new
piece before it is typed. The end comes from the raw final transcript. If its last typed words cannot be
found there, nothing is added and the dictation counts as not inserted: it is in History, or on the
clipboard in private mode. AI cleanup cannot be applied there, because
typed text is never changed. History has the fully cleaned text.

**A text field found later than three seconds is not used.** The dictation pastes at the end.

## Recordings

**An optional copy never costs a recording.** If `last-dictation.wav` is open in another program, the
new recording is transcribed from its own file. An unreadable part is left out of the merged file.

**A recording that cannot be finished, or was left by a crash, goes to Dictation Recovery** (ADR 0012).
Left-over recordings shorter than an accidental key press are deleted, as before.

## Recognition

- Clips under 0.1 seconds are not decoded: sherpa Whisper crashes on a few samples and Parakeet fails
  on none.
- Text without a letter or digit counts as nothing heard. SenseVoice writes "." for near silence.
- SenseVoice offers live text, as on macOS. Its short previews are padded to 0.2 seconds.
- A cleanup reply that reached the token limit is not used. The person gets the uncleaned text, never
  its beginning.
- If the dictionary cannot be read, the dictation is delivered without its rules.

## Not proven on the graphics card

Parakeet v3 on CUDA, lost while one copy decodes and a second one loads: see the consequences in ADR
0012. Parakeet v3 runs on the processor unless CUDA is chosen in Models.
