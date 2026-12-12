#Requires -Version 7.0
# Build a throwaway Inno fixture. Never install it, trust its key or sign product files.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'code_signing.ps1')
$root = Split-Path -Parent $PSScriptRoot
$compiler = Join-Path $root '.tools/inno-setup/7.1.0/ISCC.exe'
& (Join-Path $PSScriptRoot 'prepare_inno.ps1') -VerifyOnly -CompilerPath $compiler
$tool = Get-Cad2NcSignTool
$temp = Join-Path $root ('build/signing-test-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
$key = [Security.Cryptography.RSA]::Create(2048)
$cert = $null
try {
    $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new(
        'CN=Untrusted signing test.invalid', $key, [Security.Cryptography.HashAlgorithmName]::SHA256,
        [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $usage = [Security.Cryptography.OidCollection]::new()
    [void]$usage.Add([Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.3'))
    $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($usage, $false))
    $cert = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-1), [DateTimeOffset]::UtcNow.AddMinutes(15))
    $rejected = $false
    try { $null = Get-Cad2NcSigner $cert.Thumbprint }
    catch {
        if ($_.Exception.Message -notlike '*code signing certificate with private key*') { throw }
        $rejected = $true
    }
    if (!$rejected) { throw 'An unprovisioned key was accepted by the production path.' }
    $keyFile = Join-Path $temp 'temporary test.pfx'
    [IO.File]::WriteAllBytes($keyFile, $cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pfx))
    $testSigner = [pscustomobject]@{
        Tool = $tool
        Arguments = @('sign','/fd','SHA256','/f',('$q' + $keyFile.Replace('$','$$') + '$q'))
    }
    $script = Join-Path $temp 'fixture.iss'
    $fixture = @'
[Setup]
AppName=Disposable signature fixture
AppVersion=1
DefaultDirName={tmp}\Unused
PrivilegesRequired=lowest
SignTool=cad2nc
SignedUninstaller=yes
SetupArchitecture=x64
OutputBaseFilename=fixture
[Code]
function InitializeSetup: Boolean;
begin
  Result := False;
end;
'@
    [IO.File]::WriteAllText($script, $fixture, [Text.UTF8Encoding]::new($true))
    $output = @(& $compiler "/O$temp" (Get-Cad2NcInnoSignOption $testSigner) $script 2>&1)
    if ($LASTEXITCODE -ne 0) { throw "Signing integration failed. $($output -join ' ')" }
    $signed = Get-AuthenticodeSignature -LiteralPath (Join-Path $temp 'fixture.exe')
    if ($null -eq $signed.SignerCertificate -or $signed.SignerCertificate.Thumbprint -ne $cert.Thumbprint -or
        $signed.Status -eq 'Valid') { throw 'Fixture did not carry the expected untrusted test signature.' }
    Write-Host 'PASS signing integration. Inno used the disposable key, which Windows did not trust.'
} finally {
    if ($cert) { $cert.Dispose() }
    $key.Dispose()
    $resolved = [IO.Path]::GetFullPath($temp)
    if ([IO.Path]::GetDirectoryName($resolved) -eq (Join-Path $root 'build') -and
        [IO.Path]::GetFileName($resolved) -match '^signing-test-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
