using Android.App;
using Android.Content;
using Android.Provider;
using LibreHaptics.Player.Core.Abstractions;
using LibreHaptics.Player.Core.Models;
using LibreHaptics.Player.Core.Services;
using AndroidUri = Android.Net.Uri;

namespace LibreHaptics.Player.Android.Services;

/// <summary>
/// Android/Meta Quest mod artifact installer, detector, and uninstaller (mod_file, mod_zip).
/// </summary>
public static class AndroidModStorageService
{
    public static bool HasPersistedSafWritePermission(Context? context, string? uriString)
        => HasPersistedSafPermission(context, uriString, requireWrite: true);

    public static bool HasPersistedSafReadPermission(Context? context, string? uriString)
        => HasPersistedSafPermission(context, uriString, requireWrite: false);

    private static bool HasPersistedSafPermission(Context? context, string? uriString, bool requireWrite)
    {
        if (context == null || string.IsNullOrWhiteSpace(uriString)) return false;
        if (!uriString.StartsWith("content://", StringComparison.OrdinalIgnoreCase)) return false;

        try
        {
            var permissions = context.ContentResolver?.PersistedUriPermissions;
            if (permissions == null) return false;

            foreach (var perm in permissions)
            {
                if (perm.IsReadPermission &&
                    (!requireWrite || perm.IsWritePermission) &&
                    string.Equals(perm.Uri?.ToString(), uriString, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    public static bool HasAllFilesAccessPermission()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(30)) return true;
        return global::Android.OS.Environment.IsExternalStorageManager;
    }

    public static void OpenAllFilesAccessSettings(Activity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        if (!OperatingSystem.IsAndroidVersionAtLeast(30)) return;

        try
        {
            var intent = new Intent(Settings.ActionManageAppAllFilesAccessPermission);
            intent.SetData(AndroidUri.Parse($"package:{activity.PackageName}"));
            activity.StartActivity(intent);
        }
        catch
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                try
                {
                    var fallback = new Intent(Settings.ActionManageAllFilesAccessPermission);
                    activity.StartActivity(fallback);
                }
                catch
                {
                }
            }
        }
    }

    public static ModInstallResult InstallModArtifact(
        Context context,
        GameCatalogEntry entry,
        GameInstallArtifact artifact,
        string downloadedTempPath,
        string? configuredFolder)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(artifact);

        if (!File.Exists(downloadedTempPath))
        {
            return new ModInstallResult(
                false, false, false, string.Empty, Array.Empty<string>(),
                $"Temporary mod file not found: {downloadedTempPath}");
        }

        // 1. Persisted SAF tree (content://...) stored in PlayerConfig.GameTargetFolders
        if (!string.IsNullOrWhiteSpace(configuredFolder) &&
            configuredFolder.StartsWith("content://", StringComparison.OrdinalIgnoreCase))
        {
            if (HasPersistedSafWritePermission(context, configuredFolder))
            {
                try
                {
                    return InstallViaSafTree(context, entry, artifact, downloadedTempPath, configuredFolder);
                }
                catch (Exception ex)
                {
                    return new ModInstallResult(
                        false,
                        NeedsSafFolderSelection: true,
                        NeedsAllFilesPermission: false,
                        configuredFolder,
                        Array.Empty<string>(),
                        $"SAF write failed ({ex.Message}). Please select the folder again.");
                }
            }

            return new ModInstallResult(
                false,
                NeedsSafFolderSelection: true,
                NeedsAllFilesPermission: false,
                configuredFolder,
                Array.Empty<string>(),
                "SAF permission expired — select the target game folder again.");
        }

        // 2. Próba bezpośredniego zapisu na /sdcard/...
        string effectiveTargetPath = artifact.GetEffectiveTargetPath();
        string targetDir = !string.IsNullOrWhiteSpace(configuredFolder)
            ? configuredFolder
            : (!string.IsNullOrWhiteSpace(effectiveTargetPath)
                ? effectiveTargetPath
                : Path.Combine("/sdcard/LibreHaptics/mods", GameCatalogEntry.SanitizeFileName(entry.Id)));

        bool isProtectedAndroidData = targetDir.Contains("/Android/data/", StringComparison.OrdinalIgnoreCase) ||
                                      targetDir.Contains("/Android/obb/", StringComparison.OrdinalIgnoreCase);

        try
        {
            Directory.CreateDirectory(targetDir);

            // Szybki test zapisywalności zanim zaczniemy usuwać starsze pliki
            string probePath = Path.Combine(targetDir, $".lh_write_probe_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probePath, "ok");
            File.Delete(probePath);

            var installedFiles = new List<string>();
            var preservePaths = entry.GetEffectiveUninstallSpec().PreservePaths;

            // Walidujemy archiwum ZIP PRZED usunięciem istniejących plików (ochrona przed uszkodzonym/Zip-Slip archiwum)
            if (artifact.GetParsedKind() == GameArtifactKind.ModZip)
            {
                using var validateStream = File.OpenRead(downloadedTempPath);
                foreach (var _ in ModArchiveExtractor.EnumerateSafeEntries(validateStream)) { }
            }

            DeleteMatchingPrefixDirect(targetDir, artifact.ReplacePrefix, preservePaths);

            if (artifact.GetParsedKind() == GameArtifactKind.ModZip)
            {
                var extracted = ModArchiveExtractor.ExtractSafeToDirectory(downloadedTempPath, targetDir);
                installedFiles.AddRange(extracted);
            }
            else
            {
                string fileName = string.IsNullOrWhiteSpace(artifact.FileName)
                    ? Path.GetFileName(downloadedTempPath)
                    : Path.GetFileName(artifact.FileName);
                string dstPath = Path.Combine(targetDir, fileName);
                File.Copy(downloadedTempPath, dstPath, overwrite: true);
                installedFiles.Add(dstPath);
            }

            if (artifact.WriteVersionMarker && !string.IsNullOrWhiteSpace(entry.Id))
            {
                string markerPath = Path.Combine(targetDir, GameCatalogEntry.GetVersionMarkerFileName(entry.Id));
                string ver = !string.IsNullOrWhiteSpace(artifact.Version) ? artifact.Version : entry.Version;
                File.WriteAllText(markerPath, ver ?? string.Empty);
                installedFiles.Add(markerPath);
            }

            return new ModInstallResult(true, false, false, targetDir, installedFiles);
        }
        catch (UnauthorizedAccessException)
        {
            bool needsAllFiles = !isProtectedAndroidData && !artifact.RequiresSaf && !HasAllFilesAccessPermission();
            return new ModInstallResult(
                false,
                NeedsSafFolderSelection: isProtectedAndroidData || artifact.RequiresSaf || !needsAllFiles,
                NeedsAllFilesPermission: needsAllFiles,
                targetDir,
                Array.Empty<string>(),
                "Direct folder access denied (Scoped Storage). Select the target folder via SAF picker.");
        }
        catch (IOException ex)
        {
            bool needsAllFiles = !isProtectedAndroidData && !artifact.RequiresSaf && !HasAllFilesAccessPermission();
            return new ModInstallResult(
                false,
                NeedsSafFolderSelection: isProtectedAndroidData || artifact.RequiresSaf || !needsAllFiles,
                NeedsAllFilesPermission: needsAllFiles,
                targetDir,
                Array.Empty<string>(),
                $"Direct write blocked ({ex.Message}). Use the SAF folder picker.");
        }
    }

    /// <summary>
    /// Wykonuje wszystkie deklaratywne reguły z <c>detection</c> (PackageManager, bezpośredni FS oraz SAF)
    /// i zwraca migawkę <see cref="GameInstallDetectionSnapshot"/> gotową do oceny przez <see cref="GameInstallEvaluator"/>.
    /// </summary>
    public static GameInstallDetectionSnapshot InspectGameDetection(
        Context? context,
        string packsStorageDir,
        GameCatalogEntry entry,
        InstalledGameMeta? meta,
        string? configuredFolder,
        string? systemApkVersion)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var detectionSpec = entry.GetEffectiveDetectionSpec();
        var ruleResults = new List<RuleMatchResult>(detectionSpec.Rules.Count);
        bool storageRestricted = false;

        string? safTreeUri = !string.IsNullOrWhiteSpace(configuredFolder) &&
                             configuredFolder.StartsWith("content://", StringComparison.OrdinalIgnoreCase)
            ? configuredFolder
            : (!string.IsNullOrWhiteSpace(meta?.InstalledTargetFolder) &&
               meta.InstalledTargetFolder.StartsWith("content://", StringComparison.OrdinalIgnoreCase)
                ? meta.InstalledTargetFolder
                : null);

        bool canReadSaf = !string.IsNullOrWhiteSpace(safTreeUri) && HasPersistedSafReadPermission(context, safTreeUri);

        foreach (var rule in detectionSpec.Rules)
        {
            var type = rule.GetParsedType();
            switch (type)
            {
                case DetectionRuleType.Apk:
                {
                    string pkg = !string.IsNullOrWhiteSpace(rule.PackageName)
                        ? rule.PackageName.Trim()
                        : entry.GetEffectiveAndroidPackageName();
                    string? ver = string.Equals(pkg, entry.GetEffectiveAndroidPackageName(), StringComparison.OrdinalIgnoreCase)
                        ? systemApkVersion
                        : AndroidApkInstallerService.TryGetInstalledVersion(context, pkg);

                    bool matched = !string.IsNullOrWhiteSpace(ver);
                    ruleResults.Add(new RuleMatchResult(
                        DetectionRuleType.Apk,
                        matched,
                        ExtractedVersion: matched ? GameVersionComparer.NormalizeRaw(ver) : null,
                        MatchedLocation: matched ? $"APK {pkg}" : null));
                    break;
                }

                case DetectionRuleType.LhfxPack:
                {
                    string packFile = !string.IsNullOrWhiteSpace(rule.FileName)
                        ? rule.FileName.Trim()
                        : $"{GameCatalogEntry.SanitizeFileName(entry.Id)}.lhfxpack";
                    string expectedPath = Path.Combine(packsStorageDir, packFile);
                    bool exists = (!string.IsNullOrWhiteSpace(meta?.LocalPackPath) && File.Exists(meta.LocalPackPath)) ||
                                  File.Exists(expectedPath);
                    ruleResults.Add(new RuleMatchResult(
                        DetectionRuleType.LhfxPack,
                        exists,
                        ExtractedVersion: null,
                        MatchedLocation: exists ? packFile : null));
                    break;
                }

                case DetectionRuleType.Directory:
                {
                    var res = EvaluateDirectoryRule(context, rule, configuredFolder, safTreeUri, canReadSaf, ref storageRestricted);
                    ruleResults.Add(res);
                    break;
                }

                case DetectionRuleType.File:
                {
                    var res = EvaluateFileRule(context, rule, configuredFolder, safTreeUri, canReadSaf, ref storageRestricted);
                    ruleResults.Add(res);
                    break;
                }

                case DetectionRuleType.FilePrefix:
                {
                    var res = EvaluateFilePrefixRule(context, rule, configuredFolder, safTreeUri, canReadSaf, ref storageRestricted);
                    ruleResults.Add(res);
                    break;
                }

                case DetectionRuleType.VersionFile:
                {
                    var res = EvaluateVersionFileRule(context, rule, configuredFolder, safTreeUri, canReadSaf, ref storageRestricted);
                    ruleResults.Add(res);
                    break;
                }
            }
        }

        bool metaPackExists = !string.IsNullOrWhiteSpace(meta?.LocalPackPath) && File.Exists(meta.LocalPackPath);
        bool anyTrackedExists = CheckAnyTrackedArtifactExists(context, meta, safTreeUri, canReadSaf, entry);

        return new GameInstallDetectionSnapshot(
            meta,
            metaPackExists,
            anyTrackedExists,
            systemApkVersion,
            ruleResults,
            storageRestricted);
    }

