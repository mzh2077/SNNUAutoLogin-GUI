param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\..\artifacts'),
    [switch]$PassThru,
    [switch]$StageOnly,
    # 复用已发布目录（由 build_release.ps1 传入），避免一次发版跑两遍 dotnet publish。
    [string]$SourcePublishDirectory = '',
    # 本机开启了 Smart App Control（WDAC 信誉策略）。策略按「文件内容哈希」判定，
    # 同一个文件名换内容照样被拦（0x800711C7），改名即可拿到全新哈希并正常放行。
    # 用 -AssemblySuffix v2 之类的后缀发布一份改名版，运行入口随之变成 xxxv2.exe。
    [string]$AssemblySuffix = ''
)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\..\Windows\SNNUAutoLogin.csproj'
[xml]$propsXml = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\..\Directory.Build.props') -Encoding UTF8 -Raw
$version = $propsXml.Project.PropertyGroup.SnnuVersion | Where-Object { $_ } | Select-Object -First 1
$assembly = 'SNNUAutoLogin'
if ($AssemblySuffix) { $assembly = "SNNUAutoLogin$AssemblySuffix" }
$name = if ($StageOnly) { "$assembly-InstallerPayload-win-x64" } else { "$assembly-Portable-$version-win-x64" }
$destination = [IO.Path]::GetFullPath($OutputDirectory)
# Unique staging avoids packaging stale files from an earlier publish.
$staging = Join-Path $destination ("staging-" + [Guid]::NewGuid().ToString('N'))
$publish = Join-Path $staging $name
New-Item -ItemType Directory -Path $publish -Force | Out-Null

if ($SourcePublishDirectory) {
    if (!(Test-Path -LiteralPath $SourcePublishDirectory)) {
        throw "SourcePublishDirectory not found: $SourcePublishDirectory"
    }
    Copy-Item -Path (Join-Path $SourcePublishDirectory '*') -Destination $publish -Recurse -Force
} else {
    $publishArgs = @($project, '-c', 'Release', '-r', 'win-x64', '-p:Platform=x64', '--self-contained', '-o', $publish)
    if ($AssemblySuffix) { $publishArgs += @("-p:AssemblyName=$assembly") }
    dotnet publish @publishArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Windows publish failed' }
}

$repo = Join-Path $PSScriptRoot '..\..'
# 安装包 payload 只携带许可文件，不打入 README 截图与其他平台说明，减小安装包体积；
# 便携包保留完整文档和截图，方便解压即看。
foreach ($rel in @('LICENSE', 'NOTICE')) {
    Copy-Item -LiteralPath (Join-Path $repo $rel) -Destination (Join-Path $publish $rel) -Force
}

if ($StageOnly) {
    [pscustomobject]@{ PublishDirectory = $publish; Version = $version }
    return
}

Copy-Item -LiteralPath (Join-Path $repo 'README.md') -Destination $publish -Force
foreach ($rel in @('Linux\README.md', 'Mac\README.md')) {
    $target = Join-Path $publish $rel
    New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $repo $rel) -Destination $target -Force
}
New-Item -ItemType Directory -Path (Join-Path $publish 'docs') -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $repo 'docs\screenshots') -Destination (Join-Path $publish 'docs') -Recurse -Force

$archive = Join-Path $destination "$name.zip"
Compress-Archive -LiteralPath $publish -DestinationPath $archive -Force
$hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText("$archive.sha256", "$hash  $name.zip`n")
Write-Host "Portable archive: $archive"
Write-Host "SHA256: $hash"
Write-Host "Run: $(Join-Path $publish "$assembly.exe")"
if ($PassThru) {
    [pscustomobject]@{ PublishDirectory = $publish; Archive = $archive; Version = $version; Assembly = $assembly }
}
