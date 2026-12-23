# Run with PowerShell 7 and the .NET 10 SDK on Windows.
#requires -Version 7.0
$ErrorActionPreference='Stop'
Set-Location -LiteralPath $PSScriptRoot
$stage=Join-Path $PSScriptRoot ('bin/release-'+[guid]::NewGuid().ToString('N'))
$build=Join-Path $stage 'app'
$bundle=Join-Path $stage 'bundle'
$archive=Join-Path $stage 'Dahe-TakeRoom-win-x64.zip'
dotnet publish .\TakeRoom.csproj -c Release -r win-x64 --self-contained true -o $build
if($LASTEXITCODE){throw "Publish failed"}
New-Item -ItemType Directory -Path $bundle |Out-Null
foreach($file in @('快速上手.txt','ThirdPartyNotices.txt')){
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $bundle
}
Copy-Item -LiteralPath (Join-Path $build '大河录歌房.exe') -Destination $bundle
$assets=Get-Content -Raw -Encoding utf8 -LiteralPath .\obj\project.assets.json|ConvertFrom-Json -AsHashtable
$framework=$assets.project.frameworks.Values|Select-Object -First 1
function Copy-RuntimeNotice([string]$id,[string]$file,[string]$name) {
    $pack=$framework.downloadDependencies |Where-Object name -eq $id
    $version=$pack.version.Split(',')[0].TrimStart('[')
    foreach($path in $assets.packageFolders.Keys) {
        $src=Join-Path $path $id.ToLowerInvariant() $version $file
        if(Test-Path -LiteralPath $src) {
            Copy-Item -LiteralPath $src -Destination (Join-Path $bundle $name)
            return
        }
    }
    throw "Missing runtime notice $id/$file"
}
Copy-RuntimeNotice 'Microsoft.NETCore.App.Runtime.win-x64' 'LICENSE.TXT' 'DotNet-LICENSE.txt'
Copy-RuntimeNotice 'Microsoft.NETCore.App.Runtime.win-x64' 'THIRD-PARTY-NOTICES.TXT' 'DotNet-ThirdPartyNotices.txt'
Copy-RuntimeNotice 'Microsoft.WindowsDesktop.App.Runtime.win-x64' 'LICENSE' 'WindowsDesktop-LICENSE.txt'
[IO.Compression.ZipFile]::CreateFromDirectory($bundle,$archive,[IO.Compression.CompressionLevel]::Fastest,$false)
$hash=(Get-FileHash -Algorithm SHA256 -LiteralPath $archive).Hash.ToLowerInvariant()
Set-Content -LiteralPath ($archive+'.sha256') -Value ($hash+'  '+[IO.Path]::GetFileName($archive)) -Encoding ascii
dotnet run --project .\tests\Smoke.csproj -c Release -- $archive
if($LASTEXITCODE){throw "Smoke tests failed"}
Write-Output "SHA256 $hash"
Write-Output "Package $archive"