    /// <summary>
    /// Wykonuje deklaratywną sekcję <c>uninstall</c> dla plików na dysku (bezpośredni FS + SAF)
    /// z twardym egzekwowaniem ochrony <c>preservePaths</c> i katalogów systemowych.
    /// </summary>
    public static ModUninstallResult UninstallModArtifacts(
        Context? context,
        GameCatalogEntry entry,
        InstalledGameMeta? meta,
        string? configuredFolder)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var spec = entry.GetEffectiveUninstallSpec();

        int deletedCount = 0;
        int skippedProtected = 0;

        string? safTreeUri = !string.IsNullOrWhiteSpace(configuredFolder) &&
                             configuredFolder.StartsWith("content://", StringComparison.OrdinalIgnoreCase)
            ? configuredFolder
            : (!string.IsNullOrWhiteSpace(meta?.InstalledTargetFolder) &&
               meta.InstalledTargetFolder.StartsWith("content://", StringComparison.OrdinalIgnoreCase)
                ? meta.InstalledTargetFolder
                : null);

        bool canWriteSaf = !string.IsNullOrWhiteSpace(safTreeUri) && HasPersistedSafWritePermission(context, safTreeUri);

        // 1. Śledzone pliki z .meta.json
        if (spec.DeleteTrackedFiles && meta?.InstalledArtifactFiles is { Count: > 0 })
        {
            foreach (string tracked in meta.InstalledArtifactFiles)
            {
                if (string.IsNullOrWhiteSpace(tracked)) continue;

                if (Path.IsPathRooted(tracked))
                {
                    if (!GameInstallEvaluator.IsSafeDeletionPath(tracked, spec.PreservePaths))
                    {
                        skippedProtected++;
                        continue;
                    }

                    try
                    {
                        if (File.Exists(tracked))
                        {
                            File.Delete(tracked);
                            deletedCount++;
                        }
                    }
                    catch
                    {
                    }
                }
                else if (canWriteSaf && context?.ContentResolver != null)
                {
                    var candidateSubPaths = entry.GetEffectiveArtifacts()
                        .Where(a => a.GetParsedKind() is GameArtifactKind.ModFile or GameArtifactKind.ModZip)
                        .Select(a => a.SafRelativeSubPath ?? string.Empty)
                        .Append(string.Empty)
                        .Distinct(StringComparer.OrdinalIgnoreCase);

                    foreach (string subPath in candidateSubPaths)
                    {
                        int removed = DeleteRelativePathInSafTree(context.ContentResolver, safTreeUri!, subPath, tracked);
                        if (removed > 0)
                        {
                            deletedCount += removed;
                            break;
                        }
                    }
                }
            }
        }

