# 0023: AI providers, Chat, Quill and Computer Use

## One ChatGPT sign-in

Summaries, cleanup, Chat, Quill and Computer Use share the sign-in kept by `ChatGptAuthManager`. A
sign-in saved earlier by Computer Use alone is adopted once and its old entry removed. Signing out
anywhere signs out everywhere.

## Only a finished answer is used

`FinishedAnswer` decides this for every provider. An answer that was cut off, filtered, refused or
stopped early is an error, never a short answer. A ChatGPT stream counts only after
`response.completed`, and a stream that goes quiet is ended. `ProviderFailureText` turns the reason
into the words the user sees, so no page shows a code such as `http-401`.

`ProviderConnectionTest` sends the smallest possible request with the saved provider, model and key
and answers works, wrong key, no network, model not found or other.

## Chat while Privacy is on

macOS keeps private chats in memory. Here the store opens the library read-only and keeps its own
chat tables as temporary tables in memory, so private chat can still read meetings with the same
queries. Every Privacy switch closes the chat and opens a new one: nothing private can reach the
saved chats, and nothing saved shows while Privacy is on, in Search either. MCP connections are refused, because they
would send meeting text to another program. If the private store cannot open, there is no chat; it
never falls back to the saved one. Computer Use writes no run history while Privacy is on.

## Same window, same field

Quill remembers the window, the field and the selected text before it asks for a rewrite, and checks
all three again before it pastes. Computer Use checks before every key, click and paste. Another
window in front ends the run. Another field fails only that step, so the planner can look again.

Some editors copy the whole line when nothing is selected. Quill recognises the markers Visual
Studio, VS Code and Chromium put on the clipboard for this. It does not guess from a line break at
the end, because that would reject a real selection of whole lines.

## Asking before a key

`CuaKeys` turns every spelling of a key or shortcut into one form before the decision is made.
Closing a window, deleting and sending a message always ask first, also when Enter follows a click on
a message field or a button that sends in the same step.

## Releasing the Quill key

Letting go of the Quill shortcut always ends listening. Another key pressed during the hold cancels
Quill and closes the microphone, also when the microphone was still opening.

## Recordings sent to Gemini

A long recording is uploaded as a file. Muesli deletes that file before it returns the transcript and
waits at most five seconds for it. Google removes a file by itself after 48 hours if the delete fails.

## AutoType

The grey suggestion belongs to the field it was shown in. It is cleared there after a click or a
change of field, so Tab goes to the app again. A model that failed to load is tried again when it is
downloaded or chosen, not on every key, because each try reads hundreds of megabytes.
