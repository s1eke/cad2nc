<#
.SYNOPSIS
Captures fresh CAD2NC documentation screenshots from a live Windows desktop.
.DESCRIPTION
Launches dist/CAD2NC/CAD2NC.exe with an isolated temporary CAD2NC_SETTINGS_DIRECTORY and
clean, generic output paths (no personal username), locates the real WinUIDesktopWin32WindowClass
HWND (avoiding UAC_InputIndicatorOverlayWnd), and saves crisp PNG screenshots into docs/images/.
Run with PowerShell 5.1 or PowerShell 7:
    powershell -ExecutionPolicy Bypass -File scripts/capture_doc_screenshots.ps1
#>
[CmdletBinding()]
param(
    [string]$Executable = 'dist/CAD2NC/CAD2NC.exe',
    [string]$OutputDirectory = 'docs/images'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$workspace = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$exe = if ([IO.Path]::IsPathRooted($Executable)) { [IO.Path]::GetFullPath($Executable) } else { [IO.Path]::GetFullPath((Join-Path $workspace $Executable)) }
$outDir = if ([IO.Path]::IsPathRooted($OutputDirectory)) { [IO.Path]::GetFullPath($OutputDirectory) } else { [IO.Path]::GetFullPath((Join-Path $workspace $OutputDirectory)) }
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Executable not found: $exe. Build the app first." }
New-Item -ItemType Directory -Path $outDir -Force | Out-Null

$qaRoot = Join-Path $workspace ('build\doc-screenshots-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $qaRoot -Force | Out-Null

# Clean, warning-free synthetic cabinet DXF (1220x2440 sheet, 2 parts, 1 rect opening, 1 circular hole)
$demoDxf = Join-Path $qaRoot 'cabinet_panel_demo.dxf'
$dxfLines = @(
    '0','SECTION','2','HEADER',
    '9','$ACADVER','1','AC1015',
    '9','$INSUNITS','70','4',
    '0','ENDSEC',
    '0','SECTION','2','TABLES',
    '0','TABLE','2','LAYER','70','2',
    '0','LAYER','2','SHEET','70','0','62','7','6','CONTINUOUS',
    '0','LAYER','2','PARTS','70','0','62','7','6','CONTINUOUS',
    '0','ENDTAB',
    '0','ENDSEC',
    '0','SECTION','2','ENTITIES',
    '0','LWPOLYLINE','8','SHEET','90','4','70','1',
    '10','0','20','0','10','1220','20','0','10','1220','20','2440','10','0','20','2440',
    '0','LWPOLYLINE','8','PARTS','90','4','70','1',
    '10','80','20','100','10','600','20','100','10','600','20','1960','10','80','20','1960',
    '0','LWPOLYLINE','8','PARTS','90','4','70','1',
    '10','200','20','1200','10','480','20','1200','10','480','20','1780','10','200','20','1780',
    '0','CIRCLE','8','PARTS','10','340','20','620','30','0','40','95',
    '0','LWPOLYLINE','8','PARTS','90','4','70','1',
    '10','680','20','100','10','1140','20','100','10','1140','20','1580','10','680','20','1580',
    '0','ENDSEC',
    '0','EOF'
)
[IO.File]::WriteAllText($demoDxf, ($dxfLines -join "`r`n") + "`r`n", [Text.Encoding]::ASCII)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing
if (-not ('Cad2NcDocShotNative2' -as [type])) {
    Add-Type @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class Cad2NcDocShotNative2 {
    public delegate bool EnumProc(IntPtr hwnd, IntPtr lp);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr lp);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern int GetClassName(IntPtr hwnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr hwnd, int x, int y, int width, int height, bool repaint);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    public static IntPtr FindWinUiMainWindow(uint targetPid) {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, lp) => {
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            if (pid == targetPid && IsWindowVisible(h)) {
                var cls = new StringBuilder(128);
                GetClassName(h, cls, 128);
                if (cls.ToString() == "WinUIDesktopWin32WindowClass") {
                    found = h;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
'@
}
[void][Cad2NcDocShotNative2]::SetProcessDpiAwarenessContext([IntPtr](-4))

function Write-CleanSettings([string]$Dir, [string]$Theme, [bool]$AdvancedMode, [double]$ResultHeightRatio = 0.25) {
    New-Item -ItemType Directory -Path $Dir -Force | Out-Null
    $obj = @{
        schemaVersion = 1
        theme = $Theme
        advancedMode = $AdvancedMode
        taskDirectory = 'C:\CAD2NC\任务'
        ncDirectory = 'C:\CAD2NC\NC'
        ncReviewWidth = 480
        lastView = @{
            leftWidth = 250
            rightWidth = 320
            resultHeightRatio = $ResultHeightRatio
            theme = $Theme
        }
        presets = @()
        recentTasks = @()
    }
    [IO.File]::WriteAllText((Join-Path $Dir 'settings.json'), ($obj | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
}

function Start-App([string]$ProfileDir, [string]$FileArg) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo $exe
    $psi.UseShellExecute = $false
    $psi.WorkingDirectory = Split-Path -Parent $exe
    $psi.EnvironmentVariables['CAD2NC_SETTINGS_DIRECTORY'] = $ProfileDir
    if ($FileArg) { $psi.Arguments = "`"$FileArg`"" }
    $proc = [System.Diagnostics.Process]::Start($psi)
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($proc.HasExited) { throw "CAD2NC exited early ($($proc.ExitCode))" }
        $hwnd = [Cad2NcDocShotNative2]::FindWinUiMainWindow([uint32]$proc.Id)
        if ($hwnd -ne [IntPtr]::Zero) {
            Start-Sleep -Milliseconds 1500
            return @{ Process = $proc; Handle = $hwnd }
        }
        Start-Sleep -Milliseconds 150
    }
    throw 'Timed out waiting for CAD2NC WinUIDesktopWin32WindowClass window.'
}

function Get-UiRoot($Session) {
    return [Windows.Automation.AutomationElement]::FromHandle($Session.Handle)
}

function Find-Id($Win, $Session, [string]$Id) {
    $cond = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), $Id
    $el = $Win.FindFirst([Windows.Automation.TreeScope]::Descendants, $cond)
    if ($null -eq $el) {
        $owned = New-Object Windows.Automation.AndCondition $cond, (New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::ProcessIdProperty), $Session.Process.Id)
        $el = [Windows.Automation.AutomationElement]::RootElement.FindFirst([Windows.Automation.TreeScope]::Descendants, $owned)
    }
    return $el
}

function Activate-Element($El) {
    $p = $null
    if ($El.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$p)) { $p.Invoke(); return }
    if ($El.TryGetCurrentPattern([Windows.Automation.TogglePattern]::Pattern, [ref]$p)) { $p.Toggle(); return }
    if ($El.TryGetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$p)) { $p.Expand(); return }
    if ($El.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern, [ref]$p)) { $p.Select(); return }
    throw "No supported UIA activation pattern on $($El.Current.AutomationId) / $($El.Current.Name)"
}

function Invoke-Id($Win, $Session, [string]$Id, [int]$Seconds = 25) {
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        $el = Find-Id $Win $Session $Id
        if ($null -ne $el -and $el.Current.IsEnabled -and -not $el.Current.IsOffscreen) {
            Activate-Element $el
            return
        }
        Start-Sleep -Milliseconds 200
    }
    throw "Timed out waiting for control: $Id"
}

function Resize-Window($Session, [int]$WidthDip, [int]$HeightDip) {
    $h = $Session.Handle
    [void][Cad2NcDocShotNative2]::ShowWindow($h, 9)
    [void][Cad2NcDocShotNative2]::BringWindowToTop($h)
    [void][Cad2NcDocShotNative2]::SetForegroundWindow($h)
    $dpi = [Cad2NcDocShotNative2]::GetDpiForWindow($h)
    $scale = if ($dpi -gt 0) { $dpi / 96.0 } else { 1.0 }
    $r = New-Object Cad2NcDocShotNative2+RECT
    $c = New-Object Cad2NcDocShotNative2+RECT
    [void][Cad2NcDocShotNative2]::GetWindowRect($h, [ref]$r)
    [void][Cad2NcDocShotNative2]::GetClientRect($h, [ref]$c)
    $bw = ($r.Right - $r.Left) - ($c.Right - $c.Left)
    $bh = ($r.Bottom - $r.Top) - ($c.Bottom - $c.Top)
    $tw = [int][Math]::Ceiling($WidthDip * $scale) + $bw
    $th = [int][Math]::Ceiling($HeightDip * $scale) + $bh
    [void][Cad2NcDocShotNative2]::MoveWindow($h, 24, 24, $tw, $th, $true)
    Start-Sleep -Milliseconds 900
}

function Test-NonBlackBitmap([System.Drawing.Bitmap]$Bmp) {
    for ($iy = 1; $iy -le 9; $iy++) {
        for ($ix = 1; $ix -le 9; $ix++) {
            $px = $Bmp.GetPixel([int]($Bmp.Width * $ix / 10), [int]($Bmp.Height * $iy / 10))
            if ($px.R -gt 8 -or $px.G -gt 8 -or $px.B -gt 8) { return $true }
        }
    }
    return $false
}

function Save-Shot($Session, [string]$FileName) {
    Start-Sleep -Milliseconds 700
    $h = $Session.Handle
    $r = New-Object Cad2NcDocShotNative2+RECT
    [void][Cad2NcDocShotNative2]::GetWindowRect($h, [ref]$r)
    $w = $r.Right - $r.Left
    $hPx = $r.Bottom - $r.Top
    $bmp = New-Object System.Drawing.Bitmap($w, $hPx)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        # Prefer PrintWindow(PW_RENDERFULLCONTENT=2) so overlapping windows never pollute the screenshot
        $dc = $g.GetHdc()
        try { $ok = [Cad2NcDocShotNative2]::PrintWindow($h, $dc, 2) } finally { $g.ReleaseHdc($dc) }
        $captured = $ok -and (Test-NonBlackBitmap $bmp)
        if (-not $captured) {
            [void][Cad2NcDocShotNative2]::SetForegroundWindow($h)
            Start-Sleep -Milliseconds 250
            $dwmRect = New-Object Cad2NcDocShotNative2+RECT
            $hr = [Cad2NcDocShotNative2]::DwmGetWindowAttribute($h, 9, [ref]$dwmRect, [Runtime.InteropServices.Marshal]::SizeOf($dwmRect))
            if ($hr -eq 0) {
                $r = $dwmRect; $w = $r.Right - $r.Left; $hPx = $r.Bottom - $r.Top
                $g.Dispose(); $bmp.Dispose()
                $bmp = New-Object System.Drawing.Bitmap($w, $hPx)
                $g = [System.Drawing.Graphics]::FromImage($bmp)
            }
            $g.CopyFromScreen($r.Left, $r.Top, 0, 0, (New-Object System.Drawing.Size($w, $hPx)))
            $captured = Test-NonBlackBitmap $bmp
        }
        if (-not $captured) {
            throw "Captured frame for $FileName was blank/black."
        }
        # Trim Win11 invisible 7px resize shadow borders (left/right/bottom) if PrintWindow included them
        $client = New-Object Cad2NcDocShotNative2+RECT
        [void][Cad2NcDocShotNative2]::GetClientRect($h, [ref]$client)
        $cw = $client.Right - $client.Left
        $ch = $client.Bottom - $client.Top
        $trimX = [int](($w - $cw) / 2)
        $trimBottom = $hPx - $ch
        if ($trimX -gt 0 -and $trimX -le 12 -and $trimBottom -gt 0 -and $trimBottom -le 12) {
            $cropped = $bmp.Clone((New-Object System.Drawing.Rectangle($trimX, 0, $cw, $ch)), $bmp.PixelFormat)
            try {
                $dest = Join-Path $outDir $FileName
                $cropped.Save($dest, [System.Drawing.Imaging.ImageFormat]::Png)
                Write-Host "SAVED $dest (${cw}x${ch})"
            } finally { $cropped.Dispose() }
        } else {
            $dest = Join-Path $outDir $FileName
            $bmp.Save($dest, [System.Drawing.Imaging.ImageFormat]::Png)
            Write-Host "SAVED $dest (${w}x${hPx})"
        }
    } finally {
        $g.Dispose()
        $bmp.Dispose()
    }
}

function Stop-Safely($Session) {
    if ($null -ne $Session -and $null -ne $Session.Process -and -not $Session.Process.HasExited) {
        try {
            $Session.Process.CloseMainWindow() | Out-Null
            if (-not $Session.Process.WaitForExit(4000)) { $Session.Process.Kill() }
        } catch {}
    }
    Start-Sleep -Milliseconds 400
}

try {
    # 1. Light Theme: Simple Mode, Compact Mode, Advanced Mode, Settings
    $p1 = Join-Path $qaRoot 'profile-light'
    Write-CleanSettings $p1 'Light' $false 0.25
    $s = Start-App $p1 $demoDxf
    try {
        $win = Get-UiRoot $s
        Resize-Window $s 1440 900
        Invoke-Id $win $s 'SimpleHeroActionButton'
        Start-Sleep -Milliseconds 1800
        # Collapse auto-opened results drawer for a clean Simple Mode hero shot
        $previewBtn = Find-Id $win $s 'SimplePreviewNcButton'
        if ($null -ne $previewBtn -and $previewBtn.Current.Name -match '收起') {
            Activate-Element $previewBtn
            Start-Sleep -Milliseconds 600
        }
        Invoke-Id $win $s 'SimpleContourToggleBtn'
        Start-Sleep -Milliseconds 900
        Save-Shot $s 'workbench-simple.png'

        Resize-Window $s 820 860
        Start-Sleep -Milliseconds 700
        Save-Shot $s 'workbench-compact.png'

        Resize-Window $s 1440 900
        Invoke-Id $win $s 'ModeSwitchButton'
        Start-Sleep -Milliseconds 1200
        Save-Shot $s 'workbench-single-page.png'

        $settingsBtn = Find-Id $win $s 'SettingsMenuButton'
        if ($null -eq $settingsBtn -or $settingsBtn.Current.IsOffscreen) {
            Invoke-Id $win $s 'MoreButton'
            Start-Sleep -Milliseconds 500
        }
        Invoke-Id $win $s 'SettingsMenuButton'
        Start-Sleep -Milliseconds 900
        Save-Shot $s 'settings-page.png'
    } finally { Stop-Safely $s }

    # 2. Dark Theme: Advanced Mode + Expanded Results Drawer (NC Code visible) + Stale Result
    $p2 = Join-Path $qaRoot 'profile-dark'
    Write-CleanSettings $p2 'Dark' $true 0.38
    $s = Start-App $p2 $demoDxf
    try {
        $win = Get-UiRoot $s
        Resize-Window $s 1440 900
        Invoke-Id $win $s 'GenerateButton'
        Start-Sleep -Milliseconds 1800
        $ncTab = $win.FindFirst([Windows.Automation.TreeScope]::Descendants, (New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), 'NC 代码'))
        if ($null -eq $ncTab -or $ncTab.Current.IsOffscreen) {
            Invoke-Id $win $s 'OpenResultsButton'
            Start-Sleep -Milliseconds 700
            $ncTab = $win.FindFirst([Windows.Automation.TreeScope]::Descendants, (New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), 'NC 代码'))
        }
        if ($null -ne $ncTab) { Activate-Element $ncTab; Start-Sleep -Milliseconds 600 }
        Save-Shot $s 'workbench-dark.png'

        $cbCond = New-Object Windows.Automation.AndCondition (New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::ControlTypeProperty), ([Windows.Automation.ControlType]::CheckBox)), (New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), '参与加工')
        $check = $win.FindFirst([Windows.Automation.TreeScope]::Descendants, $cbCond)
        if ($null -ne $check) { Activate-Element $check; Start-Sleep -Milliseconds 1000 }
        Save-Shot $s 'stale-result.png'
    } finally { Stop-Safely $s }

    # 3. Read-Only NC Side-by-Side Reader
    $p3 = Join-Path $qaRoot 'profile-nc'
    Write-CleanSettings $p3 'Light' $true 0.25
    $s = Start-App $p3 (Join-Path $workspace 'examples\lnc_sheet_mm-2.9.0.nc')
    try {
        $win = Get-UiRoot $s
        Resize-Window $s 1440 900
        Start-Sleep -Milliseconds 1600
        # If expanded to full-width code view, switch back to side-by-side preview + code
        $backPreview = $win.FindFirst([Windows.Automation.TreeScope]::Descendants, (New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), '返回预览'))
        if ($null -ne $backPreview -and -not $backPreview.Current.IsOffscreen) {
            Activate-Element $backPreview
            Start-Sleep -Milliseconds 900
        }
        Save-Shot $s 'nc-reader.png'
    } finally { Stop-Safely $s }

    Write-Host 'All 2.9.0 documentation screenshots updated successfully!'
} finally {
    Remove-Item -LiteralPath $qaRoot -Recurse -Force -ErrorAction SilentlyContinue
}
