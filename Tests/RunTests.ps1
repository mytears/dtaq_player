$ErrorActionPreference = 'Stop'
$projectDirectory = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $PSScriptRoot '.artifacts'
New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$visualStudio = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath
$compiler = Join-Path $visualStudio 'MSBuild\Current\Bin\Roslyn\csc.exe'
$testExecutable = Join-Path $artifacts 'PlayerTests.exe'
$sources = @('PlayerSettings.cs', 'StaticWebServer.cs', 'UdpTransport.cs', 'Tests\RunTests.cs') |
    ForEach-Object { Join-Path $projectDirectory $_ }
& $compiler /nologo /target:exe /optimize+ /r:System.Web.dll /r:System.Web.Extensions.dll "/out:$testExecutable" @sources
if ($LASTEXITCODE -ne 0) { throw 'Test compilation failed.' }
& $testExecutable (Join-Path $projectDirectory 'bin\Debug\dtaq_player.exe')
if ($LASTEXITCODE -ne 0) { throw 'Player verification failed.' }
