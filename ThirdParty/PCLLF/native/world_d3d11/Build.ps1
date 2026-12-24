# SPDX-License-Identifier: MPL-2.0
# Requires the MSVC C++ build tools and Windows SDK (the shader compiler is not needed at runtime).
$ErrorActionPreference='Stop'
$stage=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../artifacts/world-preview/d3d'))
[IO.Directory]::CreateDirectory($stage) | Out-Null
$locator=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs=& $locator -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
$vc=(Get-ChildItem -LiteralPath (Join-Path $vs 'VC/Tools/MSVC') -Directory|Sort-Object Name -Descending|Select-Object -First 1).FullName
$sdk=Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10'
$ver=(Get-ChildItem -LiteralPath "$sdk/Include" -Directory|Where-Object {Test-Path "$sdk/bin/$($_.Name)/x64/fxc.exe"}|Sort-Object Name -Descending|Select-Object -First 1).Name
$fxc=Join-Path $sdk "bin/$ver/x64/fxc.exe"
$compiler=Join-Path $vc 'bin/Hostx64/x64/cl.exe'
$inc=@("/I$vc/include","/I$sdk/Include/$ver/ucrt","/I$sdk/Include/$ver/um","/I$sdk/Include/$ver/shared","/I$sdk/Include/$ver/winrt","/I$stage")
$lib=@("/LIBPATH:$vc/lib/x64","/LIBPATH:$sdk/Lib/$ver/ucrt/x64","/LIBPATH:$sdk/Lib/$ver/um/x64")
Push-Location -LiteralPath $stage
try {
    foreach($target in 'vs','ps') {
        & $fxc /nologo /O3 /Ges /T "${target}_5_0" /E $target /Vn "code_$target" /Fh "$target.h" "$PSScriptRoot/voxel.hlsl"
        if($LASTEXITCODE){throw "$target compilation failed"}
    }
    & $compiler /nologo /std:c++17 /LD /O2 /MT /EHsc /W4 /utf-8 /DUNICODE /D_UNICODE @inc "$PSScriptRoot/bridge.cpp" /link /Brepro /OPT:REF /OPT:ICF /OUT:world_d3d11.dll @lib user32.lib d3d11.lib d3d9.lib dxgi.lib dxguid.lib
    if($LASTEXITCODE){throw 'D3D bridge compilation failed'}
    Copy-Item -LiteralPath "$stage/world_d3d11.dll" -Destination "$PSScriptRoot/world_d3d11.dll.bin" -Force
    Get-FileHash "$PSScriptRoot/world_d3d11.dll.bin" -Algorithm SHA256 | Format-List Hash
} finally { Pop-Location }
