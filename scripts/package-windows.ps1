[CmdletBinding()]
param(
    [string]$Version = "",
    [string]$OutputDir = "",
    [string]$AdlxSdkRoot = $env:ADLX_SDK_ROOT,
    [string]$PawnIoSetupPath = "",
    [switch]$SkipTests,
    [switch]$RequireAdlxSdk
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $RepoRoot "artifacts\release"
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$props = Get-Content (Join-Path $RepoRoot "Directory.Build.props") -Encoding UTF8
    $Version = [string]$props.Project.PropertyGroup.Version
}

$CleanVersion = $Version.Trim() -creplace '^[vV]', ''
$verMatch = [regex]::Match($CleanVersion, '\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-((?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z')
if (-not $verMatch.Success) {
    throw "Version '$CleanVersion' must be a valid SemVer version (e.g. 1.0.0 or 1.0.0-rc.1)."
}
foreach ($i in 1..3) {
    $part = 0
    if (-not [int]::TryParse($verMatch.Groups[$i].Value, [ref]$part) -or $part -gt 65534) {
        throw "Windows version components must be between 0 and 65534."
    }
}
$NumericVersion = "$($verMatch.Groups[1].Value).$($verMatch.Groups[2].Value).$($verMatch.Groups[3].Value).0"

$AdlxCache = Join-Path $RepoRoot "build\adlx-sdk\CMakeCache.txt"
if ([string]::IsNullOrWhiteSpace($AdlxSdkRoot)) {
    if ($RequireAdlxSdk) {
        throw "AMD ADLX SDK is required for this package. Set -AdlxSdkRoot or ADLX_SDK_ROOT."
    }

    if (Test-Path -LiteralPath $AdlxCache -PathType Leaf) {
        $SdkSetting = Select-String -LiteralPath $AdlxCache -Pattern '^ADLX_SDK_ROOT:[^=]+=(.+)$' | Select-Object -First 1
        if ($SdkSetting) {
            $CachedSdkRoot = $SdkSetting.Matches[0].Groups[1].Value
            if ([IO.Path]::IsPathRooted($CachedSdkRoot) -and
                (Test-Path -LiteralPath (Join-Path $CachedSdkRoot "ADLXHelper\Windows\Cpp\ADLXHelper.cpp") -PathType Leaf)) {
                $AdlxSdkRoot = $CachedSdkRoot
                Write-Host "Rebuilding the AMD ADLX shim with the SDK configured in build/adlx-sdk."
            }
        }
    }
}

$AdlxLicensePath = $null
if (-not [string]::IsNullOrWhiteSpace($AdlxSdkRoot)) {
    $AdlxSdkRoot = (Resolve-Path -LiteralPath $AdlxSdkRoot).Path
    foreach ($sdkFile in @("Include\ADLX.h", "ADLXHelper\Windows\Cpp\ADLXHelper.cpp", "Platform\Windows\WinAPIs.cpp")) {
        if (-not (Test-Path -LiteralPath (Join-Path $AdlxSdkRoot $sdkFile) -PathType Leaf)) {
            throw "AMD ADLX SDK is incomplete at '$AdlxSdkRoot'. Missing '$sdkFile'."
        }
    }
    $license = Join-Path (Split-Path -Parent $AdlxSdkRoot) "LICENSE"
    if (Test-Path -LiteralPath $license -PathType Leaf) {
        $AdlxLicensePath = $license
    } elseif ($RequireAdlxSdk) {
        throw "The AMD ADLX SDK LICENSE is required next to the SDK directory: '$license'."
    }
}

function Invoke-Checked {
    param(
        [string]$FilePath,
        [string[]]$Arguments
    )
    Write-Host "> $FilePath $($Arguments -join ' ')"
    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Command '$FilePath' exited with code $LASTEXITCODE."
    }
}

Write-Host "Packaging OpenPerf v$CleanVersion (win-x64)..."

