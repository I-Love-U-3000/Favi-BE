$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path (Split-Path $PSScriptRoot)
Set-Location $root
$env:DOCKER_CONFIG = Join-Path $root '.docker-local'
New-Item -ItemType Directory -Force $env:DOCKER_CONFIG | Out-Null
$exclude = (git rev-parse --git-path info/exclude).Trim()
if (!(Select-String -LiteralPath $exclude -SimpleMatch '.docker-local/' -Quiet)) {
    Add-Content -LiteralPath $exclude -Value "`n.docker-local/"
}
$compose = 'C:\Program Files\Rancher Desktop\resources\resources\win32\docker-cli-plugins\docker-compose.exe'
$results = Join-Path $root 'evaluation/results'
New-Item -ItemType Directory -Force $results | Out-Null

function Invoke-Bounded([string]$File, [string[]]$Arguments, [int]$Seconds = 180) {
    $info = [System.Diagnostics.ProcessStartInfo]::new($File)
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    # Windows command-line quoting, including backslashes before quotes/end quotes.
    $info.Arguments = ($Arguments | ForEach-Object {
        '"' + [regex]::Replace([regex]::Replace($_, '(\\*)"', '$1$1\"'), '(\\+)$', '$1$1') + '"'
    }) -join ' '
    $process = [System.Diagnostics.Process]::Start($info)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    if (!$process.WaitForExit($Seconds * 1000)) {
        $process.Kill()
        throw "$File timed out after ${Seconds}s"
    }
    $output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
    if ($process.ExitCode -ne 0) { throw "$File failed (exit $($process.ExitCode)): $output" }
    return $output
}


function Set-FeedFlag([bool]$Enabled) {
    $arguments = @('-f', 'docker-compose.yml')
    if ($Enabled) { $arguments += @('-f', '.docker-local/flag-compose.yml') }
    Invoke-Bounded $compose ($arguments + @('up', '-d', '--no-build', '--wait', '--wait-timeout', '240')) 270 | Out-Null
    foreach ($api in @('favi-api-1', 'favi-api-2')) {
        $value = Invoke-Bounded docker @('exec', $api, 'sh', '-c', 'printenv TasteFeed__Enabled || true') 15
        if ($Enabled -and $value.Trim() -ne 'true') { throw "E21: $api flag is not true" }
        if (!$Enabled -and $value.Trim() -eq 'true') { throw "$api flag remains enabled" }
    }
    # Refresh NGINX upstream DNS after Compose recreates the API containers.
    Invoke-Bounded docker @('exec', 'favi-gateway', 'nginx', '-s', 'reload') 15 | Out-Null
}

function Percentile($Values, [double]$P) {
    $sorted = @($Values | Sort-Object)
    if (!$sorted.Count) { throw 'No taste_feed_scoring_ms samples; cannot report scoring performance.' }
    $index = ($sorted.Count - 1) * $P
    $low = [int][Math]::Floor($index)
    $high = [int][Math]::Ceiling($index)
    return $sorted[$low] + ($sorted[$high] - $sorted[$low]) * ($index - $low)
}

$rows = @()
if ([Math]::Abs((Percentile @(1, 2, 3, 4, 5) 0.95) - 4.8) -gt 1e-9) { throw 'Percentile self-check failed' }
$scoring = @()
try {
    # Read the existing seed credential without printing or persisting its value.
    $source = Get-Content Favi-BE/load_test_feed.js -Raw
    $env:SEED_PASSWORD = [regex]::Match($source, "password:\s*'([^']+)'").Groups[1].Value
    if (!$env:SEED_PASSWORD) { throw 'Seed password missing in load_test_feed.js' }
    Invoke-Bounded docker @('pull', 'grafana/k6:1.6.1') 180 | Out-Null
    foreach ($flag in @('on', 'off')) {
        Set-FeedFlag ($flag -eq 'on')
        foreach ($run in 1..3) {
            Write-Host "C31 flag=$flag run=$run (10 VU, warmup 10s, measurement 60s)"
            $since = [DateTime]::UtcNow.ToString('o')
            $name = "c31-k6-$flag-$run"
            try {
                Invoke-Bounded docker @('run', '--rm', '-i', '--name', $name,
                    '-e', 'SEED_PASSWORD', '-v', "${root}:/work", 'grafana/k6:1.6.1',
                    'run', '--quiet', '--summary-export', "/work/evaluation/results/k6_feed_${flag}_${run}.json",
                    '/work/evaluation/k6/feed_flag.js') 300 | Out-Null
            } finally {
                $summaryPath = "$results/k6_feed_${flag}_${run}.json"
                if (Test-Path $summaryPath) {
                    $safeSummary = Get-Content $summaryPath -Raw | ConvertFrom-Json
                    $safeSummary.PSObject.Properties.Remove('setup_data')
                    $safeSummary | ConvertTo-Json -Depth 100 | Set-Content $summaryPath
                }
                # A timed-out Docker client must not leave its load container running.
                # --rm already removed successful containers; remove only leftovers.
                $leftover = Invoke-Bounded docker @('ps', '-aq', '--filter', "name=^/$name`$") 15
                if ($leftover.Trim()) { Invoke-Bounded docker @('rm', '-f', $name) 15 | Out-Null }
            }
            $summary = Get-Content "$results/k6_feed_${flag}_${run}.json" -Raw | ConvertFrom-Json
            $metrics = $summary.metrics
            $rows += [pscustomobject]@{ flag=$flag; run=$run; p50=$metrics.feed_ms.med;
                p95=$metrics.feed_ms.'p(95)'; p99=$metrics.feed_ms.'p(99)';
                err_rate=$metrics.feed_errors.value; rps=($metrics.feed_requests.count / 60.0) }
            if ($flag -eq 'on') {
                $samples = @()
                foreach ($api in @('favi-api-1', 'favi-api-2')) {
                    $logs = Invoke-Bounded docker @('logs', $api, '--since', $since) 30
                    foreach ($match in [regex]::Matches($logs, 'taste_feed_scoring_ms\s+([0-9]+(?:\.[0-9]+)?)')) {
                        $samples += [double]::Parse($match.Groups[1].Value, [Globalization.CultureInfo]::InvariantCulture)
                    }
                }
                $scoring += [pscustomobject]@{ flag=$flag; run=$run; count=$samples.Count;
                    p50=(Percentile $samples 0.5); p95=(Percentile $samples 0.95); max=($samples | Measure-Object -Maximum).Maximum }
            }
            $rows | Export-Csv "$results/k6_feed.csv" -NoTypeInformation
            $scoring | Export-Csv "$results/scoring_ms.csv" -NoTypeInformation
        }
    }
    if ($rows.Count -ne 6 -or @($rows | Where-Object err_rate -GE 0.01).Count) { throw 'C31 acceptance gate failed' }
} finally {
    Remove-Item Env:SEED_PASSWORD -ErrorAction SilentlyContinue
    Set-FeedFlag $true
    Write-Host 'E21 verified: TasteFeed__Enabled=true on both replicas; stack left running.'
}
$rows | Format-Table
$scoring | Format-Table
