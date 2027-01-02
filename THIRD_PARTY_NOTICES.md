# Third-party notices

Maki's own code is GPL-3.0 (see [LICENSE](LICENSE)). Page Enhance, the reader's "Hide credit
pages" setting, the headless browser behind MangaFire and TopManhua, Chinese title matching and Discover's cover placeholders use the third-party works below. Each keeps its own licence, and none of them is relicensed by being used here.

## Server upscaling models

These are neural network weights, not code. Maki's own models, Maki 2x and Maki 2x Pro, ship with the
server in `UpscaleModels/`. The others are not part of Maki: an admin switches on server upscaling
and the server downloads them on first use from the `upscale-models-v1` release at
https://github.com/OrbitMPGH/Maki/releases/tag/upscale-models-v1. Each model stays a separate file, and
the release carries a `LICENSES.txt` with the full licence texts. The same texts are kept in
`distribution/upscale-models/licenses/`.

### Maki 2x

- File: `maki-2x.onnx`, shipped in `UpscaleModels/`
- Author: Maki, GPL-3.0
- Real-ESRGAN's network design cut down to 32 and 48 of its 64 channels with a 2x output, trained
  against the output of the realesr-animevideov3 model below. Its weights descend from a pruned copy of
  that model's weights.
  Those starting weights are © 2021 Xintao Wang under the BSD 3-Clause licence, whose text ships beside
  the model as `UpscaleModels/LICENSE-BSD-3-Clause-Real-ESRGAN.txt`.

### Maki 2x Pro

- Files: `maki-2x-pro-bw.onnx` (greyscale pages) and `maki-2x-pro-colour.onnx` (colour pages), shipped
  in `UpscaleModels/`
- Author: Maki, GPL-3.0
- Custom compact 2x residual networks trained from scratch on Maki's distillation corpus (no third-party
  starting weights; distilled against waifu2x ArtScan outputs and paired source images).

### IllustrationJaNai V3 denoise, SPAN-S 2x

- File: `span-s-2x.onnx`
- Author: the-database (MangaJaNai)
- Licence: Creative Commons Attribution-NonCommercial 4.0 International (CC BY-NC 4.0)
- Source: https://github.com/the-database/MangaJaNai/releases/tag/3.0.0
- Maki is distributed free of charge and without commercial use. **This model is not licensed for
  commercial use, and that term binds anyone who receives the file, including anyone who redistributes
  Maki, a container image that downloads it, or the file itself.** If you use Maki in a commercial
  setting, leave this model switched off and do not download it.

### Real-ESRGAN realesr-animevideov3

- File: `realesrgan-av3-4x.onnx`
- Author: Xintao Wang and the Real-ESRGAN authors
- Licence: BSD 3-Clause
- Source: https://github.com/xinntao/Real-ESRGAN/releases/tag/v0.2.5.0
- Converted from the original `.pth` file to ONNX (opset 17, fp32, dynamic height and width) by
  `distribution/upscale-models/prepare.py`. The weights are unchanged.

## Server upscaling runtime

### OpenVINO 2026.4.1 and oneTBB

- Files: the `openvino/` folder beside the server in the x64 Docker image and the Windows and Linux x64
  builds. Linux: the OpenVINO core, C API, CPU plugin, GPU plugin with its `cache.json`, ONNX frontend
  and oneTBB (`libtbb.so.12`). Windows: the same without the GPU plugin and `cache.json`, with oneTBB
  as `tbb12.dll`. The arm64 builds do not include it.
- Authors: Intel Corporation and the OpenVINO and oneTBB contributors
- Licence: Apache License 2.0. The licence text and the third-party notices of OpenVINO, oneTBB and
  oneDNN ship beside the libraries in `openvino/licenses/`.
- Source: https://github.com/openvinotoolkit/openvino and https://github.com/uxlfoundation/oneTBB.
  The files are unmodified copies from the `openvino` 2026.4.1 wheels on PyPI, pinned by SHA-256 in
  `distribution/openvino/pins.env`.

