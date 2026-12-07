using PressInsert.Core.Contracts;

namespace PressInsert.Core.Data;

/// <summary>
/// Resolves upstream-compatible PressInsert data directories on Windows.
/// </summary>
public sealed class DataPaths
{
    public DataPaths(string? appDataOverride = null, string? databasePathOverride = null)
    {
        AppDataDirectory = ResolveAppDataDirectory(appDataOverride);
        DatabasePath = string.IsNullOrWhiteSpace(databasePathOverride)
            ? Path.Combine(AppDataDirectory, PressInsertConstants.DatabaseFileName)
            : Path.GetFullPath(databasePathOverride);
    }

    public string AppDataDirectory { get; }
    public string DatabasePath { get; }
    public string OcrCachePath => Path.Combine(AppDataDirectory, PressInsertConstants.OcrCacheFileName);
    public string BackupsDirectory => Path.Combine(AppDataDirectory, PressInsertConstants.BackupsDirName);
    public string ClipboardMediaDirectory => Path.Combine(AppDataDirectory, PressInsertConstants.ClipboardMediaFilesDirName);
    public string ImportedMediaDirectory => Path.Combine(AppDataDirectory, PressInsertConstants.ImportedMediaFilesDirName);
    public string PageThumbnailsDirectory => Path.Combine(AppDataDirectory, PressInsertConstants.PageThumbnailsDirName);
    public string VideoThumbnailsDirectory => Path.Combine(AppDataDirectory, PressInsertConstants.VideoThumbnailsDirName);

    public static string LogsDirectory
    {
        get
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                localAppData = Path.GetTempPath();
            }

            return Path.Combine(localAppData, "PressInsert", "Logs");
        }
    }

    public static string ResolveAppDataDirectory(string? explicitOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride))
        {
            return Path.GetFullPath(explicitOverride.Trim());
        }

        var envOverride = Environment.GetEnvironmentVariable("PRESSINSERT_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return Path.GetFullPath(envOverride.Trim());
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(appData))
        {
            appData = Path.GetTempPath();
        }

        var isE2E = string.Equals(
            Environment.GetEnvironmentVariable("PRESSINSERT_DESKTOP_E2E"),
            "1",
            StringComparison.Ordinal);

        var folderName = isE2E
            ? $"{PressInsertConstants.AppIdentifier}.e2e"
            : PressInsertConstants.AppIdentifier;

        return Path.Combine(appData, folderName);
    }

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(AppDataDirectory);
        var dbDir = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrWhiteSpace(dbDir))
        {
            Directory.CreateDirectory(dbDir);
        }
    }
}
