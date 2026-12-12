param([string]$BaseUrl = 'http://localhost:5000')
$ErrorActionPreference = 'Stop'
function Request([string]$Method, [string]$Path, $Body = $null) {
    $arguments = @{ Uri = "$BaseUrl$Path"; Method = $Method; Headers = $script:headers; TimeoutSec = 110; UseBasicParsing = $true }
    if ($null -ne $Body) {
        $script:headers['Idempotency-Key'] = [Guid]::NewGuid().ToString()
        $arguments.Body = ConvertTo-Json $Body -Depth 12 -Compress
        $arguments.ContentType = 'application/json'
    }
    try { return (Invoke-WebRequest @arguments).Content | ConvertFrom-Json }
    catch {
        $status = if ($_.Exception.Response) { [int]$_.Exception.Response.StatusCode } else { 'unavailable' }
        throw "HTTP $Method $Path failed ($status); credentials suppressed."
    }
}
function Check($Condition, [string]$Message) { if (!$Condition) { throw $Message } }
function Counts($Feed) {
    @($Feed.data | Group-Object { if ($_.reason.code -eq 'taste') { $_.reason.clusterLabel + ':' + $_.reason.clusterId } else { $_.reason.code } } |
        Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Count)" }) -join '; '
}
$script:headers = @{}
$suffix = [Guid]::NewGuid().ToString('N').Substring(0, 12)
$auth = Request POST '/api/auth/register' @{ email = "c18_$suffix@example.test"; username = "c18_$suffix";
    password = ('C18!aA' + [Guid]::NewGuid().ToString('N')); displayName = 'C18 smoke' }
Check (![string]::IsNullOrEmpty($auth.accessToken)) 'Register must return access token'
$script:headers = @{ Authorization = "Bearer $($auth.accessToken)" }
$grid = Request GET '/api/taste/onboarding-grid'
$groups = @($grid | Group-Object groupIndex | Sort-Object Name)
Check ($groups.Count -eq 8) 'Expected eight onboarding groups'
$catalog = Get-Content (Join-Path $PSScriptRoot '../Favi-BE.API/seed/catalogs/real-posts-catalog.json') -Raw | ConvertFrom-Json
$categories = @{}
foreach ($item in $catalog) { $categories[$item.local_path] = $item.category }
$groups = @('pets_animals', 'plants_flowers', 'landscape' | ForEach-Object {
    $category = $_
    $groups | Where-Object { @($_.Group | Where-Object { $categories[$_.mediaUrl] -eq $category }).Count -eq 3 } | Select-Object -First 1
})
Check ($groups.Count -eq 3) 'Grid must offer animal, flower and landscape groups for this smoke scenario'
# Distinct centroid groups give three interests without using categories as ranker features.
$selection = @($groups[0].Group | Select-Object -First 3 -ExpandProperty postId) +
    @($groups[1].Group | Select-Object -First 2 -ExpandProperty postId) +
    @($groups[2].Group | Select-Object -First 2 -ExpandProperty postId)
$urls = @($grid | Where-Object { $selection -contains $_.postId } | Select-Object -ExpandProperty mediaUrl)
Write-Output ('SELECTED topics: ' + (($catalog | Where-Object { $urls -contains $_.local_path } |
    Group-Object category | ForEach-Object { "$($_.Name)=$($_.Count)" }) -join '; '))
$profile = Request POST '/api/taste/onboarding' @{ postIds = $selection }
Check ($profile.clusters.Count -ge 2) 'Onboarding must create multiple interests'
Write-Output ('ONBOARD clusters: ' + (($profile.clusters | ForEach-Object { "$($_.label)=$([Math]::Round($_.weight,4))" }) -join '; '))
$feed = Request GET '/api/posts/feed?page=1&pageSize=20'
Write-Output ('BEFORE ' + (Counts $feed))
Check ($feed.data.Count -eq 20) 'Expected page size 20'
Check (@($feed.data | Where-Object { $_.reason.code -eq 'taste' } | Group-Object { $_.reason.clusterId }).Count -ge 2) 'Expected taste reasons from at least two clusters'
Check (@($feed.data | Where-Object { $_.reason.code -eq 'explore' }).Count -eq 2) 'Expected two exploration slots'
$updated = Request POST '/api/taste/clusters/from-keyword' @{ text = 'neon city night' }
$textCluster = $updated.clusters | Where-Object { $_.source -eq 'keyword' -and $_.label -eq 'neon city night' }
Check ($null -ne $textCluster) 'Keyword cluster was not created'
$after = Request GET '/api/posts/feed?page=1&pageSize=20'
Write-Output ('AFTER ' + (Counts $after))
Check (@($after.data | Where-Object { $_.reason.code -eq 'taste' -and $_.reason.clusterId -eq $textCluster.id }).Count -ge 1) 'Keyword cluster must receive at least one taste place'
Check (@($after.data | Where-Object { $_.reason.code -eq 'explore' }).Count -eq 2) 'Expected two exploration slots after edit'
Write-Output "PASS C18: user=c18_$suffix, onboarding=7, multi-interest reasons, keyword slot, exploration=2. Stack left running."
