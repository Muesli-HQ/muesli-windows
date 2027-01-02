# Build the CPU-only inference DLL from pinned sources. No weights or external runtime.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'native\cohere-nano'
$cache = Join-Path $env:LOCALAPPDATA 'MuesliBuild\Nano'
$rev = '2ca32666e16586ff4e8008b8c92f2e534b8e4f51'
$llvm = 'llvm-mingw-20261215-ucrt-x86_64'
$cmake = 'cmake-3.31.8-windows-x86_64'
$null = New-Item -ItemType Directory -Force -Path $cache,$OutputDirectory

# MSBuild can start Windows PowerShell with the calling pwsh process's module
# path. Use the built-in .NET stream API so clean builds need no utility module.
function Get-NanoArchiveDigest([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    try {
        $sha = [Security.Cryptography.SHA256]::Create()
        try { return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
        finally { $sha.Dispose() }
    } finally { $stream.Dispose() }
}

function Get-PinnedTool([string]$Url, [string]$Hash) {
    $target = Join-Path $cache $Hash.Substring(0, 16)
    if (Test-Path -LiteralPath "$target\.verified") { return $target }
    $tmp = Join-Path $cache ([Guid]::NewGuid().ToString('N'))
    $null = New-Item $tmp -ItemType Directory
    try {
        $archive = Join-Path $tmp 'archive'
        & curl.exe --fail --location --silent --show-error --retry 3 --proto '=https' --output $archive $Url
        if ($LASTEXITCODE -or (Get-NanoArchiveDigest $archive) -ne $Hash) {
            throw "Download or SHA-256 verification failed for $Url"
        }
        $null = New-Item "$tmp\files" -ItemType Directory
        & tar.exe -xf $archive -C "$tmp\files"
        if ($LASTEXITCODE) { throw "Cannot extract $Url" }
        Set-Content -LiteralPath "$tmp\files\.verified" -Value $Hash
        try { [IO.Directory]::Move("$tmp\files", $target) }
        catch { if (!(Test-Path -LiteralPath "$target\.verified")) { throw } }
        return $target
    } finally {
        Remove-Item -Recurse -Force -LiteralPath $tmp -ErrorAction SilentlyContinue
    }
}

$gg = Get-PinnedTool "https://codeload.github.com/ggml-org/ggml/tar.gz/$rev" 'c9b8789b1299c327e2237599975378ab654b5502d2d49ee9ee24e007ee146775'
$compiler = Get-PinnedTool "https://github.com/mstorsjo/llvm-mingw/releases/download/20261215/$llvm.zip" '3a8a99a53ba23f48e8f9c41214e3170a97aeb1b0b7d9dd2eb4e2c514669a2797'
$builder = Get-PinnedTool "https://github.com/Kitware/CMake/releases/download/v3.31.8/$cmake.zip" '81aa9964dbabd71fe02e7ec50472fd3ad56138c49944515ece9001efbff8d719'
$ninja = Get-PinnedTool 'https://github.com/ninja-build/ninja/releases/download/v1.13.1/ninja-win.zip' '26a40fa8595694dec2fad4911e62d29e10525d2133c9a4230b66397774ae25bf'

$tool = "$builder\$cmake\bin\cmake.exe"
$bin = "$compiler\$llvm\bin"
$env:Path = "$bin;$env:Path"
$build = Join-Path $OutputDirectory 'build'
& $tool --fresh -S $src -B $build -G Ninja "-DCMAKE_MAKE_PROGRAM:FILEPATH=$ninja\ninja.exe" `
    "-DCMAKE_C_COMPILER:FILEPATH=$bin\x86_64-w64-mingw32-clang.exe" `
    "-DCMAKE_CXX_COMPILER:FILEPATH=$bin\x86_64-w64-mingw32-clang++.exe" `
    "-DCMAKE_RC_COMPILER:FILEPATH=$bin\x86_64-w64-mingw32-windres.exe" `
    "-DGGML_SOURCE:PATH=$gg\ggml-$rev" -DCMAKE_BUILD_TYPE=Release -DGGML_CCACHE=OFF
if ($LASTEXITCODE) { throw 'Nano CMake configuration failed.' }
& $tool --build $build --target MuesliNanoAvx2 --parallel 4
if ($LASTEXITCODE) { throw 'Nano native build failed.' }
Copy-Item "$build\MuesliNanoAvx2.dll" $OutputDirectory -Force
