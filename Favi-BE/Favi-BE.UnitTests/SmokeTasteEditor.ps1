param([string]$BaseUrl = 'http://localhost:5000')
$ErrorActionPreference = 'Stop'
function Request([string]$Method, [string]$Path, $Body = $null, [hashtable]$Headers = @{}) {
    $argsHttp = @{ Uri = "$BaseUrl$Path"; Method = $Method; Headers = $Headers; TimeoutSec = 90; UseBasicParsing = $true }
    if ($null -ne $Body) { $argsHttp.Body = ConvertTo-Json $Body -Depth 15 -Compress; $argsHttp.ContentType = 'application/json' }
    try {
        $r = Invoke-WebRequest @argsHttp
        return @{ Status = [int]$r.StatusCode; Data = ($r.Content | ConvertFrom-Json) }
    } catch {
        if ($null -eq $_.Exception.Response) { throw 'HTTP failed; credentials suppressed.' }
        $reader = New-Object IO.StreamReader($_.Exception.Response.GetResponseStream())
        $data = $reader.ReadToEnd(); $reader.Dispose()
        return @{ Status = [int]$_.Exception.Response.StatusCode; Data = $(if ($data) { $data | ConvertFrom-Json } else { $null }) }
    }
}
function Check($ok, [string]$message) { if (!$ok) { throw $message } }
function Mutate([string]$method, [string]$path, $body = $null) {
    $headers['Idempotency-Key'] = [Guid]::NewGuid().ToString()
    return Request $method $path $body $headers
}
function Expect($response, [int]$status, [string]$code) {
    Check ($response.Status -eq $status) "Expected $status, received $($response.Status)"
    if ($code) {
        Check ($response.Data.code -eq $code) "Expected error $code"
        Check ($response.Data.statusCode -eq $status) 'Missing standard error statusCode'
        Check (![string]::IsNullOrWhiteSpace($response.Data.message)) 'Missing error message'
    }
}
function WaitProcessed([string]$userId) {
    $root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
    $env:DOCKER_CONFIG = Join-Path $root '.docker-local'
    $query = @'
SELECT count(*) FROM "OutboxMessages" o JOIN "InboxMessages" i ON i."MessageId"=o."Id"::text
WHERE o."Payload"::jsonb->>'ActorId'='{USER}' AND i."Consumer"='PostLikeTasteConsumer'
AND i."Status"='Processed' AND o."Status"='Processed';
'@
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    do {
        $start = New-Object Diagnostics.ProcessStartInfo
        $start.FileName = 'C:\Program Files\Rancher Desktop\resources\resources\win32\docker-cli-plugins\docker-compose.exe'
        $start.Arguments = 'exec -T -e PGOPTIONS="-c statement_timeout=10000" favi-postgres psql -U favi -d favi -qAt -v ON_ERROR_STOP=1 -f -'
        $start.WorkingDirectory = $root; $start.UseShellExecute = $false; $start.CreateNoWindow = $true
        $start.RedirectStandardInput = $true; $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true
        $process = [Diagnostics.Process]::Start($start)
        $process.StandardInput.WriteLine($query.Replace('{USER}', $userId)); $process.StandardInput.Close()
        $output = $process.StandardOutput.ReadToEndAsync(); $errorOutput = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(20000)) { $process.Kill(); throw 'Inbox check exceeded timeout' }
        Check ($process.ExitCode -eq 0) 'Inbox query failed; details suppressed'
        $count = $output.GetAwaiter().GetResult().Trim(); $process.Dispose()
        if ($count -eq '1') { return }
        Start-Sleep -Milliseconds 700
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'Taste consumer did not finish within 45 seconds'
}
$suffix = [Guid]::NewGuid().ToString('N').Substring(0, 12)
$auth = Request POST '/api/auth/register' @{ email = "c15_$suffix@example.test"; username = "c15_$suffix";
    password = ('C15!aA' + [Guid]::NewGuid().ToString('N')); displayName = 'C15 smoke' }
