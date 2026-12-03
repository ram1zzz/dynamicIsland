# Собирает Dynamic Island в один exe (не требует установленного .NET) и упаковывает в ZIP,
# чтобы программу можно было отправить другому человеку.
#
# Запуск из папки проекта:  powershell -ExecutionPolicy Bypass -File .\publish.ps1
# Результат:                ..\DynamicIsland-win-x64.zip

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$runtime  = 'win-x64'
$outDir   = Join-Path $PSScriptRoot "publish\$runtime"
$stageDir = Join-Path $PSScriptRoot 'publish\DynamicIsland'
$zipPath  = Join-Path (Split-Path $PSScriptRoot -Parent) "DynamicIsland-$runtime.zip"

# Запущенный островок держит файлы — закрываем его
Get-Process DynamicIsland -ErrorAction SilentlyContinue | Stop-Process
Start-Sleep -Milliseconds 500

Remove-Item $outDir, $stageDir -Recurse -Force -ErrorAction SilentlyContinue

# Один exe со всем необходимым внутри (включая сам .NET).
# Сжатие внутри exe выключено: с ним программа занимает вдвое больше памяти,
# а размер архива почти не меняется (ZIP и так всё сожмёт)
dotnet publish -c Release -r $runtime --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=false `
    -p:DebugType=None `
    -o $outDir
if ($LASTEXITCODE -ne 0) { throw 'Сборка не удалась' }

# В архив: exe и инструкция
New-Item -ItemType Directory -Force $stageDir | Out-Null
Copy-Item (Join-Path $outDir 'DynamicIsland.exe') $stageDir
Copy-Item (Join-Path $PSScriptRoot 'README-для-друга.txt') (Join-Path $stageDir 'Прочитай меня.txt')

Remove-Item $zipPath -Force -ErrorAction SilentlyContinue
Compress-Archive -Path $stageDir -DestinationPath $zipPath

$size = [math]::Round((Get-Item $zipPath).Length / 1MB, 1)
Write-Host "Готово: $zipPath ($size МБ)"
