#Requires -Version 7.0
# Shared by build, Inno compilation and the read-only signature audit.
# No certificates are imported and no trust or computer policy is modified.
function Get-Cad2NcSignTool {
    $root = Split-Path -Parent $PSScriptRoot
    $assets = Get-Content -Raw -LiteralPath (Join-Path $root 'src/Cad2Nc.App/obj/project.assets.json') | ConvertFrom-Json -AsHashtable
    $sdk = @($assets.libraries.GetEnumerator() | Where-Object Key -Like 'Microsoft.Windows.SDK.BuildTools/*')
    if ($sdk.Count -ne 1) { throw 'Restore the pinned Windows SDK build tools first.' }
    foreach ($folder in $assets.packageFolders.Keys) {
        $path = Join-Path $folder $sdk[0].Value.path
        if (!(Test-Path -LiteralPath $path -PathType Container)) { continue }
        $tool = Get-ChildItem -LiteralPath $path -Recurse -File -Filter signtool.exe |
            Where-Object { $_.Directory.Name -eq 'x64' } | Select-Object -First 1
        if (!$tool) { continue }
        $signature = Get-AuthenticodeSignature -LiteralPath $tool.FullName
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(^|, )O=Microsoft Corporation(,|$)') {
            throw 'The SDK signing tool does not have a valid Microsoft signature.'
        }
        return $tool.FullName
    }
    throw 'The Windows SDK x64 signtool.exe was not found.'
}

function Get-Cad2NcSigner([string]$Thumbprint) {
    if ($Thumbprint -notmatch '\A[0-9A-Fa-f]{40}\z') { throw 'Supply a 40-hex-digit CurrentUser\My certificate thumbprint.' }
    $certificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$Thumbprint" -ErrorAction SilentlyContinue
    if (!$certificate -or !$certificate.HasPrivateKey -or $certificate.Subject -eq $certificate.Issuer -or
        $certificate.EnhancedKeyUsageList.ObjectId -notcontains '1.3.6.1.5.5.7.3.3' -or !$certificate.Verify()) {
        throw 'A current, trusted, non-self-signed code signing certificate with private key is required in CurrentUser\My.'
    }
    # /sha1 identifies the certificate. File and RFC 3161 timestamp digests use SHA-256.
    [pscustomobject]@{
        Tool = Get-Cad2NcSignTool
        Thumbprint = $certificate.Thumbprint
        Arguments = @('sign','/s','My','/sha1',$certificate.Thumbprint,'/fd','SHA256','/tr','http://timestamp.digicert.com','/td','SHA256')
    }
}

function Get-Cad2NcInnoSignOption($Signer) {
    $toolPath = $Signer.Tool.Replace('$','$$')
    return '/Scad2nc=$q' + $toolPath + '$q ' + ($Signer.Arguments -join ' ') + ' $f'
}

function Assert-Cad2NcPublisher([string]$File, $Signer) {
    $sig = Get-AuthenticodeSignature -LiteralPath $File
    if ($sig.Status -ne 'Valid' -or $sig.SignatureType -ne 'Authenticode' -or
        $sig.SignerCertificate.Thumbprint -ne $Signer.Thumbprint -or !$sig.TimeStamperCertificate) {
        throw "Publisher, signature or timestamp verification failed: $File"
    }
    & $Signer.Tool verify /q /pa /all /tw $File
    if ($LASTEXITCODE -ne 0) { throw "SignTool verification failed: $File" }
}

function Get-Cad2NcSignatureInventory([string]$Directory) {
    $root = (Resolve-Path -LiteralPath $Directory -ErrorAction Stop).Path
    foreach ($file in Get-ChildItem -LiteralPath $root -Recurse -File -Force) {
        if ($file.Extension -notin '.exe','.dll','.winmd','.ocx','.pyd','.msi','.ps1') { continue }
        $sig = Get-AuthenticodeSignature -LiteralPath $file.FullName
        [pscustomobject]@{
            File = [IO.Path]::GetRelativePath($root, $file.FullName)
            Status = $sig.Status.ToString()
            Type = $sig.SignatureType.ToString()
        }
    }
}

function Invoke-Cad2NcPayloadSigning([string]$Directory, $Signer) {
    # Limit our signature to the built product and the reviewed, locked dependencies.
    # Never replace a publisher's existing signature or sign an unrecognized file.
    $allowed = @('CAD2NC.exe','CAD2NC.dll','Cad2Nc.Application.dll','Cad2Nc.Core.dll',
        'ACadSharp.dll','NetTopologySuite.dll','QRCoder.dll')
    $pending = @(Get-Cad2NcSignatureInventory $Directory | Where-Object Status -ne 'Valid')
    foreach ($item in $pending) {
        if ($item.Status -ne 'NotSigned' -or $item.File -notin $allowed) {
            throw "Review this file before signing: $($item.File) ($($item.Status))"
        }
    }
    foreach ($item in $pending) {
        $path = Join-Path $Directory $item.File
        # Always sign a fresh copy. The SDK may have hard-linked a staging file.
        $copy = Join-Path $Directory (([Guid]::NewGuid().ToString('N')) + [IO.Path]::GetExtension($path))
        [IO.File]::Copy($path, $copy)
        try {
            $options = $Signer.Arguments
            & $Signer.Tool @options $copy
            if ($LASTEXITCODE -ne 0) { throw "Signing failed: $($item.File)" }
            Assert-Cad2NcPublisher $copy $Signer
            [IO.File]::Move($copy, $path, $true)
        } finally {
            if ([IO.File]::Exists($copy)) { [IO.File]::Delete($copy) }
        }
    }
    Assert-Cad2NcSignedPayload $Directory $Signer
}

function Assert-Cad2NcSignedPayload([string]$Directory, $Signer) {
    foreach ($item in Get-Cad2NcSignatureInventory $Directory) {
        if ($item.Status -ne 'Valid') { throw "Invalid or missing signature: $($item.File)" }
    }
    foreach ($name in 'CAD2NC.exe','CAD2NC.dll','Cad2Nc.Application.dll','Cad2Nc.Core.dll') {
        Assert-Cad2NcPublisher (Join-Path $Directory $name) $Signer
    }
}
