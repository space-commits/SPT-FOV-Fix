param([string]$Editor = 'C:\Program Files\Unity\Hub\Editor\2022.3.43f1\Editor\Unity.exe')
$ErrorActionPreference='Stop'
$root = $PSScriptRoot
$project = [IO.Path]::GetFullPath((Join-Path $root '..\..\..\obj\ScopeScanUnity'))
$log = Join-Path $project 'shader.log'
$env:SCOPE_SCAN_DIR = Join-Path $project ('build\' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$project\Assets\Editor","$project\Packages","$project\ProjectSettings",$env:SCOPE_SCAN_DIR -Force | Out-Null
Copy-Item -LiteralPath "$root\ScopeScan.shader" -Destination "$project\Assets\ScopeScan.shader" -Force
Copy-Item -LiteralPath "$PSScriptRoot\BuildScopeScan.cs.txt" -Destination "$project\Assets\Editor\BuildScopeScan.cs" -Force
Set-Content -LiteralPath "$project\Packages\manifest.json" -Value '{"dependencies":{"com.unity.modules.assetbundle":"1.0.0"}}'
Set-Content -LiteralPath "$project\ProjectSettings\ProjectVersion.txt" -Value 'm_EditorVersion: 2022.3.43f1'
$process = Start-Process -FilePath $Editor -ArgumentList @('-batchmode','-nographics','-projectPath',('"' + $project + '"'),'-executeMethod','BuildScopeScan.Run','-logFile',('"' + $log + '"')) -WindowStyle Hidden -PassThru -Wait
Select-String -LiteralPath $log -Pattern 'FOVFix|[Ee]rror CS|Shader error' | ForEach-Object { $_.Line }
if ($process.ExitCode -ne 0) { throw "Unity failed. See $log" }
Copy-Item -LiteralPath "$env:SCOPE_SCAN_DIR\scopescan.bundle" -Destination "$root\scopescan.bundle" -Force
