# 5. Merging the pre-release branch into main

Date: 2026-12-20

## Status

Accepted

## Context

The pre-release branch and `main` built several of the same features separately: paste shortcut,
media pause and mute, dictionary suggestions, the meeting shortcut, per-app dictation records,
indicator position, and export content. Both also numbered their database changes from 2.

## Decision

- Where both sides have a feature, `main`'s version stays and the branch's copy is deleted.
- Features only the branch has are placed inside `main`'s pages and services.
- Database versions 1 and 2 are `main`'s. The branch's Ask Meetings, screen recording and Cotypist
  steps become versions 3, 4 and 5.
- Settings saved under the branch's old names are read once and folded into `main`'s names.
- `main`'s refusal of a library without the Muesli application id is kept, so a library created by
  a pre-release build is not opened or changed by the app. Converting one is a separate, explicit step.
- Meeting audio is compressed to M4A only after notes are written and the keep-audio question is
  answered. The WAV is removed after the meeting points at the M4A.
- The Computer Use and Quill shortcuts pause while any shortcut is being recorded, and no two active
  shortcuts may use the same keys. Computer Use is always checked because it is always registered.

## Consequences

A pre-release library needs a one-time conversion before this build can open it.
