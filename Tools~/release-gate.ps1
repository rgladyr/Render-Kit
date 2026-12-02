<#
.SYNOPSIS
Проверяет локацию перед отправкой на сервер. Вызывается хуком pre-push, который ставит Render Kit.

.DESCRIPTION
Если проект открыт в Unity, кладёт файл-запрос в Library/PaperFly/ReleaseGate и ждёт, пока открытый
редактор выполнит проверку и запишет результат. Если проект закрыт, запускает Unity той же версии
без окна с той же проверкой.

Код выхода 0 — ошибок нет, 1 — есть ошибки или проверку не удалось выполнить.

Unity проверяет проект в том виде, в каком он открыт, поэтому сначала скрипт убеждается, что это и есть
отправляемая версия: проект стоит на отправляемом коммите, а в папке пакета нет незакоммиченных изменений.

.PARAMETER PushedRefs
Отправляемые ссылки в виде «ссылка:объект», которые передаёт хук. Если среди них есть тег,
проверка идёт в режиме выпуска: манифест выпуска должен быть записан и совпадать с файлами.

.PARAMETER Mode
accept — проверка приёма в игре, её вызывает хук pre-commit, когда в коммит попадает новая версия пакета
локации. Подключённые версии должны пройти проверку и быть приняты в окне «Приём локаций».

commit — быстрая проверка у художника, её вызывает хук pre-commit. Проверяются только файлы пакета,
которые попадают в коммит, и только если проект открыт в Unity: запускать Unity без окна на каждый
коммит слишком долго. Полная проверка остаётся при отправке.

.PARAMETER TimeoutSeconds
Сколько ждать ответа открытой Unity.
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]] $PushedRefs,

    [string] $Mode = '',

    [int] $TimeoutSeconds = 180
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)

$MethodName = 'PaperFly.RenderKit.Release.ReleaseGate.RunFromCommandLine'

function Test-UnityOpen([string] $project) {
    $lockFile = Join-Path $project 'Temp\UnityLockfile'

    if (-not (Test-Path $lockFile)) {
        return $false
    }

    try {
        $stream = [System.IO.File]::Open($lockFile, 'Open', 'ReadWrite', 'None')
        $stream.Close()

        return $false
    }
    catch {
        return $true
    }
}

function Find-Unity([string] $project) {
    $versionFile = Join-Path $project 'ProjectSettings\ProjectVersion.txt'
    $version = ((Get-Content $versionFile | Where-Object { $_ -like 'm_EditorVersion:*' }) -split ':\s*')[1].Trim()

    $roots = @()

    if ($env:PAPERFLY_UNITY_EDITORS) {
        $roots += $env:PAPERFLY_UNITY_EDITORS
    }

    # Папку установки редакторов, если её поменяли, Unity Hub хранит в secondaryInstallPath.json.
    $hubSetting = Join-Path $env:APPDATA 'UnityHub\secondaryInstallPath.json'

    if (Test-Path $hubSetting) {
        $roots += (Get-Content $hubSetting -Raw | ConvertFrom-Json)
    }

    $roots += 'C:\Program Files\Unity\Hub\Editor'

    foreach ($root in $roots | Where-Object { $_ }) {
        $candidate = Join-Path $root "$version\Editor\Unity.exe"

        if (Test-Path $candidate) {
            return $candidate
        }
    }

    throw "Не найдена Unity $version. Укажите папку с редакторами в переменной PAPERFLY_UNITY_EDITORS."
}

function Wait-OpenEditor([string] $resultPath, [string] $requestId) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)

    while ((Get-Date) -lt $deadline) {
        if (Test-Path $resultPath) {
            $lines = @(Get-Content $resultPath -Encoding UTF8)

            if ($lines.Count -gt 0 -and $lines[0] -eq $requestId) {
                return $lines
            }
        }

        Start-Sleep -Milliseconds 500
    }

    return $null
}

