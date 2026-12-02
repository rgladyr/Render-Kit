using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using PaperFly.RenderKit.Acceptance.Conflicts;
using PaperFly.RenderKit.Acceptance.Rescue;
using PaperFly.RenderKit.Release;
using PaperFly.RenderKit.Validation;

using UnityEngine;

using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace PaperFly.RenderKit.Acceptance
{
    /// <summary>
    /// Проверяет подключённые к игре версии локаций: всё ли пришло и не потеряли ли правки игры связь с объектами пакета.
    /// </summary>
    internal static class AcceptanceChecks
    {
        /// <summary>
        /// Пункт меню окна приёма.
        /// </summary>
        public const string MenuPath = "PaperFly/Приём/Приём локаций";

        private const string DeliveryRule = "Поставка";

        private const string RenderKitRule = "Версия Render Kit";

        /// <summary>
        /// Правило потерянных правок: по нему окно приёма находит файлы для кнопки «Сохранить потерянные правки».
        /// </summary>
        public const string LostLinkRule = "Потерянная правка";

        /// <summary>
        /// Правило ссылок на удалённые объекты: такие файлы тоже обрабатывает кнопка «Сохранить потерянные правки».
        /// </summary>
        public const string LostReferenceRule = "Ссылка на удалённый объект";

        /// <summary>
        /// Правило объектов «_Потерянное …»: по нему окно приёма находит файлы для кнопки удаления.
        /// </summary>
        public const string HolderRule = "Потерянное";

        /// <summary>
        /// Правило очищенных ссылок: ошибка держится, пока разработчик не назначит ссылку заново или не пропустит её.
        /// </summary>
        public const string ClearedReferenceRule = "Потерянная ссылка";

        // Ссылка на префаб или модель целиком (m_SourcePrefab). Такого объекта нет среди содержимого файла, но он есть всегда.
        private const long PrefabAssetFileId = 100100000;

        // Unity при подключении дописывает в package.json служебные поля (_fingerprint), поэтому его хеш всегда другой.
        // Имя и версия из него сверяются отдельно.
        private const string PackageFileName = "package.json";

        private const string GuidConflictRule = "Конфликт GUID";

        private const string AssetsFolder = "Assets";

        private static readonly string[] HolderFileExtensions = { ".prefab", ".unity" };

        private static readonly string[] Rules = { DeliveryRule, RenderKitRule, LostLinkRule, LostReferenceRule, GuidConflictRule, HolderRule, ClearedReferenceRule };

        private static bool CanHoldLost(string path)
            => HolderFileExtensions.Any(extension => path.EndsWith(
                extension,
                StringComparison.OrdinalIgnoreCase));

        // Ошибка остаётся, пока разработчик не разложит содержимое «_Потерянное …» по объектам или не удалит его:
        // забытая логика на корне локации работала бы в игре не там, где задумано.
        private static void CheckHolders(IReadOnlyCollection<AcceptanceResult> results)
        {
            var files =
                Directory
                    .GetFiles(
                        AssetsFolder,
                        "*",
                        SearchOption.AllDirectories)
                    .Where(CanHoldLost);

            foreach (var path in files)
            {
                var text = File.ReadAllText(path);
                var holders = LostOverrideRescue.FindHolders(text);

                if (holders.Count == 0)
                {
                    continue;
                }

                // «_Потерянное …» висит на экземпляре локации, поэтому в файле есть GUID одного из её файлов.
                var result =
                    results.FirstOrDefault(candidate => GetFiles(candidate.Location.Manifest)
                        .Where(entry => !string.IsNullOrEmpty(entry.guid))
                        .Any(entry => text.Contains(
                            entry.guid,
                            StringComparison.Ordinal)))
                 ?? results.FirstOrDefault();

                if (result == null)
                {
                    continue;
                }

                var assetPath =
                    path.Replace(
                        '\\',
                        '/');

                foreach (var holder in holders)
                {
                    AddIssue(
                        result,
                        ValidationSeverity.Error,
                        assetPath,
                        HolderRule,
                        $"«{holder}»: сюда перенесено то, что было добавлено на удалённый или переименованный объект локации. Перенесите нужное на объекты локации и удалите «{holder}» или удалите всё кнопкой «Удалить «{LostOverrideRescue.HolderPrefix} …»» в окне приёма.");
                }
            }
        }

        // Ошибка держится, пока ссылку не назначат заново или не пропустят в окне приёма: иначе пустое поле
        // осталось бы незамеченным. Пишется и в консоль, как напоминание.
        private static void CheckClearedReferences(IReadOnlyCollection<AcceptanceResult> results)
        {
            foreach (var entry in LostReferenceStore.Refresh())
            {
                var result =
                    results.FirstOrDefault(candidate => string.Equals(
                        candidate.Location.Name,
                        entry.PackageName,
                        StringComparison.Ordinal))
                 ?? results.FirstOrDefault();

                var message = $"Пустая ссылка после потерянных правок: {entry.Description}. Назначьте её заново или пропустите в окне приёма.";

                Debug.LogError($"[Приём локаций] {entry.FilePath}: {message}");

                if (result != null)
                {
                    AddIssue(
                        result,
                        ValidationSeverity.Error,
                        entry.FilePath,
                        ClearedReferenceRule,
                        message);
                }
            }
        }

        // Пока у файла игры и файла пакета один GUID, Unity видит только один из них, и неизвестно, какой попадёт в сборку.
        private static void CheckGuidConflicts(
            AcceptanceResult result,
            IEnumerable<GuidConflict> conflicts)
        {
            var files =
                conflicts
                    .Where(conflict => !conflict.IsFolder)
                    .Where(conflict => string.Equals(
                        conflict.PackageName,
                        result.Location.Name,
                        StringComparison.Ordinal));

            foreach (var conflict in files)
            {
                AddIssue(
                    result,
                    ValidationSeverity.Error,
                    conflict.GamePath,
                    GuidConflictRule,
                    conflict.IsIdentical
                        ? $"Этот файл — копия {conflict.PackagePath} из пакета локации вместе с .meta, у них один GUID. Unity видит только один из двух файлов, и ссылки могут вести не туда. Содержимое совпадает: удалите копию из игры, ссылки сами перейдут на файл пакета."
                        : $"Этот файл — копия {conflict.PackagePath} из пакета локации вместе с .meta, у них один GUID. Unity видит только один из двух файлов, и ссылки могут вести не туда. Содержимое отличается: если в копии игровые правки, перенесите их в вариант локации или попросите художника, затем удалите копию.");
            }
        }

        private static void AddIssue(
            AcceptanceResult result,
            ValidationSeverity severity,
            string assetPath,
            string rule,
            string message)
        {
            var issue =
                new ValidationIssue(
                        severity,
                        assetPath,
                        string.Empty,
                        message)
                    .WithRule(rule);

            result.Issues.Add(issue);
            ValidationReport.Add(issue);
        }

        // Манифест остаётся в репозитории и после выпуска, поэтому выпуск отличает только тег на коммите.
        // Коммит без тега — проверочная версия: в нём манифест может быть от прошлого выпуска, и сверка с ним
        // дала бы ложные ошибки, поэтому остальные проверки для него не выполняются.
        private static bool CheckTag(AcceptanceResult result)
        {
            var version = result.Location.Manifest.version;

            var isTagged =
                ReleaseTagCheck.Check(
                    result.Location,
                    version,
                    out var error);

            if (isTagged == null)
            {
                AddIssue(
                    result,
                    ValidationSeverity.Warning,
                    result.Location.AssetFolder,
                    DeliveryRule,
                    $"Не удалось проверить на GitHub, что на подключённом коммите стоит тег {version}: {error}. Принять можно, но убедитесь, что это выпуск, а не коммит локации.");

                return false;
            }

            if (isTagged.Value)
            {
                return false;
            }

            result.IsUntagged = true;

            AddIssue(
                result,
                ValidationSeverity.Warning,
                result.Location.AssetFolder,
                DeliveryRule,
                $"Проверочная версия: на подключённом коммите нет тега {version}, значит это не выпуск, а коммит локации. Смотреть можно, принять и закоммитить нельзя.");

            return true;
        }

        private static void CheckVersions(AcceptanceResult result)
        {
            var location = result.Location;
            var manifest = location.Manifest;

            if (manifest.format != ReleaseManifest.CurrentFormat)
            {
                AddIssue(
                    result,
                    ValidationSeverity.Warning,
                    location.AssetFolder,
                    DeliveryRule,
                    $"Проверочная версия: манифест выпуска старого формата ({manifest.format}, нужен {ReleaseManifest.CurrentFormat}), по нему нельзя найти потерянные правки. Смотреть можно, принять нельзя: художнику нужно заново подготовить и выпустить версию.");
            }

            if (!string.Equals(
                    manifest.version,
                    location.Version,
                    StringComparison.Ordinal))
            {
                AddIssue(
                    result,
                    ValidationSeverity.Error,
                    location.AssetFolder,
                    DeliveryRule,
                    $"В манифесте выпуска версия {manifest.version}, в package.json {location.Version}: после «Подготовить выпуск» версию поменяли вручную. Манифест описывает другой выпуск, сравнивать с ним нельзя. Художнику нужно заново подготовить и выпустить версию.");
            }

            var renderKitVersion = PackageInfo.FindForAssembly(typeof(AcceptanceChecks).Assembly)?.version;

            if (string.Equals(
                    manifest.renderKitVersion,
                    renderKitVersion,
                    StringComparison.Ordinal))
            {
                return;
            }

            // Первые две цифры — рендеринг и импорт: локацию нужно перевыпустить и проверить с новыми настройками.
            // Последняя — только инструменты: на локацию не влияет.
            var affectsLocation =
                !string.Equals(
                    RenderKitFreshness.GetRenderingVersion(manifest.renderKitVersion),
                    RenderKitFreshness.GetRenderingVersion(renderKitVersion),
                    StringComparison.Ordinal);

            AddIssue(
                result,
                affectsLocation
                    ? ValidationSeverity.Error
                    : ValidationSeverity.Warning,
                location.AssetFolder,
                RenderKitRule,
                affectsLocation
                    ? $"Локация выпущена с Render Kit {manifest.renderKitVersion}, в игре стоит {renderKitVersion}. Отличается средняя цифра: изменились рендеринг или импорт, и картинка в игре может отличаться от той, что проверял художник. Художнику нужно обновить Render Kit в проекте локации (Package Manager → Render Kit → Update или перезапуск проекта), проверить картинку и выпустить локацию заново."
                    : $"Локация выпущена с Render Kit {manifest.renderKitVersion}, в игре стоит {renderKitVersion}. Отличается только последняя цифра: изменились инструменты, картинка локации та же.");
        }

        // Unity при подключении молча пропускает ошибки LFS, поэтому пустые модели и текстуры видны только при сверке файлов.
        private static void CheckDelivery(AcceptanceResult result)
        {
            var location = result.Location;

            foreach (var entry in location.Manifest.files)
            {
                var diskPath =
                    Path.Combine(
                        location.DiskFolder,
                        entry.path);

                var assetPath = $"{location.AssetFolder}/{entry.path}";

                if (!File.Exists(diskPath))
                {
                    AddIssue(
                        result,
                        ValidationSeverity.Error,
                        location.AssetFolder,
                        DeliveryRule,
                        $"Не пришёл файл {entry.path}.");
                }
                else if (ManifestBuilder.IsLfsPointer(diskPath))
                {
                    AddIssue(
                        result,
                        ValidationSeverity.Error,
                        assetPath,
                        DeliveryRule,
                        $"Файл {entry.path} пришёл пустым: вместо модели или текстуры в git лежит только ссылка на хранилище LFS, а сам файл туда не загружен. Художнику нужно проверить .gitattributes в Assets/Location и отправить файл ещё раз.");
                }
                else if (!string.Equals(
                             entry.path,
                             PackageFileName,
                             StringComparison.OrdinalIgnoreCase)
                      && !string.Equals(
                             ManifestBuilder.Hash(diskPath),
                             entry.hash,
                             StringComparison.Ordinal))
                {
                    AddIssue(
                        result,
                        ValidationSeverity.Error,
                        assetPath,
                        DeliveryRule,
                        $"Файл {entry.path} отличается от выпущенного.");
                }
            }
        }

        private static string DescribeLostTarget(
            AcceptanceResult result,
            ReferenceScanner.Reference reference,
            string currentAsset)
        {
            var previous =
                result.Accepted?.objects.FirstOrDefault(entry => string.Equals(
                    ManifestComparer.GetKey(entry),
                    ManifestComparer.GetKey(
                        reference.Guid,
                        reference.FileId),
                    StringComparison.Ordinal));

            return previous == null
                ? $"объект {reference.FileId} в {currentAsset}"
                : ManifestComparer.Describe(previous);
        }

        // Правка в игре хранит GUID файла пакета и идентификатор объекта в нём. Если объект пропал или получил
        // новый идентификатор (переименование в Blender), правка молча перестаёт применяться.
        private static void CheckLostLinks(
            AcceptanceResult result,
            IReadOnlyList<ReferenceScanner.Reference> references)
        {
            var manifest = result.Location.Manifest;

            if (manifest.format != ReleaseManifest.CurrentFormat)
            {
                return;
            }

            var currentFiles =
                manifest.files
                    .Where(entry => !string.IsNullOrEmpty(entry.guid))
                    .ToDictionary(
                        entry => entry.guid,
                        entry => entry.path,
                        StringComparer.Ordinal);

            var previousFiles =
                GetFiles(result.Accepted)
                    .Where(entry => !string.IsNullOrEmpty(entry.guid))
                    .GroupBy(
                        entry => entry.guid,
                        StringComparer.Ordinal)
                    .ToDictionary(
                        group => group.Key,
                        group => group.First().path,
                        StringComparer.Ordinal);

            var currentObjects =
                new HashSet<string>(
                    manifest.objects.Select(ManifestComparer.GetKey),
                    StringComparer.Ordinal);

            var assetsWithObjects =
                new HashSet<string>(
                    manifest.objects.Select(entry => entry.guid),
                    StringComparer.Ordinal);

            var targets = new LocationLostTargets(new[] { result });

            // Сцены и префабы разбираются целиком: так видно, какая правка или какое поле указывает на удалённый объект.
            var parsedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var reference in references)
            {
                if (!currentFiles.TryGetValue(
                        reference.Guid,
                        out var currentAsset))
                {
                    if (previousFiles.TryGetValue(
                            reference.Guid,
                            out var previousAsset))
                    {
                        AddIssue(
                            result,
                            ValidationSeverity.Error,
                            reference.Source,
                            LostLinkRule,
                            $"Ссылается на файл {previousAsset}, которого нет в версии {manifest.version}.");
                    }

                    continue;
                }

                if (reference.FileId == PrefabAssetFileId
                 || !assetsWithObjects.Contains(reference.Guid)
                 || currentObjects.Contains(ManifestComparer.GetKey(
                        reference.Guid,
                        reference.FileId)))
                {
                    continue;
                }

                if (CanHoldLost(reference.Source))
                {
                    parsedFiles.Add(reference.Source);

                    continue;
                }

                var lostTarget =
                    DescribeLostTarget(
                        result,
                        reference,
                        currentAsset);

                AddIssue(
                    result,
                    ValidationSeverity.Error,
                    reference.Source,
                    LostLinkRule,
                    $"Ссылается на {lostTarget}, которого нет в версии {manifest.version}. Назначьте ссылку заново вручную.");
            }

            foreach (var path in parsedFiles)
            {
                CheckLostLinksInFile(
                    result,
                    path,
                    targets);
            }
        }

        private static void CheckLostLinksInFile(
            AcceptanceResult result,
            string path,
            ILostTargets targets)
        {
            var version = result.Location.Manifest.version;
            var file = UnityYamlFile.Parse(File.ReadAllText(path));

            var lostItems =
                LostOverrideRescue
                    .Find(
                        file,
                        targets)
                    .GroupBy(item => ManifestComparer.GetKey(
                        item.Target.Guid,
                        item.Target.FileId));

            foreach (var group in lostItems)
            {
                var item = group.First();

                var target =
                    targets.Describe(
                        item.Target.Guid,
                        item.Target.FileId);

                var message =
                    item.IsRecreated
                        ? $"Правки на {target}: в версии {version} объект пересоздан с тем же именем, правок — {group.Count()}. Разберите потерянные правки в окне приёма: эти правки перейдут на новый объект сами."
                        : $"Правки на {target}: этого объекта нет в версии {version}, правок — {group.Count()}. Разберите потерянные правки в окне приёма.";

                AddIssue(
                    result,
                    ValidationSeverity.Error,
                    path,
                    LostLinkRule,
                    message);
            }

            var lostReferences =
                LostReferenceFinder.Find(
                    file,
                    targets);

            foreach (var reference in lostReferences)
            {
                AddIssue(
                    result,
                    ValidationSeverity.Error,
                    path,
                    LostReferenceRule,
                    $"Ссылка станет пустой: {reference.Description}. Этого объекта нет в версии {version}. Разберите потерянные правки в окне приёма.");
            }
        }

        private static void DescribeChanges(AcceptanceResult result)
        {
            if (result.Accepted == null)
            {
                result.Changes.Add("Первый приём этой локации.");

                return;
            }

            result.Changes.AddRange(
                ManifestComparer.DescribeFileChanges(
                    result.Accepted,
                    result.Location.Manifest));

            if (result.Accepted.format == ReleaseManifest.CurrentFormat
             && result.Location.Manifest.format == ReleaseManifest.CurrentFormat)
            {
                result.Changes.AddRange(
                    ManifestComparer.DescribeObjectChanges(
                        result.Accepted,
                        result.Location.Manifest));

                result.Changes.AddRange(
                    ManifestComparer.DescribeRecreated(
                        result.Accepted,
                        result.Location.Manifest));
            }
        }

        private static IEnumerable<ReleaseManifest.FileEntry> GetFiles(ReleaseManifest manifest)
            => manifest?.files ?? Enumerable.Empty<ReleaseManifest.FileEntry>();

        private static string Describe(ValidationIssue issue)
            => $"{issue.AssetPath}: [{issue.Rule}] {issue.Message}";

        /// <summary>
        /// Проверяет все подключённые пакеты локаций и выводит проблемы в окно отчёта.
        /// </summary>
        /// <returns>Результаты по каждому пакету.</returns>
        public static List<AcceptanceResult> Run()
        {
            ValidationReport.RemoveRules(Rules);

            var locations = InstalledLocation.FindAll();

            var results =
                locations
                    .Select(location => new AcceptanceResult(
                        location,
                        AcceptedManifests.Load(location.Name)))
                    .ToList();

            // Удалённый файл ищется и по GUID из принятой версии: в новой его уже нет.
            var guids =
                new HashSet<string>(
                    results
                        .SelectMany(result => GetFiles(result.Location.Manifest).Concat(GetFiles(result.Accepted)))
                        .Select(entry => entry.guid)
                        .Where(guid => !string.IsNullOrEmpty(guid)),
                    StringComparer.Ordinal);

            var references =
                guids.Count == 0
                    ? new List<ReferenceScanner.Reference>()
                    : ReferenceScanner.FindAll(guids);

            var conflicts = GuidConflicts.Find();

            foreach (var result in results)
            {
                CheckGuidConflicts(
                    result,
                    conflicts);

                if (result.Location.Manifest == null)
                {
                    // Разработчик может подключить любой коммит локации, чтобы разобраться в проблеме вместе с художником.
                    // Такая версия не ошибка, но принять и закоммитить её нельзя.
                    AddIssue(
                        result,
                        ValidationSeverity.Warning,
                        result.Location.AssetFolder,
                        DeliveryRule,
                        $"Проверочная версия: в {result.Location.Version} нет манифеста выпуска, значит это не выпуск, а коммит локации. Смотреть можно, принять и закоммитить нельзя.");

                    continue;
                }

                if (CheckTag(result))
                {
                    continue;
                }

                CheckVersions(result);
                CheckDelivery(result);

                CheckLostLinks(
                    result,
                    references);

                DescribeChanges(result);
            }

            CheckHolders(results);
            CheckClearedReferences(results);

            return results;
        }

        /// <summary>
        /// Проверка для хука pre-commit: подключённые версии должны быть проверены и приняты.
        /// </summary>
        /// <returns>Ошибки, из-за которых коммит запрещён; пустой список, если коммитить можно.</returns>
        public static List<string> RunForGate()
        {
            var errors = new List<string>();

            foreach (var result in Run())
            {
                errors.AddRange(
                    result.Issues
                        .Where(issue => issue.Severity == ValidationSeverity.Error)
                        .Select(Describe));

                if (result.IsTrial)
                {
                    errors.Add($"{result.Location.Name} {result.Location.Version}: подключён коммит локации, а не выпуск. Перед коммитом верните выпущенную версию пакета.");
                }
                else if (!result.IsAccepted)
                {
                    errors.Add($"{result.Location.Name} {result.Location.Version}: версия не принята. Откройте «{MenuPath}», проверьте изменения и нажмите «Принять», затем добавьте {AcceptedManifests.Folder} в коммит.");
                }
            }

            return errors;
        }
    }
}
