param([string]$BaseUrl = 'http://localhost:5000')
$ErrorActionPreference = 'Stop'

function Request([string]$Method, [string]$Path, $Body = $null, [hashtable]$Headers = @{}) {
    $arguments = @{ Uri = "$BaseUrl$Path"; Method = $Method; Headers = $Headers;
        TimeoutSec = 110; UseBasicParsing = $true }
    if ($null -ne $Body) { $arguments.Body = ConvertTo-Json $Body -Depth 12 -Compress; $arguments.ContentType = 'application/json' }
    try {
        $response = Invoke-WebRequest @arguments
        return @{ Status = [int]$response.StatusCode; Data = ($response.Content | ConvertFrom-Json) }
    } catch {
        if ($null -ne $_.Exception.Response) { return @{ Status = [int]$_.Exception.Response.StatusCode; Data = $null } }
        throw 'HTTP request failed; details suppressed to protect credentials.'
    }
}
function Check($Condition, [string]$Message) { if (!$Condition) { throw $Message } }

$suffix = [Guid]::NewGuid().ToString('N').Substring(0, 12)
$password = 'C12!aA' + [Guid]::NewGuid().ToString('N')
$account = @{ email = "c12_$suffix@example.test"; username = "c12_$suffix";
    password = $password; displayName = 'C12 smoke' }
$auth = Request POST '/api/auth/register' $account
Check ($auth.Status -eq 200) "Register failed ($($auth.Status))"
$headers = @{ Authorization = "Bearer $($auth.Data.accessToken)" }
Check ((Request GET '/api/taste/onboarding-status').Status -eq 401) 'Status must require authentication'
Check ((Request GET '/api/taste/onboarding-grid').Status -eq 401) 'Grid must require authentication'
$initial = Request GET '/api/taste/onboarding-status' $null $headers
Check ($initial.Status -eq 200 -and !$initial.Data.completed) 'New user should be incomplete'
$grid = Request GET '/api/taste/onboarding-grid' $null $headers
Check ($grid.Status -eq 200 -and $grid.Data.Count -eq 24) "Grid must contain 24 images ($($grid.Status))"
Check (@($grid.Data.postId | Select-Object -Unique).Count -eq 24) 'Grid contains duplicate posts'
Check (@($grid.Data | Group-Object groupIndex | Where-Object Count -eq 3).Count -eq 8) 'Grid groups must contain three images'
$catalogPath = Join-Path $PSScriptRoot '../Favi-BE.API/seed/catalogs/real-posts-catalog.json'
$eligibleUrls = @((Get-Content -LiteralPath $catalogPath -Raw | ConvertFrom-Json) |
    Where-Object { $_.eval_eligible -eq $true -and $_.is_nsfw -eq $false } | Select-Object -ExpandProperty local_path)
foreach ($image in $grid.Data) {
    Check ($eligibleUrls -contains $image.mediaUrl) 'Image must be eval_eligible and safe'
    $uri = if ($image.mediaUrl.StartsWith('/')) { "$BaseUrl$($image.mediaUrl)" } else { $image.mediaUrl }
    $response = Invoke-WebRequest -Uri $uri -Method Get -TimeoutSec 15 -UseBasicParsing
    Check ($response.StatusCode -eq 200) 'Image URL must return 200'
}
$selection = @{ postIds = @($grid.Data | Select-Object -First 6 -ExpandProperty postId) }
Check ((Request POST '/api/taste/onboarding' $selection $headers).Status -eq 400) 'Missing idempotency key must fail'
$headers['Idempotency-Key'] = [Guid]::NewGuid().ToString()
Check ((Request POST '/api/taste/onboarding' @{ postIds = @($selection.postIds[0]) } $headers).Status -eq 400) 'Too few selections must fail'
$headers['Idempotency-Key'] = [Guid]::NewGuid().ToString()
$duplicate = @{ postIds = @($selection.postIds[0]) * 6 }
Check ((Request POST '/api/taste/onboarding' $duplicate $headers).Status -eq 400) 'Duplicate selections must fail'
$headers['Idempotency-Key'] = [Guid]::NewGuid().ToString()
$outside = @{ postIds = @($selection.postIds[0..4]) + @([Guid]::NewGuid().ToString()) }
Check ((Request POST '/api/taste/onboarding' $outside $headers).Status -eq 400) 'Off-grid selections must fail'
$headers['Idempotency-Key'] = [Guid]::NewGuid().ToString()
$submitted = Request POST '/api/taste/onboarding' $selection $headers
Check ($submitted.Status -eq 200) "Submit failed ($($submitted.Status))"
Check ($submitted.Data.clusters.Count -ge 1 -and $submitted.Data.clusters.Count -le 5) 'Expected 1..5 clusters'
Check ($submitted.Data.version -eq 1) 'First submit must start at version 1'
$weight = ($submitted.Data.clusters | Measure-Object weight -Sum).Sum
Check ([Math]::Abs($weight - 1) -lt 0.000001) 'Weights must sum to one'
foreach ($cluster in $submitted.Data.clusters) {
    Check ($cluster.centroid.Count -eq 512) 'Centroid must have 512 dimensions'
    $norm = 0.0
    foreach ($x in $cluster.centroid) { $norm += $x * $x }
    Check ([Math]::Abs($norm - 1) -lt 0.00001) 'Centroid must have L2 norm one'
    Check ($cluster.source -eq 'onboarding' -and !$cluster.locked) 'Unexpected cluster metadata'
}
$replay = Request POST '/api/taste/onboarding' $selection $headers
Check ($replay.Status -eq 200 -and $replay.Data.version -eq 1) 'Replay must retain version'
Check (($replay.Data.clusters.id -join ',') -eq ($submitted.Data.clusters.id -join ',')) 'Replay must retain clusters'
$headers['Idempotency-Key'] = [Guid]::NewGuid().ToString()
$replacement = Request POST '/api/taste/onboarding' $selection $headers
Check ($replacement.Status -eq 200 -and $replacement.Data.version -eq 2) "Resubmission must replace existing profile (status=$($replacement.Status), version=$($replacement.Data.version))"
Check (($replacement.Data.clusters.id -join ',') -ne ($submitted.Data.clusters.id -join ',')) 'Replacement must create new clusters'
$status = Request GET '/api/taste/onboarding-status' $null $headers
Check ($status.Status -eq 200 -and $status.Data.completed) 'Submitted user must be completed'
Write-Output "PASS: authenticated grid=24, images=24x200, submit=6, clusters=$($submitted.Data.clusters.Count), replay, reset, validation, status. Test user: $($account.username)"