$WorkParent = Join-Path $RepoRoot "build\release"
New-Item -ItemType Directory -Force -Path $WorkParent, $OutputDir | Out-Null
$WorkParent = (Resolve-Path -LiteralPath $WorkParent).Path
$OutputDir = (Resolve-Path -LiteralPath $OutputDir).Path
$PackageLock = [IO.File]::Open((Join-Path $WorkParent ".package.lock"), 'OpenOrCreate', 'ReadWrite', 'None')
$RunId = [guid]::NewGuid().ToString('N')
$WorkRoot = Join-Path $WorkParent $RunId
$PublishStage = Join-Path $OutputDir ".openperf-$RunId"
$DaemonStage = Join-Path $WorkRoot "stage-daemon"
$UiStage = Join-Path $WorkRoot "stage-ui"
$PayloadStage = Join-Path $WorkRoot "payload"
$InstallerStage = Join-Path $WorkRoot "stage-installer"
try {
    New-Item -ItemType Directory -Path $DaemonStage, $UiStage, $PayloadStage, $InstallerStage, $PublishStage | Out-Null
    # Optional tests before packaging
    if (-not $SkipTests) {
        Invoke-Checked dotnet @("test", (Join-Path $RepoRoot "tests\OpenPerf.Core.Tests\OpenPerf.Core.Tests.csproj"), "-c", "Release")
        Invoke-Checked dotnet @("run", "--project", (Join-Path $RepoRoot "build\verify\CoreCheck\CoreCheck.csproj"), "-c", "Release")
    }

    # Build or locate AdlxShim.dll
    $AdlxShimPath = $null
    $ExistingFallbackShim = Join-Path $RepoRoot "build\adlx-fallback\Release\AdlxShim.dll"
    if (-not [string]::IsNullOrWhiteSpace($AdlxSdkRoot)) {
        $AdlxBuild = Join-Path $WorkRoot "adlx-sdk"
        Invoke-Checked cmake @("-S", (Join-Path $RepoRoot "native\AdlxShim"), "-B", $AdlxBuild, "-A", "x64", "-DADLX_SDK_ROOT=$AdlxSdkRoot")
        Invoke-Checked cmake @("--build", $AdlxBuild, "--config", "Release")
        $AdlxShimPath = (Resolve-Path -LiteralPath (Join-Path $AdlxBuild "Release\AdlxShim.dll")).Path
    } else {
        Write-Warning "AMD ADLX SDK not found. This package will not provide Radeon power readings. Pass -AdlxSdkRoot to include AMD telemetry."
        if (Get-Command cmake -ErrorAction SilentlyContinue) {
            $AdlxFallbackBuild = Join-Path $WorkRoot "adlx-fallback"
            Invoke-Checked cmake @("-S", (Join-Path $RepoRoot "native\AdlxShim"), "-B", $AdlxFallbackBuild, "-A", "x64")
            Invoke-Checked cmake @("--build", $AdlxFallbackBuild, "--config", "Release")
            $AdlxShimPath = (Resolve-Path -LiteralPath (Join-Path $AdlxFallbackBuild "Release\AdlxShim.dll")).Path
        } elseif (Test-Path -LiteralPath $ExistingFallbackShim -PathType Leaf) {
            $AdlxShimPath = $ExistingFallbackShim
        }
    }

    $VersionProps = @(
        "-p:Version=$CleanVersion",
        "-p:InformationalVersion=$CleanVersion",
        "-p:IncludeSourceRevisionInInformationalVersion=false",
        "-p:AssemblyVersion=$NumericVersion",
        "-p:FileVersion=$NumericVersion"
    )

    # Publish NativeAOT Daemon
    $DaemonArgs = @(
        "publish", (Join-Path $RepoRoot "src\OpenPerf.Daemon\OpenPerf.Daemon.csproj"),
        "-c", "Release",
        "-r", "win-x64",
        "-p:DebugType=none",
        "-p:AdlxShimPath=$AdlxShimPath",
        "-o", $DaemonStage
    ) + $VersionProps
    Invoke-Checked dotnet $DaemonArgs

    # Publish Self-Contained SingleFile Avalonia UI
    $UiArgs = @(
        "publish", (Join-Path $RepoRoot "src\OpenPerf.UI\OpenPerf.UI.csproj"),
        "-c", "Release",
        "-r", "win-x64",
        "--self-contained",
        "-p:PublishSingleFile=true",
        "-p:DebugType=none",
        "-o", $UiStage
    ) + $VersionProps
    Invoke-Checked dotnet $UiArgs

    # Assemble clean runtime payload without debug symbols (*.pdb)
    function Copy-WithoutPdb {
        param([string]$SourceDir, [string]$DestDir)
        $SourceRoot = (Resolve-Path -LiteralPath $SourceDir).Path.TrimEnd('\')
        Get-ChildItem -LiteralPath $SourceRoot -Recurse -File | Where-Object {
            $_.Extension -ne ".pdb"
        } | ForEach-Object {
            $rel = $_.FullName.Substring($SourceRoot.Length + 1)
            $target = Join-Path $DestDir $rel
            $parent = Split-Path -Parent $target
            if (-not (Test-Path -LiteralPath $parent)) {
                New-Item -ItemType Directory -Force -Path $parent | Out-Null
            }
            Copy-Item -LiteralPath $_.FullName -Destination $target -Force
        }
    }

    Copy-WithoutPdb -SourceDir $DaemonStage -DestDir $PayloadStage
    Copy-WithoutPdb -SourceDir $UiStage -DestDir $PayloadStage

    if ($RequireAdlxSdk) {
        $payloadShim = Join-Path $PayloadStage "AdlxShim.dll"
        $expectedHash = (Get-FileHash -LiteralPath $AdlxShimPath -Algorithm SHA256).Hash
        if (-not (Test-Path -LiteralPath $payloadShim -PathType Leaf) -or
            (Get-FileHash -LiteralPath $payloadShim -Algorithm SHA256).Hash -cne $expectedHash) {
            throw "The package payload is missing the freshly built AMD ADLX shim."
        }

        Write-Host "Verified full ADLX shim in the shared package payload (SHA256 $expectedHash)."
    }
    if ($AdlxLicensePath) {
        Copy-Item -LiteralPath $AdlxLicensePath -Destination (Join-Path $PayloadStage "LICENSE.ADLX.txt")
    }

    # Optional offline PawnIO driver installer
    if ([string]::IsNullOrWhiteSpace($PawnIoSetupPath)) {
        $DefaultOfflineDriver = Join-Path $RepoRoot "drivers\PawnIO_setup.exe"
        if (Test-Path $DefaultOfflineDriver) {
            $PawnIoSetupPath = $DefaultOfflineDriver
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($PawnIoSetupPath) -and (Test-Path $PawnIoSetupPath)) {
        $DriverDest = Join-Path $PayloadStage "drivers"
        New-Item -ItemType Directory -Force -Path $DriverDest | Out-Null
        Copy-Item -Path $PawnIoSetupPath -Destination (Join-Path $DriverDest "PawnIO_setup.exe") -Force
    }

    $PortableZip = Join-Path $PublishStage "OpenPerf-v$CleanVersion-win-x64-portable.zip"
    $SetupExe = Join-Path $PublishStage "OpenPerf-v$CleanVersion-win-x64-setup.exe"
    $InstallerPayload = Join-Path $WorkRoot "payload.tar.br"
    $InstallerUninstaller = Join-Path $WorkRoot "uninstaller.exe.br"

    $InstallerArgs = @(
        "publish", (Join-Path $RepoRoot "src\OpenPerf.Installer\OpenPerf.Installer.csproj"),
        "-c", "Release",
        "-r", "win-x64",
        "-p:DebugType=none"
    ) + $VersionProps
    $UninstallerStage = Join-Path $WorkRoot "stage-uninstaller"
    $UninstallerExe = Join-Path $UninstallerStage "OpenPerf.Installer.exe"
    Invoke-Checked dotnet ($InstallerArgs + @("-o", $UninstallerStage))
    Invoke-Checked dotnet @("run", "--project", (Join-Path $RepoRoot "scripts\OpenPerf.PackagePayload\OpenPerf.PackagePayload.csproj"),
        "-c", "Release", "--", $PayloadStage, $PortableZip, $InstallerPayload, $UninstallerExe, $InstallerUninstaller)
    Invoke-Checked dotnet ($InstallerArgs + @(
        "-p:InstallerPayloadPath=$InstallerPayload",
        "-p:InstallerUninstallerPath=$InstallerUninstaller",
        "-o", $InstallerStage
    ))

    Copy-Item -LiteralPath (Join-Path $InstallerStage "OpenPerf.Installer.exe") -Destination $SetupExe
    $ChecksumsPath = Join-Path $PublishStage "SHA256SUMS.txt"
    $HashLines = @($SetupExe, $PortableZip) | ForEach-Object {
        $h = (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash.ToLowerInvariant()
        "$h  $([System.IO.Path]::GetFileName($_))"
    }
    [System.IO.File]::WriteAllLines($ChecksumsPath, $HashLines, [System.Text.UTF8Encoding]::new($false))
    $PublishedPaths = @($SetupExe, $PortableZip, $ChecksumsPath) | ForEach-Object {
        Join-Path $OutputDir ([IO.Path]::GetFileName($_))
    }
    [IO.File]::Delete($PublishedPaths[2])
    foreach ($StagedArtifact in @($SetupExe, $PortableZip, $ChecksumsPath)) {
        $PublishedArtifact = Join-Path $OutputDir ([IO.Path]::GetFileName($StagedArtifact))
        if ([IO.File]::Exists($PublishedArtifact)) {
            [IO.File]::Replace($StagedArtifact, $PublishedArtifact, [NullString]::Value)
        } else {
            [IO.File]::Move($StagedArtifact, $PublishedArtifact)
        }
    }

    Write-Host ""
    Write-Host "Release artifacts written to: $OutputDir"
    Get-Item -LiteralPath $PublishedPaths |
        Select-Object Name, @{Name='SizeMB';Expression={[math]::Round($_.Length / 1MB, 2)}} | Format-Table -AutoSize
}
finally {
    try {
        foreach ($Stage in @($WorkRoot, $PublishStage)) {
            if (Test-Path -LiteralPath $Stage -PathType Container) {
                Remove-Item -LiteralPath $Stage -Recurse -Force
            }
        }
    }
    finally {
        $PackageLock.Dispose()
    }
}
