# The Scene recording of Volley (Hapbeat Studio's Scene tab; the demo page's PV is cut from it): a scripted player in
# VolleyBlock-codex.unity (the 6 v 6 match at level 2: receive; then the alternating turns: a spike turn and
# a block turn) rendered at a fixed 30 fps, 1280x720, from the player's eye (no sound, nothing sent to Hapbeat devices;
# VolleyHapticRecord, which fails if a take never fires its cues), with every sound the game starts (as the player would
# hear it) in Saved\HapticViewer\game-audio.jsonl. It writes the recording log and frames under
# Saved\HapticRecord, then `hapbeat-helper scene session` (hapbeat-scene.json) checks the log against the cue table
# (Assets\GloveBallDemo\Haptics\volley-cues.json) and builds Saved\HapticViewer (open Hapbeat Studio's Scene tab and pick
# this project folder).
# Needs ffmpeg with libx264 (on PATH, or -Ffmpeg <path>) and hapbeat-helper with the scene commands (on PATH, or
# HAPBEAT_HELPER). Close the Unity Editor on this project first. In the workspace, link the private hand meshes first
# (tools\link-workspace.ps1); without them the public placeholder hands are drawn. -EngineRoot is passed by the
# launcher (Unreal) and ignored.
param([string]$Unity=$(if($env:GLOVEBALL_UNITY){$env:GLOVEBALL_UNITY}else{'M:\GameEngine\Unity\Editor\6000.0.59f2\Editor\Unity.exe'}),
    [string]$Ffmpeg='ffmpeg', [switch]$KeepFrames, [int]$TimeoutMinutes=40, [string]$EngineRoot)
$ErrorActionPreference='Stop'
$projectRoot=Split-Path $PSScriptRoot
$lock=Join-Path $projectRoot 'Temp\UnityLockfile'
if(Test-Path $lock) {
    try { $s=[IO.File]::Open($lock,'Open','ReadWrite','None'); $s.Close() }
    catch { throw 'The project is open in another Unity Editor (Temp\UnityLockfile is locked). Close it first.' }
}
$log=Join-Path $projectRoot 'Saved\Logs\HapticRecord.log'
New-Item -ItemType Directory -Force (Split-Path $log) | Out-Null
# The run turns the XR loader start off in memory; restore these bytes if Unity writes them on exit.
$guarded=@('Assets\XR\XRGeneralSettingsPerBuildTarget.asset','ProjectSettings\TimeManager.asset')
$backups=@{}
foreach($g in $guarded) { $backups[$g]=[IO.File]::ReadAllBytes((Join-Path $projectRoot $g)) }
# With graphics (the frames are rendered), without -quit (play mode; the recording exits the editor itself).
# Batch mode without -gbHapticsLive switches the Hapbeat SDK off (DemoHapticsGate).
$arguments=@('-batchmode','-projectPath',('"'+$projectRoot+'"'),'-buildTarget','Win64','-executeMethod','GloveBallDemo.Editor.VolleyHapticRecord.Run','-logFile',('"'+$log+'"'))
$proc=Start-Process -FilePath $Unity -ArgumentList $arguments -WindowStyle Hidden -PassThru
try {
    if(!$proc.WaitForExit($TimeoutMinutes*60*1000)) { Stop-Process -Id $proc.Id -Force; throw "Unity did not finish in $TimeoutMinutes minutes (see $log)" }
} finally {
    if(!$proc.HasExited) { Stop-Process -Id $proc.Id -Force }
    foreach($g in $guarded) {
        $p=Join-Path $projectRoot $g
        $now=[IO.File]::ReadAllBytes($p)
        if([Convert]::ToBase64String($now) -ne [Convert]::ToBase64String($backups[$g])) { [IO.File]::WriteAllBytes($p,$backups[$g]); Write-Output "Restored $g" }
    }
}
Write-Output "Unity exit code: $($proc.ExitCode)"
if($proc.ExitCode -ne 0 -or !(Select-String -Path $log -Pattern 'HAPTIC_RECORD_COMPLETE' -Quiet)) {
    Select-String -Path $log -Pattern 'HAPTIC_RECORD_FAILED|error CS' | Select-Object -First 5 | ForEach-Object { $_.Line }
    throw "Recording did not complete (see $log)"
}
Select-String -Path $log -Pattern '\[HapticRecord\] (haptics live send|take |fired:|game audio:|touch )|HAPTIC_RECORD_COMPLETE' | ForEach-Object { $_.Line }
$helper=if($env:HAPBEAT_HELPER){$env:HAPBEAT_HELPER}else{'hapbeat-helper'}
$session=@('scene','session','--config',(Join-Path $projectRoot 'hapbeat-scene.json'),'--build','--ffmpeg',$Ffmpeg)
if($KeepFrames) { $session+='--keep-frames' }
& $helper @session
if($LASTEXITCODE -ne 0) { throw 'Scene session failed' }
# The game's own sounds of the recording (VolleyHapticRecord, GameAudioTap) next to viewer-data.json.
Copy-Item -LiteralPath (Join-Path $projectRoot 'Saved\HapticRecord\game-audio.jsonl') -Destination (Join-Path $projectRoot 'Saved\HapticViewer\game-audio.jsonl') -Force
