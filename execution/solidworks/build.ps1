$ErrorActionPreference = "Stop"
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$csc = Join-Path $repo ".tools\roslyn\tasks\net472\csc.exe"
$projDir = Join-Path $PSScriptRoot "SolidworksExecution"
$binDir = Join-Path $projDir "bin\Debug"
$swApi = "C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\api\redist"
$fx = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"

Get-Process SolidworksExecution -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 400

$csFiles = @(
  "Controllers\ToolController.cs",
  "Infrastructure\ExecLog.cs",
  "Infrastructure\IOperationGuard.cs",
  "Infrastructure\OperationGuard.cs",
  "Infrastructure\StaExecutor.cs",
  "Models\CadState.cs",
  "Models\ExecutionResponse.cs",
  "Models\ToolRequest.cs",
  "Program.cs",
  "Services\SolidWorksService.cs",
  "Services\SolidWorksService.Sketch.cs",
  "Services\SolidWorksService.Features.cs",
  "Services\SolidWorksService.SheetMetal.cs",
  "Services\SolidWorksService.Drawing.cs",
  "Services\SolidWorksService.Analyze.cs",
  "Services\SolidWorksService.Assembly.cs",
  "Services\SolidWorksService.Holes.cs",
  "Services\SolidWorksService.Visual.cs",
  "Services\SolidWorksService.Advanced.cs",
  "Services\SolidWorksService.Metrology.cs",
  "Services\SolidWorksService.Parametrics.cs",
  "Services\SolidWorksService.Surfacing.cs",
  "Services\SolidWorksService.Productivity.cs",
  "Startup.cs"
) | ForEach-Object { Join-Path $projDir $_ }

$refs = @(
  "$fx\System.dll",
  "$fx\System.Core.dll",
  "$fx\System.Drawing.dll",
  "$fx\System.Xml.dll",
  "$fx\System.Net.Http.dll",
  "$fx\Microsoft.CSharp.dll",
  "$binDir\System.Net.Http.Formatting.dll",
  "$binDir\System.Web.Http.dll",
  "$binDir\Microsoft.Owin.dll",
  "$binDir\Microsoft.Owin.Host.HttpListener.dll",
  "$binDir\Microsoft.Owin.Hosting.dll",
  "$binDir\System.Web.Http.Owin.dll",
  "$binDir\Owin.dll",
  "$binDir\Newtonsoft.Json.dll",
  "$swApi\SolidWorks.Interop.sldworks.dll",
  "$swApi\SolidWorks.Interop.swconst.dll",
  "$swApi\SolidWorks.Interop.swpublished.dll"
) | ForEach-Object { "/r:$_" }

& $csc /nologo /target:exe /platform:anycpu /debug:full /define:DEBUG,TRACE /out:"$binDir\SolidworksExecution.exe" $refs $csFiles
if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }
Write-Host "BUILD SUCCEEDED: $binDir\SolidworksExecution.exe"