# Смотрим только папки пакетов: остальной проект в игру не попадает.
# package.json есть и у сторонних библиотек (Zenject), поэтому берутся только пакеты локаций:
# с ключевым словом paperfly-location или с манифестом выпуска.
function Get-PackageFolders {
    return @(git ls-files -- 'Assets/**/package.json' | Where-Object {
        $folder = Split-Path $_ -Parent
        (Select-String -LiteralPath $_ -Pattern '"paperfly-location"' -SimpleMatch -Quiet) -or (Test-Path (Join-Path $folder 'release-manifest.json'))
    } | ForEach-Object { Split-Path $_ -Parent })
}

$ManifestFileName = 'release-manifest.json'
$LfsPointerPrefix = 'version https://git-lfs.github.com/spec/'

# Содержимое файла из индекса git побайтно: вывод git через конвейер PowerShell портит двоичные файлы.
function Get-IndexBytes([string] $blob) {
    $info = New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName = 'git'
    $info.Arguments = "cat-file blob $blob"
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true

    $process = [System.Diagnostics.Process]::Start($info)
    $buffer = New-Object System.IO.MemoryStream
    $process.StandardOutput.BaseStream.CopyTo($buffer)
    $process.WaitForExit()

    return , $buffer.ToArray()
}

function Get-Sha256([byte[]] $bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()

    try {
        return -join ($sha.ComputeHash($bytes) | ForEach-Object { $_.ToString('x2') })
    }
    finally {
        $sha.Dispose()
    }
}

# Тот же хеш, что ManifestBuilder.Hash в Unity: SHA-256 содержимого, в котором CRLF заменён на LF.
# Цикл по байтам на C#: в PowerShell он слишком медленный для моделей в десятки мегабайт.
Add-Type -TypeDefinition @'
public static class PaperFlyManifestHash
{
    public static byte[] RemoveCarriageReturns(byte[] bytes)
    {
        var normalized = new byte[bytes.Length];
        var length = 0;

        for (var index = 0; index < bytes.Length; index++)
        {
            if (bytes[index] != 13 || index + 1 >= bytes.Length || bytes[index + 1] != 10)
            {
                normalized[length++] = bytes[index];
            }
        }

        System.Array.Resize(ref normalized, length);

        return normalized;
    }
}
'@

function Get-ManifestHash([byte[]] $bytes) {
    return Get-Sha256 ([PaperFlyManifestHash]::RemoveCarriageReturns($bytes))
}

function Test-LfsPointer([byte[]] $bytes) {
    $prefix = [System.Text.Encoding]::ASCII.GetBytes($LfsPointerPrefix)

    if ($bytes.Length -lt $prefix.Length) {
        return $false
    }

    for ($index = 0; $index -lt $prefix.Length; $index++) {
        if ($bytes[$index] -ne $prefix[$index]) {
            return $false
        }
    }

    return $true
}

# Хеш файла в том виде, в каком он уйдёт в коммит. У файла в LFS в индексе лежит указатель,
# а манифест считается по самому файлу: берётся файл с диска, если указатель описывает именно его.
function Get-IndexFileHash([string] $blob, [string] $path) {
    $bytes = Get-IndexBytes $blob

    if (-not (Test-LfsPointer $bytes)) {
        return Get-ManifestHash $bytes
    }

    $pointer = [System.Text.Encoding]::ASCII.GetString($bytes)
    $match = [regex]::Match($pointer, 'oid sha256:([0-9a-f]{64})')

    if (-not $match.Success -or -not (Test-Path -LiteralPath $path)) {
        return $null
    }

    $diskBytes = [System.IO.File]::ReadAllBytes((Join-Path $project $path))

    if ((Get-Sha256 $diskBytes) -ne $match.Groups[1].Value) {
        return $null
    }

    return Get-ManifestHash $diskBytes
}