### OpenCL ICD loader (ocl-icd)

- File: `libOpenCL.so.1` in the Docker image, installed from Ubuntu's `ocl-icd-libopencl1` package.
  OpenVINO's GPU plugin links it. The image carries no GPU driver for it to load.
- Authors: Brice Videau, Vincent Danjean and the ocl-icd contributors
- Licence: BSD 2-Clause. The package's copyright file is at
  `/usr/share/doc/ocl-icd-libopencl1/copyright` in the image.
- Source: https://github.com/OCL-dev/ocl-icd

## Text recognition for credit pages

The reader reads the text on repeated pages at a chapter's edges to tell scanlator credit pages from
publisher pages. Maki ships these two models beside the server, in `OcrModels/`, with the licence
text in `OcrModels/LICENSE-Apache-2.0.txt`. They are neural network weights, not code, and are
unchanged.

### PaddleOCR PP-OCRv3 text detection and recognition

- Files: `ch_PP-OCRv3_det_infer.onnx`, `ch_PP-OCRv3_rec_infer.onnx`
- Authors: the PaddlePaddle Authors (PaddleOCR)
- Licence: Apache License 2.0 (https://www.apache.org/licenses/LICENSE-2.0)
- Source: https://github.com/PaddlePaddle/PaddleOCR
- The ONNX files are the ones RapidOCR 1.2.3 ships (Apache License 2.0,
  https://github.com/RapidAI/RapidOCR).

## Watermark removal models

Maki finds site watermarks with a network trained for it, `WatermarkModels/marks-find.onnx`. Its first
layers started from the model below and were trained further, so the weights are changed. The licence
text is in `WatermarkModels/LICENSE-Apache-2.0.txt`. The networks that work out a mark from its
copies (`marks-learn.onnx`) and bring back the art under it (`marks-remove.onnx`) were trained from
nothing. The one that says whether a lone find looks like a mark (`marks-judge.onnx`) started from the
second model below, and the one that paints what a mark hides (`marks-fill.onnx`) from the third. Both
were trained further, so their weights are changed, and are stored as 16-bit floats instead of 32-bit.

### MobileNetV4 (conv small), ImageNet-1k weights

- Model: `mobilenetv4_conv_small.e2400_r224_in1k`
- Author: Ross Wightman (timm)
- Licence: Apache License 2.0 (https://www.apache.org/licenses/LICENSE-2.0)
- Source: https://huggingface.co/timm/mobilenetv4_conv_small.e2400_r224_in1k

### MobileNetV4 (conv medium), ImageNet-12k weights

- Model: `mobilenetv4_conv_medium.e180_r384_in12k`
- Author: Ross Wightman (timm)
- Licence: Apache License 2.0 (https://www.apache.org/licenses/LICENSE-2.0)
- Source: https://huggingface.co/timm/mobilenetv4_conv_medium.e180_r384_in12k

### Hayai Inpaint Nano

- Model: `hayai_inpaint_nano_512.onnx`
- Author: JustANormalTinkerer
- Licence: Apache License 2.0 (https://www.apache.org/licenses/LICENSE-2.0)
- Trained on: Manga109-s and AnimeText, as its author states
- Source: https://huggingface.co/JustANormalTinkerer/hayai-inpaint-nano

## JPEG XL encoder for upscaled pages

Upscaled colour pages are stored as JPEG XL with libjxl, which Maki ships as separate shared libraries
beside the server (`jxl`, `jxl_cms`, `jxl_threads` and the three `brotli` libraries). Linux builds compile them from
the sources below (`distribution/libjxl/build.sh`), with Highway and skcms linked into libjxl; Windows
builds use the libjxl project's own release DLLs.

### libjxl 0.12.0

- Authors: the JPEG XL Project Authors
- Licence: BSD 3-Clause
- Source: https://github.com/libjxl/libjxl/tree/v0.12.0 (commit `a7a9c787341cf703dede03c2009fa460cae5e5df`)

```
Copyright (c) the JPEG XL Project Authors.
All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its
   contributors may be used to endorse or promote products derived from
   this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

### Brotli

- Authors: the Brotli Authors
- Licence: MIT
- Source: https://github.com/google/brotli, commit `028fb5a23661f123017c060daa546b55cf4bde29` (libjxl's submodule)

```
Copyright (c) 2009, 2010, 2013-2016 by the Brotli Authors.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in
all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT.  IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
THE SOFTWARE.
```

### Highway

- Authors: the Highway Project Authors
- Licence: Apache 2.0 or BSD 3-Clause, used here under BSD 3-Clause
- Source: https://github.com/google/highway, commit `457c891775a7397bdb0376bb1031e6e027af1c48` (libjxl's submodule)

```
Copyright (c) The Highway Project Authors. All rights reserved.

Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the following conditions are met:

1.  Redistributions of source code must retain the above copyright notice, this
    list of conditions and the following disclaimer.

2.  Redistributions in binary form must reproduce the above copyright notice,
    this list of conditions and the following disclaimer in the documentation
    and/or other materials provided with the distribution.

3.  Neither the name of the copyright holder nor the names of its
    contributors may be used to endorse or promote products derived from
    this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

### skcms

- Authors: Google Inc.
- Licence: BSD 3-Clause
- Source: https://skia.googlesource.com/skcms, commit `96d9171c94b937a1b5f0293de7309ac16311b722` (libjxl's submodule)

```
// Copyright (c) 2018 Google Inc. All rights reserved.
//
// Redistribution and use in source and binary forms, with or without
// modification, are permitted provided that the following conditions are
// met:
//
//    * Redistributions of source code must retain the above copyright
// notice, this list of conditions and the following disclaimer.
//    * Redistributions in binary form must reproduce the above
// copyright notice, this list of conditions and the following disclaimer
// in the documentation and/or other materials provided with the
// distribution.
//    * Neither the name of Google Inc. nor the names of its
// contributors may be used to endorse or promote products derived from
// this software without specific prior written permission.
//
// THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
// "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
// LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
// A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT
// OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
// SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
// LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
// DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
// THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
// (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
// OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

--------------------------------------------------------------------------------
```

## Headless browser for MangaFire and TopManhua

Maki drives Chrome Headless Shell over the DevTools protocol with PuppeteerSharp, which ships with the
server as .NET assemblies along with two libraries it depends on.

### PuppeteerSharp 25.15.0

- Authors: Darío Kondratiuk
- Licence: MIT
- Source: https://github.com/hardkoded/puppeteer-sharp

```
MIT License

Copyright (c) 2017 Darío Kondratiuk

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

### ReactiveExtensionsSharp 0.3.0

- Authors: Darío Kondratiuk
- Licence: MIT
- Source: https://github.com/hardkoded/ReactiveExtensions-Sharp

```
MIT License

Copyright (c) 2026 Darío Kondratiuk

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

### WebDriverBiDi 0.0.61

- Authors: WebDriverBiDi.NET Committers
- Licence: MIT
- Source: https://github.com/webdriverbidi-net/webdriverbidi-net

```
MIT License

Copyright (c) 2022-2026 WebDriverBiDi.NET Committers

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

### Chrome Headless Shell 149.0.7827.55

- Authors: The Chromium Authors and the authors of the projects Chromium includes
- Licence: BSD 3-Clause for Chromium, with its bundled projects under their own licences
- Source: https://chromium.googlesource.com/chromium/src (Chrome for Testing build; on Linux arm64,
  Playwright's build of the same revision)
- The Docker image includes it, and other builds download it the first time a source needs it. The
  Chrome for Testing build carries every licence in `LICENSE.headless_shell` beside the executable.

## Browser shaders

### Anime4K

- Files: `frontend/src/lib/enhance/shaders/Anime4K_Upscale_CNN_x2_S.glsl`,
  `Anime4K_Upscale_CNN_x2_M.glsl` and `Anime4K_Restore_CNN_M.glsl`, vendored unmodified
- Author: bloc97
- Licence: MIT. The copyright and permission notice is kept in the header of each file.
- Source: https://github.com/bloc97/Anime4K, commit `7684e9586f8dcc738af08a1cdceb024cc184f426`

## Chinese title matching

### OpenCC 1.1.9 character tables

- Files: `src/Maki.Core/Text/OpenCC/STCharacters.txt` and `TSCharacters.txt`, vendored unmodified
  and embedded in `Maki.Core.dll`
- Author: Carbo Kuo (BYVoid) and the OpenCC contributors
- Licence: Apache License 2.0, whose text is kept beside the tables as `src/Maki.Core/Text/OpenCC/LICENSE.txt`
  and ships with the server as `Text/OpenCC/LICENSE.txt`
- Source: https://github.com/BYVoid/OpenCC, tag `ver.1.1.9`

## Archive extraction for 7z and RAR imports

Maki repacks `.7z`, `.cb7`, `.rar` and `.cbr` imports into CBZ archives by invoking 7-Zip as a
separate standalone process (never linked into Maki).

### 7-Zip 26.06

- Files: the `7zip/` folder beside the server in the Docker image and the Windows and Linux builds.
  Linux (x64 and arm64): `7zip/7zzs`, `7zip/License.txt` and `7zip/LGPL-2.1.txt`. Windows (x64):
  `7zip/7z.exe`, `7zip/7z.dll`, `7zip/License.txt` and `7zip/LGPL-2.1.txt`.
- Authors: Igor Pavlov (7-Zip, Copyright (C) 1999-2026), with RAR decompression code derived from
  unRAR (Copyright Alexander Roshal), LZFSE decompression (Copyright (c) 2015-2016 Apple Inc.),
  Zstandard decompression (Copyright (c) Facebook, Inc.) and XXH64 (Copyright (c) 2012-2021 Yann
  Collet).
- Licence: GNU LGPL-2.1+ for most of the code, BSD 3-Clause for LZFSE and Zstandard decompression,
  BSD 2-Clause for XXH64, and GNU LGPL with the unRAR license restriction for RAR decompression
  code. Both `7zip/License.txt` and the full GNU LGPL-2.1 text (`7zip/LGPL-2.1.txt`, verbatim
  `DOC/copying.txt` from the matching source archive) ship beside the binaries.
- unRAR license restriction: the unRAR decompression sources may not be used to re-create the RAR
  compression algorithm, which is proprietary, or to develop a RAR (WinRAR) compatible archiver.
- Source: https://github.com/ip7z/7zip/releases/tag/26.06. The binaries are unmodified copies from
  the official 7-Zip 26.06 releases, pinned by SHA-256 in `distribution/7zip/pins.env`. The exact
  matching upstream source archive is `7z2606-src.tar.xz`
  (https://github.com/ip7z/7zip/releases/download/26.06/7z2606-src.tar.xz, SHA-256
  `a4e374c8f864f51df48c2cfd0e1413ec3b2ea030deae852d6a655402ebb61ac4`).

## Discover cover placeholders

### ThumbHash

- Files: `frontend/src/lib/thumbhash.ts`, a TypeScript port of the decoder, and
  `src/Maki.Core/Images/ThumbHash.cs`, a C# port of the encoder, both trimmed to what Maki uses
- Author: Evan Wallace
- Licence: MIT. The copyright and permission notice is kept in the header of both files.
- Source: https://github.com/evanw/thumbhash, commit `a652ce6ed691242f459f468f0a8756cda3b90a82`
  (npm `thumbhash` 0.1.1)
