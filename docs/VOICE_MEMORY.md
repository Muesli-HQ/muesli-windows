# Voice Memory for Windows

Voice Memory suggests names for remote speakers across meetings. It runs locally with the existing TitaNet speaker model. Both suggestions and automatic naming start off.

## Try it across three meetings

1. Open **Settings → Meetings → Recording → Manage voice profiles**. Turn on **Suggest speakers on this PC** before recording. Make sure the local diarization models are installed.
2. After the first meeting, open **Speaker names**. Enter the original label, such as `Speaker 1`, and the person's name. With their permission, check **Remember this voice on this PC** and choose **Add**. Leave the box unchecked to change only this meeting.
3. After a second meeting with the same person, review the suggested name against playback. Selecting a suggestion fills the two fields. Check **Remember** again and choose **Add** to save another sample.
4. In **Manage voice profiles**, turn on **Auto-name strong matches in new recordings**. Record a third meeting. Review its speaker names before sharing. A match needs two supporting saved samples. Muesli never learns from an automatic assignment alone.

To correct a name, enter the original speaker number and the correct name. Checking **Remember** moves the saved sample for that meeting and label to the corrected profile. Muesli keeps the eight most recent explicit samples per name. Use distinct names for people who share a name.

## Invitations and earlier recordings

- Drop a single-event `.ics` file of up to 1 MiB into **Speaker names**. The attendee common names can strengthen a suggestion for the closest voice match. They cannot change the winning speaker or affect automatic naming. Muesli discards the guest list when you leave the meeting. No calendar account is connected.
- For an earlier meeting, choose **Check saved recording for familiar voices**. This requires the original timestamped speaker turns and a saved 16 kHz mono system WAV with capture timing. Muesli stores the recording's original local start time and each part's offset and duration in the WAV so it can account for time zone changes, late starts and interruptions. Older recordings without timing and combined transcripts from resumed meetings cannot be scanned safely.
- The scan checks up to one turn for each of the first 32 speakers. Muesli saves the start and end of a candidate clip in the WAV only if the original speaker detection assigned the entire clip to that speaker alone. These timings contain no names or voice samples. Scans skip unverified clips, short turns, capture breaks and the final unbounded turn. Check playback before saving any name. A scan never assigns names automatically.

## Privacy and deletion

Muesli stores enrolled voice profiles in the active library, normally `%APPDATA%\muesli\data\muesli.db`. Windows DPAPI protects each profile name and voice vector for the current Windows user. The database also holds the model fingerprint, a source hash and the meeting ID and speaker label for linked samples. These links and the meeting's own aliases are readable in SQLite. Other software running as the same user may be able to decrypt the protected fields. Treat the database and its backups as sensitive biometric data.

The first launch upgrades the library to schema 4. Older builds, including v0.2.1, cannot open that library. WinUI imports an existing encrypted `profiles.bin` from the matching subfolder of `%LOCALAPPDATA%\Muesli\VoiceMemory\`. The original file remains until the import commits. Samples whose old source hash cannot be matched to a saved alias stay usable without a meeting link. The opt-in switches stay local to this Windows user and Muesli profile.

Voice Memory saves no additional audio and sends no voice data to a service. Names saved in meetings can appear in exports and in optional online workflows that use transcripts.

- Temporary samples for up to eight recent meetings stay in memory. Closing Muesli, turning suggestions off or clearing all profiles discards them. Turning suggestions off also resets automatic naming.
- Deleting a meeting removes its temporary samples. Profiles you explicitly saved remain until you delete them in **Manage voice profiles**.
- **Forget selected profile** and **Delete all profiles** leave names already saved in meetings intact.

## Matching criteria

| Mode | Minimum best similarity | Minimum lead over next person | Additional requirement |
| --- | --- | --- | --- |
| Suggestion | 0.70 | 0.10 | None |
| Invitation-assisted suggestion | 0.66 | 0.10 | Best match appears in the invitation |
| Automatic naming | 0.86 | 0.16 | Two saved samples score at least 0.78 each |

Muesli ignores incompatible models and suppresses ambiguous matches when several speakers map to one person. These experimental thresholds do not measure accuracy. When testing, track missed names, incorrect names and matches for people without a profile separately.

## Developer verification

Run the Windows tests with the filter `FullyQualifiedName~VoiceMemoryTests`. For the optional native integration test, set `MUESLI_VOICE_MEMORY_FIXTURE_DIR` to a directory containing a 16 kHz mono `speech.wav` with a single speaker talking continuously between seconds one and six. This test requires the verified local diarization models. It processes the same clip through live, whole-track and historical recognition using a temporary profile.
