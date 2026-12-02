using System;
using System.IO;
using System.Threading.Tasks;

using PaperFly.RenderKit.Versions;

using UnityEditor;
using UnityEditor.PackageManager;

using UnityEngine;

using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace PaperFly.RenderKit.Submodule
{
    /// <summary>
    /// Обслуживает Render Kit, подключённый к игре сабмодулем: настраивает Smart Merge, предупреждает о detached HEAD
    /// и ставит хук, который не отправляет изменения в master без новой версии.
    /// </summary>
    /// <remarks>
    /// <para>Сабмодуль лежит в Packages, поэтому Unity берёт его как встроенный пакет, и его можно править прямо в игре.
    /// Коммит, pull, push и конфликты делаются в Fork, как в любом репозитории.</para>
    /// <para>После обновления сабмодуль стоит на коммите, а не на ветке. Коммит, сделанный в таком состоянии,
    /// не попадёт ни в одну ветку и потеряется, поэтому об этом предупреждаем сразу.</para>
    /// </remarks>
    [InitializeOnLoad]
    internal static class RenderKitSubmodule
    {
        private const string LogPrefix = "[Render Kit]";

        private const string DriverName = "unityyamlmerge";

        private const string MergeToolRelativePath = "Tools/UnityYAMLMerge.exe";

        private const string GitEntry = ".git";

        private const string HookName = "pre-push";

        private const string HookMarker = "# PaperFly Render Kit: версия Render Kit перед отправкой";

        // Git запускает хук из корня рабочей копии сабмодуля, поэтому путь к скрипту относительный.
        private const string VersionHook =
            "#!/bin/sh\n"
          + HookMarker + "\n"
          + "# Файл создаётся Render Kit при открытии игры, правки будут перезаписаны.\n"
          + "\n"
          + "# Git передаёт строки \"<локальная ссылка> <объект> <удалённая ссылка> <объект>\".\n"
          + "pushed=$(awk '$1 != \"(delete)\" && $2 !~ /^0+$/ { print $3 \":\" $2 \":\" $4 }')\n"
          + "\n"
          + "if [ -n \"$pushed\" ]\n"
          + "then\n"
          + "  powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"Tools~/renderkit-push.ps1\" $pushed || exit 1\n"
          + "fi\n";

        static RenderKitSubmodule()
        {
            if (Application.isBatchMode)
            {
                return;
            }

            EditorApplication.delayCall += Check;
        }

        private static string FindSubmoduleFolder()
        {
            var package = PackageInfo.FindForAssembly(typeof(RenderKitSubmodule).Assembly);

            // У сабмодуля .git — файл со ссылкой на репозиторий в .git/modules игры, у обычного клона — папка.
            return package != null
                && package.source == PackageSource.Embedded
                && (File.Exists(Path.Combine(
                        package.resolvedPath,
                        GitEntry))
                 || Directory.Exists(Path.Combine(
                        package.resolvedPath,
                        GitEntry)))
                ? package.resolvedPath
                : null;
        }

        private static async void Check()
        {
            var folder = FindSubmoduleFolder();

            if (folder == null)
            {
                return;
            }

            await ConfigureMergeDriver(folder);
            await WarnIfDetached(folder);
            await InstallVersionHook(folder);
        }

        // Приём в игре замечает правку Render Kit только по новой версии, поэтому отправка в master без неё запрещена.
        private static async Task InstallVersionHook(string folder)
        {
            var hooks =
                await GitRunner.RunAsync(
                    folder,
                    "rev-parse --git-path hooks");

            if (!hooks.IsSuccess)
            {
                Debug.LogWarning($"{LogPrefix} Не удалось найти папку хуков сабмодуля: {hooks.Error}");

                return;
            }

            // Для сабмодуля git отвечает абсолютным путём в .git/modules игры, для обычного клона — относительным.
            var hookPath =
                Path.Combine(
                    folder,
                    hooks.Output.Trim(),
                    HookName);

            var current =
                File.Exists(hookPath)
                    ? File.ReadAllText(hookPath)
                    : null;

            if (string.Equals(
                    current,
                    VersionHook,
                    StringComparison.Ordinal))
            {
                return;
            }

            // Чужой хук сохраняется рядом, чтобы его можно было вернуть.
            if (current != null
             && !current.Contains(HookMarker))
            {
                File.Copy(
                    hookPath,
                    hookPath + ".backup",
                    true);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(hookPath));

            File.WriteAllText(
                hookPath,
                VersionHook);

            Debug.Log($"{LogPrefix} В сабмодуле установлен хук {HookName}: изменения Render Kit нельзя отправить в master без новой версии в package.json.");
        }

        private static async Task ConfigureMergeDriver(string folder)
        {
            var mergeTool =
                Path
                    .Combine(
                        EditorApplication.applicationContentsPath,
                        MergeToolRelativePath)
                    .Replace(
                        '\\',
                        '/');

            if (!File.Exists(mergeTool))
            {
                Debug.LogWarning($"{LogPrefix} Не найден {mergeTool}: конфликты в YAML Render Kit будут сливаться как обычный текст.");

                return;
            }

            var driver = $"\\\"{mergeTool}\\\" merge -h -p --force %O %B %A %A";

            var current =
                await GitRunner.RunAsync(
                    folder,
                    $"config --get merge.{DriverName}.driver");

            if (current.IsSuccess
             && string.Equals(
                    current.Output.Trim(),
                    driver.Replace(
                        "\\\"",
                        "\""),
                    StringComparison.Ordinal))
            {
                return;
            }

            await GitRunner.RunAsync(
                folder,
                $"config merge.{DriverName}.name \"Unity Smart Merge\"");

            var result =
                await GitRunner.RunAsync(
                    folder,
                    $"config merge.{DriverName}.driver \"{driver}\"");

            if (result.IsSuccess)
            {
                Debug.Log($"{LogPrefix} Для сабмодуля настроен Smart Merge: {mergeTool}.");
            }
            else
            {
                Debug.LogWarning($"{LogPrefix} Не удалось настроить Smart Merge: {result.Error}");
            }
        }

        private static async Task WarnIfDetached(string folder)
        {
            var branch =
                await GitRunner.RunAsync(
                    folder,
                    "symbolic-ref -q --short HEAD");

            if (!branch.IsSuccess)
            {
                Debug.LogWarning($"{LogPrefix} Сабмодуль Render Kit стоит на коммите, а не на ветке. Перед правкой переключитесь в нём на master в Fork, иначе ваш коммит не попадёт ни в одну ветку.");
            }
        }
    }
}
