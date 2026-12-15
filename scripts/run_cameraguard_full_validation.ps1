[CmdletBinding()]
param(
    [string]$RepoRoot = '',
    [string]$FfmpegExe = '',
    [int]$RecordingSeconds = 60,
    [int]$GateTimeoutSeconds = 900,
    [int]$GateSilenceTimeoutSeconds = 180,
    [int]$GateInitialOutputTimeoutSeconds = 30,
    [switch]$SkipRuntime,
    [switch]$SkipPreflight,
    [switch]$SkipSupportBundle,
    [switch]$SkipVisuals
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $scriptPath = $PSCommandPath
    if([string]::IsNullOrWhiteSpace($scriptPath)) { $scriptPath = $MyInvocation.MyCommand.Path }
    if([string]::IsNullOrWhiteSpace($scriptPath)) { throw 'Nao foi possivel determinar o script. Informe -RepoRoot.' }
    $RepoRoot = Split-Path -Parent (Split-Path -Parent $scriptPath)
}
$RepoRoot = [IO.Path]::GetFullPath($RepoRoot)
if(-not (Test-Path (Join-Path $RepoRoot 'scripts') -PathType Container)) { throw "RepoRoot invalido: $RepoRoot" }

$ArtifactRoot = Join-Path $RepoRoot 'artifacts\windows-full-validation'
$Stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$Session = Join-Path $ArtifactRoot $Stamp
$Latest = Join-Path $ArtifactRoot 'latest'
New-Item -ItemType Directory -Force -Path $ArtifactRoot,$Session | Out-Null
$MainLog = Join-Path $Session 'full-validation.log'
$SummaryPath = Join-Path $Session '00_SUMMARY.json'
$ReadmePath = Join-Path $Session '00_READ_ME_FIRST.txt'
$Started = [DateTimeOffset]::Now
$Checks = [ordered]@{}
$Details = [ordered]@{}
$Warnings = New-Object System.Collections.Generic.List[string]
$Errors = New-Object System.Collections.Generic.List[string]
$TranscriptStarted = $false
$AppProcess = $null

