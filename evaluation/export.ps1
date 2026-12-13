param([switch]$Refresh)
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path $PSScriptRoot)
. "$PSScriptRoot/process.ps1"
$env:DOCKER_CONFIG = Join-Path $PWD '.docker-local'
New-Item -ItemType Directory -Force $env:DOCKER_CONFIG, "$PSScriptRoot/data" | Out-Null
if ((Test-Path "$PSScriptRoot/data/snapshot.json") -and !$Refresh) { return }
Invoke-Bounded docker @('exec','favi-postgres','psql','-U','favi','-d','favi','-At','-v','ON_ERROR_STOP=1','-c',(Get-Content "$PSScriptRoot/export.sql" -Raw)) 120 "$PSScriptRoot/data/posts.json"
Invoke-Bounded docker @('exec','favi-redis','redis-cli','--raw','GET','taste:onboarding:centroids') 30 "$PSScriptRoot/data/grid.json"
Invoke-Bounded docker @('exec','favi-vector-api','mkdir','-p','/tmp/c30')
foreach ($entry in @(
    @('evaluation/export.py','export.py'), @('evaluation/data/posts.json','posts.json'),
    @('evaluation/data/grid.json','grid.json'),
    @('scripts/seed_images/relabel_posts_catalog.py','relabel_posts_catalog.py'),
    @('scripts/seed_images/category_keywords.json','category_keywords.json'),
    @('Favi-BE/Favi-BE.API/seed/catalogs/real-posts-catalog.json','catalog.json'))) {
    Invoke-Bounded docker @('cp',$entry[0],"favi-vector-api:/tmp/c30/$($entry[1])")
}
Invoke-Bounded docker @('exec','favi-vector-api','python','/tmp/c30/export.py') 180
Invoke-Bounded docker @('cp','favi-vector-api:/tmp/c30/snapshot.json','evaluation/data/snapshot.json')
Invoke-Bounded docker @('cp','favi-vector-api:/tmp/c30/manifest.json','evaluation/data/manifest.json')
