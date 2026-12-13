$ErrorActionPreference = "Stop"
$sw = [System.Diagnostics.Stopwatch]::StartNew()

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$composeExe = "C:\Program Files\Rancher Desktop\resources\resources\win32\docker-cli-plugins\docker-compose.exe"
$dockerLocal = Join-Path $repoRoot ".docker-local"
if (-not (Test-Path $dockerLocal)) {
    New-Item -ItemType Directory -Path $dockerLocal | Out-Null
}
$env:DOCKER_CONFIG = $dockerLocal

$results = New-Object System.Collections.Generic.List[PSObject]
function Add-StepResult([string]$Step, [string]$Status, [string]$Detail) {
    $results.Add([PSCustomObject]@{ Step = $Step; Status = $Status; Detail = $Detail })
}

$hasFailure = $false

# 1. Check required containers are healthy
$requiredContainers = @("favi-api-1", "favi-api-2", "favi-gateway", "favi-postgres", "favi-qdrant", "favi-vector-api")
$unhealthy = @()
$prevEap = $ErrorActionPreference
$ErrorActionPreference = "Continue"
foreach ($c in $requiredContainers) {
    $status = (docker inspect --format "{{.State.Health.Status}}" $c 2>$null)
    if ($LASTEXITCODE -ne 0 -or $status -ne "healthy") {
        $unhealthy += "${c}($status)"
    }
}
$ErrorActionPreference = $prevEap
if ($unhealthy.Count -gt 0) {
    Add-StepResult "1. Containers healthy" "FAIL" ("Unhealthy/missing: " + ($unhealthy -join ", "))
    $hasFailure = $true
}
else {
    Add-StepResult "1. Containers healthy" "PASS" "All 6 containers healthy"
}

# 2. Ensure TasteFeed__Enabled=true
if (-not $hasFailure) {
    $flagVal = (docker exec favi-api-1 printenv TasteFeed__Enabled 2>$null)
    if ($flagVal -ne "true") {
        Write-Host "[demo-reset] TasteFeed__Enabled is '$flagVal', enabling via flag-compose.yml..."
        Push-Location $repoRoot
        try {
            & $composeExe -f docker-compose.yml -f .docker-local/flag-compose.yml up -d favi-api-1 favi-api-2
            if ($LASTEXITCODE -ne 0) {
                throw "docker-compose failed with exit code $LASTEXITCODE"
            }
            $deadline = (Get-Date).AddSeconds(90)
            foreach ($c in @("favi-api-1", "favi-api-2")) {
                while ($true) {
                    $st = (docker inspect --format "{{.State.Health.Status}}" $c 2>$null)
                    if ($st -eq "healthy") { break }
                    if ((Get-Date) -gt $deadline) { throw "Timeout waiting for $c healthy" }
                    Start-Sleep -Seconds 2
                }
            }
        }
        finally {
            Pop-Location
        }
        $flagVal = (docker exec favi-api-1 printenv TasteFeed__Enabled 2>$null)
    }
    if ($flagVal -eq "true") {
        Add-StepResult "2. TasteFeed flag" "PASS" "TasteFeed__Enabled=true"
    }
    else {
        Add-StepResult "2. TasteFeed flag" "FAIL" "TasteFeed__Enabled=$flagVal"
        $hasFailure = $true
    }
}
else {
    Add-StepResult "2. TasteFeed flag" "FAIL" "Skipped due to unhealthy containers"
}

# 3. Create new demo account (1 auth request: register)
$token = $null
$username = $null
if (-not $hasFailure) {
    $chars = "abcdefghijklmnopqrstuvwxyz0123456789"
    $randSuffix = -join (1..4 | ForEach-Object { $chars[(Get-Random -Maximum $chars.Length)] })
    $username = "demo$randSuffix"
    $pwRand = -join (1..10 | ForEach-Object { $chars[(Get-Random -Maximum $chars.Length)] })
    $password = "Demo!$pwRand"
    $email = "$username@demo.local"

    $accountFile = Join-Path $dockerLocal "demo-account.txt"
    @(
        "username=$username"
        "password=$password"
        "email=$email"
    ) | Set-Content -Path $accountFile -Encoding UTF8

    $regBody = @{
        email = $email
        password = $password
        username = $username
        displayName = "Demo $randSuffix"
    } | ConvertTo-Json

    try {
        $regResp = Invoke-RestMethod -Uri "http://localhost:5000/api/auth/register" -Method Post -ContentType "application/json" -Body $regBody
        $token = $regResp.accessToken
        if ([string]::IsNullOrWhiteSpace($token)) {
            throw "Empty accessToken from register"
        }
        Add-StepResult "3. Demo account" "PASS" "Registered $username (saved to .docker-local/demo-account.txt)"
    }
    catch {
        Add-StepResult "3. Demo account" "FAIL" $_.Exception.Message
        $hasFailure = $true
    }
}
else {
    Add-StepResult "3. Demo account" "FAIL" "Skipped"
}

