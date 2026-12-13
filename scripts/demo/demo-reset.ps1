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

        # Search candidate posts from topics different from nature/animals
        $candQueries = @("neon city night", "food dish", "car street", "portrait", "architecture building", "coffee cup", "flower", "space", "underwater", "anime", "sunset")
        $candMap = @{}
        foreach ($cq in $candQueries) {
            $cBody = @{ query = $cq; page = 1; pageSize = 20 } | ConvertTo-Json
            $cResp = Invoke-RestMethod -Uri "http://localhost:5000/api/search/semantic" -Method Post -Headers $headers -ContentType "application/json" -Body $cBody
            $cPosts = @($cResp.posts)
            if ($cPosts.Count -eq 0 -and $null -ne $cResp.data) { $cPosts = @($cResp.data) }
            foreach ($cp in $cPosts) {
                $cid = "$($cp.id)"
                if (-not [string]::IsNullOrWhiteSpace($cid) -and -not $candMap.ContainsKey($cid)) {
                    $candMap[$cid] = [PSCustomObject]@{
                        Id = $cid
                        Topic = $cq
                        Caption = "$($cp.caption)"
                    }
                }
            }
        }

        $allTileIds = @($tiles | ForEach-Object { "$($_.postId)" })
        $allFetchIds = @($candMap.Keys) + @($allTileIds) | Select-Object -Unique
        $qBody = @{ ids = @($allFetchIds); with_vector = $true; with_payload = $false } | ConvertTo-Json
        $qResp = Invoke-RestMethod -Uri "http://localhost:6333/collections/posts_demo/points" -Method Post -ContentType "application/json" -Body $qBody
        $vecMap = @{}
        foreach ($pt in $qResp.result) {
            $vecMap["$($pt.id)"] = [double[]]$pt.vector
        }

        if ($selected1.Count -lt 3 -or $selected2.Count -lt 3) {
            # Pick 6 onboarding tiles tightly clustered around tiles[0] so other topics have cos < 0.50
            $anchorId = "$($tiles[0].postId)"
            if ($vecMap.ContainsKey($anchorId)) {
                $aVec = $vecMap[$anchorId]
                $allScored = @()
                for ($i = 0; $i -lt $tiles.Count; $i++) {
                    $tilePid = "$($tiles[$i].postId)"
                    if ($vecMap.ContainsKey($tilePid)) {
                        $cos = Get-Cosine $vecMap[$tilePid] $aVec
                        $allScored += [PSCustomObject]@{ Index = ($i + 1); PostId = $tilePid; Cos = $cos }
                    }
                }
                if ($allScored.Count -ge 6) {
                    $byCos = @($allScored | Sort-Object Cos -Descending)
                    $selected1 = @($byCos[0..2] | ForEach-Object { $_.Index })
                    $selected2 = @($byCos[3..5] | ForEach-Object { $_.Index })
                    $topic1Name = "nhóm 1"
                    $topic2Name = "nhóm 2"
                }
            }
            if ($selected1.Count -lt 3 -or $selected2.Count -lt 3) {
                $topic1Name = "nhóm 1"
                $topic2Name = "nhóm 2"
                $selected1 = @(1, 2, 3)
                $selected2 = @(4, 5, 6)
            }
            Write-Host "[demo-reset] Grid topic substitution -> Topic1='$topic1Name' ($($selected1 -join ',')), Topic2='$topic2Name' ($($selected2 -join ','))"
        }

        # Verify with real API using a temp account
        $verified = $false
        $verifyDetail = "not_verified"
        $chosenLikeId = ""
        $chosenLikeTopic = ""
        $chosenLikeCaption = ""
        $chosenLikeMaxCos = 0.0

        $vSuffix = -join (1..3 | ForEach-Object { $chars[(Get-Random -Maximum $chars.Length)] })
        $vUser = "demov$vSuffix"
        $vRegBody = @{
            email = "$vUser@demo.local"
            password = $password
            username = $vUser
            displayName = "Verify $vSuffix"
        } | ConvertTo-Json
        $vReg = Invoke-RestMethod -Uri "http://localhost:5000/api/auth/register" -Method Post -ContentType "application/json" -Body $vRegBody
        $vHeaders = @{ Authorization = "Bearer $($vReg.accessToken)" }

        $selPostIds = @()
        foreach ($idx in ($selected1 + $selected2)) {
            $selPostIds += "$($tiles[$idx - 1].postId)"
        }
        $onbBody = @{ postIds = $selPostIds } | ConvertTo-Json
        $onbHeaders = @{ Authorization = "Bearer $($vReg.accessToken)"; "Idempotency-Key" = ([guid]::NewGuid().ToString()) }
        Invoke-RestMethod -Uri "http://localhost:5000/api/taste/onboarding" -Method Post -Headers $onbHeaders -ContentType "application/json" -Body $onbBody | Out-Null

        $prof0 = Invoke-RestMethod -Uri "http://localhost:5000/api/taste/profile" -Method Get -Headers $vHeaders
        $n0 = @($prof0.clusters).Count
        Write-Host "[demo-reset] Temp account $vUser onboarding created $n0 clusters"

        # Collect representative post IDs from clusters to compute centroids if needed
        $repIds = New-Object System.Collections.Generic.List[string]
        foreach ($cl in $prof0.clusters) {
            if ($null -ne $cl.representativePostIds) {
                foreach ($rid in $cl.representativePostIds) { $repIds.Add("$rid") }
            }
            elseif ($null -ne $cl.samplePostIds) {
                foreach ($rid in $cl.samplePostIds) { $repIds.Add("$rid") }
            }
        }
        $missingRepIds = @($repIds | Where-Object { -not $vecMap.ContainsKey($_) } | Select-Object -Unique)
        if ($missingRepIds.Count -gt 0) {
            $qRepBody = @{ ids = @($missingRepIds); with_vector = $true; with_payload = $false } | ConvertTo-Json
            $qRepResp = Invoke-RestMethod -Uri "http://localhost:6333/collections/posts_demo/points" -Method Post -ContentType "application/json" -Body $qRepBody
            foreach ($pt in $qRepResp.result) {
                $vecMap["$($pt.id)"] = [double[]]$pt.vector
            }
        }

        # Build cluster centroids
        $centroids = New-Object 'System.Collections.Generic.List[double[]]'
        foreach ($cl in $prof0.clusters) {
            if ($null -ne $cl.centroid -and $cl.centroid.Count -gt 10) {
                $centroids.Add([double[]]$cl.centroid)
            }
            else {
                $clVecs = New-Object 'System.Collections.Generic.List[double[]]'
                $rids = if ($null -ne $cl.representativePostIds) { $cl.representativePostIds } elseif ($null -ne $cl.samplePostIds) { $cl.samplePostIds } else { @() }
                foreach ($rid in $rids) {
                    if ($vecMap.ContainsKey("$rid")) { $clVecs.Add($vecMap["$rid"]) }
                }
                if ($clVecs.Count -gt 0) {
                    $centroids.Add((Get-Centroid $clVecs.ToArray()))
                }
            }
        }
        if ($centroids.Count -eq 0) {
            $fallbackVecs = New-Object 'System.Collections.Generic.List[double[]]'
            foreach ($sid in $selPostIds) {
                if ($vecMap.ContainsKey($sid)) { $fallbackVecs.Add($vecMap[$sid]) }
            }
            if ($fallbackVecs.Count -gt 0) { $centroids.Add((Get-Centroid $fallbackVecs.ToArray())) }
        }

        # Score candidates by max cosine to all cluster centroids, prefer < 0.50 (fallback < 0.54)
        $allScoredCands = @()
        foreach ($cid in $candMap.Keys) {
            if (-not $vecMap.ContainsKey($cid)) { continue }
            $cVec = $vecMap[$cid]
            $maxCos = -1.0
            foreach ($cent in $centroids) {
                $cos = Get-Cosine $cVec $cent
                if ($cos -gt $maxCos) { $maxCos = $cos }
            }
            $allScoredCands += [PSCustomObject]@{
                Id = $cid
                Topic = $candMap[$cid].Topic
                Caption = $candMap[$cid].Caption
                MaxCos = $maxCos
            }
        }
        $scoredCands = @($allScoredCands | Where-Object { $_.MaxCos -lt 0.50 })
        if ($scoredCands.Count -eq 0) {
            # Fallback: scroll 200 points from Qdrant posts_demo to find posts with max_cos < 0.50
            $scrollBody = @{ limit = 200; with_vector = $true; with_payload = $true } | ConvertTo-Json
            $scrollResp = Invoke-RestMethod -Uri "http://localhost:6333/collections/posts_demo/points/scroll" -Method Post -ContentType "application/json" -Body $scrollBody
            foreach ($pt in $scrollResp.result.points) {
                $cid = "$($pt.id)"
                if ($selPostIds -contains $cid) { continue }
                $cVec = [double[]]$pt.vector
                $maxCos = -1.0
                foreach ($cent in $centroids) {
                    $cos = Get-Cosine $cVec $cent
                    if ($cos -gt $maxCos) { $maxCos = $cos }
                }
                if ($maxCos -lt 0.50) {
                    $cap = if ($null -ne $pt.payload -and $null -ne $pt.payload.caption) { "$($pt.payload.caption)" } else { "qdrant-sample" }
                    $scoredCands += [PSCustomObject]@{
                        Id = $cid
                        Topic = "qdrant-sample"
                        Caption = $cap
                        MaxCos = $maxCos
                    }
                }
            }
        }
        if ($scoredCands.Count -eq 0) {
            $scoredCands = @($allScoredCands | Sort-Object MaxCos)
        }
        $topCands = @($scoredCands | Sort-Object MaxCos | Select-Object -First 5)
        $minCosSeen = if ($allScoredCands.Count -gt 0) { ($allScoredCands | Sort-Object MaxCos | Select-Object -First 1).MaxCos.ToString('N3') } else { "N/A" }
        Write-Host "[demo-reset] Found $($scoredCands.Count) candidates (min_cos=$minCosSeen); testing up to $($topCands.Count)..."

        foreach ($cand in $topCands) {
            $likeHeaders = @{ Authorization = "Bearer $($vReg.accessToken)"; "Idempotency-Key" = ([guid]::NewGuid().ToString()) }
            Invoke-RestMethod -Uri "http://localhost:5000/api/posts/$($cand.Id)/reactions?type=Like" -Method Post -Headers $likeHeaders | Out-Null

            $pollDeadline = (Get-Date).AddSeconds(15)
            while ((Get-Date) -lt $pollDeadline) {
                Start-Sleep -Milliseconds 1500
                $prof = Invoke-RestMethod -Uri "http://localhost:5000/api/taste/profile" -Method Get -Headers $vHeaders
                $clusterCount = @($prof.clusters).Count
                if ($clusterCount -eq ($n0 + 1)) {
                    $verified = $true
                    $chosenLikeId = $cand.Id
                    $chosenLikeTopic = $cand.Topic
                    $chosenLikeCaption = $cand.Caption
                    $chosenLikeMaxCos = $cand.MaxCos
                    $verifyDetail = "verified: clusters $n0->$clusterCount after like $chosenLikeId"
                    Write-Host "[demo-reset] $verifyDetail (topic='$chosenLikeTopic', max_cos=$($chosenLikeMaxCos.ToString('N3')))"
                    break
                }
            }
            if ($verified) { break }
            $n0 = @((Invoke-RestMethod -Uri "http://localhost:5000/api/taste/profile" -Method Get -Headers $vHeaders).clusters).Count
        }

        $planLines.Add("username=$username")
        $planLines.Add("step1_topic1=$topic1Name | tiles=$($selected1 -join ',')")
        $planLines.Add("step1_topic2=$topic2Name | tiles=$($selected2 -join ',')")
        if (-not [string]::IsNullOrWhiteSpace($chosenLikeId)) {
            $planLines.Add("step2_like_post_id=$chosenLikeId")
            $planLines.Add("step2_like_url=http://localhost:3000/vi/posts/$chosenLikeId")
            $planLines.Add("step2_like_topic=$chosenLikeTopic")
            $planLines.Add("step2_like_caption=$chosenLikeCaption")
            $planLines.Add(("step2_like_max_cos={0:N3}" -f $chosenLikeMaxCos))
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
