param([string]$BaseUrl = 'http://localhost:5000', [string]$VectorUrl = 'http://localhost:18080')
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$env:DOCKER_CONFIG = Join-Path $root '.docker-local'

function Check($condition, [string]$message) { if (!$condition) { throw $message } }
function Request([string]$method, [string]$path, $body = $null, [hashtable]$headers = @{}) {
    $arguments = @{ Uri = "$BaseUrl$path"; Method = $method; Headers = $headers; TimeoutSec = 30 }
    if ($null -ne $body) { $arguments.Body = ConvertTo-Json $body -Depth 5 -Compress; $arguments.ContentType = 'application/json' }
    try { Invoke-RestMethod @arguments } catch {
        $status = if ($_.Exception.Response) { [int]$_.Exception.Response.StatusCode } else { 'network' }
        throw "HTTP $method $path failed ($status); response suppressed to protect credentials."
    }
}
function Sql([string]$query) {
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = 'C:\Program Files\Rancher Desktop\resources\resources\win32\docker-cli-plugins\docker-compose.exe'
    $start.Arguments = 'exec -T -e PGOPTIONS="-c statement_timeout=10000" favi-postgres psql -U favi -d favi -qAt -v ON_ERROR_STOP=1 -f -'
    $start.WorkingDirectory = $root
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($start)
    $process.StandardInput.WriteLine($query)
    $process.StandardInput.Close()
    $output = $process.StandardOutput.ReadToEndAsync()
    $errorOutput = $process.StandardError.ReadToEndAsync()
    if (!$process.WaitForExit(20000)) { $process.Kill(); throw 'psql exceeded 20-second timeout' }
    if ($process.ExitCode -ne 0) {
        $diagnostic = $errorOutput.GetAwaiter().GetResult() -replace '(?s)LINE .*', ''
        throw "psql failed: $diagnostic"
    }
    $result = $output.GetAwaiter().GetResult().Trim()
    $process.Dispose()
    return $result
}
function Snapshot([string]$userId) {
    $query = @'
SELECT json_build_object('version', p.version, 'clusters', count(c.id),
 'fingerprint', md5(string_agg(c.id::text || c.centroid::text || c.weight::text, ',' ORDER BY c.id)),
 'weight', sum(c.weight), 'dimensions', bool_and(cardinality(c.centroid)=512))
FROM taste_profiles p JOIN taste_clusters c ON c.profile_id=p.profile_id
WHERE p.profile_id='{USER}' GROUP BY p.version;
'@
    $result = Sql ($query.Replace('{USER}', $userId))
    if ($result) { return $result | ConvertFrom-Json }
    return $null
}
function WaitProcessed([string]$userId, [int]$expected) {
    $query = @'
SELECT count(*) FROM "OutboxMessages" o JOIN "InboxMessages" i ON i."MessageId"=o."Id"::text
WHERE o."Payload"::jsonb->>'ActorId'='{USER}' AND i."Consumer"='PostLikeTasteConsumer'
AND i."Status"='Processed' AND o."Status"='Processed';
'@
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    do {
        if ([int](Sql ($query.Replace('{USER}', $userId))) -eq $expected) { return }
        Start-Sleep -Milliseconds 700
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'Taste consumer did not finish within 45 seconds'
}
function Cosine($a, $b) {
    $dot = 0.0
    for ($i = 0; $i -lt 512; $i++) { $dot += [double]$a[$i] * [double]$b[$i] }
    return $dot
}

$suffix = [Guid]::NewGuid().ToString('N').Substring(0, 12)
$username = "c13_$suffix"
$auth = Request POST '/api/auth/register' @{ email = "$username@example.test"; username = $username;
    password = ('C13!aA' + [Guid]::NewGuid().ToString('N')); displayName = 'C13 smoke' }
$headers = @{ Authorization = "Bearer $($auth.accessToken)" }
$userId = Sql ('SELECT "Id" FROM "Profiles" WHERE "Username"=''' + $username + ''';')
Check ($userId -match '^[a-f0-9-]{36}$') 'Test profile not found'
Check ($null -eq (Snapshot $userId)) 'New user must have no taste profile'
$sample = (Invoke-RestMethod "$VectorUrl/vectors/sample?limit=250" -TimeoutSec 30).items
Check ($sample.Count -ge 4) 'Not enough stored embeddings'
$chosen = @($sample[0])
for ($i = 0; $i -lt 3; $i++) {
    $candidate = $sample | Where-Object { $_.postId -notin $chosen.postId } | ForEach-Object {
        $item = $_
        $similarity = ($chosen | ForEach-Object { Cosine $item.vector $_.vector } | Measure-Object -Maximum).Maximum
        [PSCustomObject]@{ Item = $item; Similarity = $similarity }
    } | Sort-Object Similarity | Select-Object -First 1
    Check ($candidate.Similarity -lt 0.55) 'Sample lacks four sufficiently different posts'
    $chosen += $candidate.Item
}
for ($i = 0; $i -lt 4; $i++) {
    $headers['Idempotency-Key'] = [Guid]::NewGuid().ToString()
    $null = Request POST "/api/posts/$($chosen[$i].postId)/reactions?type=Like" $null $headers
    WaitProcessed $userId ($i + 1)
    $state = Snapshot $userId
    Check ($state.version -eq ($i + 1)) 'Each new Like must apply exactly once'
    Check ($state.clusters -eq ($i + 1)) 'Dissimilar Like must add a cluster'
    Check ($state.dimensions -and [Math]::Abs($state.weight - 1) -lt 0.000001) 'Invalid persisted cluster invariant'
    Write-Output "Like $($i+1): version=$($state.version), clusters=$($state.clusters)"
}
$before = Snapshot $userId
$replay = @'
UPDATE "OutboxMessages" SET "Status"='Pending', "ProcessedOnUtc"=NULL
WHERE "Payload"::jsonb->>'ActorId'='{USER}' AND "Type" LIKE '%PostReactionToggledIntegrationEvent';
'@
$null = Sql ($replay.Replace('{USER}', $userId))
WaitProcessed $userId 4
$after = Snapshot $userId
Check ($before.version -eq $after.version -and $before.fingerprint -eq $after.fingerprint) 'Outbox replay changed taste state'
$headers['Idempotency-Key'] = [Guid]::NewGuid().ToString()
$removed = Request POST "/api/posts/$($chosen[3].postId)/reactions?type=Like" $null $headers
Check ($removed.removed -eq $true) 'Unlike must remove reaction'
$afterUnlike = Snapshot $userId
Check ($before.fingerprint -eq $afterUnlike.fingerprint) 'Unlike changed taste state'
Write-Output "PASS C13: first Like + 3 dissimilar Likes, DB invariants, outbox replay idempotent, Unlike ignored. User: $username"