        // 2. Jawne reguły deleteFiles
        foreach (var fileRule in spec.DeleteFiles)
        {
            if (string.IsNullOrWhiteSpace(fileRule.FileName)) continue;

            if (!string.IsNullOrWhiteSpace(fileRule.Path))
            {
                string fullPath = Path.Combine(fileRule.Path, fileRule.FileName);
                if (!GameInstallEvaluator.IsSafeDeletionPath(fullPath, spec.PreservePaths))
                {
                    skippedProtected++;
                }
                else
                {
                    try
                    {
                        if (File.Exists(fullPath))
                        {
                            File.Delete(fullPath);
                            deletedCount++;
                        }
                    }
                    catch
                    {
                    }
                }
            }

            if (canWriteSaf && context?.ContentResolver != null)
            {
                deletedCount += DeleteRelativePathInSafTree(
                    context.ContentResolver,
                    safTreeUri!,
                    fileRule.SafRelativeSubPath,
                    fileRule.FileName);
            }
        }

        // 3. Reguły deletePrefixes (czyszczą także pliki wgrane ręcznie spoza Playera Lite)
        foreach (var prefixRule in spec.DeletePrefixes)
        {
            if (string.IsNullOrWhiteSpace(prefixRule.Prefix)) continue;

            string? directDir = !string.IsNullOrWhiteSpace(prefixRule.Path)
                ? prefixRule.Path
                : (!string.IsNullOrWhiteSpace(configuredFolder) && !configuredFolder.StartsWith("content://", StringComparison.OrdinalIgnoreCase)
                    ? configuredFolder
                    : null);

            if (!string.IsNullOrWhiteSpace(directDir) && Directory.Exists(directDir))
            {
                deletedCount += DeleteMatchingPrefixDirect(directDir, prefixRule.Prefix, spec.PreservePaths, ref skippedProtected);
            }

            if (canWriteSaf && context?.ContentResolver != null)
            {
                var treeUri = AndroidUri.Parse(safTreeUri!);
                if (treeUri != null)
                {
                    var dirUri = TryResolveSafDirectory(context.ContentResolver, treeUri, prefixRule.SafRelativeSubPath);
                    if (dirUri != null)
                    {
                        string dirDocId = DocumentsContract.GetDocumentId(dirUri)!;
                        deletedCount += DeleteMatchingSafChildren(context.ContentResolver, treeUri, dirDocId, prefixRule.Prefix, exactName: null);
                    }
                }
            }
        }

        // 4. Usunięcie ewentualnego znacznika wersji .lh_mod_<id>.version
        string markerFile = GameCatalogEntry.GetVersionMarkerFileName(entry.Id);
        foreach (var artifact in entry.GetEffectiveArtifacts())
        {
            if (artifact.GetParsedKind() is not (GameArtifactKind.ModFile or GameArtifactKind.ModZip)) continue;
            string dir = artifact.GetEffectiveTargetPath();
            if (!string.IsNullOrWhiteSpace(dir))
            {
                string markerPath = Path.Combine(dir, markerFile);
                if (GameInstallEvaluator.IsSafeDeletionPath(markerPath, spec.PreservePaths) && File.Exists(markerPath))
                {
                    try
                    {
                        File.Delete(markerPath);
                        deletedCount++;
                    }
                    catch
                    {
                    }
                }
            }

            if (canWriteSaf && context?.ContentResolver != null)
            {
                deletedCount += DeleteRelativePathInSafTree(
                    context.ContentResolver,
                    safTreeUri!,
                    artifact.SafRelativeSubPath,
                    markerFile);
            }
        }

