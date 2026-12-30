param([switch]$CheckOnly)
$ErrorActionPreference = 'Stop'
Add-Type -Path "$PSScriptRoot\Fisher.cs" -ReferencedAssemblies System.Drawing

$cfg = New-Object FisherConfig
$json = Get-Content -Raw "$PSScriptRoot\config.json" | ConvertFrom-Json
foreach ($p in $json.PSObject.Properties) {
    if ($p.Name -eq 'FishColor') { $cfg.FishColor = [Convert]::ToInt32($p.Value, 16) }
    else { $cfg.($p.Name) = $p.Value }
}
if ($CheckOnly) { return $cfg }
$first = $false
$lock = New-Object Threading.Mutex $true, 'FischAutoFisher', ([ref]$first)
if (-not $first) { 'The auto fisher is already running. Close it first.'; return }
(New-Object Fisher $cfg, $PSScriptRoot).Run()