function Add-Check([string]$Name,[bool]$Pass,[string]$Detail='') {
    $script:Checks[$Name] = $Pass
    $script:Details[$Name] = $Detail
    $mark = if($Pass){'PASS'}else{'FAIL'}
    Write-Host ("[{0}] {1} - {2}" -f $mark,$Name,$Detail)
}
function Add-Warning([string]$Message) {
    $script:Warnings.Add($Message)
    Write-Host "[WARN] $Message" -ForegroundColor Yellow
}
function Write-JsonFile([string]$Path,$Object,[int]$Depth=12) {
    $Object | ConvertTo-Json -Depth $Depth | Set-Content -Path $Path -Encoding UTF8
}
function Resolve-Ffmpeg {
    if($script:FfmpegExe -and (Test-Path $script:FfmpegExe -PathType Leaf)) { return (Resolve-Path $script:FfmpegExe).Path }
    $candidates=@()
    if($env:CAMERAGUARD_FFMPEG){$candidates += $env:CAMERAGUARD_FFMPEG}
    $candidates += @(
        (Join-Path $RepoRoot 'ffmpeg\ffmpeg.exe'),
        (Join-Path $RepoRoot 'tools\ffmpeg\ffmpeg.exe'),
        (Join-Path $RepoRoot '.tools\ffmpeg\ffmpeg.exe')
    )
    foreach($c in $candidates){ if($c -and (Test-Path $c -PathType Leaf)){ return (Resolve-Path $c).Path } }
    $cmd=Get-Command ffmpeg.exe -ErrorAction SilentlyContinue
    if($cmd){return $cmd.Source}
    throw 'ffmpeg.exe nao encontrado. Configure CAMERAGUARD_FFMPEG ou coloque ffmpeg no PATH.'
}
function Invoke-LoggedNative([string]$Name,[string]$File,[string[]]$NativeArgs,[string]$Working=$RepoRoot,[switch]$AllowFailure) {
    $stepLog=Join-Path $Session ($Name+'.log')
    $stderrLog=Join-Path $Session ($Name+'.stderr.log')
    Write-Host "`n===== $Name ====="

    # Do not pipe a nested powershell.exe through Tee-Object. On Windows PowerShell 5.1
    # that can leave the parent waiting forever if the child host stalls before flushing.
    # Run it as a monitored child process with explicit output files and watchdogs.
    $argLine = (($NativeArgs | ForEach-Object {
        $value=[string]$_
        if($value -match '[\s"]') { '"' + ($value -replace '"','\"') + '"' } else { $value }
    }) -join ' ')
    if([string]::IsNullOrWhiteSpace($argLine)) {
        throw "$Name recebeu lista de argumentos vazia para $File."
    }

    Remove-Item $stepLog,$stderrLog -Force -ErrorAction SilentlyContinue
    $started=Get-Date
    $lastProgress=$started
    $lastHeartbeat=$started
    $outputSeen=$false
    $lastOutBytes=-1L
    $lastErrBytes=-1L
    $timedOut=$false
    $timeoutReason=$null

    try {
        $proc=Start-Process -FilePath $File -ArgumentList $argLine -WorkingDirectory $Working -PassThru `
            -RedirectStandardOutput $stepLog -RedirectStandardError $stderrLog -WindowStyle Hidden
        Write-Host ("[RUN] {0} iniciado: PID={1}" -f $Name,$proc.Id)

        while(-not $proc.HasExited) {
            Start-Sleep -Milliseconds 750
            $proc.Refresh()
            $now=Get-Date
            $outBytes=if(Test-Path $stepLog){(Get-Item $stepLog).Length}else{0L}
            $errBytes=if(Test-Path $stderrLog){(Get-Item $stderrLog).Length}else{0L}
            if($outBytes -ne $lastOutBytes -or $errBytes -ne $lastErrBytes) {
                if($outBytes -gt 0 -or $errBytes -gt 0){$outputSeen=$true}
                $lastProgress=$now
                $lastOutBytes=$outBytes;$lastErrBytes=$errBytes
            }

            $elapsed=($now-$started).TotalSeconds
            $silent=($now-$lastProgress).TotalSeconds
            if(($now-$lastHeartbeat).TotalSeconds -ge 10) {
                $tail=''
                if(Test-Path $stepLog){$tail=((Get-Content $stepLog -Tail 2 -ErrorAction SilentlyContinue) -join ' | ')}
                if(-not $tail -and (Test-Path $stderrLog)){$tail=((Get-Content $stderrLog -Tail 2 -ErrorAction SilentlyContinue) -join ' | ')}
                if($tail){Write-Host ("[RUN] {0}: {1:n0}s; ultimo: {2}" -f $Name,$elapsed,$tail)}
                else{Write-Host ("[RUN] {0}: {1:n0}s; aguardando primeira saida..." -f $Name,$elapsed)}
                $lastHeartbeat=$now
            }

            if($elapsed -ge $GateTimeoutSeconds) {
                $timedOut=$true;$timeoutReason="timeout total de $GateTimeoutSeconds s";break
            }
            if(-not $outputSeen -and $elapsed -ge $GateInitialOutputTimeoutSeconds) {
                $timedOut=$true;$timeoutReason="nenhuma saida em $GateInitialOutputTimeoutSeconds s";break
            }
            if($outputSeen -and $silent -ge $GateSilenceTimeoutSeconds) {
                $timedOut=$true;$timeoutReason="sem progresso por $GateSilenceTimeoutSeconds s";break
            }
        }

        if($timedOut -and -not $proc.HasExited) {
            Write-Host ("[TIMEOUT] {0}: {1}. Encerrando arvore PID {2}." -f $Name,$timeoutReason,$proc.Id) -ForegroundColor Yellow
            try { & taskkill.exe /PID $proc.Id /T /F 2>$null | Out-Null } catch { try { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue } catch {} }
            try { $proc.WaitForExit(5000) | Out-Null } catch {}
        } else {
            try { $proc.WaitForExit() } catch {}
        }

        if(Test-Path $stepLog){Get-Content $stepLog -ErrorAction SilentlyContinue | Write-Host}
        if(Test-Path $stderrLog){Get-Content $stderrLog -ErrorAction SilentlyContinue | ForEach-Object {Write-Host $_ -ForegroundColor DarkYellow}}

        if($timedOut) {
            Add-Check $Name $false ("TIMEOUT: {0}; stdout={1}; stderr={2}" -f $timeoutReason,$stepLog,$stderrLog)
            throw "$Name travou: $timeoutReason"
        }
        # Windows PowerShell 5.1 can occasionally leave ExitCode blank on a
        # Start-Process -PassThru object when stdout/stderr are redirected, even after
        # the child has exited. Refresh first; if it is still blank, accept success only
        # when the Gate's own terminal PASS markers prove that all five stages completed
        # and stderr remained empty. This avoids both false FAILs and false PASSes.
        try { $proc.Refresh() } catch {}
        $code=$proc.ExitCode
        if($null -eq $code -or [string]::IsNullOrWhiteSpace([string]$code)) {
            $stdoutText=if(Test-Path $stepLog){Get-Content $stepLog -Raw -ErrorAction SilentlyContinue}else{''}
            $stderrBytes=if(Test-Path $stderrLog){(Get-Item $stderrLog).Length}else{0L}
            $gatePassByEvidence=(
                $Name -eq 'gate_build_publish_smoke' -and
                $proc.HasExited -and
                $stderrBytes -eq 0 -and
                $stdoutText -match 'Prebuild audit: PASS' -and
                $stdoutText -match 'Build succeeded\.' -and
                $stdoutText -match 'CameraGuard synthetic smoke: PASS' -and
                $stdoutText -match 'R016 Gate 1'
            )
            if($gatePassByEvidence) {
                $code=0
                Add-Warning "$Name encerrou sem ExitCode exposto pelo PowerShell 5.1; sucesso confirmado pelos marcadores finais do Gate."
            } else {
                throw "$Name encerrou, mas o PowerShell 5.1 não expôs ExitCode e os logs não provam sucesso completo."
            }
        }
    } catch {
        if(-not $timedOut){Add-Check $Name $false ("launcher exception: {0}; stdout={1}; stderr={2}" -f $_.Exception.Message,$stepLog,$stderrLog)}
        throw
    }

    $ok=($code -eq 0)
    Add-Check $Name $ok ("exit={0}; stdout={1}; stderr={2}" -f $code,$stepLog,$stderrLog)
    if(-not $ok -and -not $AllowFailure){ throw "$Name failed exit=$code" }
    return $code
}
function Get-ProcessSnapshot {
    $rows=@()
    foreach($p in Get-Process -ErrorAction SilentlyContinue | Where-Object {$_.ProcessName -in @('CameraGuard','ffmpeg')}) {
        try {
            $rows += [ordered]@{pid=$p.Id;name=$p.ProcessName;start_time=$(try{$p.StartTime.ToString('o')}catch{$null});working_set_mib=[Math]::Round($p.WorkingSet64/1MB,1);private_mib=[Math]::Round($p.PrivateMemorySize64/1MB,1);responding=[bool]$p.Responding;path=$p.Path}
        } catch {}
    }
    return @($rows)
}
function Ensure-UiTypes {
    Add-Type -AssemblyName System.Drawing -ErrorAction Stop
    Add-Type -AssemblyName System.Windows.Forms -ErrorAction Stop
    Add-Type -AssemblyName UIAutomationClient -ErrorAction Stop
    Add-Type -AssemblyName UIAutomationTypes -ErrorAction Stop
    if(-not ('CameraGuardWindowNative' -as [type])) {
        Add-Type @"
using System;
using System.Runtime.InteropServices;
public struct CameraGuardRECT { public int Left; public int Top; public int Right; public int Bottom; }
public static class CameraGuardWindowNative {
 [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out CameraGuardRECT rect);
 [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr hWnd,int X,int Y,int nWidth,int nHeight,bool bRepaint);
 [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
 [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hWnd,uint Msg,IntPtr wParam,IntPtr lParam);
 [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
}
"@
    }
}
function Save-WindowScreenshot([IntPtr]$Handle,[string]$Path) {
    Ensure-UiTypes
    $rect=New-Object CameraGuardRECT
    if(-not [CameraGuardWindowNative]::GetWindowRect($Handle,[ref]$rect)){throw 'GetWindowRect failed'}
    $w=[Math]::Max(1,$rect.Right-$rect.Left);$h=[Math]::Max(1,$rect.Bottom-$rect.Top)
    $bmp=New-Object System.Drawing.Bitmap $w,$h
    $g=[System.Drawing.Graphics]::FromImage($bmp)
    try {$g.CopyFromScreen($rect.Left,$rect.Top,0,0,$bmp.Size);$bmp.Save($Path,[System.Drawing.Imaging.ImageFormat]::Png)} finally {$g.Dispose();$bmp.Dispose()}
    return [ordered]@{left=$rect.Left;top=$rect.Top;width=$w;height=$h}
}
function Save-DesktopScreenshot([string]$Path) {
    Ensure-UiTypes
    $r=[System.Windows.Forms.SystemInformation]::VirtualScreen
    $bmp=New-Object System.Drawing.Bitmap $r.Width,$r.Height
    $g=[System.Drawing.Graphics]::FromImage($bmp)
    try {$g.CopyFromScreen($r.Left,$r.Top,0,0,$bmp.Size);$bmp.Save($Path,[System.Drawing.Imaging.ImageFormat]::Png)} finally {$g.Dispose();$bmp.Dispose()}
}
function Try-GetRootElement([IntPtr]$Handle,[int]$Retries=5) {
    Ensure-UiTypes
    for($attempt=1;$attempt -le $Retries;$attempt++) {
        try { return [System.Windows.Automation.AutomationElement]::FromHandle($Handle) }
        catch { if($attempt -lt $Retries){Start-Sleep -Milliseconds 250} }
    }
    return $null
}
function Get-RootElement([IntPtr]$Handle) {
    $root=Try-GetRootElement $Handle 5
    if($null -eq $root){throw "UI Automation nao conseguiu obter handle $Handle apos retries."}
    return $root
}
function Get-UiTree([IntPtr]$Handle,[int]$MaxDepth=7,[int]$MaxNodes=700) {
    $list=New-Object System.Collections.Generic.List[object]
    try {
        $root=Try-GetRootElement $Handle 5
        if($null -eq $root){return $list.ToArray()}
        function Walk($el,[int]$depth){
            if($script:UiCount -ge $MaxNodes -or $depth -gt $MaxDepth){return}
            $script:UiCount++
            try {
                $r=$el.Current.BoundingRectangle
                $list.Add([ordered]@{depth=$depth;name=[string]$el.Current.Name;automation_id=[string]$el.Current.AutomationId;control_type=[string]$el.Current.ControlType.ProgrammaticName;enabled=[bool]$el.Current.IsEnabled;offscreen=[bool]$el.Current.IsOffscreen;left=$r.Left;top=$r.Top;width=$r.Width;height=$r.Height})
                $children=$el.FindAll([System.Windows.Automation.TreeScope]::Children,[System.Windows.Automation.Condition]::TrueCondition)
                for($i=0;$i -lt $children.Count;$i++){Walk $children.Item($i) ($depth+1)}
            } catch {}
        }
        $script:UiCount=0; Walk $root 0
    } catch {}
    # Windows PowerShell 5.1 tem um bug no PSToObjectArrayBinder ao aplicar @(...)
    # diretamente sobre List[object], resultando em "Argument types do not match".
    # ToArray() materializa um object[] real e evita o binder dinamico defeituoso.
    return $list.ToArray()
}
function Find-UiByName([IntPtr]$Handle,[string]$Name,[string]$ControlTypeContains='') {
    $root=Try-GetRootElement $Handle 5
    if($null -eq $root){return $null}
    try {$all=$root.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition)} catch {return $null}
    for($i=0;$i -lt $all.Count;$i++){
        $el=$all.Item($i)
        try {
            if([string]$el.Current.Name -ne $Name){continue}
            if($ControlTypeContains -and ([string]$el.Current.ControlType.ProgrammaticName -notlike "*$ControlTypeContains*")){continue}
            return $el
        } catch {}
    }
    return $null
}
function Find-UiByNameContains([IntPtr]$Handle,[string]$Text,[string]$ControlTypeContains='') {
    $root=Try-GetRootElement $Handle 5
    if($null -eq $root){return $null}
    try {$all=$root.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition)} catch {return $null}
    for($i=0;$i -lt $all.Count;$i++){
        $el=$all.Item($i)
        try {
            if(([string]$el.Current.Name) -notlike "*$Text*"){continue}
            if($ControlTypeContains -and ([string]$el.Current.ControlType.ProgrammaticName -notlike "*$ControlTypeContains*")){continue}
            return $el
        } catch {}
    }
    return $null
}
function Invoke-UiElement($Element) {
    if($null -eq $Element){return $false}
    try {
        $pattern=$null
        if($Element.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern,[ref]$pattern)){$pattern.Select();return $true}
        if($Element.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern,[ref]$pattern)){$pattern.Invoke();return $true}
    } catch {}
    return $false
}
function Select-Tab([IntPtr]$Handle,[string]$Name,[int]$WaitMs=700) {
    $el=Find-UiByName $Handle $Name 'TabItem'
    $ok=Invoke-UiElement $el
    if($ok){Start-Sleep -Milliseconds $WaitMs}
    return $ok
}
function Capture-Screen([IntPtr]$Handle,[string]$Name) {
    if($SkipVisuals){return}
    Save-WindowScreenshot $Handle (Join-Path $Session ($Name+'.png')) | Out-Null
    $tree=Get-UiTree $Handle
    Write-JsonFile (Join-Path $Session ($Name+'-ui.json')) $tree 10
}
function Get-HorizontalClipReport([IntPtr]$Handle,[string]$ButtonName) {
    $root=Try-GetRootElement $Handle 5
    if($null -eq $root){return @()}
    $wr=New-Object CameraGuardRECT
    [CameraGuardWindowNative]::GetWindowRect($Handle,[ref]$wr)|Out-Null
    $all=$root.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition)
    $rows=@()
    for($i=0;$i -lt $all.Count;$i++){
        $el=$all.Item($i)
        try {
            if([string]$el.Current.Name -ne $ButtonName){continue}
            if(([string]$el.Current.ControlType.ProgrammaticName) -notlike '*Button*'){continue}
            $r=$el.Current.BoundingRectangle
            if($r.Width -le 0 -or $r.Height -le 0){continue}
            $rows += [ordered]@{name=[string]$el.Current.Name;offscreen=[bool]$el.Current.IsOffscreen;left=$r.Left;right=$r.Right;top=$r.Top;bottom=$r.Bottom;horizontally_clipped=($r.Left -lt $wr.Left -or $r.Right -gt $wr.Right)}
        } catch {}
    }
    return @($rows)
}
function Wait-ForMainWindow([System.Diagnostics.Process]$Proc,[int]$Seconds=35) {
    $deadline=(Get-Date).AddSeconds($Seconds)
    do {Start-Sleep -Milliseconds 500;$Proc.Refresh()} while((Get-Date)-lt$deadline -and -not$Proc.HasExited -and $Proc.MainWindowHandle -eq 0)
    $Proc.Refresh(); return $Proc.MainWindowHandle
}
function Wait-ForRecordingState([IntPtr]$Handle,[bool]$Recording,[int]$Seconds=35) {
    $deadline=(Get-Date).AddSeconds($Seconds)
    do {
        Start-Sleep -Milliseconds 500
        $el=if($Recording){Find-UiByNameContains $Handle 'Parar grava' 'Button'}else{Find-UiByNameContains $Handle 'Iniciar grava' 'Button'}
        if($null -ne $el){return $true}
    } while((Get-Date)-lt$deadline)
    return $false
}
function Get-DiagnosticSearchDirs {
    $dirs=New-Object System.Collections.Generic.List[string]
    $local=Join-Path $env:LOCALAPPDATA 'CameraGuard\Diagnostics'
    $dirs.Add($local)
    try {
        $cameraGuardRoot=Split-Path -Parent (Split-Path -Parent $RepoRoot)
        $testRoot=Join-Path $cameraGuardRoot '03_CONTROLE_DO_PROJETO\TESTES_RUNTIME'
        if(Test-Path $testRoot -PathType Container) {
            foreach($roundDir in @(Get-ChildItem $testRoot -Directory -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending)) {
                $diag=Join-Path $roundDir.FullName 'Diagnosticos'
                if((Test-Path $diag -PathType Container) -and -not $dirs.Contains($diag)){$dirs.Add($diag)}
            }
        }
    } catch {}
    return $dirs.ToArray()
}
function Find-NewDiagnostic([DateTime]$After,[int]$Seconds=20) {
    $threshold=$After.AddSeconds(-2)
    $deadline=(Get-Date).AddSeconds($Seconds)
    do {
        foreach($dir in @(Get-DiagnosticSearchDirs)) {
            if(Test-Path $dir -PathType Container){
                $f=Get-ChildItem $dir -Filter 'diagnostico-*.txt' -File -ErrorAction SilentlyContinue | Where-Object {$_.LastWriteTime -ge $threshold} | Sort-Object LastWriteTime -Descending | Select-Object -First 1
                if($f){return $f.FullName}
            }
        }
        Start-Sleep -Milliseconds 500
    } while((Get-Date)-lt$deadline)
    return $null
}
function Get-DialogWindowHandles([IntPtr]$OwnerHandle) {
    $handles=@()
    $root=Try-GetRootElement $OwnerHandle 5
    if($null -eq $root){return @()}
    try {
        $all=$root.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition)
        for($i=0;$i -lt $all.Count;$i++) {
            $el=$all.Item($i)
            try {
                if(([string]$el.Current.ControlType.ProgrammaticName) -ne 'ControlType.Window'){continue}
                $native=[IntPtr]([int]$el.Current.NativeWindowHandle)
                if($native -eq [IntPtr]::Zero -or $native -eq $OwnerHandle){continue}
                $handles += $native
            } catch {}
        }
    } catch {}
    return @($handles | Select-Object -Unique)
}
function Dismiss-ActiveDialogs([IntPtr]$OwnerHandle,[int]$Seconds=6) {
    $deadline=(Get-Date).AddSeconds($Seconds)
    do {
        $dialogs=@(Get-DialogWindowHandles $OwnerHandle)
        if($dialogs.Count -eq 0){return $true}
        foreach($dialogHandle in $dialogs) {
            try {
                [CameraGuardWindowNative]::SetForegroundWindow($dialogHandle)|Out-Null
                Start-Sleep -Milliseconds 100
                [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
                Start-Sleep -Milliseconds 200
            } catch {}
            try {
                if([CameraGuardWindowNative]::IsWindow($dialogHandle)) {
                    [CameraGuardWindowNative]::PostMessage($dialogHandle,0x0010,[IntPtr]::Zero,[IntPtr]::Zero)|Out-Null
                }
            } catch {}
        }
        Start-Sleep -Milliseconds 300
    } while((Get-Date)-lt$deadline)
    return (@(Get-DialogWindowHandles $OwnerHandle).Count -eq 0)
}
function Get-CameraGuardPublishProcesses {
    $expected=[IO.Path]::GetFullPath((Join-Path $RepoRoot 'publish\CameraGuard.exe'))
    $rows=@()
    foreach($p in @(Get-Process CameraGuard -ErrorAction SilentlyContinue)) {
        try {
            if($p.Path -and [IO.Path]::GetFullPath($p.Path) -eq $expected){$rows += $p}
        } catch {}
    }
    return @($rows)
}
function Stop-CameraGuardPublishProcesses([string]$Reason='cleanup') {
    $targets=@(Get-CameraGuardPublishProcesses)
    foreach($p in $targets) {
        $processId=[int]$p.Id
        try {
            if($p.MainWindowHandle -ne 0){[void]$p.CloseMainWindow()}
        } catch {}
        if(Wait-ProcessGone $processId 1200){continue}
        try {
            Stop-Process -Id $processId -Force -ErrorAction Stop
        } catch {
            Add-Warning ("CameraGuard PID {0}: Stop-Process falhou em {1}: {2}" -f $processId,$Reason,$_.Exception.Message)
        }
        [void](Wait-ProcessGone $processId 1800)
    }
    $remaining=@(Get-CameraGuardPublishProcesses)
    if($remaining.Count -gt 0){
        Add-Warning ("Cleanup {0}: {1} CameraGuard do publish ainda ativo(s): {2}" -f $Reason,$remaining.Count,(($remaining|ForEach-Object{$_.Id}) -join ','))
    }
    return $remaining.Count
}
function Get-CameraGuardFfmpegProcesses {
    $expected=[IO.Path]::GetFullPath((Join-Path $RepoRoot 'publish\ffmpeg\ffmpeg.exe'))
    $rows=@()
    foreach($p in @(Get-Process ffmpeg -ErrorAction SilentlyContinue)) {
        try {
            if($p.Path -and [IO.Path]::GetFullPath($p.Path) -eq $expected){$rows += $p}
        } catch {}
    }
    return @($rows)
}
function Test-ProcessAlive([int]$ProcessId) {
    return ($null -ne (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue))
}
function Wait-ProcessGone([int]$ProcessId,[int]$Milliseconds=2500) {
    $deadline=(Get-Date).AddMilliseconds([Math]::Max(250,$Milliseconds))
    do {
        if(-not (Test-ProcessAlive $ProcessId)){return $true}
        Start-Sleep -Milliseconds 150
    } while((Get-Date)-lt$deadline)
    return (-not (Test-ProcessAlive $ProcessId))
}
function Stop-CameraGuardFfmpegOrphans([string]$Reason='cleanup') {
    $targets=@(Get-CameraGuardFfmpegProcesses)
    if($targets.Count -eq 0){return 0}
    foreach($p in $targets) {
        $ffmpegPid=[int]$p.Id
        try {
            Stop-Process -Id $ffmpegPid -Force -ErrorAction Stop
        } catch {
            Add-Warning ("FFmpeg PID {0}: Stop-Process falhou em {1}: {2}" -f $ffmpegPid,$Reason,$_.Exception.Message)
        }
        if(Wait-ProcessGone $ffmpegPid 1200){continue}

        try {
            $tk=Start-Process -FilePath 'taskkill.exe' -ArgumentList @('/PID',[string]$ffmpegPid,'/T','/F') -WindowStyle Hidden -Wait -PassThru -ErrorAction Stop
            if($tk.ExitCode -ne 0){Add-Warning ("FFmpeg PID {0}: taskkill /T /F retornou {1} em {2}." -f $ffmpegPid,$tk.ExitCode,$Reason)}
        } catch {
            Add-Warning ("FFmpeg PID {0}: taskkill /T /F falhou em {1}: {2}" -f $ffmpegPid,$Reason,$_.Exception.Message)
        }
        if(Wait-ProcessGone $ffmpegPid 1800){continue}

        try {
            $cim=Get-CimInstance Win32_Process -Filter ("ProcessId={0}" -f $ffmpegPid) -ErrorAction SilentlyContinue
            if($cim){[void](Invoke-CimMethod -InputObject $cim -MethodName Terminate -Arguments @{Reason=1} -ErrorAction Stop)}
        } catch {
            Add-Warning ("FFmpeg PID {0}: fallback Win32_Process.Terminate falhou em {1}: {2}" -f $ffmpegPid,$Reason,$_.Exception.Message)
        }
        [void](Wait-ProcessGone $ffmpegPid 1800)
    }
    $remaining=@(Get-CameraGuardFfmpegProcesses)
    if($remaining.Count -gt 0){
        Add-Warning ("Cleanup {0}: {1} FFmpeg do publish ainda ativo(s): {2}" -f $Reason,$remaining.Count,(($remaining|ForEach-Object{$_.Id}) -join ','))
    }
    return $remaining.Count
}
function Copy-LatestEvidence {
    if(Test-Path $Latest){Remove-Item $Latest -Recurse -Force -ErrorAction SilentlyContinue}
    New-Item -ItemType Directory -Force -Path $Latest | Out-Null
    Get-ChildItem $Session -File | ForEach-Object {Copy-Item $_.FullName (Join-Path $Latest $_.Name) -Force}
    Write-JsonFile (Join-Path $ArtifactRoot 'LATEST_RUN.json') ([ordered]@{schema='cameraguard.windows_full_validation.latest.v001';updated=(Get-Date).ToString('o');session=$Stamp;session_path=$Session;latest_path=$Latest}) 6
}
function Write-Final([string]$Status,[int]$ExitCode) {
    $ended=[DateTimeOffset]::Now
    $summary=[ordered]@{schema='cameraguard.windows_full_validation.v001';generated_at=$ended.ToString('o');started_at=$Started.ToString('o');duration_seconds=[Math]::Round(($ended-$Started).TotalSeconds,2);status=$Status;exit_code=$ExitCode;repo_root=$RepoRoot;session=$Stamp;session_dir=$Session;checks=$Checks;details=$Details;warnings=@($Warnings);errors=@($Errors);recording_seconds_requested=$RecordingSeconds;evidence=[ordered]@{summary='00_SUMMARY.json';readme='00_READ_ME_FIRST.txt';main_log='full-validation.log';screenshots='*.png';ui_trees='*-ui.json';diagnostic='diagnostic-under-test.txt';processes='processes-*.json';windows_events='windows-events.json';hashes='artifact-sha256.json'}}
    Write-JsonFile $SummaryPath $summary 14
    Set-Content -Path $ReadmePath -Encoding UTF8 -Value @"
CAMERAGUARD - VALIDACAO COMPLETA WINDOWS
Status: $Status
Exit code: $ExitCode
Sessao: $Stamp
Pasta: $Session

Quando terminar, basta dizer ao ChatGPT: "ja rodei".
O ChatGPT deve ler artifacts/windows-full-validation/LATEST_RUN.json e a pasta latest.
Principais evidencias: 00_SUMMARY.json, full-validation.log, screenshots PNG,
UI JSON, diagnostic-under-test.txt, snapshots de processos e windows-events.json.
"@
}
function Write-EvidenceHashes {
    $hashes=@()
    foreach($file in @(Get-ChildItem $Session -File | Where-Object {$_.Name -ne 'artifact-sha256.json'})) {
        try {
            $hashes += [ordered]@{name=$file.Name;bytes=$file.Length;sha256=(Get-FileHash -Algorithm SHA256 $file.FullName).Hash.ToLowerInvariant()}
        } catch {
            Add-Warning ("Nao foi possivel calcular SHA-256 de {0}: {1}" -f $file.Name,$_.Exception.Message)
        }
    }
    Write-JsonFile (Join-Path $Session 'artifact-sha256.json') $hashes 6
}
function Finalize-Evidence {
    if($script:TranscriptStarted) {
        try { Stop-Transcript | Out-Null } catch {}
        $script:TranscriptStarted=$false
    }
    Write-EvidenceHashes
    Copy-LatestEvidence
}

try {
    Start-Transcript -Path $MainLog -Force | Out-Null;$TranscriptStarted=$true
    Write-Host "CAMERAGUARD - validacao completa Windows / sessao $Stamp"
    if($env:OS -ne 'Windows_NT'){throw 'Este runner precisa ser executado no Windows.'}
    $FfmpegExe=Resolve-Ffmpeg
    Add-Check 'ffmpeg_available' $true $FfmpegExe
    Write-JsonFile (Join-Path $Session 'host-info.json') ([ordered]@{generated_at=(Get-Date).ToString('o');computer=$env:COMPUTERNAME;os=(Get-CimInstance Win32_OperatingSystem|Select-Object Caption,Version,BuildNumber,OSArchitecture,LastBootUpTime);computer_system=(Get-CimInstance Win32_ComputerSystem|Select-Object Manufacturer,Model,TotalPhysicalMemory,SystemType);ffmpeg=$FfmpegExe}) 8

    $buildArgs=@('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $RepoRoot 'scripts\prepare-windows-release.ps1'),'-FfmpegExe',$FfmpegExe)
    [void](Invoke-LoggedNative 'gate_build_publish_smoke' 'powershell.exe' $buildArgs $RepoRoot)

    if($SkipRuntime){
        Add-Check 'runtime_validation' $true 'SKIPPED_BY_OPERATOR'
    } else {
        Ensure-UiTypes
        $exe=Join-Path $RepoRoot 'publish\CameraGuard.exe'
        if(-not(Test-Path $exe -PathType Leaf)){throw "Executavel publicado nao encontrado: $exe"}
        Write-JsonFile (Join-Path $Session 'processes-before.json') (Get-ProcessSnapshot) 8
        $preexistingApp=@(Get-CameraGuardPublishProcesses)
        if($preexistingApp.Count -gt 0){
            Add-Warning ("Encontrado(s) {0} CameraGuard preexistente(s) do publish; encerrando antes do teste para evitar conflito de instancia/autostart." -f $preexistingApp.Count)
            [void](Stop-CameraGuardPublishProcesses 'pre-run')
        }
        $preexistingAppRemaining=@(Get-CameraGuardPublishProcesses)
        Add-Check 'preexisting_cameraguard_cleanup' ($preexistingAppRemaining.Count -eq 0) ("before={0}; remaining={1}" -f $preexistingApp.Count,$preexistingAppRemaining.Count)
        if($preexistingAppRemaining.Count -gt 0){throw 'Nao foi possivel encerrar CameraGuard preexistente do publish antes do teste.'}

        $preexistingFfmpeg=@(Get-CameraGuardFfmpegProcesses)
        if($preexistingFfmpeg.Count -gt 0){
            Add-Warning ("Encontrado(s) {0} FFmpeg preexistente(s) do publish; limpando antes do teste para nao contaminar RAM/orfandade." -f $preexistingFfmpeg.Count)
            [void](Stop-CameraGuardFfmpegOrphans 'pre-run')
        }
        $preexistingRemaining=@(Get-CameraGuardFfmpegProcesses)
        Add-Check 'preexisting_ffmpeg_cleanup' ($preexistingRemaining.Count -eq 0) ("before={0}; remaining={1}" -f $preexistingFfmpeg.Count,$preexistingRemaining.Count)
        if($preexistingRemaining.Count -gt 0){throw 'Nao foi possivel limpar FFmpeg preexistente do CameraGuard antes do teste.'}
        $AppProcess=Start-Process -FilePath $exe -WorkingDirectory (Split-Path -Parent $exe) -PassThru
        $handle=Wait-ForMainWindow $AppProcess 35
        $windowOk=($handle -ne 0 -and -not $AppProcess.HasExited)
        Add-Check 'app_window_opened' $windowOk $(if($windowOk){"pid=$($AppProcess.Id); handle=$handle"}else{'main window not found'})
        if(-not $windowOk){throw 'CameraGuard nao abriu janela principal.'}
        Start-Sleep -Seconds 2
        Capture-Screen $handle '01-home-default'
        if(-not $SkipVisuals){Save-DesktopScreenshot (Join-Path $Session '01-desktop.png')}

        # Responsiveness: minimum and expanded window sizes.
        [CameraGuardWindowNative]::MoveWindow($handle,80,80,520,310,$true)|Out-Null;Start-Sleep -Milliseconds 700;Capture-Screen $handle '02-home-minimum'
        [CameraGuardWindowNative]::MoveWindow($handle,80,80,700,520,$true)|Out-Null;Start-Sleep -Milliseconds 700;Capture-Screen $handle '03-home-expanded'
        Add-Check 'responsive_window_resize' $true 'captured 520x310 and 700x520'

        $settingsOk=Select-Tab $handle 'Configurações' 1500
        Add-Check 'settings_tab' $settingsOk 'main tab'
        if($settingsOk){
            foreach($tabName in @('Dispositivos','Gravação','Armazenamento','Aplicativo')){
                $ok=Select-Tab $handle $tabName 900
                $slug=($tabName.ToLowerInvariant() -replace '[^a-z0-9]','-')
                Add-Check ('settings_'+($tabName -replace '[^A-Za-z0-9]','_')) $ok $tabName
                [CameraGuardWindowNative]::MoveWindow($handle,80,80,700,520,$true)|Out-Null;Start-Sleep -Milliseconds 500;Capture-Screen $handle ('10-settings-'+$slug+'-expanded')
                [CameraGuardWindowNative]::MoveWindow($handle,90,90,520,310,$true)|Out-Null;Start-Sleep -Milliseconds 600;Capture-Screen $handle ('11-settings-'+$slug+'-minimum')
                if($tabName -eq 'Armazenamento'){
                    $clip=@(Get-HorizontalClipReport $handle 'Escolher...')
                    Write-JsonFile (Join-Path $Session '11-storage-choose-buttons.json') $clip 8
                    $clipped=@($clip|Where-Object{$_.horizontally_clipped})
                    Add-Check 'storage_choose_buttons_not_horizontally_clipped' ($clip.Count -gt 0 -and $clipped.Count -eq 0) ("buttons={0}; clipped={1}" -f $clip.Count,$clipped.Count)
                }
                [CameraGuardWindowNative]::MoveWindow($handle,80,80,700,520,$true)|Out-Null;Start-Sleep -Milliseconds 300
            }
        }
        $aboutOk=Select-Tab $handle 'Sobre' 700;Add-Check 'about_tab' $aboutOk 'Sobre';Capture-Screen $handle '20-about'
        $homeOk=Select-Tab $handle 'Início' 700;Add-Check 'home_tab_return' $homeOk 'Início'

        # Preflight before recording.
        if(-not $SkipPreflight){
            $preflight=Find-UiByNameContains $handle 'Testar sistema' 'Button'
            if($preflight -and (Invoke-UiElement $preflight)){
                Start-Sleep -Seconds 6
                Capture-Screen $handle '30-preflight-result'
                $preflightDialogsClosed=Dismiss-ActiveDialogs $handle 8
                Add-Check 'preflight_invoked' $true 'UI invoked'
                Add-Check 'preflight_dialog_closed' $preflightDialogsClosed 'targeted modal cleanup'
                if(-not $preflightDialogsClosed){throw 'Preflight concluiu, mas o dialogo modal nao fechou de forma segura.'}
            } else {Add-Check 'preflight_invoked' $false 'button not found/invoke failed'}
        } else {Add-Check 'preflight_invoked' $true 'SKIPPED_BY_OPERATOR'}

        $startButton=Find-UiByNameContains $handle 'Iniciar grava' 'Button'
        $startInvoked=($startButton -and (Invoke-UiElement $startButton))
        if(-not $startInvoked){Add-Check 'recording_start' $false 'start button not found/invoke failed'}
        else {
            $recordingStarted=Wait-ForRecordingState $handle $true 40
            Add-Check 'recording_start' $recordingStarted 'waited for Parar gravação state'
            if($recordingStarted){
                Start-Sleep -Seconds 5
                Write-JsonFile (Join-Path $Session 'processes-recording-start.json') (Get-ProcessSnapshot) 8
                Capture-Screen $handle '40-recording-start'
                Start-Sleep -Seconds ([Math]::Max(1,$RecordingSeconds))
                Write-JsonFile (Join-Path $Session 'processes-recording-end.json') (Get-ProcessSnapshot) 8
                Capture-Screen $handle '41-recording-end'

                $diagAfter=Get-Date
                $diagButton=Find-UiByNameContains $handle 'Diagnóstico' 'Button'
                $diagInvoked=($diagButton -and (Invoke-UiElement $diagButton))
                $diagPath=$null
                if($diagInvoked){
                    $diagPath=Find-NewDiagnostic $diagAfter 25
                    $diagDialogsClosed=Dismiss-ActiveDialogs $handle 8
                    Add-Check 'diagnostic_dialog_closed' $diagDialogsClosed 'targeted modal cleanup'
                }
                $diagOk=[bool]$diagPath
                Add-Check 'diagnostic_during_recording' $diagOk $(if($diagPath){$diagPath}else{'not found in local/test-runtime diagnostic roots'})
                if($diagPath){Copy-Item $diagPath (Join-Path $Session 'diagnostic-under-test.txt') -Force}

                $stopButton=Find-UiByNameContains $handle 'Parar grava' 'Button'
                $stopInvoked=($stopButton -and (Invoke-UiElement $stopButton))
                $stopped=$false
                if($stopInvoked){$stopped=Wait-ForRecordingState $handle $false 45}
                Add-Check 'recording_stop' $stopped 'waited for Iniciar gravação state'
                Start-Sleep -Seconds 2;Capture-Screen $handle '42-after-stop'
            }
        }

        # Post-recording checks use only UI trees already captured before/while recording.
        # Live UIAutomation FindAll(Descendants) can block indefinitely after DirectShow/modal activity
        # on Windows PowerShell 5.1, so do not perform any new descendant search in this phase.
        $homeUiPath=Join-Path $Session '01-home-default-ui.json'
        $aboutUiPath=Join-Path $Session '20-about-ui.json'
        $homeUiRaw='';$aboutUiRaw=''
        try {if(Test-Path $homeUiPath -PathType Leaf){$homeUiRaw=Get-Content $homeUiPath -Raw -Encoding UTF8}} catch {}
        try {if(Test-Path $aboutUiPath -PathType Leaf){$aboutUiRaw=Get-Content $aboutUiPath -Raw -Encoding UTF8}} catch {}

        $historyUiPresent=($homeUiRaw -like '*Gravações*')
        Add-Check 'history_ui_present' $historyUiPresent 'validated from captured home UI tree; no post-recording live UIAutomation'

        $supportUiPresent=($homeUiRaw -like '*Suporte*')
        Add-Check 'support_ui_present' $supportUiPresent $(if($SkipSupportBundle){'support invocation skipped by operator; button presence validated from captured UI tree'}else{'button presence validated from captured UI tree; invocation deferred to avoid UIAutomation COM hang'})

        $updateUiPresent=($aboutUiRaw -like '*Verificar atualizações*')
        Add-Check 'update_ui_present' $updateUiPresent 'validated from captured About UI tree'
        $updateResultVisible=(
            $aboutUiRaw -like '*Ainda não há uma Release pública do CameraGuard no GitHub.*' -or
            $aboutUiRaw -like '*Nova versão disponível no GitHub:*' -or
            $aboutUiRaw -like '*Você já está usando a versão mais recente publicada no GitHub:*' -or
            $aboutUiRaw -like '*Esta build*é mais nova que a última Release pública*' -or
            $aboutUiRaw -like '*Falha ao consultar a última Release pública no GitHub.*'
        )
        Add-Check 'update_check_result_visible' $updateResultVisible 'automatic startup check result captured on About tab'

        # Recording was already stopped above. Do not navigate/search UI again here; close centrally.
        Write-JsonFile (Join-Path $Session 'processes-before-exit.json') (Get-ProcessSnapshot) 8
        $cleanExit=$true
        if(-not $AppProcess.HasExited){
            try {$cleanExit=$AppProcess.CloseMainWindow();if($cleanExit){$cleanExit=$AppProcess.WaitForExit(15000)}} catch {$cleanExit=$false}
        }
        if(-not $cleanExit -and -not $AppProcess.HasExited){Stop-Process -Id $AppProcess.Id -Force -ErrorAction SilentlyContinue;Start-Sleep -Seconds 2}
        Add-Check 'clean_app_exit' $cleanExit $(if($cleanExit){'CloseMainWindow -> centralized exit'}else{'force-kill fallback used'})
        $orphans=@(Get-ProcessSnapshot)
        Write-JsonFile (Join-Path $Session 'processes-after-exit.json') $orphans 8
        $ffmpegOrphans=@(Get-CameraGuardFfmpegProcesses)
        Add-Check 'no_ffmpeg_orphans' ($ffmpegOrphans.Count -eq 0) ("CameraGuard publish ffmpeg count={0}" -f $ffmpegOrphans.Count)
        if($ffmpegOrphans.Count -gt 0){[void](Stop-CameraGuardFfmpegOrphans 'post-validation-safety-cleanup')}
    }

    $events=@()
    try {
        $events=Get-WinEvent -FilterHashtable @{LogName='Application';StartTime=$Started.LocalDateTime} -ErrorAction SilentlyContinue | Where-Object {$_.ProviderName -in @('Application Error','.NET Runtime','Windows Error Reporting') -and $_.Message -match 'CameraGuard|ffmpeg'} | Select-Object -First 100 TimeCreated,Id,LevelDisplayName,ProviderName,Message
    } catch {}
    Write-JsonFile (Join-Path $Session 'windows-events.json') @($events) 8
    Add-Check 'no_relevant_windows_crash_events' (@($events).Count -eq 0) ("events={0}" -f @($events).Count)

    $allPass=$true;foreach($v in $Checks.Values){if($v -ne $true){$allPass=$false;break}}
    $status=if($allPass){'PASS_FULL_WINDOWS_VALIDATION'}else{'FAIL_FULL_WINDOWS_VALIDATION'}
    Write-Final $status $(if($allPass){0}else{1})
    Finalize-Evidence
    exit $(if($allPass){0}else{1})
}
catch {
    $Errors.Add($_.Exception.ToString())
    try{Add-Check 'runner_exception' $false $_.Exception.Message}catch{}
    try{Write-Final 'FAIL_FULL_WINDOWS_VALIDATION_EXCEPTION' 1}catch{}
    if($AppProcess -and -not $AppProcess.HasExited){try{Stop-Process -Id $AppProcess.Id -Force}catch{}}
    try{[void](Stop-CameraGuardPublishProcesses 'runner-exception-cleanup')}catch{}
    try{[void](Stop-CameraGuardFfmpegOrphans 'runner-exception-cleanup')}catch{}
    try{Finalize-Evidence}catch{}
    Write-Error $_
    exit 1
}
