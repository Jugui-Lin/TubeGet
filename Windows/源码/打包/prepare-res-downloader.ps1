param(
    [Parameter(Mandatory = $true)][string]$ProgramDirectory,
    [string]$Archive,
    [string]$SevenZip,
    [string]$SevenZipArchive,
    [string]$SevenZipSourceArchive
)

$ErrorActionPreference = 'Stop'
$components = Join-Path (Resolve-Path -LiteralPath $ProgramDirectory).Path 'components'
$notices = Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'components'
$sevenZipRelease = 'https://github.com/ip7z/7zip/releases/download/26.06'
$resRelease = 'https://github.com/putyy/res-downloader/releases/download/4.0.0-beta.8'
$zipDir = Join-Path $components '7zip'
$resDir = Join-Path $components 'res-downloader'
$zipPayload = [ordered]@{
    '7z.exe' = 'DC0493429FE28136FCB177A0E77C9875CBB3B0BFF5F2F8EEBA4DF302E98CEF76'
    '7z.dll' = '500DB9EB17F3C21B729BA41DD02ECFE1823DA05028C7E4BA129084CC74CC364E'
}
$resPayload = @{
    'res-downloader.exe' = '7F76A5F28C1232387EB1B419A23BC9065DFE34FCF361B7EADF6B222620234E3C'
}
$srcName = '7z2606-src.tar.xz'
$srcHash = 'A4E374C8F864F51DF48C2CFD0E1413EC3B2EA030DEAE852D6A655402EBB61AC4'

function Test-FileDigest($Path, $Digest) {
    return (Test-Path -LiteralPath $Path -PathType Leaf) -and (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -eq $Digest
}

function Get-ReleaseAsset($File, $BaseUrl, $Name, $Digest) {
    if ($File) {
        $path = (Resolve-Path -LiteralPath $File).Path
    } else {
        $path = Join-Path $scratch.FullName $Name
        Invoke-WebRequest -UseBasicParsing -Uri "$BaseUrl/$Name" -OutFile $path
    }
    if (!(Test-FileDigest $path $Digest)) { throw "Unexpected release asset SHA-256 for $Name." }
    return $path
}

function Expand-ReleaseMembers($Extractor, $File, $Target, $Members) {
    $names = @($Members.Keys)
    & $Extractor e -y "-o$($scratch.FullName)" $File @names | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not extract $File." }
    foreach ($name in $names) {
        if (!(Test-FileDigest (Join-Path $scratch.FullName $name) $Members[$name])) { throw "Unexpected payload SHA-256 for $name." }
    }
    foreach ($name in $names) {
        Copy-Item -LiteralPath (Join-Path $scratch.FullName $name) -Destination (Join-Path $Target $name) -Force
    }
}

function Copy-ComponentNotices($Component, $Names) {
    foreach ($name in $Names) {
        $file = "$Component/$name"
        $original = (Resolve-Path -LiteralPath (Join-Path $notices $file)).Path
        $target = [IO.Path]::GetFullPath((Join-Path $components $file))
        if ($original -ne $target) { Copy-Item -LiteralPath $original -Destination $target -Force }
    }
}

New-Item -ItemType Directory -Path $zipDir,$resDir -Force | Out-Null
$scratch = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('TubeGet-component-' + [Guid]::NewGuid().ToString('N')))
try {
    $missing = @($zipPayload.Keys | Where-Object { !(Test-FileDigest (Join-Path $zipDir $_) $zipPayload[$_]) })
    if ($missing.Count -gt 0) {
        if (!$SevenZip) {
            $installed = Join-Path $env:ProgramFiles '7-Zip/7z.exe'
            $SevenZip = if (Test-Path -LiteralPath $installed -PathType Leaf) { $installed }
                else { (Get-Command '7z.exe' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source }
        }
        if (!$SevenZip) { throw 'Supply -SevenZip with the build machine path to 7z.exe to extract the pinned 7-Zip release.' }
        $zipAsset = Get-ReleaseAsset $SevenZipArchive $sevenZipRelease '7z2606-x64.exe' '9B697F65ECC2D9B0152F5EE96D72DDE522A7827690349D9307935DACF40F42EC'
        Expand-ReleaseMembers (Resolve-Path -LiteralPath $SevenZip).Path $zipAsset $zipDir $zipPayload
    }
    if (!(Test-FileDigest (Join-Path $zipDir $srcName) $srcHash)) {
        $src = Get-ReleaseAsset $SevenZipSourceArchive $sevenZipRelease $srcName $srcHash
        Copy-Item -LiteralPath $src -Destination (Join-Path $zipDir $srcName) -Force
    }
    $name = 'res-downloader.exe'
    if (!(Test-FileDigest (Join-Path $resDir $name) $resPayload[$name])) {
        $resAsset = Get-ReleaseAsset $Archive $resRelease 'res-downloader_4.0.0-beta.8_win_amd64.exe' '507F9577A873BF0DEE32D9E895E3069B143AFC2410CF62284DD94ACB79ABE75D'
        Expand-ReleaseMembers (Join-Path $zipDir '7z.exe') $resAsset $resDir $resPayload
    }
    Copy-ComponentNotices 'res-downloader' @('LICENSE','NOTICE')
    Copy-ComponentNotices '7zip' @('License.txt','copying.txt')
} finally {
    # Only explicitly named files are extracted into this newly created directory.
    Get-ChildItem -LiteralPath $scratch.FullName -File | Remove-Item -Force
    [IO.Directory]::Delete($scratch.FullName)
}
