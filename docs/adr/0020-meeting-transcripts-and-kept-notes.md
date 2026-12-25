# 0020: Meeting transcripts and notes that must not lose anything

## Live pieces start and end where nobody speaks

- While Silero hears speech, the audio of that side stays in the buffer whole. Only during silence is it cut down to
  the last second, which holds the start of the next word.
- Speech without a pause is cut at its quietest 100 ms between 8 and 16 seconds. Silero still rotates at 15 seconds.
- Longer pieces (60 seconds) and padded pieces were measured with Parakeet v3. Both lost words in speech without
  pauses, so they were not used.

## Re-transcribe covers the whole meeting

- Every track is transcribed: microphone, computer sound, the imported original and each resumed recording. When one
  of the files is missing or empty, nothing starts, because the new transcript would silently miss a side.
- Speakers are identified in blocks of 30 seconds, as during a recording. Clustering a whole file needs memory that
  grows with the square of its length.
- There is no time limit. The person sees the progress and can cancel.
- New speaker numbers are matched to the old ones by who spoke at the same time, so names given earlier stay right.
- When speakers cannot be identified, the words are still offered, with a sentence that says so.

## Work on a saved meeting belongs to the app, not to the page

`MeetingDocumentWork` holds the one running Re-transcribe or notes job. Leaving the page does not stop it, the page
shows it again on return, and quitting asks first. A result is not applied over notes that changed meanwhile.

The job keeps the recording open, and Windows does not delete an open file. So:

- Deleting the meeting cancels the job and waits until it has ended.
- Removing or compressing the recording after a Stop waits until the job is done.
- Resuming the meeting and clearing the meeting history are refused while the job runs.

## Cancelling a start leaves nothing running

The microphone and the computer sound start side by side, and Cancel can be pressed at any moment. A start that was
cancelled or failed stops both, ends the live transcript and deletes its working folder. Capture is stopped before the
live transcript, because ending that can wait for the speech model.

## Resumed meetings

- The notes written before a resume stay until new ones exist. If the new ones fail, the old ones stay with a notice.
- The earlier and the resumed audio are joined into one file. The two parts are removed only after the joined file is
  found to be as long as both together. A WAV is removed after compression under the same condition.

## Times and dates in stored text

Times and dates that Muesli stores or reads back use the invariant culture. `:` in a .NET format means the separator
of the region, so Danish and Finnish transcripts were saved with dots and lost their speakers. The reader accepts
those dots, so such transcripts work again without being rewritten.

## A meeting that was cut off

A draft still marked as recording at the start of Muesli becomes "Needs attention" when its audio can be recovered,
and "Note only" when it cannot.