# Коммит с манифестом выпуска — это выпуск: всё, что уходит в коммит, должно совпасть с манифестом.
# Иначе после «Подготовить выпуск» что-то поменяли (например, применили Overrides), и игра не примет версию.
# Рабочие коммиты без манифеста не проверяются: после выпуска файлы законно расходятся со старым манифестом.
function Get-ManifestCommitErrors([string[]] $folders) {
    $errors = @()

    foreach ($folder in $folders) {
        $manifestPath = "$folder/$ManifestFileName"

        if (-not (git -c core.quotepath=off diff --cached --name-only --diff-filter=ACMR -- $manifestPath)) {
            continue
        }

        $manifest = (git show ":$manifestPath") -join "`n" | ConvertFrom-Json
        $redo = "Сохраните всё в Unity, заново выполните «Подготовить выпуск» и добавьте в коммит манифест вместе с файлами."

        $indexFiles = @{}

        foreach ($line in @(git -c core.quotepath=off ls-files --stage -- $folder)) {
            # Строка: «режим blob стадия<TAB>путь».
            $parts = $line -split "`t", 2
            $relative = $parts[1].Substring($folder.Length + 1)

            if (-not $relative.StartsWith($ManifestFileName, [System.StringComparison]::OrdinalIgnoreCase)) {
                $indexFiles[$relative] = @{ Blob = ($parts[0] -split ' ')[1]; Path = $parts[1] }
            }
        }

        $packageFile = $indexFiles['package.json']

        if ($packageFile) {
            $package = (git show ":$($packageFile.Path)") -join "`n" | ConvertFrom-Json

            if ($package.version -ne $manifest.version) {
                $errors += "$folder`: в манифесте выпуска версия $($manifest.version), а в коммите package.json с версией $($package.version). $redo"
            }
        }

        $listed = @{}

        foreach ($entry in $manifest.files) {
            $listed[$entry.path] = $true
            $file = $indexFiles[$entry.path]

            if (-not $file) {
                $errors += "$folder/$($entry.path) есть в манифесте выпуска, но не попадает в коммит. $redo"
                continue
            }

            # Unity дописывает в package.json служебные поля при подключении, поэтому в игре его хеш не сверяется. Здесь тоже.
            if ($entry.path -eq 'package.json') {
                continue
            }

            $hash = Get-IndexFileHash $file.Blob $file.Path

            if ($null -eq $hash) {
                $errors += "$($file.Path): файл в LFS, а на диске не та версия, что добавлена в коммит, поэтому сверить его с манифестом нельзя. Добавьте в коммит файл с диска или верните его к версии из коммита."
            }
            elseif ($hash -ne $entry.hash) {
                $errors += "$($file.Path) изменён после «Подготовить выпуск»: в коммите не тот файл, что записан в манифесте выпуска. $redo"
            }
        }

        foreach ($relative in $indexFiles.Keys | Sort-Object) {
            if (-not $listed.ContainsKey($relative)) {
                $errors += "$folder/$relative попадает в коммит, но его нет в манифесте выпуска: файл добавлен после «Подготовить выпуск». $redo"
            }
        }
    }

    return $errors
}

