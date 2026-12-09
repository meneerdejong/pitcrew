# Bundled speech assets

The Supertonic bundle carries its original `LICENSE-CODE.txt` and `LICENSE-MODEL.txt` alongside its models in `Voices/supertonic-3`.

The local source voice directory's `wake-word/README.md` records the keyword-spotter release and model filenames; it is not part of the pinned package inputs. The sherpa-onnx source code and the separately trained `sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01` model are identified upstream as Apache-2.0. A maintainer [confirmed the model licence](https://github.com/k2-fsa/sherpa-onnx/issues/3802) and pointed to the [model author's ModelScope page](https://www.modelscope.cn/models/pkufool/sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01/summary). The bundled 643,854-byte `silero_vad.onnx` has SHA-256 `9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6`, matching the [k2-fsa release asset](https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx). The [sherpa documentation](https://k2-fsa.github.io/sherpa/onnx/vad/silero-vad.html) describes that file as its own 16 kHz Silero export. It is not byte-identical to the upstream Silero v4 ONNX file. Upstream licence texts are included here unchanged:

- [sherpa-onnx licence](https://github.com/k2-fsa/sherpa-onnx/blob/master/LICENSE)
- [Silero VAD v4 MIT licence](https://github.com/snakers4/silero-vad/blob/v4.0/LICENSE)

The model author's ModelScope revision is `d4664d22a51cefcb2232047e72a21cff36797c53`; the four exact KWS file hashes are recorded in `Voices/SHA256SUMS.txt`. The upstream model repository contains no separate NOTICE file. The complete third-party distribution notices have not been reviewed and a signed public release chain is not in place. These archives are for local testing only and must not be redistributed. The Supertonic model's Open RAIL-M licence includes use restrictions and must be reviewed for the intended distribution.

Whisper models remain a separate optional user download and are excluded from the desktop archive. The local test package separately stages the selected .NET runtime pack's original licence and third-party notices under `DotNetRuntime`, after local archive, cache and bundled-asset consistency checks. These do not independently authenticate the package, cover the separately generated apphost, or complete the licence review. System libraries installed by the distribution are not copied into the archive.

## PaintBooth and fonts

The embedded PaintBooth JavaScript contains a three.js copyright notice and identifies revision 170. `three-js-r170-MIT.txt` is the original [three.js r170 licence](https://github.com/mrdoob/three.js/blob/r170/LICENSE), including its copyright and permission notice. The bundle's complete dependency inventory and the provenance of its demo model still need review; this notice does not cover other bundled dependencies.

The Selawik regular, bold and semibold fonts are accompanied by `Selawik.txt` and `Selawik-source.txt`. The font files match the author's 1.01 release archive byte for byte, and the licence matches the 1.01 repository text. These checks do not establish the completeness of the other notices in the package.
