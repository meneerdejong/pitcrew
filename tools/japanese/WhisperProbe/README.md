# Japanese speech probe

This offline diagnostic compares the actual `SpeechRecognizer` and `TalkBack` with Whisper base and small. It synthesizes eight Japanese examples with Supertonic M1 and F2, then tests both clean audio and deterministic low-frequency noise at 10 dB below the speech. It includes a spoken remark that must remain a note. These are controlled synthetic voices, not recordings of drivers or a measure of general real-world accuracy.

```
dotnet run --project tools/japanese/WhisperProbe -c Debug -- VOICES BASE_MODEL SMALL_MODEL
dotnet run --project tools/japanese/WhisperProbe -c Debug -- VOICES BASE_MODEL SMALL_MODEL --expanded
dotnet run --project tools/japanese/WhisperProbe -c Debug -- VOICES BASE_MODEL SMALL_MODEL --holdout
dotnet run --project tools/japanese/WhisperProbe -c Debug -- VOICES BASE_MODEL SMALL_MODEL --named
dotnet run --project tools/japanese/WhisperProbe -c Debug -- VOICES BASE_MODEL SMALL_MODEL --onset
dotnet run --project tools/japanese/WhisperProbe -c Debug -- VOICES BASE_MODEL SMALL_MODEL --human FOLDER
```

`--expanded` evaluates 24 questions and remarks with M1 and F2 using small, separately for clean and noisy audio. `--holdout` repeats this with M3 and F1, which were not used to select the new patterns. It counts recognized intents, the distinction between gaps ahead and behind, and false activations on remarks. `--named` also checks that named questions reach the right coach. These are deterministic synthetic tests, so the clips are not statistically independent drivers and the results do not establish real-world accuracy.

For the expanded M1/F2 cases on 11 November 2026, the initial parser correctly interpreted 35/48 clean and 34/48 noisy clips (with the expected ahead/behind gap accounted for). After narrowly scoped patterns for observed transcripts, it interpreted 39/48 in each condition; no remark caused an activation in either condition (0/8). One fuel question was previously mistaken for a laps question after the start of 燃料 was lost; it is now left as a note. Several clipped or unrelated transcripts remain unrecognized rather than being guessed. These samples selected the patterns and are therefore not an independent evaluation. With the separate M3/F1 holdout voices, 35/48 intentions were correct in both conditions and 0/8 remarks caused an activation. The same 24 phrases are used, so this tests different synthetic voices rather than new speakers or new wording.

In a separate three-question named-coach probe with the same two voices, the full intent and coach were correct in 0/6 clips in both conditions before the name and race-status fixes, and 2/6 afterwards. Whisper still loses or changes words in the other clips, including the fuel question, so those results remain notes. This test also selected those fixes and is not independent.

`--onset` compares the same seeded Supertonic utterance before and after the app's silence trimming, using small. `--human` reads at most 100 mono little-endian float32 files named `<id>.f32` with their sample rates and references from `FOLDER/manifest.json`, e.g. `[{"id":0,"text":"...","rate":48000}]`. It prints character edit counts after removing punctuation and whitespace; Japanese spelling and numeral differences also count as errors, so this is not a word-error rate or a racing-command accuracy score. Files remain local.

On 11 November 2026, the eight-phrase, two-voice probe gave base 7/16 clean and 6/16 noisy intended actions. Small gave 10/16 and 9/16 before accepting two narrowly scoped, observed homophones; after that change it gave 12/16 in both conditions. The remaining failures included a fuel question in which both voices lost the beginning of 燃料 and a pit question whose interrogative disappeared or became unrelated text. Those are not guessed: the resulting text is ambiguous. The original sentence was transcribed the same before and after silence trimming, and adding a lead-in did not recover it. This does not establish whether synthesis or Whisper caused the loss.

As a separate sanity check, eight human clips from the public [Japanese Common Voice 8 test split](https://huggingface.co/datasets/japanese-asr/ja_asr.common_voice_8_0) gave 48/159 character edits with base and 35/159 with small, including normal spelling differences. The samples were ordinary Japanese speech, not motorsport, and are not redistributed. Neither experiment replaces testing Japanese speakers, microphones and game audio in use.