# 4. Check onboarding-grid and semantic search
$planLines = New-Object System.Collections.Generic.List[string]
if (-not $hasFailure) {
    $headers = @{ Authorization = "Bearer $token" }
    try {
        $gridResp = Invoke-RestMethod -Uri "http://localhost:5000/api/taste/onboarding-grid" -Method Get -Headers $headers
        $tiles = @()
        if ($gridResp -is [System.Array]) {
            $tiles = $gridResp
        }
        elseif ($null -ne $gridResp.items) {
            $tiles = $gridResp.items
        }
        elseif ($null -ne $gridResp.tiles) {
            $tiles = $gridResp.tiles
        }
        elseif ($null -ne $gridResp.data) {
            $tiles = $gridResp.data
        }

        Write-Host "[demo-reset] Onboarding grid tiles: $($tiles.Count)"
        $catIndices = New-Object System.Collections.Generic.List[int]
        $coffeeIndices = New-Object System.Collections.Generic.List[int]
        $topicBuckets = @{}

        for ($i = 0; $i -lt $tiles.Count; $i++) {
            $t = $tiles[$i]
            $tagText = ""
            if ($null -ne $t.tags) { $tagText = ($t.tags -join ", ") }
            elseif ($null -ne $t.tag) { $tagText = "$($t.tag)" }
            $capText = ""
            if ($null -ne $t.caption) { $capText = "$($t.caption)" }
            $combined = "$tagText $capText".ToLowerInvariant()

            Write-Host ("  [{0}] postId={1} tags=[{2}] caption={3}" -f ($i + 1), $t.postId, $tagText, $capText)

            if ($combined -match "cat|mèo|kitten|feline") { $catIndices.Add($i + 1) }
            if ($combined -match "coffee|cà phê|cafe|espresso|latte") { $coffeeIndices.Add($i + 1) }

            $firstTag = ($tagText -split ",")[0].Trim()
            if (-not [string]::IsNullOrWhiteSpace($firstTag)) {
                if (-not $topicBuckets.ContainsKey($firstTag)) {
                    $topicBuckets[$firstTag] = New-Object System.Collections.Generic.List[int]
                }
                $topicBuckets[$firstTag].Add($i + 1)
            }
        }

        # Semantic search: "neon city night" and "mountain"
        $neonBody = @{ query = "neon city night"; page = 1; pageSize = 20 } | ConvertTo-Json
        $neonResp = Invoke-RestMethod -Uri "http://localhost:5000/api/search/semantic" -Method Post -Headers $headers -ContentType "application/json" -Body $neonBody
        $neonCount = @($neonResp.posts).Count
        if ($neonCount -eq 0 -and $null -ne $neonResp.data) { $neonCount = @($neonResp.data).Count }

        $mtnBody = @{ query = "mountain"; page = 1; pageSize = 20 } | ConvertTo-Json
        $mtnResp = Invoke-RestMethod -Uri "http://localhost:5000/api/search/semantic" -Method Post -Headers $headers -ContentType "application/json" -Body $mtnBody
        $mtnPosts = @($mtnResp.posts)
        if ($mtnPosts.Count -eq 0 -and $null -ne $mtnResp.data) { $mtnPosts = @($mtnResp.data) }
        $mtnCount = $mtnPosts.Count

        $topic1Name = "mèo/cat"
        $topic2Name = "cà phê/coffee"
        $selected1 = @($catIndices | Select-Object -First 3)
        $selected2 = @($coffeeIndices | Select-Object -First 3)

        if ($selected1.Count -eq 0 -or $selected2.Count -eq 0) {
            # Compute cosine similarity with mountain posts via Qdrant embeddings so Like(mountain) creates a NEW cluster (cos < 0.55)
            $allTileIds = @($tiles | ForEach-Object { $_.postId })
            $allMtnIds = @($mtnPosts | ForEach-Object { $_.id })
            $chosenMtnId = if ($mtnCount -gt 0) { $mtnPosts[0].id } else { $null }
            if ($mtnCount -gt 0) {
                $qBody = @{ ids = @($allTileIds + $allMtnIds); with_vector = $true; with_payload = $false } | ConvertTo-Json
                $qResp = Invoke-RestMethod -Uri "http://localhost:6333/collections/posts_demo/points" -Method Post -ContentType "application/json" -Body $qBody
                $vecMap = @{}
                foreach ($pt in $qResp.result) {
                    $vecMap["$($pt.id)"] = [double[]]$pt.vector
                }

                function Get-Cosine([double[]]$a, [double[]]$b) {
                    if ($null -eq $a -or $null -eq $b -or $a.Length -ne $b.Length -or $a.Length -lt 10) {
                        throw "Invalid vector lengths for cosine: a=$($a.Length), b=$($b.Length)"
                    }
                    $dot = 0.0; $na = 0.0; $nb = 0.0
                    for ($k = 0; $k -lt $a.Length; $k++) {
                        $dot += $a[$k] * $b[$k]
                        $na += $a[$k] * $a[$k]
                        $nb += $b[$k] * $b[$k]
                    }
                    if ($na -eq 0 -or $nb -eq 0) { return 0.0 }
                    return $dot / ([Math]::Sqrt($na) * [Math]::Sqrt($nb))
                }

                function Get-Centroid([object[]]$vecs) {
                    $dim = $vecs[0].Length
                    $sum = New-Object double[] $dim
                    foreach ($v in $vecs) {
                        for ($k = 0; $k -lt $dim; $k++) { $sum[$k] += $v[$k] }
                    }
                    $norm = 0.0
                    for ($k = 0; $k -lt $dim; $k++) { $norm += $sum[$k] * $sum[$k] }
                    $norm = [Math]::Sqrt($norm)
                    if ($norm -gt 0) {
                        for ($k = 0; $k -lt $dim; $k++) { $sum[$k] /= $norm }
                    }
                    return ,$sum
                }

                $bestCombo = $null
                foreach ($mp in $mtnPosts) {
                    $candMtnId = "$($mp.id)"
                    if (-not $vecMap.ContainsKey($candMtnId)) { continue }
                    $mtnVec = $vecMap[$candMtnId]
                    $allScored = @()
                    for ($i = 0; $i -lt $tiles.Count; $i++) {
                        $postId = "$($tiles[$i].postId)"
                        if ($vecMap.ContainsKey($postId)) {
                            $cosMtn = Get-Cosine $vecMap[$postId] $mtnVec
                            $allScored += [PSCustomObject]@{ Index = ($i + 1); PostId = $postId; Vec = $vecMap[$postId]; CosMtn = $cosMtn }
                        }
                    }
                    if ($allScored.Count -lt 6) { continue }
                    $byMtn = @($allScored | Sort-Object CosMtn)
                    $g1 = @($byMtn[0], $byMtn[1], $byMtn[2])
                    $g1Vecs = New-Object 'System.Collections.Generic.List[double[]]'
                    foreach ($item in $g1) { $g1Vecs.Add($item.Vec) }
                    $c1 = Get-Centroid $g1Vecs.ToArray()
                    $cosC1Mtn = Get-Cosine $c1 $mtnVec

                    $g2 = @($byMtn[3], $byMtn[4], $byMtn[5])
                    $g2Vecs = New-Object 'System.Collections.Generic.List[double[]]'
                    foreach ($item in $g2) { $g2Vecs.Add($item.Vec) }
                    $c2 = Get-Centroid $g2Vecs.ToArray()
                    $cosC2Mtn = Get-Cosine $c2 $mtnVec

                    $maxCos = [Math]::Max($cosC1Mtn, $cosC2Mtn)
                    if ($null -eq $bestCombo -or $maxCos -lt $bestCombo.MaxCos) {
                        $bestCombo = [PSCustomObject]@{
                            MtnId = $candMtnId; G1 = $g1; G2 = $g2
                            Cos1 = $cosC1Mtn; Cos2 = $cosC2Mtn; MaxCos = $maxCos
                        }
                    }
                    if ($maxCos -lt 0.50) { break }
                }

                $verified = $false
                $verifyDetail = "not_verified"
                if ($null -ne $bestCombo) {
                    $chosenMtnId = $bestCombo.MtnId
                    $g1 = $bestCombo.G1
                    $g2 = $bestCombo.G2
                    $cosC1Mtn = $bestCombo.Cos1
                    $cosC2Mtn = $bestCombo.Cos2
                    $selected1 = @($g1 | ForEach-Object { $_.Index })
                    $selected2 = @($g2 | ForEach-Object { $_.Index })
                    $topic1Name = ("nhóm 1 (cos_mtn={0:N3})" -f $cosC1Mtn)
                    $topic2Name = ("nhóm 2 (cos_mtn={0:N3})" -f $cosC2Mtn)

                    # Verify with real API using a temp account
                    $vSuffix = -join (1..3 | ForEach-Object { $chars[(Get-Random -Maximum $chars.Length)] })
                    $vUser = "demov$vSuffix"
                    $vRegBody = @{
                        email = "$vUser@demo.local"
                        password = $password
                        username = $vUser
                        displayName = "Verify $vSuffix"
                    } | ConvertTo-Json
                    $vReg = Invoke-RestMethod -Uri "http://localhost:5000/api/auth/register" -Method Post -ContentType "application/json" -Body $vRegBody

                    $selPostIds = @($g1 | ForEach-Object { $_.PostId }) + @($g2 | ForEach-Object { $_.PostId })
                    $onbBody = @{ postIds = $selPostIds } | ConvertTo-Json
                    $onbHeaders = @{ Authorization = "Bearer $($vReg.accessToken)"; "Idempotency-Key" = ([guid]::NewGuid().ToString()) }
                    Invoke-RestMethod -Uri "http://localhost:5000/api/taste/onboarding" -Method Post -Headers $onbHeaders -ContentType "application/json" -Body $onbBody | Out-Null
                    $likeHeaders = @{ Authorization = "Bearer $($vReg.accessToken)"; "Idempotency-Key" = ([guid]::NewGuid().ToString()) }
                    Invoke-RestMethod -Uri "http://localhost:5000/api/posts/$chosenMtnId/reactions?type=Like" -Method Post -Headers $likeHeaders | Out-Null

                    $vHeaders = @{ Authorization = "Bearer $($vReg.accessToken)" }
                    $clusterCount = 0
                    $pollDeadline = (Get-Date).AddSeconds(15)
                    while ((Get-Date) -lt $pollDeadline) {
                        Start-Sleep -Milliseconds 1500
                        $prof = Invoke-RestMethod -Uri "http://localhost:5000/api/taste/profile" -Method Get -Headers $vHeaders
                        $clusterCount = @($prof.clusters).Count
                        if ($clusterCount -ge 3) {
                            $verified = $true
                            $verifyDetail = "verified: 3 clusters after mountain like"
                            Write-Host "[demo-reset] $verifyDetail (mtn=$chosenMtnId, cos1=$($cosC1Mtn.ToString('N3')), cos2=$($cosC2Mtn.ToString('N3')))"
                            break
                        }
                    }
                }
            }

            Write-Host "[demo-reset] Grid topic substitution -> Topic1='$topic1Name' ($($selected1 -join ',')), Topic2='$topic2Name' ($($selected2 -join ','))"
        }

        $planLines.Add("username=$username")
        $planLines.Add("step1_topic1=$topic1Name | tiles=$($selected1 -join ',')")
        $planLines.Add("step1_topic2=$topic2Name | tiles=$($selected2 -join ',')")
        if ($mtnCount -gt 0) {
            $planLines.Add("step2_mountain_post_id=$chosenMtnId")
            $planLines.Add("step2_mountain_url=http://localhost:3000/vi/posts/$chosenMtnId")
        }
        $planLines.Add("semantic_neon_city_night_count=$neonCount")
        $planLines.Add("semantic_mountain_count=$mtnCount")
        $planLines.Add("verification=$verifyDetail")

        $planFile = Join-Path $dockerLocal "demo-plan.txt"
        $planLines | Set-Content -Path $planFile -Encoding UTF8

        if ($tiles.Count -ge 6 -and $neonCount -ge 6 -and $mtnCount -ge 6 -and $verified) {
            Add-StepResult "4. Demo data" "PASS" "grid=$($tiles.Count), neon=$neonCount, mountain=$mtnCount, $verifyDetail"
        }
        else {
            Add-StepResult "4. Demo data" "FAIL" "grid=$($tiles.Count), neon=$neonCount, mountain=$mtnCount, verification=$verifyDetail"
            $hasFailure = $true
        }
    }
    catch {
        Add-StepResult "4. Demo data" "FAIL" $_.Exception.Message
        $hasFailure = $true
    }
}
else {
    Add-StepResult "4. Demo data" "FAIL" "Skipped"
}

$sw.Stop()
Write-Host ""
Write-Host "=== DEMO RESET SUMMARY ==="
$results | Format-Table -AutoSize | Out-String | Write-Host
Write-Host ("Total elapsed: {0:N1}s" -f $sw.Elapsed.TotalSeconds)

if ($hasFailure) {
    exit 1
}
exit 0
