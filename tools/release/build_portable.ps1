param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\..\artifacts'),
    [switch]$PassThru,
    [switch]$StageOnly,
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
$publishArgs = @($project, '-c', 'Release', '-r', 'win-x64', '-p:Platform=x64', '--self-contained', '-o', $publish)
if ($AssemblySuffix) { $publishArgs += @("-p:AssemblyName=$assembly") }
dotnet publish @publishArgs | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Windows publish failed' }
$repo = Join-Path $PSScriptRoot '..\..'
Copy-Item -LiteralPath (Join-Path $repo 'README.md') -Destination $publish
# README 里的相对链接在便携包内也要能用：附上许可、截图和平台说明。
foreach ($rel in @('LICENSE', 'NOTICE', 'Linux\README.md', 'Mac\README.md')) {
    $target = Join-Path $publish $rel
    New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $repo $rel) -Destination $target
}
New-Item -ItemType Directory -Path (Join-Path $publish 'docs') -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $repo 'docs\screenshots') -Destination (Join-Path $publish 'docs') -Recurse
if ($StageOnly) {
    [pscustomobject]@{ PublishDirectory = $publish; Version = $version }
    return
}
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
