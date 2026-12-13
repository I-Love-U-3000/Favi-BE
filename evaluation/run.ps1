param([switch]$RefreshSnapshot)
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path $PSScriptRoot)
. "$PSScriptRoot/process.ps1"
$env:DOCKER_CONFIG = Join-Path $PWD '.docker-local'
& "$PSScriptRoot/export.ps1" -Refresh:$RefreshSnapshot
Invoke-Bounded docker @('exec','favi-vector-api','python','-c','import matplotlib') 30
Invoke-Bounded dotnet @('run','--configuration','Release','--project','Favi-BE/tools/Favi-BE.Evaluation','--',"$PSScriptRoot") 7200
Invoke-Bounded docker @('exec','favi-vector-api','mkdir','-p','/tmp/c30')
Invoke-Bounded docker @('cp','evaluation/plot.py','favi-vector-api:/tmp/c30/plot.py')
Invoke-Bounded docker @('cp','evaluation/results','favi-vector-api:/tmp/c30/')
Invoke-Bounded docker @('cp','evaluation/data/manifest.json','favi-vector-api:/tmp/c30/manifest.json')
Invoke-Bounded docker @('cp','document/evaluation/README.md','favi-vector-api:/tmp/c30/README.md')
Invoke-Bounded docker @('exec','favi-vector-api','python','/tmp/c30/plot.py') 120
foreach ($name in @('baseline.png','alpha_tau.png','lambda.png')) {
    Invoke-Bounded docker @('cp',"favi-vector-api:/tmp/c30/results/$name","evaluation/results/$name")
}
Invoke-Bounded docker @('cp','favi-vector-api:/tmp/c30/README.md','document/evaluation/README.md')
Write-Host 'C30 complete: 3 seeds, CSV, PNG and README tables. Stack left running.'
