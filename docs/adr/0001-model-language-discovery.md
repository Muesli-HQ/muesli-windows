# Search by spoken input, not decoder settings

The Windows catalog includes automatic-only recognizers. A language can be
recognized without being a valid decoder setting. Model search therefore uses
the input coverage of the specific variant, independently of its download state
and of the saved language. Only the existing language picker can set a hint.

The baseline is [macOS 0.8.7](https://github.com/Muesli-HQ/muesli/blob/v0.8.7/docs/model-language-support.md).
Parakeet v3 has 25 languages, not every script-filter hint. SenseVoice Small
has five. Only the large-v3 Whisper variant includes Cantonese. Qwen3-ASR's
22 dialect and accent labels are search terms, not additional language codes.
Use the pinned model's documented speech coverage when adding a variant.

The page filters its latest model snapshots in memory. Search must not trigger
disk checks, a model load, a download, or a settings write on each keystroke.
