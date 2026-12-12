#Requires -Version 7.0
[CmdletBinding()]
param(
    [string]$PublishDirectory = 'dist/CAD2NC',
    [string]$InstallerPath,
    [switch]$RequireTrusted
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'code_signing.ps1')
$root = Split-Path -Parent $PSScriptRoot
$publish = [IO.Path]::GetFullPath($PublishDirectory, $root)
if (!(Test-Path -LiteralPath (Join-Path $publish 'CAD2NC.exe') -PathType Leaf)) { throw 'Missing CAD2NC.exe.' }
$rows = @(Get-Cad2NcSignatureInventory $publish)
if ($InstallerPath) {
    $setup = [IO.Path]::GetFullPath($InstallerPath, $root)
    $signature = Get-AuthenticodeSignature -LiteralPath $setup
    $rows += [pscustomobject]@{
        File = [IO.Path]::GetFileName($setup)
        Status = $signature.Status.ToString()
        Type = $signature.SignatureType.ToString()
    }
}
foreach ($group in $rows | Group-Object Status,Type) { Write-Host "$($group.Name): $($group.Count)" }
$issues = @($rows | Where-Object Status -ne 'Valid')
foreach ($issue in $issues) { Write-Host "$($issue.Status)  $($issue.File)" }
if ($issues.Count -and $RequireTrusted) { throw "$($issues.Count) untrusted or unsigned file(s)." }
if ($issues.Count) { Write-Warning 'Unsigned or untrusted files may be blocked by Windows Smart App Control.' }
else { Write-Host 'All inspected signatures are valid on this computer.' }
