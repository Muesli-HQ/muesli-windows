# Cohere Transcribe 2 Nano on Windows

The WinUI startup path registers one backend per process. The selection is independent of
the Store channel, development slot and telemetry settings. The model ID stays the same.

* The fast path requires Windows x64, SSE4.2, POPCNT, usable AVX and AVX2, FMA and F16C.
  Check these before trying to load the DLL. The last check reads CPUID alongside the
  operating system's AVX support. The compiled profile disables BMI2 and AVX-512.
* A missing instruction, library or required export leaves Nano on its original ONNX
  manifest and recognizer. Keep both the managed checks and CMake flags in sync.
* All other models use their existing runtimes. The GGML DLL contains the CPU graph
  and audio preprocessing. The existing audio pipeline still owns capture, chunking,
  language selection, timestamps and speaker attribution.

## Weights and upgrades

The model manager downloads the pinned Q4_K_M GGUF (334,728,224 bytes) into its own
cache directory. The app package contains no weights. An existing verified ONNX selection
can keep transcribing while Muesli prepares and warms the new model. A per-profile
marker enables the switch at the next launch. A cancelled or failed probe leaves that
selection on ONNX. Existing ONNX files remain available to other installs and may
occupy disk alongside GGUF. Removing the GGUF leaves the adoption marker in place.

The loader checks the expected length and SHA-256 before opening a memory-mapped graph.
It can reuse a user-protected verification receipt for the same file identity and change
record. Unsupported filesystems and unreadable receipts require a fresh hash. A digest
mismatch fails closed. Repair the model through the normal model manager.

## Build and verification

Building the Platform project on Windows runs `scripts/build-cohere-nano.ps1` when
sources change. The first build downloads SHA-256-pinned GGML sources, LLVM-MinGW,
CMake and Ninja into `%LOCALAPPDATA%\MuesliBuild\Nano`. WinUI and the tests stage
the same output from Platform's intermediate directory. See `licenses/Nano-GGML.txt`.

For the optional real-model test, prepare verified Nano ONNX and GGUF caches and
set `MUESLI_NANO_TEST_WAV` to a short, intelligible 16 kHz mono PCM speech fixture.
In a fresh x64 PowerShell session on an eligible machine, run from the repository root.

```powershell
$test = '.\windows-native\Muesli.Windows.Tests\Muesli.Windows.Tests.csproj'
$env:MUESLI_NANO_TEST_BACKEND = 'ggml'
dotnet test $test -c Release -p:Platform=x64 --filter FullyQualifiedName~NanoRuntimeTests
$env:DOTNET_EnableAVX2 = '0'
$env:MUESLI_NANO_TEST_BACKEND = 'onnx'
dotnet test $test -c Release -p:Platform=x64 --no-build --filter FullyQualifiedName~NanoRuntimeTests
```

Close the test shell afterwards. The second process simulates an unavailable AVX2
instruction set. Also check a packaged Dev B launch for the selected engine in its logs,
and run the unsigned MSIX smoke test to verify both the kernel and notices are present.
