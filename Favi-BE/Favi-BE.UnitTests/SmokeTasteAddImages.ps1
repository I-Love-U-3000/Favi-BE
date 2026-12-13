param([string]$BaseUrl = 'http://localhost:5000')
$ErrorActionPreference = 'Stop'
$headers = @{}
function Request([string]$Method, [string]$Path, $Body = $null) {
    $arguments = @{ Uri = "$BaseUrl$Path"; Method = $Method; Headers = $headers; TimeoutSec = 90; UseBasicParsing = $true }
    if ($null -ne $Body) {
        $headers['Idempotency-Key'] = [Guid]::NewGuid().ToString()
        $arguments.Body = ConvertTo-Json $Body -Depth 12 -Compress
        $arguments.ContentType = 'application/json'
    }
    try {
        $response = Invoke-WebRequest @arguments
        return @{ Status = [int]$response.StatusCode; Data = ($response.Content | ConvertFrom-Json) }
    } catch {
        if (!$_.Exception.Response) { throw 'HTTP failed; credentials suppressed.' }
        $reader = New-Object IO.StreamReader($_.Exception.Response.GetResponseStream())
        try { $data = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
        return @{ Status = [int]$_.Exception.Response.StatusCode; Data = $data }
    }
}
function Check($Condition, [string]$Message) { if (!$Condition) { throw $Message } }
$suffix = [Guid]::NewGuid().ToString('N').Substring(0, 12)
$auth = Request POST '/api/auth/register' @{ email = "c19_$suffix@example.test"; username = "c19_$suffix";
    password = ('C19!aA' + [Guid]::NewGuid().ToString('N')); displayName = 'C19 smoke' }
Check ($auth.Status -eq 200) 'Register failed'
$headers.Authorization = "Bearer $($auth.Data.accessToken)"
$grid = Request GET '/api/taste/onboarding-grid'
Check ($grid.Status -eq 200) 'Grid failed'
$ids = @($grid.Data | Select-Object -First 6 -ExpandProperty postId)
$profile = Request POST '/api/taste/onboarding' @{ postIds = $ids }
Check ($profile.Status -eq 200) 'Onboarding failed'
$body = @{ postIds = @($ids[0]) }
$match = Request POST '/api/taste/clusters/match' $body
Check ($match.Status -eq 200 -and $null -ne $match.Data.clusterId) 'Match must return clusterId'
Write-Output "POST /api/taste/clusters/match: 200, clusterId present, threshold=$($match.Data.threshold)"
$id = $match.Data.clusterId
$updated = Request POST "/api/taste/clusters/$id/images" $body
Check ($updated.Status -eq 200 -and $updated.Data.clusters.Count -eq $profile.Data.clusters.Count) 'Add images changed cluster count or failed'
Write-Output "POST /api/taste/clusters/{id}/images: 200, clusters=$($profile.Data.clusters.Count)->$($updated.Data.clusters.Count)"
$locked = Request PATCH "/api/taste/clusters/$id" @{ locked = $true }
Check ($locked.Status -eq 200) 'Lock failed'
$rejected = Request POST "/api/taste/clusters/$id/images" $body
Check ($rejected.Status -eq 409 -and $rejected.Data.code -eq 'TASTE_CLUSTER_LOCKED') 'Locked cluster must return 409'
Write-Output 'POST locked cluster images: 409 TASTE_CLUSTER_LOCKED. PASS C19; stack left running.'