Check ($auth.Status -eq 200) 'Register failed'
$headers = @{ Authorization = "Bearer $($auth.Data.accessToken)" }
Expect (Request GET '/api/taste/profile') 401 ''
$empty = Request GET '/api/taste/profile' $null $headers
Check ($empty.Status -eq 200 -and $empty.Data.version -eq 0 -and $empty.Data.clusters.Count -eq 0) 'Expected empty taste profile'
Expect (Request POST '/api/taste/clusters/from-keyword' @{ text = 'sea' } $headers) 400 'MISSING_IDEMPOTENCY_KEY'
Expect (Request POST '/api/taste/clusters/from-images' @{ postIds = @() } $headers) 400 'MISSING_IDEMPOTENCY_KEY'
Expect (Request PATCH "/api/taste/clusters/$([Guid]::NewGuid())" @{ locked = $true } $headers) 400 'MISSING_IDEMPOTENCY_KEY'
Expect (Request DELETE "/api/taste/clusters/$([Guid]::NewGuid())" $null $headers) 400 'MISSING_IDEMPOTENCY_KEY'
Expect (Mutate POST '/api/taste/clusters/from-keyword' @{ text = ' ' }) 400 'INVALID_TASTE_INPUT'
Expect (Mutate POST '/api/taste/clusters/from-keyword' @{ text = ('x' * 4097) }) 400 'INVALID_TASTE_INPUT'
Expect (Mutate POST '/api/taste/clusters/from-images' @{ postIds = @() }) 400 'INVALID_TASTE_INPUT'
Expect (Mutate POST '/api/taste/clusters/from-images' @{ postIds = @([Guid]::NewGuid().ToString()) }) 400 'INVALID_TASTE_INPUT'
$keyword = Mutate POST '/api/taste/clusters/from-keyword' @{ text = 'blue sea beach' }
Expect $keyword 200 ''
$replay = Request POST '/api/taste/clusters/from-keyword' @{ text = 'blue sea beach' } $headers
Check ($replay.Data.version -eq $keyword.Data.version -and $replay.Data.clusters[0].id -eq $keyword.Data.clusters[0].id) 'Replay changed taste'
$view = Request GET '/api/taste/profile' $null $headers
Expect $view 200 ''
Check ($view.Data.clusters[0].images.Count -eq 3) 'Expected three representatives'
$postId = $view.Data.clusters[0].images[0].postId
$original = $keyword.Data.clusters[0].id
Expect (Mutate DELETE "/api/taste/clusters/$original") 409 'TASTE_LAST_CLUSTER'
Expect (Mutate PATCH "/api/taste/clusters/$original" @{}) 400 'INVALID_TASTE_INPUT'
Expect (Mutate PATCH '/api/taste/clusters/not-a-guid' @{ locked = $true }) 400 'INVALID_TASTE_INPUT'
Expect (Mutate PATCH "/api/taste/clusters/$original" @{ locked = 'invalid' }) 400 'INVALID_TASTE_INPUT'
Expect (Mutate PATCH "/api/taste/clusters/$original" @{ label = ('x' * 41) }) 400 'INVALID_TASTE_INPUT'
$foreign = [Guid]::NewGuid().ToString()
Expect (Mutate PATCH "/api/taste/clusters/$foreign" @{ locked = $true }) 404 'TASTE_CLUSTER_NOT_FOUND'
Expect (Mutate DELETE "/api/taste/clusters/$foreign") 404 'TASTE_CLUSTER_NOT_FOUND'
Expect (Mutate POST '/api/taste/clusters/from-images' @{ postIds = @($postId, $postId) }) 400 'INVALID_TASTE_INPUT'
$image = Mutate POST '/api/taste/clusters/from-images' @{ postIds = @($postId) }
Expect $image 200 ''
$imageId = @($image.Data.clusters | Where-Object source -eq 'image')[0].id
try {
    $null = Invoke-WebRequest -Uri "$BaseUrl/api/taste/clusters/$imageId" -Method Delete -Body 'x=y' `
        -ContentType 'application/x-www-form-urlencoded' -Headers @{ Authorization = $headers.Authorization } -TimeoutSec 30 -UseBasicParsing
    throw 'Form DELETE must be rejected before mutation'
} catch {
    Check ($null -ne $_.Exception.Response -and [int]$_.Exception.Response.StatusCode -eq 415) 'Expected form DELETE rejection (415)'
}
$patched = Mutate PATCH "/api/taste/clusters/$imageId" @{ label = 'C15 locked'; locked = $true }
Expect $patched 200 ''
Check ($patched.Data.version -eq $image.Data.version + 1) 'Combined patch must increment version once'
for ($i = 0; $i -lt 3; $i++) { Expect (Mutate POST '/api/taste/clusters/from-keyword' @{ text = 'mountain forest' }) 200 '' }
Expect (Mutate POST '/api/taste/clusters/from-keyword' @{ text = 'city' }) 409 'TASTE_PROFILE_FULL'
Expect (Mutate POST '/api/taste/clusters/from-images' @{ postIds = @($postId) }) 409 'TASTE_PROFILE_FULL'
$before = Request GET '/api/taste/profile' $null $headers
$centroid = ConvertTo-Json @($before.Data.clusters | Where-Object id -eq $imageId)[0].centroid -Compress
$version = $before.Data.version
Expect (Mutate POST "/api/posts/$postId/reactions?type=Like") 200 ''
WaitProcessed $view.Data.profileId
$after = Request GET '/api/taste/profile' $null $headers
Check ((ConvertTo-Json @($after.Data.clusters | Where-Object id -eq $imageId)[0].centroid -Compress) -eq $centroid) 'Locked centroid changed after like'
Check ($after.Data.version -eq $version) 'Locked like must be a no-op'
$feedBefore = Request GET '/api/posts/feed?page=1&size=20' $null $headers
Expect $feedBefore 200 ''
$reasonIds = @($feedBefore.Data.data | Where-Object { $_.reason.code -eq 'taste' } | ForEach-Object { $_.reason.clusterId })
Check ($reasonIds.Count -gt 0) 'Expected a taste reason before deletion (enable TasteFeed for this smoke)'
$deletedId = $reasonIds[0]
Expect (Mutate DELETE "/api/taste/clusters/$deletedId") 200 ''
$feed = Request GET '/api/posts/feed?page=1&size=20' $null $headers
Expect $feed 200 ''
Check ($feed.Data.data.Count -gt 0) 'Expected nonempty feed'
Check (@($feed.Data.data | Where-Object { $_.reason.clusterId -eq $deletedId }).Count -eq 0) 'Feed retains deleted cluster reason'
Check (@($feed.Data.data | Where-Object { $null -ne $_.reason }).Count -eq $feed.Data.data.Count) 'Taste feed must be enabled'
Write-Output "PASS C15: five endpoints, validation, ownership, capacity, replay, representatives, locked-like, delete-to-feed. ProfileId=$($view.Data.profileId) PostId=$postId"
