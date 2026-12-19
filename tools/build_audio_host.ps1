param(
    [string]$Compiler = "i686-w64-mingw32-clang",
    [string]$Output = ""
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if (-not $Output) { $Output = Join-Path $root "NoitaWorldLite/Audio/audio-host.exe" }
$Output = [IO.Path]::GetFullPath($Output)
$source = Join-Path $PSScriptRoot "NoitaWorld.AudioHost/worker.c"
$clang = (Get-Command $Compiler -CommandType Application).Source
New-Item -ItemType Directory -Path (Split-Path -Parent $Output) -Force | Out-Null
& $clang --target=i686-w64-mingw32 -std=c11 -O2 -Wall -Wextra -Werror -municode '-Wl,--no-insert-timestamp' $source -o $Output
if ($LASTEXITCODE -ne 0) { throw "Building the Windows x86 audio worker failed (exit $LASTEXITCODE)." }
Get-FileHash -LiteralPath $Output -Algorithm SHA256