# Выпуск в игре — это коммит с манифестом и тегом версии. Коммит без тега законен (проверочная версия),
# но если в нём новый манифест, тег скорее всего забыли: без него разработчик не сможет принять версию.
function Get-TagWarnings([string[]] $pushedRefs) {
    $warnings = @()
    $pushedTags = @{}
    $pushedObjects = @()

    foreach ($pushedRef in $pushedRefs) {
        $name = ($pushedRef -split ':')[0]
        $pushedObject = ($pushedRef -split ':')[-1]
        $pushedObjects += $pushedObject

        if ($name -like 'refs/tags/*') {
            $pushedTags[$name.Substring('refs/tags/'.Length)] = (git rev-parse "$pushedObject^{commit}").Trim()
        }
    }

    foreach ($folder in Get-PackageFolders) {
        $manifestPath = "$($folder.Replace('\', '/'))/$ManifestFileName"

        # Только коммиты, которых ещё нет на сервере: о прошлых отправках уже предупреждали.
        $commits = @(git rev-list $pushedObjects --not --remotes -- $manifestPath)

        foreach ($commit in $commits) {
            $text = git show "${commit}:$manifestPath" 2>$null

            if ($LASTEXITCODE -ne 0) {
                continue
            }

            $version = ($text -join "`n" | ConvertFrom-Json).version
            $short = $commit.Substring(0, 7)

            if ($pushedTags[$version] -eq $commit) {
                continue
            }

            $tagged = git rev-parse -q --verify "refs/tags/$version^{commit}"

            if (-not $tagged) {
                $warnings += "Коммит $short с манифестом версии $version отправляется без тега ${version}: в игре это будет проверочная версия, принять её нельзя. Если это выпуск, поставьте в Fork тег $version на этот коммит и отправьте его."
            }
            elseif ($tagged.Trim() -ne $commit) {
                $warnings += "Тег $version стоит не на коммите $short с манифестом этой версии, а на $($tagged.Trim().Substring(0, 7)). Игра примет только коммит с тегом и совпадающим манифестом."
            }
            elseif (-not (git ls-remote --tags origin "refs/tags/$version") -and $LASTEXITCODE -eq 0) {
                $warnings += "Тег $version на коммите $short есть только у вас: отправьте его вместе с коммитом (в Fork — галочка отправки тегов при push)."
            }
        }
    }

    return $warnings
}

function Get-ReleaseErrors([string[]] $pushedRefs) {
    $errors = @()
    $head = (git rev-parse HEAD).Trim()

    foreach ($pushedRef in $pushedRefs) {
        $pushedObject = ($pushedRef -split ':')[-1]

        # Аннотированный тег указывает на объект тега, а не на коммит: разыменовываем.
        $commit = (git rev-parse "$pushedObject^{commit}").Trim()
        $short = $commit.Substring(0, 7)

        if ($commit -ne $head) {
            $errors += "Отправляется коммит $short, а в Unity сейчас открыт коммит $($head.Substring(0, 7)). Проверка смотрит на файлы, открытые в Unity, и проверила бы не то, что уходит на сервер. Переключитесь в Fork на отправляемую ветку (Checkout) и повторите push."
        }
    }

    foreach ($folder in Get-PackageFolders) {
        $changes = @(git status --porcelain --untracked-files=all -- $folder)

        if ($changes.Count -gt 0) {
            $errors += "В папке пакета $($folder.Replace('\', '/')) есть незакоммиченные изменения ($($changes.Count)): Unity проверила бы их, а на сервер они не уйдут. Закоммитьте или отмените их."
        }
    }

    return $errors
}

function Invoke-BatchEditor([string] $project, [string] $resultPath) {
    $unity = Find-Unity $project
    $logPath = Join-Path $project 'Library\PaperFly\ReleaseGate\unity.log'

    Write-Host "Проект закрыт: запускаю Unity без окна, это займёт около минуты..."

    $arguments = @(
        '-batchmode', '-nographics',
        '-projectPath', "`"$project`"",
        '-executeMethod', $MethodName,
        '-logFile', "`"$logPath`""
    )

    $process = Start-Process -FilePath $unity -ArgumentList $arguments -Wait -PassThru -NoNewWindow

    if (Test-Path $resultPath) {
        return @(Get-Content $resultPath -Encoding UTF8)
    }

    Write-Host "Unity завершилась с кодом $($process.ExitCode) и не записала результат. Лог: $logPath"

    return $null
}

