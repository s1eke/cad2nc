#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InstallerPath,
    [switch]$StaticOnly,
    [switch]$HostedRunner,
    [switch]$CheckUpgrade,
    [switch]$CheckInstalledWorkbench
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$workspacePrefix = [IO.Path]::GetFullPath($projectRoot).TrimEnd('\') + '\'

function Assert-WorkspacePath([string]$Path) {
    $resolved = [IO.Path]::GetFullPath($Path, $projectRoot)
    if (-not $resolved.StartsWith($workspacePrefix, [StringComparison]::OrdinalIgnoreCase)) { throw "Test path is outside the workspace: $resolved" }
    return $resolved
}

$installer = Assert-WorkspacePath $InstallerPath
if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) { throw "Installer not found: $installer" }
$expected = (Get-Content -LiteralPath ($installer + '.sha256') -Raw).Split(' ', [StringSplitOptions]::RemoveEmptyEntries)[0]
$actual = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash
if ($expected -notmatch '^[a-fA-F0-9]{64}$' -or $actual -ne $expected) { throw 'Installer SHA-256 sidecar does not match.' }
$metadata = [Diagnostics.FileVersionInfo]::GetVersionInfo($installer)
if ($metadata.ProductName.Trim() -ne 'CAD2NC' -or $metadata.ProductVersion.Trim() -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') { throw 'Unexpected installer product metadata.' }
$script = Get-Content -LiteralPath (Join-Path $projectRoot 'installer/CAD2NC.iss') -Raw
foreach ($required in @('(?m)^AppId=CAD2NC\r?$', '(?m)^PrivilegesRequired=lowest\r?$', '(?m)^AppMutex=Local\\CAD2NC\.Gui\.InstallLock\r?$', '(?m)^SetupMutex=Local\\CAD2NC\.Setup\.InstallLock\r?$', '(?m)^CloseApplications=no\r?$', '(?m)^UsePreviousAppDir=yes\r?$', '(?m)^UsePreviousTasks=yes\r?$', '(?m)^UsePreviousGroup=yes\r?$')) {
    if ($script -notmatch $required) { throw "Installer safety contract changed: $required" }
}
if ($script -match '(?im)^\[(Registry|InstallDelete|UninstallDelete)\]') { throw 'Review newly added registry or deletion actions before running installer validation.' }
$iconEntries = @($script -split '\r?\n' | Where-Object { $_ -match '^Name: "\{user(programs|desktop)\}' })
if ($iconEntries.Count -ne 2 -or @($iconEntries | Where-Object { $_ -notmatch 'Check: not WizardNoIcons' }).Count -ne 0) {
    throw 'The no-shortcuts test mode must explicitly skip every user shortcut.'
}
foreach ($required in @('RegKeyExists\(HKCU64, Cad2NcUninstallKey\)', 'RegQueryStringValue\(HKCU64, Cad2NcUninstallKey, ''DisplayVersion''', 'function InitializeSetup: Boolean;', 'function PrepareToInstall\(var NeedsRestart: Boolean\): String;', 'if InstallMode = imDowngrade then Result := DowngradeMessage;', 'SuppressibleMsgBox\(DowngradeMessage', 'PageID = wpSelectTasks', 'GetVersionNumbersString.*CAD2NC\.exe', 'GetVersionNumbersString.*CAD2NC\.dll')) {
    if ($script -notmatch $required) { throw "Installer mode contract changed: $required" }
}
foreach ($required in @('(?s)function InitializeSetup: Boolean;.*?DetectInstallation\(''''\);', 'RestoredDirectory := WizardForm\.PrevAppDir;', 'DetectInstallation\(RestoredDirectory\);', 'if PreviousDirectory <> '''' then begin', '(?s)function PrepareToInstall\(var NeedsRestart: Boolean\): String;.*?DetectInstallation\(WizardDirValue\);')) {
    if ($script -notmatch $required) { throw "Installer directory fallback contract changed: $required" }
}
if ($script -match 'DetectInstallation\(ExpandConstant') { throw 'Startup must not infer an installed version from the default program directory.' }
Write-Host "Static checks passed: product $($metadata.ProductVersion.Trim()), SHA-256, per-user install, GUI/setup locks, no forced close, no data deletion, /NOICONS, and offline installer mode guards."
if ($StaticOnly) { return }

# Do not trust USERNAME, USERPROFILE or LOCALAPPDATA: Codex may expose the
# owner's environment while executing under a sandbox token. Query the real
# token and the actual registry handle before allowing ANY installation.
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
// Read the Unicode link directly, including on runners with a non-Chinese ANSI code page.
public static class Cad2NcInstallerShortcut {
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink {}
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int count, IntPtr findData, uint flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int count);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int count);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int count);
    }
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)]
    private static extern uint GetLongPathName(string path, StringBuilder result, int count);
    private static string Expand(string value) {
        var result = new StringBuilder(32768);
        var path = Environment.ExpandEnvironmentVariables(value);
        uint length = GetLongPathName(path, result, result.Capacity);
        return length > 0 && length < result.Capacity ? result.ToString() : path;
    }
    public static string[] Read(string file) {
        object obj = new ShellLink();
        try {
            ((System.Runtime.InteropServices.ComTypes.IPersistFile)obj).Load(file, 0);
            var link = (IShellLinkW)obj;
            var path = new StringBuilder(32768);
            var dir = new StringBuilder(32768);
            var args = new StringBuilder(32768);
            link.GetPath(path, path.Capacity, IntPtr.Zero, 0);
            link.GetWorkingDirectory(dir, dir.Capacity);
            link.GetArguments(args, args.Capacity);
            return new[] { Expand(path.ToString()), Expand(dir.ToString()), args.ToString() };
        } finally { Marshal.FinalReleaseComObject(obj); }
    }
}
public static class Cad2NcInstallerRegistryIdentity {
    [DllImport("advapi32.dll")] static extern int RegOpenCurrentUser(int desired, out IntPtr key);
    [DllImport("advapi32.dll")] static extern int RegCloseKey(IntPtr key);
    [DllImport("ntdll.dll")] static extern int NtQueryKey(IntPtr key, int kind, IntPtr buffer, int length, out int resultLength);
    public static string CurrentUserPath() {
        IntPtr key;
        int error = RegOpenCurrentUser(0x20019, out key);
        if (error != 0) throw new InvalidOperationException("RegOpenCurrentUser failed: " + error);
        try {
            int length;
            NtQueryKey(key, 3, IntPtr.Zero, 0, out length);
            if (length < 4) throw new InvalidOperationException("Cannot resolve HKCU registry identity.");
            IntPtr buffer = Marshal.AllocHGlobal(length);
            try {
                int result = NtQueryKey(key, 3, buffer, length, out length);
                if (result != 0) throw new InvalidOperationException("NtQueryKey failed: " + result);
                return Marshal.PtrToStringUni(IntPtr.Add(buffer, 4), Marshal.ReadInt32(buffer) / 2);
            } finally { Marshal.FreeHGlobal(buffer); }
        } finally { RegCloseKey(key); }
    }
}
'@
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$registryIdentity = [Cad2NcInstallerRegistryIdentity]::CurrentUserPath()
$expectedRegistryIdentity = '\Registry\User\' + $identity.User.Value
$sandbox = $identity.Name -match '\\CodexSandbox(Online|Offline)$'
if ($HostedRunner) {
    # Opt in on a disposable GitHub-hosted VM only. Keep the real token,
    # HKCU, profile, workspace and existing-install guards on every path.
    $sandbox = $env:GITHUB_ACTIONS -eq 'true' -and $env:CAD2NC_RUNNER_KIND -eq 'github-hosted' -and
        $env:RUNNER_OS -eq 'Windows' -and $identity.Name -match '\\runneradmin$' -and
        $env:GITHUB_WORKSPACE -and [IO.Path]::GetFullPath($env:GITHUB_WORKSPACE).TrimEnd('\') -eq $projectRoot
}
if (!$sandbox -or $registryIdentity -ne $expectedRegistryIdentity) {
    throw "Installation test refused: token=$($identity.Name), HKCU=$registryIdentity. Requires an isolated sandbox account with its own SID hive; no install or registry mutation was performed."
}
$profile = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
if ([IO.Path]::GetFileName($profile.TrimEnd('\')) -ne ($identity.Name -split '\\')[-1]) {
    throw "Installation test refused: profile $profile does not belong to $($identity.Name). No installation was performed."
}
$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\CAD2NC_is1'
if (Test-Path -LiteralPath $uninstallKey) { throw 'An installation already exists in this sandbox hive; it will not be changed.' }
$shortcuts = @()
if ($HostedRunner -and $CheckUpgrade) {
    foreach ($folder in [Environment+SpecialFolder]::DesktopDirectory, [Environment+SpecialFolder]::Programs) {
        $directory = [Environment]::GetFolderPath($folder)
        if (!$directory.StartsWith($profile.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Shortcut folder is not owned by the disposable profile.' }
        $link = Join-Path $directory 'CAD2NC.lnk'
        if (Test-Path -LiteralPath $link) { throw 'Existing shortcut in test account. Refusing to change it.' }
        $shortcuts += $link
    }
}
$existingGuiLock = $null
if ([Threading.Mutex]::TryOpenExisting('Local\CAD2NC.Gui.InstallLock', [ref]$existingGuiLock)) {
    $existingGuiLock.Dispose()
    throw 'CAD2NC is running in this session; stop it normally before installer validation.'
}
$testRoot = Assert-WorkspacePath (Join-Path $projectRoot ('build/install-smoke-' + [Guid]::NewGuid().ToString('N')))
$installDirectory = Assert-WorkspacePath (Join-Path $testRoot '中文 空格 安装')
$tempDirectory = Assert-WorkspacePath (Join-Path $testRoot 'temp')
New-Item -ItemType Directory -Force -Path $testRoot,$tempDirectory | Out-Null

function Invoke-TestProcess([string]$Executable, [string[]]$Arguments, [switch]$ExpectFailure) {
    $executablePath = Assert-WorkspacePath $Executable
    $start = [Diagnostics.ProcessStartInfo]::new($executablePath)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WindowStyle = 'Hidden'
    $start.WorkingDirectory = Split-Path -Parent $executablePath
    $start.Environment['TEMP'] = $tempDirectory
    $start.Environment['TMP'] = $tempDirectory
    [void]$start.Environment.Remove('DOTNET_ROOT')
    [void]$start.Environment.Remove('DOTNET_ROOT_X64')
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    if (-not $process.WaitForExit(60000)) { $process.Kill($true); throw 'Installer validation process timed out.' }
    if ($ExpectFailure) {
        if ($process.ExitCode -eq 0) { throw 'Setup unexpectedly accepted a blocked operation.' }
    } elseif ($process.ExitCode -ne 0) { throw "Installer validation failed (exit $($process.ExitCode)). Logs: $testRoot" }
}

$previous = $null
if ($CheckUpgrade) {
    # Pin the exact public predecessor, independent of today's 'latest' tag.
    $previous = Join-Path $testRoot 'CAD2NC-Setup-2.9.1-x64.exe'
    Invoke-WebRequest -Uri 'https://github.com/s1eke/cad2nc/releases/download/v2.9.1/CAD2NC-Setup-2.9.1-x64.exe' -OutFile $previous -TimeoutSec 150
    if ((Get-FileHash -LiteralPath $previous -Algorithm SHA256).Hash -ne 'a41195f848b4a39769b5e656777a3d21475a364ae22ba604f75af19740fe79be' -or
        [Diagnostics.FileVersionInfo]::GetVersionInfo($previous).ProductVersion.Trim() -ne '2.9.1') {
        throw 'The previous installer is not the pinned CAD2NC v2.9.1 asset.'
    }
    Write-Host 'PASS pinned 2.9.1 installer SHA-256 and metadata'
}

function Assert-InstalledVersion([string]$Version) {
    $installed = Get-ItemProperty -LiteralPath $uninstallKey
    if ($installed.InstallLocation.TrimEnd('\') -ne $installDirectory -or $installed.DisplayVersion -ne $Version) {
        throw "Unexpected install location or version: $($installed.InstallLocation) $($installed.DisplayVersion)"
    }
    foreach ($fileName in 'CAD2NC.exe','CAD2NC.dll') {
        $info = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $installDirectory $fileName))
        if ($info.ProductVersion.Split('+')[0].Trim() -ne $Version) { throw "Installed $fileName does not match $Version." }
    }
}

$installArguments = @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/SP-','/NOICONS','/TASKS=',"/DIR=$installDirectory")
$guiLock = [Threading.Mutex]::new($false, 'Local\CAD2NC.Gui.InstallLock')
try {
    Invoke-TestProcess $installer ($installArguments + "/LOG=$(Join-Path $testRoot 'running-app.log')") -ExpectFailure
    if (Test-Path -LiteralPath (Join-Path $installDirectory 'CAD2NC.exe')) { throw 'The running-app guard modified installation files.' }
} finally { $guiLock.Dispose() }

function Get-TestUninstaller {
    # The Inno suffix may change when a stopped uninstaller is pending deletion.
    # Match only a local file in this test's exact installation, never shell out
    # to a command line taken from the registry.
    $entry = Get-ItemProperty -LiteralPath $uninstallKey
    if ($entry.InstallLocation.TrimEnd('\') -ne $installDirectory) { throw 'Unexpected installation location.' }
    $files = @(Get-ChildItem -LiteralPath $installDirectory -File -Filter 'unins*.exe' |
        Where-Object { $_.Name -match '^unins\d{3,}\.exe$' -and !$_.LinkType -and
            $entry.UninstallString -in $_.FullName, ('"' + $_.FullName + '"') })
    if ($files.Count -ne 1) { throw "No unique test uninstaller matches the registration: $($entry.UninstallString)" }
    Write-Host "Registered test uninstaller: $($files[0].Name)"
    return $files[0].FullName
}

function Assert-SetupMode([string]$LogFile, [int]$Expected) {
    $logPath = Join-Path $testRoot $LogFile
    $logText = Get-Content -LiteralPath $logPath -Raw
    if (!$logText.Contains("CAD2NC mode=$Expected;")) { throw "Expected install mode $Expected in $LogFile." }
    Write-Host "PASS $LogFile mode=$Expected"
}

function Assert-TestShortcuts([bool]$Expected) {
    foreach ($link in $shortcuts) {
        if ((Test-Path -LiteralPath $link -PathType Leaf) -ne $Expected) { throw "Unexpected shortcut state: $link" }
        if (!$Expected) { continue }
        $target, $working, $arguments = [Cad2NcInstallerShortcut]::Read($link)
        if ($target -ne (Join-Path $installDirectory 'CAD2NC.exe') -or ![IO.File]::Exists($target) -or
            $working.TrimEnd('\') -ne $installDirectory -or ![IO.Directory]::Exists($working) -or $arguments) {
            throw "Invalid shortcut $link. Target='$target', working directory='$working', arguments='$arguments', expected installation='$installDirectory'."
        }
    }
    if ($shortcuts.Count) { Write-Host "PASS desktop and Start menu shortcuts present=$Expected" }
}

try {
    Invoke-TestProcess $installer ($installArguments + "/LOG=$(Join-Path $testRoot 'install.log')")
    $current = $metadata.ProductVersion.Trim()
    Assert-InstalledVersion $current
    Assert-SetupMode 'install.log' 0
    Assert-TestShortcuts $false
    Write-Host "PASS clean per-user install $current and running-app guard"
    # Reinstall the same artifact and retain a user-created file that is not
    # part of the installer payload. All mutations remain in this test tree.
    $userFile = Join-Path $installDirectory '用户保存的任务.cad2nc.json'
    [IO.File]::WriteAllText($userFile, '{"test":"preserve-user-file"}')
    Invoke-TestProcess $installer ($installArguments + "/LOG=$(Join-Path $testRoot 'reinstall.log')")
    Assert-InstalledVersion $current
    Assert-SetupMode 'reinstall.log' 2
    Assert-TestShortcuts $false
    if ([IO.File]::ReadAllText($userFile) -cne '{"test":"preserve-user-file"}') { throw 'Reinstallation changed a user-created file.' }
    $summary = Join-Path $testRoot 'installed-smoke.json'
    Invoke-TestProcess (Join-Path $installDirectory 'CAD2NC.exe') @('--convert',(Join-Path $projectRoot 'tests/fixtures/lnc_sheet_mm.dxf'),'--output',(Join-Path $testRoot 'installed-smoke.nc'),'--summary',$summary,'--accept-import-diagnostics')
    $conversion = Get-Content -LiteralPath $summary -Raw | ConvertFrom-Json
    if ($conversion.toolpaths -ne 2 -or $conversion.application_version -ne $current -or
        (Get-FileHash -LiteralPath (Join-Path $testRoot 'installed-smoke.nc')).Hash -ne
        (Get-FileHash -LiteralPath (Join-Path $projectRoot "examples/lnc_sheet_mm-$current.nc")).Hash) {
        throw 'Installed EXE conversion differs from the published fixture.'
    }
    if ($CheckInstalledWorkbench) {
        & (Join-Path $PSScriptRoot 'capture_doc_screenshots.ps1') -Executable (Join-Path $installDirectory 'CAD2NC.exe') -CheckWorkbench -OutputDirectory (Join-Path $testRoot 'ui')
    }
    Invoke-TestProcess (Get-TestUninstaller) @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',"/LOG=$(Join-Path $testRoot 'uninstall.log')")
    if ((Test-Path -LiteralPath $uninstallKey) -or (Test-Path -LiteralPath (Join-Path $installDirectory 'CAD2NC.exe')) -or -not (Test-Path -LiteralPath $userFile)) {
        throw 'Uninstall did not remove its registration/files while preserving user-created files.'
    }
    Write-Host 'PASS reinstall, installed EXE conversion, uninstall and preservation of user data'
    if ($CheckUpgrade) {
        $userHash = (Get-FileHash -LiteralPath $userFile).Hash
        $previousArgs = $installArguments
        if ($shortcuts.Count) {
            $previousArgs = @($installArguments | Where-Object { $_ -notin '/NOICONS','/TASKS=' }) + '/TASKS=desktopicon'
        }
        Invoke-TestProcess $previous ($previousArgs + "/LOG=$(Join-Path $testRoot 'previous.log')")
        Assert-InstalledVersion '2.9.1'
        Assert-TestShortcuts ($shortcuts.Count -gt 0)
        # Inno must restore the previous custom install directory itself.
        $restoreArguments = @($previousArgs | Where-Object { $_ -notlike '/DIR=*' -and $_ -ne '/TASKS=desktopicon' })
        Invoke-TestProcess $installer ($restoreArguments + "/LOG=$(Join-Path $testRoot 'upgrade.log')")
        Assert-InstalledVersion $current
        Assert-SetupMode 'upgrade.log' 1
        Assert-TestShortcuts ($shortcuts.Count -gt 0)
        if ((Get-FileHash -LiteralPath $userFile).Hash -ne $userHash) { throw 'Upgrade changed user data.' }
        Write-Host "PASS upgrade 2.9.1 to $current, previous directory and user data"
        $programHash = (Get-FileHash -LiteralPath (Join-Path $installDirectory 'CAD2NC.exe')).Hash
        Invoke-TestProcess $previous ($installArguments + "/LOG=$(Join-Path $testRoot 'downgrade.log')") -ExpectFailure
        Assert-SetupMode 'downgrade.log' 4
        Assert-TestShortcuts ($shortcuts.Count -gt 0)
        Assert-InstalledVersion $current
        if ((Get-FileHash -LiteralPath (Join-Path $installDirectory 'CAD2NC.exe')).Hash -ne $programHash) {
            throw 'Downgrade changed installed files.'
        }
        Invoke-TestProcess (Get-TestUninstaller) @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',"/LOG=$(Join-Path $testRoot 'uninstall-upgrade.log')")
        if ((Test-Path -LiteralPath $uninstallKey) -or (Test-Path -LiteralPath (Join-Path $installDirectory 'CAD2NC.exe')) -or
            (Get-FileHash -LiteralPath $userFile).Hash -ne $userHash) { throw 'Upgrade uninstall failed.' }
        Assert-TestShortcuts $false
        Write-Host 'PASS downgrade refusal, final uninstall and preservation of user data'
    }
} finally {
    # Cleanup only the installation created above, using its own uninstaller.
    if (Test-Path -LiteralPath $uninstallKey) {
        $remaining = Get-ItemProperty -LiteralPath $uninstallKey
        if ($remaining.InstallLocation.TrimEnd('\') -eq $installDirectory) {
            try { Invoke-TestProcess (Get-TestUninstaller) @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',"/LOG=$(Join-Path $testRoot 'cleanup.log')") }
            catch { Write-Warning "Test-only cleanup failed: $_" }
        }
    }
}
