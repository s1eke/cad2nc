# Invoked by capture_doc_screenshots.ps1 -CheckWorkbench, using its isolated profile and test-owned window.
function Find-WorkbenchName($Window, [string]$Name, [switch]$IncludePopup) {
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $Name)
    $element = $Window.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
    if ($null -eq $element -and $IncludePopup) {
        $owner = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $Window.Current.ProcessId)
        $element = [Windows.Automation.AutomationElement]::RootElement.FindFirst([Windows.Automation.TreeScope]::Descendants,
            [Windows.Automation.AndCondition]::new($owner, $condition))
    }
    return $element
}

function Set-WorkbenchNumber($Window, $Instance, [string]$Id, [string]$Value) {
    $box = Find-Id $Window $Instance $Id
    $edit = $box.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit))
    if ($null -eq $edit) { $edit = $box }
    Write-Host "Input $Id via $($edit.Current.ClassName) $($edit.Current.AutomationId)"
    if ($edit.Current.IsKeyboardFocusable) { $edit.SetFocus() }
    $pattern = $edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $pattern.SetValue($Value)
    Start-Sleep -Milliseconds 200
    (Find-Id $Window $Instance 'ModeSwitchButton').SetFocus()
    Start-Sleep -Milliseconds 1050
}

function Invoke-WorkbenchChecks {
    $twoBoards = Join-Path $qaRoot '加工 预览 双板.dxf'
    $board2 = @(
        '0','LWPOLYLINE','8','SHEET','90','4','70','1',
        '10','2000','20','0','10','3220','20','0','10','3220','20','2440','10','2000','20','2440',
        '0','LWPOLYLINE','8','PARTS','90','4','70','1',
        '10','2080','20','100','10','2600','20','100','10','2600','20','1960','10','2080','20','1960'
    )
    $fixture = $dxfLines[0..($dxfLines.Count-5)] + $board2 + @('0','ENDSEC','0','EOF')
    [IO.File]::WriteAllLines($twoBoards, [string[]]$fixture, [Text.Encoding]::ASCII)
    $profile = Join-Path $qaRoot 'profile-checks'
    Write-CleanSettings $profile 'Light' $false 0.38
    $instance = Start-App $profile $twoBoards
    try {
        $window = Get-UiRoot $instance
        Resize-Window $instance 1440 900
        $hero = Find-Id $window $instance 'SimpleHeroActionButton'
        if (!$hero.Current.IsEnabled) { throw 'Input drawing is not ready.' }
        if ([Globalization.CultureInfo]::CurrentCulture.NumberFormat.NumberDecimalSeparator -eq '.') {
            Set-WorkbenchNumber $window $instance 'SimpleCuttingDepthBox' '-0,1'
            if ($hero.Current.IsEnabled) { throw 'Ambiguous numeric input enabled generation.' }
            Set-WorkbenchNumber $window $instance 'SimpleCuttingDepthBox' '-0.1'
            if (!$hero.Current.IsEnabled) { throw 'Corrected numeric input did not restore generation.' }
            Write-Host 'PASS ambiguous and corrected NumberBox input'
        }
        Invoke-Id $window $instance 'SimpleHeroActionButton'
        Start-Sleep -Milliseconds 1800
        if ($hero.Current.Name -ne '查看导出清单（2）') { throw "Unexpected generation state $($hero.Current.Name)" }
        Invoke-Id $window $instance 'SimpleHeroActionButton'
        Start-Sleep -Milliseconds 900
        $confirm = Find-WorkbenchName $window '确认导出' -IncludePopup
        $cancel = Find-WorkbenchName $window '取消' -IncludePopup
        if ($null -eq $confirm -or $null -eq $cancel) { throw 'No export manifest.' }
        Activate-Element $cancel
        Start-Sleep -Milliseconds 500
        if (Get-ChildItem -LiteralPath $qaRoot -Filter '*.nc') { throw 'Cancel wrote an NC file.' }
        Write-Host 'PASS two-board manifest and cancel'
        Invoke-Id $window $instance 'SimpleHeroActionButton'
        Start-Sleep -Milliseconds 900
        Activate-Element (Find-WorkbenchName $window '确认导出' -IncludePopup)
        $deadline = [DateTime]::UtcNow.AddSeconds(15)
        do {
            Start-Sleep -Milliseconds 300
            $files = @(Get-ChildItem -LiteralPath $qaRoot -Filter '*.nc' -File)
        } until ($files.Count -ge 2 -or [DateTime]::UtcNow -gt $deadline)
        if ($files.Count -ne 2 -or @($files | Where-Object { $_.Length -lt 100 }).Count) { throw 'Two programs were not exported.' }
        if ((Get-FileHash -LiteralPath $files[0].FullName).Hash -eq (Get-FileHash -LiteralPath $files[1].FullName).Hash) {
            throw 'Distinct boards exported identical programs.'
        }
        Write-Host 'PASS two-board confirmation and independent NC files'
        Invoke-Id $window $instance 'SimplePrintLabelButton'
        Start-Sleep -Milliseconds 1200
        if ($null -eq (Find-WorkbenchName $window '预览（第一张）' -IncludePopup) -or
            $null -eq (Find-WorkbenchName $window '扫码核对订单' -IncludePopup)) {
            throw 'The real label preview and QR caption must both be visible.'
        }
        Save-Shot $instance 'label-preview.png'
        Activate-Element (Find-WorkbenchName $window '取消' -IncludePopup)
        Start-Sleep -Milliseconds 700
        Write-Host 'PASS multi-board label preview and cancellation before system printing'
        Invoke-Id $window $instance 'ModeSwitchButton'
        Start-Sleep -Milliseconds 700
        $verified = 0
        foreach ($width in @(899,900,1099,1100,1199,1200)) {
            Resize-Window $instance $width 860
            $bounds = New-Object Cad2NcDocShotNative2+RECT
            if (![Cad2NcDocShotNative2]::GetClientRect($instance.Handle, [ref]$bounds)) { throw 'Cannot inspect the workbench client area.' }
            $dpi = [Cad2NcDocShotNative2]::GetDpiForWindow($instance.Handle)
            if (!$dpi) { throw 'Cannot inspect the workbench DPI.' }
            $actual = ($bounds.Right - $bounds.Left) * 96.0 / $dpi
            if ($actual -lt $width -or $actual -ge $width + 1) {
                if ($RequireAllWidths) { throw "Requested $width DIP, measured $actual DIP at $dpi DPI." }
                Write-Host "SKIP $width DIP (the guest limited the client to $actual DIP)"
                continue
            }
            $filename = Find-Id $window $instance 'WorkbenchFileHeading'
            if ($null -eq $filename -or $filename.Current.Name -ne [IO.Path]::GetFileName($twoBoards) -or
                $filename.Current.IsOffscreen -or $filename.Current.BoundingRectangle.Width -le 0) {
                throw "Missing drawing name at $width DIP."
            }
            Write-Host "PASS context at $actual DIP ($dpi DPI)"
            $verified++
        }
        if ($verified -lt 2) { throw 'Not enough room to exercise both sides of the narrow window threshold.' }
        Resize-Window $instance 1440 900
        Invoke-Id $window $instance 'OpenResultsButton'
        Start-Sleep -Milliseconds 1100
        $boards = Find-Id $window $instance 'BatchBoardList'
        $items = $boards.FindAll([Windows.Automation.TreeScope]::Children,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::ListItem))
        if ($items.Count -ne 2) { throw 'Expected two motherboard programs.' }
        Activate-Element $items[1]
        Start-Sleep -Milliseconds 700
        if ($null -eq (Find-WorkbenchName $window '复制机床代码')) { throw 'Missing NC source after board pick.' }
        Write-Host 'PASS batch selection and NC preview'
    } catch {
        Write-Host $_.ScriptStackTrace
        try {
            Save-Shot $instance 'workbench-failure.png'
            $owned = Get-UiRoot $instance
            $elements = $owned.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition)
            foreach ($element in $elements) {
                $state = $element.Current
                if (!$state.IsOffscreen -and $state.AutomationId -match 'Button|CuttingDepth|FileHeading|BatchBoard|InputBox|Error') {
                    Write-Host "$($state.AutomationId) '$($state.Name)' enabled=$($state.IsEnabled)"
                }
            }
        } catch { Write-Warning "Could not record the application state: $_" }
        throw
    } finally { Stop-Safely $instance }
}
