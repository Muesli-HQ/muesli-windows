# Persistence

SQLite is the only store for the library: dictations, meetings, raw and edited transcripts,
generated and manual notes, folders, templates, and dictionary entries (including remembered
corrections). There is no JSON history mode and no flag that selects one.

**Read [`database-schema.md`](../../../../database-schema.md) at the repository root before
changing anything here.** It documents every table and column, versioning, launch behaviour,
deletion and safe inspection. Update it in the same change as the code.

Settings and in-progress recording journals stay as atomic JSON, audio and models stay as files,
and credentials stay in Windows Credential Manager. The Windows database is its own schema; it is
not the macOS `DictationStore` database and nothing syncs between them.

## Layout

| File | Role |
| --- | --- |
| `MuesliDatabase.cs` | Owns the single connection, the pragmas and the transaction scope. Refuses a database without Muesli's application id. |
| `PersistenceSchema.cs` | Numbered migrations for the initial library (1), paste targets (2), chat (3) and Voice Memory (4). |
| `SqliteVoiceProfileStore.cs` | Encrypted names and binary voice samples, verified enrollment sources and one-time import of older profiles. Deleting a meeting drops its links. Forgetting a profile drops its samples. |
| `MeetingChatSchema.cs` | The SQL of version 3: chat tables, the passage index and the triggers that keep both honest. |
| `SchemaMigrator.cs` | Applies pending migrations; refuses a database from a newer build. |
| `LibraryDatabaseStartup.cs` | The launch check: ready, create for a new profile, or refuse with a reason. |
| `I*Repository.cs`, `Sqlite*Repository.cs` | Dictations, meetings, folders, templates, dictionary, search. Chat has its own store, `Services/Chat/MeetingChatStore.cs`. |
| `SearchIndexWriter.cs` | Keeps the FTS documents in step with the relational tables. |
| `Adapters/SqliteLibraryHistoryAdapter.cs` | The app-facing library: history, dictionary and the atomic correction save. |
| `Adapters/ILibraryHistoryAdapter.cs` and friends | The contracts the app codes against. |

Start at `MuesliPersistenceStore`, which opens a database and hands back the repositories. The
app's composition root (`WinUiLibraryContext`) calls `LibraryDatabaseStartup.Prepare` and then
opens `SqliteLibraryHistoryAdapter`.

## Decisions worth knowing before you change something

**One connection, not a pool.** SQLite has a single writer anyway, and one connection makes
`BeginTransaction` a real scope that repository calls join. The lock is re-entrant, so a
transaction must be committed and disposed on the thread that opened it. A nested
`BeginTransaction` joins the outer one; nothing commits until the outermost scope does.

**Timestamps are UTC ticks in INTEGER columns.** The app's timestamps carry that precision, and
rounding on the way in would silently shift them.

**Notes and transcripts are rows keyed by kind, not columns.** A re-summarization rewrites the
generated note and must be structurally unable to touch the manual one; an edit must not
overwrite what the model actually produced.

**Deleting a folder never deletes history.** Folder references use `ON DELETE SET NULL`, so a
folder tidy-up unfiles recordings instead of destroying them.

**Chat answers are invalidated by triggers.** An answer quotes the records it was written from, so
deleting one must remove the answer whichever code path deletes it. Each trigger only touches rows
derived from its own record. The store also refuses a reply whose source is gone, so a slow provider
cannot bring deleted text back.

**Search documents are maintained in code, not triggers.** A meeting's document is assembled
from five tables, and a trigger only ever sees its own. Indexing happens inside the writing
transaction, so a committed record is always findable and a rolled-back one is never indexed.

**Date-ordered search uses a two-phase query.** SQLite sorts rows together with their computed
columns, so a single query would build a snippet for every match before discarding all but one
page. See the comment on `SqliteSearchRepository.Sql`.

**Settings and in-progress meeting journals stay as atomic JSON.** They are small, single-writer
documents rewritten constantly during a recording, and crash recovery reads them before the app
has a database open.

**There is no JSON history.** No build was released before the SQLite library, so there is no
migration, importer, marker or fallback. `windows-*.json` files left in a data folder by
pre-release development builds are not read, converted or deleted; such a profile starts with an
empty library.

**Launch never guesses.** An orphaned write-ahead log with no database, an unreadable or empty
database, one from a newer build and one from a pre-release build each produce a specific outcome
and message (`LibraryStartupOutcome`), and the file is left untouched. Only a profile with no
database at all gets a new empty one.

**There are no backups.** The app keeps one database and nothing else, as on macOS. A deletion
is a plain `DELETE`; there are no copies to scrub.

## Corrections

`IAtomicDictationCorrectionStore.SaveCorrection(id, expectedText, replacementText,
phraseToRemember, rememberedReplacement, confirmedConflicts)` returns a
`DictationCorrectionResult`. Pass a null phrase and replacement for a one-off edit. The
operation compares the complete expected transcript, checks the phrase for conflicting rules,
and writes the rule, the text, the word count and the search document in one transaction. An
exact confirmed-conflicts list is required before a conflicting rule is replaced; a stale
confirmation is rejected. Ids, timestamps, title, folder and recording metadata are preserved.

"Remember" is off by default in the editor: a correction changes one dictation unless the user
asks for a rule. A remembered rule only accepts a selection of whole words separated by the
spacing the matcher itself accepts (`DictionaryCorrectionService.CanRememberSelection`), so a
saved rule always matches the phrase it came from.

## Known limits

Append, correction and single-record deletion are targeted writes. The dictionary list-save
diffs rows and writes only changed entries. Dashboard snapshots and several list pages still
load whole histories, and the meeting list still fetches details per meeting. Repository and
search pagination exist; moving every list onto them is not done.

## Tests

`SqliteLibraryStorageTests` covers launch outcomes, meeting saves and the
correction transaction. `PersistenceMigrationTests` covers the schema migrator.
`PersistenceLargeHistoryTests` has timing budgets that are sensitive to machine load.
Every test uses a temporary directory; none may point at a real profile.
