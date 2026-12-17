Glide for Windows
Software and model notices

Packages.txt lists the versions in this build. Rust-crates.txt includes the
Windows executor's dependencies, with their license texts. License names in
this guide apply to the individual components listed under each heading.

Clicky and Veya
---------------
Clicky by Farza is distributed under the MIT license in Clicky-LICENSE.txt.
https://github.com/tgundhus/clicky

Veya.Onnx and the English Laya checkpoint are from Convai Innovations.
See VEYA-NOTICE.txt beside Glide.exe for the export and quantization details
and Apache License 2.0. Apache-2.0.txt also contains the license text.
https://github.com/tgundhus/Veya
https://huggingface.co/convaiinnovations/laya/tree/7b928d828b7b0e022f929d9bd2e44165aa270148

Local speech
------------
The Windows installer includes Whisper Large v3 Turbo. The portable edition
can download it in Glide. Whisper Small is optional. OpenAI Whisper and
the ggml conversions are distributed under MIT. See MIT.txt.
https://github.com/openai/whisper/blob/main/LICENSE
https://huggingface.co/ggerganov/whisper.cpp/tree/5359861c739e955e79d9a303bcbc70fb988958b1
  ggml-large-v3-turbo-q8_0.bin
  ggml-small-q8_0.bin

Whisper.net and its CPU and Vulkan runtimes use Whisper.net-LICENSE.txt.
The whisper.cpp and ggml libraries use MIT.txt.
https://github.com/sandrohanea/whisper.net
https://github.com/ggml-org/whisper.cpp/blob/master/LICENSE
https://github.com/ggml-org/ggml/blob/master/LICENSE

NAudio.Core, NAudio.Midi and NAudio.WinMM use MIT.txt.
https://github.com/naudio/NAudio

Vosk, Kaldi, OpenFst and the optional vosk-model-small-en-us-0.15 use
Apache-2.0.txt. See OpenBLAS-LAPACK.txt for the numerical libraries.
https://github.com/alphacep/vosk-api
https://alphacephei.com/vosk/models
https://github.com/kaldi-asr/kaldi
https://www.openfst.org/

The Vosk Windows runtime includes libwinpthread-1.dll, libgcc_s_seh-1.dll
and libstdc++-6.dll. See libwinpthread.txt, GPL-3.0.txt and
GCC-exception-3.1.txt for the MinGW and GNU runtime notices.
https://github.com/mingw-w64/mingw-w64/tree/master/mingw-w64-libraries/winpthreads
https://gcc.gnu.org/releases.html
https://gcc.gnu.org/onlinedocs/libstdc++/manual/license.html

Local inference and storage
---------------------------
Microsoft.ML.OnnxRuntime and Microsoft.ML.OnnxRuntime.Managed include
ONNX-LICENSE.txt and ONNX-ThirdPartyNotices.txt.
https://github.com/microsoft/onnxruntime

Tokenizers.DotNet and its native wrapper use MIT.txt. The underlying
Hugging Face Tokenizers library uses Apache-2.0.txt.
https://github.com/sappho192/Tokenizers.DotNet
https://github.com/huggingface/tokenizers/blob/main/LICENSE

SQLitePCLRaw.core and SQLitePCLRaw.provider.winsqlite3 use Apache-2.0.txt.
Glide uses the Windows copy of SQLite.
https://github.com/ericsink/SQLitePCL.raw

Platform components
-------------------
.NET and Windows Desktop use the .NET and WindowsDesktop license files.
System.Numerics.Tensors includes additional notices.

Optional neural reply voices download separately through Settings > Downloads.
The voice directory contains source and attribution details in NOTICE.txt,
the two Piper voice model cards, and the eSpeak NG license.
Microsoft.Data.Sqlite.Core and Microsoft.Extensions.AI.Abstractions use MIT.txt.
https://github.com/dotnet/runtime
https://github.com/dotnet/wpf
https://github.com/dotnet/efcore
https://github.com/dotnet/extensions

Rust's standard library notices are in Rust-library.txt. See the individual
entries for additional licenses and exceptions.
https://github.com/rust-lang/rust

Microsoft Visual C++ Runtime 2015-2022 for x64 supplies VC143 C++ runtime
and OpenMP libraries. Copyright Microsoft Corporation. All rights reserved.
https://visualstudio.microsoft.com/license-terms/vs2022-cruntime/
https://learn.microsoft.com/en-us/visualstudio/releases/2022/redistribution#visual-c-runtime-files

The installer is built with Inno Setup by Jordan Russell and Martijn Laan.
https://jrsoftware.org/isinfo.php