        // 5. Jawne deleteFolders (TYLKO gdy przechodzą twardą weryfikację bezpieczeństwa + preservePaths!)
        foreach (string folder in spec.DeleteFolders)
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            if (!GameInstallEvaluator.IsSafeDeletionPath(folder, spec.PreservePaths))
            {
                skippedProtected++;
                continue;
            }

            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                    deletedCount++;
                }
            }
            catch
            {
            }
        }

        string? warning = skippedProtected > 0
            ? $"Skipped {skippedProtected} protected path(s) (preservePaths)."
            : null;

        return new ModUninstallResult(deletedCount, skippedProtected, warning);
    }

    private static RuleMatchResult EvaluateDirectoryRule(
        Context? context,
        GameDetectionRule rule,
        string? configuredFolder,
        string? safTreeUri,
        bool canReadSaf,
        ref bool storageRestricted)
    {
        if (canReadSaf && context?.ContentResolver != null && !string.IsNullOrWhiteSpace(safTreeUri))
        {
            var treeUri = AndroidUri.Parse(safTreeUri);
            if (treeUri != null)
            {
                var dirUri = TryResolveSafDirectory(context.ContentResolver, treeUri, rule.SafRelativeSubPath);
                if (dirUri != null)
                {
                    bool ok = rule.RequiredFiles.Count == 0 ||
                              AllRequiredFilesPresentInSaf(context.ContentResolver, treeUri, dirUri, rule.RequiredFiles);
                    if (ok)
                    {
                        return new RuleMatchResult(DetectionRuleType.Directory, true, null, "SAF/" + (rule.SafRelativeSubPath ?? string.Empty));
                    }
                }
            }
        }

        string? directDir = !string.IsNullOrWhiteSpace(rule.Path)
            ? rule.Path.Trim()
            : (!string.IsNullOrWhiteSpace(configuredFolder) && !configuredFolder.StartsWith("content://", StringComparison.OrdinalIgnoreCase)
                ? configuredFolder
                : null);

        if (string.IsNullOrWhiteSpace(directDir))
            return new RuleMatchResult(DetectionRuleType.Directory, false);

        try
        {
            if (!Directory.Exists(directDir))
            {
                if (IsRestrictedDirectSdcardPath(directDir))
                    storageRestricted = true;
                return new RuleMatchResult(DetectionRuleType.Directory, false);
            }

            if (rule.RequiredFiles.Count == 0)
            {
                return new RuleMatchResult(DetectionRuleType.Directory, true, null, directDir);
            }

            bool allFound = true;
            foreach (string req in rule.RequiredFiles)
            {
                if (string.IsNullOrWhiteSpace(req)) continue;
                string full = Path.Combine(directDir, req);
                if (!File.Exists(full) && !Directory.Exists(full))
                {
                    allFound = false;
                    break;
                }
            }

            if (!allFound && IsRestrictedDirectSdcardPath(directDir))
            {
                storageRestricted = true;
            }

            return new RuleMatchResult(DetectionRuleType.Directory, allFound, null, allFound ? directDir : null);
        }
        catch (UnauthorizedAccessException)
        {
            storageRestricted = true;
            return new RuleMatchResult(DetectionRuleType.Directory, false);
        }
        catch
        {
            return new RuleMatchResult(DetectionRuleType.Directory, false);
        }
    }

    private static RuleMatchResult EvaluateFileRule(
        Context? context,
        GameDetectionRule rule,
        string? configuredFolder,
        string? safTreeUri,
        bool canReadSaf,
        ref bool storageRestricted)
    {
        if (string.IsNullOrWhiteSpace(rule.FileName))
            return new RuleMatchResult(DetectionRuleType.File, false);

        if (canReadSaf && context?.ContentResolver != null && !string.IsNullOrWhiteSpace(safTreeUri))
        {
            var treeUri = AndroidUri.Parse(safTreeUri);
            if (treeUri != null)
            {
                var dirUri = TryResolveSafDirectory(context.ContentResolver, treeUri, rule.SafRelativeSubPath);
                if (dirUri != null && TryFindSafChildFile(context.ContentResolver, treeUri, dirUri, rule.FileName, out var foundName, out _))
                {
                    string? ver = GameVersionComparer.TryExtractVersionFromFileName(foundName, null, rule.VersionRegex);
                    return new RuleMatchResult(DetectionRuleType.File, true, ver, $"SAF/{foundName}");
                }
            }
        }

        string? directDir = !string.IsNullOrWhiteSpace(rule.Path)
            ? rule.Path.Trim()
            : (!string.IsNullOrWhiteSpace(configuredFolder) && !configuredFolder.StartsWith("content://", StringComparison.OrdinalIgnoreCase)
                ? configuredFolder
                : null);

        if (string.IsNullOrWhiteSpace(directDir))
            return new RuleMatchResult(DetectionRuleType.File, false);

        try
        {
            string fullPath = Path.Combine(directDir, rule.FileName);
            if (File.Exists(fullPath))
            {
                string? ver = GameVersionComparer.TryExtractVersionFromFileName(rule.FileName, null, rule.VersionRegex);
                return new RuleMatchResult(DetectionRuleType.File, true, ver, fullPath);
            }

            if (IsRestrictedDirectSdcardPath(directDir))
                storageRestricted = true;
        }
        catch (UnauthorizedAccessException)
        {
            storageRestricted = true;
        }
        catch
        {
        }

        return new RuleMatchResult(DetectionRuleType.File, false);
    }

    private static RuleMatchResult EvaluateFilePrefixRule(
        Context? context,
        GameDetectionRule rule,
        string? configuredFolder,
        string? safTreeUri,
        bool canReadSaf,
        ref bool storageRestricted)
    {
        if (string.IsNullOrWhiteSpace(rule.Prefix))
            return new RuleMatchResult(DetectionRuleType.FilePrefix, false);

        var matchedNames = new List<(string Name, string Location)>();

        if (canReadSaf && context?.ContentResolver != null && !string.IsNullOrWhiteSpace(safTreeUri))
        {
            var treeUri = AndroidUri.Parse(safTreeUri);
            if (treeUri != null)
            {
                var dirUri = TryResolveSafDirectory(context.ContentResolver, treeUri, rule.SafRelativeSubPath);
                if (dirUri != null)
                {
                    foreach (string name in EnumerateSafChildFileNames(context.ContentResolver, treeUri, dirUri))
                    {
                        if (MatchesPrefixAndExtension(name, rule.Prefix, rule.Extension))
                        {
                            matchedNames.Add((name, $"SAF/{name}"));
                        }
                    }
                }
            }
        }

        string? directDir = !string.IsNullOrWhiteSpace(rule.Path)
            ? rule.Path.Trim()
            : (!string.IsNullOrWhiteSpace(configuredFolder) && !configuredFolder.StartsWith("content://", StringComparison.OrdinalIgnoreCase)
                ? configuredFolder
                : null);

        if (matchedNames.Count == 0 && !string.IsNullOrWhiteSpace(directDir))
        {
            try
            {
                if (Directory.Exists(directDir))
                {
                    foreach (string fullPath in Directory.EnumerateFiles(directDir))
                    {
                        string name = Path.GetFileName(fullPath);
                        if (MatchesPrefixAndExtension(name, rule.Prefix, rule.Extension))
                        {
                            matchedNames.Add((name, fullPath));
                        }
                    }
                }
                else if (IsRestrictedDirectSdcardPath(directDir))
                {
                    storageRestricted = true;
                }
            }
            catch (UnauthorizedAccessException)
            {
                storageRestricted = true;
            }
            catch
            {
            }
        }

        if (matchedNames.Count == 0)
            return new RuleMatchResult(DetectionRuleType.FilePrefix, false);

        // Wybierz najwyższą wersję jeśli istnieje więcej niż jeden pasujący plik
        string? bestVer = null;
        string bestLoc = matchedNames[0].Location;

        foreach (var (name, loc) in matchedNames)
        {
            string? ver = GameVersionComparer.TryExtractVersionFromFileName(name, rule.Prefix, rule.VersionRegex);
            if (!string.IsNullOrWhiteSpace(ver) &&
                (string.IsNullOrWhiteSpace(bestVer) || GameVersionComparer.Compare(ver, bestVer) > 0))
            {
                bestVer = ver;
                bestLoc = loc;
            }
        }

        return new RuleMatchResult(DetectionRuleType.FilePrefix, true, bestVer, bestLoc);
    }

    private static RuleMatchResult EvaluateVersionFileRule(
        Context? context,
        GameDetectionRule rule,
        string? configuredFolder,
        string? safTreeUri,
        bool canReadSaf,
        ref bool storageRestricted)
    {
        if (string.IsNullOrWhiteSpace(rule.FileName))
            return new RuleMatchResult(DetectionRuleType.VersionFile, false);

        if (canReadSaf && context?.ContentResolver != null && !string.IsNullOrWhiteSpace(safTreeUri))
        {
            var treeUri = AndroidUri.Parse(safTreeUri);
            if (treeUri != null)
            {
                var dirUri = TryResolveSafDirectory(context.ContentResolver, treeUri, rule.SafRelativeSubPath);
                if (dirUri != null &&
                    TryFindSafChildFile(context.ContentResolver, treeUri, dirUri, rule.FileName, out var foundName, out var fileUri) &&
                    fileUri != null)
                {
                    string? text = TryReadSafSmallText(context.ContentResolver, fileUri);
                    string? ver = GameVersionComparer.TryExtractVersionFromContent(text, rule.JsonProperty);
                    return new RuleMatchResult(DetectionRuleType.VersionFile, true, ver, $"SAF/{foundName}");
                }
            }
        }

        string? directDir = !string.IsNullOrWhiteSpace(rule.Path)
            ? rule.Path.Trim()
            : (!string.IsNullOrWhiteSpace(configuredFolder) && !configuredFolder.StartsWith("content://", StringComparison.OrdinalIgnoreCase)
                ? configuredFolder
                : null);

        if (string.IsNullOrWhiteSpace(directDir))
            return new RuleMatchResult(DetectionRuleType.VersionFile, false);

        try
        {
            string fullPath = Path.Combine(directDir, rule.FileName);
            if (File.Exists(fullPath))
            {
                string text = File.ReadAllText(fullPath);
                string? ver = GameVersionComparer.TryExtractVersionFromContent(text, rule.JsonProperty);
                return new RuleMatchResult(DetectionRuleType.VersionFile, true, ver, fullPath);
            }

            if (IsRestrictedDirectSdcardPath(directDir))
                storageRestricted = true;
        }
        catch (UnauthorizedAccessException)
        {
            storageRestricted = true;
        }
        catch
        {
        }

        return new RuleMatchResult(DetectionRuleType.VersionFile, false);
    }

    private static bool CheckAnyTrackedArtifactExists(
        Context? context,
        InstalledGameMeta? meta,
        string? safTreeUri,
        bool canReadSaf,
        GameCatalogEntry entry)
    {
        if (meta?.InstalledArtifactFiles is not { Count: > 0 }) return false;

        foreach (string tracked in meta.InstalledArtifactFiles)
        {
            if (string.IsNullOrWhiteSpace(tracked)) continue;
            if (Path.IsPathRooted(tracked))
            {
                try
                {
                    if (File.Exists(tracked)) return true;
                }
                catch
                {
                }
            }
            else if (canReadSaf && context?.ContentResolver != null && !string.IsNullOrWhiteSpace(safTreeUri))
            {
                var treeUri = AndroidUri.Parse(safTreeUri);
                if (treeUri != null)
                {
                    var candidateSubPaths = entry.GetEffectiveArtifacts()
                        .Where(a => a.GetParsedKind() is GameArtifactKind.ModFile or GameArtifactKind.ModZip)
                        .Select(a => a.SafRelativeSubPath ?? string.Empty)
                        .Append(string.Empty)
                        .Distinct(StringComparer.OrdinalIgnoreCase);

                    foreach (string subPath in candidateSubPaths)
                    {
                        if (ExistsRelativePathInSafTree(context.ContentResolver, treeUri, subPath, tracked))
                            return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool IsRestrictedDirectSdcardPath(string dir)
    {
        if (dir.Contains("/Android/data/", StringComparison.OrdinalIgnoreCase) ||
            dir.Contains("/Android/obb/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return OperatingSystem.IsAndroidVersionAtLeast(30) &&
               !HasAllFilesAccessPermission() &&
               (dir.StartsWith("/sdcard/", StringComparison.OrdinalIgnoreCase) ||
                dir.StartsWith("/storage/emulated/0/", StringComparison.OrdinalIgnoreCase));
    }

    private static bool MatchesPrefixAndExtension(string fileName, string prefix, string? extension)
    {
        if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrWhiteSpace(extension))
        {
            string ext = extension.StartsWith('.') ? extension : "." + extension;
            if (!fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static ModInstallResult InstallViaSafTree(
        Context context,
        GameCatalogEntry entry,
        GameInstallArtifact artifact,
        string downloadedTempPath,
        string treeUriString)
    {
        var resolver = context.ContentResolver
            ?? throw new InvalidOperationException("ContentResolver unavailable for SAF write.");
        var treeUri = AndroidUri.Parse(treeUriString)
            ?? throw new InvalidOperationException($"Invalid SAF URI: {treeUriString}");

        string treeDocId = DocumentsContract.GetTreeDocumentId(treeUri)
            ?? throw new InvalidOperationException("Selected URI is not a SAF document tree.");
        var currentDirUri = DocumentsContract.BuildDocumentUriUsingTree(treeUri, treeDocId)!;

        // Nawigacja lub utworzenie podfolderu SafRelativeSubPath (np. "Mods"),
        // z inteligentnym pomijaniem już otwartego prefiksu (np. gdy użytkownik wskazał "files" vs "files/Mods").
        if (!string.IsNullOrWhiteSpace(artifact.SafRelativeSubPath))
        {
            string[] segments = artifact.SafRelativeSubPath
                .Replace('\\', '/')
                .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (segments.Length > 0)
            {
                string rootName = TryGetDocumentDisplayName(resolver, currentDirUri) ?? string.Empty;
                int startIndex = ComputeSafSubPathStartIndex(rootName, treeDocId, segments);
                for (int i = startIndex; i < segments.Length; i++)
                {
                    currentDirUri = FindOrCreateSafDirectory(resolver, treeUri, currentDirUri, segments[i]);
                }
            }
        }

        // Walidacja archiwum ZIP PRZED usunięciem starszych plików z drzewa SAF
        if (artifact.GetParsedKind() == GameArtifactKind.ModZip)
        {
            using var validateStream = File.OpenRead(downloadedTempPath);
            foreach (var _ in ModArchiveExtractor.EnumerateSafeEntries(validateStream)) { }
        }

        string targetDocId = DocumentsContract.GetDocumentId(currentDirUri)!;
        if (!string.IsNullOrWhiteSpace(artifact.ReplacePrefix))
        {
            DeleteMatchingSafChildren(resolver, treeUri, targetDocId, artifact.ReplacePrefix, exactName: null);
        }

        var installedFiles = new List<string>();

        if (artifact.GetParsedKind() == GameArtifactKind.ModZip)
        {
            using var zipStream = File.OpenRead(downloadedTempPath);
            foreach (var (safeRelPath, zipEntry) in ModArchiveExtractor.EnumerateSafeEntries(zipStream))
            {
                string[] parts = safeRelPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;

                var parentUri = currentDirUri;
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    parentUri = FindOrCreateSafDirectory(resolver, treeUri, parentUri, parts[i]);
                }

                string fileName = parts[^1];
                string parentDocId = DocumentsContract.GetDocumentId(parentUri)!;
                DeleteMatchingSafChildren(resolver, treeUri, parentDocId, prefix: null, exactName: fileName);

                var createdUri = DocumentsContract.CreateDocument(resolver, parentUri, ResolveMimeType(fileName), fileName)
                    ?? throw new IOException($"Failed to create SAF file: {safeRelPath}");

                using (var entryStream = zipEntry.Open())
                using (var outStream = resolver.OpenOutputStream(createdUri, "w")
                    ?? throw new IOException($"Failed to open SAF write stream for: {safeRelPath}"))
                {
                    entryStream.CopyTo(outStream);
                    outStream.Flush();
                }

                installedFiles.Add(safeRelPath);
            }
        }
        else
        {
            string fileName = string.IsNullOrWhiteSpace(artifact.FileName)
                ? Path.GetFileName(downloadedTempPath)
                : Path.GetFileName(artifact.FileName);

            DeleteMatchingSafChildren(resolver, treeUri, targetDocId, prefix: null, exactName: fileName);

            var createdUri = DocumentsContract.CreateDocument(resolver, currentDirUri, ResolveMimeType(fileName), fileName)
                ?? throw new IOException($"Failed to create SAF file: {fileName}");

            using (var src = File.OpenRead(downloadedTempPath))
            using (var dst = resolver.OpenOutputStream(createdUri, "w")
                ?? throw new IOException($"Failed to open SAF write stream for: {fileName}"))
            {
                src.CopyTo(dst);
                dst.Flush();
            }

            installedFiles.Add(fileName);
        }

        if (artifact.WriteVersionMarker && !string.IsNullOrWhiteSpace(entry.Id))
        {
            string markerName = GameCatalogEntry.GetVersionMarkerFileName(entry.Id);
            string ver = !string.IsNullOrWhiteSpace(artifact.Version) ? artifact.Version : entry.Version;
            DeleteMatchingSafChildren(resolver, treeUri, targetDocId, prefix: null, exactName: markerName);

            // application/octet-stream zapobiega dopisywaniu przez Androida rozszerzenia ".txt" do pliku .version
            var markerUri = DocumentsContract.CreateDocument(resolver, currentDirUri, "application/octet-stream", markerName);
            if (markerUri != null)
            {
                using var dst = resolver.OpenOutputStream(markerUri, "w");
                if (dst != null)
                {
                    byte[] bytes = System.Text.Encoding.UTF8.GetBytes(ver ?? string.Empty);
                    dst.Write(bytes, 0, bytes.Length);
                    dst.Flush();
                    installedFiles.Add(markerName);
                }
            }
        }

        return new ModInstallResult(true, false, false, treeUriString, installedFiles);
    }

    private static AndroidUri? TryResolveSafDirectory(ContentResolver resolver, AndroidUri treeUri, string? relativeSubPath)
    {
        try
        {
            string? treeDocId = DocumentsContract.GetTreeDocumentId(treeUri);
            if (string.IsNullOrEmpty(treeDocId)) return null;

            var currentDirUri = DocumentsContract.BuildDocumentUriUsingTree(treeUri, treeDocId);
            if (currentDirUri == null) return null;

            if (string.IsNullOrWhiteSpace(relativeSubPath))
                return currentDirUri;

            string[] segments = relativeSubPath
                .Replace('\\', '/')
                .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (segments.Length == 0) return currentDirUri;

            string rootName = TryGetDocumentDisplayName(resolver, currentDirUri) ?? string.Empty;
            int startIndex = ComputeSafSubPathStartIndex(rootName, treeDocId, segments);

            for (int i = startIndex; i < segments.Length; i++)
            {
                currentDirUri = TryFindSafChildDirectory(resolver, treeUri, currentDirUri, segments[i]);
                if (currentDirUri == null) return null;
            }

            return currentDirUri;
        }
        catch
        {
            return null;
        }
    }

    internal static int ComputeSafSubPathStartIndex(string rootName, string treeDocId, string[] segments)
    {
        for (int i = segments.Length - 1; i >= 0; i--)
        {
            if (i > 0)
            {
                string joinedPrefix = string.Join('/', segments, 0, i + 1);
                if (treeDocId.EndsWith("/" + joinedPrefix, StringComparison.OrdinalIgnoreCase) ||
                    treeDocId.EndsWith(":" + joinedPrefix, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(treeDocId, joinedPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return i + 1;
                }
            }
            else
            {
                string seg = segments[0];
                if (string.Equals(rootName, seg, StringComparison.OrdinalIgnoreCase) ||
                    treeDocId.EndsWith("/" + seg, StringComparison.OrdinalIgnoreCase) ||
                    treeDocId.EndsWith(":" + seg, StringComparison.OrdinalIgnoreCase))
                {
                    return 1;
                }
            }
        }

        return 0;
    }

    private static AndroidUri? TryFindSafChildDirectory(
        ContentResolver resolver,
        AndroidUri treeUri,
        AndroidUri parentDocUri,
        string dirName)
    {
        string? parentDocId = DocumentsContract.GetDocumentId(parentDocUri);
        if (string.IsNullOrEmpty(parentDocId)) return null;

        var childrenUri = DocumentsContract.BuildChildDocumentsUriUsingTree(treeUri, parentDocId)!;
        string[] projection =
        [
            DocumentsContract.Document.ColumnDocumentId,
            DocumentsContract.Document.ColumnDisplayName,
            DocumentsContract.Document.ColumnMimeType
        ];

        using var cursor = resolver.Query(childrenUri, projection, null, null, null);
        if (cursor == null) return null;

        while (cursor.MoveToNext())
        {
            string? childId = cursor.GetString(0);
            string? displayName = cursor.GetString(1);
            string? mimeType = cursor.GetString(2);

            if (!string.IsNullOrEmpty(childId) &&
                string.Equals(displayName, dirName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(mimeType, DocumentsContract.Document.MimeTypeDir, StringComparison.Ordinal))
            {
                return DocumentsContract.BuildDocumentUriUsingTree(treeUri, childId);
            }
        }

        return null;
    }

    private static bool TryFindSafChildFile(
        ContentResolver resolver,
        AndroidUri treeUri,
        AndroidUri parentDocUri,
        string fileName,
        out string matchedName,
        out AndroidUri? fileUri)
    {
        matchedName = string.Empty;
        fileUri = null;

        string? parentDocId = DocumentsContract.GetDocumentId(parentDocUri);
        if (string.IsNullOrEmpty(parentDocId)) return false;

        var childrenUri = DocumentsContract.BuildChildDocumentsUriUsingTree(treeUri, parentDocId)!;
        string[] projection =
        [
            DocumentsContract.Document.ColumnDocumentId,
            DocumentsContract.Document.ColumnDisplayName,
            DocumentsContract.Document.ColumnMimeType
        ];

        using var cursor = resolver.Query(childrenUri, projection, null, null, null);
        if (cursor == null) return false;

        while (cursor.MoveToNext())
        {
            string? childId = cursor.GetString(0);
            string? displayName = cursor.GetString(1);
            string? mimeType = cursor.GetString(2);

            if (!string.IsNullOrEmpty(childId) &&
                !string.IsNullOrEmpty(displayName) &&
                !string.Equals(mimeType, DocumentsContract.Document.MimeTypeDir, StringComparison.Ordinal) &&
                string.Equals(displayName, fileName, StringComparison.OrdinalIgnoreCase))
            {
                matchedName = displayName;
                fileUri = DocumentsContract.BuildDocumentUriUsingTree(treeUri, childId);
                return true;
            }
        }

        return false;
    }

    private static bool AllRequiredFilesPresentInSaf(
        ContentResolver resolver,
        AndroidUri treeUri,
        AndroidUri dirUri,
        IEnumerable<string> requiredFiles)
    {
        HashSet<string>? rootNames = null;
        foreach (string req in requiredFiles)
        {
            if (string.IsNullOrWhiteSpace(req)) continue;
            string[] parts = req.Trim()
                .Replace('\\', '/')
                .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0) continue;

            if (parts.Length == 1)
            {
                rootNames ??= new HashSet<string>(EnumerateSafChildAllNames(resolver, treeUri, dirUri), StringComparer.OrdinalIgnoreCase);
                if (!rootNames.Contains(parts[0])) return false;
            }
            else
            {
                var current = dirUri;
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    current = TryFindSafChildDirectory(resolver, treeUri, current, parts[i]);
                    if (current == null) return false;
                }
                var leafNames = new HashSet<string>(EnumerateSafChildAllNames(resolver, treeUri, current), StringComparer.OrdinalIgnoreCase);
                if (!leafNames.Contains(parts[^1])) return false;
            }
        }
        return true;
    }

    private static List<string> EnumerateSafChildFileNames(ContentResolver resolver, AndroidUri treeUri, AndroidUri parentDocUri)
    {
        var result = new List<string>();
        string? parentDocId = DocumentsContract.GetDocumentId(parentDocUri);
        if (string.IsNullOrEmpty(parentDocId)) return result;

        var childrenUri = DocumentsContract.BuildChildDocumentsUriUsingTree(treeUri, parentDocId)!;
        string[] projection =
        [
            DocumentsContract.Document.ColumnDisplayName,
            DocumentsContract.Document.ColumnMimeType
        ];

        using var cursor = resolver.Query(childrenUri, projection, null, null, null);
        if (cursor == null) return result;

        while (cursor.MoveToNext())
        {
            string? displayName = cursor.GetString(0);
            string? mimeType = cursor.GetString(1);
            if (!string.IsNullOrEmpty(displayName) &&
                !string.Equals(mimeType, DocumentsContract.Document.MimeTypeDir, StringComparison.Ordinal))
            {
                result.Add(displayName);
            }
        }

        return result;
    }

    private static List<string> EnumerateSafChildAllNames(ContentResolver resolver, AndroidUri treeUri, AndroidUri parentDocUri)
    {
        var result = new List<string>();
        string? parentDocId = DocumentsContract.GetDocumentId(parentDocUri);
        if (string.IsNullOrEmpty(parentDocId)) return result;

        var childrenUri = DocumentsContract.BuildChildDocumentsUriUsingTree(treeUri, parentDocId)!;
        string[] projection = [DocumentsContract.Document.ColumnDisplayName];

        using var cursor = resolver.Query(childrenUri, projection, null, null, null);
        if (cursor == null) return result;

        while (cursor.MoveToNext())
        {
            string? displayName = cursor.GetString(0);
            if (!string.IsNullOrEmpty(displayName))
                result.Add(displayName);
        }

        return result;
    }

    private static bool ExistsRelativePathInSafTree(
        ContentResolver resolver,
        AndroidUri treeUri,
        string? safRelativeSubPath,
        string relativeFilePath)
    {
        var dirUri = TryResolveSafDirectory(resolver, treeUri, safRelativeSubPath);
        if (dirUri == null) return false;

        string[] parts = relativeFilePath
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;

        var current = dirUri;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            current = TryFindSafChildDirectory(resolver, treeUri, current, parts[i]);
            if (current == null) return false;
        }

        return TryFindSafChildFile(resolver, treeUri, current, parts[^1], out _, out _);
    }

    private static int DeleteRelativePathInSafTree(
        ContentResolver resolver,
        string safTreeUriString,
        string? safRelativeSubPath,
        string relativeFilePath)
    {
        try
        {
            var treeUri = AndroidUri.Parse(safTreeUriString);
            if (treeUri == null) return 0;

            var dirUri = TryResolveSafDirectory(resolver, treeUri, safRelativeSubPath);
            if (dirUri == null) return 0;

            string[] parts = relativeFilePath
                .Replace('\\', '/')
                .Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return 0;

            var current = dirUri;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                current = TryFindSafChildDirectory(resolver, treeUri, current, parts[i]);
                if (current == null) return 0;
            }

            string parentDocId = DocumentsContract.GetDocumentId(current)!;
            return DeleteMatchingSafChildren(resolver, treeUri, parentDocId, prefix: null, exactName: parts[^1]);
        }
        catch
        {
            return 0;
        }
    }

    private static string? TryReadSafSmallText(ContentResolver resolver, AndroidUri fileUri)
    {
        try
        {
            using var stream = resolver.OpenInputStream(fileUri);
            if (stream == null) return null;
            using var reader = new StreamReader(stream);
            char[] buf = new char[32768];
            int read = reader.ReadBlock(buf, 0, buf.Length);
            return read > 0 ? new string(buf, 0, read) : null;
        }
        catch
        {
            return null;
        }
    }

    private static AndroidUri FindOrCreateSafDirectory(
        ContentResolver resolver,
        AndroidUri treeUri,
        AndroidUri parentDocUri,
        string dirName)
    {
        var existing = TryFindSafChildDirectory(resolver, treeUri, parentDocUri, dirName);
        if (existing != null) return existing;

        return DocumentsContract.CreateDocument(
            resolver,
            parentDocUri,
            DocumentsContract.Document.MimeTypeDir,
            dirName) ?? throw new IOException($"Failed to create SAF subdirectory '{dirName}'.");
    }

    private static int DeleteMatchingSafChildren(
        ContentResolver resolver,
        AndroidUri treeUri,
        string parentDocId,
        string? prefix,
        string? exactName)
    {
        if (string.IsNullOrEmpty(prefix) && string.IsNullOrEmpty(exactName)) return 0;

        var childrenUri = DocumentsContract.BuildChildDocumentsUriUsingTree(treeUri, parentDocId)!;
        string[] projection =
        [
            DocumentsContract.Document.ColumnDocumentId,
            DocumentsContract.Document.ColumnDisplayName,
            DocumentsContract.Document.ColumnMimeType
        ];

        var toDelete = new List<AndroidUri>();
        using (var cursor = resolver.Query(childrenUri, projection, null, null, null))
        {
            if (cursor != null)
            {
                while (cursor.MoveToNext())
                {
                    string? childId = cursor.GetString(0);
                    string? displayName = cursor.GetString(1);
                    string? mimeType = cursor.GetString(2);

                    if (string.IsNullOrEmpty(childId) || string.IsNullOrEmpty(displayName))
                        continue;

                    if (string.Equals(mimeType, DocumentsContract.Document.MimeTypeDir, StringComparison.Ordinal))
                        continue;

                    bool matchesPrefix = !string.IsNullOrEmpty(prefix) &&
                                         displayName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
                    bool matchesExact = !string.IsNullOrEmpty(exactName) &&
                                        string.Equals(displayName, exactName, StringComparison.OrdinalIgnoreCase);

                    if (matchesPrefix || matchesExact)
                    {
                        toDelete.Add(DocumentsContract.BuildDocumentUriUsingTree(treeUri, childId)!);
                    }
                }
            }
        }

        int deleted = 0;
        foreach (var childUri in toDelete)
        {
            try
            {
                if (DocumentsContract.DeleteDocument(resolver, childUri))
                    deleted++;
            }
            catch
            {
            }
        }
        return deleted;
    }

    private static string? TryGetDocumentDisplayName(ContentResolver resolver, AndroidUri docUri)
    {
        try
        {
            using var cursor = resolver.Query(docUri, [DocumentsContract.Document.ColumnDisplayName], null, null, null);
            if (cursor != null && cursor.MoveToFirst())
            {
                return cursor.GetString(0);
            }
        }
        catch
        {
        }
        return null;
    }

    private static void DeleteMatchingPrefixDirect(string directory, string? replacePrefix, IEnumerable<string>? preservePaths)
    {
        int ignored = 0;
        DeleteMatchingPrefixDirect(directory, replacePrefix, preservePaths, ref ignored);
    }

    private static int DeleteMatchingPrefixDirect(
        string directory,
        string? replacePrefix,
        IEnumerable<string>? preservePaths,
        ref int skippedProtected)
    {
        if (string.IsNullOrWhiteSpace(replacePrefix) || !Directory.Exists(directory))
            return 0;

        int deleted = 0;
        try
        {
            foreach (string file in Directory.GetFiles(directory))
            {
                string name = Path.GetFileName(file);
                if (!name.StartsWith(replacePrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (preservePaths != null && !GameInstallEvaluator.IsSafeDeletionPath(file, preservePaths))
                {
                    skippedProtected++;
                    continue;
                }

                try
                {
                    File.Delete(file);
                    deleted++;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        return deleted;
    }

    private static string ResolveMimeType(string fileName)
    {
        string ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".jar" => "application/java-archive",
            ".zip" => "application/zip",
            ".apk" => "application/vnd.android.package-archive",
            ".json" => "application/json",
            ".txt" => "text/plain",
            _ => "application/octet-stream"
        };
    }
}
