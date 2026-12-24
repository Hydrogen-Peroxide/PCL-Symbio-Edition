param([Parameter(Mandatory)][string]$PublishDir)
$ErrorActionPreference = 'Stop'
$PublishDir = (Resolve-Path -LiteralPath $PublishDir).Path
$built = Join-Path $PublishDir 'Plain Craft Launcher 2.exe'
if (-not (Test-Path -LiteralPath $built -PathType Leaf)) { throw "没有找到主程序：$built" }
$legacyBuilt = Join-Path $PublishDir 'PCL-Symbio-Legacy.dll'
if (-not (Test-Path $legacyBuilt)) { throw "没有找到旧版界面产物：$legacyBuilt" }

# 把旧版界面 DLL 放进主 exe 尾部，运行时由宿主按尾标记提取到临时目录。
$legacyPayload = [System.IO.File]::ReadAllBytes($legacyBuilt)
$legacyMarker = [System.Text.Encoding]::ASCII.GetBytes('PCLSE_LEGACY_DLL_V2')
$appendStream = [System.IO.File]::Open($built, [System.IO.FileMode]::Append, [System.IO.FileAccess]::Write, [System.IO.FileShare]::Read)
try {
    $start = $appendStream.Position
    $appendStream.Write([BitConverter]::GetBytes([int64]$legacyPayload.Length), 0, 8)
    $gzip = [IO.Compression.GZipStream]::new($appendStream, [IO.Compression.CompressionLevel]::Optimal, $true)
    try {
        $gzip.Write($legacyPayload, 0, $legacyPayload.Length)
    }
    finally {
        $gzip.Dispose()
    }
    $packedLength = $appendStream.Position - $start
    $appendStream.Write($legacyMarker, 0, $legacyMarker.Length)
    $lengthBytes = [BitConverter]::GetBytes([int64]$packedLength)
    $appendStream.Write($lengthBytes, 0, $lengthBytes.Length)
}
finally {
    $appendStream.Dispose()
}
Remove-Item -LiteralPath $legacyBuilt
