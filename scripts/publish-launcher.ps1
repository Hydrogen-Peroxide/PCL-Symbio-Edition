param(
    [Parameter(Mandatory)][string]$PublishDir,
    [Parameter(Mandatory)][string]$Configuration,
    [Parameter(Mandatory)][string]$Platform,
    [string]$Dotnet = 'dotnet',
    [switch]$LocalPackage
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../Plain Craft Launcher 2/Plain Craft Launcher 2.csproj'
$settings = @{
    PCL_WRITE_SECRET = '1'
    UseSharedCompilation = 'false'
    MSBUILDDISABLENODEREUSE = '1'
}
if ($LocalPackage) {
    # 本地分发包不继承当前终端中未审核的可选服务令牌。
    foreach ($name in 'PCL_CNB_TOKEN', 'PCL_SENTRY_DSN', 'PCL_TELEMETRY_KEY') { $settings[$name] = $null }
}

$previous = @{}
$sha = [Security.Cryptography.SHA256]::Create()
try {
    # 经典界面会另外启动 dotnet 子进程，顶层的 MSBuild 命令行参数不会自动传给它。
    foreach ($name in $settings.Keys) {
        $previous[$name] = [Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name, $settings[$name])
    }

    $expected = [ordered]@{}
    foreach ($key in 'MS_CLIENT_ID', 'CURSEFORGE_API_KEY', 'BEDROCK_RELEASE_CIK', 'BEDROCK_PREVIEW_CIK',
                      'GITHUB_SHA', 'SENTRY_DSN', 'TELEMETRY_KEY', 'CNB_TOKEN') {
        $value = [Environment]::GetEnvironmentVariable("PCL_$key")
        if ([string]::IsNullOrWhiteSpace($value)) { continue }
        # 与 EnvironmentInteropGenerator 一致，CIK 按二进制处理，其他配置按 UTF-8 处理。
        if ($key.EndsWith('_CIK')) {
            if ($value -notmatch '^(?:[0-9a-fA-F]{2}){48,}$') { throw "PCL_$key 格式无效" }
            $hex = $value.ToUpperInvariant()
        } else {
            $hex = [BitConverter]::ToString([Text.Encoding]::UTF8.GetBytes($value)).Replace('-', '')
        }
        $digest = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes("PCLSE_SECRET_V1|$key|$hex"))
        $expected[$key] = [BitConverter]::ToString($digest, 0, 8).Replace('-', '')
    }
    $previous['PclPublishFingerprint'] = $env:PclPublishFingerprint
    $env:PclPublishFingerprint = [BitConverter]::ToString($sha.ComputeHash(
        [Text.Encoding]::UTF8.GetBytes(($expected.Values -join '|')))).Replace('-', '')

    & $Dotnet publish $project "-p:Configuration=$Configuration" "-p:Platform=$Platform" `
        '-p:DeleteExistingFiles=true' '-o' $PublishDir '--no-self-contained' --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败，退出码 $LASTEXITCODE" }

    $exe = Join-Path $PublishDir 'Plain Craft Launcher 2.exe'
    $bytes = [IO.File]::ReadAllBytes($exe)
    # 程序集在单文件中的起始偏移可能是奇数，校验失败时不能继续生成可分发文件。
    $even = [Text.Encoding]::Unicode.GetString($bytes)
    $odd = $null
    foreach ($key in $expected.Keys) {
        if ($even.Contains($expected[$key])) { continue }
        if ($null -eq $odd) { $odd = [Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1) }
        if (!$odd.Contains($expected[$key])) { throw "构建配置校验失败，未写入 PCL_$key" }
    }
    Write-Host "构建配置校验通过，共 $($expected.Count) 项"
    & (Join-Path $PSScriptRoot 'pack-legacy-ui.ps1') -PublishDir $PublishDir
}
finally {
    $sha.Dispose()
    foreach ($name in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previous[$name])
    }
}
