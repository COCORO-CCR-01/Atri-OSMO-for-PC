# Rebuild bin/udt_cam.exe from src/udt_cam.cpp + vendor/udt4_src.
#
# Requires either
#   * the zig toolchain (pip install ziglang), or
#   * MinGW-w64 g++ in PATH.
#
# With MinGW it is simply:
#   g++ -DWIN32 -DUDT_EXPORTS -O2 -std=c++17 -Ivendor/udt4_src ^
#       src/udt_cam.cpp vendor/udt4_src/*.cpp -o bin/udt_cam.exe -lws2_32 -static

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

$sources = Get-ChildItem .\vendor\udt4_src\*.cpp | ForEach-Object { $_.FullName }
New-Item -ItemType Directory -Force .\bin | Out-Null

$zig = Get-Command zig -ErrorAction SilentlyContinue
if (-not $zig) {
    # ziglang installed through pip
    $candidate = & py -3.12 -c "import ziglang, os; print(os.path.join(os.path.dirname(ziglang.__file__), 'zig.exe'))" 2>$null
    if ($candidate -and (Test-Path $candidate)) { $zig = $candidate }
}

if ($zig) {
    $zigExe = if ($zig -is [string]) { $zig } else { $zig.Source }
    Write-Host "using $zigExe"
    & $zigExe c++ -target x86_64-windows-gnu -DWIN32 -DUDT_EXPORTS -O2 -std=c++17 -pthread `
        -I.\vendor\udt4_src .\src\udt_cam.cpp @sources -o .\bin\udt_cam.exe -lws2_32
} else {
    $gpp = Get-Command g++ -ErrorAction SilentlyContinue
    if (-not $gpp) { throw "no zig and no g++; install one of them first" }
    & $gpp.Source -DWIN32 -DUDT_EXPORTS -O2 -std=c++17 -pthread -static `
        -I.\vendor\udt4_src .\src\udt_cam.cpp @sources -o .\bin\udt_cam.exe -lws2_32
}

if (Test-Path .\bin\udt_cam.exe) {
    Write-Host "built bin/udt_cam.exe" ((Get-Item .\bin\udt_cam.exe).Length) "bytes"
} else {
    throw "build failed"
}
