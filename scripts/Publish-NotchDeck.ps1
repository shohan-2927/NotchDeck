# Builds a NotchDeck release: the sensor service, the app, the installer, the portable zip and update.json, the files a GitHub
# release of https://github.com/shohan-2927/NotchDeck carries. The same steps as Publish-Release.ps1 (BrimDeck's), with
# NotchDeck's own identity: its installer id, name, publisher, data folder, instance lock, startup entry and app id, which
# must match src/BrimDeck.Core/Brand.cs. The program file is named NotchDeck.exe.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+(-(alpha|beta)\.\d+)?$')][string]$Version,
    [string]$ReleaseNotes,
    [string]$OutputDirectory = 'artifacts/notchdeck'
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot 'ReleaseNotes.ps1')
. (Join-Path $PSScriptRoot 'PortablePackage.ps1')
$name = 'NotchDeck'
Push-Location $projectRoot
try {
    if (!$ReleaseNotes) { $ReleaseNotes = "releases/$Version.md" }
    $notesPath = (Resolve-Path -LiteralPath $ReleaseNotes).Path
    $outputPath = [IO.Path]::GetFullPath($(if ([IO.Path]::IsPathRooted($OutputDirectory)) { $OutputDirectory } else { Join-Path $projectRoot $OutputDirectory }))
    $publishPath = Join-Path $projectRoot ".artifacts/notchdeck-build/$Version-$([Guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Force -Path $publishPath, $outputPath | Out-Null
    Get-ChildItem -LiteralPath $outputPath -File | Remove-Item
    # The sensor service is downloaded from the release when the user turns enhanced sensors on, and accepted only if it
    # matches the SHA-256 written into the app here (Native.SensorSetup).
    $sensorsPath = "$publishPath-sensors"
    dotnet publish src/BrimDeck.Sensors/BrimDeck.Sensors.csproj -c Release -r win-x64 --self-contained true -p:Version=$Version -p:PublishSingleFile=true -p:PublishTrimmed=true -p:EnableCompressionInSingleFile=true -o $sensorsPath
    if ($LASTEXITCODE -ne 0) { throw 'Sensor service publish failed.' }
    $sensors = Copy-Item -LiteralPath (Join-Path $sensorsPath 'BrimDeck.Sensors.exe') -Destination $outputPath -PassThru
    $sensorsSha256 = (Get-FileHash -LiteralPath $sensors.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    dotnet publish src/BrimDeck/BrimDeck.csproj -c Release -r win-x64 --self-contained true -p:Version=$Version -p:PublishSingleFile=false -p:SensorsSha256=$sensorsSha256 -o $publishPath
    if ($LASTEXITCODE -ne 0) { throw 'Application publish failed.' }
    # The program file takes NotchDeck's name; it still loads BrimDeck.dll, whose name is inside it.
    Rename-Item -LiteralPath (Join-Path $publishPath 'BrimDeck.exe') -NewName "$name.exe"
    $iscc = & (Join-Path $PSScriptRoot 'Get-InnoSetup.ps1')
    & $iscc -qp "-dAppVersion=$Version" "-dSourceDir=$publishPath" "-o$outputPath" `
        '-dAppId=E323E555-9BA0-443D-A858-2B622B4F4176' "-dAppName=$name" "-dMainExe=$name.exe" '-dDataDir={localappdata}\NotchDeck' `
        '-dMutexPrefix=NotchDeck.Instance.' '-dRunValue=NotchDeck' '-dAppUserModelId=NotchDeck.Desktop' `
        '-dPublisher=Shohan' '-dProjectURL=https://github.com/shohan-2927/NotchDeck' '-dCopyright=Copyright (C) MoFeng2223 (BrimDeck), Shohan (NotchDeck)' `
        installer/BrimDeck.iss
    if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
    $installer = Get-Item -LiteralPath (Join-Path $outputPath "$name-$Version-Setup.exe")
    $portable = New-PortablePackage -SourceDir $publishPath -Destination (Join-Path $outputPath "$name-$Version-Portable-x64.zip")
    # The app reads update.json from the latest release and checks the package against it before using it.
    $manifest = [ordered]@{
        version = $Version
        notes = Read-ReleaseNotes $notesPath
        file = $installer.Name
        size = $installer.Length
        sha256 = (Get-FileHash -LiteralPath $installer.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        portable = [ordered]@{
            file = $portable.Name
            size = $portable.Length
            sha256 = (Get-FileHash -LiteralPath $portable.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    }
    [IO.File]::WriteAllText((Join-Path $outputPath 'update.json'), ($manifest | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
    Get-ChildItem -LiteralPath $outputPath -File | Where-Object Name -ne 'SHA256SUMS.txt' | ForEach-Object {
        '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name
    } | Set-Content -LiteralPath (Join-Path $outputPath 'SHA256SUMS.txt') -Encoding utf8
    Write-Output "Release artifacts: $outputPath"
}
finally { Pop-Location }
