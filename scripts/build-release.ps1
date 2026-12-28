[CmdletBinding()]
param(
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $RepoRoot

function Get-PropsValue([string]$Name, [string]$Default) {
    $propsPath = Join-Path $RepoRoot "Directory.Build.props"
    if (Test-Path $propsPath) {
        [xml]$xml = Get-Content $propsPath -Raw
        $node = $xml.Project.PropertyGroup.$Name | Where-Object { $_ } | Select-Object -First 1
        if ($node) { return $node.Trim() }
    }
    return $Default
}

try {
    $AppVersion = Get-PropsValue "AppVersion" "2.4.1"
    $EarWebCommit = Get-PropsValue "EarWebCommit" "108c85457722f10475873f84425964cc0414bd1f"

    $EarWebDir = Join-Path $RepoRoot "ear-web"
    $EarWebIndex = Join-Path $EarWebDir "res\index.html"
    if (-not (Test-Path $EarWebIndex)) {
        Write-Host "==> Fetching upstream radiance-project/ear-web ($EarWebCommit) assets..." -ForegroundColor Cyan
        New-Item -ItemType Directory -Force -Path $EarWebDir | Out-Null
        git init $EarWebDir | Out-Null
        git -C $EarWebDir remote add origin https://github.com/radiance-project/ear-web.git
        git -C $EarWebDir fetch --depth 1 origin $EarWebCommit
        if ($LASTEXITCODE -ne 0) { throw "Failed to fetch radiance-project/ear-web at $EarWebCommit" }
        git -C $EarWebDir checkout FETCH_HEAD
        if ($LASTEXITCODE -ne 0) { throw "Failed to checkout radiance-project/ear-web at $EarWebCommit" }
    }

    if (-not $SkipTests) {
        Write-Host "==> Running unit test suite (Release)..." -ForegroundColor Cyan
        dotnet test "src\EarPC.slnx" -c Release --nologo
        if ($LASTEXITCODE -ne 0) { throw "dotnet test failed with exit code $LASTEXITCODE" }
    }

    $DistDir = Join-Path $RepoRoot "dist\windows"
    New-Item -ItemType Directory -Force -Path $DistDir | Out-Null

    $ExeOut = Join-Path $DistDir "NothingXDesktop-win-x64.exe"
    $RunningLock = Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $ExeOut }
    if ($RunningLock) {
        throw "Cannot overwrite '$ExeOut' while it is running (PID $($RunningLock.Id)). Quit it from the System Tray and re-run."
    }

    $StageDir = Join-Path $DistDir "stage"
    if (Test-Path $StageDir) {
        Remove-Item -Recurse -Force $StageDir
    }

    Write-Host "==> Publishing NothingXDesktop-win-x64.exe (v$AppVersion)..." -ForegroundColor Cyan
    dotnet publish "src\EarPC.App\EarPC.App.csproj" `
        -c Release `
        -r win-x64 `
        --no-self-contained `
        -p:PortableBuild=true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $StageDir
    if ($LASTEXITCODE -ne 0) { throw "Windows publish failed with exit code $LASTEXITCODE" }

    Copy-Item (Join-Path $StageDir "NothingEarPC.exe") $ExeOut -Force

    # Optional Authenticode code signing (enabled when EARPC_CERT_PFX is set).
    if (-not [string]::IsNullOrWhiteSpace($env:EARPC_CERT_PFX) -and (Test-Path $env:EARPC_CERT_PFX)) {
        $signtool = Get-Command signtool -ErrorAction SilentlyContinue
        if ($signtool) {
            $tsUrl = if ([string]::IsNullOrWhiteSpace($env:EARPC_TIMESTAMP_URL)) { "http://timestamp.digicert.com" } else { $env:EARPC_TIMESTAMP_URL }
            Write-Host "==> Signing Windows deliverable with Authenticode..." -ForegroundColor Cyan
            $signArgs = @("sign", "/fd", "SHA256", "/f", $env:EARPC_CERT_PFX, "/tr", $tsUrl, "/td", "SHA256")
            if (-not [string]::IsNullOrEmpty($env:EARPC_CERT_PASSWORD)) {
                $signArgs += @("/p", $env:EARPC_CERT_PASSWORD)
            }
            $signArgs += $ExeOut
            & $signtool.Source @signArgs
            if ($LASTEXITCODE -ne 0) { throw "signtool failed with exit code $LASTEXITCODE" }
        }
        else {
            Write-Host "==> EARPC_CERT_PFX set, but signtool.exe was not found in PATH; skipping signing." -ForegroundColor Yellow
        }
    }

    Remove-Item -Recurse -Force $StageDir

    $Artifact = Get-Item $ExeOut
    $Hash = (Get-FileHash -Path $Artifact.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    [System.IO.File]::WriteAllText((Join-Path $DistDir "SHA256SUMS.txt"), "$Hash  $($Artifact.Name)`n", [System.Text.Encoding]::ASCII)

    Write-Host "==> Release build complete:" -ForegroundColor Green
    $Artifact | Format-Table Name, Length
}
finally {
    Pop-Location
}