$project = (git rev-parse --show-toplevel).Replace('/', '\')
Set-Location $project

$isAcceptance = $Mode -eq 'accept'
$isCommit = $Mode -eq 'commit'
$cancelled = 'push отменён'
$requestFiles = @()

if ($isAcceptance) {
    $mode = 'accept'
    $cancelled = 'коммит отменён'
    Write-Host "В коммите новая версия пакетов: проверка приёма локаций..."
}
elseif ($isCommit) {
    $mode = 'commit'
    $cancelled = 'коммит отменён'
    $folders = @(Get-PackageFolders | ForEach-Object { $_.Replace('\', '/') })

    if ($folders.Count -gt 0) {
        $requestFiles = @(git -c core.quotepath=off diff --cached --name-only --diff-filter=ACMR -- $folders)
    }

    if ($requestFiles.Count -eq 0) {
        exit 0
    }

    # Сверка с манифестом идёт без Unity, поэтому выполняется и при закрытом проекте.
    $manifestErrors = @(Get-ManifestCommitErrors $folders)

    if ($manifestErrors.Count -gt 0) {
        Write-Host "Манифест выпуска не совпадает с файлами коммита, $cancelled`:"
        $manifestErrors | ForEach-Object { Write-Host "  - $_" }

        exit 1
    }

    if (-not (Test-UnityOpen $project)) {
        Write-Host "Unity закрыта: быстрая проверка коммита пропущена. Полная проверка будет перед отправкой."

        exit 0
    }

    Write-Host "Быстрая проверка файлов коммита ($($requestFiles.Count))..."
}
else {
    $mode = 'push'
    Write-Host "Проверка локации перед отправкой..."
}

if ($PushedRefs -and -not $isAcceptance) {
    if (@($PushedRefs | Where-Object { $_ -like 'refs/tags/*' }).Count -gt 0) {
        $mode = 'release'
        Write-Host "Отправляется тег: проверка в режиме выпуска."
    }

    $releaseErrors = @(Get-ReleaseErrors $PushedRefs)

    if ($releaseErrors.Count -gt 0) {
        Write-Host "Проверка не пройдена, push отменён:"
        $releaseErrors | ForEach-Object { Write-Host "  - $_" }

        exit 1
    }

    # Предупреждения передаются и в Unity: Git-клиент может не показать вывод хука, если push прошёл.
    $requestFiles = @(Get-TagWarnings $PushedRefs)

    if ($requestFiles.Count -gt 0) {
        Write-Host "Внимание, push не остановлен:"
        $requestFiles | ForEach-Object { Write-Host "  - $_" }
    }
}

$folder = Join-Path $project 'Library\PaperFly\ReleaseGate'
$requestPath = Join-Path $folder 'request.txt'
$resultPath = Join-Path $folder 'result.txt'
$requestId = [guid]::NewGuid().ToString('N')

New-Item -ItemType Directory -Force -Path $folder | Out-Null
Remove-Item -LiteralPath $resultPath -ErrorAction SilentlyContinue
[System.IO.File]::WriteAllText($requestPath, (@($requestId, $mode) + $requestFiles) -join "`n")

$started = Get-Date

if (Test-UnityOpen $project) {
    Write-Host "Проект открыт в Unity: проверку выполняет редактор."
    $lines = Wait-OpenEditor $resultPath $requestId

    if ($null -eq $lines) {
        Remove-Item -LiteralPath $requestPath -ErrorAction SilentlyContinue
        Write-Host "Unity не ответила за $TimeoutSeconds с. Возможно, она занята импортом или компиляцией. Попробуйте ещё раз."

        exit 1
    }
}
else {
    $lines = Invoke-BatchEditor $project $resultPath

    if ($null -eq $lines) {
        exit 1
    }
}

$seconds = [math]::Round(((Get-Date) - $started).TotalSeconds, 1)

if ($lines[1] -eq 'OK') {
    Write-Host "Проверка пройдена за $seconds с."

    exit 0
}

Write-Host "Проверка не пройдена ($seconds с), $cancelled. Подробности в консоли Unity и окне отчёта:"
$lines | Select-Object -Skip 2 | ForEach-Object { Write-Host "  - $_" }

exit 1
