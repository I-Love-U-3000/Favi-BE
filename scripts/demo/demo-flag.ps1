param(
    [Parameter(Mandatory = $true)]
    [ValidateSet("on", "off")]
    [string]$State
)

$ErrorActionPreference = "Stop"
$sw = [System.Diagnostics.Stopwatch]::StartNew()

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$composeExe = "C:\Program Files\Rancher Desktop\resources\resources\win32\docker-cli-plugins\docker-compose.exe"
$dockerLocal = Join-Path $repoRoot ".docker-local"
if (-not (Test-Path $dockerLocal)) {
    New-Item -ItemType Directory -Path $dockerLocal | Out-Null
}
$env:DOCKER_CONFIG = $dockerLocal

Push-Location $repoRoot
try {
    if ($State -eq "on") {
        Write-Host "[demo-flag] Turning TasteFeed__Enabled ON..."
        & $composeExe -f docker-compose.yml -f .docker-local/flag-compose.yml up -d favi-api-1 favi-api-2
    }
    else {
        Write-Host "[demo-flag] Turning TasteFeed__Enabled OFF..."
        & $composeExe -f docker-compose.yml up -d favi-api-1 favi-api-2
    }
    if ($LASTEXITCODE -ne 0) {
        throw "docker-compose failed with exit code $LASTEXITCODE"
    }

    $targets = @("favi-api-1", "favi-api-2")
    $deadline = (Get-Date).AddSeconds(90)
    foreach ($c in $targets) {
        while ($true) {
            $status = (docker inspect --format "{{.State.Health.Status}}" $c 2>$null)
            if ($status -eq "healthy") {
                break
            }
            if ((Get-Date) -gt $deadline) {
                throw "Timeout waiting for $c to become healthy (last status: $status)"
            }
            Start-Sleep -Seconds 2
        }
    }

    foreach ($c in $targets) {
        $val = docker exec $c printenv TasteFeed__Enabled 2>$null
        if ([string]::IsNullOrWhiteSpace($val)) {
            $val = "<unset>"
        }
        Write-Host "[demo-flag] ${c}: TasteFeed__Enabled=$val"
    }

    $sw.Stop()
    Write-Host ("[demo-flag] Done in {0:N1}s" -f $sw.Elapsed.TotalSeconds)
}
finally {
    Pop-Location
}
