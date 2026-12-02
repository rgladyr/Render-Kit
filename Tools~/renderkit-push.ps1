<#
.SYNOPSIS
Не даёт отправить изменения Render Kit в master без новой версии в package.json. Вызывается хуком pre-push
репозитория Render Kit, который ставит сам Render Kit, когда подключён к игре сабмодулем.

.DESCRIPTION
Художники получают последний коммит master, а приём в игре сравнивает версию Render Kit, с которой выпущена
локация, с версией в игре. Изменение без новой версии приём не заметит.

Последняя цифра — правка только в инструментах: приём предупредит, локации не перевыпускаются.
Средняя или первая — правка рендеринга, импорта или правил проверки: локации нужно проверить и выпустить заново.

Код выхода 0 — отправлять можно, 1 — версия не поднята или поднята не та цифра.

.PARAMETER PushedRefs
Отправляемые ссылки, которые передаёт хук, в виде «ссылка на сервере:отправляемый объект:объект на сервере».
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]] $PushedRefs
)

# Ошибки git разбираются по коду выхода: при 'Stop' Windows PowerShell прерывает скрипт на любом выводе git в stderr.
$ErrorActionPreference = 'Continue'

[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)

$Branch = 'refs/heads/master'

# Правка здесь меняет картинку локации, её импорт или то, что пропускает проверка: нужна новая средняя цифра.
$RenderingPaths = @(
    'Rendering/',
    'Presets/',
    'Shaders/',
    'Editor/Validation/Rules/',
    'Editor/Validation/LocationImportPostprocessor.cs'
)

function Get-PackageVersion([string] $commit) {
    $json = git show "${commit}:package.json" 2>$null

    if ($LASTEXITCODE -ne 0) {
        return $null
    }

    $version = (($json -join "`n") | ConvertFrom-Json).version
    $parsed = $null

    if ([version]::TryParse($version, [ref] $parsed)) {
        return $parsed
    }

    return $null
}

function Test-RenderingPath([string] $path) {
    foreach ($prefix in $RenderingPaths) {
        if ($path.StartsWith($prefix, [StringComparison]::Ordinal)) {
            return $true
        }
    }

    return $false
}

function Get-VersionErrors([string] $local, [string] $remote) {
    $changed = @(git -c core.quotepath=off diff --name-only $remote $local)

    if ($changed.Count -eq 0) {
        return
    }

    $old = Get-PackageVersion $remote
    $new = Get-PackageVersion $local

    if ($null -eq $new) {
        "Не удалось прочитать версию из package.json отправляемого коммита."
        return
    }

    if ($null -eq $old) {
        return
    }

    $rendering = @($changed | Where-Object { Test-RenderingPath $_ })
    $nextMinor = "$($old.Major).$($old.Minor + 1).0"

    if ($new -le $old) {
        $digit =
            if ($rendering.Count -gt 0) { "среднюю цифру ($nextMinor): изменены рендеринг, импорт или правила проверки" }
            else { "последнюю цифру ($($old.Major).$($old.Minor).$($old.Build + 1)), если правка только в инструментах, или среднюю ($nextMinor), если меняются рендеринг, импорт или правила проверки" }

        "Изменения Render Kit отправляются без новой версии: в package.json $new, на GitHub $old. " `
            + "Приём в игре сравнивает локации по версии Render Kit и такую правку не заметит. Поднимите $digit."
        return
    }

    if ($rendering.Count -gt 0 -and $new.Major -eq $old.Major -and $new.Minor -eq $old.Minor) {
        $shown = ($rendering | Select-Object -First 5) -join ', '

        "Изменены рендеринг, импорт или правила проверки ($shown), а поднята только последняя цифра версии: $old → $new. " `
            + "Поднимите среднюю цифру ($nextMinor): игра не примет локации, пока художники не проверят и не выпустят их заново с новым Render Kit."
    }
}

$errors = @()

foreach ($pushed in $PushedRefs) {
    $parts = $pushed -split ':'

    if ($parts.Count -ne 3 -or $parts[0] -ne $Branch) {
        continue
    }

    $local = $parts[1]
    $remote = $parts[2]

    # Новая ветка на сервере или объект сервера неизвестен локально (тогда git и так откажет в отправке): сравнивать не с чем.
    if ($remote -match '^0+$') {
        continue
    }

    git cat-file -e "${remote}^{commit}" 2>$null

    if ($LASTEXITCODE -ne 0) {
        continue
    }

    $errors += @(Get-VersionErrors $local $remote)
}

if ($errors.Count -gt 0) {
    Write-Host ''
    Write-Host 'Отправка Render Kit отменена:'

    foreach ($message in $errors) {
        Write-Host "  - $message"
    }

    Write-Host ''
    exit 1
}

exit 0
