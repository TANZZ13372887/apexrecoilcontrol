param([Parameter(Mandatory)] [string]$Output)
$ErrorActionPreference = 'Stop'
$destination = [IO.Path]::GetFullPath($Output)
$scratch = New-Item -ItemType Directory -Force (Join-Path $destination '../obj/update')
python -m PyInstaller --noconfirm --onefile --console --name update --specpath $scratch.FullName --workpath (Join-Path $scratch.FullName 'build') --distpath $destination (Join-Path $PSScriptRoot 'update.py')
if ($LASTEXITCODE -ne 0) { throw 'update.exe 构建失败，请确认已安装 PyInstaller。' }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'rsx') -Destination $destination -Recurse -Force
